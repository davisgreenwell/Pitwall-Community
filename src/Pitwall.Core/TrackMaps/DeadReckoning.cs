using Pitwall.Core.Models;

namespace Pitwall.Core.TrackMaps;

/// <summary>
/// Reconstructs a lap's path from speed and yaw rate. iRacing's live telemetry has no GPS
/// (Lat/Lon are only written to .ibt files), so this is how Pitwall draws track maps.
/// </summary>
public static class DeadReckoning
{
    /// <summary>
    /// Integrates speed and yaw rate into a 2D path in meters, starting at (0, 0) heading along +X.
    /// When <paramref name="closeLoop"/> is set (a complete lap), two corrections are applied:
    /// the total heading change is rescaled to a whole number of turns (on banked corners the body
    /// yaw rate under-reads the heading change), and the leftover gap between the end and the start
    /// is spread along the path so the loop closes.
    /// </summary>
    public static (double[] X, double[] Y) Integrate(IReadOnlyList<TelemetrySample> samples, bool closeLoop)
    {
        var n = samples.Count;
        var x = new double[n];
        var y = new double[n];
        if (n < 2) return (x, y);

        var heading = new double[n];
        for (var i = 1; i < n; i++)
        {
            var dt = Dt(samples, i);
            heading[i] = heading[i - 1] + 0.5 * (samples[i].YawRate + samples[i - 1].YawRate) * dt;
        }

        if (closeLoop)
        {
            // Include the final step back to the line so the heading covers the whole lap.
            var total = heading[^1] + samples[^1].YawRate * Dt(samples, n - 1);
            var turns = Math.Round(total / (2 * Math.PI));
            var scale = turns != 0 && Math.Abs(total) > 1e-6 ? turns * 2 * Math.PI / total : 1.0;
            if (Math.Abs(scale - 1.0) < 0.25)
                for (var i = 0; i < n; i++) heading[i] *= scale;
        }

        for (var i = 1; i < n; i++)
        {
            var dt = Dt(samples, i);
            var v = 0.5 * (samples[i].Speed + samples[i - 1].Speed);
            var h = 0.5 * (heading[i] + heading[i - 1]);
            x[i] = x[i - 1] + v * Math.Cos(h) * dt;
            y[i] = y[i - 1] + v * Math.Sin(h) * dt;
        }

        if (closeLoop)
        {
            // Where the path would be one step after the last sample, i.e. back at the line.
            var dtEnd = Dt(samples, n - 1);
            var gapX = x[^1] + samples[^1].Speed * Math.Cos(heading[^1]) * dtEnd;
            var gapY = y[^1] + samples[^1].Speed * Math.Sin(heading[^1]) * dtEnd;

            var cumulative = new double[n];
            for (var i = 1; i < n; i++)
                cumulative[i] = cumulative[i - 1] + Math.Sqrt(Sq(x[i] - x[i - 1]) + Sq(y[i] - y[i - 1]));
            var length = cumulative[^1] + samples[^1].Speed * dtEnd;
            if (length > 0)
            {
                for (var i = 0; i < n; i++)
                {
                    var f = cumulative[i] / length;
                    x[i] -= gapX * f;
                    y[i] -= gapY * f;
                }
            }
        }

        return (x, y);
    }

    private static double Dt(IReadOnlyList<TelemetrySample> s, int i)
    {
        var dt = s[i].SessionTime - s[i - 1].SessionTime;
        // Paused/repeated simulator timestamps have no motion. A sparse capture still spans
        // its actual elapsed time; replacing either case with 1/60 s distorts the map.
        if (!double.IsFinite(dt) || dt < 0) throw new ArgumentException("Sample timestamps must be finite and ordered.");
        return dt;
    }

    private static double Sq(double v) => v * v;
}
