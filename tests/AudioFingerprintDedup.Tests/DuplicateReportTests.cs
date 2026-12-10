using System.Text.Json;

namespace AudioFingerprintDedup.Tests;

public sealed class DuplicateReportTests : IDisposable
{
    private const int Rate = 11025;
    private readonly SqliteFingerprintStore _store = SqliteFingerprintStore.OpenInMemory();

    public void Dispose() => _store.Dispose();

    private void Add(string path, float[] samples)
    {
        var fp = new ChromaFingerprinter().Compute(new PcmAudio(samples, Rate, 1));
        _store.Upsert(new FileRecord(0, path, 0, 0, path, fp.DurationSeconds, fp.Hashes.Length), fp);
    }

    private DuplicateReport BuildLibrary()
    {
        var song = TestAudio.Melody(21, 20, Rate);
        Add("/lib/song.wav", song);
        Add("/lib/song-trimmed.wav", TestAudio.Slice(song, 3, 12, Rate));
        Add("/lib/song-noisy.wav", TestAudio.AddNoise(song, 0.02, 9));
        Add("/lib/other.wav", TestAudio.Melody(22, 20, Rate));
        return DuplicateReport.Build(_store, new Matcher(_store), 0.8);
    }

    [Fact]
    public void Build_GroupsTransitiveDuplicatesAndLeavesOthersOut()
    {
        var report = BuildLibrary();

        Assert.Equal(4, report.FilesScanned);
        var group = Assert.Single(report.Groups);
        Assert.Equal(["/lib/song-noisy.wav", "/lib/song-trimmed.wav", "/lib/song.wav"], group.Files);
        Assert.Equal(3, report.Pairs.Count);
        Assert.All(report.Pairs, p => Assert.True(string.CompareOrdinal(p.PathA, p.PathB) < 0));
    }

    [Fact]
    public void ToJson_HasSnakeCaseShape()
    {
        using var doc = JsonDocument.Parse(BuildLibrary().ToJson());

        Assert.Equal(0.8, doc.RootElement.GetProperty("threshold").GetDouble());
        Assert.Equal(4, doc.RootElement.GetProperty("files_scanned").GetInt32());
        var pair = doc.RootElement.GetProperty("pairs")[0];
        Assert.True(pair.GetProperty("confidence").GetDouble() >= 0.8);
        Assert.Equal(JsonValueKind.String, pair.GetProperty("path_a").ValueKind);
        Assert.Equal(3, doc.RootElement.GetProperty("groups")[0].GetProperty("files").GetArrayLength());
    }

    [Fact]
    public void ToCsv_WritesHeaderAndEscapesPaths()
    {
        var report = new DuplicateReport(
            0.8,
            2,
            [new DuplicatePair("/a,b.wav", "/say \"hi\".wav", 0.91234, -1.5)],
            [new DuplicateGroup(["/a,b.wav", "/say \"hi\".wav"], 0.91234)]);

        var lines = report.ToCsv().Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal("group,file_a,file_b,confidence,offset_seconds", lines[0]);
        Assert.Equal("1,\"/a,b.wav\",\"/say \"\"hi\"\".wav\",0.9123,-1.5", lines[1]);
    }

    [Fact]
    public void Build_RejectsThresholdOutOfRange()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DuplicateReport.Build(_store, new Matcher(_store), 1.5));
    }
}
