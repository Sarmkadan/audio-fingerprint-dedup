namespace AudioFingerprintDedup;

/// <summary>
/// Band-limited (windowed sinc) sample rate converter.
/// </summary>
public static class Resampler
{
    private const int HalfTaps = 16;

    /// <summary>Resamples mono audio to the target rate, applying an anti-alias low-pass when downsampling.</summary>
    public static PcmAudio Resample(PcmAudio audio, int targetRate)
    {
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentOutOfRangeException.ThrowIfLessThan(targetRate, 1);
        if (audio.SampleRate == targetRate || audio.Samples.Length == 0)
        {
            return audio with { SampleRate = targetRate };
        }

        var input = audio.Samples;
        var ratio = (double)targetRate / audio.SampleRate;
        var cutoff = Math.Min(1.0, ratio) * 0.95;
        var halfWidth = HalfTaps / Math.Min(1.0, ratio);
        var outLength = (int)Math.Floor(input.Length * ratio);
        var output = new float[outLength];

        for (var n = 0; n < outLength; n++)
        {
            var center = n / ratio;
            var start = Math.Max(0, (int)Math.Ceiling(center - halfWidth));
            var end = Math.Min(input.Length - 1, (int)Math.Floor(center + halfWidth));
            double sum = 0;
            double weight = 0;
            for (var k = start; k <= end; k++)
            {
                var x = k - center;
                var w = Sinc(x * cutoff) * cutoff * Blackman(x / halfWidth);
                sum += input[k] * w;
                weight += w;
            }

            output[n] = weight > 1e-9 ? (float)(sum / weight) : 0f;
        }

        return new PcmAudio(output, targetRate, audio.SourceChannels);
    }

    private static double Sinc(double x) => Math.Abs(x) < 1e-12 ? 1.0 : Math.Sin(Math.PI * x) / (Math.PI * x);

    private static double Blackman(double t)
    {
        if (Math.Abs(t) >= 1)
        {
            return 0;
        }

        var p = Math.PI * (t + 1);
        return 0.42 - (0.5 * Math.Cos(p)) + (0.08 * Math.Cos(2 * p));
    }
}
