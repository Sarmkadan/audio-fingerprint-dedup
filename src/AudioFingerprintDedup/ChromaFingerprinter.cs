namespace AudioFingerprintDedup;

/// <summary>
/// Options for <see cref="ChromaFingerprinter"/>.
/// </summary>
public sealed record FingerprinterOptions
{
    /// <summary>Gets the STFT frame length in samples (power of two).</summary>
    public int FrameSize { get; init; } = 4096;

    /// <summary>Gets the hop between frames in samples.</summary>
    public int HopSize { get; init; } = 1024;

    /// <summary>Gets the number of frames the chroma features are averaged over.</summary>
    public int SmoothingFrames { get; init; } = 4;

    /// <summary>Gets the RMS level (linear, full scale = 1) below which a frame is treated as silence.</summary>
    public double SilenceRms { get; init; } = 1e-3;

    /// <summary>
    /// Gets the factor applied to the file's 95th-percentile frame RMS to derive a silence gate for quiet files.
    /// The gate never exceeds <see cref="SilenceRms"/>, so files at normal level are unaffected. Zero or negative
    /// disables the relative gate and uses <see cref="SilenceRms"/> alone.
    /// </summary>
    public double RelativeSilence { get; init; } = 1e-2;
}

/// <summary>
/// Chromaprint-style fingerprinter: resamples to 11025 Hz, computes STFT frames, folds the spectrum into
/// 12 chroma classes plus 9 log-spaced energy bands and hashes the relations between them into 32 bits per frame.
/// </summary>
public sealed class ChromaFingerprinter : IFingerprinter
{
    /// <summary>Sample rate all audio is converted to before analysis.</summary>
    public const int TargetSampleRate = 11025;

    private const int ChromaBins = 12;
    private const int Bands = 9;
    private const double MinFrequency = 55.0;
    private const double MaxFrequency = 3520.0;
    private const double AbsoluteSilenceFloor = 1e-7;

    private readonly FingerprinterOptions _options;
    private readonly int[] _chromaOfBin;
    private readonly int[] _bandOfBin;
    private readonly double[] _window;

