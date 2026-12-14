namespace Pitwall.DemoData;

/// <summary>A piece of track: a straight (Radius 0) or a constant-radius corner turning Degrees (positive = left).</summary>
public readonly record struct Segment(double Length, double Radius, double Degrees)
{
    public static Segment Straight(double length) => new(length, 0, 0);
    public static Segment Left(double radius, double degrees) => new(radius * degrees * Math.PI / 180, radius, degrees);
    public static Segment Right(double radius, double degrees) => new(radius * degrees * Math.PI / 180, radius, -degrees);
    public bool IsCorner => Radius > 0;
    /// <summary>Signed curvature (1/m), positive turning left.</summary>
    public double Curvature => IsCorner ? Math.Sign(Degrees) / Radius : 0;
}

/// <summary>
/// A fictional circuit sampled every ~1 m: smoothed curvature, which corner each point belongs to,
/// sector boundaries, and where the pit lane runs. The start/finish line is at distance 0.
/// </summary>
public sealed class DemoTrack
{
    private const double SmoothingMeters = 24;

    public required string Name { get; init; }
    public required string Config { get; init; }
    public required float[] SectorStarts { get; init; }
    /// <summary>Multiplies the car's lateral grip (banking on ovals).</summary>
    public double GripScale { get; init; } = 1.0;
    public double PitSpeed { get; init; } = 20;
    public double PitEntryPct { get; init; } = 0.90;
    public double PitExitPct { get; init; } = 0.10;
    public double BoxPct { get; init; } = 0.03;

    public double Length { get; private set; }
    public double Ds { get; private set; }
    public int Points => Curvature.Length;
    public double[] Curvature { get; private set; } = [];
    /// <summary>Corner index at each point (raw geometry), or -1 on a straight.</summary>
    public int[] CornerAt { get; private set; } = [];
    /// <summary>The corner being approached (or driven through) at each point.</summary>
    public int[] NextCorner { get; private set; } = [];
    /// <summary>The corner most recently left (or being driven through) at each point.</summary>
    public int[] PrevCorner { get; private set; } = [];
    public double[] CornerStart { get; private set; } = [];
    public double[] CornerEnd { get; private set; } = [];
    public int CornerCount => CornerStart.Length;
    public double[] X { get; private set; } = [];
    public double[] Y { get; private set; } = [];

    /// <summary>
    /// Builds the track, lengthening or shortening the straights at <paramref name="closeA"/> and
    /// <paramref name="closeB"/> so the layout ends exactly where it starts (-1 when it already does).
    /// </summary>
    public DemoTrack Build(IReadOnlyList<Segment> layout, int closeA, int closeB)
    {
        var segments = layout.ToArray();
        var turn = segments.Sum(s => s.Degrees);
        if (Math.Abs(Math.Abs(turn) - 360) > 1e-6) throw new InvalidOperationException($"{Name} turns {turn}°, not 360°.");

        var (ex, ey) = EndPoint(segments);
        if (closeA < 0)
        {
            if (Math.Abs(ex) + Math.Abs(ey) > 0.5) throw new InvalidOperationException($"{Name} doesn't close.");
            return Sample(segments);
        }
        var ha = HeadingBefore(segments, closeA);
        var hb = HeadingBefore(segments, closeB);
        // Solve a·dirA + b·dirB = -error for the two length changes.
        var det = Math.Cos(ha) * Math.Sin(hb) - Math.Sin(ha) * Math.Cos(hb);
        if (Math.Abs(det) < 0.2) throw new InvalidOperationException($"{Name}: closing straights are nearly parallel.");
        var a = (-ex * Math.Sin(hb) + ey * Math.Cos(hb)) / det;
        var b = (-ey * Math.Cos(ha) + ex * Math.Sin(ha)) / det;
        segments[closeA] = Segment.Straight(segments[closeA].Length + a);
        segments[closeB] = Segment.Straight(segments[closeB].Length + b);
        if (segments[closeA].Length < 20 || segments[closeB].Length < 20)
            throw new InvalidOperationException($"{Name}: closing the layout needs a straight shorter than 20 m.");
        return Sample(segments);
    }

