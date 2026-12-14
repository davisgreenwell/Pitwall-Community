using System.Runtime.InteropServices;

namespace Pitwall.Core.Models;

/// <summary>
/// A single telemetry sample captured from iRacing. Packed for binary serialization.
/// Layout is fixed and versioned via LapBlob header — do not reorder fields.
/// Size: 80 bytes per sample. At 60Hz × 90s lap ≈ 432KB uncompressed, ~100KB gzipped.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly struct TelemetrySample
{
    /// <summary>Session time in seconds (absolute, from iRacing SessionTime).</summary>
    public readonly double SessionTime;

    /// <summary>Time within the current lap in seconds (from LapCurrentLapTime).</summary>
    public readonly float LapTime;

    /// <summary>Normalized track position 0.0 to 1.0 (from LapDistPct).</summary>
    public readonly float LapDistPct;

    /// <summary>World latitude in degrees.</summary>
    public readonly double Lat;

    /// <summary>World longitude in degrees.</summary>
    public readonly double Lon;

    /// <summary>Altitude in meters.</summary>
    public readonly float Altitude;

    /// <summary>Ground speed in m/s.</summary>
    public readonly float Speed;

    /// <summary>Throttle input 0.0 to 1.0.</summary>
    public readonly float Throttle;

    /// <summary>Brake input 0.0 to 1.0.</summary>
    public readonly float Brake;

    /// <summary>Clutch input 0.0 to 1.0 (1.0 = engaged, 0.0 = disengaged in iRacing).</summary>
    public readonly float Clutch;

    /// <summary>Steering wheel angle in radians.</summary>
    public readonly float Steering;

    /// <summary>Current gear (-1 reverse, 0 neutral, 1+ forward).</summary>
    public readonly int Gear;

    /// <summary>Engine RPM.</summary>
    public readonly float Rpm;

    /// <summary>Yaw rate in rad/s (useful for spin detection).</summary>
    public readonly float YawRate;

    /// <summary>Lateral acceleration in m/s².</summary>
    public readonly float LatAccel;

    /// <summary>Longitudinal acceleration in m/s².</summary>
    public readonly float LonAccel;

    /// <summary>iRacing track location (see <see cref="Models.TrackSurface"/>).</summary>
    public readonly byte TrackSurface;

    /// <summary>Per-sample flags. Was a reserved byte in early captures, so old blobs read as None.</summary>
    public readonly SampleFlags Flags;

    /// <summary>Reserved bytes for future use without breaking binary layout.</summary>
    public readonly byte Reserved1;
    public readonly byte Reserved2;

    public bool OnPitRoad => (Flags & SampleFlags.OnPitRoad) != 0;

    /// <summary>In the pit lane, either from the OnPitRoad flag or the pit track-surface codes (old captures).</summary>
    public bool InPitArea => OnPitRoad
        || TrackSurface == (byte)Models.TrackSurface.InPitStall
        || TrackSurface == (byte)Models.TrackSurface.AproachingPits;

    public TelemetrySample(
        double sessionTime, float lapTime, float lapDistPct,
        double lat, double lon, float altitude,
        float speed, float throttle, float brake, float clutch, float steering,
        int gear, float rpm,
        float yawRate, float latAccel, float lonAccel,
        byte trackSurface, SampleFlags flags = SampleFlags.None)
    {
        SessionTime = sessionTime;
        LapTime = lapTime;
        LapDistPct = lapDistPct;
        Lat = lat;
        Lon = lon;
        Altitude = altitude;
        Speed = speed;
        Throttle = throttle;
        Brake = brake;
        Clutch = clutch;
        Steering = steering;
        Gear = gear;
        Rpm = rpm;
        YawRate = yawRate;
        LatAccel = latAccel;
        LonAccel = lonAccel;
        TrackSurface = trackSurface;
        Flags = flags;
        Reserved1 = 0;
        Reserved2 = 0;
    }
}

[Flags]
public enum SampleFlags : byte
{
    None = 0,
    OnPitRoad = 1 << 0
}
