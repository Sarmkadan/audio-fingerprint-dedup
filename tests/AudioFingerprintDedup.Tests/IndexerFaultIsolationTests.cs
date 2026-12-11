namespace AudioFingerprintDedup.Tests;

public sealed class IndexerFaultIsolationTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("afdedup-fault-");
    private readonly SqliteFingerprintStore _store = SqliteFingerprintStore.OpenInMemory();

    public void Dispose()
    {
        _store.Dispose();
        _dir.Delete(true);
    }

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_dir.FullName, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] Song(int seed) => TestAudio.Wav16(11025, TestAudio.Melody(seed, 6, 11025));

    private LibraryIndexer CreateIndexer(IPcmDecoder stub) =>
        new(_store, new AudioDecoder([stub]), new ChromaFingerprinter());

    [Fact]
    public void Index_UnexpectedExceptionType_IsReportedAndRunContinues()
    {
        Write("good-1.wav", Song(1));
        Write("bad-1.wav", Song(2));
        Write("good-2.wav", Song(3));

        var summary = CreateIndexer(new ThrowingForBadFilesDecoder(new InvalidOperationException("boom"))).Index(_dir.FullName);

        Assert.Equal(2, summary.Added);
        var failure = Assert.Single(summary.Failed);
        Assert.Contains("bad-1.wav", failure, StringComparison.Ordinal);
        Assert.Contains("InvalidOperationException", failure, StringComparison.Ordinal);
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2201", Justification = "The test must simulate the runtime's OutOfMemoryException.")]
    public void Index_OutOfMemory_Propagates()
    {
        Write("bad-1.wav", Song(1));

        Assert.Throws<OutOfMemoryException>(() =>
            CreateIndexer(new ThrowingForBadFilesDecoder(new OutOfMemoryException())).Index(_dir.FullName));
    }

    [Fact]
    public void Index_FlacWithZeroSampleRate_DoesNotAbortRun()
    {
        var samples = TestAudio.ToInt16(TestAudio.Melody(4, 6, 11025)).Select(v => (int)v).ToArray();
        var flac = FlacTestEncoder.Encode([samples], 11025);
        // STREAMINFO starts after "fLaC" (4) and the metadata block header (4); its 10-byte block/frame size
        // fields come first, so the 20-bit sample rate occupies bytes 18-19 and the high nibble of byte 20.
        flac[18] = 0;
        flac[19] = 0;
        flac[20] &= 0x0F;
        Write("zero-rate.flac", flac);
        Write("good-1.wav", Song(5));

        var summary = new LibraryIndexer(_store, AudioDecoder.CreateDefault(), new ChromaFingerprinter()).Index(_dir.FullName);

        // Both files are accounted for: the WAV is indexed and the zero-rate FLAC is either indexed or reported.
        Assert.Equal(2, summary.Added + summary.Failed.Count);
        Assert.True(summary.Added >= 1);
    }

    /// <summary>Throws the given exception for files named bad-*.wav and delegates to <see cref="WavDecoder"/> otherwise.</summary>
    private sealed class ThrowingForBadFilesDecoder(Exception toThrow) : IPcmDecoder
    {
        private readonly WavDecoder _wav = new();

        public bool CanDecode(string path) => path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase);

        public PcmAudio Decode(Stream stream)
        {
            if (stream is FileStream file && Path.GetFileName(file.Name).StartsWith("bad-", StringComparison.Ordinal))
            {
                throw toThrow;
            }

            return _wav.Decode(stream);
        }
    }
}
