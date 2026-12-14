namespace Pitwall.Core.Models;

public enum SessionType
{
    Unknown = 0,
    Practice = 1,
    Qualifying = 2,
    Race = 3,
    TimeTrial = 4,
    Warmup = 5,
    TestSession = 6,
    Imported = 7
}

public enum LapValidity
{
    Valid = 0,
    InLap = 1,
    OutLap = 2,
    OffTrack = 3,
    Incident = 4,
    Spin = 5,
    InProgress = 6,
    Invalid = 7,
    /// <summary>Samples don't cover a full lap (started mid-lap, reset/tow, or truncated).</summary>
    Incomplete = 8
}

/// <summary>
/// iRacing's irsdk_TrkLoc values as stored in <see cref="TelemetrySample.TrackSurface"/>.
/// NotInWorld is -1 in iRacing, which wraps to 255 as a byte.
/// </summary>
public enum TrackSurface : byte
{
    OffTrack = 0,
    InPitStall = 1,
    AproachingPits = 2,
    OnTrack = 3,
    NotInWorld = 255
}

/// <summary>
/// A driving session — one connection to one track with one car.
/// All laps from a single "get in the car to get out" belong to the same session.
/// </summary>
public sealed class Session
{
    public long Id { get; set; }
    public Guid SessionGuid { get; set; } = Guid.NewGuid();
    public DateTime StartedUtc { get; set; }
    public DateTime? EndedUtc { get; set; }
    public string TrackName { get; set; } = "";
    public string TrackConfig { get; set; } = "";
    public float TrackLengthMeters { get; set; }
    public string CarName { get; set; } = "";
    public string CarPath { get; set; } = "";
    public SessionType Type { get; set; }
    public string DriverName { get; set; } = "";
    public int DriverIRating { get; set; }
    public string DriverLicense { get; set; } = "";
    public string Notes { get; set; } = "";
}

/// <summary>
/// Provenance of a displayed lap time. Older recordings have unknown provenance.
/// </summary>
public enum TimingSource { Unknown, Official, Estimated, Imported, Demo }

public sealed record LapDetails(TimingSource Source = TimingSource.Unknown, float? FuelUsed = null,
    float? FuelRemaining = null, float? TrackC = null, float? AirC = null,
    int? MissedTicks = null, double? LongestGap = null, string? SectorLayout = null, string? Warning = null);

public sealed class Lap
{
    public LapDetails Details { get; set; } = new();
    public long Id { get; set; }
    public long SessionId { get; set; }
    public int LapNumber { get; set; }
    public float LapTimeSeconds { get; set; }
    public LapValidity Validity { get; set; }
    public DateTime CapturedUtc { get; set; }

    /// <summary>Per-sector times in seconds. Count matches the track's sector count.</summary>
    public float[] SectorTimes { get; set; } = Array.Empty<float>();

    public int SampleCount { get; set; }
    public float AvgSpeedMps { get; set; }
    public float MaxSpeedMps { get; set; }

    /// <summary>Path (relative to the data root) of the binary blob containing samples.</summary>
    public string BlobPath { get; set; } = "";

    /// <summary>Optional user label — "clean lap", "brake test", etc.</summary>
    public string? Label { get; set; }

    /// <summary>Whether this is marked as the reference lap for its track/car combo.</summary>
    public bool IsReference { get; set; }
}

/// <summary>
/// A free-text coach annotation pinned to a point on a lap.
/// </summary>
public sealed class LapAnnotation
{
    public long Id { get; set; }
    public long LapId { get; set; }
    public float LapDistPct { get; set; }
    public string Text { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
}

/// <summary>
/// A pre-computed track map, built by averaging lat/lon across many laps for a track/config.
/// Stored once per track and reused for visualization.
/// </summary>
public sealed class TrackMap
{
    public long Id { get; set; }
    public string TrackName { get; set; } = "";
    public string TrackConfig { get; set; } = "";

    /// <summary>Reference lat/lon used as the projection origin.</summary>
    public double OriginLat { get; set; }
    public double OriginLon { get; set; }

    /// <summary>Projected X/Y coordinates in meters, indexed by track position.</summary>
    public float[] X { get; set; } = Array.Empty<float>();
    public float[] Y { get; set; } = Array.Empty<float>();

    /// <summary>Track position (0..1) for each X/Y pair.</summary>
    public float[] LapDistPct { get; set; } = Array.Empty<float>();

    public DateTime BuiltUtc { get; set; }
    public int SourceLapCount { get; set; }
}
