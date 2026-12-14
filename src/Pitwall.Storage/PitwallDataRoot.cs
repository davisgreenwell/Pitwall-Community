using Microsoft.Data.Sqlite;

namespace Pitwall.Storage;

/// <summary>
/// Owns the SQLite connection string and bootstraps the schema on first run.
/// Data root also contains the lap blob directory.
/// </summary>
public sealed partial class PitwallDataRoot
{
    private const string IncompleteCopyFile = ".pitwall-copy-incomplete";
    private const string CopyStagingDirectory = ".pitwall-copy-stage";
    public string RootPath { get; }
    public string DatabasePath { get; }
    public string BlobsPath { get; }

    public PitwallDataRoot(string? rootOverride = null)
    {
        RootPath = rootOverride ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GreenDelta", "Pitwall");
        DatabasePath = Path.Combine(RootPath, "pitwall.db");
        BlobsPath = Path.Combine(RootPath, "laps");
        Directory.CreateDirectory(RootPath);
        Directory.CreateDirectory(BlobsPath);
    }

    /// <summary>Full path of a lap blob stored relative to the data root (absolute paths pass through).</summary>
    public string ResolveBlobPath(string blobPath) =>
        Path.IsPathRooted(blobPath) ? blobPath : Path.Combine(RootPath, blobPath);

    /// <summary>Deletes a lap blob if it lives inside this data root. Missing files are ignored.</summary>
    public void DeleteBlob(string blobPath)
    {
        try
        {
            var full = Path.GetFullPath(ResolveBlobPath(blobPath));
            var root = Path.GetFullPath(RootPath);
            if (!IsContainedPath(root, full) || HasLinkedAncestor(root, full)
                || !full.EndsWith(".pwtb", StringComparison.OrdinalIgnoreCase)) return;
            File.Delete(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { /* Blob cleanup is best effort after the database deletion has succeeded. */ }
    }

    /// <summary>True if a folder already holds a Pitwall database.</summary>
    public static bool ContainsData(string folder) => !ContainsIncompleteCopy(folder)
        && File.Exists(Path.Combine(folder, "pitwall.db"));

    /// <summary>An interrupted relocation must be retried from its original source before switching to it.</summary>
    public static bool ContainsIncompleteCopy(string folder) => File.Exists(Path.Combine(folder, IncompleteCopyFile));

    /// <summary>
    /// Copies the database (via SQLite's online backup, so it's consistent even mid-write) and all
    /// lap blobs and track maps into another folder. The source is left untouched.
    /// </summary>
    public void CopyTo(string targetRoot)
    {
        var sourceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(RootPath));
        targetRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetRoot));
        if (string.Equals(Path.TrimEndingDirectorySeparator(sourceRoot), Path.TrimEndingDirectorySeparator(targetRoot),
                StringComparison.OrdinalIgnoreCase) || IsContainedPath(sourceRoot, targetRoot))
            throw new IOException("Choose a data folder outside the current data folder.");
        if (ContainsData(targetRoot))
            throw new IOException("The destination already contains a usable Pitwall database.");
        if (HasLinkedAncestor(Path.GetPathRoot(targetRoot)!, targetRoot, includeLeaf: true))
            throw new IOException("Choose a destination without directory links so it cannot alias the source data folder.");
        Directory.CreateDirectory(targetRoot);
        var marker = Path.Combine(targetRoot, IncompleteCopyFile);
        if (File.Exists(marker))
        {
            if (!string.Equals(File.ReadAllText(marker), sourceRoot, StringComparison.OrdinalIgnoreCase))
                throw new IOException("This folder contains an unfinished copy from a different data folder.");
        }
        else
        {
            if (Directory.Exists(Path.Combine(targetRoot, CopyStagingDirectory)))
                throw new IOException("An unrelated staging folder exists here. Choose an empty destination.");
            var temporaryMarker = Path.Combine(targetRoot, $".pitwall-copy-marker-{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllText(temporaryMarker, sourceRoot);
                File.Move(temporaryMarker, marker);
            }
            finally
            {
                if (File.Exists(temporaryMarker)) File.Delete(temporaryMarker);
            }
        }

