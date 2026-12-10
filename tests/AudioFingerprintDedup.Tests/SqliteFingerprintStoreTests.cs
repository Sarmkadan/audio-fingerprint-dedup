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
}
