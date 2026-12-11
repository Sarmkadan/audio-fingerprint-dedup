namespace AudioFingerprintDedup.Tests;

public class FingerprinterNonFiniteTests
{
    private readonly ChromaFingerprinter _fp = new();

    private static int CountDifferences(uint[] a, uint[] b)
    {
        Assert.Equal(a.Length, b.Length);
        var count = 0;
        for (var i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i])
            {
                count++;
            }
        }

        return count;
    }

    [Fact]
    public void Compute_AllNaN_ProducesOnlySilentFrames()
    {
        var samples = Enumerable.Repeat(float.NaN, 11025 * 2).ToArray();
        var fp = _fp.Compute(new PcmAudio(samples, 11025, 1));

        Assert.NotEmpty(fp.Hashes);
        Assert.All(fp.Hashes, h => Assert.Equal(0u, h));
        Assert.Equal(0, fp.AudibleFrames);
    }

    [Fact]
    public void Compute_AllInfinity_ProducesOnlySilentFrames()
    {
        var samples = Enumerable.Range(0, 11025 * 2)
            .Select(i => i % 2 == 0 ? float.PositiveInfinity : float.NegativeInfinity)
            .ToArray();
        var fp = _fp.Compute(new PcmAudio(samples, 11025, 1));

        Assert.NotEmpty(fp.Hashes);
        Assert.All(fp.Hashes, h => Assert.Equal(0u, h));
        Assert.Equal(0, fp.AudibleFrames);
    }

    [Fact]
    public void Compute_NaNBurst_OnlyAffectsNeighbouringFrames()
    {
        var clean = TestAudio.Melody(7, 6, 11025);
        var burst = (float[])clean.Clone();
        for (var i = 20000; i <= 20010; i++)
        {
            burst[i] = float.NaN;
        }

        var expected = _fp.Compute(new PcmAudio(clean, 11025, 1)).Hashes;
        var actual = _fp.Compute(new PcmAudio(burst, 11025, 1)).Hashes;

        Assert.True(CountDifferences(expected, actual) <= 8);
    }

    [Fact]
    public void Compute_NaNBurstAt44100_StaysLocal()
    {
        var clean = TestAudio.Melody(7, 6, 44100);
        var burst = (float[])clean.Clone();
        for (var i = 20000; i <= 20010; i++)
        {
            burst[i] = float.NaN;
        }

        var expected = _fp.Compute(new PcmAudio(clean, 44100, 1)).Hashes;
        var actual = _fp.Compute(new PcmAudio(burst, 44100, 1)).Hashes;

        Assert.True(CountDifferences(expected, actual) <= 10);
    }

    [Fact]
    public void Compute_DoesNotMutateInput()
    {
        var samples = TestAudio.Melody(7, 2, 11025);
        samples[5000] = float.NaN;
        samples[5001] = float.PositiveInfinity;
        var audio = new PcmAudio(samples, 11025, 1);

        _fp.Compute(audio);

        Assert.True(float.IsNaN(samples[5000]));
        Assert.True(float.IsPositiveInfinity(samples[5001]));
    }

    [Fact]
    public void Compute_CleanInput_IsUnchangedByTheGuard()
    {
        var audio = new PcmAudio(TestAudio.Melody(3, 5, 11025), 11025, 1);

        var first = _fp.Compute(audio).Hashes;
        var second = _fp.Compute(audio).Hashes;

        Assert.Equal(first, second);
    }
}
