using AudioFingerprintDedup.Cli;

namespace AudioFingerprintDedup.Tests;

public sealed class CliOutputSafetyTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("afdedup-output-");

    public void Dispose() => _dir.Delete(true);

    private static (int Code, string Out, string Err) Run(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = CliApp.Run(args, o, e);
        return (code, o.ToString(), e.ToString());
    }

    private string Db => Path.Combine(_dir.FullName, "lib.db");

    private void IndexLibrary()
    {
        var lib = Directory.CreateDirectory(Path.Combine(_dir.FullName, "music")).FullName;
        var song = TestAudio.Melody(31, 15, 22050);
        File.WriteAllBytes(Path.Combine(lib, "song.wav"), TestAudio.Wav16(22050, song));
        File.WriteAllBytes(Path.Combine(lib, "song-cut.wav"), TestAudio.Wav16(22050, TestAudio.Slice(song, 4, 8, 22050)));
        File.WriteAllBytes(Path.Combine(lib, "other.wav"), TestAudio.Wav16(22050, TestAudio.Melody(32, 15, 22050)));
        var index = Run("index", lib, "--db", Db);
        Assert.Equal(0, index.Code);
    }

    [Fact]
    public void FindDupes_OutputEqualsDb_ExitsTwoAndLeavesDbIntact()
    {
        IndexLibrary();
        var before = File.ReadAllBytes(Db);

        var result = Run("find-dupes", "--db", Db, "--output", Db);

        Assert.Equal(2, result.Code);
        Assert.Contains("database", result.Err, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, File.ReadAllBytes(Db));

        var again = Run("find-dupes", "--db", Db, "--format", "json");
        Assert.Equal(0, again.Code);
        Assert.Contains("\"pairs\"", again.Out, StringComparison.Ordinal);
    }

    [Fact]
    public void FindDupes_OutputIsDirectory_ExitsTwo()
    {
        IndexLibrary();
        var dir = Directory.CreateDirectory(Path.Combine(_dir.FullName, "reports")).FullName;

        var result = Run("find-dupes", "--db", Db, "--output", dir);

        Assert.Equal(2, result.Code);
        Assert.StartsWith("error:", result.Err, StringComparison.Ordinal);
    }

    [Fact]
    public void FindDupes_Output_ReplacesExistingFileAtomically()
    {
        IndexLibrary();
        var output = Path.Combine(_dir.FullName, "report.csv");
        File.WriteAllText(output, new string('x', 10_000));

        var result = Run("find-dupes", "--db", Db, "--format", "csv", "--output", output);

        Assert.Equal(0, result.Code);
        var lines = File.ReadAllLines(output);
        Assert.Equal(2, lines.Length);
        Assert.StartsWith("1,", lines[1], StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(_dir.FullName, "*.tmp-*"));
    }

    [Fact]
    public void FindDupes_OutputInMissingDirectory_ExitsTwoWithoutCreatingFiles()
    {
        IndexLibrary();
        var missing = Path.Combine(_dir.FullName, "no-such-dir");
        var output = Path.Combine(missing, "report.json");

        var result = Run("find-dupes", "--db", Db, "--output", output);

        Assert.Equal(2, result.Code);
        Assert.StartsWith("error:", result.Err, StringComparison.Ordinal);
        Assert.False(Directory.Exists(missing));
        Assert.False(File.Exists(output));
    }

    [Fact]
    public void FindDupes_Output_HasNoBom()
    {
        IndexLibrary();
        var output = Path.Combine(_dir.FullName, "report.json");

        var result = Run("find-dupes", "--db", Db, "--output", output);

        Assert.Equal(0, result.Code);
        var bytes = File.ReadAllBytes(output);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
    }
}
