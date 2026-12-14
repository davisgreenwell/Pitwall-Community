using System.Globalization;
using System.Text;
using Pitwall.Core.Analysis;
using Pitwall.Core.Models;

namespace Pitwall.Core.Export;

public static class CsvExporter
{
    /// <summary>Publishes a complete CSV without truncating an existing destination on failure.</summary>
    public static void WriteAtomic(string path, string contents)
    {
        var destination = Path.GetFullPath(path);
        var temp = Path.Combine(Path.GetDirectoryName(destination)!, $".pitwall-csv-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temp, contents, new UTF8Encoding(false));
            File.Move(temp, destination, overwrite: true);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Exports every captured sample in source order, without position resampling.</summary>
    public static string ExportSamples(IReadOnlyList<TelemetrySample> samples, string? header = null)
    {
        var sb = new StringBuilder(samples.Count * 200);
        if (header is not null) sb.AppendLine("# " + header.Replace('\r', ' ').Replace('\n', ' '));
        sb.AppendLine("SessionTime,LapTime,LapDistPct,Latitude,Longitude,Altitude_m,Speed_mps,Throttle,Brake,Clutch,Steering_rad,Gear,RPM,YawRate_radps,LatAccel_mps2,LonAccel_mps2,TrackSurface,Flags,OnPitRoad");
        foreach (var s in samples)
        {
            sb.AppendLine(string.Join(',', new[] {
                s.SessionTime.ToString("G17", CultureInfo.InvariantCulture), F(s.LapTime), F(s.LapDistPct),
                s.Lat.ToString("G17", CultureInfo.InvariantCulture), s.Lon.ToString("G17", CultureInfo.InvariantCulture),
                F(s.Altitude), F(s.Speed), F(s.Throttle), F(s.Brake), F(s.Clutch), F(s.Steering),
                s.Gear.ToString(CultureInfo.InvariantCulture), F(s.Rpm), F(s.YawRate), F(s.LatAccel), F(s.LonAccel),
                s.TrackSurface.ToString(CultureInfo.InvariantCulture), ((byte)s.Flags).ToString(CultureInfo.InvariantCulture),
                s.OnPitRoad ? "1" : "0" }));
        }
        return sb.ToString();
    }

    public static string ExportLap(ResampledLap lap, string? header = null)
    {
        var sb = new StringBuilder(lap.Bins * 120);
        if (header is not null) sb.AppendLine("# " + header.Replace('\r', ' ').Replace('\n', ' '));
        sb.AppendLine("LapDistPct,ElapsedTime,Speed_mps,Throttle,Brake,Steering_rad,Gear,RPM,X,Y");

        for (var i = 0; i < lap.Bins; i++)
        {
            sb.Append(F(lap.LapDistPct[i])); sb.Append(',');
            sb.Append(F(lap.ElapsedTime[i])); sb.Append(',');
            sb.Append(F(lap.Speed[i])); sb.Append(',');
            sb.Append(F(lap.Throttle[i])); sb.Append(',');
            sb.Append(F(lap.Brake[i])); sb.Append(',');
            sb.Append(F(lap.Steering[i])); sb.Append(',');
            sb.Append(lap.Gear[i].ToString(CultureInfo.InvariantCulture)); sb.Append(',');
            sb.Append(F(lap.Rpm[i])); sb.Append(',');
            sb.Append(F(lap.X[i])); sb.Append(',');
            sb.AppendLine(F(lap.Y[i]));
        }
        return sb.ToString();
    }

    public static string ExportMultiLap(IReadOnlyList<(string Label, ResampledLap Data)> laps, ResampledLap reference)
    {
        if (laps.Count == 0) return "";
        foreach (var (_, data) in laps) LapResampler.EnsureCompatible(reference, data);
        if (laps.Select(l => l.Label).Distinct(StringComparer.OrdinalIgnoreCase).Count() != laps.Count)
            laps = laps.Select((l, i) => ($"{i+1}_{l.Label}{(ReferenceEquals(l.Data, reference) ? "_REF" : "")}", l.Data)).ToArray();
        var bins = laps[0].Data.Bins;
        var sb = new StringBuilder(bins * 60 * laps.Count);
        // Identify the reference by the data object passed by the caller, rather than its load
        // position. Every other lap gets an explicitly named delta column.
        var comparedLaps = laps.Where(l => !ReferenceEquals(l.Data, reference)).ToArray();

        // Header
        sb.Append("LapDistPct");
        foreach (var (label, _) in laps)
        {
            foreach (var suffix in new[] { "Time", "Speed", "Throttle", "Brake", "Steering", "Gear" })
            {
                sb.Append(',');
                AppendHeader(sb, $"{label}_{suffix}");
            }
        }
        foreach (var (label, _) in comparedLaps)
        {
            sb.Append(',');
            AppendHeader(sb, $"{label}_Delta_vs_Ref");
        }
        sb.AppendLine();

        for (var i = 0; i < bins; i++)
        {
            sb.Append(F(laps[0].Data.LapDistPct[i]));
            foreach (var (_, data) in laps)
            {
                sb.Append(','); sb.Append(F(data.ElapsedTime[i]));
                sb.Append(','); sb.Append(F(data.Speed[i]));
                sb.Append(','); sb.Append(F(data.Throttle[i]));
                sb.Append(','); sb.Append(F(data.Brake[i]));
                sb.Append(','); sb.Append(F(data.Steering[i]));
                sb.Append(','); sb.Append(data.Gear[i].ToString(CultureInfo.InvariantCulture));
            }
            foreach (var (_, data) in comparedLaps)
            {
                var delta = data.ElapsedTime[i] - reference.ElapsedTime[i];
                sb.Append(','); sb.Append(F(delta));
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static void AppendHeader(StringBuilder sb, string value)
    {
        if (value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0) sb.Append(value);
        else sb.Append('"').Append(value.Replace("\"", "\"\"")).Append('"');
    }

    private static string F(float v) => v.ToString("G9", CultureInfo.InvariantCulture);
}
