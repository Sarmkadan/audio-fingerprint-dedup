using System.Globalization;
using System.Text.Json;

namespace AudioFingerprintDedup.Tests;

public sealed class DuplicateReportContractTests : IDisposable
{
    private const int FrameCount = 300;
    private readonly SqliteFingerprintStore _store = SqliteFingerprintStore.OpenInMemory();

    public void Dispose() => _store.Dispose();

    private static Fingerprint MakeFingerprint(uint[] hashes) =>
        new(hashes, 1024 / 11025.0, hashes.Length * 1024 / 11025.0);

    private long Put(string path, uint[] hashes) =>
        _store.Upsert(new FileRecord(0, path, 1, 1, path, 0, 0), MakeFingerprint(hashes));

    private static uint[] RandomHashes(int seed, int count)
    {
        var rnd = new Random(seed);
        var hashes = new uint[count];
        for (var i = 0; i < count; i++)
        {
            uint h;
            do
            {
                h = unchecked((uint)rnd.NextInt64());
            }
            while (h == 0);

            hashes[i] = h;
        }

        return hashes;
    }

    // 30% of frames get 16 flipped bits, far above the matcher's 6-bit tolerance, so those frames disagree.
    private static uint[] Degrade(uint[] source, int seed)
    {
        var copy = (uint[])source.Clone();
        var rnd = new Random(seed);
        foreach (var i in Enumerable.Range(0, copy.Length).OrderBy(_ => rnd.Next()).Take(copy.Length * 30 / 100))
        {
            copy[i] ^= 0x00FFFF00;
        }

        return copy;
    }

    private DuplicateReport Build(double threshold = 0.5) =>
        DuplicateReport.Build(_store, new Matcher(_store), threshold);

    [Fact]
    public void Build_TrimmedCopyNamedBeforeSource_HasPositiveOffset()
    {
        var source = RandomHashes(1, FrameCount);
        Put("/lib/a.wav", source[40..140]);
        Put("/lib/b.wav", source);

        var pair = Assert.Single(Build().Pairs);

        Assert.Equal("/lib/a.wav", pair.PathA);
        Assert.Equal("/lib/b.wav", pair.PathB);
        Assert.Equal(1.0, pair.Confidence);
        Assert.Equal(Math.Round(40 * 1024 / 11025.0, 3), pair.OffsetSeconds);
        Assert.Equal(3.715, pair.OffsetSeconds);
    }

    [Fact]
    public void Build_TrimmedCopyNamedAfterSource_HasNegativeOffset()
    {
        var source = RandomHashes(1, FrameCount);
        Put("/lib/b.wav", source);
        Put("/lib/z.wav", source[40..140]);

        var pair = Assert.Single(Build().Pairs);

        Assert.Equal("/lib/b.wav", pair.PathA);
        Assert.Equal("/lib/z.wav", pair.PathB);
        Assert.Equal(1.0, pair.Confidence);
        Assert.Equal(-3.715, pair.OffsetSeconds);
    }

    [Fact]
    public void Build_ReportsEachPairOnce()
    {
        var hashes = RandomHashes(2, FrameCount);
        Put("/lib/a.wav", hashes);
        Put("/lib/b.wav", hashes);
        Put("/lib/c.wav", hashes);

        var report = Build();

        Assert.Equal(3, report.Pairs.Count);
        Assert.Equal(3, report.Pairs.Select(p => (p.PathA, p.PathB)).Distinct().Count());
        Assert.All(report.Pairs, p => Assert.True(string.CompareOrdinal(p.PathA, p.PathB) < 0));
        var group = Assert.Single(report.Groups);
        Assert.Equal(["/lib/a.wav", "/lib/b.wav", "/lib/c.wav"], group.Files);
    }

    [Fact]
    public void Build_SortsPairsByConfidenceThenPaths()
    {
        var exactA = RandomHashes(3, FrameCount);
        var exactM = RandomHashes(4, FrameCount);
        var degradedBase = RandomHashes(5, FrameCount);
        Put("/lib/a.wav", exactA);
        Put("/lib/b.wav", exactA);
        Put("/lib/m.wav", exactM);
        Put("/lib/n.wav", exactM);
        Put("/lib/c.wav", degradedBase);
        Put("/lib/d.wav", Degrade(degradedBase, 6));

        var pairs = Build(0.5).Pairs;

        Assert.Equal(3, pairs.Count);
        Assert.Equal(("/lib/a.wav", "/lib/b.wav"), (pairs[0].PathA, pairs[0].PathB));
        Assert.Equal(("/lib/m.wav", "/lib/n.wav"), (pairs[1].PathA, pairs[1].PathB));
        Assert.Equal(("/lib/c.wav", "/lib/d.wav"), (pairs[2].PathA, pairs[2].PathB));
        Assert.Equal(1.0, pairs[0].Confidence);
        Assert.Equal(1.0, pairs[1].Confidence);
        Assert.InRange(pairs[2].Confidence, 0.6, 0.8);
    }

    [Fact]
    public void Build_ThresholdOne_KeepsOnlyExactCopies()
    {
        var exact = RandomHashes(7, FrameCount);
        var degradedBase = RandomHashes(8, FrameCount);
        Put("/lib/a.wav", exact);
        Put("/lib/b.wav", exact);
        Put("/lib/c.wav", degradedBase);
        Put("/lib/d.wav", Degrade(degradedBase, 9));

        var pair = Assert.Single(Build(1.0).Pairs);

        Assert.Equal(("/lib/a.wav", "/lib/b.wav"), (pair.PathA, pair.PathB));
        Assert.Equal(1.0, pair.Confidence);
    }

