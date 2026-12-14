using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Xml.Linq;

namespace Pitwall.Core.TrackMaps;

/// <summary>
/// A processed track map ready for rendering. Stored as JSON for reuse.
/// Coordinates are in a local 2D space (meters), rotated so start/finish is at the bottom.
/// </summary>
public sealed class TrackMapData
{
    public string TrackName { get; set; } = "";
    public string TrackConfig { get; set; } = "";

    /// <summary>X coordinates of the track center line, in order of racing direction.</summary>
    public double[] X { get; set; } = Array.Empty<double>();
    /// <summary>Y coordinates of the track center line.</summary>
    public double[] Y { get; set; } = Array.Empty<double>();

    /// <summary>Cumulative arc-length fraction (0..1) at each point. Used to map LapDistPct to position.</summary>
    public double[] CumulativePct { get; set; } = Array.Empty<double>();

    /// <summary>Index in X/Y where the start/finish line intersects the path.</summary>
    public int StartFinishIndex { get; set; }

    public DateTime CreatedUtc { get; set; }

    /// <summary>True when drawn from a recorded lap rather than imported from a KML.</summary>
    public bool IsFromTelemetry { get; set; }
}

public static class KmlTrackParser
{
    /// <summary>
    /// Parses a KML file containing:
    /// 1) A Placemark with a LineString or LinearRing for the track center line
    /// 2) A second Placemark with a LineString for the start/finish line
    /// 
    /// Convention: the first (longest) path is the track, the second (shortest) is S/F.
    /// </summary>
    public static TrackMapData Parse(string kmlPath, string trackName, string trackConfig)
    {
        var doc = XDocument.Load(kmlPath);
        var ns = doc.Root?.Name.Namespace ?? XNamespace.None;

        // Extract all coordinate strings from LineString and LinearRing elements
        var allPaths = new List<List<(double lat, double lon, double alt)>>();

        foreach (var coords in doc.Descendants(ns + "coordinates").Where(c => c.Parent?.Name == ns + "LineString" || c.Parent?.Name == ns + "LinearRing"))
        {
            var points = ParseCoordinates(coords.Value);
            if (points.Count >= 2)
                allPaths.Add(points);
        }

        if (allPaths.Count == 0)
            throw new InvalidDataException("No paths found in KML file.");

        // Sampling density does not determine path length: a detailed S/F line can have
        // more points than a sparse circuit. Select using projected physical length.
        allPaths.Sort((a, b) => PathLength(b).CompareTo(PathLength(a)));
        var trackPoints = allPaths[0];
        var sfLine = allPaths.Count > 1 ? allPaths[^1] : null;

        // Project lat/lon to local meters
        var originLat = trackPoints[0].lat;
        var originLon = trackPoints[0].lon;
        var projected = trackPoints.Select(p => Project(p.lat, p.lon, originLat, originLon)).ToList();

        // Find S/F intersection point on the track path
        int sfIndex = 0;
        if (sfLine is not null && sfLine.Count >= 2)
        {
            var sfA = Project(sfLine[0].lat, sfLine[0].lon, originLat, originLon);
            var sfB = Project(sfLine[^1].lat, sfLine[^1].lon, originLat, originLon);
            sfIndex = FindStartFinishIntersection(projected, sfA, sfB);
        }

        // Reorder a loop without duplicating its old endpoint in the middle of the path.
        if (sfIndex > 0)
        {
            if (Distance(projected[0], projected[^1]) > 0.01)
                throw new InvalidDataException("An interior start/finish line requires a closed track path.");
            projected.RemoveAt(projected.Count - 1);
            var reordered = new List<(double x, double y)>();
            for (var i = sfIndex; i < projected.Count; i++) reordered.Add(projected[i]);
            for (var i = 0; i <= sfIndex; i++) reordered.Add(projected[i]);
            projected = reordered;
            sfIndex = 0;
        }

        // Locate and preserve the actual S/F intersection before a spline can move the
        // centerline away from the short line supplied by the user.
        if (projected.Count < 100)
            projected = SmoothPath(projected, targetPoints: 500);

        // Rotate so the track direction at S/F is pointing upward (S/F at bottom)
        projected = RotateForOrientation(projected);

        // Center around origin
        var cx = projected.Average(p => p.x);
        var cy = projected.Average(p => p.y);
        projected = projected.Select(p => (p.x - cx, p.y - cy)).ToList();

        // Compute cumulative arc-length fractions
        var cumDist = ComputeCumulativeFractions(projected);

        var result = new TrackMapData
        {
            TrackName = trackName,
            TrackConfig = trackConfig,
            X = projected.Select(p => p.x).ToArray(),
            Y = projected.Select(p => p.y).ToArray(),
            CumulativePct = cumDist,
            StartFinishIndex = sfIndex,
            CreatedUtc = DateTime.UtcNow
        };
        Validate(result);
        return result;
    }

