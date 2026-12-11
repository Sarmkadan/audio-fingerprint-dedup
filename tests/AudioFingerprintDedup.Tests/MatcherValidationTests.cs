using AudioFingerprintDedup.Cli;

namespace AudioFingerprintDedup.Tests;

public sealed class MatcherValidationTests : IDisposable
{
    private const int Rate = 11025;
    private readonly SqliteFingerprintStore _store = SqliteFingerprintStore.OpenInMemory();
    private readonly ChromaFingerprinter _fp = new();
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("afdedup-validation-");

    public void Dispose()
    {
        _store.Dispose();
        _dir.Delete(true);
    }

    private Fingerprint Fp(float[] samples) => _fp.Compute(new PcmAudio(samples, Rate, 1));

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(-0.01)]
    [InlineData(1.01)]
    [InlineData(double.PositiveInfinity)]
    public void Match_RejectsInvalidMinConfidence(double minConfidence)
    {
        var query = Fp(TestAudio.Melody(20, 10, Rate));

        Assert.Throws<ArgumentOutOfRangeException>(() => new Matcher(_store).Match(query, minConfidence));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(1.0)]
    public void Match_AcceptsBoundaryConfidence(double minConfidence)
    {
        var song = TestAudio.Melody(21, 10, Rate);
        var fp = Fp(song);
        _store.Upsert(new FileRecord(0, "/song.wav", 0, 0, "/song.wav", fp.DurationSeconds, fp.Hashes.Length), fp);

        var result = Assert.Single(new Matcher(_store).Match(fp, minConfidence));

        Assert.Equal(1.0, result.Confidence, 3);
    }

    [Theory]
    [InlineData(nameof(MatcherOptions.MinMatchingHashes), 0)]
    [InlineData(nameof(MatcherOptions.MaxBitErrors), -1)]
    [InlineData(nameof(MatcherOptions.MaxBitErrors), 33)]
    [InlineData(nameof(MatcherOptions.PeaksToRefine), 0)]
    [InlineData(nameof(MatcherOptions.RefineRadius), -1)]
    public void Constructor_RejectsInvalidOptions(string property, int value)
    {
        var options = property switch
        {
            nameof(MatcherOptions.MinMatchingHashes) => new MatcherOptions { MinMatchingHashes = value },
            nameof(MatcherOptions.MaxBitErrors) => new MatcherOptions { MaxBitErrors = value },
            nameof(MatcherOptions.PeaksToRefine) => new MatcherOptions { PeaksToRefine = value },
            nameof(MatcherOptions.RefineRadius) => new MatcherOptions { RefineRadius = value },
            _ => throw new ArgumentOutOfRangeException(nameof(property)),
        };

        var ex = Assert.Throws<ArgumentException>(() => new Matcher(_store, options));

        Assert.Contains(property, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Constructor_AcceptsDefaults()
    {
        var matcher = new Matcher(_store);
        var withOptions = new Matcher(_store, new MatcherOptions());

        Assert.NotNull(matcher);
        Assert.NotNull(withOptions);
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("1e999")]
    [InlineData("0,8")]
    public void FindDupes_RejectsNonFiniteThreshold(string value)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var tempDb = Path.Combine(_dir.FullName, "lib.db");

        var code = CliApp.Run(["find-dupes", "--threshold", value, "--db", tempDb], o, e);

        Assert.Equal(2, code);
        Assert.Contains("--threshold must be a number between 0 and 1", e.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("1e999")]
    [InlineData("0,8")]
    public void Match_RejectsNonFiniteThreshold(string value)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var tempDb = Path.Combine(_dir.FullName, "lib.db");

        var code = CliApp.Run(["match", Path.Combine(_dir.FullName, "query.wav"), "--threshold", value, "--db", tempDb], o, e);

        Assert.Equal(2, code);
        Assert.Contains("--threshold must be a number between 0 and 1", e.ToString(), StringComparison.Ordinal);
    }
}
