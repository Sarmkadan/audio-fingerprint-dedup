using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AudioFingerprintDedup;

/// <summary>
/// A pair of files judged to contain the same audio.
/// </summary>
/// <param name="PathA">First file (ordinal order).</param>
/// <param name="PathB">Second file.</param>
/// <param name="Confidence">Match confidence in [0, 1].</param>
/// <param name="OffsetSeconds">Where the start of <paramref name="PathA"/> lies inside <paramref name="PathB"/>.</param>
public sealed record DuplicatePair(string PathA, string PathB, double Confidence, double OffsetSeconds);

/// <summary>
/// A connected set of files that are transitively duplicates of each other.
/// </summary>
/// <param name="Files">Member paths in ordinal order.</param>
/// <param name="MaxConfidence">Highest pair confidence inside the group.</param>
public sealed record DuplicateGroup(IReadOnlyList<string> Files, double MaxConfidence);

/// <summary>
/// Result of a duplicate scan. The tool only reports; nothing is ever deleted.
/// </summary>
public sealed class DuplicateReport
{
    private static readonly JsonSerializerOptions _json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        // Output goes to files or terminals, never into HTML, so keep non-ASCII paths readable.
        // Quotes, backslashes and control characters are still escaped.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Creates a report.</summary>
    public DuplicateReport(double threshold, int filesScanned, IReadOnlyList<DuplicatePair> pairs, IReadOnlyList<DuplicateGroup> groups)
    {
        Threshold = threshold;
        FilesScanned = filesScanned;
        Pairs = pairs;
        Groups = groups;
    }

    /// <summary>Gets the confidence threshold used.</summary>
    public double Threshold { get; }

    /// <summary>Gets the number of files compared.</summary>
    public int FilesScanned { get; }

    /// <summary>Gets all duplicate pairs, best first.</summary>
    public IReadOnlyList<DuplicatePair> Pairs { get; }

    /// <summary>Gets duplicate groups, largest first.</summary>
    public IReadOnlyList<DuplicateGroup> Groups { get; }

    /// <summary>
    /// Compares every indexed file against the store and builds the report.
    /// </summary>
    public static DuplicateReport Build(IFingerprintStore store, Matcher matcher, double threshold)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(matcher);
        ArgumentOutOfRangeException.ThrowIfNegative(threshold);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(threshold, 1.0);

        var files = store.ListFiles();
        var best = new Dictionary<(string A, string B), DuplicatePair>();
        foreach (var file in files)
        {
            var fp = store.GetFingerprint(file.Id);
            if (fp is null || fp.AudibleFrames == 0)
            {
                continue;
            }

            foreach (var match in matcher.Match(fp, threshold, file.Id))
            {
                var swap = string.CompareOrdinal(file.Path, match.File.Path) > 0;
                var a = swap ? match.File.Path : file.Path;
                var b = swap ? file.Path : match.File.Path;
                var offset = swap ? -match.OffsetSeconds : match.OffsetSeconds;
                var pair = new DuplicatePair(a, b, Math.Round(match.Confidence, 4), Math.Round(offset, 3));
                if (!best.TryGetValue((a, b), out var existing) || existing.Confidence < pair.Confidence)
                {
                    best[(a, b)] = pair;
                }
            }
        }

        var pairs = best.Values
            .OrderByDescending(p => p.Confidence)
            .ThenBy(p => p.PathA, StringComparer.Ordinal)
            .ThenBy(p => p.PathB, StringComparer.Ordinal)
            .ToList();
        return new DuplicateReport(threshold, files.Count, pairs, BuildGroups(pairs));
    }

    /// <summary>Serializes the report as indented JSON.</summary>
    public string ToJson() => JsonSerializer.Serialize(
        new { threshold = Threshold, files_scanned = FilesScanned, groups = Groups, pairs = Pairs },
        _json);

    /// <summary>Serializes the pairs as RFC 4180 CSV with a header row.</summary>
    public string ToCsv()
    {
        var sb = new StringBuilder();
        sb.Append("group,file_a,file_b,confidence,offset_seconds\n");
        var groupOf = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var g = 0; g < Groups.Count; g++)
        {
            foreach (var f in Groups[g].Files)
            {
                groupOf[f] = g + 1;
            }
        }

        foreach (var p in Pairs)
        {
            sb.Append(groupOf.GetValueOrDefault(p.PathA).ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(Escape(p.PathA)).Append(',')
              .Append(Escape(p.PathB)).Append(',')
              .Append(p.Confidence.ToString("0.####", CultureInfo.InvariantCulture)).Append(',')
              .Append(p.OffsetSeconds.ToString("0.###", CultureInfo.InvariantCulture)).Append('\n');
        }

        return sb.ToString();
    }

    internal static string Escape(string value) =>
        value.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : value;

    private static List<DuplicateGroup> BuildGroups(IReadOnlyList<DuplicatePair> pairs)
    {
        var parent = new Dictionary<string, string>(StringComparer.Ordinal);
        string Find(string x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }

            return x;
        }

        foreach (var p in pairs)
        {
            parent.TryAdd(p.PathA, p.PathA);
            parent.TryAdd(p.PathB, p.PathB);
            var ra = Find(p.PathA);
            var rb = Find(p.PathB);
            if (ra != rb)
            {
                parent[rb] = ra;
            }
        }

        return parent.Keys
            .GroupBy(Find)
            .Select(g =>
            {
                var members = g.OrderBy(x => x, StringComparer.Ordinal).ToList();
                var max = pairs.Where(p => members.Contains(p.PathA)).Max(p => p.Confidence);
                return new DuplicateGroup(members, max);
            })
            .OrderByDescending(g => g.Files.Count)
            .ThenBy(g => g.Files[0], StringComparer.Ordinal)
            .ToList();
    }
}
