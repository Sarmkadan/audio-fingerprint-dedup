using System.Buffers.Binary;
using System.Diagnostics;

namespace AudioFingerprintDedup.Tests;

public sealed class FfmpegPathDecodeTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ffmpeg-path-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public void DecodeFile_PassesFullPathInsteadOfPipe()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var script = WriteFakeFfmpeg("printf '%s\\n' \"$@\" > \"$0.args\"; head -c 8 /dev/zero");
        var input = Path.Combine(_dir, "clip.mp4");
        File.WriteAllBytes(input, new byte[16]);

        var audio = new FfmpegPcmDecoder(script).DecodeFile(input);

        Assert.Equal(2, audio.Samples.Length);
        Assert.All(audio.Samples, s => Assert.Equal(0f, s));
        AssertPathArguments(script, input);
    }

    [Fact]
    public void AudioDecoder_DecodeFile_UsesPathModeForFfmpeg()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var script = WriteFakeFfmpeg("printf '%s\\n' \"$@\" > \"$0.args\"; head -c 8 /dev/zero");
        var input = Path.Combine(_dir, "clip.m4a");
        File.WriteAllBytes(input, new byte[16]);

        var audio = AudioDecoder.CreateDefault(new FfmpegPcmDecoder(script)).DecodeFile(input);

        Assert.Equal(2, audio.Samples.Length);
        AssertPathArguments(script, input);
    }

    [Fact]
    public void DecodeFile_NonZeroExit_ThrowsWithStderr()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var script = WriteFakeFfmpeg("echo boom >&2; exit 3");
        var input = Path.Combine(_dir, "clip.m4a");
        File.WriteAllBytes(input, new byte[16]);

        var ex = Assert.Throws<AudioFormatException>(() => new FfmpegPcmDecoder(script).DecodeFile(input));

        Assert.Contains("boom", ex.Message);
    }

    [Fact]
    public void DecodeFile_Timeout_KillsProcessAndThrows()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var script = WriteFakeFfmpeg("sleep 30");
        var input = Path.Combine(_dir, "clip.m4a");
        File.WriteAllBytes(input, new byte[16]);
        var decoder = new FfmpegPcmDecoder(script) { Timeout = TimeSpan.FromSeconds(1) };

        var clock = Stopwatch.StartNew();
        var ex = Assert.Throws<AudioFormatException>(() => decoder.DecodeFile(input));
        clock.Stop();

        Assert.Contains("timed out", ex.Message);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"Took {clock.Elapsed}.");
    }

    [Fact]
    public void Decode_Stream_StillWorks()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var script = WriteFakeFfmpeg("cat");
        var bytes = new byte[8];
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(0, 4), 1.0f);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(4, 4), -0.5f);

        var audio = new FfmpegPcmDecoder(script).Decode(new MemoryStream(bytes));

        Assert.Equal(new[] { 1.0f, -0.5f }, audio.Samples);
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private string WriteFakeFfmpeg(string body)
    {
        var path = Path.Combine(_dir, "fake-ffmpeg.sh");
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private static void AssertPathArguments(string script, string input)
    {
        var args = File.ReadAllLines(script + ".args");
        var index = Array.IndexOf(args, "-i");
        Assert.True(index >= 0 && index + 1 < args.Length, "ffmpeg was not given -i <path>.");
        Assert.Equal(Path.GetFullPath(input), args[index + 1]);
        Assert.DoesNotContain("pipe:0", args);
    }
}
