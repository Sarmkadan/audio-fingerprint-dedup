namespace AudioFingerprintDedup.Tests;

public sealed class LibraryIndexerTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("afdedup-idx-");
    private readonly SqliteFingerprintStore _store = SqliteFingerprintStore.OpenInMemory();
    private readonly LibraryIndexer _indexer;

    public LibraryIndexerTests()
    {
        _indexer = new LibraryIndexer(_store, AudioDecoder.CreateDefault(), new ChromaFingerprinter());
    }

    public void Dispose()
    {
        _store.Dispose();
        _dir.Delete(true);
    }

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_dir.FullName, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] Song(int seed) => TestAudio.Wav16(11025, TestAudio.Melody(seed, 6, 11025));

    [Fact]
    public void Index_NewFiles_AddsWavAndFlacAndIgnoresOthers()
    {
        Write("a.wav", Song(1));
        Write("sub/b.flac", FlacTestEncoder.Encode([TestAudio.ToInt16(TestAudio.Melody(2, 6, 11025)).Select(v => (int)v).ToArray()], 11025));
        Write("notes.txt", "hello"u8.ToArray());

        var summary = _indexer.Index(_dir.FullName);

        Assert.Equal((2, 0, 0, 0), (summary.Added, summary.Updated, summary.Unchanged, summary.Removed));
        Assert.Empty(summary.Failed);
        Assert.Equal(2, _store.ListFiles().Count);
    }

    [Fact]
    public void Index_SecondRun_SkipsUnchangedFiles()
    {
        Write("a.wav", Song(1));
        _indexer.Index(_dir.FullName);

        var summary = _indexer.Index(_dir.FullName);

        Assert.Equal((0, 0, 1), (summary.Added, summary.Updated, summary.Unchanged));
    }

    [Fact]
    public void Index_TouchedButIdenticalContent_RefreshesStatWithoutRefingerprinting()
    {
        var path = Write("a.wav", Song(1));
        _indexer.Index(_dir.FullName);
        var newTime = DateTime.UtcNow.AddHours(-3);
        File.SetLastWriteTimeUtc(path, newTime);

        var summary = _indexer.Index(_dir.FullName);

        Assert.Equal(0, summary.Fingerprinted);
        Assert.Equal(newTime.Ticks, _store.GetFile(path)!.ModifiedTicks);
    }

    [Fact]
    public void Index_ChangedContent_Refingerprints()
    {
        var path = Write("a.wav", Song(1));
        _indexer.Index(_dir.FullName);
        var before = _store.GetFile(path)!.ContentHash;
        File.WriteAllBytes(path, Song(2));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));

        var summary = _indexer.Index(_dir.FullName);

        Assert.Equal(1, summary.Updated);
        Assert.NotEqual(before, _store.GetFile(path)!.ContentHash);
    }

    [Fact]
    public void Index_DeletedFile_IsRemovedFromStore()
    {
        var path = Write("a.wav", Song(1));
        Write("b.wav", Song(2));
        _indexer.Index(_dir.FullName);
        File.Delete(path);

        var summary = _indexer.Index(_dir.FullName);

        Assert.Equal(1, summary.Removed);
        Assert.Null(_store.GetFile(path));
    }

    [Fact]
    public void Index_CorruptFile_IsReportedAndOthersContinue()
    {
        Write("bad.wav", "RIFF\0\0\0\0JUNK"u8.ToArray());
        Write("good.wav", Song(3));

        var summary = _indexer.Index(_dir.FullName);

        Assert.Equal(1, summary.Added);
        Assert.Contains(summary.Failed, f => f.Contains("bad.wav", StringComparison.Ordinal));
    }

    [Fact]
    public void Index_MissingDirectory_Throws()
    {
        Assert.Throws<DirectoryNotFoundException>(() => _indexer.Index(Path.Combine(_dir.FullName, "nope")));
    }
}
