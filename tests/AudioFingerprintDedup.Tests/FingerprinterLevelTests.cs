using System.Numerics;

namespace AudioFingerprintDedup.Tests;

public class FingerprinterLevelTests
{
    private const int Rate = 11025;
    private readonly ChromaFingerprinter _fp = new();
    private readonly ChromaFingerprinter _fpAbsoluteOnly = new(new FingerprinterOptions { RelativeSilence = 0 });

    private static float[] Scale(float[] signal, double factor) =>
        signal.Select(v => (float)(v * factor)).ToArray();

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
    public void Compute_AttenuatedBy40Db_MatchesFullLevelFingerprint()
    {
        var full = TestAudio.Melody(5, 12, Rate);
        var quiet = Scale(full, 0.01);

        var a = _fp.Compute(new PcmAudio(full, Rate, 1));
        var b = _fp.Compute(new PcmAudio(quiet, Rate, 1));

        Assert.Equal(a.Hashes.Length, b.Hashes.Length);
        Assert.True(BitErrorRate(a.Hashes, b.Hashes) < 0.03, $"BER {BitErrorRate(a.Hashes, b.Hashes):P2}");
        Assert.Equal(a.AudibleFrames, b.AudibleFrames);
    }

    [Fact]
    public void Compute_FullLevelAudio_UnchangedByRelativeGate()
    {
        var audio = new PcmAudio(TestAudio.Melody(5, 12, Rate), Rate, 1);

        Assert.Equal(_fpAbsoluteOnly.Compute(audio).Hashes, _fp.Compute(audio).Hashes);
    }

    [Fact]
    public void Compute_DigitalSilence_StillAllSilent()
    {
        var fp = _fp.Compute(new PcmAudio(new float[Rate * 3], Rate, 1));

        Assert.NotEmpty(fp.Hashes);
        Assert.Equal(0, fp.AudibleFrames);
    }

    [Fact]
    public void Compute_NoiseFloorAt1e8_StillSilent()
    {
        var noise = TestAudio.Noise(3, Rate, seed: 9, amplitude: 1e-8);
        var fp = _fp.Compute(new PcmAudio(noise, Rate, 1));

        Assert.NotEmpty(fp.Hashes);
        Assert.Equal(0, fp.AudibleFrames);
    }

    [Fact]
    public void Compute_MatchesAcrossLevels_ThroughMatcher()
    {
        using var store = SqliteFingerprintStore.OpenInMemory();
        var loud = _fp.Compute(new PcmAudio(TestAudio.Melody(5, 12, Rate), Rate, 1));
        store.Upsert(new FileRecord(0, "/loud.wav", 0, 0, "/loud.wav", loud.DurationSeconds, loud.Hashes.Length), loud);

        var query = _fp.Compute(new PcmAudio(Scale(TestAudio.Melody(5, 12, Rate), 0.01), Rate, 1));
        var result = Assert.Single(new Matcher(store).Match(query));

        Assert.True(result.Confidence > 0.9, $"confidence {result.Confidence}");
    }
}
