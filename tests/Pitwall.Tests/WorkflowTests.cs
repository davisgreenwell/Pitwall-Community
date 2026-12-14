using System.IO;
using System.Text;
using Microsoft.Data.Sqlite;
using Pitwall.App.Infrastructure;
using Pitwall.App.ViewModels;
using Pitwall.Core.Analysis;
using Pitwall.Core.Models;
using Pitwall.Storage;
using Pitwall.Storage.Blobs;
using Pitwall.Telemetry;

namespace Pitwall.Tests;

public sealed class WorkflowTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Pitwall-Workflow-" + Guid.NewGuid().ToString("N"));
    private readonly PitwallDataRoot _root;
    private readonly LapRepository _laps;
    private readonly SessionRepository _sessions;

    public WorkflowTests()
    {
        _root = new(Path.Combine(_dir, "data"));
        _root.EnsureSchema();
        _laps = new(_root);
        _sessions = new(_root);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    private (Session Session, Lap[] Laps) Demo()
    {
        DemoLibrary.Seed(_root);
        var session = Assert.Single(_sessions.GetAll());
        var laps = _laps.GetForSession(session.Id).Where(l => l.Validity == LapValidity.Valid).OrderBy(l => l.LapTimeSeconds).ToArray();
        Assert.True(laps.Length >= 2);
        return (session, laps);
    }

    [Fact]
    public async Task DemoRanksSectionsAndSavesPracticeGoals()
    {
        var (session, laps) = Demo();
        var vm = new LapCompareViewModel(_laps, _root);
        Assert.True(await vm.LoadLapAsync(laps[0]), vm.StatusMessage);
        Assert.True(await vm.LoadLapAsync(laps[^1]), vm.StatusMessage);
        Assert.Equal(3, vm.Losses.Count);
        var row = vm.Losses[0];
        vm.ZoomSectionCommand.Execute(row);
        Assert.Equal(row.Start, vm.DeltaSync!.StartPct);
        _root.SaveGoal(session, new(0, "First", row.Start, row.End, "Brake smoothly"));
        vm.ResetZoomCommand.Execute(null);
        Assert.Single(vm.Goals);
        vm.RemoveSectionCommand.Execute(vm.Goals[0]);
        Assert.Empty(vm.Goals);
        vm.StepFrameCommand.Execute("+");
        Assert.True(vm.CursorPosition >= row.Start * session.TrackLengthMeters - 5);
        var ranked = Coach.Rank(vm.LoadedLaps[0].Data, vm.LoadedLaps[1].Data);
        Assert.True(ranked[0].Loss >= ranked[1].Loss);
        Assert.All(ranked, r => Assert.True(r.Loss > 0 && r.Start < r.End));
        var ordered = ranked.OrderBy(r => r.Start).ToArray();
        Assert.True(ordered[0].End <= ordered[1].Start && ordered[1].End <= ordered[2].Start);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UndoRestoresNotesTelemetryAndReference(bool sessionDelete)
    {
        var (s, laps) = Demo();
        var lap = laps[0];
        _laps.SetReference(lap.Id, true);
        var notes = new AnnotationRepository(_root);
        notes.Insert(new LapAnnotation { LapId = lap.Id, Text = "Brake", CreatedUtc = DateTime.UtcNow });
        _root.Trash(sessionDelete ? s.Id : lap.Id, sessionDelete);
        Assert.Null(_laps.Get(lap.Id));
        _root.EnsureSchema();
        Assert.True(_root.Undo());
        Assert.False(_root.Undo());
        Assert.True(_laps.Get(lap.Id)!.IsReference);
        Assert.Equal("Brake", Assert.Single(notes.GetForLap(lap.Id)).Text);
        Assert.Equal(lap.SampleCount, (await LapBlobCodec.ReadAsync(_root.ResolveBlobPath(lap.BlobPath))).Length);
    }

    [Fact]
    public async Task BackupCanBeRestoredWithoutDeletedOrUnreferencedFiles()
    {
        var (s, laps) = Demo();
        _root.SaveGoal(s, new(0, "A", .1, .3, "Goal"));
        _root.Trash(laps[0].Id, false);
        File.WriteAllText(Path.Combine(_root.BlobsPath, "orphan.pwtb"), "old");
        Assert.Equal(1, (await _root.InspectAsync()).Orphans);
        var backup = Path.Combine(_dir, "backup");
        _root.CopyTo(backup);
        PitwallDataRoot.ValidateExisting(backup);
        var restored = Path.Combine(_dir, "restored");
        new PitwallDataRoot(backup).CopyTo(restored);
        var copy = new PitwallDataRoot(restored);
        Assert.False(copy.Undo());
        Assert.Single(copy.Goals(s));
        Assert.False(File.Exists(copy.ResolveBlobPath(laps[0].BlobPath)));
        var report = await copy.InspectAsync();
        Assert.Equal(0, report.Missing + report.Unreadable + report.Orphans);
        Assert.True(_root.Undo());
    }

    [Fact]
    public async Task AnonymousExportOmitsIdentityAndImportedLapIsNotPersonalBest()
    {
        var (s, laps) = Demo();
        var lap = laps[0];
        lap.Label = s.DriverName;
        s.DriverIRating = 2000;
        var path = Path.Combine(_dir, "sample.pwtshare");
        var service = new LapShareService(_root, _sessions, _laps);
        await service.ExportAsync(path, lap, s, true);
        var meta = (await LapShareCodec.ImportAsync(path)).metadata;
        Assert.True(string.IsNullOrEmpty(meta.DriverName));
        Assert.Null(meta.Label);
        Assert.Equal(default, meta.CapturedUtc);
        Assert.Equal(0, meta.DriverIRating);
        var imported = await service.ImportAsync(path);
        Assert.Equal(LapValidity.Valid, imported.Lap.Validity);
        Assert.DoesNotContain(_laps.Candidates(s, false, false), c => c.Lap.Id == imported.Lap.Id);
        _laps.SetReference(imported.Lap.Id, true);
        var loader = new LiveReferenceLoader(_laps, l => LapBlobCodec.ReadAsync(_root.ResolveBlobPath(l.BlobPath)));
        await loader.ReloadAsync(s, DeltaReference.MarkedReference);
        Assert.Equal(imported.Lap.Id, loader.Reference!.ReferenceLapId);
    }

    [Fact]
    public void StintsHaveCleanLapsFuelAndTemperatureFilter()
    {
        var (s, laps) = Demo();
        var run = Assert.Single(StintAnalysis.Analyze(_laps.GetForSession(s.Id), 31));
        Assert.Equal(laps.Length, run.Points.Count);
        Assert.Equal(laps[0].Id, run.Best.Id);
        Assert.True(run.Burn > 0 && run.Range > 0);
        Assert.Empty(StintAnalysis.Analyze(laps, 18));
    }

    [Fact]
    public void ExpiredUndoPurgesOnlyTheDeletedLap()
    {
        var (_,laps) = Demo();
        _root.Trash(laps[0].Id,false);
        using (var db = _root.OpenConnection())
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "UPDATE undo_until SET expiry=0";
            cmd.ExecuteNonQuery();
        }
        _root.PurgeExpired();
        Assert.False(_root.Undo());
        Assert.False(File.Exists(_root.ResolveBlobPath(laps[0].BlobPath)));
        Assert.True(File.Exists(_root.ResolveBlobPath(laps[1].BlobPath)));
    }

    private string Recording()
    {
        string[] fields = ["SessionTime", "Lap", "LapDistPct", "Speed", "PlayerTrackSurface", "PlayerCarMyIncidentCount", "FuelLevel", "TrackTempCrew", "LapLastLapTime"];
        var yaml = Encoding.ASCII.GetBytes("WeekendInfo:\n  TrackName: Circuit\n  TrackLength: 1.0 km\nDriverInfo:\n  DriverCarIdx: 0\n  Drivers:\n  - CarIdx: 0\n    CarPath: car\n    UserName: Alex\n");
        int offset = 144 + fields.Length * 144;
        int data = offset + yaml.Length;
        int width = 4 * (fields.Length + 1);
        byte[] bytes = new byte[data + width * 102];
        void Put(int i, int val) => BitConverter.GetBytes(val).CopyTo(bytes, i);
        void Float(int i, float val) => BitConverter.GetBytes(val).CopyTo(bytes, i);
        Put(0, 2); Put(8, 1); Put(16, yaml.Length); Put(20, offset); Put(24, fields.Length); Put(28, 144);
        Put(32, 1); Put(36, width); Put(52, data); Put(140, 102);
        yaml.CopyTo(bytes, offset);
        for (int i = 0; i < fields.Length; i++)
        {
            int p = 144 + i * 144;
            Put(p, i switch { 0 => 5, 1 or 4 or 5 => 2, _ => 4 });
            Put(p + 4, i == 0 ? 0 : 4 * (i + 1)); Put(p + 8, 1);
            Encoding.ASCII.GetBytes(fields[i]).CopyTo(bytes, p + 16);
        }
        for (int i = 0; i < 102; i++)
        {
            int p = data + i * width;
            BitConverter.GetBytes((double)i).CopyTo(bytes, p);
            Put(p + 8, i / 100 + 1); Float(p + 12, (i % 100) / 100f); Float(p + 16, 10); Put(p + 20, 3);
            Float(p + 28, 25 - i * .01f); Float(p + 32, 30); Float(p + 36, i >= 100 ? 100 : -1);
        }
        var path = Path.Combine(_dir, "test.ibt");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public void OfflineRecordingImportsOnceWithMeasurements()
    {
        using var file = new IbtRecording(Recording());
        Assert.False(file.AlreadyImported(_root));
        var s = file.Import(_root);
        Assert.Equal("Alex", s.DriverName);
        var l = Assert.Single(_laps.GetForSession(s.Id));
        Assert.Equal(LapValidity.Valid, l.Validity);
        Assert.Equal(100, l.LapTimeSeconds);
        Assert.Equal(30, l.Details.TrackC);
        Assert.Equal(TimingSource.Imported, l.Details.Source);
        Assert.True(file.AlreadyImported(_root));
        Assert.Throws<InvalidDataException>(() => file.Import(_root));
        Assert.Single(_sessions.GetAll());
    }

    [Fact]
    public void TruncatedRecordingIsRejectedBeforeWriting()
    {
        var path = Recording();
        using (var file = File.OpenWrite(path)) file.SetLength(file.Length - 1);
        Assert.Throws<InvalidDataException>(() => new IbtRecording(path));
        Assert.Empty(_sessions.GetAll());
    }
}
