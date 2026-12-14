using System.Globalization;
using Pitwall.Core.Analysis;
using Pitwall.Core.Capture;
using Pitwall.Core.Export;
using Pitwall.Core.Models;

namespace Pitwall.Tests;

public class CoreAlignmentTests
{
    private static TelemetrySample Sample(double time, float pct, float speed = 50)
        => new(time, 0, pct, 0, 0, 0, speed, 1, 0, 1, 0, 4, 7000,
            (float)(50 / (800 / (2 * Math.PI))), 0, 0, (byte)TrackSurface.OnTrack);

    private static CompletedLap FullLap(double startPct)
    {
        var track = new SyntheticTrack { StartPct = startPct };
        return SyntheticTrack.Run(new LapTracker(), track.Ticks(1))[1];
    }

    [Theory]
    [InlineData(0.5002)]
    [InlineData(0.501)]
    [InlineData(0.51)]
    public void Equal_laps_with_different_sampling_phases_have_zero_delta(double phase)
    {
        var first = FullLap(0.5);
        var second = FullLap(phase);
        var reference = LapResampler.Resample(1, first.Samples, 0, 0, 16f);
        var compared = LapResampler.Resample(2, second.Samples, 0, 0, 16f);

        Assert.True(LapResampler.AreCompatible(reference, compared));
        Assert.Equal(reference.LapDistPct, compared.LapDistPct);
        Assert.Equal(0f, reference.CoverageStartPct);
        Assert.Equal(1f, reference.CoverageEndPct);
        Assert.All(DeltaAnalyzer.Compare(reference, compared).CumulativeDelta,
            value => Assert.InRange(Math.Abs(value), 0, 0.00001f));
        Assert.InRange(Math.Abs(new LiveDelta(compared, 2, "test").DeltaAt(0.5f, 8f)), 0, 0.00001f);
    }

    [Fact]
    public void Sampling_phase_does_not_shift_gains_between_fast_and_slow_sections()
    {
        static TelemetrySample[] Samples(float phase) => Enumerable.Range(0, 100)
            .Select(i => phase + i * 0.01f).Append(0.5f).OrderBy(p => p)
            .Select(p => Sample(100 + (p <= 0.5f ? 8.0 * p : 4.0 + 24.0 * (p - 0.5)), p,
                p <= 0.5f ? 100f : 100f / 3)).ToArray();
        var first = LapResampler.Resample(1, Samples(0.003f), 0, 0, 16f);
        var second = LapResampler.Resample(2, Samples(0.005f), 0, 0, 16f);

        Assert.All(DeltaAnalyzer.Compare(first, second).CumulativeDelta,
            value => Assert.InRange(Math.Abs(value), 0, 0.00001f));
        var live = new LiveDelta(second, 2, "test");
        Assert.InRange(Math.Abs(live.DeltaAt(0.25f, 2f)), 0, 0.00001f);
        Assert.InRange(Math.Abs(live.DeltaAt(0.75f, 10f)), 0, 0.00001f);
    }

    [Fact]
    public void Samples_before_the_start_line_are_interpolated_at_the_crossing()
    {
        var samples = new List<TelemetrySample> { Sample(99.84, 0.99f) };
        for (var i = 0; i < 100; i++) samples.Add(Sample(100 + 0.16 * i, i / 100f));
        var lap = LapResampler.Resample(1, samples, 0, 0, 16f, bins: 1001);

        Assert.True(lap.IsFullLap);
        Assert.Equal(0f, lap.LapDistPct[0]);
        Assert.Equal(1f, lap.LapDistPct[^1]);
        Assert.Equal(0f, lap.ElapsedTime[0]);
        Assert.Equal(8f, lap.ElapsedTime[500], 5);
        Assert.Equal(16f, lap.ElapsedTime[^1]);
    }

    [Fact]
    public void Exact_end_position_one_remains_monotonic()
    {
        var samples = Enumerable.Range(0, 101).Select(i => Sample(100 + i * 0.16, i / 100f)).ToArray();
        var lap = LapResampler.Resample(1, samples, 0, 0, 16f);

        Assert.Equal(1f, lap.LapDistPct[^1]);
        for (var i = 1; i < lap.Bins; i++) Assert.True(lap.LapDistPct[i] > lap.LapDistPct[i - 1]);
        Assert.Equal(16f, lap.ElapsedTime[^1]);
    }

