namespace AudioFingerprintDedup.Tests;

public sealed class PcmAudioTests
{
    [Fact]
    public void Downmix_Mono_ReturnsIndependentCopy()
    {
        var source = new float[] { 0.25f, -0.5f, 0.75f };

        var mono = PcmAudio.Downmix(source, 1);

        Assert.Equal(source, mono);
        mono[0] = 99f;
        Assert.Equal(0.25f, source[0]);
    }

    [Fact]
    public void Downmix_PartialTrailingFrame_IsDropped()
    {
        // 7 samples at 3 channels: two whole frames, the trailing single sample (100) is discarded.
        var interleaved = new float[] { 1f, 2f, 3f, 4f, 5f, 6f, 100f };

        var mono = PcmAudio.Downmix(interleaved, 3);

        float[] expected = { 2f, 5f };
        Assert.Equal(expected, mono);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(6)]
    public void Downmix_Empty_ReturnsEmpty(int channels)
    {
        var mono = PcmAudio.Downmix(ReadOnlySpan<float>.Empty, channels);

        Assert.Empty(mono);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Downmix_InvalidChannelCount_Throws(int channels)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PcmAudio.Downmix(new float[] { 1f, 2f }, channels));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(6)]
    [InlineData(8)]
    public void Downmix_MultiChannel_MatchesReference(int channels)
    {
        const int frames = 1000;
        var random = new Random(4200 + channels);
        var interleaved = new float[frames * channels];
        for (var i = 0; i < interleaved.Length; i++)
        {
            interleaved[i] = (float)((random.NextDouble() * 2) - 1);
        }

        var mono = PcmAudio.Downmix(interleaved, channels);

        Assert.Equal(frames, mono.Length);
        for (var i = 0; i < frames; i++)
        {
            double sum = 0;
            for (var c = 0; c < channels; c++)
            {
                sum += interleaved[(i * channels) + c];
            }

            var expected = sum / channels;
            Assert.True(Math.Abs(expected - mono[i]) <= 1e-6, $"frame {i}: expected {expected}, got {mono[i]}");
        }
    }

    [Fact]
    public void Downmix_ExtremeStereoValues_ProduceNoNaN()
    {
        var interleaved = new float[] { 1f, 1f, -1f, -1f, 1f, -1f, -1f, 1f };

        var mono = PcmAudio.Downmix(interleaved, 2);

        Assert.Equal(new float[] { 1f, -1f, 0f, 0f }, mono);
        Assert.All(mono, s => Assert.False(float.IsNaN(s)));
    }

    [Fact]
    public void Downmix_FloatMaxValueStereo_OverflowsToInfinity()
    {
        // The sum is accumulated in float, so float.MaxValue + float.MaxValue is Infinity before the division.
        // Today's behaviour is pinned here: the result is Infinity, not MaxValue.
        var interleaved = new float[] { float.MaxValue, float.MaxValue };

        var mono = PcmAudio.Downmix(interleaved, 2);

        Assert.Equal(new[] { float.PositiveInfinity }, mono);
    }

    [Fact]
    public void Downmix_AntiPhaseStereo_CancelsToSilence()
    {
        // Known limitation: a phase-inverted pair (R = -L) averages to exact silence, so the content is lost.
        var interleaved = new float[] { 0.5f, -0.5f, 0.25f, -0.25f, -0.75f, 0.75f };

        var mono = PcmAudio.Downmix(interleaved, 2);

        float[] expected = { 0f, 0f, 0f };
        Assert.Equal(expected, mono);
    }

    [Theory]
    [InlineData(0, 100, 0.0)]
    [InlineData(44100, 0, 0.0)]
    [InlineData(44100, 44100, 1.0)]
    [InlineData(8000, 4000, 0.5)]
    public void DurationSeconds_Cases(int sampleRate, int sampleCount, double expectedSeconds)
    {
        var audio = new PcmAudio(new float[sampleCount], sampleRate, 1);

        Assert.Equal(expectedSeconds, audio.DurationSeconds);
    }
}
