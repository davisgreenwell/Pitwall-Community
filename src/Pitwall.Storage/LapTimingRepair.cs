using Pitwall.Core.Capture;
using Pitwall.Core.Models;
using Pitwall.Storage.Blobs;
using Microsoft.Data.Sqlite;

namespace Pitwall.Storage;

/// <summary>
/// One-time fix for laps recorded before timing version 1. Those laps were saved with iRacing's
/// LapLastLapTime read on the crossing tick, which is still the previous lap's time, and their
/// status used the old (off-by-one) track-surface codes. Both are recalculated from the lap's samples.
/// </summary>
public static class LapTimingRepair
{
    public sealed record Result(int LapsRepaired, string? BackupPath);

    /// <summary>Two blobs are back-to-back when the gap between them is about one 60 Hz tick.</summary>
    private const double MaxAdjacentGapSeconds = 0.1;

    public static async Task<Result> RunAsync(PitwallDataRoot root)
    {
        var pending = LoadPending(root);
        if (pending.Count == 0) return new Result(0, null);

        string? backup = null;

        var repaired = 0;
        foreach (var session in pending.GroupBy(l => l.SessionId))
        {
            // Neighbouring laps of the session give the samples just before and after each line crossing.
            var laps = session.OrderBy(l => l.LapNumber).ToList();
            var samples = new TelemetrySample[]?[laps.Count];
            for (var i = 0; i < laps.Count; i++)
                if (laps[i].SessionType != SessionType.Imported)
                    samples[i] = await TryReadAsync(root.ResolveBlobPath(laps[i].BlobPath));

            var updates = new List<(long Id, float? Time, LapValidity? Validity)>();

            for (var i = 0; i < laps.Count; i++)
            {
                var lap = laps[i];
                if (!lap.NeedsRepair) continue;
                if (lap.SessionType == SessionType.Imported)
                {
                    // Shared metadata already supplied the time; local capture timing repair does not apply.
                    // The legacy share format also omitted incident history, so it cannot establish a clean lap.
                    updates.Add((lap.Id, null, lap.Validity == LapValidity.Valid ? LapValidity.Invalid : lap.Validity));
                    continue;
                }
                var own = samples[i];
                if (own is null || own.Length < 10)
                {
                    // A missing, locked, or truncated blob may become readable on a later startup.
                    continue;
                }

                var before = i > 0 && laps[i - 1].LapNumber == lap.LapNumber - 1 ? Adjacent(samples[i - 1], own, last: true) : null;
                var after = i + 1 < laps.Count && laps[i + 1].LapNumber == lap.LapNumber + 1 ? Adjacent(own, samples[i + 1], last: false) : null;

                var lapTime = LapTiming.EstimateLapTime(own, before, after);
                if (!float.IsFinite(lapTime) || lapTime < 0) continue;
                var complete = LapTracker.CoversFullLap(own);
                // Incident counts weren't stored, so keep an incident flag the old code set.
                var incidents = lap.Validity == LapValidity.Incident ? 1 : 0;
                var validity = LapTracker.DetermineValidity(own, complete, lapTime, incidents);

                updates.Add((lap.Id, lapTime, validity));
            }
            if (updates.Count == 0) continue;
            if (backup is null)
            {
                backup = Path.Combine(root.RootPath, $"pitwall.before-lap-repair-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.db");
                root.BackupDatabase(backup);
            }
            using var conn = root.OpenConnection();
            using var transaction = conn.BeginTransaction();
            foreach (var update in updates)
                MarkRepaired(conn, transaction, update.Id, update.Time, update.Validity);
            transaction.Commit();
            repaired += updates.Count;
        }

        return new Result(repaired, backup);
    }

    /// <summary>
    /// The sample on the far side of the line between two consecutive blobs, if they really are back-to-back.
    /// <paramref name="last"/> = true returns the earlier blob's last sample, otherwise the later blob's first.
    /// </summary>
    private static TelemetrySample? Adjacent(TelemetrySample[]? earlier, TelemetrySample[]? later, bool last)
    {
        if (earlier is not { Length: > 0 } || later is not { Length: > 0 }) return null;
        var gap = later[0].SessionTime - earlier[^1].SessionTime;
        if (gap <= 0 || gap > MaxAdjacentGapSeconds) return null;
        return last ? earlier[^1] : later[0];
    }

    private static async Task<TelemetrySample[]?> TryReadAsync(string path)
    {
        try { return await LapBlobCodec.ReadAsync(path); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return null; }
    }

    private sealed record PendingLap(long Id, long SessionId, int LapNumber, LapValidity Validity, string BlobPath,
        bool NeedsRepair, SessionType SessionType);

    private static List<PendingLap> LoadPending(PitwallDataRoot root)
    {
        using var conn = root.OpenConnection();
        using var cmd = conn.CreateCommand();
        // Include repaired neighbours so a retry can still interpolate the first/last crossing correctly.
        cmd.CommandText = @"
SELECT l.id, l.session_id, l.lap_number, l.validity, l.blob_path, l.timing_version, s.session_type
FROM laps l JOIN sessions s ON s.id = l.session_id
WHERE l.session_id IN (SELECT session_id FROM laps WHERE timing_version < @v)";
        cmd.Parameters.AddWithValue("@v", PitwallDataRoot.CurrentTimingVersion);
        using var reader = cmd.ExecuteReader();
        var result = new List<PendingLap>();
        while (reader.Read())
            result.Add(new PendingLap(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2),
                (LapValidity)reader.GetInt32(3), reader.GetString(4), reader.GetInt32(5) < PitwallDataRoot.CurrentTimingVersion,
                (SessionType)reader.GetInt32(6)));
        return result;
    }

    private static void MarkRepaired(SqliteConnection conn, SqliteTransaction transaction, long lapId, float? lapTime, LapValidity? validity)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = @"
UPDATE laps SET lap_time = COALESCE(@time, lap_time), validity = COALESCE(@valid, validity), timing_version = @v
WHERE id = @id";
        cmd.Parameters.AddWithValue("@time", (object?)lapTime ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@valid", validity is { } v ? (int)v : (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@v", PitwallDataRoot.CurrentTimingVersion);
        cmd.Parameters.AddWithValue("@id", lapId);
        cmd.ExecuteNonQuery();
    }
}