    /// <summary>Creates a fingerprinter with the given options.</summary>
    public ChromaFingerprinter(FingerprinterOptions? options = null)
    {
        _options = options ?? new FingerprinterOptions();
        var n = _options.FrameSize;
        if (n < 256 || (n & (n - 1)) != 0)
        {
            throw new ArgumentException("FrameSize must be a power of two of at least 256.", nameof(options));
        }

        if (_options.HopSize < 1 || _options.HopSize > n)
        {
            throw new ArgumentException("HopSize must be between 1 and FrameSize.", nameof(options));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(_options.SmoothingFrames, 1, nameof(options));

        _window = new double[n];
        for (var i = 0; i < n; i++)
        {
            _window[i] = 0.5 - (0.5 * Math.Cos(2 * Math.PI * i / (n - 1)));
        }

        _chromaOfBin = new int[(n / 2) + 1];
        _bandOfBin = new int[(n / 2) + 1];
        var bandEdges = new double[Bands + 1];
        for (var b = 0; b <= Bands; b++)
        {
            bandEdges[b] = 200.0 * Math.Pow(4000.0 / 200.0, (double)b / Bands);
        }

        for (var k = 0; k <= n / 2; k++)
        {
            var freq = (double)k * TargetSampleRate / n;
            _chromaOfBin[k] = -1;
            _bandOfBin[k] = -1;
            if (freq >= MinFrequency && freq <= MaxFrequency)
            {
                var note = (12 * Math.Log2(freq / 440.0)) + 69;
                _chromaOfBin[k] = (((int)Math.Round(note) % 12) + 12) % 12;
            }

            for (var b = 0; b < Bands; b++)
            {
                if (freq >= bandEdges[b] && freq < bandEdges[b + 1])
                {
                    _bandOfBin[k] = b;
                }
            }
        }
    }

    /// <summary>Gets the options in use.</summary>
    public FingerprinterOptions Options => _options;

    /// <inheritdoc />
    public Fingerprint Compute(PcmAudio audio)
    {
        ArgumentNullException.ThrowIfNull(audio);
        var pcm = Resampler.Resample(ReplaceNonFinite(audio), TargetSampleRate).Samples;
        var n = _options.FrameSize;
        var hop = _options.HopSize;
        var frameSeconds = (double)hop / TargetSampleRate;
        if (pcm.Length < n)
        {
            return new Fingerprint([], frameSeconds, audio.DurationSeconds);
        }

        var frameCount = 1 + ((pcm.Length - n) / hop);
        var chroma = new double[frameCount][];
        var bands = new double[frameCount][];
        var rms = new double[frameCount];
        var silent = new bool[frameCount];
        var re = new double[n];
        var im = new double[n];

        for (var f = 0; f < frameCount; f++)
        {
            var offset = f * hop;
            double energy = 0;
            for (var i = 0; i < n; i++)
            {
                double s = pcm[offset + i];
                energy += s * s;
                re[i] = s * _window[i];
                im[i] = 0;
            }

            rms[f] = Math.Sqrt(energy / n);
            Fft.Transform(re, im);

            var c = new double[ChromaBins];
            var e = new double[Bands];
            for (var k = 1; k <= n / 2; k++)
            {
                var power = (re[k] * re[k]) + (im[k] * im[k]);
                if (_chromaOfBin[k] >= 0)
                {
                    c[_chromaOfBin[k]] += power;
                }

                if (_bandOfBin[k] >= 0)
                {
                    e[_bandOfBin[k]] += power;
                }
            }

            Normalize(c);
            for (var b = 0; b < Bands; b++)
            {
                e[b] = Math.Log10(e[b] + 1e-9);
            }

            chroma[f] = c;
            bands[f] = e;
        }

        var gate = SilenceGate(rms);
        for (var f = 0; f < frameCount; f++)
        {
            silent[f] = rms[f] < gate;
        }

        var hashes = new uint[frameCount];
        var smoothC = new double[ChromaBins];
        var smoothE = new double[Bands];
        for (var f = 0; f < frameCount; f++)
        {
            if (silent[f])
            {
                continue;
            }

            Array.Clear(smoothC);
            Array.Clear(smoothE);
            var used = 0;
            for (var j = Math.Max(0, f - _options.SmoothingFrames + 1); j <= f; j++)
            {
                if (silent[j])
                {
                    continue;
                }

                for (var i = 0; i < ChromaBins; i++)
                {
                    smoothC[i] += chroma[j][i];
                }

                for (var b = 0; b < Bands; b++)
                {
                    smoothE[b] += bands[j][b];
                }

                used++;
            }

            for (var b = 0; b < Bands; b++)
            {
                smoothE[b] /= used;
            }

            var hash = HashFrame(smoothC, smoothE);
            hashes[f] = hash == 0 ? 1u : hash;
        }

        return new Fingerprint(hashes, frameSeconds, audio.DurationSeconds);
    }

    /// <summary>
    /// Returns the frame RMS below which a frame counts as silence. This is <see cref="FingerprinterOptions.SilenceRms"/>
    /// unless the file is quieter than that, in which case it is <see cref="FingerprinterOptions.RelativeSilence"/>
    /// times the 95th-percentile RMS of the non-zero frames, floored at <see cref="AbsoluteSilenceFloor"/>.
    /// </summary>
    private double SilenceGate(double[] rms)
    {
        if (_options.RelativeSilence <= 0)
        {
            return _options.SilenceRms;
        }

        double reference = 0;
        var audible = rms.Where(v => v > 0).ToArray();
        if (audible.Length > 0)
        {
            Array.Sort(audible);
            reference = audible[Math.Min(audible.Length - 1, (int)(0.95 * audible.Length))];
        }

        return Math.Max(AbsoluteSilenceFloor, Math.Min(_options.SilenceRms, reference * _options.RelativeSilence));
    }

    internal static uint HashFrame(double[] chroma, double[] bands)
    {
        uint hash = 0;
        var mean = chroma.Average();
        for (var i = 0; i < ChromaBins; i++)
        {
            if (chroma[i] > mean)
            {
                hash |= 1u << i;
            }

            if (chroma[i] > chroma[(i + 1) % ChromaBins])
            {
                hash |= 1u << (ChromaBins + i);
            }
        }

        for (var b = 0; b < Bands - 1; b++)
        {
            if (bands[b] > bands[b + 1])
            {
                hash |= 1u << ((2 * ChromaBins) + b);
            }
        }

        return hash;
    }

    /// <summary>
    /// Returns <paramref name="audio"/> unchanged when all samples are finite; otherwise returns a copy in which
    /// NaN and infinite samples are replaced by zero, so they read as silence instead of poisoning the spectrum.
    /// The caller's sample array is never modified.
    /// </summary>
    private static PcmAudio ReplaceNonFinite(PcmAudio audio)
    {
        var samples = audio.Samples;
        var firstBad = -1;
        for (var i = 0; i < samples.Length; i++)
        {
            if (!float.IsFinite(samples[i]))
            {
                firstBad = i;
                break;
            }
        }

        if (firstBad < 0)
        {
            return audio;
        }

        var copy = (float[])samples.Clone();
        for (var i = firstBad; i < copy.Length; i++)
        {
            if (!float.IsFinite(copy[i]))
            {
                copy[i] = 0f;
            }
        }

        return audio with { Samples = copy };
    }

    private static void Normalize(double[] values)
    {
        double norm = 0;
        foreach (var v in values)
        {
            norm += v * v;
        }

        norm = Math.Sqrt(norm);
        if (norm < 1e-12)
        {
            return;
        }

        for (var i = 0; i < values.Length; i++)
        {
            values[i] /= norm;
        }
    }
}