        var staging = Path.Combine(targetRoot, CopyStagingDirectory);
        if (!IsContainedPath(targetRoot, staging) || HasLinkedAncestor(targetRoot, staging, includeLeaf: true))
            throw new IOException("The staging folder must be inside the destination without directory links.");
        if (Directory.Exists(staging))
        {
            // Validate the old private staging tree before deleting it, without following any links.
            foreach (var unused in EnumerateDataFiles(staging, staging)) { }
            Directory.Delete(staging, recursive: true);
        }
        Directory.CreateDirectory(staging);
        var stagedDatabase = Path.Combine(staging, "pitwall.db");
        BackupDatabase(stagedDatabase);

        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sub in new[] { "TrackMaps" })
        {
            var from = Path.Combine(sourceRoot, sub);
            if (!Directory.Exists(from)) continue;
            foreach (var file in EnumerateDataFiles(sourceRoot, from))
                files.Add(Path.GetRelativePath(sourceRoot, file));
        }
        using (var snapshot = new SqliteConnection(new SqliteConnectionStringBuilder
               { DataSource = stagedDatabase, Pooling = false }.ToString()))
        {
            snapshot.Open();
            using var select = snapshot.CreateCommand();
            select.CommandText = "PRAGMA journal_mode=DELETE;";
            select.ExecuteNonQuery();
            select.CommandText = "DELETE FROM undo_notes; DELETE FROM undo_laps; DELETE FROM undo_sessions; DELETE FROM undo_imports; DELETE FROM undo_until; DELETE FROM cleanup;";
            select.ExecuteNonQuery();
            select.CommandText = "SELECT id, blob_path FROM laps";
            var blobRows = new List<(long Id, string Path)>();
            using (var reader = select.ExecuteReader())
                while (reader.Read()) blobRows.Add((reader.GetInt64(0), reader.GetString(1)));
            using var transaction = snapshot.BeginTransaction();
            foreach (var row in blobRows)
            {
                var sourcePath = Path.GetFullPath(ResolveBlobPath(row.Path));
                if (!IsContainedPath(sourceRoot, sourcePath) || !sourcePath.EndsWith(".pwtb", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("A stored telemetry path is outside the source data folder.");
                var relative = Path.GetRelativePath(sourceRoot, sourcePath);
                files.Add(relative);
                // Older databases may use absolute paths. The copied database must refer to its own blobs.
                if (row.Path != relative)
                {
                    using var update = snapshot.CreateCommand();
                    update.Transaction = transaction;
                    update.CommandText = "UPDATE laps SET blob_path = @path WHERE id = @id";
                    update.Parameters.AddWithValue("@path", relative);
                    update.Parameters.AddWithValue("@id", row.Id);
                    update.ExecuteNonQuery();
                }
            }
            transaction.Commit();
        }

        foreach (var relative in files.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var source = Path.Combine(sourceRoot, relative);
            var staged = Path.Combine(staging, relative);
            if (HasLinkedAncestor(sourceRoot, source, includeLeaf: true))
                throw new IOException("Data-folder copying does not follow directory or file links.");
            Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
            File.Copy(source, staged);
            if (!FilesEqual(source, staged))
                throw new IOException("A source file changed while it was copied. Retry after stopping capture.");
        }

        // Verify every existing destination before publishing any staged file. Matching files are
        // reusable after an interrupted promotion; conflicting files are never overwritten.
        foreach (var relative in files.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var destination = Path.Combine(targetRoot, relative);
            if (HasLinkedAncestor(targetRoot, destination, includeLeaf: true) || Directory.Exists(destination)
                || (File.Exists(destination) && !FilesEqual(Path.Combine(staging, relative), destination)))
                throw new IOException($"The destination contains a conflicting file: {relative}");
        }
        foreach (var relative in files.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var destination = Path.Combine(targetRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (!File.Exists(destination)) File.Move(Path.Combine(staging, relative), destination);
        }
        var database = Path.Combine(targetRoot, "pitwall.db");
        if (HasLinkedAncestor(targetRoot, database, includeLeaf: true))
            throw new IOException("The destination database must not be a file link.");
        File.Move(stagedDatabase, database, overwrite: true);
        Directory.Delete(staging, recursive: true);
        // Publishing the database and clearing this marker are the completion boundary.
        File.Delete(marker);
    }

    private static bool IsContainedPath(string root, string full)
    {
        var relative = Path.GetRelativePath(root, full);
        return !Path.IsPathRooted(relative) && relative != "." && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool HasLinkedAncestor(string root, string full, bool includeLeaf = false)
    {
        root = Path.TrimEndingDirectorySeparator(root);
        var current = includeLeaf ? full : Path.GetDirectoryName(full);
        while (current is not null && !string.Equals(Path.TrimEndingDirectorySeparator(current), root, StringComparison.OrdinalIgnoreCase))
        {
            if ((File.Exists(current) || Directory.Exists(current))
                && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
            current = Path.GetDirectoryName(current);
        }
        return false;
    }

    private static bool FilesEqual(string first, string second)
    {
        using var a = File.OpenRead(first);
        using var b = File.OpenRead(second);
        if (a.Length != b.Length) return false;
        var left = new byte[64 * 1024];
        var right = new byte[left.Length];
        while (a.Position < a.Length)
        {
            var count = (int)Math.Min(left.Length, a.Length - a.Position);
            a.ReadExactly(left.AsSpan(0, count));
            b.ReadExactly(right.AsSpan(0, count));
            if (!left.AsSpan(0, count).SequenceEqual(right.AsSpan(0, count))) return false;
        }
        return true;
    }

    private static IEnumerable<string> EnumerateDataFiles(string root, string directory)
    {
        if (HasLinkedAncestor(root, directory, includeLeaf: true))
            throw new IOException("Data-folder copying does not follow directory links.");
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Data-folder copying does not follow directory or file links.");
            if ((attributes & FileAttributes.Directory) != 0)
            {
                foreach (var file in EnumerateDataFiles(root, entry)) yield return file;
            }
            else yield return entry;
        }
    }

    public SqliteConnection OpenConnection()
    {
        if (ContainsIncompleteCopy(RootPath))
            throw new InvalidDataException("This data folder contains an unfinished copy. Retry copying from the original data folder before using it.");
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        }.ToString();
        var conn = new SqliteConnection(cs);
        try
        {
            conn.Open();
            using var pragma = conn.CreateCommand();
            pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON;";
            pragma.ExecuteNonQuery();
            return conn;
        }
        catch { conn.Dispose(); throw; }
    }

    /// <summary>
    /// Lap timing rules version stamped on each lap. 0 = recorded before laps waited for iRacing's
    /// official time (stored times are the previous lap's); those get recalculated by LapTimingRepair.
    /// </summary>
    public const int CurrentTimingVersion = 1;

    public void EnsureSchema()
    {
        using var conn = OpenConnection();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = Schema;
            cmd.ExecuteNonQuery();
        }
        AddColumnIfMissing(conn, "laps", "timing_version", "INTEGER NOT NULL DEFAULT 0");
        AddColumnIfMissing(conn, "laps", "details", "TEXT");
        using var extra = conn.CreateCommand();
        extra.CommandText = """
            CREATE TABLE IF NOT EXISTS cleanup(path TEXT PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS goals(id INTEGER PRIMARY KEY, track TEXT, layout TEXT, name TEXT, start REAL, end REAL, goal TEXT);
            CREATE TABLE IF NOT EXISTS imports(hash TEXT PRIMARY KEY, session_id INTEGER REFERENCES sessions(id) ON DELETE CASCADE);
            CREATE TABLE IF NOT EXISTS undo_sessions AS SELECT * FROM sessions WHERE 0;
            CREATE TABLE IF NOT EXISTS undo_laps AS SELECT * FROM laps WHERE 0;
            CREATE TABLE IF NOT EXISTS undo_notes AS SELECT * FROM lap_annotations WHERE 0;
            CREATE TABLE IF NOT EXISTS undo_imports AS SELECT * FROM imports WHERE 0;
            CREATE TABLE IF NOT EXISTS undo_until(expiry INTEGER);
            """;
        extra.ExecuteNonQuery();
        PurgeExpired();
    }

    private static void AddColumnIfMissing(SqliteConnection conn, string table, string column, string definition)
    {
        using (var info = conn.CreateCommand())
        {
            info.CommandText = $"SELECT 1 FROM pragma_table_info('{table}') WHERE name = '{column}'";
            if (info.ExecuteScalar() is not null) return;
        }
        using var alter = conn.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition}";
        alter.ExecuteNonQuery();
    }

    /// <summary>Writes a consistent copy of the database (SQLite online backup) to <paramref name="path"/>.</summary>
    public void BackupDatabase(string path)
    {
        using var source = OpenConnection();
        using var destination = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Pooling = false }.ToString());
        destination.Open();
        source.BackupDatabase(destination);
    }

    private const string Schema = @"
