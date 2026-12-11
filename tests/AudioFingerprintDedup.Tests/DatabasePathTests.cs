using AudioFingerprintDedup.Cli;

namespace AudioFingerprintDedup.Tests;

/// <summary>Serialises tests that change process-wide state (environment variables and the current directory).</summary>
[CollectionDefinition(nameof(ProcessStateGroup), DisableParallelization = true)]
public sealed class ProcessStateGroup;

[Collection(nameof(ProcessStateGroup))]
public sealed class DatabasePathTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("afdedup-db-");

    public void Dispose() => _dir.Delete(true);

    private static (int Code, string Out, string Err) Run(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = CliApp.Run(args, o, e);
        return (code, o.ToString(), e.ToString());
    }

    private string Db => Path.Combine(_dir.FullName, "missing.db");

    [Fact]
    public void Match_MissingDatabase_ReturnsTwoAndDoesNotCreateFile()
    {
        var song = Path.Combine(_dir.FullName, "song.wav");
        File.WriteAllBytes(song, TestAudio.Wav16(22050, TestAudio.Melody(31, 5, 22050)));

        var result = Run("match", song, "--db", Db);

        Assert.Equal(2, result.Code);
        Assert.StartsWith("error:", result.Err, StringComparison.Ordinal);
        Assert.Contains("not found", result.Err, StringComparison.Ordinal);
        Assert.False(File.Exists(Db));
    }

    [Fact]
    public void FindDupes_MissingDatabase_ReturnsTwo()
    {
        var result = Run("find-dupes", "--db", Db);

        Assert.Equal(2, result.Code);
        Assert.StartsWith("error:", result.Err, StringComparison.Ordinal);
        Assert.False(File.Exists(Db));
    }

    [Fact]
    public void Index_MissingDatabase_CreatesIt()
    {
        var lib = Directory.CreateDirectory(Path.Combine(_dir.FullName, "empty")).FullName;

        var result = Run("index", lib, "--db", Db);

        Assert.Equal(0, result.Code);
        Assert.True(File.Exists(Db));
    }

    [Fact]
    public void FindDupes_NonSqliteFile_ReturnsTwoWithMessage()
    {
        File.WriteAllText(Db, new string('x', 4096));

        var result = Run("find-dupes", "--db", Db);

        Assert.Equal(2, result.Code);
        Assert.StartsWith("error:", result.Err, StringComparison.Ordinal);
        Assert.Contains("not a usable afdedup database", result.Err, StringComparison.Ordinal);
        // The store must have released its handle, so the file can be removed immediately.
        File.Delete(Db);
        Assert.False(File.Exists(Db));
    }

    [Fact]
    public void OpenExistingFile_Missing_ThrowsFileNotFound()
    {
        Assert.Throws<FileNotFoundException>(() => SqliteFingerprintStore.OpenExistingFile(Db));
        Assert.False(File.Exists(Db));
    }

    [Fact]
    public void OpenFile_Whitespace_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() => SqliteFingerprintStore.OpenFile("   "));
    }

    [Fact]
    public void EmptyEnvironmentVariable_FallsBackToDefault()
    {
        var previousEnv = Environment.GetEnvironmentVariable("AFDEDUP_DB");
        var previousDir = Environment.CurrentDirectory;
        try
        {
            Environment.SetEnvironmentVariable("AFDEDUP_DB", "");
            Environment.CurrentDirectory = _dir.FullName;

            var result = Run("find-dupes");

            Assert.Equal(2, result.Code);
            Assert.StartsWith("error:", result.Err, StringComparison.Ordinal);
            Assert.Contains(CliApp.DefaultDatabase, result.Err, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(_dir.FullName, CliApp.DefaultDatabase)));
        }
        finally
        {
            Environment.CurrentDirectory = previousDir;
            Environment.SetEnvironmentVariable("AFDEDUP_DB", previousEnv);
        }
    }
}
