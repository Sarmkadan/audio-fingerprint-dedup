using AudioFingerprintDedup.Cli;

namespace AudioFingerprintDedup.Tests;

public sealed class CliArgParsingTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("afdedup-args-");

    public void Dispose() => _dir.Delete(true);

    private static (int Code, string Out, string Err) Run(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = CliApp.Run(args, o, e);
        return (code, o.ToString(), e.ToString());
    }

    private string Db => Path.Combine(_dir.FullName, "args.db");

    [Fact]
    public void KeepMissingWithInlineValue_IsRejected()
    {
        var lib = Directory.CreateDirectory(Path.Combine(_dir.FullName, "music")).FullName;

        var result = Run("index", lib, "--keep-missing=true", "--db", Db);

        Assert.Equal(2, result.Code);
        Assert.Contains("does not take a value", result.Err, StringComparison.Ordinal);
    }

    [Fact]
    public void EmptyDbValue_IsRejected()
    {
        var result = Run("find-dupes", "--db=");

        Assert.Equal(2, result.Code);
        Assert.Contains("requires a non-empty value", result.Err, StringComparison.Ordinal);
    }

    [Fact]
    public void SingleDashToken_IsRejected()
    {
        var result = Run("index", "-h", "--db", Db);

        Assert.Equal(2, result.Code);
        Assert.Contains("Unknown option '-h'", result.Err, StringComparison.Ordinal);
    }

    [Fact]
    public void DoubleDash_AllowsDashPrefixedFile()
    {
        var lib = Directory.CreateDirectory(Path.Combine(_dir.FullName, "music")).FullName;
        File.WriteAllBytes(Path.Combine(lib, "--take2.wav"), TestAudio.Wav16(22050, TestAudio.Melody(33, 15, 22050)));
        Assert.Equal(0, Run("index", lib, "--db", Db).Code);

        // The file name only starts with a dash when it is relative, so run from its directory.
        var previous = Directory.GetCurrentDirectory();
        Directory.SetCurrentDirectory(lib);
        try
        {
            var result = Run("match", "--db", Db, "--", "--take2.wav");

            Assert.True(result.Code is 0 or 1, result.Err);
        }
        finally
        {
            Directory.SetCurrentDirectory(previous);
        }
    }

    [Fact]
    public void FfmpegFlagBeforeDirectoryNamedFfmpeg_KeepsDirectory()
    {
        var rips = Directory.CreateDirectory(Path.Combine(_dir.FullName, "ffmpeg-rips")).FullName;
        File.WriteAllBytes(Path.Combine(rips, "take.wav"), TestAudio.Wav16(22050, TestAudio.Melody(34, 15, 22050)));

        var result = Run("index", "--ffmpeg", rips, "--db", Db);

        Assert.DoesNotContain("expects exactly one directory", result.Err, StringComparison.Ordinal);
    }

    [Fact]
    public void RandomTokenSequences_NeverThrow()
    {
        string[] pool =
        [
            "index", "find-dupes", "match", "--db", "--db=", "--threshold", "0.5", "--format", "csv",
            "--", "-x", "--keep-missing=1", "--ffmpeg", Path.Combine(_dir.FullName, "missing.wav"),
        ];
        var rng = new Random(99);

        // Relative names created by the random tokens land in the temp directory, not the repository.
        var previous = Directory.GetCurrentDirectory();
        Directory.SetCurrentDirectory(_dir.FullName);
        try
        {
            for (var n = 0; n < 500; n++)
            {
                var tokens = new List<string>();
                var count = rng.Next(0, 7);
                for (var k = 0; k < count; k++)
                {
                    tokens.Add(pool[rng.Next(pool.Length)]);
                }

                if (!tokens.Contains("--"))
                {
                    tokens.AddRange(["--db", Db]);
                }

                int? code = null;
                Exception? thrown = null;
                try
                {
                    code = CliApp.Run(tokens.ToArray(), TextWriter.Null, TextWriter.Null);
                }
                catch (Exception ex)
                {
                    thrown = ex;
                }

                Assert.True(thrown is null, $"threw {thrown?.GetType().Name} for: {string.Join(' ', tokens)}: {thrown?.Message}");
                Assert.True(code is 0 or 1 or 2, $"exit {code} for: {string.Join(' ', tokens)}");
            }
        }
        finally
        {
            Directory.SetCurrentDirectory(previous);
        }
    }
}
