namespace AudioFingerprintDedup.Tests;

public class ResamplerTests
{
    private static int ZeroCrossings(float[] s)
    {
        var count = 0;
        for (var i = 1; i < s.Length; i++)
        {
            if ((s[i - 1] < 0) != (s[i] < 0))
            {
                count++;
            }
        }

        return count;
    }

    private static double Rms(ReadOnlySpan<float> s)
    {
        double sum = 0;
        foreach (var v in s)
        {
            sum += v * v;
        }

        return Math.Sqrt(sum / s.Length);
    }

    [Fact]
    public void Resample_44100To11025_KeepsDurationAndPitch()
    {
        var src = new PcmAudio(TestAudio.Sine(440, 1.0, 44100), 44100, 1);
        var dst = Resampler.Resample(src, 11025);

        Assert.Equal(11025, dst.SampleRate);
        Assert.Equal(11025, dst.Samples.Length);
        Assert.InRange(ZeroCrossings(dst.Samples), 875, 885);
        Assert.InRange(Rms(dst.Samples.AsSpan(100, 10000)), 0.33, 0.38);
    }

    [Fact]
    public void Resample_Downsampling_RemovesContentAboveNewNyquist()
    {
        var src = new PcmAudio(TestAudio.Sine(9000, 0.5, 44100), 44100, 1);
        var dst = Resampler.Resample(src, 11025);

        Assert.True(Rms(dst.Samples.AsSpan(200, dst.Samples.Length - 400)) < 0.02);
    }

    [Fact]
    public void Resample_Upsampling_PreservesPitch()
    {
        var src = new PcmAudio(TestAudio.Sine(250, 1.0, 8000), 8000, 1);
        var dst = Resampler.Resample(src, 11025);

        Assert.Equal(11025, dst.Samples.Length);
        Assert.InRange(ZeroCrossings(dst.Samples), 495, 505);
    }

    [Fact]
    public void Resample_SameRate_ReturnsSameSamples()
    {
        var src = new PcmAudio([0.1f, 0.2f], 11025, 2);
        var dst = Resampler.Resample(src, 11025);

        Assert.Same(src.Samples, dst.Samples);
        Assert.Equal(2, dst.SourceChannels);
    }
}