CREATE TABLE IF NOT EXISTS sessions (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    session_guid TEXT NOT NULL UNIQUE,
    started_utc TEXT NOT NULL,
    ended_utc TEXT,
    track_name TEXT NOT NULL,
    track_config TEXT NOT NULL,
    track_length_m REAL NOT NULL,
    car_name TEXT NOT NULL,
    car_path TEXT NOT NULL,
    session_type INTEGER NOT NULL,
    driver_name TEXT NOT NULL,
    driver_irating INTEGER NOT NULL,
    driver_license TEXT NOT NULL,
    notes TEXT NOT NULL DEFAULT ''
);
CREATE INDEX IF NOT EXISTS idx_sessions_track_car ON sessions(track_name, track_config, car_path);

CREATE TABLE IF NOT EXISTS laps (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    session_id INTEGER NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
    lap_number INTEGER NOT NULL,
    lap_time REAL NOT NULL,
    validity INTEGER NOT NULL,
    captured_utc TEXT NOT NULL,
    sector_times TEXT NOT NULL DEFAULT '',
    sample_count INTEGER NOT NULL,
    avg_speed REAL NOT NULL,
    max_speed REAL NOT NULL,
    blob_path TEXT NOT NULL,
    label TEXT,
    is_reference INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX IF NOT EXISTS idx_laps_session ON laps(session_id);
CREATE INDEX IF NOT EXISTS idx_laps_time ON laps(lap_time) WHERE validity = 0;

CREATE TABLE IF NOT EXISTS lap_annotations (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    lap_id INTEGER NOT NULL REFERENCES laps(id) ON DELETE CASCADE,
    lap_dist_pct REAL NOT NULL,
    text TEXT NOT NULL,
    created_utc TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_annotations_lap ON lap_annotations(lap_id);

CREATE TABLE IF NOT EXISTS track_maps (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    track_name TEXT NOT NULL,
    track_config TEXT NOT NULL,
    origin_lat REAL NOT NULL,
    origin_lon REAL NOT NULL,
    xy_blob BLOB NOT NULL,
    pct_blob BLOB NOT NULL,
    built_utc TEXT NOT NULL,
    source_lap_count INTEGER NOT NULL,
    UNIQUE(track_name, track_config)
);
";
}
