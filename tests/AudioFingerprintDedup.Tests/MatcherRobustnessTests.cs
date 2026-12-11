namespace AudioFingerprintDedup.Tests;

/// <summary>
/// Matching behaviour under edits a real copy goes through: silence insertion, level changes with clipping,
/// low-pass filtering, short excerpts, sub-hop trim offsets and unrelated music that shares key and tempo.
/// </summary>
public sealed class MatcherRobustnessTests : IDisposable
{
    private const int Rate = 11025;
    private readonly SqliteFingerprintStore _store = SqliteFingerprintStore.OpenInMemory();
    private readonly ChromaFingerprinter _fp = new();

    public void Dispose() => _store.Dispose();

    private Fingerprint Fp(float[] samples, int rate = Rate) => _fp.Compute(new PcmAudio(samples, rate, 1));

    private long Add(string path, float[] samples, int rate = Rate)
    {
        var fp = Fp(samples, rate);
        return _store.Upsert(new FileRecord(0, path, 0, 0, path, fp.DurationSeconds, fp.Hashes.Length), fp);
    }

    /// <summary>All candidates with any score, so the confidence can be asserted even when it is low.</summary>
    private IReadOnlyList<MatchResult> MatchAll(float[] query, int rate = Rate) =>
        new Matcher(_store).Match(Fp(query, rate), minConfidence: 0);

    [Fact]
    public void SilenceGapInMiddle_StillMatches_ReportingFirstSegmentOffset()
    {
        var song = TestAudio.Melody(20, 30, Rate);
        Add("/song.wav", song);
        var split = 15 * Rate;
        var gap = new float[2 * Rate];
        var copy = song[..split].Concat(gap).Concat(song[split..]).ToArray();

        var result = Assert.Single(MatchAll(copy));

        Assert.True(result.Confidence > 0.7, $"confidence {result.Confidence:F3}");
        Assert.Equal(0, result.OffsetFrames);
    }

    [Theory]
    [InlineData(-12.0)]
    [InlineData(6.0)]
    public void LevelChange_WithClipping_StillMatches(double gainDb)
    {
        var song = TestAudio.Melody(21, 20, Rate);
        Add("/song.wav", song);
        var gain = Math.Pow(10, gainDb / 20);
        var copy = song.Select(v => (float)Math.Clamp(v * gain, -1.0, 1.0)).ToArray();
        var clipped = copy.Count(v => Math.Abs(v) >= 1f);

        var result = Assert.Single(MatchAll(copy));

        Assert.True(result.Confidence > 0.8, $"confidence {result.Confidence:F3} at {gainDb} dB, {clipped} clipped samples");
        Assert.Equal(gainDb > 0, clipped > 0);
    }

    [Fact]
    public void LowPassedAt3kHz_StillMatches()
    {
        var song = TestAudio.Melody(22, 20, Rate);
        Add("/song.wav", song);
        var filtered = LowPassFir(song, 3000, Rate, taps: 101);

        var result = Assert.Single(MatchAll(filtered));

        Assert.True(result.Confidence > 0.7, $"confidence {result.Confidence:F3}");
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(2.0)]
    public void ShortExcerpt_OfSixtySecondSong_MatchesAtCorrectOffset(double seconds)
    {
        var song = TestAudio.Melody(23, 60, Rate);
        Add("/song.wav", song);
        var clip = TestAudio.Slice(song, 31.4, seconds, Rate);

        var result = Assert.Single(new Matcher(_store).Match(Fp(clip), 0.5));

        Assert.True(result.Confidence > 0.8, $"confidence {result.Confidence:F3} for {seconds} s");
        Assert.InRange(result.OffsetSeconds, 31.2, 31.6);
    }

