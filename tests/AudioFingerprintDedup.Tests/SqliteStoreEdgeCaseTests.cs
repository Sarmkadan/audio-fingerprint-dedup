using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace AudioFingerprintDedup.Tests;

public sealed class SqliteStoreEdgeCaseTests : IDisposable
{
    private readonly SqliteFingerprintStore _store = SqliteFingerprintStore.OpenInMemory();

    public void Dispose() => _store.Dispose();

    private static FileRecord Record(string path, string hash = "abc") => new(0, path, 10, 20, hash, 1.5, 3);

    [Fact]
    public void Upsert_ZeroFrameFingerprint_StoresFileWithoutIndexRows()
    {
        var dir = Directory.CreateTempSubdirectory("afdedup-edge-");
        try
        {
            var path = Path.Combine(dir.FullName, "zero.db");
            using var store = SqliteFingerprintStore.OpenFile(path);

            var id = store.Upsert(Record("/empty.wav"), new Fingerprint([], 0.0929, 1.0));

            var rec = store.GetFile("/empty.wav");
            Assert.NotNull(rec);
            Assert.Equal(id, rec.Id);
            Assert.Equal(0, rec.FrameCount);
            var fp = store.GetFingerprint(id);
            Assert.NotNull(fp);
            Assert.Empty(fp.Hashes);
            Assert.Equal(0.0929, fp.FrameSeconds);
            Assert.Equal(1.0, fp.DurationSeconds);
            Assert.Empty(store.Lookup([1, 2, 3]));
            Assert.Equal(0, CountIndexRows(path));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void Upsert_AllZeroFingerprint_StoresBlobButNoIndexRows()
    {
        var dir = Directory.CreateTempSubdirectory("afdedup-edge-");
        try
        {
            var path = Path.Combine(dir.FullName, "silent.db");
            using var store = SqliteFingerprintStore.OpenFile(path);

            var id = store.Upsert(Record("/silent.wav"), new Fingerprint(new uint[5], 0.1, 0.5));

            Assert.NotNull(store.GetFile(id));
            Assert.Equal(new uint[5], store.GetFingerprint(id)!.Hashes);
            Assert.Empty(store.Lookup([0, 0, 0]));
            Assert.Empty(store.Lookup([1, 2, 3, 4, 5]));
            Assert.Equal(0, CountIndexRows(path));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Theory]
    [InlineData("o'brien \"live\" 100% _x_.wav")]
    [InlineData("Beyoncé/音楽.flac")]
    [InlineData("a;DROP TABLE files;--.wav")]
    public void Upsert_SpecialCharacterPath_RoundTripsAndKeepsTable(string path)
    {
        _store.Upsert(Record("/keep.wav"), new Fingerprint([9], 0.1, 1));
        _store.Upsert(Record(path), new Fingerprint([42], 0.1, 1));

        var rec = _store.GetFile(path);
        Assert.NotNull(rec);
        Assert.Equal(path, rec.Path);
        Assert.Equal(2, _store.ListFiles().Count);
        Assert.Equal(rec.Id, Assert.Single(_store.Lookup([42])).FileId);
        Assert.NotNull(_store.GetFile("/keep.wav"));
        Assert.True(_store.Remove(path));
        Assert.Null(_store.GetFile(path));
        Assert.NotNull(_store.GetFile("/keep.wav"));
    }

    [Fact]
    public void Lookup_EmptyList_ReturnsEmpty()
    {
        _store.Upsert(Record("/a.wav"), new Fingerprint([5], 0.1, 1));

        Assert.Empty(_store.Lookup([]));
    }

    [Fact]
    public void Lookup_OnlyZeros_ReturnsEmpty()
    {
        _store.Upsert(Record("/a.wav"), new Fingerprint([0, 5, 0], 0.1, 1));

        Assert.Empty(_store.Lookup([0, 0, 0]));
    }

    [Fact]
    public void Lookup_RepeatedQueryHash_YieldsOneHitPerQueryOccurrence()
    {
        var id = _store.Upsert(Record("/a.wav"), new Fingerprint([5], 0.1, 1));

        var hits = _store.Lookup([5, 5, 5]);

        Assert.Equal(3, hits.Count);
        Assert.All(hits, h => Assert.Equal((id, 0), (h.FileId, h.StoredOffset)));
        Assert.Equal([0, 1, 2], hits.Select(h => h.QueryOffset).Order());
    }

    [Fact]
    public void GetFile_UnknownId_ReturnsNull()
    {
        _store.Upsert(Record("/a.wav"), new Fingerprint([5], 0.1, 1));

        Assert.Null(_store.GetFile(999_999L));
        Assert.Null(_store.GetFingerprint(999_999L));
    }

    [Fact]
    public void UpdateFileStat_UnknownId_IsNoOp()
    {
        var id = _store.Upsert(Record("/a.wav"), new Fingerprint([5], 0.1, 1));
        var before = _store.GetFile(id);

        _store.UpdateFileStat(999_999L, 1, 2);

        Assert.Equal(before, _store.GetFile(id));
        Assert.Single(_store.ListFiles());
    }

    [Fact]
    public void Remove_UnknownPath_ReturnsFalseAndKeepsOtherFiles()
    {
        var id = _store.Upsert(Record("/a.wav"), new Fingerprint([5], 0.1, 1));

        Assert.False(_store.Remove("/missing.wav"));

        Assert.NotNull(_store.GetFile(id));
        Assert.Single(_store.Lookup([5]));
    }

    [Fact]
    public void OpenInMemory_InstancesAreIsolated()
    {
        using var other = SqliteFingerprintStore.OpenInMemory();
        _store.Upsert(Record("/a.wav"), new Fingerprint([5], 0.1, 1));

        Assert.Empty(other.ListFiles());
        Assert.Empty(other.Lookup([5]));
        Assert.Null(other.GetFile("/a.wav"));
        Assert.Single(_store.ListFiles());
    }

    [Fact]
    public void Upsert_LongFingerprint_StoresAndLooksUpWithinBudget()
    {
        const int frames = 200_000;
        var rng = new Random(20261211);
        var hashes = new uint[frames];
        for (var i = 0; i < frames; i++)
        {
            // Odd values are never zero, so every frame is indexed.
            hashes[i] = (uint)rng.Next() | 1u;
        }

        var sw = Stopwatch.StartNew();
        var id = _store.Upsert(Record("/long.wav"), new Fingerprint(hashes, 0.0929, frames * 0.0929));
        var back = _store.GetFingerprint(id);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"Store and read back took {sw.Elapsed}.");
        Assert.NotNull(back);
        Assert.Equal(hashes, back.Hashes);

        var query = Enumerable.Range(0, 100).Select(i => hashes[i * 2000]).ToArray();
        Assert.True(_store.Lookup(query).Count >= 100);
    }

    [Fact]
    public void Blob_TopBitHashes_RoundTripExactly()
    {
        var hashes = new uint[] { 0xFFFF_FFFF, 0x8000_0001 };
        var id = _store.Upsert(Record("/top.wav"), new Fingerprint(hashes, 0.1, 1));

        Assert.Equal(hashes, _store.GetFingerprint(id)!.Hashes);
    }

    [Fact]
    public void Lookup_MasksTo24Bits_SoTopByteIsIgnored()
    {
        var id = _store.Upsert(Record("/a.wav"), new Fingerprint([0x0000_0001], 0.1, 1));

        var hit = Assert.Single(_store.Lookup([0xFF00_0001]));
        Assert.Equal((id, 0, 0), (hit.FileId, hit.StoredOffset, hit.QueryOffset));
        Assert.Single(_store.Lookup([0x8000_0001]));
    }

    [Fact]
    public void Dispose_ThenUse_ThrowsException()
    {
        var store = SqliteFingerprintStore.OpenInMemory();
        store.Dispose();

        var ex = CaptureException(() => store.GetFile("/a.wav"));

        Assert.IsType<InvalidOperationException>(ex);
    }

    [Fact]
    public void Upsert_SamePathTwice_AssignsNewIdAndOldIdIsGone()
    {
        var first = _store.Upsert(Record("/a.wav"), new Fingerprint([5], 0.1, 1));
        var second = _store.Upsert(Record("/a.wav"), new Fingerprint([6], 0.1, 1));

        Assert.NotEqual(first, second);
        Assert.Null(_store.GetFile(first));
        Assert.Null(_store.GetFingerprint(first));
        Assert.Equal(second, _store.GetFile("/a.wav")!.Id);
        Assert.Single(_store.ListFiles());
    }

    private static Exception? CaptureException(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static long CountIndexRows(string path)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM hash_index;";
        return (long)cmd.ExecuteScalar()!;
    }
}
