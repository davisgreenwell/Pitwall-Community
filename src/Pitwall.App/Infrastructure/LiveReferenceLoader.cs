using Pitwall.Core.Analysis;
using Pitwall.Core.Models;
using Pitwall.Storage;

namespace Pitwall.App.Infrastructure;

/// <summary>Loads the selected persisted reference and discards superseded asynchronous requests.</summary>
public sealed class LiveReferenceLoader
{
    private readonly LapRepository _laps;
    private readonly Func<Lap, Task<TelemetrySample[]>> _readSamples;
    private readonly object _gate = new();
    private int _revision;
    private Session? _session;
    private DeltaReference _mode;

    public LiveDelta? Reference { get; private set; }
    public string Description { get; private set; } = "Waiting for a session";

    public LiveReferenceLoader(LapRepository laps, Func<Lap, Task<TelemetrySample[]>> readSamples)
    {
        _laps = laps;
        _readSamples = readSamples;
    }

    public async Task<bool> ReloadAsync(Session session, DeltaReference mode,
        Lap? capturedLap = null, TelemetrySample[]? capturedSamples = null)
    {
        int revision;
        lock (_gate)
        {
            revision = ++_revision;
            if (!ReferenceEquals(session, _session) || mode != _mode)
            {
                Reference = null;
                Description = "Loading reference lap...";
            }
            _session = session;
            _mode = mode;
        }

        try
        {
            bool marked = mode == DeltaReference.MarkedReference;
            var candidates = _laps.Candidates(session, mode == DeltaReference.SessionBest, marked);
            var label = marked ? "Marked" : mode == DeltaReference.SessionBest ? "Session best" : "Personal best";
            var skipped = "";
            foreach (var (lap, driver) in candidates)
            {
                lock (_gate)
                {
                    if (revision != _revision) return false;
                    if (Reference?.ReferenceLapId == lap.Id && Reference.ReferenceLapTime == lap.LapTimeSeconds &&
                        capturedLap != null && skipped.Length == 0) return true;
                    Reference = null;
                    Description = "Loading reference lap...";
                }
                try
                {
                    var samples = capturedLap?.Id == lap.Id && capturedSamples is not null
                        ? capturedSamples : await _readSamples(lap);
                    var reference = Build(lap, samples, label);
                    return Apply(revision, reference,
                        $"{label} · L{lap.LapNumber}  {LapTimeConverter.FormatLapTime(lap.LapTimeSeconds)} · {driver} · {lap.CapturedUtc.ToLocalTime():MMM d} · {lap.Details.Source}{skipped}");
                }
                catch (Exception ex)
                {
                    if (skipped.Length == 0) skipped = $" · Skipped L{lap.LapNumber} ({ex.Message})";
                    if (marked) break;
                }
            }
            return Apply(revision, null, (marked ? "No usable marked reference" : "Waiting for a clean lap") + skipped);
        }
        catch (Exception ex)
        {
            return Apply(revision, null, $"Couldn't load reference lap: {ex.Message}");
        }
    }

    public static LiveDelta Build(Lap lap, TelemetrySample[] samples, string label)
    {
        var reason = LapQuality.Check(samples, lap.LapTimeSeconds, lap.SectorTimes, lap.Validity == LapValidity.Valid);
        if (reason != null || lap.Details.Warning != null || lap.Validity is LapValidity.Incomplete or LapValidity.InProgress)
            throw new System.IO.InvalidDataException(reason ?? lap.Details.Warning ?? "Incomplete lap");
        return new LiveDelta(LapResampler.Resample((int)lap.Id, samples, 0, 0, lap.LapTimeSeconds, isFullLap: true), lap.Id, label);
    }

    private bool Apply(int revision, LiveDelta? reference, string description)
    {
        lock (_gate)
        {
            if (revision != _revision) return false;
            Reference = reference;
            Description = description;
            return true;
        }
    }
}