    /// <summary>Saves processed track map to JSON.</summary>
    public static void Save(TrackMapData data, string path)
    {
        Validate(data);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json);
    }

    /// <summary>Loads a previously saved track map.</summary>
    public static TrackMapData? Load(string path)
    {
        if (!File.Exists(path)) return null;
        var json = File.ReadAllText(path);
        var map = JsonSerializer.Deserialize<TrackMapData>(json);
        if (map is null) throw new InvalidDataException("The track map is empty.");
        Validate(map);
        return map;
    }

    /// <summary>Gets the storage path for a track+config combo.</summary>
    public static string GetStoragePath(string dataRoot, string trackName, string trackConfig)
    {
        var safeName = SanitizeFileName(trackName);
        var safeConfig = SanitizeFileName(trackConfig);
        var fileName = string.IsNullOrEmpty(safeConfig)
            ? $"{safeName}.json"
            : $"{safeName}_{safeConfig}.json";
        return Path.Combine(dataRoot, "TrackMaps", fileName);
    }

    /// <summary>Tries to load a track map for the given track+config.</summary>
    public static TrackMapData? TryLoadForTrack(string dataRoot, string trackName, string trackConfig)
    {
        var path = GetStoragePath(dataRoot, trackName, trackConfig);
        var map = Load(path);
        if (map is not null && (!string.Equals(map.TrackName, trackName, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(map.TrackConfig, trackConfig, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The cached map belongs to a different track layout.");
        return map;
    }

    /// <summary>Rejects malformed cached maps before the UI indexes or renders their arrays.</summary>
    public static void Validate(TrackMapData map)
    {
        if (map.X is null || map.Y is null || map.CumulativePct is null || map.X.Length < 2
            || map.Y.Length != map.X.Length || map.CumulativePct.Length != map.X.Length)
            throw new InvalidDataException("Track map coordinate and position arrays must have matching lengths.");
        if (map.StartFinishIndex < 0 || map.StartFinishIndex >= map.X.Length
            || map.CumulativePct[0] != 0 || map.CumulativePct[^1] != 1)
            throw new InvalidDataException("Track map positions must span 0..1 and identify a valid start/finish point.");
        for (var i = 0; i < map.X.Length; i++)
        {
            if (!double.IsFinite(map.X[i]) || !double.IsFinite(map.Y[i]) || !double.IsFinite(map.CumulativePct[i])
                || map.CumulativePct[i] is < 0 or > 1 || (i > 0 && map.CumulativePct[i] < map.CumulativePct[i - 1]))
                throw new InvalidDataException("Track map coordinates must be finite and positions must be ordered.");
        }
        if (map.X.Max() == map.X.Min() && map.Y.Max() == map.Y.Min())
            throw new InvalidDataException("The track map has no usable path length.");
    }

    // ---- Internals ----

    private static List<(double lat, double lon, double alt)> ParseCoordinates(string text)
    {
        var result = new List<(double, double, double)>();
        var entries = text.Trim().Split(new[] { ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var entry in entries)
        {
            var parts = entry.Split(',');
            if (parts.Length >= 2)
            {
                var lon = double.Parse(parts[0], CultureInfo.InvariantCulture);
                var lat = double.Parse(parts[1], CultureInfo.InvariantCulture);
                var alt = parts.Length >= 3 ? double.Parse(parts[2], CultureInfo.InvariantCulture) : 0;
                if (!double.IsFinite(lat) || !double.IsFinite(lon) || !double.IsFinite(alt)
                    || lat is < -90 or > 90 || lon is < -180 or > 180)
                    throw new InvalidDataException("KML coordinates must contain finite, valid latitude and longitude.");
                if (result.Count == 0 || result[^1].Item1 != lat || result[^1].Item2 != lon) result.Add((lat, lon, alt));
            }
        }
        return result;
    }

    private static double PathLength(List<(double lat, double lon, double alt)> points)
    {
        var origin = points[0];
        var projected = points.Select(p => Project(p.lat, p.lon, origin.lat, origin.lon)).ToArray();
        var length = 0.0;
        for (var i = 1; i < projected.Length; i++) length += Distance(projected[i - 1], projected[i]);
        return length;
    }

    private static double Distance((double x, double y) a, (double x, double y) b) => Math.Sqrt(Math.Pow(a.x - b.x, 2) + Math.Pow(a.y - b.y, 2));

    private static (double x, double y) Project(double lat, double lon, double originLat, double originLon)
    {
        const double R = 6_378_137.0;
        var dLat = (lat - originLat) * Math.PI / 180.0;
        var dLon = (lon - originLon) * Math.PI / 180.0;
        var meanLat = (lat + originLat) * 0.5 * Math.PI / 180.0;
        return (dLon * Math.Cos(meanLat) * R, dLat * R);
    }

    private static List<(double x, double y)> SmoothPath(List<(double x, double y)> points, int targetPoints)
    {
        // Catmull-Rom spline interpolation to add smoothness
        var result = new List<(double x, double y)>();
        var n = points.Count;
        var segmentsPerPair = Math.Max(1, targetPoints / Math.Max(1, n - 1));

        for (var i = 0; i < n - 1; i++)
        {
            var p0 = points[Math.Max(0, i - 1)];
            var p1 = points[i];
            var p2 = points[Math.Min(n - 1, i + 1)];
            var p3 = points[Math.Min(n - 1, i + 2)];

            for (var j = 0; j < segmentsPerPair; j++)
            {
                var t = (double)j / segmentsPerPair;
                var x = CatmullRom(p0.x, p1.x, p2.x, p3.x, t);
                var y = CatmullRom(p0.y, p1.y, p2.y, p3.y, t);
                result.Add((x, y));
            }
        }
        result.Add(points[^1]);
        return result;
    }

    private static double CatmullRom(double p0, double p1, double p2, double p3, double t)
    {
        var t2 = t * t;
        var t3 = t2 * t;
        return 0.5 * (
            2 * p1 +
            (-p0 + p2) * t +
            (2 * p0 - 5 * p1 + 4 * p2 - p3) * t2 +
            (-p0 + 3 * p1 - 3 * p2 + p3) * t3);
    }

    private static int FindStartFinishIntersection(List<(double x, double y)> path,
        (double x, double y) lineA, (double x, double y) lineB)
    {
        static double Cross((double x, double y) a, (double x, double y) b) => a.x * b.y - a.y * b.x;
        var sf = (x: lineB.x - lineA.x, y: lineB.y - lineA.y);
        var hits = new List<(int segment, double fraction, (double x, double y) point)>();
        for (var i = 0; i < path.Count - 1; i++)
        {
            var edge = (x: path[i + 1].x - path[i].x, y: path[i + 1].y - path[i].y);
            var offset = (x: lineA.x - path[i].x, y: lineA.y - path[i].y);
            var denominator = Cross(edge, sf);
            if (Math.Abs(denominator) < 1e-9) continue;
            var t = Cross(offset, sf) / denominator;
            var u = Cross(offset, edge) / denominator;
            if (t is < 0 or > 1 || u is < 0 or > 1) continue;
            var hit = (x: path[i].x + t * edge.x, y: path[i].y + t * edge.y);
            if (!hits.Any(h => Distance(h.point, hit) < 0.01)) hits.Add((i, t, hit));
        }
        if (hits.Count != 1) throw new InvalidDataException("The start/finish line must cross the track path once. Shorten or reposition that line in the KML.");
        var intersection = hits[0];
        if (intersection.fraction < 1e-9) return intersection.segment;
        if (intersection.fraction > 1 - 1e-9) return intersection.segment + 1;
        path.Insert(intersection.segment + 1, intersection.point);
        return intersection.segment + 1;
    }

    /// <summary>
    /// Rotates the path so that the tangent at point 0 (S/F) points upward,
    /// placing the start/finish at the bottom of the rendered image.
    /// </summary>
    internal static List<(double x, double y)> RotateForOrientation(List<(double x, double y)> points)
    {
        if (points.Count < 2) return points;

        // Tangent at start: direction from point 0 to point 1 (or a few points ahead for stability)
        var lookAhead = Math.Min(5, points.Count - 1);
        var dx = points[lookAhead].x - points[0].x;
        var dy = points[lookAhead].y - points[0].y;

        // We want this tangent to point upward (positive Y in screen = up for our render).
        // "Upward" in our coordinate system before flipping for screen is +Y.
        // Current angle of the tangent:
        var angle = Math.Atan2(dy, dx);
        // We want angle to be PI/2 (pointing up), so rotate by (PI/2 - angle)
        var rotation = Math.PI / 2 - angle;

        var cos = Math.Cos(rotation);
        var sin = Math.Sin(rotation);

        return points.Select(p => (
            x: p.x * cos - p.y * sin,
            y: p.x * sin + p.y * cos
        )).ToList();
    }

    private static double[] ComputeCumulativeFractions(List<(double x, double y)> points)
    {
        var n = points.Count;
        var cumDist = new double[n];
        cumDist[0] = 0;
        for (var i = 1; i < n; i++)
        {
            var dx = points[i].x - points[i - 1].x;
            var dy = points[i].y - points[i - 1].y;
            cumDist[i] = cumDist[i - 1] + Math.Sqrt(dx * dx + dy * dy);
        }
        var total = cumDist[^1];
        if (total > 0)
            for (var i = 0; i < n; i++) cumDist[i] /= total;
        return cumDist;
    }

    private static string SanitizeFileName(string name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.ToLowerInvariant().Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
    }
}

/// <summary>
/// Maps LapDistPct values to 2D positions on a processed TrackMapData.
/// </summary>
public static class TrackMapPositioner
{
    /// <summary>
    /// Returns the (x, y) position on the track for a given LapDistPct (0..1).
    /// Interpolates between the two nearest points based on cumulative arc length.
    /// </summary>
    public static (double x, double y) GetPosition(TrackMapData map, double lapDistPct)
    {
        var pct = Math.Clamp(lapDistPct, 0, 1);
        var cum = map.CumulativePct;
        if (cum.Length < 2) return (0, 0);

        // Find the segment containing this pct
        var idx = 0;
        for (var i = 0; i < cum.Length - 1; i++)
        {
            if (cum[i + 1] >= pct) { idx = i; break; }
            idx = i;
        }

        var segStart = cum[idx];
        var segEnd = cum[Math.Min(idx + 1, cum.Length - 1)];
        var segLen = segEnd - segStart;
        var t = segLen > 0 ? (pct - segStart) / segLen : 0;

        var x = map.X[idx] + (map.X[Math.Min(idx + 1, map.X.Length - 1)] - map.X[idx]) * t;
        var y = map.Y[idx] + (map.Y[Math.Min(idx + 1, map.Y.Length - 1)] - map.Y[idx]) * t;
        return (x, y);
    }

    /// <summary>
    /// Computes the bounding box of the track map data.
    /// </summary>
    public static (double minX, double maxX, double minY, double maxY) GetBounds(TrackMapData map)
    {
        double minX = double.MaxValue, maxX = double.MinValue;
        double minY = double.MaxValue, maxY = double.MinValue;
        for (var i = 0; i < map.X.Length; i++)
        {
            if (map.X[i] < minX) minX = map.X[i];
            if (map.X[i] > maxX) maxX = map.X[i];
            if (map.Y[i] < minY) minY = map.Y[i];
            if (map.Y[i] > maxY) maxY = map.Y[i];
        }
        return (minX, maxX, minY, maxY);
    }
}
