using Pitwall.App.Infrastructure;
using Pitwall.Core.Analysis;
using Pitwall.Core.Models;

namespace Pitwall.Tests;

public sealed class LapComparisonPolicyTests
{
    private static ResampledLap Trace(bool full = true) => new()
    {
        LapId = 1,
        Bins = 3,
        IsFullLap = full,
        LapDistPct = full ? new[] { 0f, 0.5f, 1f } : new[] { 0.2f, 0.5f, 0.8f },
        ElapsedTime = new[] { 0f, 5f, 10f },
        Speed = new[] { 50f, 50f, 50f },
        Throttle = new[] { 1f, 1f, 1f },
        Brake = new float[3], Steering = new float[3],
        Gear = new int[3], Rpm = new float[3], X = new float[3], Y = new float[3]
    };

    [Theory]
    [InlineData("bristol", "oval", true)]
    [InlineData("bristol", "road", false)]
    [InlineData("daytona", "oval", false)]
    public void Comparisons_require_the_same_track_layout(string track, string config, bool allowed)
    {
        var original = new Session { TrackName = "bristol", TrackConfig = "oval", CarPath = "mustang" };
        var other = new Session { TrackName = track, TrackConfig = config, CarPath = "camaro" };
        var error = LapComparisonPolicy.Incompatibility(original, Trace(), other, Trace());
        Assert.Equal(allowed, error is null);
    }

    [Fact]
    public void A_full_and_partial_lap_cannot_be_overlaid_as_comparable_positions()
    {
        var session = new Session { TrackName = "bristol" };
        Assert.NotNull(LapComparisonPolicy.Incompatibility(session, Trace(), session, Trace(false)));
    }

    [Fact]
    public void A_completed_lap_endpoint_maps_to_the_last_UI_bin()
    {
        Assert.Equal(2, Pitwall.App.ViewModels.LapCompareViewModel.BinAtPct(Trace(), 1));
        Assert.Equal(1, Pitwall.App.ViewModels.LapCompareViewModel.BinAtPct(Trace(false), 0.5));
    }
}
