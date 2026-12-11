namespace AudioFingerprintDedup.Tests;

public sealed class LibraryIndexerScopeTests : IClassFixture<LibraryIndexerScopeTests.ScopeFixture>, IDisposable
{
    /// <summary>Owns the temp directory shared by every test in this class; each test works in its own subfolder.</summary>
    public sealed class ScopeFixture : IDisposable
    {
        public DirectoryInfo Root { get; } = Directory.CreateTempSubdirectory("afdedup-scope-");

        public void Dispose() => Root.Delete(true);
    }

    /// <summary>Progress sink that records reports synchronously, unlike System.Progress&lt;T&gt;.</summary>
    private sealed class RecordingProgress : IProgress<string>
    {
        public List<string> Reports { get; } = [];

        public void Report(string value) => Reports.Add(value);
    }

    private readonly string _run;
    private readonly DirectoryInfo _dir;
    private readonly SqliteFingerprintStore _store = SqliteFingerprintStore.OpenInMemory();
    private readonly LibraryIndexer _indexer;

    public LibraryIndexerScopeTests(ScopeFixture fixture)
    {
        _run = Path.Combine(fixture.Root.FullName, Guid.NewGuid().ToString("N"));
        _dir = Directory.CreateDirectory(Path.Combine(_run, "lib"));
        _indexer = new LibraryIndexer(_store, AudioDecoder.CreateDefault(), new ChromaFingerprinter());
    }

    public void Dispose() => _store.Dispose();

    private static string WriteFile(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] Song(int seed) => TestAudio.Wav16(11025, TestAudio.Melody(seed, 6, 11025));

    [Fact]
    public void Index_DoesNotRemoveRecordsUnderSiblingWithCommonPrefix()
    {
        var music2 = Path.Combine(_dir.FullName, "music2");
        var music = Path.Combine(_dir.FullName, "music");
        var sibling = WriteFile(Path.Combine(music2, "x.wav"), Song(1));
        WriteFile(Path.Combine(music, "a.wav"), Song(2));
        _indexer.Index(music2);
        File.Delete(sibling);

        var summary = _indexer.Index(music);

        Assert.Equal(0, summary.Removed);
        Assert.NotNull(_store.GetFile(sibling));
    }

    [Fact]
    public void Index_DoesNotRemoveRecordsOutsideRoot()
    {
        var elsewhere = Path.Combine(_run, "elsewhere");
        var outside = WriteFile(Path.Combine(elsewhere, "y.wav"), Song(1));
        _indexer.Index(elsewhere);
        File.Delete(outside);
        WriteFile(Path.Combine(_dir.FullName, "a.wav"), Song(2));

        var summary = _indexer.Index(_dir.FullName);

        Assert.Equal(0, summary.Removed);
        Assert.NotNull(_store.GetFile(outside));
    }

    [Fact]
    public void Index_RemoveMissingFalse_KeepsStaleRecord()
    {
        var path = WriteFile(Path.Combine(_dir.FullName, "a.wav"), Song(1));
        _indexer.Index(_dir.FullName);
        File.Delete(path);

        var summary = _indexer.Index(_dir.FullName, removeMissing: false);

        Assert.Equal(0, summary.Removed);
        Assert.NotNull(_store.GetFile(path));
    }

    [Fact]
    public void Index_RecordWithUndecodableExtension_IsKeptWhileFileExists()
    {
        var legacy = WriteFile(Path.Combine(_dir.FullName, "legacy.txt"), "not audio"u8.ToArray());
        var fingerprint = new ChromaFingerprinter().Compute(TestAudio.Decode(Song(1)));
        _store.Upsert(
            new FileRecord(0, legacy, new FileInfo(legacy).Length, new FileInfo(legacy).LastWriteTimeUtc.Ticks,
                LibraryIndexer.ComputeContentHash(legacy), fingerprint.DurationSeconds, fingerprint.Hashes.Length),
            fingerprint);

        var summary = _indexer.Index(_dir.FullName);

        Assert.Equal(0, summary.Removed);
        Assert.NotNull(_store.GetFile(legacy));
    }

    [Fact]
    public void Index_DeletedFileInSubdirectory_IsRemoved()
    {
        var path = WriteFile(Path.Combine(_dir.FullName, "sub", "deep", "a.wav"), Song(1));
        WriteFile(Path.Combine(_dir.FullName, "b.wav"), Song(2));
        _indexer.Index(_dir.FullName);
        File.Delete(path);

        var summary = _indexer.Index(_dir.FullName);

        Assert.Equal(1, summary.Removed);
        Assert.Null(_store.GetFile(path));
    }

