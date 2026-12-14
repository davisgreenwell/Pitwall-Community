using System.Globalization;
using Microsoft.Data.Sqlite;
using Pitwall.Core.Models;

namespace Pitwall.Storage;

public sealed class SessionRepository
{
    private readonly PitwallDataRoot _root;

    public SessionRepository(PitwallDataRoot root) => _root = root;

    public long Insert(Session s)
    {
        using var conn = _root.OpenConnection();
        return Insert(s, conn, null);
    }

    internal long Insert(Session s, SqliteConnection conn, SqliteTransaction? transaction)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = @"
INSERT INTO sessions (session_guid, started_utc, ended_utc, track_name, track_config, track_length_m,
                      car_name, car_path, session_type, driver_name, driver_irating, driver_license, notes)
VALUES (@guid, @started, @ended, @track, @config, @length, @car, @carpath, @type, @driver, @ir, @lic, @notes);
SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("@guid", s.SessionGuid.ToString());
        cmd.Parameters.AddWithValue("@started", s.StartedUtc.ToString("o", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@ended", (object?)s.EndedUtc?.ToString("o", CultureInfo.InvariantCulture) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@track", s.TrackName);
        cmd.Parameters.AddWithValue("@config", s.TrackConfig);
        cmd.Parameters.AddWithValue("@length", s.TrackLengthMeters);
        cmd.Parameters.AddWithValue("@car", s.CarName);
        cmd.Parameters.AddWithValue("@carpath", s.CarPath);
        cmd.Parameters.AddWithValue("@type", (int)s.Type);
        cmd.Parameters.AddWithValue("@driver", s.DriverName);
        cmd.Parameters.AddWithValue("@ir", s.DriverIRating);
        cmd.Parameters.AddWithValue("@lic", s.DriverLicense);
        cmd.Parameters.AddWithValue("@notes", s.Notes);
        s.Id = (long)(cmd.ExecuteScalar() ?? 0L);
        return s.Id;
    }

