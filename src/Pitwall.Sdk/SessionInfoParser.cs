namespace Pitwall.Sdk;

public static class SessionInfoParser
{
    public sealed class Info
    {
        public string TrackName { get; set; } = "";
        public string TrackConfig { get; set; } = "";
        public float TrackLengthKm { get; set; }
        public string CarPath { get; set; } = "";
        public string CarScreenName { get; set; } = "";
        public string DriverName { get; set; } = "";
        public int DriverIRating { get; set; }
        public string DriverLicense { get; set; } = "";
        public int PlayerCarIdx { get; set; }
        public List<float> SectorStartPcts { get; set; } = new();
    }

    public static Info Parse(string yaml)
    {
        var info = new Info();
        if (string.IsNullOrEmpty(yaml)) return info;

        var lines = yaml.Replace("\r\n", "\n").Split('\n');

        string? currentTopLevel = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            if (raw.Length == 0) continue;
            var trimmed = raw.TrimStart();
            var indent = raw.Length - trimmed.Length;

            if (indent == 0 && trimmed.EndsWith(':'))
            {
                currentTopLevel = trimmed[..^1];
                continue;
            }

            var colon = trimmed.IndexOf(':');
            if (colon <= 0) continue;
            var key = trimmed[..colon].Trim();
            var value = trimmed[(colon + 1)..].Trim();
            if (value.StartsWith('"') && value.EndsWith('"') && value.Length >= 2)
                value = value[1..^1];

            if (currentTopLevel == "WeekendInfo")
            {
                switch (key)
                {
                    case "TrackName": info.TrackName = value; break;
                    case "TrackConfigName": info.TrackConfig = value; break;
                    case "TrackLength":
                        var space = value.IndexOf(' ');
                        if (space > 0 && float.TryParse(value[..space], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var km))
                            info.TrackLengthKm = km;
                        break;
                }
            }
            else if (currentTopLevel == "DriverInfo")
            {
                if (key == "DriverCarIdx" && int.TryParse(value, out var idx)) info.PlayerCarIdx = idx;
            }
        }

        info = ExtractPlayerDriver(lines, info);
        info.SectorStartPcts = ExtractSectorStarts(lines);
        return info;
    }

    private static Info ExtractPlayerDriver(string[] lines, Info info)
    {
        var inDrivers = false;
        var inPlayer = false;
        var playerBlockIndent = -1;

        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            if (raw.Length == 0) continue;
            var trimmed = raw.TrimStart();
            var indent = raw.Length - trimmed.Length;

            if (indent == 0)
            {
                inDrivers = trimmed == "DriverInfo:";
                inPlayer = false;
                continue;
            }
            if (!inDrivers) continue;

            if (trimmed.StartsWith("- CarIdx:"))
            {
                var idxText = trimmed["- CarIdx:".Length..].Trim();
                inPlayer = int.TryParse(idxText, out var idx) && idx == info.PlayerCarIdx;
                playerBlockIndent = indent;
                continue;
            }

            if (inPlayer && indent > playerBlockIndent)
            {
                var colon = trimmed.IndexOf(':');
                if (colon <= 0) continue;
                var key = trimmed[..colon].Trim();
                var value = trimmed[(colon + 1)..].Trim();
                if (value.StartsWith('"') && value.EndsWith('"') && value.Length >= 2)
                    value = value[1..^1];

                switch (key)
                {
                    case "CarPath": info.CarPath = value; break;
                    case "CarScreenName": info.CarScreenName = value; break;
                    case "UserName": info.DriverName = value; break;
                    case "IRating": if (int.TryParse(value, out var ir)) info.DriverIRating = ir; break;
                    case "LicString": info.DriverLicense = value; break;
                }
            }
            else if (inPlayer && indent <= playerBlockIndent && !trimmed.StartsWith("- "))
            {
                inPlayer = false;
            }
        }
        return info;
    }

    /// <summary>
    /// The SessionType text (e.g. "Practice", "Lone Qualify", "Race", "Offline Testing") of the
    /// session with the given SessionNum, from the SessionInfo.Sessions list. Empty if not found.
    /// </summary>
    public static string GetSessionTypeName(string yaml, int sessionNum)
    {
        if (string.IsNullOrEmpty(yaml)) return "";
        var inSessionInfo = false;
        int? current = null;
        foreach (var raw in yaml.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.Length == 0) continue;
            var trimmed = raw.TrimStart();
            if (raw.Length == trimmed.Length)
            {
                inSessionInfo = trimmed == "SessionInfo:";
                continue;
            }
            if (!inSessionInfo) continue;

            if (trimmed.StartsWith("- SessionNum:"))
            {
                current = int.TryParse(trimmed["- SessionNum:".Length..].Trim(), out var num) ? num : null;
            }
            else if (current == sessionNum && trimmed.StartsWith("SessionType:"))
            {
                var value = trimmed["SessionType:".Length..].Trim();
                return value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value;
            }
        }
        return "";
    }

    private static List<float> ExtractSectorStarts(string[] lines)
    {
        var result = new List<float>();
        var inSectors = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            if (raw.Length == 0) continue;
            var trimmed = raw.TrimStart();
            var indent = raw.Length - trimmed.Length;

            if (indent == 0)
            {
                inSectors = trimmed == "SplitTimeInfo:";
                continue;
            }
            if (!inSectors) continue;

            if (trimmed.StartsWith("SectorStartPct:"))
            {
                var v = trimmed["SectorStartPct:".Length..].Trim();
                if (float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var p))
                    result.Add(p);
            }
        }
        return result;
    }
}
