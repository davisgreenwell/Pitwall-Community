namespace Pitwall.Core.Analysis;

/// <summary>
/// Real-time delta against a reference lap: how far ahead or behind the reference you are
/// at your current track position. Positive = slower than the reference.
/// </summary>
public sealed class LiveDelta
{
    private readonly float[] _pct;
    private readonly float[] _time;

    public float ReferenceLapTime { get; }
    /// <summary>Display description of the reference, e.g. "All-time best · L12".</summary>
    public string Description { get; }
    public long ReferenceLapId { get; }

    public LiveDelta(ResampledLap reference, long referenceLapId, string description)
    {
        if (!reference.IsFullLap || !LapResampler.AreCompatible(reference, reference))
            throw new ArgumentException("A live reference must cover a complete, continuous lap.", nameof(reference));
        // Keep the strictly increasing run from the line onward so it can be binary searched
        // (skips any bins from just before the line if the lap's first sample was at 0.99x).
        var pct = new List<float>(reference.Bins);
        var time = new List<float>(reference.Bins);
        var i = 0;
        while (i < reference.Bins && reference.LapDistPct[i] > 0.5f) i++;
        for (; i < reference.Bins; i++)
        {
            if (pct.Count > 0 && reference.LapDistPct[i] <= pct[^1]) break;
            pct.Add(reference.LapDistPct[i]);
            time.Add(reference.ElapsedTime[i]);
        }
        _pct = pct.ToArray();
        _time = time.ToArray();
        ReferenceLapTime = reference.LapTimeSeconds;
        ReferenceLapId = referenceLapId;
        Description = description;
    }

    /// <summary>Reference elapsed time at a track position, interpolated.</summary>
    public float ReferenceTimeAt(float lapDistPct)
    {
        if (!float.IsFinite(lapDistPct) || lapDistPct is < 0 or > 1 || _pct.Length == 0) return float.NaN;
        if (lapDistPct <= _pct[0]) return _time[0];
        if (lapDistPct >= _pct[^1]) return _time[^1];

        var hi = Array.BinarySearch(_pct, lapDistPct);
        if (hi >= 0) return _time[hi];
        hi = ~hi;
        var lo = hi - 1;
        var t = (lapDistPct - _pct[lo]) / (_pct[hi] - _pct[lo]);
        return _time[lo] + (_time[hi] - _time[lo]) * t;
    }

    /// <summary>Delta in seconds for a lap that is <paramref name="elapsed"/> seconds in at <paramref name="lapDistPct"/>.</summary>
    public float DeltaAt(float lapDistPct, float elapsed) => elapsed - ReferenceTimeAt(lapDistPct);

    /// <summary>Projected lap time if the rest of the lap matches the reference.</summary>
    public float PredictedLapTime(float lapDistPct, float elapsed) => ReferenceLapTime + DeltaAt(lapDistPct, elapsed);
}
