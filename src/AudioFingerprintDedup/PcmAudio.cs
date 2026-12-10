namespace AudioFingerprintDedup;

/// <summary>
/// Mono PCM audio as normalized floating point samples in the range [-1, 1].
/// </summary>
/// <param name="Samples">Mono samples (multi-channel sources are averaged).</param>
/// <param name="SampleRate">Sample rate in Hz.</param>
/// <param name="SourceChannels">Number of channels in the original stream.</param>
public sealed record PcmAudio(float[] Samples, int SampleRate, int SourceChannels)
{
    /// <summary>
    /// Non-fatal problems found while decoding, such as corrupt frames that were skipped or a failed MD5 check.
    /// Empty when decoding was clean.
    /// </summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>Gets the duration in seconds.</summary>
    public double DurationSeconds => SampleRate == 0 ? 0 : (double)Samples.Length / SampleRate;

    /// <summary>
    /// Averages interleaved channels into a single mono buffer.
    /// </summary>
    public static float[] Downmix(ReadOnlySpan<float> interleaved, int channels)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(channels, 1);
        if (channels == 1)
        {
            return interleaved.ToArray();
        }

        var frames = interleaved.Length / channels;
        var mono = new float[frames];
        for (var i = 0; i < frames; i++)
        {
            float sum = 0;
            for (var c = 0; c < channels; c++)
            {
                sum += interleaved[(i * channels) + c];
            }

            mono[i] = sum / channels;
        }

        return mono;
    }
}
