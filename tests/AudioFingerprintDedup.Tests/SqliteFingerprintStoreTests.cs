using Microsoft.Data.Sqlite;

namespace AudioFingerprintDedup.Tests;

public sealed class SqliteFingerprintStoreTests : IDisposable
{
    private readonly SqliteFingerprintStore _store = SqliteFingerprintStore.OpenInMemory();

    public void Dispose() => _store.Dispose();

    private static FileRecord Record(string path, string hash = "abc") => new(0, path, 10, 20, hash, 1.5, 3);

    [Fact]
    public void Upsert_ThenGet_RoundTripsRecordAndFingerprint()
    {
        var fp = new Fingerprint([1, 0, uint.MaxValue], 0.1, 1.5);
        var id = _store.Upsert(Record("/a.wav"), fp);

        var rec = _store.GetFile("/a.wav");
        Assert.NotNull(rec);
        Assert.Equal(id, rec.Id);
        Assert.Equal(("abc", 10L, 20L), (rec.ContentHash, rec.Size, rec.ModifiedTicks));
        Assert.Equal(fp.Hashes, _store.GetFingerprint(id)!.Hashes);
        Assert.Equal(rec, _store.GetFile(id));
    }

    [Fact]
    public void Lookup_ReturnsOffsetsAndSkipsSilentHashes()
    {
        var id = _store.Upsert(Record("/a.wav"), new Fingerprint([5, 0, 7, 5], 0.1, 1));

        var hits = _store.Lookup([0, 5]);

        Assert.Equal(2, hits.Count);
        Assert.All(hits, h => Assert.Equal((id, 1), (h.FileId, h.QueryOffset)));
        Assert.Equal([0, 3], hits.Select(h => h.StoredOffset).Order());
    }

    [Fact]
    public void Lookup_IgnoresBandEnergyBits()
    {
        _store.Upsert(Record("/a.wav"), new Fingerprint([0x0012_3456], 0.1, 1));

        var hit = Assert.Single(_store.Lookup([0xFF12_3456]));

        Assert.Equal(0, hit.StoredOffset);
        Assert.Empty(_store.Lookup([0x0012_3457]));
    }

    [Fact]
    public void Upsert_SamePath_ReplacesIndexEntries()
    {
        _store.Upsert(Record("/a.wav"), new Fingerprint([5, 6], 0.1, 1));
        _store.Upsert(Record("/a.wav", "def"), new Fingerprint([8, 9], 0.1, 1));

        Assert.Single(_store.ListFiles());
        Assert.Empty(_store.Lookup([5, 6]));
        Assert.Equal(2, _store.Lookup([8, 9]).Count);
        Assert.Equal("def", _store.GetFile("/a.wav")!.ContentHash);
    }

    [Fact]
    public void Remove_DeletesFileAndCascadesIndex()
    {
        _store.Upsert(Record("/a.wav"), new Fingerprint([5], 0.1, 1));

        Assert.True(_store.Remove("/a.wav"));
        Assert.False(_store.Remove("/a.wav"));
        Assert.Null(_store.GetFile("/a.wav"));
        Assert.Empty(_store.Lookup([5]));
    }

    [Fact]
    public void UpdateFileStat_ChangesOnlyStat()
    {
        var id = _store.Upsert(Record("/a.wav"), new Fingerprint([5], 0.1, 1));
        _store.UpdateFileStat(id, 99, 1234);

        var rec = _store.GetFile(id)!;
        Assert.Equal((99L, 1234L, "abc"), (rec.Size, rec.ModifiedTicks, rec.ContentHash));
        Assert.Single(_store.Lookup([5]));
    }

