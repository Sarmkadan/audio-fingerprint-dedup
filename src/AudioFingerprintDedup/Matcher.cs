using System.Numerics;

namespace AudioFingerprintDedup;

/// <summary>
/// A candidate match between a query and an indexed file.
/// </summary>
/// <param name="File">The indexed file.</param>
/// <param name="Confidence">Share of overlapping audible frames whose hashes agree, in [0, 1].</param>
/// <param name="OffsetFrames">Position of the query start inside the indexed file, in frames (negative when the query starts earlier).</param>
/// <param name="OffsetSeconds">Same offset in seconds.</param>
/// <param name="MatchingHashes">Number of exact hash hits supporting the best offset.</param>
public sealed record MatchResult(FileRecord File, double Confidence, int OffsetFrames, double OffsetSeconds, int MatchingHashes);

/// <summary>
/// Options for <see cref="Matcher"/>.
/// </summary>
public sealed record MatcherOptions
{
    /// <summary>Gets the minimum number of exact hash hits at one offset before a candidate is scored.</summary>
    public int MinMatchingHashes { get; init; } = 4;

    /// <summary>Gets the maximum number of differing bits for two frame hashes to count as agreeing.</summary>
    public int MaxBitErrors { get; init; } = 6;

    /// <summary>Gets how many of the strongest histogram peaks per file are refined.</summary>
    public int PeaksToRefine { get; init; } = 3;

    /// <summary>Gets the search radius in frames around each histogram peak.</summary>
    public int RefineRadius { get; init; } = 2;
}

/// <summary>
/// Aligns a query fingerprint against indexed files: exact hash hits vote in an offset histogram,
/// the strongest offsets are then verified frame by frame with a bit-error tolerance.
/// </summary>
public sealed class Matcher
{
    private readonly IFingerprintStore _store;
    private readonly MatcherOptions _options;

    /// <summary>Creates a matcher over a store.</summary>
    /// <exception cref="ArgumentException">A property of <paramref name="options"/> is out of its allowed range.</exception>
    public Matcher(IFingerprintStore store, MatcherOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _options = options ?? new MatcherOptions();
        ValidateOptions(_options);
    }

    /// <summary>
    /// Finds indexed files matching the query with at least <paramref name="minConfidence"/>, best first.
    /// </summary>
    /// <param name="query">Query fingerprint.</param>
    /// <param name="minConfidence">Minimum confidence to report, in [0, 1]. NaN is rejected.</param>
    /// <param name="excludeFileId">Optional file id to skip (the query itself when it is indexed).</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="minConfidence"/> is NaN or outside [0, 1].</exception>
    public IReadOnlyList<MatchResult> Match(Fingerprint query, double minConfidence = 0.5, long? excludeFileId = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (double.IsNaN(minConfidence) || minConfidence < 0 || minConfidence > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(minConfidence), minConfidence, "must be a number between 0 and 1.");
        }

        var hits = _store.Lookup(query.Hashes);
        var results = new List<MatchResult>();

        foreach (var group in hits.GroupBy(h => h.FileId))
        {
            if (group.Key == excludeFileId)
            {
                continue;
            }

            var histogram = new Dictionary<int, int>();
            foreach (var hit in group)
            {
                var delta = hit.StoredOffset - hit.QueryOffset;
                histogram[delta] = histogram.GetValueOrDefault(delta) + 1;
            }

            var peaks = histogram
                .Where(kv => kv.Value >= _options.MinMatchingHashes)
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => Math.Abs(kv.Key))
                .Take(_options.PeaksToRefine)
                .ToList();
            if (peaks.Count == 0)
            {
                continue;
            }

            var stored = _store.GetFingerprint(group.Key);
            var record = _store.GetFile(group.Key);
            if (stored is null || record is null)
            {
                continue;
            }

            var bestScore = -1.0;
            var bestOffset = 0;
            var bestVotes = 0;
            foreach (var peak in peaks)
            {
                for (var d = -_options.RefineRadius; d <= _options.RefineRadius; d++)
                {
                    var offset = peak.Key + d;
                    var score = Score(query.Hashes, stored.Hashes, offset, _options.MaxBitErrors);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestOffset = offset;
                        bestVotes = histogram.GetValueOrDefault(offset);
                    }
                }
            }

            if (bestScore >= minConfidence)
            {
                results.Add(new MatchResult(record, bestScore, bestOffset, bestOffset * query.FrameSeconds, bestVotes));
            }
        }

        return results.OrderByDescending(r => r.Confidence).ThenBy(r => r.File.Path, StringComparer.Ordinal).ToList();
    }

    private static void ValidateOptions(MatcherOptions options)
    {
        if (options.MinMatchingHashes < 1)
        {
            throw new ArgumentException($"{nameof(MatcherOptions.MinMatchingHashes)} must be at least 1.", nameof(options));
        }

        if (options.MaxBitErrors is < 0 or > 32)
        {
            throw new ArgumentException($"{nameof(MatcherOptions.MaxBitErrors)} must be between 0 and 32.", nameof(options));
        }

        if (options.PeaksToRefine < 1)
        {
            throw new ArgumentException($"{nameof(MatcherOptions.PeaksToRefine)} must be at least 1.", nameof(options));
        }

        if (options.RefineRadius < 0)
        {
            throw new ArgumentException($"{nameof(MatcherOptions.RefineRadius)} must be at least 0.", nameof(options));
        }
    }

    /// <summary>
    /// Scores the alignment where <paramref name="query"/>[i] lines up with <paramref name="stored"/>[i + offset].
    /// The result is the number of agreeing audible frames divided by the audible length of the shorter fingerprint,
    /// so a trimmed copy still scores close to 1 against its full original.
    /// Returns 0 when the shifted fingerprints do not overlap or when either side has no audible frames.
    /// </summary>
    /// <param name="maxBitErrors">Largest number of differing bits, in [0, 32], for two frames to agree.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxBitErrors"/> is outside [0, 32].</exception>
    public static double Score(IReadOnlyList<uint> query, IReadOnlyList<uint> stored, int offset, int maxBitErrors)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(stored);
        if (maxBitErrors is < 0 or > 32)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBitErrors), maxBitErrors, "must be between 0 and 32.");
        }

        // Computed in long so that offset = int.MinValue cannot overflow when negated.
        var start = Math.Max(0L, -(long)offset);
        var end = Math.Min((long)query.Count, (long)stored.Count - offset);
        if (end <= start)
        {
            return 0;
        }

        var denominator = Math.Min(CountAudible(query), CountAudible(stored));
        if (denominator == 0)
        {
            return 0;
        }

        var agree = 0;
        for (var i = (int)start; i < (int)end; i++)
        {
            var a = query[i];
            var b = stored[i + offset];
            if (a == 0 || b == 0)
            {
                continue;
            }

            if (BitOperations.PopCount(a ^ b) <= maxBitErrors)
            {
                agree++;
            }
        }

        return Math.Min(1.0, (double)agree / denominator);
    }

    private static int CountAudible(IReadOnlyList<uint> hashes)
    {
        var count = 0;
        for (var i = 0; i < hashes.Count; i++)
        {
            if (hashes[i] != 0)
            {
                count++;
            }
        }

        return count;
    }
}