    [Fact]
    public void Official_duration_is_preserved_at_the_common_endpoint()
    {
        var lap = FullLap(0.501);
        var resampled = LapResampler.Resample(1, lap.Samples, 0, 0, 16.01f, bins: 1001);

        Assert.Equal(16.01f, resampled.ElapsedTime[^1]);
        Assert.Equal(8.005f, resampled.ElapsedTime[500], 5);
    }

    [Fact]
    public void Waiting_on_the_start_line_is_not_extrapolated_before_the_lap()
    {
        var samples = new List<TelemetrySample> { Sample(100, 0), Sample(105, 0) };
        for (var i = 1; i <= 100; i++) samples.Add(Sample(105 + i * 0.16, i / 100f));
        var lap = LapResampler.Resample(1, samples, 0, 0, 21f, bins: 1001);

        Assert.True(lap.IsFullLap);
        Assert.Equal(0f, lap.ElapsedTime[0]);
        Assert.Equal(13f, lap.ElapsedTime[500], 5);
        Assert.Equal(21f, lap.ElapsedTime[^1]);
    }

    [Fact]
    public void A_pre_line_tick_preserves_the_original_crossing_when_the_car_waits_on_the_line()
    {
        var samples = new List<TelemetrySample> { Sample(99.84, 0.99f), Sample(100, 0), Sample(105, 0) };
        for (var i = 1; i < 100; i++) samples.Add(Sample(105 + i * 0.16, i / 100f));
        var lap = LapResampler.Resample(1, samples, 0, 0, 21f, bins: 1001);

        Assert.True(lap.IsFullLap);
        Assert.Equal(0f, lap.ElapsedTime[0]);
        Assert.Equal(13f, lap.ElapsedTime[500], 4);
        Assert.Equal(21f, lap.ElapsedTime[^1]);
    }

    [Fact]
    public void Waiting_near_the_finish_does_not_spread_the_wait_over_earlier_corners()
    {
        var samples = Enumerable.Range(0, 100).Select(i => Sample(100 + i * 0.16, i / 100f)).ToList();
        samples.Add(Sample(125.84, 0.99f));
        samples.Add(Sample(125.984, 0.999f));
        var lap = LapResampler.Resample(1, samples, 0, 0, 26f, bins: 1001);

        Assert.True(lap.IsFullLap);
        Assert.Equal(8f, lap.ElapsedTime[500], 4);
        Assert.Equal(25.84f, lap.ElapsedTime[990], 4);
        Assert.Equal(26f, lap.ElapsedTime[^1]);
    }

    [Fact]
    public void Stationary_finish_edge_uses_the_official_endpoint_without_extrapolation_overshoot()
    {
        var samples = Enumerable.Range(0, 100).Select(i => Sample(100 + i * 0.16, i / 100f)).ToList();
        samples.Add(Sample(125.84, 0.99f));
        var lap = LapResampler.Resample(1, samples, 0, 0, 26f, bins: 1001);

        Assert.Equal(8f, lap.ElapsedTime[500], 5);
        Assert.Equal(26f, lap.ElapsedTime[^1]);
        Assert.All(lap.ElapsedTime, time => Assert.InRange(time, 0, 26f));
        for (var i = 1; i < lap.Bins; i++) Assert.True(lap.ElapsedTime[i] >= lap.ElapsedTime[i - 1]);
    }

    [Fact]
    public void Nearly_full_capture_can_be_explicitly_marked_partial()
    {
        var samples = FullLap(0.5).Samples.Where(s => s.LapDistPct is >= 0.02f and <= 0.98f).ToArray();
        Assert.True(LapTracker.CoversFullLap(samples));

        var partial = LapResampler.Resample(1, samples, 0, 0, 16f, isFullLap: false);
        Assert.False(partial.IsFullLap);
        Assert.Equal(samples[0].LapDistPct, partial.CoverageStartPct);
        Assert.Equal(samples[^1].LapDistPct, partial.CoverageEndPct);
        Assert.Throws<ArgumentException>(() => new LiveDelta(partial, 1, "partial"));
    }