    public void UpdateEndTime(long sessionId, DateTime endedUtc)
    {
        using var conn = _root.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE sessions SET ended_utc = @ended WHERE id = @id";
        cmd.Parameters.AddWithValue("@ended", endedUtc.ToString("o", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@id", sessionId);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<Session> GetAll()
    {
        using var conn = _root.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM sessions ORDER BY started_utc DESC";
        using var reader = cmd.ExecuteReader();
        var results = new List<Session>();
        while (reader.Read()) results.Add(MapSession(reader));
        return results;
    }

    public Session? Get(long id)
    {
        using var conn = _root.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM sessions WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? MapSession(reader) : null;
    }

    /// <summary>Deletes a session, its laps and annotations (via cascade), and the laps' blob files.</summary>
    public void Delete(long sessionId)
    {
        var blobPaths = new List<string>();
        using var conn = _root.OpenConnection();
        using var transaction = conn.BeginTransaction();
        using (var select = conn.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT blob_path FROM laps WHERE session_id = @id";
            select.Parameters.AddWithValue("@id", sessionId);
            using var reader = select.ExecuteReader();
            while (reader.Read()) blobPaths.Add(reader.GetString(0));
        }
        using (var delete = conn.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM sessions WHERE id = @id";
            delete.Parameters.AddWithValue("@id", sessionId);
            delete.ExecuteNonQuery();
        }
        transaction.Commit();
        foreach (var path in blobPaths) _root.DeleteOrQueue(path);
    }

    /// <summary>Lap count and best valid lap time for every session, keyed by session id.</summary>
    public IReadOnlyDictionary<long, (int LapCount, float? BestValidTime)> GetLapSummaries()
    {
        using var conn = _root.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT session_id, COUNT(*), MIN(CASE WHEN validity = 0 AND lap_time >= 5 THEN lap_time END)
FROM laps GROUP BY session_id";
        using var reader = cmd.ExecuteReader();
        var results = new Dictionary<long, (int, float?)>();
        while (reader.Read())
            results[reader.GetInt64(0)] = (reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetFloat(2));
        return results;
    }

    /// <summary>Track length from any earlier session at this track/config, or 0 if unknown.</summary>
    public float GetKnownTrackLength(string trackName, string trackConfig)
    {
        using var conn = _root.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT track_length_m FROM sessions
WHERE track_name = @track AND track_config = @config AND track_length_m > 0 LIMIT 1";
        cmd.Parameters.AddWithValue("@track", trackName);
        cmd.Parameters.AddWithValue("@config", trackConfig);
        return cmd.ExecuteScalar() is double d ? (float)d : 0f;
    }

    internal static Session MapSession(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(r.GetOrdinal("id")),
        SessionGuid = Guid.Parse(r.GetString(r.GetOrdinal("session_guid"))),
        StartedUtc = DateTime.Parse(r.GetString(r.GetOrdinal("started_utc")), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        EndedUtc = r.IsDBNull(r.GetOrdinal("ended_utc")) ? null : DateTime.Parse(r.GetString(r.GetOrdinal("ended_utc")), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        TrackName = r.GetString(r.GetOrdinal("track_name")),
        TrackConfig = r.GetString(r.GetOrdinal("track_config")),
        TrackLengthMeters = r.GetFloat(r.GetOrdinal("track_length_m")),
        CarName = r.GetString(r.GetOrdinal("car_name")),
        CarPath = r.GetString(r.GetOrdinal("car_path")),
        Type = (SessionType)r.GetInt32(r.GetOrdinal("session_type")),
        DriverName = r.GetString(r.GetOrdinal("driver_name")),
        DriverIRating = r.GetInt32(r.GetOrdinal("driver_irating")),
        DriverLicense = r.GetString(r.GetOrdinal("driver_license")),
        Notes = r.GetString(r.GetOrdinal("notes"))
    };
}

public sealed class LapRepository
{
    private readonly PitwallDataRoot _root;

    public LapRepository(PitwallDataRoot root) => _root = root;
    public PitwallDataRoot Root => _root;

    public IReadOnlyList<(Lap Lap, string Driver)> Candidates(Session session, bool currentOnly, bool marked)
    {
        using var db = _root.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT l.*, s.driver_name FROM laps l JOIN sessions s ON l.session_id = s.id
            WHERE s.track_name = $track AND s.track_config = $config AND s.car_path = $car
              AND (($marked = 1 AND l.is_reference = 1) OR ($marked = 0 AND l.validity=0 AND l.lap_time >= 5
                AND (($current = 1 AND s.id = $id) OR ($current = 0 AND s.session_type <> 7 AND s.driver_name = $driver))))
            ORDER BY l.lap_time, l.id
            """;
        cmd.Parameters.AddWithValue("$track", session.TrackName);
        cmd.Parameters.AddWithValue("$config", session.TrackConfig);
        cmd.Parameters.AddWithValue("$car", session.CarPath);
        cmd.Parameters.AddWithValue("$driver", session.DriverName);
        cmd.Parameters.AddWithValue("$id", session.Id);
        cmd.Parameters.AddWithValue("$current", currentOnly);
        cmd.Parameters.AddWithValue("$marked", marked);
        using var r = cmd.ExecuteReader();
        var rows = new List<(Lap, string)>();
        while (r.Read()) rows.Add((Map(r), r.GetString(r.GetOrdinal("driver_name"))));
        return rows;
    }

    public long Insert(Lap lap)
    {
        using var conn = _root.OpenConnection();
        return Insert(lap, conn, null);
    }

    internal long Insert(Lap lap, SqliteConnection conn, SqliteTransaction? transaction)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = @"
INSERT INTO laps (session_id, lap_number, lap_time, validity, captured_utc, sector_times,
                  sample_count, avg_speed, max_speed, blob_path, label, is_reference, timing_version, details)
VALUES (@session, @num, @time, @valid, @captured, @sectors, @count, @avg, @max, @blob, @label, @ref, @timing, @details);
SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("@session", lap.SessionId);
        cmd.Parameters.AddWithValue("@num", lap.LapNumber);
        cmd.Parameters.AddWithValue("@time", lap.LapTimeSeconds);
        cmd.Parameters.AddWithValue("@valid", (int)lap.Validity);
        cmd.Parameters.AddWithValue("@captured", lap.CapturedUtc.ToString("o", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@sectors", string.Join(',', lap.SectorTimes.Select(s => s.ToString("G9", CultureInfo.InvariantCulture))));
        cmd.Parameters.AddWithValue("@count", lap.SampleCount);
        cmd.Parameters.AddWithValue("@avg", lap.AvgSpeedMps);
        cmd.Parameters.AddWithValue("@max", lap.MaxSpeedMps);
        cmd.Parameters.AddWithValue("@blob", lap.BlobPath);
        cmd.Parameters.AddWithValue("@label", (object?)lap.Label ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ref", lap.IsReference ? 1 : 0);
        cmd.Parameters.AddWithValue("@timing", PitwallDataRoot.CurrentTimingVersion);
        cmd.Parameters.AddWithValue("@details", System.Text.Json.JsonSerializer.Serialize(lap.Details));
        lap.Id = (long)(cmd.ExecuteScalar() ?? 0L);
        return lap.Id;
    }

    public IReadOnlyList<Lap> GetForSession(long sessionId)
    {
        using var conn = _root.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM laps WHERE session_id = @id ORDER BY lap_number";
        cmd.Parameters.AddWithValue("@id", sessionId);
        using var reader = cmd.ExecuteReader();
        var results = new List<Lap>();
        while (reader.Read()) results.Add(Map(reader));
        return results;
    }

    public Lap? Get(long id)
    {
        using var conn = _root.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM laps WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? Map(reader) : null;
    }

    /// <summary>Returns the fastest valid lap across all sessions for a track/car combo.</summary>
    public Lap? GetFastestFor(string trackName, string trackConfig, string carPath)
    {
        using var conn = _root.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT l.* FROM laps l
JOIN sessions s ON s.id = l.session_id
WHERE s.track_name = @track AND s.track_config = @config AND s.car_path = @car AND s.session_type <> 7 AND l.validity = 0 AND l.lap_time >= 5
ORDER BY l.lap_time ASC LIMIT 1";
        cmd.Parameters.AddWithValue("@track", trackName);
        cmd.Parameters.AddWithValue("@config", trackConfig);
        cmd.Parameters.AddWithValue("@car", carPath);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? Map(reader) : null;
    }

    /// <summary>The fastest clean, timed lap already recorded in one session.</summary>
    public Lap? GetFastestForSession(long sessionId)
    {
        using var conn = _root.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM laps WHERE session_id = @session AND validity = 0 AND lap_time >= 5 ORDER BY lap_time, id LIMIT 1";
        cmd.Parameters.AddWithValue("@session", sessionId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? Map(reader) : null;
    }

    /// <summary>The lap marked as reference for a track/car combo, if any.</summary>
    public Lap? GetReferenceFor(string trackName, string trackConfig, string carPath)
    {
        using var conn = _root.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT l.* FROM laps l
JOIN sessions s ON s.id = l.session_id
WHERE s.track_name = @track AND s.track_config = @config AND s.car_path = @car AND l.is_reference = 1
ORDER BY l.captured_utc DESC LIMIT 1";
        cmd.Parameters.AddWithValue("@track", trackName);
        cmd.Parameters.AddWithValue("@config", trackConfig);
        cmd.Parameters.AddWithValue("@car", carPath);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? Map(reader) : null;
    }

    /// <summary>
    /// Marks or unmarks a lap as the reference for its track/car combo. Only one lap per combo
    /// can be the reference, so marking one clears any other.
    /// </summary>
    public void SetReference(long lapId, bool isReference)
    {
        using var conn = _root.OpenConnection();
        using var tx = conn.BeginTransaction();
        if (isReference)
        {
            using var clear = conn.CreateCommand();
            clear.Transaction = tx;
            clear.CommandText = @"
UPDATE laps SET is_reference = 0
WHERE is_reference = 1 AND session_id IN (
    SELECT s.id FROM sessions s
    JOIN sessions mine ON mine.id = (SELECT session_id FROM laps WHERE id = @id)
    WHERE s.track_name = mine.track_name AND s.track_config = mine.track_config AND s.car_path = mine.car_path)";
            clear.Parameters.AddWithValue("@id", lapId);
            clear.ExecuteNonQuery();
        }
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE laps SET is_reference = @r WHERE id = @id";
        cmd.Parameters.AddWithValue("@r", isReference ? 1 : 0);
        cmd.Parameters.AddWithValue("@id", lapId);
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    /// <summary>Deletes a lap, its annotations (via cascade), and its blob file.</summary>
    public void Delete(Lap lap)
    {
        using var conn = _root.OpenConnection();
        using var transaction = conn.BeginTransaction();
        string? blobPath;
        using (var select = conn.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT blob_path FROM laps WHERE id = @id";
            select.Parameters.AddWithValue("@id", lap.Id);
            blobPath = select.ExecuteScalar() as string;
        }
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "DELETE FROM laps WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", lap.Id);
        cmd.ExecuteNonQuery();
        transaction.Commit();
        if (blobPath is not null) _root.DeleteOrQueue(blobPath);
    }

    public void SetLabel(long lapId, string? label)
    {
        using var conn = _root.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE laps SET label = @l WHERE id = @id";
        cmd.Parameters.AddWithValue("@l", (object?)label ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@id", lapId);
        cmd.ExecuteNonQuery();
    }

    private static Lap Map(SqliteDataReader r)
    {
        var sectorText = r.GetString(r.GetOrdinal("sector_times"));
        var sectors = string.IsNullOrEmpty(sectorText)
            ? Array.Empty<float>()
            : sectorText.Split(',').Select(x => float.Parse(x, CultureInfo.InvariantCulture)).ToArray();

        return new Lap
        {
            Id = r.GetInt64(r.GetOrdinal("id")),
            SessionId = r.GetInt64(r.GetOrdinal("session_id")),
            LapNumber = r.GetInt32(r.GetOrdinal("lap_number")),
            LapTimeSeconds = r.GetFloat(r.GetOrdinal("lap_time")),
            Validity = (LapValidity)r.GetInt32(r.GetOrdinal("validity")),
            CapturedUtc = DateTime.Parse(r.GetString(r.GetOrdinal("captured_utc")), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            SectorTimes = sectors,
            Details = r["details"] is string json ? System.Text.Json.JsonSerializer.Deserialize<LapDetails>(json) ?? new() : new(),
            SampleCount = r.GetInt32(r.GetOrdinal("sample_count")),
            AvgSpeedMps = r.GetFloat(r.GetOrdinal("avg_speed")),
            MaxSpeedMps = r.GetFloat(r.GetOrdinal("max_speed")),
            BlobPath = r.GetString(r.GetOrdinal("blob_path")),
            Label = r.IsDBNull(r.GetOrdinal("label")) ? null : r.GetString(r.GetOrdinal("label")),
            IsReference = r.GetInt32(r.GetOrdinal("is_reference")) != 0
        };
    }
}
