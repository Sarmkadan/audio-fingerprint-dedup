using System.Numerics;

namespace AudioFingerprintDedup.Tests;

/// <summary>
/// Pins the stored fingerprint format: bit layout, lookup key, silence markers, frame timing and golden hashes.
/// Fingerprints are persisted in user databases, so a failure here means existing indexes would be invalidated.
/// </summary>
public class FingerprintFormatTests
{
    private static double BitErrorRate(uint[] a, uint[] b)
    {
        var n = Math.Min(a.Length, b.Length);
        long bits = 0;
        for (var i = 0; i < n; i++)
        {
            bits += BitOperations.PopCount(a[i] ^ b[i]);
        }

        return bits / (32.0 * n);
    }

    private static double[] Flat(double value) => Enumerable.Repeat(value, 12).ToArray();

    private static double[] Flat9(double value) => Enumerable.Repeat(value, 9).ToArray();

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(11)]
    public void HashFrame_SingleDominantChromaBin_SetsExpectedBits(int i)
    {
        var chroma = Flat(0.1);
        chroma[i] = 1.0;

        var hash = ChromaFingerprinter.HashFrame(chroma, Flat9(0.5));

        Assert.NotEqual(0u, hash & (1u << i));
        Assert.NotEqual(0u, hash & (1u << (12 + i)));
        Assert.Equal(0u, hash & (1u << (12 + ((i + 11) % 12))));
        for (var b = 0; b < 12; b++)
        {
            if (b != i)
            {
                Assert.Equal(0u, hash & (1u << b));
            }
        }

        for (var b = 12; b < 24; b++)
        {
            if (b != 12 + i)
            {
                Assert.Equal(0u, hash & (1u << b));
            }
        }

        Assert.Equal(0u, hash & 0xFF00_0000u);
    }

    [Fact]
    public void HashFrame_FlatChroma_HasNoChromaBits()
    {
        var hash = ChromaFingerprinter.HashFrame(Flat(0.5), Flat9(0.5));

        Assert.Equal(0u, hash & 0x00FF_FFFFu);
    }

    [Fact]
    public void HashFrame_DescendingBands_SetsAllBandBits()
    {
        var bands = Enumerable.Range(1, 9).Select(v => (double)(10 - v)).ToArray();

        var hash = ChromaFingerprinter.HashFrame(Flat(0.5), bands);

        Assert.Equal(0xFF00_0000u, hash);
    }

    [Fact]
    public void HashFrame_AscendingBands_SetsNoBandBits()
    {
        var bands = Enumerable.Range(1, 9).Select(v => (double)v).ToArray();

        var hash = ChromaFingerprinter.HashFrame(Flat(0.5), bands);

        Assert.Equal(0u, hash & 0xFF00_0000u);
    }

    [Fact]
    public void LookupKey_DropsBandBits()
    {
        Assert.Equal(0x00123456u, Fingerprint.LookupKey(0xAB123456u));
    }

    [Fact]
    public void Compute_AudibleFrames_AreNeverZero()
    {
        var fp = new ChromaFingerprinter().Compute(new PcmAudio(TestAudio.Noise(3, 11025, seed: 1), 11025, 1));

        Assert.NotEmpty(fp.Hashes);
        Assert.All(fp.Hashes, h => Assert.NotEqual(0u, h));
        Assert.Equal(fp.Hashes.Length, fp.AudibleFrames);
    }

    [Fact]
    public void Compute_LeadingSilence_YieldsZeroThenNonZeroHashes()
    {
        var samples = new float[2 * 11025].Concat(TestAudio.Melody(4, 3, 11025)).ToArray();

        var fp = new ChromaFingerprinter().Compute(new PcmAudio(samples, 11025, 1));

        Assert.All(fp.Hashes.Take(15), h => Assert.Equal(0u, h));
        Assert.All(fp.Hashes.TakeLast(15), h => Assert.NotEqual(0u, h));
    }

    [Fact]
    public void Compute_FrameSeconds_FollowsHop()
    {
        var audio = new PcmAudio(TestAudio.Melody(1, 5, 11025), 11025, 1);

        var defaults = new ChromaFingerprinter().Compute(audio);
        Assert.Equal(1024 / 11025.0, defaults.FrameSeconds, 12);

        var custom = new ChromaFingerprinter(new FingerprinterOptions { FrameSize = 2048, HopSize = 512 }).Compute(audio);
        Assert.Equal(512 / 11025.0, custom.FrameSeconds, 12);
        Assert.Equal(1 + ((audio.Samples.Length - 2048) / 512), custom.Hashes.Length);
    }

    [Fact]
    public void Compute_Duration_IsSourceDuration()
    {
        var audio = new PcmAudio(TestAudio.Melody(1, 3, 44100), 44100, 1);

        var fp = new ChromaFingerprinter().Compute(audio);

        Assert.Equal(3.0, fp.DurationSeconds, 9);
    }

    [Theory]
    [InlineData(0, 4096, 4)]
    [InlineData(4097, 4096, 4)]
    [InlineData(1024, 4096, 0)]
    [InlineData(128, 128, 4)]
    public void Constructor_RejectsBadHopAndSmoothing(int hopSize, int frameSize, int smoothingFrames)
    {
        Assert.ThrowsAny<ArgumentException>(() =>
            new ChromaFingerprinter(new FingerprinterOptions
            {
                HopSize = hopSize,
                FrameSize = frameSize,
                SmoothingFrames = smoothingFrames,
            }));
    }

    // GOLDEN FINGERPRINT: these literals are the stored format. Changing any value means the fingerprint
    // output changed, and every existing database must be re-indexed.
    private static readonly uint[] GoldenMelody11k =
    [
        0xFFCD8448u, 0xFFCD8448u, 0xFDCD84CCu, 0xFDCDC4CCu, 0xFCC9C4CCu, 0xFCC9C484u, 0xFCD94484u, 0xFCD94484u,
        0xF8D94C94u, 0xF0994C94u, 0xD0994890u, 0xD0991890u, 0xD0991899u, 0xD3199899u, 0xDF199089u, 0xDF399089u,
        0xFF2A9089u, 0xFF2A92A9u, 0xF32A92A9u, 0xF32A9221u, 0xF3229221u, 0xF3229329u, 0xFB329329u, 0xFB329109u,
        0xFF329109u, 0xFF33B109u, 0xFF33B31Bu, 0xE923231Bu, 0xE8232312u, 0xE8232212u, 0xE8AB2212u, 0xE8AB2212u,
        0xEDAB2A92u, 0xEDAB2A92u, 0xFDAB3A90u, 0xFDAB3AB1u, 0xFD2A3AB1u, 0xFD2A3221u, 0xFD263221u, 0xFD2A3221u,
    ];

    private static readonly uint[] GoldenMelody44k =
    [
        0xFFCD8448u, 0xFFCD8448u, 0xFDCD84CCu, 0xFDCDC4CCu, 0xFCC9C4CCu, 0xFCC9C484u, 0xFCD94484u, 0xFCD94484u,
        0xF8D94C94u, 0xF0994C94u, 0xD0994890u, 0xD0991890u, 0xD0991899u, 0xD3199899u, 0xDF199089u, 0xDF399089u,
        0xFF2A9089u, 0xFF2A92A9u, 0xF32A92A9u, 0xF32A9221u, 0xF3229221u, 0xF3229329u, 0xFB329329u, 0xFB329109u,
        0xFF329109u, 0xFF33B109u, 0xFF33B31Bu, 0xE923231Bu, 0xE8232312u, 0xE8232212u, 0xE8AB2212u, 0xE8AB2212u,
        0xEDAB2A92u, 0xEDAB2A92u, 0xFDAB3A90u, 0xFDAB3AB1u, 0xFD2A3AB1u, 0xFD2A3221u, 0xFD263221u, 0xFD2A3221u,
    ];

    /// <summary>
    /// Tolerance rather than exact equality: Math.Sin/Math.Cos results can differ in the last bits across operating
    /// systems, which can flip a few comparisons in the chroma and band folding.
    /// </summary>
    [Fact]
    public void Compute_GoldenFingerprint_IsStable()
    {
        var fp = new ChromaFingerprinter();
        var at11k = fp.Compute(new PcmAudio(TestAudio.Melody(1, 5, 11025), 11025, 1)).Hashes;
        var at44k = fp.Compute(new PcmAudio(TestAudio.Melody(1, 5, 44100), 44100, 1)).Hashes;

        Assert.True(at11k.Length >= GoldenMelody11k.Length);
        Assert.True(at44k.Length >= GoldenMelody44k.Length);
        Assert.True(BitErrorRate(at11k.Take(GoldenMelody11k.Length).ToArray(), GoldenMelody11k) <= 0.01);
        Assert.True(BitErrorRate(at44k.Take(GoldenMelody44k.Length).ToArray(), GoldenMelody44k) <= 0.01);
    }
}