    private DemoTrack Sample(Segment[] segments)
    {
        Length = segments.Sum(s => s.Length);
        var n = (int)Math.Round(Length);
        Ds = Length / n;

        var raw = new double[n];
        var cornerAt = new int[n];
        var corners = new List<(double Start, double End)>();
        var segStart = 0.0;
        var seg = 0;
        var cornerIndex = segments[0].IsCorner ? 0 : -1;
        if (segments[0].IsCorner) corners.Add((0, segments[0].Length));
        for (var i = 0; i < n; i++)
        {
            var s = (i + 0.5) * Ds;
            while (seg < segments.Length - 1 && s >= segStart + segments[seg].Length)
            {
                segStart += segments[seg].Length;
                seg++;
                if (segments[seg].IsCorner)
                {
                    corners.Add((segStart, segStart + segments[seg].Length));
                    cornerIndex = corners.Count - 1;
                }
            }
            raw[i] = segments[seg].Curvature;
            cornerAt[i] = segments[seg].IsCorner ? cornerIndex : -1;
        }

        // A moving average stands in for the transition curves real corners have, and keeps the total turn.
        var half = (int)Math.Round(SmoothingMeters / Ds / 2);
        var smooth = new double[n];
        for (var i = 0; i < n; i++)
        {
            var sum = 0.0;
            for (var j = -half; j <= half; j++) sum += raw[((i + j) % n + n) % n];
            smooth[i] = sum / (2 * half + 1);
        }

        var next = new int[n];
        var prev = new int[n];
        var upcoming = cornerAt.First(c => c >= 0);
        for (var i = 2 * n - 1; i >= 0; i--)
        {
            var c = cornerAt[i % n];
            if (c >= 0) upcoming = c;
            if (i < n) next[i] = upcoming;
        }
        var last = cornerAt.Last(c => c >= 0);
        for (var i = 0; i < 2 * n; i++)
        {
            var c = cornerAt[i % n];
            if (c >= 0) last = c;
            if (i >= n) prev[i - n] = last;
        }

        var x = new double[n];
        var y = new double[n];
        var heading = 0.0;
        for (var i = 1; i < n; i++)
        {
            heading += smooth[i - 1] * Ds;
            x[i] = x[i - 1] + Math.Cos(heading) * Ds;
            y[i] = y[i - 1] + Math.Sin(heading) * Ds;
        }

        Curvature = smooth;
        CornerAt = cornerAt;
        NextCorner = next;
        PrevCorner = prev;
        CornerStart = corners.Select(c => c.Start).ToArray();
        CornerEnd = corners.Select(c => c.End).ToArray();
        X = x;
        Y = y;
        return this;
    }

    public int IndexAt(double lapDistance)
    {
        var d = lapDistance % Length;
        if (d < 0) d += Length;
        return Math.Min(Points - 1, (int)(d / Ds));
    }

    /// <summary>Track position (0..1) of the middle of a corner, for coach notes.</summary>
    public float CornerPct(int corner) => (float)((CornerStart[corner] + CornerEnd[corner]) / 2 / Length);

    private static (double X, double Y) EndPoint(IEnumerable<Segment> segments)
    {
        double x = 0, y = 0, h = 0;
        foreach (var s in segments)
        {
            if (!s.IsCorner)
            {
                x += s.Length * Math.Cos(h);
                y += s.Length * Math.Sin(h);
                continue;
            }
            var k = s.Curvature;
            var h1 = h + s.Length * k;
            x += (Math.Sin(h1) - Math.Sin(h)) / k;
            y += (Math.Cos(h) - Math.Cos(h1)) / k;
            h = h1;
        }
        return (x, y);
    }

    private static double HeadingBefore(IReadOnlyList<Segment> segments, int index)
    {
        var h = 0.0;
        for (var i = 0; i < index; i++) h += segments[i].Degrees * Math.PI / 180;
        return h;
    }
}
