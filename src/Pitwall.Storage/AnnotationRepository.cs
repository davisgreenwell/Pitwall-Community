using System.Globalization;
using Microsoft.Data.Sqlite;
using Pitwall.Core.Models;

namespace Pitwall.Storage;

public sealed class AnnotationRepository
{
    private readonly PitwallDataRoot _root;

    public AnnotationRepository(PitwallDataRoot root) => _root = root;

    public long Insert(LapAnnotation a)
    {
        using var conn = _root.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
INSERT INTO lap_annotations (lap_id, lap_dist_pct, text, created_utc)
VALUES (@lap, @pct, @text, @created);
SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("@lap", a.LapId);
        cmd.Parameters.AddWithValue("@pct", a.LapDistPct);
        cmd.Parameters.AddWithValue("@text", a.Text);
        cmd.Parameters.AddWithValue("@created", a.CreatedUtc.ToString("o", CultureInfo.InvariantCulture));
        a.Id = (long)(cmd.ExecuteScalar() ?? 0L);
        return a.Id;
    }

    public IReadOnlyList<LapAnnotation> GetForLap(long lapId)
    {
        using var conn = _root.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM lap_annotations WHERE lap_id = @id ORDER BY lap_dist_pct";
        cmd.Parameters.AddWithValue("@id", lapId);
        using var reader = cmd.ExecuteReader();
        var results = new List<LapAnnotation>();
        while (reader.Read()) results.Add(Map(reader));
        return results;
    }

    public void Delete(long annotationId)
    {
        using var conn = _root.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM lap_annotations WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", annotationId);
        cmd.ExecuteNonQuery();
    }

    public void Update(long annotationId, string newText)
    {
        using var conn = _root.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE lap_annotations SET text = @text WHERE id = @id";
        cmd.Parameters.AddWithValue("@text", newText);
        cmd.Parameters.AddWithValue("@id", annotationId);
        cmd.ExecuteNonQuery();
    }

    private static LapAnnotation Map(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(r.GetOrdinal("id")),
        LapId = r.GetInt64(r.GetOrdinal("lap_id")),
        LapDistPct = r.GetFloat(r.GetOrdinal("lap_dist_pct")),
        Text = r.GetString(r.GetOrdinal("text")),
        CreatedUtc = DateTime.Parse(r.GetString(r.GetOrdinal("created_utc")),
            CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
    };
}
