using Pitwall.Core.Analysis;

namespace Pitwall.Core.TrackMaps;

/// <summary>Builds a track map from a recorded lap, for tracks without an imported KML.</summary>
public static class TrackMapBuilder
{
    /// <summary>
    /// Uses the lap's reconstructed path as the map, oriented like KML maps (start/finish at the
    /// bottom, heading up) and indexed by the lap's own track positions so cursor dots line up exactly.
    /// </summary>
    public static TrackMapData? FromLap(ResampledLap lap, string trackName, string trackConfig)
    {
        if (lap.Bins < 10 || !lap.IsFullLap || !LapResampler.AreCompatible(lap, lap)) return null;

        var points = new List<(double x, double y)>(lap.Bins);
        var pct = new List<double>(lap.Bins);
        for (var i = 0; i < lap.Bins; i++)
        {
            // Keep positions strictly increasing; TrackMapPositioner searches them in order.
            if (pct.Count > 0 && lap.LapDistPct[i] <= pct[^1]) continue;
            points.Add((lap.X[i], lap.Y[i]));
            pct.Add(lap.LapDistPct[i]);
        }
        if (points.Count < 10) return null;

        var span = Math.Max(Width(points, p => p.x), Width(points, p => p.y));
        if (span < 50) return null; // no usable motion (e.g. parked in the pits)

        points = KmlTrackParser.RotateForOrientation(points);
        var cx = points.Average(p => p.x);
        var cy = points.Average(p => p.y);

        return new TrackMapData
        {
            TrackName = trackName,
            TrackConfig = trackConfig,
            X = points.Select(p => p.x - cx).ToArray(),
            Y = points.Select(p => p.y - cy).ToArray(),
            CumulativePct = pct.ToArray(),
            StartFinishIndex = 0,
            CreatedUtc = DateTime.UtcNow,
            IsFromTelemetry = true
        };
    }

    private static double Width(List<(double x, double y)> points, Func<(double x, double y), double> axis)
        => points.Max(axis) - points.Min(axis);
}