    [Fact]
    public void A_full_lap_flag_does_not_invent_missing_sample_coverage()
    {
        var samples = FullLap(0.5).Samples.Where(s => s.LapDistPct >= 0.5f).ToArray();
        var lap = LapResampler.Resample(1, samples, 0, 0, 16f, isFullLap: true);
        Assert.False(lap.IsFullLap);
        Assert.True(lap.CoverageStartPct >= 0.5f);
    }

    [Fact]
    public void Compatible_partial_laps_compare_only_their_recorded_coverage()
    {
        var samples = Enumerable.Range(20, 61).Select(i => Sample(100 + i * 0.16, i / 100f)).ToArray();
        var shifted = samples.Select(s => Sample(s.SessionTime + 500, s.LapDistPct)).ToArray();
        var first = LapResampler.Resample(1, samples, 0, 0, isFullLap: false);
        var second = LapResampler.Resample(2, shifted, 0, 0, isFullLap: false);

        Assert.True(LapResampler.AreCompatible(first, second));
        Assert.Equal(0.2f, first.CoverageStartPct);
        Assert.Equal(0.8f, first.CoverageEndPct);
        Assert.Equal(9.6f, first.ElapsedTime[^1], 5);
        Assert.All(DeltaAnalyzer.Compare(first, second).CumulativeDelta,
            value => Assert.InRange(Math.Abs(value), 0, 0.00001f));
        Assert.All(ConsistencyAnalyzer.Compute(new[] { first, second })!.StdDevSpeed, value => Assert.Equal(0f, value));
    }

    [Fact]
    public void Partial_and_full_laps_are_rejected_by_comparison_consistency_and_csv()
    {
        var full = LapResampler.Resample(1, FullLap(0.5).Samples, 0, 0, 16f);
        var samples = FullLap(0.5).Samples.Where(s => s.LapDistPct >= 0.5f).ToArray();
        var partial = LapResampler.Resample(2, samples, 0, 0, isFullLap: false);

        Assert.False(LapResampler.AreCompatible(full, partial));
        Assert.Throws<ArgumentException>(() => DeltaAnalyzer.Compare(full, partial));
        Assert.Throws<ArgumentException>(() => ConsistencyAnalyzer.Compute(new[] { full, partial }));
        Assert.Throws<ArgumentException>(() => CsvExporter.ExportMultiLap(new[] { ("full", full), ("partial", partial) }, full));
    }

    [Fact]
    public void Different_partial_coverage_is_rejected_even_when_bin_counts_match()
    {
        var first = LapResampler.Resample(1, Enumerable.Range(20, 61).Select(i => Sample(100 + i * 0.16, i / 100f)).ToArray(), 0, 0, isFullLap: false);
        var second = LapResampler.Resample(2, Enumerable.Range(30, 51).Select(i => Sample(200 + i * 0.16, i / 100f)).ToArray(), 0, 0, isFullLap: false);

        Assert.False(LapResampler.AreCompatible(first, second));
        Assert.Throws<ArgumentException>(() => DeltaAnalyzer.Compare(first, second));
    }

    [Fact]
    public void Position_jumps_are_not_accepted_as_comparable_coverage()
    {
        var samples = new[] { Sample(100, 0.2f), Sample(101, 0.21f), Sample(102, 0.6f), Sample(103, 0.61f) };
        var lap = LapResampler.Resample(1, samples, 0, 0, isFullLap: false);

        Assert.False(lap.HasContinuousCoverage);
        Assert.False(LapResampler.AreCompatible(lap, lap));
        Assert.Throws<ArgumentException>(() => DeltaAnalyzer.Compare(lap, lap));
    }

    [Fact]
    public void Partial_crossing_of_the_line_is_rejected_instead_of_wrapping_its_grid()
    {
        var samples = new[] { Sample(100, 0.99f), Sample(101, 0.01f), Sample(102, 0.02f) };
        Assert.Throws<InvalidOperationException>(() => LapResampler.Resample(1, samples, 0, 0, isFullLap: false));
    }

