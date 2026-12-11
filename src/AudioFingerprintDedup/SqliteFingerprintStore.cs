using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AudioFingerprintDedup;

/// <summary>
/// SQLite-backed <see cref="IFingerprintStore"/>. Fingerprints are kept as blobs, and every non-silent
/// hash is also written to an indexed <c>hash_index</c> table for candidate lookup. The database records the
/// <see cref="FingerprinterOptions"/> its hashes were computed with and refuses to open with different ones.
/// </summary>
public sealed class SqliteFingerprintStore : IFingerprintStore, IDisposable
{
    private const int SchemaVersion = 2;
    private const int DefaultBusyTimeoutMilliseconds = 5000;
    private const string FingerprinterOptionsKey = "fingerprinter_options";
    private readonly SqliteConnection _connection;

    /// <summary>
    /// Opens (or creates) a store using a SQLite connection string.
    /// </summary>
    /// <param name="connectionString">Connection string passed to <see cref="SqliteConnection"/>.</param>
    /// <param name="fingerprinterOptions">Options of the fingerprinter that will write to this store; null means defaults. A new database records them; an existing one must have been created with equal options.</param>
    /// <param name="busyTimeoutMilliseconds">How long a statement waits for a lock held by another connection before failing with SQLITE_BUSY. 0 fails immediately; must not be negative.</param>
    /// <exception cref="InvalidOperationException">The database has a newer schema than this build supports, or was built with different fingerprinter options.</exception>
    public SqliteFingerprintStore(
        string connectionString,
        FingerprinterOptions? fingerprinterOptions = null,
        int busyTimeoutMilliseconds = DefaultBusyTimeoutMilliseconds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentOutOfRangeException.ThrowIfNegative(busyTimeoutMilliseconds);
        _connection = new SqliteConnection(connectionString);
        try
        {
            _connection.Open();
            Execute($"PRAGMA busy_timeout = {busyTimeoutMilliseconds};");
            Execute("PRAGMA journal_mode = WAL;");
            Execute("PRAGMA foreign_keys = ON;");
            EnsureSchema(fingerprinterOptions ?? new FingerprinterOptions());
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens (or creates) a store in a database file.
    /// </summary>
    /// <param name="path">Path of the database file; created when missing. Must not be null or whitespace.</param>
    /// <param name="fingerprinterOptions">See the connection-string constructor.</param>
    /// <param name="busyTimeoutMilliseconds">See the connection-string constructor.</param>
    /// <exception cref="ArgumentException"><paramref name="path"/> is null, empty or whitespace.</exception>
    /// <exception cref="IOException">The file exists but is not a SQLite database usable as an afdedup store.</exception>
    public static SqliteFingerprintStore OpenFile(
        string path,
        FingerprinterOptions? fingerprinterOptions = null,
        int busyTimeoutMilliseconds = DefaultBusyTimeoutMilliseconds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        try
        {
            return new(
                new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString(),
                fingerprinterOptions,
                busyTimeoutMilliseconds);
        }
        catch (SqliteException ex)
        {
            throw new IOException($"'{Path.GetFullPath(path)}' is not a usable afdedup database: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Opens an existing store in a database file without creating it.
    /// </summary>
    /// <param name="path">Path of an existing database file. Must not be null or whitespace.</param>
    /// <exception cref="ArgumentException"><paramref name="path"/> is null, empty or whitespace.</exception>
    /// <exception cref="FileNotFoundException">No file exists at <paramref name="path"/>; nothing is created.</exception>
    /// <exception cref="IOException">The file exists but is not a SQLite database usable as an afdedup store.</exception>
    public static SqliteFingerprintStore OpenExistingFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Fingerprint database not found: {Path.GetFullPath(path)}. Run 'afdedup index' first.");
        }

        return OpenFile(path);
    }

    /// <summary>Creates a private in-memory store that lives as long as the instance.</summary>
    public static SqliteFingerprintStore OpenInMemory() => new("Data Source=:memory:");

    /// <inheritdoc />
    public FileRecord? GetFile(string path)
    {
        using var cmd = Command("SELECT id, path, size, mtime, content_hash, duration, frame_count FROM files WHERE path = $p;");
        cmd.Parameters.AddWithValue("$p", path);
        return ReadRecords(cmd).FirstOrDefault();
    }

    /// <inheritdoc />
    public FileRecord? GetFile(long id)
    {
        using var cmd = Command("SELECT id, path, size, mtime, content_hash, duration, frame_count FROM files WHERE id = $id;");
        cmd.Parameters.AddWithValue("$id", id);
        return ReadRecords(cmd).FirstOrDefault();
    }

    /// <inheritdoc />
    public IReadOnlyList<FileRecord> ListFiles()
    {
        using var cmd = Command("SELECT id, path, size, mtime, content_hash, duration, frame_count FROM files ORDER BY path;");
        return ReadRecords(cmd);
    }

    /// <inheritdoc />
    public long Upsert(FileRecord record, Fingerprint fingerprint)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(fingerprint);
        using var tx = _connection.BeginTransaction();

        using (var del = Command("DELETE FROM files WHERE path = $p;", tx))
        {
            del.Parameters.AddWithValue("$p", record.Path);
            del.ExecuteNonQuery();
        }

        long id;
        using (var ins = Command(
            "INSERT INTO files (path, size, mtime, content_hash, duration, frame_count, frame_seconds, hashes) " +
            "VALUES ($p, $s, $m, $h, $d, $fc, $fs, $blob) RETURNING id;",
            tx))
        {
            ins.Parameters.AddWithValue("$p", record.Path);
            ins.Parameters.AddWithValue("$s", record.Size);
            ins.Parameters.AddWithValue("$m", record.ModifiedTicks);
            ins.Parameters.AddWithValue("$h", record.ContentHash);
            ins.Parameters.AddWithValue("$d", fingerprint.DurationSeconds);
            ins.Parameters.AddWithValue("$fc", fingerprint.Hashes.Length);
            ins.Parameters.AddWithValue("$fs", fingerprint.FrameSeconds);
            ins.Parameters.AddWithValue("$blob", ToBlob(fingerprint.Hashes));
            id = (long)ins.ExecuteScalar()!;
        }

        using (var idx = Command("INSERT INTO hash_index (hash, file_id, offset) VALUES ($h, $f, $o);", tx))
        {
            var pHash = idx.Parameters.Add("$h", SqliteType.Integer);
            idx.Parameters.AddWithValue("$f", id);
            var pOffset = idx.Parameters.Add("$o", SqliteType.Integer);
            idx.Prepare();
            for (var i = 0; i < fingerprint.Hashes.Length; i++)
            {
                if (fingerprint.Hashes[i] == 0)
                {
                    continue;
                }

                pHash.Value = (long)Fingerprint.LookupKey(fingerprint.Hashes[i]);
                pOffset.Value = i;
                idx.ExecuteNonQuery();
            }
        }

        tx.Commit();
        return id;
    }

    /// <inheritdoc />
    public void UpdateFileStat(long id, long size, long modifiedTicks)
    {
        using var cmd = Command("UPDATE files SET size = $s, mtime = $m WHERE id = $id;");
        cmd.Parameters.AddWithValue("$s", size);
        cmd.Parameters.AddWithValue("$m", modifiedTicks);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    /// <inheritdoc />
    public bool Remove(string path)
    {
        using var cmd = Command("DELETE FROM files WHERE path = $p;");
        cmd.Parameters.AddWithValue("$p", path);
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <inheritdoc />
    public Fingerprint? GetFingerprint(long fileId)
    {
        using var cmd = Command("SELECT hashes, frame_seconds, duration FROM files WHERE id = $id;");
        cmd.Parameters.AddWithValue("$id", fileId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        var blob = (byte[])reader.GetValue(0);
        return new Fingerprint(FromBlob(blob), reader.GetDouble(1), reader.GetDouble(2));
    }

    /// <inheritdoc />
    public IReadOnlyList<HashHit> Lookup(IReadOnlyList<uint> hashes)
    {
        ArgumentNullException.ThrowIfNull(hashes);
        var hits = new List<HashHit>();
        // Deferred: lookups only read the main database, so they must not queue behind an index writer.
        using var tx = _connection.BeginTransaction(deferred: true);
        Execute("DELETE FROM temp.query_hashes;", tx);
        using (var ins = Command("INSERT INTO temp.query_hashes (hash, offset) VALUES ($h, $o);", tx))
        {
            var pHash = ins.Parameters.Add("$h", SqliteType.Integer);
            var pOffset = ins.Parameters.Add("$o", SqliteType.Integer);
            ins.Prepare();
            for (var i = 0; i < hashes.Count; i++)
            {
                if (hashes[i] == 0)
                {
                    continue;
                }

                pHash.Value = (long)Fingerprint.LookupKey(hashes[i]);
                pOffset.Value = i;
                ins.ExecuteNonQuery();
            }
        }

        using (var select = Command(
            "SELECT h.file_id, h.offset, q.offset FROM temp.query_hashes q JOIN hash_index h ON h.hash = q.hash;",
            tx))
        {
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                hits.Add(new HashHit(reader.GetInt64(0), reader.GetInt32(1), reader.GetInt32(2)));
            }
        }

        Execute("DELETE FROM temp.query_hashes;", tx);
        tx.Commit();
        return hits;
    }

    /// <inheritdoc />
    public void Dispose() => _connection.Dispose();

    private void EnsureSchema(FingerprinterOptions fingerprinterOptions)
    {
        Execute(
            """
            CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS files (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                path TEXT NOT NULL UNIQUE,
                size INTEGER NOT NULL,
                mtime INTEGER NOT NULL,
                content_hash TEXT NOT NULL,
                duration REAL NOT NULL,
                frame_count INTEGER NOT NULL,
                frame_seconds REAL NOT NULL,
                hashes BLOB NOT NULL);
            CREATE TABLE IF NOT EXISTS hash_index (
                hash INTEGER NOT NULL,
                file_id INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
                offset INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_hash_index_hash ON hash_index(hash);
            CREATE INDEX IF NOT EXISTS ix_hash_index_file ON hash_index(file_id);
            CREATE TEMP TABLE IF NOT EXISTS query_hashes (hash INTEGER NOT NULL, offset INTEGER NOT NULL);
            """);

        var version = ReadMeta("schema_version");
        if (version is null)
        {
            using var tx = _connection.BeginTransaction();
            SetMeta("schema_version", SchemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), tx);
            SetMeta(FingerprinterOptionsKey, JsonSerializer.Serialize(fingerprinterOptions), tx);
            tx.Commit();
        }
        else
        {
            if (!int.TryParse(version, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var current)
                || current < 1
                || current > SchemaVersion)
            {
                throw new InvalidOperationException($"Unsupported fingerprint database schema version {version}.");
            }

            for (var v = current; v < SchemaVersion; v++)
            {
                Migrate(v);
            }
        }

        var stored = ReadMeta(FingerprinterOptionsKey);
        var storedOptions = stored is null ? null : JsonSerializer.Deserialize<FingerprinterOptions>(stored);
        if (storedOptions != fingerprinterOptions)
        {
            throw new InvalidOperationException(
                $"Fingerprint database was built with fingerprinter options {stored ?? "(none)"}, but the fingerprinter uses " +
                $"{JsonSerializer.Serialize(fingerprinterOptions)}. Use a fresh database or reindex (delete the database file and run index again).");
        }
    }

    /// <summary>
    /// Upgrades the schema from version <paramref name="from"/> to <c>from + 1</c>. Each step runs in its own
    /// transaction together with the schema_version update, so a failed step leaves the database at <paramref name="from"/>.
    /// </summary>
    private void Migrate(int from)
    {
        using var tx = _connection.BeginTransaction();
        switch (from)
        {
            case 1:
                // Version 1 did not record fingerprinter options. They are assumed to be the defaults, which is what
                // the CLI always used; a store opened with other options is then refused by the constructor.
                SetMeta(FingerprinterOptionsKey, JsonSerializer.Serialize(new FingerprinterOptions()), tx);
                break;
            default:
                throw new InvalidOperationException($"No migration from fingerprint database schema version {from}.");
        }

        SetMeta("schema_version", (from + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), tx);
        tx.Commit();
    }

    private string? ReadMeta(string key)
    {
        using var cmd = Command("SELECT value FROM meta WHERE key = $k;");
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    private void SetMeta(string key, string value, SqliteTransaction tx)
    {
        using var cmd = Command("INSERT OR REPLACE INTO meta (key, value) VALUES ($k, $v);", tx);
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    private SqliteCommand Command(string sql, SqliteTransaction? tx = null)
    {
        var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        return cmd;
    }

    private void Execute(string sql, SqliteTransaction? tx = null)
    {
        using var cmd = Command(sql, tx);
        cmd.ExecuteNonQuery();
    }

    private static List<FileRecord> ReadRecords(SqliteCommand cmd)
    {
        var list = new List<FileRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new FileRecord(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetInt64(2),
                reader.GetInt64(3),
                reader.GetString(4),
                reader.GetDouble(5),
                reader.GetInt32(6)));
        }

        return list;
    }

    private static byte[] ToBlob(uint[] hashes)
    {
        var bytes = new byte[hashes.Length * 4];
        for (var i = 0; i < hashes.Length; i++)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), hashes[i]);
        }

        return bytes;
    }

    private static uint[] FromBlob(byte[] bytes)
    {
        var hashes = new uint[bytes.Length / 4];
        for (var i = 0; i < hashes.Length; i++)
        {
            hashes[i] = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i * 4));
        }

        return hashes;
    }
}
