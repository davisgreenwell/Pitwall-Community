using Microsoft.Data.Sqlite;
using Pitwall.App.Infrastructure;
using Pitwall.Core.Models;
using Pitwall.Storage;

namespace Pitwall.Tests;

public sealed class FinalAppTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "pitwall-final-app-" + Guid.NewGuid().ToString("N"));
    private string SettingsPath => Path.Combine(_folder, "settings.json");

    public FinalAppTests() => Directory.CreateDirectory(_folder);

    [Theory]
    [InlineData("null")]
    [InlineData("{\"Delta\":null}")]
    public void Null_color_settings_and_unsupported_preferences_fall_back_to_defaults(string colors)
    {
        File.WriteAllText(SettingsPath, "{\"MapColors\":" + colors + ",\"Units\":42,\"DeltaReference\":42,\"LastIracingDisplayUnits\":9,\"DataFolder\":\"   \"}");
        var settings = AppSettings.Load(SettingsPath);
        Assert.Empty(settings.MapColors);
        Assert.Equal(UnitPreference.Auto, settings.Units);
        Assert.Equal(DeltaReference.AllTimeBest, settings.DeltaReference);
        Assert.Null(settings.LastIracingDisplayUnits);
        Assert.Null(settings.DataFolder);
    }

    [Fact]
    public void A_failed_settings_replace_preserves_the_previous_file_and_reports_failure()
    {
        var settings = new AppSettings { AutoCapture = false };
        settings.Save(SettingsPath);
        var original = File.ReadAllBytes(SettingsPath);
        using (var locked = new FileStream(SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            settings.AutoCapture = true;
            Exception? reported = null;
            settings.SaveFailed += (_, e) => reported = e.Exception;
            Assert.False(settings.TrySave(SettingsPath));
            Assert.NotNull(reported);
            Assert.Equal(original, File.ReadAllBytes(SettingsPath));
            Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));
        }
        settings.Save(SettingsPath);
        Assert.True(AppSettings.Load(SettingsPath).AutoCapture);
    }

    [Theory]
    [InlineData(59.9996f, "1:00.000")]
    [InlineData(119.9996f, "2:00.000")]
    [InlineData(90.125f, "1:30.125")]
    [InlineData(0f, "--:--.---")]
    [InlineData(float.NaN, "--:--.---")]
    [InlineData(float.PositiveInfinity, "--:--.---")]
    public void Lap_time_rounding_carries_into_the_next_minute(float seconds, string expected) =>
        Assert.Equal(expected, LapTimeConverter.FormatLapTime(seconds));

    [Fact]
    public async Task A_repaired_reference_time_invalidates_the_cached_reference()
    {
        var root = new PitwallDataRoot(_folder);
        root.EnsureSchema();
        var sessions = new SessionRepository(root);
        var laps = new LapRepository(root);
        var session = new Session { TrackName = "track", CarPath = "car", StartedUtc = DateTime.UtcNow };
        sessions.Insert(session);
        var lap = new Lap { SessionId = session.Id, LapNumber = 1, LapTimeSeconds = 90,
            Validity = LapValidity.Valid, BlobPath = "unused.pwtb", CapturedUtc = DateTime.UtcNow };
        laps.Insert(lap);
        var loader = new LiveReferenceLoader(laps, stored => Task.FromResult(Samples(stored)));
        Assert.True(await loader.ReloadAsync(session, DeltaReference.SessionBest));
        using (var connection = root.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE laps SET lap_time = 80 WHERE id = @id";
            command.Parameters.AddWithValue("@id", lap.Id);
            command.ExecuteNonQuery();
        }
        Assert.True(await loader.ReloadAsync(session, DeltaReference.SessionBest));
        Assert.Equal(80f, loader.Reference!.ReferenceLapTime);
    }

    [Fact]
    public async Task A_changed_candidate_clears_the_old_reference_while_its_replacement_loads()
    {
        var root = new PitwallDataRoot(_folder);
        root.EnsureSchema();
        var session = new Session { TrackName = "track", CarPath = "car", StartedUtc = DateTime.UtcNow };
        new SessionRepository(root).Insert(session);
        var laps = new LapRepository(root);
        var first = new Lap { SessionId = session.Id, LapNumber = 1, LapTimeSeconds = 90,
            Validity = LapValidity.Valid, BlobPath = "unused.pwtb", CapturedUtc = DateTime.UtcNow };
        laps.Insert(first);
        var pending = new TaskCompletionSource<TelemetrySample[]>();
        var loader = new LiveReferenceLoader(laps, lap => lap.Id == first.Id ? Task.FromResult(Samples(lap)) : pending.Task);
        await loader.ReloadAsync(session, DeltaReference.SessionBest);
        var second = new Lap { SessionId = session.Id, LapNumber = 2, LapTimeSeconds = 80,
            Validity = LapValidity.Valid, BlobPath = "unused2.pwtb", CapturedUtc = DateTime.UtcNow };
        laps.Insert(second);
        var reload = loader.ReloadAsync(session, DeltaReference.SessionBest);
        Assert.Null(loader.Reference);
        Assert.Contains("Loading", loader.Description);
        pending.SetResult(Samples(second));
        Assert.True(await reload);
        Assert.Equal(second.Id, loader.Reference!.ReferenceLapId);
    }

    private static TelemetrySample[] Samples(Lap lap) => Enumerable.Range(0, 101).Select(i =>
        new TelemetrySample(100 + lap.LapTimeSeconds * i / 100.0, lap.LapTimeSeconds * i / 100,
            i / 100f, 0, 0, 0, 50, 1, 0, 1, 0, 3, 6000, 0, 0, 0, (byte)TrackSurface.OnTrack)).ToArray();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }
}
