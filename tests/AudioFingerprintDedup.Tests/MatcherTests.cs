namespace AudioFingerprintDedup.Tests;

public sealed class MatcherTests : IDisposable
{
    private const int Rate = 11025;
    private readonly SqliteFingerprintStore _store = SqliteFingerprintStore.OpenInMemory();
    private readonly ChromaFingerprinter _fp = new();

    public void Dispose() => _store.Dispose();

    private Fingerprint Fp(float[] samples, int rate = Rate) => _fp.Compute(new PcmAudio(samples, rate, 1));

    private long Add(string path, float[] samples, int rate = Rate)
    {
        var fp = Fp(samples, rate);
        return _store.Upsert(new FileRecord(0, path, 0, 0, path, fp.DurationSeconds, fp.Hashes.Length), fp);
    }

    [Fact]
    public void Match_IdenticalAudio_ScoresOne()
    {
        var song = TestAudio.Melody(10, 20, Rate);
        Add("/song.wav", song);

        var result = Assert.Single(new Matcher(_store).Match(Fp(song)));

        Assert.Equal(1.0, result.Confidence, 3);
        Assert.Equal(0, result.OffsetFrames);
    }

    [Fact]
    public void Match_TrimmedClip_FindsOriginalWithOffset()
    {
        var song = TestAudio.Melody(11, 30, Rate);
        Add("/song.wav", song);
        var clip = TestAudio.Slice(song, 7.3, 15, Rate);

        var result = Assert.Single(new Matcher(_store).Match(Fp(clip), 0.5));

        Assert.True(result.Confidence > 0.8, $"confidence {result.Confidence}");
        Assert.InRange(result.OffsetSeconds, 7.0, 7.6);
    }

    [Fact]
    public void Match_ResampledAndNoisyCopy_StillMatches()
    {
        var song = TestAudio.Melody(12, 20, 44100);
        Add("/song.wav", song, 44100);
        var copy = TestAudio.AddNoise(TestAudio.Melody(12, 20, 22050), 0.02, 5);

        var result = Assert.Single(new Matcher(_store).Match(Fp(copy, 22050), 0.5));

        Assert.True(result.Confidence > 0.8, $"confidence {result.Confidence}");
    }

    [Fact]
    public void Match_UnrelatedAudio_ReturnsNothing()
    {
        Add("/a.wav", TestAudio.Melody(13, 20, Rate));
        Add("/noise.wav", TestAudio.Noise(20, Rate, 3));
        Add("/sweep.wav", TestAudio.Sweep(60, 4000, 20, Rate));

        Assert.Empty(new Matcher(_store).Match(Fp(TestAudio.Melody(14, 20, Rate)), 0.5));
    }

    [Fact]
    public void Match_ExcludeFileId_SkipsSelf()
    {
        var song = TestAudio.Melody(15, 10, Rate);
        var id = Add("/song.wav", song);

        Assert.Empty(new Matcher(_store).Match(Fp(song), 0.5, id));
    }

    [Fact]
    public void Score_CountsFramesWithinBitTolerance()
    {
        uint[] query = [0b1111, 0b1010, 0];
        uint[] stored = [99, 0b1110, 0b0000_1010_0000_0011, 7];

        Assert.Equal(0.5, Matcher.Score(query, stored, 1, 1), 6);
        Assert.Equal(1.0, Matcher.Score(query, stored, 1, 8), 6);
        Assert.Equal(0.0, Matcher.Score(query, [0u, 0u], 0, 8), 6);
    }
}