    [Fact]
    public void Index_SkipsDotFilesAndDotDirectories()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var visible = WriteFile(Path.Combine(_dir.FullName, "visible.wav"), Song(1));
        WriteFile(Path.Combine(_dir.FullName, ".hidden.wav"), Song(2));
        WriteFile(Path.Combine(_dir.FullName, ".cache", "a.wav"), Song(3));

        var summary = _indexer.Index(_dir.FullName);

        Assert.Equal(1, summary.Added);
        Assert.Equal(new[] { visible }, _store.ListFiles().Select(r => r.Path));
    }

    [Fact]
    public void Index_VisitsFilesInOrdinalOrder_AndReportsEach()
    {
        var b = WriteFile(Path.Combine(_dir.FullName, "b.wav"), Song(1));
        var a = WriteFile(Path.Combine(_dir.FullName, "a.wav"), Song(2));
        var upper = WriteFile(Path.Combine(_dir.FullName, "B.wav"), Song(3));
        var sub = WriteFile(Path.Combine(_dir.FullName, "sub", "c.wav"), Song(4));
        WriteFile(Path.Combine(_dir.FullName, "notes.txt"), "hello"u8.ToArray());
        var progress = new RecordingProgress();

        _indexer.Index(_dir.FullName, progress);

        Assert.Equal(new[] { upper, a, b, sub }, progress.Reports);
    }

    [Fact]
    public void Index_UppercaseExtension_IsIndexed()
    {
        var path = WriteFile(Path.Combine(_dir.FullName, "SONG.WAV"), Song(1));

        var summary = _indexer.Index(_dir.FullName);

        Assert.Equal(1, summary.Added);
        Assert.NotNull(_store.GetFile(path));
    }

    [Fact]
    public void Index_RootWithTrailingSeparator_StoresSamePaths()
    {
        var a = WriteFile(Path.Combine(_dir.FullName, "a.wav"), Song(1));
        var b = WriteFile(Path.Combine(_dir.FullName, "sub", "b.wav"), Song(2));

        _indexer.Index(_dir.FullName + Path.DirectorySeparatorChar);
        var summary = _indexer.Index(_dir.FullName);

        Assert.Equal(2, summary.Unchanged);
        Assert.Equal(0, summary.Added);
        Assert.Equal(new[] { a, b }.Order(StringComparer.Ordinal), _store.ListFiles().Select(r => r.Path));
    }

    [Fact]
    public void Index_RelativeRoot_StoresAbsolutePaths()
    {
        var a = WriteFile(Path.Combine(_dir.FullName, "a.wav"), Song(1));
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, _dir.FullName);
        Assert.False(Path.IsPathRooted(relative));

        var summary = _indexer.Index(relative);

        Assert.Equal(1, summary.Added);
        Assert.Equal(new[] { a }, _store.ListFiles().Select(r => r.Path));
    }

    [Fact]
    public void IndexFile_ReturnsAddedThenUnchangedThenUpdated()
    {
        var path = WriteFile(Path.Combine(_dir.FullName, "a.wav"), Song(1));

        Assert.Equal(IndexOutcome.Added, _indexer.IndexFile(path));
        Assert.Equal(IndexOutcome.Unchanged, _indexer.IndexFile(path));

        File.WriteAllBytes(path, Song(2));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));

        Assert.Equal(IndexOutcome.Updated, _indexer.IndexFile(path));
    }

    [Fact]
    public void ComputeContentHash_KnownVector()
    {
        var path = WriteFile(Path.Combine(_dir.FullName, "abc.bin"), "abc"u8.ToArray());

        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", LibraryIndexer.ComputeContentHash(path));
    }

    [Fact]
    public void Summary_Fingerprinted_IsAddedPlusUpdated()
    {
        var a = WriteFile(Path.Combine(_dir.FullName, "a.wav"), Song(1));
        WriteFile(Path.Combine(_dir.FullName, "b.wav"), Song(2));
        _indexer.Index(_dir.FullName);

        File.WriteAllBytes(a, Song(3));
        File.SetLastWriteTimeUtc(a, DateTime.UtcNow.AddMinutes(5));
        WriteFile(Path.Combine(_dir.FullName, "d.wav"), Song(4));

        var summary = _indexer.Index(_dir.FullName);

        Assert.Equal((1, 1, 1), (summary.Added, summary.Updated, summary.Unchanged));
        Assert.Equal(2, summary.Fingerprinted);
    }

    [Fact]
    public void Index_FailedEntry_HasPathAndReason()
    {
        var bad = WriteFile(Path.Combine(_dir.FullName, "bad.flac"), new byte[16]);

        var summary = _indexer.Index(_dir.FullName);

        var entry = Assert.Single(summary.Failed);
        Assert.StartsWith(bad + ": ", entry, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(entry.Substring(bad.Length + 2)));
    }
}