    [Fact]
    public void ShortExcerpt_BelowMinimumLength_IsNotMatched()
    {
        // Documents the lower bound: fewer than four analysis frames (about 0.65 s at 11025 Hz) cannot
        // produce enough exact hash hits to vote, so a shorter excerpt yields no candidate at all.
        var song = TestAudio.Melody(23, 60, Rate);
        Add("/song.wav", song);
        var clip = TestAudio.Slice(song, 31.4, 0.5, Rate);

        Assert.Empty(MatchAll(clip));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    [InlineData(511)]
    [InlineData(777)]
    public void SubHopTrimOffset_MatchesAtCorrectOffset(int extraSamples)
    {
        // Trims that are not multiples of the 1024-sample hop change which samples each STFT window sees.
        // The confidence must not depend on where the trim lands relative to the frame grid.
        var song = TestAudio.Melody(24, 60, Rate);
        Add("/song.wav", song);
        var start = (20 * Rate) + extraSamples;
        var clip = song.AsSpan(start, 15 * Rate).ToArray();

        var result = Assert.Single(MatchAll(clip));

        Assert.True(result.Confidence > 0.8, $"confidence {result.Confidence:F3} at trim {extraSamples}");
        Assert.Equal(start / (double)Rate, result.OffsetSeconds, 0.1);
    }

    [Fact]
    public void SubHopTrimOffsets_ConfidenceSpreadBelowTenth()
    {
        var song = TestAudio.Melody(24, 60, Rate);
        Add("/song.wav", song);
        var scores = new List<double>();
        foreach (var extra in new[] { 0, 100, 511, 777 })
        {
            var clip = song.AsSpan((20 * Rate) + extra, 15 * Rate).ToArray();
            scores.Add(Assert.Single(MatchAll(clip)).Confidence);
        }

        Assert.True(scores.Max() - scores.Min() < 0.1, $"spread {scores.Max() - scores.Min():F3}: {string.Join(", ", scores.Select(s => s.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)))}");
    }

    [Fact]
    public void SameKeyAndTempo_DifferentNoteOrder_StaysBelowHalf()
    {
        var a = KeyedPhrase(seed: 1);
        var b = KeyedPhrase(seed: 2);
        Add("/a.wav", a);

        var control = Assert.Single(MatchAll(a));
        Assert.True(control.Confidence > 0.9, $"control confidence {control.Confidence:F3}");

        foreach (var candidate in MatchAll(b))
        {
            Assert.True(candidate.Confidence < 0.5, $"confidence {candidate.Confidence:F3}");
        }
    }

    [Fact]
    public void SilentFiles_NeverMatchAnything()
    {
        Add("/silence.wav", new float[Rate * 30]);
        Add("/dither.wav", TestAudio.Noise(30, Rate, seed: 4, amplitude: 1e-8));
        var matcher = new Matcher(_store);

        Assert.Equal(0, Fp(new float[Rate * 30]).AudibleFrames);
        Assert.Empty(matcher.Match(Fp(new float[Rate * 30]), minConfidence: 0));
        Assert.Empty(matcher.Match(Fp(TestAudio.Melody(25, 20, Rate)), minConfidence: 0));
        Assert.Empty(matcher.Match(Fp(TestAudio.Noise(20, Rate, seed: 5, amplitude: 1e-8)), minConfidence: 0));
    }

    /// <summary>
    /// Notes of a fixed length drawn in a seeded order from the C major pentatonic scale. Every seed uses the same
    /// key, tempo and note inventory; only the order differs.
    /// </summary>
    private static float[] KeyedPhrase(int seed)
    {
        int[] scale = [60, 62, 64, 67, 69, 72];
        const int notes = 48;
        var noteSeconds = 0.5;
        var rng = new Random(seed);
        var n = (int)(notes * noteSeconds * Rate);
        var s = new float[n];
        for (var note = 0; note < notes; note++)
        {
            var midi = scale[rng.Next(scale.Length)];
            var f = 440.0 * Math.Pow(2, (midi - 69) / 12.0);
            var start = (int)(note * noteSeconds * Rate);
            var len = (int)(noteSeconds * Rate);
            for (var k = 0; k < len; k++)
            {
                var env = Math.Min(1.0, Math.Min(k, len - k) / (0.01 * Rate));
                var t = (start + k) / (double)Rate;
                s[start + k] = (float)(0.2 * env * (Math.Sin(2 * Math.PI * f * t) + (0.4 * Math.Sin(4 * Math.PI * f * t))));
            }
        }

        return s;
    }

    /// <summary>Zero-phase windowed-sinc low-pass (Hamming window) with an odd number of taps.</summary>
    private static float[] LowPassFir(float[] x, double cutoffHz, int rate, int taps)
    {
        var m = (taps - 1) / 2;
        var fc = cutoffHz / rate;
        var h = new double[taps];
        for (var k = 0; k < taps; k++)
        {
            var t = k - m;
            var sinc = t == 0 ? 2 * fc : Math.Sin(2 * Math.PI * fc * t) / (Math.PI * t);
            h[k] = sinc * (0.54 - (0.46 * Math.Cos(2 * Math.PI * k / (taps - 1))));
        }

        var y = new float[x.Length];
        for (var i = 0; i < x.Length; i++)
        {
            double acc = 0;
            for (var k = 0; k < taps; k++)
            {
                var j = i + m - k;
                if (j >= 0 && j < x.Length)
                {
                    acc += h[k] * x[j];
                }
            }

            y[i] = (float)acc;
        }

        return y;
    }
}
