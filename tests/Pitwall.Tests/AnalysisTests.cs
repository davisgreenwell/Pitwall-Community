using Pitwall.Core.Analysis;
using Pitwall.Core.Capture;
using Pitwall.Core.Models;
using Pitwall.Core.TrackMaps;
using Pitwall.Sdk;

namespace Pitwall.Tests;

public class AnalysisTests
{
    private static TelemetrySample[] OneFullLap(SyntheticTrack track)
    {
        var laps = SyntheticTrack.Run(new LapTracker(), track.Ticks(laps: 1));
        return laps[1].Samples;
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(0.93)] // banked oval: body yaw rate under-reads the heading change
    public void Dead_reckoning_closes_a_circular_lap(double yawScale)
    {
        var track = new SyntheticTrack { StartPct = 0.5, YawRateScale = yawScale };
        var samples = OneFullLap(track);

        var (x, y) = DeadReckoning.Integrate(samples, closeLoop: true);

        // The path should be a circle of the track's radius: check the diameter both ways.
        var width = x.Max() - x.Min();
        var height = y.Max() - y.Min();
        Assert.InRange(width, 2 * track.Radius * 0.97, 2 * track.Radius * 1.03);
        Assert.InRange(height, 2 * track.Radius * 0.97, 2 * track.Radius * 1.03);
        // ...and end back where it started.
        var gap = Math.Sqrt(Math.Pow(x[^1] - x[0], 2) + Math.Pow(y[^1] - y[0], 2));
        Assert.True(gap < 2.0, $"loop gap {gap:F2} m");
    }

    [Fact]
    public void Track_map_from_a_lap_maps_positions_around_the_loop()
    {
        var track = new SyntheticTrack { StartPct = 0.5 };
        var samples = OneFullLap(track);
        var lap = LapResampler.Resample(1, samples, 0, 0);

        var map = TrackMapBuilder.FromLap(lap, "test", "");

        Assert.NotNull(map);
        Assert.True(map!.IsFromTelemetry);
        var start = TrackMapPositioner.GetPosition(map, 0.0);
        var half = TrackMapPositioner.GetPosition(map, 0.5);
        var across = Math.Sqrt(Math.Pow(half.x - start.x, 2) + Math.Pow(half.y - start.y, 2));
        Assert.InRange(across, 2 * track.Radius * 0.95, 2 * track.Radius * 1.05);
    }

    [Fact]
    public void Live_delta_compares_elapsed_time_at_the_same_position()
    {
        var track = new SyntheticTrack { LapSpeeds = new double[] { 50 }, StartPct = 0.5 };
        var reference = LapResampler.Resample(1, OneFullLap(track), 0, 0, 16f);
        var delta = new LiveDelta(reference, 1, "test");

        // Reference reaches halfway at 8 s; being there at 8.25 s is 0.25 s slower.
        Assert.Equal(0.25f, delta.DeltaAt(0.5f, 8.25f), 2);
        Assert.Equal(-0.1f, delta.DeltaAt(0.25f, 3.9f), 2);
        Assert.Equal(16.25f, delta.PredictedLapTime(0.5f, 8.25f), 2);
    }

    [Fact]
    public void Delta_sync_zeroes_the_delta_at_the_anchor_and_isolates_a_section()
    {
        var reference = LapResampler.Resample(1, OneFullLap(new SyntheticTrack { LapSpeeds = new double[] { 50 }, StartPct = 0.5 }), 0, 0);
        var slower = LapResampler.Resample(2, OneFullLap(new SyntheticTrack { LapSpeeds = new double[] { 48 }, StartPct = 0.5 }), 0, 0);
        var delta = DeltaAnalyzer.Compare(reference, slower);
        Assert.True(delta.TotalDeltaSeconds > 0.5f); // 16.67 s vs 16 s

        var fromHalf = DeltaAnalyzer.SyncAt(delta, 0.5f);
        Assert.Equal(0f, fromHalf.CumulativeDelta[delta.Bins / 2], 2);
        Assert.Equal(delta.TotalDeltaSeconds / 2, fromHalf.TotalDeltaSeconds, 1);

        var section = DeltaAnalyzer.SyncSection(delta, 0.25f, 0.5f);
        Assert.Equal(0f, section.CumulativeDelta[delta.Bins / 10], 3);              // before the section
        Assert.Equal(delta.TotalDeltaSeconds / 4, section.TotalDeltaSeconds, 1);    // only the section's loss
    }

    [Fact]
    public void Theoretical_best_takes_the_best_sector_from_each_lap()
    {
        var laps = new[]
        {
            new Lap { Id = 1, Validity = LapValidity.Valid, LapTimeSeconds = 30f, SectorTimes = new[] { 10f, 10f, 10f } },
            new Lap { Id = 2, Validity = LapValidity.Valid, LapTimeSeconds = 30.5f, SectorTimes = new[] { 9.5f, 11f, 10f } },
            new Lap { Id = 3, Validity = LapValidity.OffTrack, LapTimeSeconds = 25f, SectorTimes = new[] { 5f, 5f, 15f } },
        };

        var best = TheoreticalBest.Compute(laps);

        Assert.NotNull(best);
        Assert.Equal(29.5f, best!.TotalTimeSeconds, 3);
        Assert.Equal(new long[] { 2, 1, 1 }, best.SourceLapIds);
    }

    [Fact]
    public void Session_type_is_read_for_the_current_session_only()
    {
        const string yaml = """
            WeekendInfo:
             TrackName: bristol fullpit
            SessionInfo:
             Sessions:
             - SessionNum: 0
               SessionLaps: unlimited
               SessionType: Practice
               SessionName: PRACTICE
             - SessionNum: 1
               SessionType: Lone Qualify
             - SessionNum: 2
               SessionType: Race
            SplitTimeInfo:
             Sectors:
             - SectorNum: 0
               SectorStartPct: 0.000000
             - SectorNum: 1
               SectorStartPct: 0.480000
            """;

        Assert.Equal("Practice", SessionInfoParser.GetSessionTypeName(yaml, 0));
        Assert.Equal("Lone Qualify", SessionInfoParser.GetSessionTypeName(yaml, 1));
        Assert.Equal("Race", SessionInfoParser.GetSessionTypeName(yaml, 2));
        Assert.Equal(new[] { 0f, 0.48f }, SessionInfoParser.Parse(yaml).SectorStartPcts);
    }
}
