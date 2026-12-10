using System.Text.Json;
using AudioFingerprintDedup.Cli;

namespace AudioFingerprintDedup.Tests;

public sealed class CliAppTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("afdedup-cli-");

    public void Dispose() => _dir.Delete(true);

    private static (int Code, string Out, string Err) Run(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = CliApp.Run(args, o, e);
        return (code, o.ToString(), e.ToString());
    }

    private string Db => Path.Combine(_dir.FullName, "lib.db");

    private string Library()
    {
        var lib = Directory.CreateDirectory(Path.Combine(_dir.FullName, "music")).FullName;
        var song = TestAudio.Melody(31, 15, 22050);
        File.WriteAllBytes(Path.Combine(lib, "song.wav"), TestAudio.Wav16(22050, song));
        File.WriteAllBytes(Path.Combine(lib, "song-cut.wav"), TestAudio.Wav16(22050, TestAudio.Slice(song, 4, 8, 22050)));
        File.WriteAllBytes(Path.Combine(lib, "other.wav"), TestAudio.Wav16(22050, TestAudio.Melody(32, 15, 22050)));
        return lib;
    }

    [Fact]
    public void IndexThenFindDupes_Json_ReportsTheTrimmedCopy()
    {
        var lib = Library();
        var index = Run("index", lib, "--db", Db);
        Assert.Equal(0, index.Code);
        Assert.Contains("added 3", index.Out, StringComparison.Ordinal);

        var dupes = Run("find-dupes", "--db", Db, "--threshold", "0.8", "--format", "json");

        Assert.Equal(0, dupes.Code);
        using var doc = JsonDocument.Parse(dupes.Out);
        var pair = Assert.Single(doc.RootElement.GetProperty("pairs").EnumerateArray());
        Assert.EndsWith("song-cut.wav", pair.GetProperty("path_a").GetString(), StringComparison.Ordinal);
        Assert.EndsWith("song.wav", pair.GetProperty("path_b").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void FindDupes_Csv_WritesToOutputFile()
    {
        Run("index", Library(), "--db", Db);
        var output = Path.Combine(_dir.FullName, "dupes.csv");

        var result = Run("find-dupes", "--db=" + Db, "--format", "csv", "--output", output);

        Assert.Equal(0, result.Code);
        var lines = File.ReadAllLines(output);
        Assert.Equal(2, lines.Length);
        Assert.StartsWith("1,", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public void Match_FindsOriginalAndReturnsZero()
    {
        var lib = Library();
        Run("index", lib, "--db", Db);

        var result = Run("match", Path.Combine(lib, "song-cut.wav"), "--db", Db);

        Assert.Equal(0, result.Code);
        var line = Assert.Single(result.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.EndsWith("song.wav", line, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("frobnicate")]
    [InlineData("find-dupes", "--threshold", "2")]
    [InlineData("find-dupes", "--format", "xml")]
    [InlineData("index")]
    [InlineData("index", "x", "--bogus")]
    public void Run_InvalidInvocation_ReturnsTwo(params string[] args)
    {
        var result = Run([.. args, "--db", Db]);
        Assert.Equal(2, result.Code);
        Assert.StartsWith("error:", result.Err, StringComparison.Ordinal);
    }
}
