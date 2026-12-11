using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AudioFingerprintDedup.Cli;

namespace AudioFingerprintDedup.Tests;

/// <summary>
/// Pins the command line contract that scripts rely on: exit codes, stdout/stderr split, messages and environment handling.
/// Shares <see cref="ProcessStateGroup"/> with <see cref="DatabasePathTests"/> because both change AFDEDUP_DB.
/// </summary>
[Collection(nameof(ProcessStateGroup))]
public sealed class CliContractTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("afdedup-contract-");

    public void Dispose() => _dir.Delete(true);

    private static (int Code, string Out, string Err) Run(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = CliApp.Run(args, o, e);
        return (code, o.ToString(), e.ToString());
    }

    private string Db => Path.Combine(_dir.FullName, "lib.db");

    private string Music => Path.Combine(_dir.FullName, "music");

    /// <summary>Writes song.wav, song-cut.wav (a 4 s slice starting at 4 s) and other.wav into the music folder.</summary>
    private string Library()
    {
        var lib = Directory.CreateDirectory(Music).FullName;
        var song = TestAudio.Melody(31, 15, 22050);
        File.WriteAllBytes(Path.Combine(lib, "song.wav"), TestAudio.Wav16(22050, song));
        File.WriteAllBytes(Path.Combine(lib, "song-cut.wav"), TestAudio.Wav16(22050, TestAudio.Slice(song, 4, 8, 22050)));
        File.WriteAllBytes(Path.Combine(lib, "other.wav"), TestAudio.Wav16(22050, TestAudio.Melody(32, 15, 22050)));
        return lib;
    }

    [Theory]
    [InlineData("-h")]
    [InlineData("--help")]
    [InlineData("help")]
    public void Help_ReturnsZeroAndPrintsUsage(string flag)
    {
        var result = Run(flag);

        Assert.Equal(0, result.Code);
        Assert.Contains("Usage:", result.Out, StringComparison.Ordinal);
        Assert.Empty(result.Err);
    }

    [Fact]
    public void NoArguments_ReturnsTwoAndPrintsUsage()
    {
        var result = Run();

        Assert.Equal(2, result.Code);
        Assert.Contains("Usage:", result.Out, StringComparison.Ordinal);
    }

    [Fact]
    public void Match_NoMatches_ReturnsOne()
    {
        var lib = Library();
        var songsOnly = Path.Combine(_dir.FullName, "songs");
        Directory.CreateDirectory(songsOnly);
        File.Copy(Path.Combine(lib, "song.wav"), Path.Combine(songsOnly, "song.wav"));
        File.Copy(Path.Combine(lib, "song-cut.wav"), Path.Combine(songsOnly, "song-cut.wav"));
        Assert.Equal(0, Run("index", songsOnly, "--db", Db).Code);

        var result = Run("match", Path.Combine(lib, "other.wav"), "--db", Db);

        Assert.Equal(1, result.Code);
        Assert.Equal("no matches", result.Out.Trim());
    }

    [Fact]
    public void Match_MissingFile_ReturnsTwo()
    {
        Assert.Equal(0, Run("index", Library(), "--db", Db).Code);

        var result = Run("match", Path.Combine(_dir.FullName, "nope.wav"), "--db", Db);

        Assert.Equal(2, result.Code);
        Assert.StartsWith("error:", result.Err, StringComparison.Ordinal);
        Assert.Empty(result.Out);
    }

    [Fact]
    public void Match_IndexedQuery_DoesNotReportItself()
    {
        var lib = Library();
        Assert.Equal(0, Run("index", lib, "--db", Db).Code);

        var result = Run("match", Path.Combine(lib, "song.wav"), "--db", Db);

        Assert.Equal(0, result.Code);
        var line = Assert.Single(result.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.EndsWith("song-cut.wav", line, StringComparison.Ordinal);
    }

    [Fact]
    public void Match_OutputLine_IsCultureInvariant()
    {
        var lib = Library();
        Assert.Equal(0, Run("index", lib, "--db", Db).Code);
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");

            var result = Run("match", Path.Combine(lib, "song-cut.wav"), "--db", Db);

            Assert.Equal(0, result.Code);
            var line = Assert.Single(result.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries));
            var m = Regex.Match(line, @"^\d\.\d{3}\t[+-]\d+\.\d{2}s\t.*song\.wav$");
            Assert.True(m.Success, line);
            var offset = double.Parse(m.Value.Split('\t')[1].TrimEnd('s'), NumberStyles.Float, CultureInfo.InvariantCulture);
            Assert.InRange(offset, 3.8, 4.2);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void EnvironmentVariable_SelectsDatabase()
    {
        var lib = Library();
        var previous = Environment.GetEnvironmentVariable("AFDEDUP_DB");
        try
        {
            Environment.SetEnvironmentVariable("AFDEDUP_DB", Db);

            var index = Run("index", lib);
            var dupes = Run("find-dupes", "--format", "json", "--threshold", "0.8");

            Assert.Equal(0, index.Code);
            Assert.True(File.Exists(Db));
            Assert.Equal(0, dupes.Code);
            using var doc = JsonDocument.Parse(dupes.Out);
            Assert.Single(doc.RootElement.GetProperty("pairs").EnumerateArray());
        }
        finally
        {
            Environment.SetEnvironmentVariable("AFDEDUP_DB", previous);
        }
    }

    [Fact]
    public void DbOption_OverridesEnvironmentVariable()
    {
        var lib = Library();
        var envDb = Path.Combine(_dir.FullName, "env.db");
        var previous = Environment.GetEnvironmentVariable("AFDEDUP_DB");
        try
        {
            Environment.SetEnvironmentVariable("AFDEDUP_DB", envDb);

            var index = Run("index", lib, "--db", Db);
            var dupes = Run("find-dupes", "--db", Db, "--format", "json", "--threshold", "0.8");

            Assert.Equal(0, index.Code);
            Assert.True(File.Exists(Db));
            Assert.False(File.Exists(envDb));
            Assert.Equal(0, dupes.Code);
        }
        finally
        {
            Environment.SetEnvironmentVariable("AFDEDUP_DB", previous);
        }
    }

    [Fact]
    public void Index_KeepMissing_PreservesDeletedFile()
    {
        var lib = Library();
        Assert.Equal(0, Run("index", lib, "--db", Db).Code);
        File.Delete(Path.Combine(lib, "song-cut.wav"));

        var index = Run("index", lib, "--db", Db, "--keep-missing");
        var dupes = Run("find-dupes", "--db", Db, "--format", "json");

        Assert.Equal(0, index.Code);
        Assert.Contains("removed 0", index.Out, StringComparison.Ordinal);
        Assert.Equal(0, dupes.Code);
        using var doc = JsonDocument.Parse(dupes.Out);
        Assert.Equal(3, doc.RootElement.GetProperty("files_scanned").GetInt32());
    }

    [Fact]
    public void Index_Default_RemovesDeletedFile()
    {
        var lib = Library();
        Assert.Equal(0, Run("index", lib, "--db", Db).Code);
        File.Delete(Path.Combine(lib, "song-cut.wav"));

        var index = Run("index", lib, "--db", Db);

        Assert.Equal(0, index.Code);
        Assert.Contains("removed 1", index.Out, StringComparison.Ordinal);
    }

    [Fact]
    public void FindDupes_PositionalArgument_ReturnsTwo()
    {
        var result = Run("find-dupes", "extra", "--db", Db);

        Assert.Equal(2, result.Code);
        Assert.StartsWith("error:", result.Err, StringComparison.Ordinal);
        Assert.Contains("find-dupes takes no positional arguments.", result.Err, StringComparison.Ordinal);
    }

    [Fact]
    public void FindDupes_Output_PrintsSummaryLine()
    {
        Assert.Equal(0, Run("index", Library(), "--db", Db).Code);
        var output = Path.Combine(_dir.FullName, "dupes.json");

        var result = Run("find-dupes", "--db", Db, "--output", output);

        Assert.Equal(0, result.Code);
        Assert.Contains("wrote 1 pairs in 1 groups to", result.Out, StringComparison.Ordinal);
        Assert.True(File.Exists(output));
    }

    [Fact]
    public void Ffmpeg_MissingExecutable_ReturnsTwo()
    {
        var lib = Library();
        var missing = Path.Combine(_dir.FullName, "no-such-dir", "ffmpeg-missing");

        var result = Run("index", lib, "--db", Db, "--ffmpeg", missing);

        Assert.Equal(2, result.Code);
        Assert.StartsWith("error:", result.Err, StringComparison.Ordinal);
        Assert.Contains("ffmpeg was requested but could not be started.", result.Err, StringComparison.Ordinal);
    }

    [Fact]
    public void Index_CorruptFile_WarnsButReturnsZero()
    {
        var lib = Directory.CreateDirectory(Music).FullName;
        File.WriteAllBytes(Path.Combine(lib, "bad.wav"), "RIFF\0\0\0\0JUNK"u8.ToArray());

        var result = Run("index", lib, "--db", Db);

        Assert.Equal(0, result.Code);
        Assert.Contains("failed 1", result.Out, StringComparison.Ordinal);
        Assert.StartsWith("warning:", result.Err, StringComparison.Ordinal);
        Assert.Contains("bad.wav", result.Err, StringComparison.Ordinal);
    }
}