    [Fact]
    public void Backwards_crossing_of_the_line_cannot_become_a_comparison_reference()
    {
        var samples = new List<TelemetrySample> { Sample(100, 0.01f), Sample(101, 0.99f), Sample(102, 0.01f) };
        for (var i = 2; i < 100; i++) samples.Add(Sample(102 + i * 0.16, i / 100f));

        Assert.Throws<InvalidOperationException>(() => LapResampler.Resample(1, samples, 0, 0, 16f));
    }

    [Fact]
    public void Delta_sync_uses_actual_partial_positions()
    {
        var firstSamples = Enumerable.Range(20, 61).Select(i => Sample(100 + i * 0.16, i / 100f)).ToArray();
        var secondSamples = Enumerable.Range(20, 61).Select(i => Sample(200 + i * 0.176, i / 100f)).ToArray();
        var first = LapResampler.Resample(1, firstSamples, 0, 0, bins: 1001, isFullLap: false);
        var second = LapResampler.Resample(2, secondSamples, 0, 0, bins: 1001, isFullLap: false);
        var delta = DeltaAnalyzer.Compare(first, second);

        var synced = DeltaAnalyzer.SyncAt(delta, 0.35f);
        Assert.Equal(0f, synced.CumulativeDelta[250], 5);
        var section = DeltaAnalyzer.SyncSection(delta, 0.35f, 0.5f);
        Assert.Equal(0f, section.CumulativeDelta[100]);
        Assert.Equal(0.24f, section.TotalDeltaSeconds, 4);
    }

    [Fact]
    public void Identical_endurance_laps_do_not_gain_float_timestamp_noise()
    {
        var samples = FullLap(0.501).Samples;
        var lateSamples = samples.Select(s => Sample(s.SessionTime + 86400, s.LapDistPct)).ToArray();
        var first = LapResampler.Resample(1, samples, 0, 0, 16f);
        var second = LapResampler.Resample(2, lateSamples, 0, 0, 16f);

        Assert.All(DeltaAnalyzer.Compare(first, second).CumulativeDelta,
            value => Assert.InRange(Math.Abs(value), 0, 0.00001f));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Csv_identifies_every_non_reference_lap_independent_of_load_order(int referenceIndex)
    {
        var samples = FullLap(0.501).Samples;
        var fast = LapResampler.Resample(1, samples, 0, 0, 16f);
        var slow = LapResampler.Resample(2, samples, 0, 0, 17f);
        var laps = new[] { ("fast", fast), ("slow", slow) };
        var csv = CsvExporter.ExportMultiLap(laps, laps[referenceIndex].Item2);
        var lines = csv.TrimEnd().Split('\n');
        var headers = lines[0].TrimEnd('\r').Split(',');
        var finalValues = lines[^1].TrimEnd('\r').Split(',');
        var comparedLabel = referenceIndex == 0 ? "slow" : "fast";

        Assert.Contains($"{comparedLabel}_Delta_vs_Ref", headers);
        Assert.DoesNotContain($"{laps[referenceIndex].Item1}_Delta_vs_Ref", headers);
        var deltaColumn = Array.IndexOf(headers, $"{comparedLabel}_Delta_vs_Ref");
        Assert.Equal(referenceIndex == 0 ? 1f : -1f, float.Parse(finalValues[deltaColumn], CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Csv_with_three_laps_exports_both_non_reference_deltas()
    {
        var samples = FullLap(0.501).Samples;
        var fast = LapResampler.Resample(1, samples, 0, 0, 16f);
        var reference = LapResampler.Resample(2, samples, 0, 0, 17f);
        var slow = LapResampler.Resample(3, samples, 0, 0, 18f);
        var lines = CsvExporter.ExportMultiLap(new[] { ("fast", fast), ("reference", reference), ("slow", slow) }, reference).TrimEnd().Split('\n');
        var headers = lines[0].TrimEnd('\r').Split(',');
        var values = lines[^1].TrimEnd('\r').Split(',');

        Assert.Equal(-1f, float.Parse(values[Array.IndexOf(headers, "fast_Delta_vs_Ref")], CultureInfo.InvariantCulture));
        Assert.Equal(1f, float.Parse(values[Array.IndexOf(headers, "slow_Delta_vs_Ref")], CultureInfo.InvariantCulture));
        Assert.DoesNotContain("reference_Delta_vs_Ref", headers);
    }
}
