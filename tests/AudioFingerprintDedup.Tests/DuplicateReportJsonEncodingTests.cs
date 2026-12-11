using System.Text.Json;

namespace AudioFingerprintDedup.Tests;

public sealed class DuplicateReportJsonEncodingTests
{
    private static DuplicateReport Single(string pathA, string pathB = "/lib/b.wav") =>
        new(0.8, 2, [new DuplicatePair(pathA, pathB, 0.95, 1.25)], [new DuplicateGroup([pathA, pathB], 0.95)]);

    [Fact]
    public void ToJson_KeepsNonAsciiPathsReadable()
    {
        const string path = "/data/Музыка/Ärzte & Söhne/live + demo's.wav";

        var json = Single(path).ToJson();

        Assert.Contains(path, json, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u04", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u0026", json, StringComparison.Ordinal);
    }

    [Fact]
    public void ToJson_StillEscapesQuotesBackslashesAndControlChars()
    {
        const string path = "C:\\music\\\"best\"\\tab\t.wav";

        var json = Single(path).ToJson();

        Assert.Contains(@"C:\\music\\\""best\""\\tab\t.wav", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\t", json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/music/🎵 Night Drive.wav")]
    [InlineData("/music/Cafe\u0301 Blues.wav")]
    [InlineData("/music/line1\nline2.wav")]
    [InlineData("/music/a\u2028b\u2029c.wav")]
    [InlineData("/music/Ärzte & Söhne/live + demo's \"take\" \\ 2.wav")]
    public void ToJson_RoundTripsArbitraryPaths(string path)
    {
        using var doc = JsonDocument.Parse(Single(path).ToJson());

        var pair = doc.RootElement.GetProperty("pairs")[0];
        Assert.Equal(path, pair.GetProperty("path_a").GetString());
    }

    [Fact]
    public void ToJson_ShapeIsUnchanged()
    {
        using var doc = JsonDocument.Parse(Single("/lib/a.wav").ToJson());

        var names = doc.RootElement.EnumerateObject().Select(p => p.Name).ToArray();
        Assert.Equal(["threshold", "files_scanned", "groups", "pairs"], names);

        var group = doc.RootElement.GetProperty("groups")[0];
        Assert.Equal(["files", "max_confidence"], group.EnumerateObject().Select(p => p.Name).ToArray());

        var pair = doc.RootElement.GetProperty("pairs")[0];
        Assert.Equal(["path_a", "path_b", "confidence", "offset_seconds"], pair.EnumerateObject().Select(p => p.Name).ToArray());
    }
}
