using Pitwall.Core.Capture;
using Pitwall.Core.Models;

namespace Pitwall.Tests;

public class LapTrackerTests
{
    private static readonly double[] VaryingSpeeds = { 50, 50, 52, 47, 51, 49 };

    [Theory]
    [InlineData(0)]   // iRacing publishes LapLastLapTime on the crossing tick
    [InlineData(5)]   // ...a few ticks later, as seen in real captures
    [InlineData(60)]  // ...a full second later
    public void Each_lap_gets_its_own_official_time(int lagTicks)
    {
        var track = new SyntheticTrack { LapSpeeds = VaryingSpeeds, StartPct = 0.5, PublishLagTicks = lagTicks };
        var laps = SyntheticTrack.Run(new LapTracker(), track.Ticks(laps: 5));

        var full = laps.Skip(1).ToList(); // first lap started mid-lap
        Assert.Equal(5, full.Count);
        for (var i = 0; i < full.Count; i++)
        {
            Assert.True(full[i].IsOfficialTime);
            Assert.Equal(track.TrueLapTimes[i], full[i].LapTimeSeconds, 3);
        }
    }

    [Fact]
    public void Lap_time_is_estimated_from_samples_when_iracing_never_publishes_one()
    {
        var track = new SyntheticTrack { LapSpeeds = VaryingSpeeds, StartPct = 0.5, PublishLagTicks = -1 };
        var laps = SyntheticTrack.Run(new LapTracker(), track.Ticks(laps: 4));

        var full = laps.Skip(1).ToList();
        Assert.Equal(4, full.Count);
        for (var i = 0; i < full.Count; i++)
        {
            Assert.False(full[i].IsOfficialTime);
            Assert.Equal(track.TrueLapTimes[i], full[i].LapTimeSeconds, 2);
        }
    }

    [Fact]
    public void Lap_started_mid_track_is_incomplete_and_full_laps_are_valid()
    {
        var track = new SyntheticTrack { StartPct = 0.5 };
        var laps = SyntheticTrack.Run(new LapTracker(), track.Ticks(laps: 2));

        Assert.Equal(LapValidity.Incomplete, laps[0].Validity);
        Assert.All(laps.Skip(1), l => Assert.Equal(LapValidity.Valid, l.Validity));
    }

    [Fact]
    public void Off_track_excursion_is_flagged()
    {
        var track = new SyntheticTrack
        {
            StartPct = 0.5,
            Conditions = (lap, pct) => lap == 2 && pct is > 0.4 and < 0.42
                ? ((byte)TrackSurface.OffTrack, SampleFlags.None)
                : ((byte)TrackSurface.OnTrack, SampleFlags.None)
        };
        var laps = SyntheticTrack.Run(new LapTracker(), track.Ticks(laps: 3));

        Assert.Equal(LapValidity.Valid, laps[1].Validity);
        Assert.Equal(LapValidity.OffTrack, laps[2].Validity);
        Assert.Equal(LapValidity.Valid, laps[3].Validity);
    }

    [Fact]
    public void Sitting_in_the_pit_stall_is_not_mistaken_for_off_track()
    {
        // The old enum treated iRacing's InPitStall (1) as OffTrack.
        var track = new SyntheticTrack
        {
            StartPct = 0.5,
            Conditions = (lap, pct) => lap == 1 && pct < 0.05
                ? ((byte)TrackSurface.InPitStall, SampleFlags.OnPitRoad)
                : ((byte)TrackSurface.OnTrack, SampleFlags.None)
        };
        var laps = SyntheticTrack.Run(new LapTracker(), track.Ticks(laps: 2));

        Assert.Equal(LapValidity.OutLap, laps[1].Validity);
        Assert.Equal(LapValidity.Valid, laps[2].Validity);
    }

    [Fact]
    public void Entering_the_pits_late_in_the_lap_is_an_in_lap()
    {
        var track = new SyntheticTrack
        {
            StartPct = 0.5,
            Conditions = (lap, pct) => lap == 2 && pct > 0.9
                ? ((byte)TrackSurface.AproachingPits, SampleFlags.OnPitRoad)
                : ((byte)TrackSurface.OnTrack, SampleFlags.None)
        };
        var laps = SyntheticTrack.Run(new LapTracker(), track.Ticks(laps: 2));

        Assert.Equal(LapValidity.InLap, laps[2].Validity);
    }

    [Fact]
    public void Sector_times_split_the_lap_at_the_session_sector_starts()
    {
        var tracker = new LapTracker { SectorStarts = new[] { 0f, 0.3f, 0.75f } };
        var track = new SyntheticTrack { LapSpeeds = new double[] { 50 }, StartPct = 0.5 };
        var laps = SyntheticTrack.Run(tracker, track.Ticks(laps: 2));

        var lap = laps[1];
        Assert.Equal(3, lap.SectorTimes.Length);
        var lapTime = 800 / 50.0;
        Assert.Equal(lapTime * 0.30, lap.SectorTimes[0], 2);
        Assert.Equal(lapTime * 0.45, lap.SectorTimes[1], 2);
        Assert.Equal(lapTime * 0.25, lap.SectorTimes[2], 2);
        Assert.Equal(lap.LapTimeSeconds, lap.SectorTimes.Sum(), 3);
        Assert.Empty(laps[0].SectorTimes); // incomplete laps get no sectors
    }

    [Fact]
    public void Flush_saves_a_lap_still_waiting_for_its_time()
    {
        var tracker = new LapTracker();
        var track = new SyntheticTrack { StartPct = 0.5, PublishLagTicks = -1 };
        var ticks = track.Ticks(laps: 1).ToList();

        // Stop feeding right after the final crossing, before the 2 s fallback kicks in.
        var laps = SyntheticTrack.Run(tracker, ticks.Take(ticks.Count - 175));
        var flushed = tracker.Flush();

        Assert.Single(laps); // the partial first lap
        Assert.NotNull(flushed);
        Assert.Equal(track.TrueLapTimes[0], flushed!.LapTimeSeconds, 2);
    }

    [Fact]
    public void Lap_longer_than_the_buffer_is_truncated_and_incomplete()
    {
        // 20+ minutes for one lap: a car parked on track.
        var samples = new List<TelemetrySample>();
        var tracker = new LapTracker();
        CompletedLap? result = null;
        var t = 0.0;
        for (var i = 0; i < LapTracker.MaxSamplesPerLap + 600; i++, t += SyntheticTrack.Dt)
        {
            var pct = i < 10 ? 0.001f * i : Math.Min(0.01f + i * 1e-5f, 0.999f);
            var s = new TelemetrySample(t, 0, pct, 0, 0, 0, 1, 0, 0, 1, 0, 1, 1000, 0, 0, 0, (byte)TrackSurface.OnTrack);
            result ??= tracker.Process(new LapTick(s, 1, -1, 0));
        }
        var next = new TelemetrySample(t, 0, 0.0005f, 0, 0, 0, 1, 0, 0, 1, 0, 1, 1000, 0, 0, 0, (byte)TrackSurface.OnTrack);
        tracker.Process(new LapTick(next, 2, -1, 0));
        result = tracker.Flush();

        Assert.NotNull(result);
        Assert.Equal(LapValidity.Incomplete, result!.Validity);
        Assert.True(result.Samples.Length <= LapTracker.MaxSamplesPerLap);
    }
}
