using Pitwall.Core.Analysis;
using Pitwall.Core.Models;

namespace Pitwall.App.Infrastructure;

public static class LapComparisonPolicy
{
    public static string? Incompatibility(Session? existingSession, ResampledLap existing,
        Session? candidateSession, ResampledLap candidate)
    {
        if (existingSession is null || candidateSession is null
            || string.IsNullOrWhiteSpace(existingSession.TrackName) || string.IsNullOrWhiteSpace(candidateSession.TrackName))
            return "Both laps need track information before they can be compared.";
        if (!string.Equals(existingSession.TrackName, candidateSession.TrackName, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(existingSession.TrackConfig, candidateSession.TrackConfig, StringComparison.OrdinalIgnoreCase))
            return "These laps use different track layouts. Clear the loaded laps to inspect this lap.";
        if (!LapResampler.AreCompatible(existing, candidate))
            return "These laps cover different track positions. Compare complete laps or partial laps with matching coverage.";
        return null;
    }
}
