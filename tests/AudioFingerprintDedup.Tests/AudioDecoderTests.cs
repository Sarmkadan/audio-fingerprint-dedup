using System.Reflection;

namespace AudioFingerprintDedup.Tests;

public sealed class AudioDecoderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("audio-decoder-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static int[] Pcm() => TestAudio.ToInt16(TestAudio.Melody(3, 0.25, 22050)).Select(v => (int)v).ToArray();

    private string WriteFile(string name, byte[] bytes)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] Id3Tag(int size, bool footer, byte[] payload)
    {
        var header = new byte[10];
        "ID3"u8.CopyTo(header);
        header[3] = 4;
        header[5] = (byte)(footer ? 0x10 : 0);
        header[6] = (byte)((size >> 21) & 0x7F);
        header[7] = (byte)((size >> 14) & 0x7F);
        header[8] = (byte)((size >> 7) & 0x7F);
        header[9] = (byte)(size & 0x7F);
        var footerBytes = footer ? "3DI\x04\x00\x00\x00\x00\x00\x05"u8.ToArray() : [];
        return [.. header, .. new byte[size], .. footerBytes, .. payload];
    }

    [Fact]
    public void DecodeFile_FlacBytesNamedWav_Decodes()
    {
        var pcm = Pcm();
        var path = WriteFile("x.wav", FlacTestEncoder.Encode([pcm], 22050));

        var audio = AudioDecoder.CreateDefault().DecodeFile(path);

        Assert.Equal(22050, audio.SampleRate);
        Assert.Equal(pcm.Length, audio.Samples.Length);
    }

    [Fact]
    public void DecodeFile_WavBytesNamedFlac_Decodes()
    {
        var mono = TestAudio.Melody(3, 0.25, 22050);
        var path = WriteFile("x.flac", TestAudio.Wav16(22050, mono));

        var audio = AudioDecoder.CreateDefault().DecodeFile(path);

        Assert.Equal(22050, audio.SampleRate);
        Assert.Equal(mono.Length, audio.Samples.Length);
    }

    [Fact]
    public void DecodeFile_UnknownBytesNamedWav_ThrowsAudioFormatException()
    {
        var path = WriteFile("x.wav", "definitely not audio"u8.ToArray());

        Assert.Throws<AudioFormatException>(() => AudioDecoder.CreateDefault().DecodeFile(path));
    }

    [Fact]
    public void Decode_Stream_Unrecognized_WithoutFfmpeg_Throws()
    {
        var decoder = AudioDecoder.CreateDefault();

        Assert.Throws<AudioFormatException>(() => decoder.Decode(new MemoryStream("definitely not audio"u8.ToArray())));
    }

    [Theory]
    [InlineData("a.wav", true)]
    [InlineData("a.WAV", true)]
    [InlineData("a.wave", true)]
    [InlineData("a.flac", true)]
    [InlineData("a.FlAc", true)]
    [InlineData("a.mp3", false)]
    public void CanDecode_IsExtensionBased_CaseInsensitive(string path, bool expected)
    {
        Assert.Equal(expected, AudioDecoder.CreateDefault().CanDecode(path));
    }

    [Fact]
    public void CreateDefault_WithFfmpeg_AppendsFfmpegLast()
    {
        Assert.False(AudioDecoder.CreateDefault().CanDecode("a.mp3"));

        var withFfmpeg = AudioDecoder.CreateDefault(new FfmpegPcmDecoder());

        Assert.True(withFfmpeg.CanDecode("a.mp3"));
        var decoders = (IReadOnlyList<IPcmDecoder>)typeof(AudioDecoder)
            .GetField("_decoders", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(withFfmpeg)!;
        Assert.IsType<FfmpegPcmDecoder>(decoders[^1]);
    }

    [Fact]
    public void Sniffer_SkipsId3v2Prefix()
    {
        var wav = TestAudio.Wav16(8000, TestAudio.Sine(440, 0.05, 8000));
        var flac = FlacTestEncoder.Encode([Pcm()], 22050);

        Assert.Equal(AudioKind.Wav, AudioSniffer.Sniff(Id3Tag(5, false, wav)));
        Assert.Equal(AudioKind.Flac, AudioSniffer.Sniff(Id3Tag(5, false, flac)));
        Assert.Equal(AudioKind.Flac, AudioSniffer.Sniff(Id3Tag(5, true, flac)));
        Assert.Equal(AudioKind.Unknown, AudioSniffer.Sniff(Id3Tag(5, false, flac).AsSpan(0, 9)));
    }
}
