using Microsoft.Data.Sqlite;
using Pitwall.Storage.Blobs;
using Pitwall.Core.Models;

namespace Pitwall.Storage;

public sealed record PracticeGoal(long Id, string Name, double Start, double End, string Goal);
public sealed record LibraryReport(int Sessions, int Laps, int Missing, int Unreadable, int Orphans, int Pending)
{
    public override string ToString() =>
        $"{Sessions} sessions · {Laps} laps\n{Missing} missing · {Unreadable} unreadable · {Orphans} unreferenced · {Pending} pending removal";
}

public sealed partial class PitwallDataRoot
{
    public void InsertRecording(Session session, IEnumerable<Lap> laps, string fingerprint)
    {
        using var db = OpenConnection();
        using var tx = db.BeginTransaction();
        new SessionRepository(this).Insert(session, db, tx);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO imports(hash,session_id) VALUES ($hash,$id)";
        cmd.Parameters.AddWithValue("$hash", fingerprint);
        cmd.Parameters.AddWithValue("$id", session.Id);
        cmd.ExecuteNonQuery();
        var repo = new LapRepository(this);
        foreach (var lap in laps) { lap.SessionId = session.Id; repo.Insert(lap, db, tx); }
        tx.Commit();
    }

    public static void ValidateExisting(string path)
    {
        if (!ContainsData(path)) throw new InvalidDataException("Select a completed Pitwall library.");
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(path, "pitwall.db"),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString()))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA quick_check";
            if (cmd.ExecuteScalar() as string != "ok") throw new InvalidDataException("Database integrity check failed.");
            cmd.CommandText = """
                SELECT s.id,session_guid,started_utc,ended_utc,track_name,track_config,track_length_m,
                    car_name,car_path,session_type,driver_name,driver_irating,driver_license,notes,
                    l.id,session_id,lap_number,lap_time,validity,captured_utc,sector_times,sample_count,
                    avg_speed,max_speed,blob_path,label,is_reference FROM sessions s JOIN laps l ON s.id=l.session_id LIMIT 0
                """;
            cmd.ExecuteNonQuery();
        }
        var root = new PitwallDataRoot(path);
        root.EnsureSchema();
        using var db = root.OpenConnection();
        using var tx = db.BeginTransaction();
        using var check = db.CreateCommand();
        check.Transaction = tx;
        check.CommandText = "UPDATE laps SET id=id WHERE 0";
        check.ExecuteNonQuery();
        tx.Rollback();
        var sessions = new SessionRepository(root).GetAll();
        var laps = new LapRepository(root);
        foreach (var session in sessions) _ = laps.GetForSession(session.Id);
    }

    public (int Sessions, int Laps) Counts()
    {
        using var db = OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT (SELECT count(*) FROM sessions), (SELECT count(*) FROM laps)";
        using var r = cmd.ExecuteReader();
        r.Read();
        return (r.GetInt32(0), r.GetInt32(1));
    }

    public List<PracticeGoal> Goals(Session session)
    {
        using var db = OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id,name,start,end,goal FROM goals WHERE track=$t AND layout=$c ORDER BY start";
        cmd.Parameters.AddWithValue("$t", session.TrackName);
        cmd.Parameters.AddWithValue("$c", session.TrackConfig);
        using var r = cmd.ExecuteReader();
        var result = new List<PracticeGoal>();
        while (r.Read()) result.Add(new(r.GetInt64(0), r.GetString(1), r.GetDouble(2), r.GetDouble(3), r.GetString(4)));
        return result;
    }

    public void SaveGoal(Session session, PracticeGoal section)
    {
        if (!(section.Start >= 0 && section.Start < section.End && section.End <= 1))
            throw new ArgumentException("Choose a range on the delta graph.");
        using var db = OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO goals(track,layout,name,start,end,goal) VALUES ($t,$c,$n,$a,$b,$g)";
        cmd.Parameters.AddWithValue("$t", session.TrackName);
        cmd.Parameters.AddWithValue("$c", session.TrackConfig);
        cmd.Parameters.AddWithValue("$n", section.Name);
        cmd.Parameters.AddWithValue("$a", section.Start);
        cmd.Parameters.AddWithValue("$b", section.End);
        cmd.Parameters.AddWithValue("$g", section.Goal);
        cmd.ExecuteNonQuery();
    }

    public void RemoveGoal(long id)
    {
        using var db = OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "DELETE FROM goals WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    // Keep a single undo snapshot. The original blob stays in place until the window expires.
    private const string ClearUndo = "DELETE FROM undo_notes; DELETE FROM undo_laps; DELETE FROM undo_sessions; DELETE FROM undo_imports; DELETE FROM undo_until;";
    public void Trash(long id, bool session)
    {
        using var db = OpenConnection();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$expiry", DateTime.UtcNow.AddMinutes(5).Ticks);
        var filter = session ? "session_id=$id" : "id=$id";
        cmd.CommandText = "INSERT OR IGNORE INTO cleanup SELECT blob_path FROM undo_laps;" + ClearUndo +
            (session ? "INSERT INTO undo_sessions SELECT * FROM sessions WHERE id=$id; INSERT INTO undo_imports SELECT * FROM imports WHERE session_id=$id;" : "") +
            $"INSERT INTO undo_laps SELECT * FROM laps WHERE {filter};" +
            "INSERT INTO undo_notes SELECT * FROM lap_annotations WHERE lap_id IN (SELECT id FROM undo_laps);" +
            "INSERT INTO undo_until VALUES ($expiry);" +
            (session ? "DELETE FROM sessions WHERE id=$id" : "DELETE FROM laps WHERE id=$id");
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    public bool Undo()
    {
        using var db = OpenConnection();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT expiry FROM undo_until";
        if (cmd.ExecuteScalar() is not long expiry || expiry <= DateTime.UtcNow.Ticks) return false;
        cmd.CommandText = """
            INSERT INTO sessions SELECT * FROM undo_sessions;
            INSERT INTO imports SELECT * FROM undo_imports;
            UPDATE undo_laps SET is_reference=0 WHERE EXISTS (
                SELECT 1 FROM laps l JOIN sessions s ON s.id=l.session_id JOIN sessions u ON u.id=undo_laps.session_id
                WHERE l.is_reference=1 AND s.track_name=u.track_name AND s.track_config=u.track_config AND s.car_path=u.car_path);
            INSERT INTO laps SELECT * FROM undo_laps;
            INSERT INTO lap_annotations SELECT * FROM undo_notes;
            """ + ClearUndo;
        cmd.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    internal void DeleteOrQueue(string path)
    {
        DeleteBlob(path);
        if (!File.Exists(ResolveBlobPath(path))) return;
        using var db = OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO cleanup VALUES ($p)";
        cmd.Parameters.AddWithValue("$p", path);
        cmd.ExecuteNonQuery();
    }

    public void PurgeExpired()
    {
        using var db = OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM cleanup UNION ALL SELECT 1 FROM undo_until WHERE expiry <= $now LIMIT 1";
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
        if (cmd.ExecuteScalar() is null) return;
        cmd.Parameters.Clear();
        using var tx = db.BeginTransaction();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT expiry FROM undo_until";
        if (cmd.ExecuteScalar() is long expiry && expiry <= DateTime.UtcNow.Ticks)
        {
            cmd.CommandText = "INSERT OR IGNORE INTO cleanup SELECT blob_path FROM undo_laps;" + ClearUndo;
            cmd.ExecuteNonQuery();
        }
        cmd.CommandText = "SELECT path FROM cleanup EXCEPT SELECT blob_path FROM laps EXCEPT SELECT blob_path FROM undo_laps";
        var paths = new List<string>();
        using (var r = cmd.ExecuteReader()) while (r.Read()) paths.Add(r.GetString(0));
        foreach (var path in paths)
        {
            DeleteBlob(path);
            if (File.Exists(ResolveBlobPath(path))) continue;
            cmd.CommandText = "DELETE FROM cleanup WHERE path=$p";
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("$p", path);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public async Task<LibraryReport> InspectAsync()
    {
        var counts = Counts();
        using var db = OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT blob_path,sample_count FROM laps";
        var rows = new List<(string Path, int Count)>();
        using (var r = cmd.ExecuteReader())
            while (r.Read()) rows.Add((Path.GetFullPath(ResolveBlobPath(r.GetString(0))), r.GetInt32(1)));
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int missing = 0, bad = 0;
        foreach (var (path, count) in rows)
        {
            known.Add(path);
            if (!IsContainedPath(RootPath, path) || HasLinkedAncestor(RootPath, path, true)) { bad++; continue; }
            if (!File.Exists(path)) { missing++; continue; }
            try { if ((await LapBlobCodec.ReadAsync(path).ConfigureAwait(false)).Length != count) bad++; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { bad++; }
        }
        cmd.CommandText = "SELECT blob_path FROM undo_laps UNION SELECT path FROM cleanup";
        var pending = 0;
        using (var r = cmd.ExecuteReader())
            while (r.Read()) { pending++; known.Add(Path.GetFullPath(ResolveBlobPath(r.GetString(0)))); }
        int orphans = EnumerateDataFiles(RootPath, BlobsPath).Count(f => f.EndsWith(".pwtb", StringComparison.OrdinalIgnoreCase) && !known.Contains(f));
        return new(counts.Sessions, counts.Laps, missing, bad, orphans, pending);
    }
}
