using Microsoft.Data.Sqlite;

namespace AudioFingerprintDedup;

/// <summary>
/// SQLite-backed <see cref="IFingerprintStore"/>. Fingerprints are kept as blobs, and every non-silent
/// hash is also written to an indexed <c>hash_index</c> table for candidate lookup.
/// </summary>
public sealed class SqliteFingerprintStore : IFingerprintStore, IDisposable
{
    private const int SchemaVersion = 1;
    private readonly SqliteConnection _connection;

    /// <summary>Opens (or creates) a store using a SQLite connection string.</summary>
    public SqliteFingerprintStore(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connection = new SqliteConnection(connectionString);
        _connection.Open();
        Execute("PRAGMA journal_mode = WAL;");
        Execute("PRAGMA foreign_keys = ON;");
        EnsureSchema();
    }

    /// <summary>Opens (or creates) a store in a database file.</summary>
    public static SqliteFingerprintStore OpenFile(string path) =>
        new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());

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
        using var tx = _connection.BeginTransaction();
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

    private void EnsureSchema()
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

        using var get = Command("SELECT value FROM meta WHERE key = 'schema_version';");
        var existing = get.ExecuteScalar() as string;
        if (existing is null)
        {
            using var set = Command("INSERT INTO meta (key, value) VALUES ('schema_version', $v);");
            set.Parameters.AddWithValue("$v", SchemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
            set.ExecuteNonQuery();
        }
        else if (existing != SchemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture))
        {
            throw new InvalidOperationException($"Unsupported fingerprint database schema version {existing}.");
        }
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
