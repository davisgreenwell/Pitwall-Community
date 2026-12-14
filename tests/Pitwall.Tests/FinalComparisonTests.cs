using System.Globalization;
using Microsoft.Data.Sqlite;
using Pitwall.App.ViewModels;
using Pitwall.Core.Analysis;
using Pitwall.Core.Export;
using Pitwall.Core.Models;
using Pitwall.Core.TrackMaps;
using Pitwall.Storage;

namespace Pitwall.Tests;

public sealed class FinalComparisonTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "pitwall-compare-tests-" + Guid.NewGuid().ToString("N"));
    private readonly PitwallDataRoot _root;
    private readonly LapRepository _laps;
    private readonly Session _session;
    private readonly List<LapCompareViewModel> _viewModels = new();

    public FinalComparisonTests()
    {
        _root = new PitwallDataRoot(_folder);
        _root.EnsureSchema();
        _laps = new LapRepository(_root);
        _session = new Session { StartedUtc = DateTime.UtcNow, TrackName = "test", TrackConfig = "oval", TrackLengthMeters = 1000 };
        new SessionRepository(_root).Insert(_session);
    }

    private Lap AddLap(float seconds = 16, LapValidity validity = LapValidity.Valid)
    {
        var lap = new Lap { SessionId = _session.Id, LapNumber = _laps.GetForSession(_session.Id).Count + 1,
            LapTimeSeconds = seconds, Validity = validity, CapturedUtc = DateTime.UtcNow, BlobPath = "unused.pwtb" };
        _laps.Insert(lap);
        return lap;
    }

    private static TelemetrySample Sample(double time, float pct, float speed = 50, float yaw = 0) =>
        new(time, 0, pct, 0, 0, 0, speed, 1, 0, 1, 0, 3, 6000, yaw, 0, 0, (byte)TrackSurface.OnTrack);

    private static TelemetrySample[] Samples(Lap lap) => Enumerable.Range(0, 101)
        .Select(i => Sample(100 + lap.LapTimeSeconds * i / 100.0, i / 100f)).ToArray();

    private LapCompareViewModel ViewModel(Func<Lap, Task<TelemetrySample[]>>? reader = null)
    {
        var vm = new LapCompareViewModel(_laps, _root, reader ?? (lap => Task.FromResult(Samples(lap))));
        _viewModels.Add(vm);
        return vm;
    }

    [Fact]
    public async Task Finish_point_and_intermediate_notes_round_trip_in_distance_and_time()
    {
        var vm = ViewModel();
        Assert.True(await vm.LoadLapAsync(AddLap()));
        var lap = vm.LoadedLaps.Single();
        foreach (var mode in new[] { XAxisMode.Distance, XAxisMode.Time })
        {
            vm.XAxisMode = mode;
            lap.XOffset = -3;
            var endpoint = vm.GetXValues(lap)[^1];
            Assert.Equal(1, vm.PctAtX(lap, endpoint));
            Assert.Equal(lap.Data.Bins - 1, vm.GetBinForCursor(lap, endpoint));
            Assert.Equal(0.375, vm.PctAtX(lap, vm.XAtPct(lap, 0.375)), 6);
        }
    }

    [Fact]
    public async Task Derived_graph_axis_follows_selected_reference_instead_of_load_order()
    {
        var vm = ViewModel();
        Assert.True(await vm.LoadLapAsync(AddLap(16)));
        Assert.True(await vm.LoadLapAsync(AddLap(20)));
        vm.XAxisMode = XAxisMode.Time;
        vm.SetReferenceCommand.Execute(vm.LoadedLaps[1]);
        Assert.Equal(20, vm.GetComparisonXValues()[^1]);
        var reference = vm.GetReferenceLap()!;
        vm.SetDeltaSync(vm.XAtPct(reference, 0.5), vm.XAtPct(reference, 0.5));
        Assert.Equal(0.5, vm.DeltaSync!.StartPct, 6);
        var delta = DeltaAnalyzer.SyncAt(DeltaAnalyzer.Compare(reference.Data, vm.LoadedLaps[0].Data), (float)vm.DeltaSync.StartPct);
        var index = LapCompareViewModel.BinAtPct(reference.Data, vm.DeltaSync.StartPct);
        Assert.Equal(0, delta.CumulativeDelta[index]);
        Assert.Equal(vm.XAtPct(reference, reference.Data.LapDistPct[index]), vm.GetComparisonXValues()[index], 6);
    }

    [Fact]
    public async Task Offset_focus_and_notes_redraw_without_requesting_zoom_reset()
    {
        var vm = ViewModel();
        var resets = 0;
        vm.ZoomResetRequested += (_, _) => resets++;
        Assert.True(await vm.LoadLapAsync(AddLap()));
        resets = 0;
        vm.LoadedLaps[0].XOffset = -3;
        vm.FocusedLap = null;
        vm.FocusedLap = vm.LoadedLaps[0];
        vm.MapColorMode = MapColorMode.Brake;
        Assert.Equal(0, resets);
        vm.ResetZoomCommand.Execute(null);
        Assert.Equal(1, resets);
        vm.XAxisMode = XAxisMode.Time;
        Assert.Equal(2, resets);
    }

    [Fact]
    public async Task Partial_playback_and_negative_offsets_use_actual_recorded_bounds()
    {
        var vm = ViewModel(lap => Task.FromResult(Samples(lap).Where(s => s.LapDistPct is >= 0.2f and <= 0.8f).ToArray()));
        Assert.True(await vm.LoadLapAsync(AddLap(validity: LapValidity.Incomplete)));
        Assert.Equal(200, vm.MinCursorValue, 3);
        Assert.Equal(800, vm.MaxCursorValue, 3);
        vm.LoadedLaps[0].XOffset = -300;
        Assert.Equal(-100, vm.MinCursorValue, 3);
        Assert.Equal(500, vm.MaxCursorValue, 3);
        vm.LoadedLaps[0].XOffset = double.NaN;
        Assert.Equal(0, vm.LoadedLaps[0].XOffset);
        vm.TogglePlaybackCommand.Execute(null);
        Assert.True(vm.IsPlaying);
        vm.ClearAllLapsCommand.Execute(null);
        Assert.False(vm.IsPlaying);
        Assert.Equal(0, vm.CursorPosition);
        Assert.False(vm.ShowDelta);
        Assert.False(vm.ShowConsistency);
    }

    [Fact]
    public async Task Removing_the_last_lap_stops_playback()
    {
        var vm = ViewModel();
        var lap = AddLap();
        Assert.True(await vm.LoadLapAsync(lap));
        vm.TogglePlaybackCommand.Execute(null);
        vm.RemoveLapById(lap.Id);
        Assert.False(vm.IsPlaying);
        Assert.Empty(vm.LoadedLaps);
    }

    [Fact]
    public async Task Simultaneous_requests_for_one_lap_share_the_actual_load_result()
    {
        var read = new TaskCompletionSource<TelemetrySample[]>();
        var vm = ViewModel(_ => read.Task);
        var lap = AddLap();
        var first = vm.LoadLapAsync(lap);
        var second = vm.LoadLapAsync(lap);
        Assert.Same(first, second);
        read.SetException(new IOException("sample failure"));
        Assert.False(await first);
        Assert.False(await second);
        Assert.False(vm.HasLapOrPendingLoad(lap.Id));
        Assert.Empty(vm.LoadedLaps);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Removed_pending_load_cannot_replace_or_remove_a_new_load(bool failOldRead)
    {
        var oldRead = new TaskCompletionSource<TelemetrySample[]>();
        var reads = 0;
        var lap = AddLap();
        var vm = ViewModel(l => ++reads == 1 ? oldRead.Task : Task.FromResult(Samples(l)));
        var pending = vm.LoadLapAsync(lap);
        Assert.True(vm.HasLapOrPendingLoad(lap.Id));
        vm.RemoveLapById(lap.Id);
        Assert.False(await pending);
        Assert.False(vm.HasLapOrPendingLoad(lap.Id));
        Assert.True(await vm.LoadLapAsync(lap));
        var status = vm.StatusMessage;
        if (failOldRead) oldRead.SetException(new IOException("old failure"));
        else oldRead.SetResult(Samples(lap));
        await Task.Delay(30); // allow the superseded read's continuation to finish
        Assert.Single(vm.LoadedLaps);
        Assert.True(vm.HasLapOrPendingLoad(lap.Id));
        Assert.Equal(status, vm.StatusMessage);
    }

    [Fact]
    public async Task Clear_cancels_pending_reads_and_allows_an_immediate_new_request()
    {
        var read = new TaskCompletionSource<TelemetrySample[]>();
        var count = 0;
        var lap = AddLap();
        var vm = ViewModel(l => ++count == 1 ? read.Task : Task.FromResult(Samples(l)));
        var pending = vm.LoadLapAsync(lap);
        vm.ClearAllLapsCommand.Execute(null);
        Assert.False(await pending);
        Assert.True(await vm.LoadLapAsync(lap));
        read.SetResult(Samples(lap));
        await Task.Delay(30);
        Assert.Single(vm.LoadedLaps);
    }

    [Fact]
    public async Task Deletion_during_the_read_does_not_add_a_ghost_lap()
    {
        var read = new TaskCompletionSource<TelemetrySample[]>();
        var lap = AddLap();
        var vm = ViewModel(_ => read.Task);
        var pending = vm.LoadLapAsync(lap);
        _laps.Delete(lap);
        read.SetResult(Samples(lap));
        Assert.False(await pending);
        Assert.Empty(vm.LoadedLaps);
    }

    [Fact]
    public async Task Cancelled_load_waiting_for_timing_repair_does_not_read_a_blob_after_release()
    {
        var gate = new TaskCompletionSource();
        var reads = 0;
        var vm = new LapCompareViewModel(_laps, _root, lap => { reads++; return Task.FromResult(Samples(lap)); }, () => gate.Task);
        _viewModels.Add(vm);
        var lap = AddLap();
        var pending = vm.LoadLapAsync(lap);
        Assert.Equal(0, reads);
        vm.RemoveLapById(lap.Id);
        Assert.False(await pending);
        gate.SetResult();
        Assert.True(await vm.LoadLapAsync(lap));
        await Task.Delay(30);
        Assert.Equal(1, reads);
        Assert.Single(vm.LoadedLaps);
    }

    [Fact]
    public async Task A_discontinuous_first_lap_is_rejected_before_any_trace_is_loaded()
    {
        var vm = ViewModel(_ => Task.FromResult(Enumerable.Range(0, 12)
            .Select(i => Sample(100 + i, i < 6 ? 0.2f + i * 0.001f : 0.8f + i * 0.001f)).ToArray()));
        Assert.False(await vm.LoadLapAsync(AddLap(validity: LapValidity.Incomplete)));
        Assert.Empty(vm.LoadedLaps);
        Assert.Contains("discontinuous", vm.StatusMessage);
    }

    [Fact]
    public async Task Rename_refreshes_the_loaded_subtitle_without_reloading_telemetry()
    {
        var vm = ViewModel();
        var lap = AddLap();
        Assert.True(await vm.LoadLapAsync(lap));
        _laps.SetLabel(lap.Id, "new brake points");
        vm.RefreshLapMetadata(lap.Id);
        Assert.Equal("new brake points", vm.LoadedLaps[0].Meta.Label);
        Assert.Contains("new brake points", vm.LoadedLaps[0].Subtitle);
        _laps.Delete(lap);
        vm.RefreshLapMetadata(lap.Id);
        Assert.Contains("new brake points", vm.LoadedLaps[0].Subtitle);
    }

    [Fact]
    public async Task Deleting_a_note_captured_before_renumbering_removes_its_current_UI_item()
    {
        var annotations = new AnnotationRepository(_root);
        var a = AddLap();
        var note = new LapAnnotation { LapId = a.Id, LapDistPct = 0.3f, Text = "first", CreatedUtc = DateTime.UtcNow };
        annotations.Insert(note);
        var vm = ViewModel();
        Assert.True(await vm.LoadLapAsync(a));
        var menuItem = vm.Notes.Single();
        var b = AddLap(17);
        annotations.Insert(new LapAnnotation { LapId = b.Id, LapDistPct = 0.2f, Text = "second", CreatedUtc = DateTime.UtcNow });
        Assert.True(await vm.LoadLapAsync(b));
        Assert.DoesNotContain(menuItem, vm.Notes);
        vm.DeleteNoteCommand.Execute(menuItem);
        Assert.DoesNotContain(vm.Notes, n => n.Annotation.Id == note.Id);
        Assert.Empty(annotations.GetForLap(a.Id));
        Assert.Single(vm.Notes);
        Assert.Equal(1, vm.Notes[0].Number);
    }

    [Fact]
    public void Partial_map_values_do_not_invent_telemetry_outside_recorded_coverage()
    {
        var samples = Enumerable.Range(20, 61).Select(i => Sample(100 + i, i / 100f)).ToArray();
        var lap = LapResampler.Resample(1, samples, 0, 0, isFullLap: false);
        Assert.True(double.IsNaN(LapCompareViewModel.MapValueAtPct(lap, lap.Speed, 0.1)));
        Assert.Equal(50, LapCompareViewModel.MapValueAtPct(lap, lap.Speed, 0.5));
        Assert.True(double.IsNaN(LapCompareViewModel.MapValueAtPct(lap, lap.Speed, 0.9)));
    }

    [Fact]
    public void Nonfinite_channels_are_rejected_before_chart_or_map_math()
    {
        var samples = new[] { Sample(100, 0.2f), Sample(101, 0.21f, float.NaN) };
        Assert.Throws<ArgumentException>(() => LapResampler.Resample(1, samples, 0, 0));
    }

    [Fact]
    public void Dead_reckoning_uses_real_elapsed_time_including_pauses_and_sparse_ticks()
    {
        var stationaryTime = new[] { Sample(100, 0.2f), Sample(100, 0.2f), Sample(100, 0.2f) };
        var (pausedX, pausedY) = DeadReckoning.Integrate(stationaryTime, closeLoop: false);
        Assert.All(pausedX, value => Assert.Equal(0, value));
        Assert.All(pausedY, value => Assert.Equal(0, value));
        var (x, y) = DeadReckoning.Integrate(new[] { Sample(100, 0.2f), Sample(102, 0.3f) }, closeLoop: false);
        Assert.Equal(100, x[^1]);
        Assert.Equal(0, y[^1]);
    }

    [Fact]
    public void Raw_CSV_preserves_all_source_samples_fields_and_numeric_precision()
    {
        var sample = new TelemetrySample(86400.123456789, 0.123456789f, 0.42f, 35.123456789, -81.987654321,
            600.12345f, 50.123456f, 0.75f, 0.25f, 0.5f, -0.123456789f, -1, 6543.25f, 0.3f, 4.5f, -2.75f,
            (byte)TrackSurface.OnTrack, SampleFlags.OnPitRoad);
        var oldCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var rows = CsvExporter.ExportSamples(new[] { sample, sample }, "title\nnewline").TrimEnd().Split('\n');
            Assert.Equal(4, rows.Length);
            var headers = rows[1].TrimEnd('\r').Split(',');
            var values = rows[2].TrimEnd('\r').Split(',');
            Assert.Equal(19, headers.Length);
            Assert.Equal(19, values.Length);
            Assert.Equal(sample.SessionTime, double.Parse(values[0], CultureInfo.InvariantCulture));
            Assert.Equal(sample.LapTime, float.Parse(values[1], CultureInfo.InvariantCulture));
            Assert.Equal(sample.Lat, double.Parse(values[3], CultureInfo.InvariantCulture));
            Assert.Equal(sample.Steering, float.Parse(values[10], CultureInfo.InvariantCulture));
            Assert.Contains("Clutch", headers);
            Assert.Contains("YawRate_radps", headers);
            Assert.Equal("1", values[^1]);
        }
        finally { CultureInfo.CurrentCulture = oldCulture; }
    }

    [Fact]
    public void CSV_publication_preserves_existing_output_when_replacement_fails_and_cleans_temp()
    {
        var path = Path.Combine(_folder, "export.csv");
        File.WriteAllText(path, "original");
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var error = Record.Exception(() => CsvExporter.WriteAtomic(path, "replacement"));
            Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        }
        Assert.Equal("original", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(_folder, ".pitwall-csv-*.tmp"));
        CsvExporter.WriteAtomic(path, "replacement");
        Assert.Equal("replacement", File.ReadAllText(path));
    }

    [Theory]
    [InlineData("{\"X\":[0,1],\"Y\":[0],\"CumulativePct\":[0,1]}")]
    [InlineData("{\"X\":null,\"Y\":[0,1],\"CumulativePct\":[0,1]}")]
    [InlineData("{\"X\":[0,1,2],\"Y\":[0,1,2],\"CumulativePct\":[0,0.8,0.5]}")]
    public void Malformed_cached_maps_are_rejected_before_UI_indexing(string json)
    {
        var path = Path.Combine(_folder, "bad-map.json");
        File.WriteAllText(path, json);
        Assert.Throws<InvalidDataException>(() => KmlTrackParser.Load(path));
    }

    [Fact]
    public void KML_selects_track_by_geometric_length_and_pins_the_exact_SF_intersection()
    {
        var path = Path.Combine(_folder, "track.kml");
        var sfPoints = string.Join(' ', Enumerable.Range(0, 11).Select(i => $"0.0005,{(-0.00001 + i * 0.000002).ToString("R", CultureInfo.InvariantCulture)},0"));
        File.WriteAllText(path, $"<kml xmlns=\"http://www.opengis.net/kml/2.2\"><Document><Placemark><LineString><coordinates>0,0,0 0.001,0,0 0.001,0.001,0 0,0.001,0 0,0,0</coordinates></LineString></Placemark><Placemark><LineString><coordinates>{sfPoints}</coordinates></LineString></Placemark></Document></kml>");
        var map = KmlTrackParser.Parse(path, "track", "layout");
        Assert.InRange(map.X.Max() - map.X.Min(), 100, 150);
        Assert.InRange(map.Y.Max() - map.Y.Min(), 100, 150);
        Assert.Equal(0, map.CumulativePct[0]);
        Assert.Equal(1, map.CumulativePct[^1]);
        Assert.Equal(map.X[0], map.X[^1], 6);
        Assert.Equal(map.Y[0], map.Y[^1], 6);
        KmlTrackParser.Save(map, KmlTrackParser.GetStoragePath(_folder, "track", "layout"));
        Assert.NotNull(KmlTrackParser.TryLoadForTrack(_folder, "track", "layout"));
        map.TrackName = "other";
        KmlTrackParser.Save(map, KmlTrackParser.GetStoragePath(_folder, "track", "layout"));
        Assert.Throws<InvalidDataException>(() => KmlTrackParser.TryLoadForTrack(_folder, "track", "layout"));
    }

    [Theory]
    [InlineData("NaN,0,0 0.001,0.001,0")]
    [InlineData("0,91,0 0.001,0.001,0")]
    [InlineData("0,0,0 0,0,0")]
    public void Invalid_or_degenerate_KML_coordinates_are_rejected(string coordinates)
    {
        var path = Path.Combine(_folder, "invalid.kml");
        File.WriteAllText(path, $"<kml><LineString><coordinates>{coordinates}</coordinates></LineString></kml>");
        Assert.Throws<InvalidDataException>(() => KmlTrackParser.Parse(path, "test", ""));
    }

    public void Dispose()
    {
        foreach (var vm in _viewModels) vm.ClearAllLapsCommand.Execute(null);
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }
}
