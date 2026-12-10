using System.Numerics;

namespace AudioFingerprintDedup.Tests;

public class FingerprinterTests
{
    private readonly ChromaFingerprinter _fp = new();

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

    [Fact]
    public void Compute_IsDeterministic()
    {
        var audio = new PcmAudio(TestAudio.Melody(3, 5, 11025), 11025, 1);
        Assert.Equal(_fp.Compute(audio).Hashes, _fp.Compute(audio).Hashes);
    }

    [Fact]
    public void Compute_FrameCountFollowsHopSize()
    {
        var audio = new PcmAudio(TestAudio.Melody(3, 5, 11025), 11025, 1);
        var fp = _fp.Compute(audio);

        Assert.Equal(1 + ((audio.Samples.Length - 4096) / 1024), fp.Hashes.Length);
        Assert.Equal(1024.0 / 11025, fp.FrameSeconds, 6);
        Assert.Equal(5.0, fp.DurationSeconds, 3);
    }

    [Fact]
    public void Compute_Silence_ProducesOnlySilentFrames()
    {
        var fp = _fp.Compute(new PcmAudio(new float[11025 * 3], 11025, 1));
        Assert.NotEmpty(fp.Hashes);
        Assert.All(fp.Hashes, h => Assert.Equal(0u, h));
        Assert.Equal(0, fp.AudibleFrames);
    }

    [Fact]
    public void Compute_ShorterThanOneFrame_ReturnsEmpty()
    {
        var fp = _fp.Compute(new PcmAudio(new float[1000], 11025, 1));
        Assert.Empty(fp.Hashes);
    }

    [Fact]
    public void Compute_DifferentMelodies_HaveHighBitErrorRate()
    {
        var a = _fp.Compute(new PcmAudio(TestAudio.Melody(1, 8, 11025), 11025, 1));
        var b = _fp.Compute(new PcmAudio(TestAudio.Melody(2, 8, 11025), 11025, 1));
        Assert.True(BitErrorRate(a.Hashes, b.Hashes) > 0.25);
    }

    [Fact]
    public void Compute_SameMelodyAtHigherRate_HasLowBitErrorRate()
    {
        var a = _fp.Compute(new PcmAudio(TestAudio.Melody(1, 8, 11025), 11025, 1));
        var b = _fp.Compute(new PcmAudio(TestAudio.Melody(1, 8, 44100), 44100, 1));
        Assert.Equal(a.Hashes.Length, b.Hashes.Length);
        Assert.True(BitErrorRate(a.Hashes, b.Hashes) < 0.05);
    }

    [Fact]
    public void Constructor_RejectsNonPowerOfTwoFrame()
    {
        Assert.Throws<ArgumentException>(() => new ChromaFingerprinter(new FingerprinterOptions { FrameSize = 3000 }));
    }
}
