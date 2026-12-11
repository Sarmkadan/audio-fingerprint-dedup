using System.Buffers.Binary;

namespace AudioFingerprintDedup.Tests;

public sealed class FfmpegPcmDecoderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ffmpeg-pcm-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public void Decode_StdinSamplesRoundTripUnchanged()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // About 1.2 MB of f32le: well beyond a pipe buffer, so stdin, stdout and stderr must be drained concurrently.
        var expected = new float[300_000];
        for (var i = 0; i < expected.Length; i++)
        {
            expected[i] = (float)Math.Sin(i * 0.01) * ((i % 7) - 3);
        }

        var bytes = new byte[expected.Length * 4];
        for (var i = 0; i < expected.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 4, 4), expected[i]);
        }

        var script = WriteFakeFfmpeg("cat");

        var audio = new FfmpegPcmDecoder(script, 22050).Decode(new MemoryStream(bytes));

        Assert.Equal(22050, audio.SampleRate);
        Assert.Equal(1, audio.SourceChannels);
        Assert.Equal(expected, audio.Samples);
    }

    [Fact]
    public void Decode_NonZeroExit_ThrowsWithStderr()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var script = WriteFakeFfmpeg("cat >/dev/null\necho 'Invalid data found when processing input' >&2\nexit 1");

        var ex = Assert.Throws<AudioFormatException>(() =>
            new FfmpegPcmDecoder(script).Decode(new MemoryStream(new byte[1024])));

        Assert.StartsWith("ffmpeg failed: ", ex.Message);
        Assert.Contains("Invalid data found when processing input", ex.Message);
    }

    [Fact]
    public async Task Decode_ChildExitsBeforeReadingStdin_DoesNotHang()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Reads a few bytes, emits two zero samples and exits while most of the 1 MiB input is still unread.
        var script = WriteFakeFfmpeg("head -c 4 >/dev/null\nhead -c 8 /dev/zero\nexit 0");
        var decoder = new FfmpegPcmDecoder(script);
        var input = new MemoryStream(new byte[1 << 20]);

        var decoding = Task.Run(() => decoder.Decode(input));
        var finished = await Task.WhenAny(decoding, Task.Delay(TimeSpan.FromSeconds(5)));

        Assert.Same(decoding, finished);
        Assert.Equal(new float[2], (await decoding).Samples);
    }

    [Fact]
    public void IsAvailable_MissingBinary_ReturnsFalse()
    {
        var decoder = new FfmpegPcmDecoder(Path.Combine(_dir, "no-such-ffmpeg"));

        Assert.False(decoder.IsAvailable());
    }

    [Fact]
    public void AudioDecoder_Decode_RiffMagic_UsesWavDecoderNotFfmpeg()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var mono = TestAudio.Melody(5, 0.1, 22050);
        var wav = TestAudio.Wav16(22050, mono);
        var ffmpeg = new FfmpegPcmDecoder(WriteFakeFfmpeg("echo 'ffmpeg must not run' >&2\nexit 1"));

        var audio = AudioDecoder.CreateDefault(ffmpeg).Decode(new MemoryStream(wav));

        Assert.Equal(22050, audio.SampleRate);
        Assert.Equal(mono.Length, audio.Samples.Length);
    }

    [Fact]
    public void AudioDecoder_Decode_FlacMagic_UsesFlacDecoderNotFfmpeg()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var pcm = TestAudio.ToInt16(TestAudio.Melody(3, 0.25, 22050)).Select(v => (int)v).ToArray();
        var flac = FlacTestEncoder.Encode([pcm], 22050);
        var ffmpeg = new FfmpegPcmDecoder(WriteFakeFfmpeg("echo 'ffmpeg must not run' >&2\nexit 1"));

        var audio = AudioDecoder.CreateDefault(ffmpeg).Decode(new MemoryStream(flac));

        Assert.Equal(22050, audio.SampleRate);
        Assert.Equal(pcm.Length, audio.Samples.Length);
    }

    [Fact]
    public void AudioDecoder_Decode_UnknownMagic_FallsBackToFfmpeg()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var bytes = new byte[8];
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(0, 4), 1.0f);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(4, 4), -0.5f);
        var ffmpeg = new FfmpegPcmDecoder(WriteFakeFfmpeg("cat"));

        var audio = AudioDecoder.CreateDefault(ffmpeg).Decode(new MemoryStream(bytes));

        Assert.Equal(new[] { 1.0f, -0.5f }, audio.Samples);
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private string WriteFakeFfmpeg(string body)
    {
        var path = Path.Combine(_dir, $"fake-ffmpeg-{Guid.NewGuid():N}.sh");
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }
}