    [Fact]
    public void Build_EmptyStore_ProducesEmptyReport()
    {
        var report = Build();

        Assert.Equal(0, report.FilesScanned);
        Assert.Empty(report.Pairs);
        Assert.Empty(report.Groups);
        Assert.Equal("group,file_a,file_b,confidence,offset_seconds\n", report.ToCsv());

        using var doc = JsonDocument.Parse(report.ToJson());
        Assert.Equal(0, doc.RootElement.GetProperty("files_scanned").GetInt32());
        Assert.Equal(0, doc.RootElement.GetProperty("pairs").GetArrayLength());
        Assert.Equal(0, doc.RootElement.GetProperty("groups").GetArrayLength());
    }

    [Fact]
    public void Build_SilentOnlyFile_IsCountedButNeverPaired()
    {
        var silent = new uint[FrameCount];
        Put("/lib/silent-a.wav", silent);
        Put("/lib/silent-b.wav", silent);
        Put("/lib/normal.wav", RandomHashes(10, FrameCount));

        var report = Build();

        Assert.Equal(3, report.FilesScanned);
        Assert.Empty(report.Pairs);
        Assert.Empty(report.Groups);
    }

    [Fact]
    public void Build_RoundsConfidenceToFourDecimals()
    {
        var source = RandomHashes(11, FrameCount);
        // 293 frames keeps the raw ratio (206 / 293) from being a short decimal, so rounding is actually exercised.
        var degraded = Degrade(source[..293], 12);
        var sourceId = Put("/lib/s.wav", source);
        var degradedId = Put("/lib/t.wav", degraded);

        var matcher = new Matcher(_store);
        var fromSource = Assert.Single(matcher.Match(MakeFingerprint(source), 0.5, sourceId));
        var fromDegraded = Assert.Single(matcher.Match(MakeFingerprint(degraded), 0.5, degradedId));
        var raw = Math.Max(fromSource.Confidence, fromDegraded.Confidence);
        Assert.NotEqual(raw, Math.Round(raw, 4));

        var pair = Assert.Single(Build().Pairs);

        Assert.Equal(Math.Round(raw, 4), pair.Confidence);
    }

    [Fact]
    public void ToCsv_NumbersGroupsInGroupOrder()
    {
        var report = new DuplicateReport(
            0.5,
            5,
            [
                new DuplicatePair("/g/b1.wav", "/g/b2.wav", 1.0, 0),
                new DuplicatePair("/g/a1.wav", "/g/a2.wav", 0.9, 0),
                new DuplicatePair("/g/a1.wav", "/g/a3.wav", 0.8, 0),
                new DuplicatePair("/g/a2.wav", "/g/a3.wav", 0.7, 0),
            ],
            [
                new DuplicateGroup(["/g/a1.wav", "/g/a2.wav", "/g/a3.wav"], 0.9),
                new DuplicateGroup(["/g/b1.wav", "/g/b2.wav"], 1.0),
            ]);

        var lines = report.ToCsv().Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(5, lines.Length);
        Assert.StartsWith("2,/g/b1.wav,", lines[1], StringComparison.Ordinal);
        Assert.StartsWith("1,/g/a1.wav,", lines[2], StringComparison.Ordinal);
        Assert.StartsWith("1,/g/a1.wav,", lines[3], StringComparison.Ordinal);
        Assert.StartsWith("1,/g/a2.wav,", lines[4], StringComparison.Ordinal);
    }

    [Fact]
    public void ToCsv_UsesInvariantCulture()
    {
        var report = new DuplicateReport(
            0.5,
            2,
            [new DuplicatePair("/a.wav", "/b.wav", 0.91234, -1.5)],
            [new DuplicateGroup(["/a.wav", "/b.wav"], 0.91234)]);

        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            var row = report.ToCsv().Split('\n')[1];

            Assert.Equal("1,/a.wav,/b.wav,0.9123,-1.5", row);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("/a,b.wav", "\"/a,b.wav\"")]
    [InlineData("/say \"hi\".wav", "\"/say \"\"hi\"\".wav\"")]
    [InlineData("/line\nbreak.wav", "\"/line\nbreak.wav\"")]
    public void ToCsv_QuotesPathsWithCommaQuoteAndNewline(string path, string expected)
    {
        Assert.Equal(expected, DuplicateReport.Escape(path));
    }

    [Fact]
    public void Groups_AreOrderedBySizeThenFirstPath()
    {
        var triple = RandomHashes(13, FrameCount);
        var pairZ = RandomHashes(14, FrameCount);
        var pairC = RandomHashes(15, FrameCount);
        Put("/lib/m1.wav", triple);
        Put("/lib/m2.wav", triple);
        Put("/lib/m3.wav", triple);
        Put("/lib/z1.wav", pairZ);
        Put("/lib/z2.wav", pairZ);
        Put("/lib/c1.wav", pairC);
        Put("/lib/c2.wav", pairC);

        var groups = Build().Groups;

        Assert.Equal(3, groups.Count);
        Assert.Equal(["/lib/m1.wav", "/lib/m2.wav", "/lib/m3.wav"], groups[0].Files);
        Assert.Equal(["/lib/c1.wav", "/lib/c2.wav"], groups[1].Files);
        Assert.Equal(["/lib/z1.wav", "/lib/z2.wav"], groups[2].Files);
    }
}