    [Fact]
    public void OpenFile_PersistsAcrossInstances()
    {
        var dir = Directory.CreateTempSubdirectory("afdedup-store-");
        try
        {
            var path = Path.Combine(dir.FullName, "x.db");
            using (var s = SqliteFingerprintStore.OpenFile(path))
            {
                s.Upsert(Record("/a.wav"), new Fingerprint([42], 0.1, 1));
            }

            using var reopened = SqliteFingerprintStore.OpenFile(path);
            Assert.Single(reopened.Lookup([42]));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void Reader_ProceedsWhileAnotherConnectionHoldsWriteLock()
    {
        WithTempDatabase(path =>
        {
            using var writer = SqliteFingerprintStore.OpenFile(path);
            writer.Upsert(Record("/a.wav"), new Fingerprint([42], 0.1, 1));
            using var reader = SqliteFingerprintStore.OpenFile(path);

            using var holder = OpenRaw(path);
            Exec(holder, "BEGIN IMMEDIATE;");
            Exec(holder, "UPDATE meta SET value = value WHERE key = 'schema_version';");

            Assert.Equal("/a.wav", reader.GetFile("/a.wav")!.Path);
            Assert.Single(reader.ListFiles());
            Assert.Single(reader.Lookup([42]));
            Assert.NotNull(reader.GetFingerprint(reader.GetFile("/a.wav")!.Id));

            Exec(holder, "ROLLBACK;");
        });
    }

    [Fact]
    public void Writer_WaitsForLockHolder_UpToBusyTimeout()
    {
        WithTempDatabase(path =>
        {
            using var writer = SqliteFingerprintStore.OpenFile(path, busyTimeoutMilliseconds: 5000);

            using var holder = OpenRaw(path);
            Exec(holder, "BEGIN IMMEDIATE;");
            Exec(holder, "UPDATE meta SET value = value WHERE key = 'schema_version';");

            var pending = Task.Run(() => writer.Upsert(Record("/b.wav"), new Fingerprint([7], 0.1, 1)));
            Thread.Sleep(200);
            Assert.False(pending.IsCompleted);

            Exec(holder, "COMMIT;");
            pending.Wait();
            Assert.Single(writer.Lookup([7]));
        });
    }

    [Fact]
    public void OpenFile_WithDifferentFingerprinterOptions_IsRejected()
    {
        WithTempDatabase(path =>
        {
            using (var store = SqliteFingerprintStore.OpenFile(path))
            {
                store.Upsert(Record("/a.wav"), new Fingerprint([42], 0.1, 1));
            }

            var other = new ChromaFingerprinter(new FingerprinterOptions { HopSize = 512 });
            var ex = Assert.Throws<InvalidOperationException>(() => SqliteFingerprintStore.OpenFile(path, other.Options));
            Assert.Contains("fresh database or reindex", ex.Message);

            using var same = SqliteFingerprintStore.OpenFile(path, new FingerprinterOptions());
            Assert.Single(same.Lookup([42]));
        });
    }

    [Fact]
    public void OpenFile_V1Database_MigratesToCurrentSchema()
    {
        WithTempDatabase(path =>
        {
            using (var raw = OpenRaw(path))
            {
                Exec(raw, """
                    CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                    INSERT INTO meta (key, value) VALUES ('schema_version', '1');
                    CREATE TABLE files (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        path TEXT NOT NULL UNIQUE,
                        size INTEGER NOT NULL,
                        mtime INTEGER NOT NULL,
                        content_hash TEXT NOT NULL,
                        duration REAL NOT NULL,
                        frame_count INTEGER NOT NULL,
                        frame_seconds REAL NOT NULL,
                        hashes BLOB NOT NULL);
                    CREATE TABLE hash_index (
                        hash INTEGER NOT NULL,
                        file_id INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
                        offset INTEGER NOT NULL);
                    CREATE INDEX ix_hash_index_hash ON hash_index(hash);
                    CREATE INDEX ix_hash_index_file ON hash_index(file_id);
                    INSERT INTO files (path, size, mtime, content_hash, duration, frame_count, frame_seconds, hashes)
                        VALUES ('/v1.wav', 10, 20, 'abc', 1.5, 2, 0.1, X'0100000002000000');
                    INSERT INTO hash_index (hash, file_id, offset) VALUES (1, 1, 0), (2, 1, 1);
                    """);
            }

            using (var store = SqliteFingerprintStore.OpenFile(path))
            {
                var file = store.GetFile("/v1.wav")!;
                Assert.Equal([1u, 2u], store.GetFingerprint(file.Id)!.Hashes);
                var hit = Assert.Single(store.Lookup([2]));
                Assert.Equal((file.Id, 1), (hit.FileId, hit.StoredOffset));
            }

            using var check = OpenRaw(path);
            using var version = check.CreateCommand();
            version.CommandText = "SELECT value FROM meta WHERE key = 'schema_version';";
            Assert.Equal("2", version.ExecuteScalar());
            using var options = check.CreateCommand();
            options.CommandText = "SELECT COUNT(*) FROM meta WHERE key = 'fingerprinter_options';";
            Assert.Equal(1L, options.ExecuteScalar());
        });
    }

    private static void WithTempDatabase(Action<string> body)
    {
        var dir = Directory.CreateTempSubdirectory("afdedup-store-");
        try
        {
            body(Path.Combine(dir.FullName, "x.db"));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    private static SqliteConnection OpenRaw(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static void Exec(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
