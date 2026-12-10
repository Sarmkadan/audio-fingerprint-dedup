using System.Text;

namespace AudioFingerprintDedup.Tests;

public class WavDecoderTests
{
    [Fact]
    public void Decode_Pcm16Mono_RoundTripsSamples()
    {
        var src = TestAudio.Sine(440, 0.1, 8000);
        var audio = TestAudio.Decode(TestAudio.Wav16(8000, src));

        Assert.Equal(8000, audio.SampleRate);
        Assert.Equal(1, audio.SourceChannels);
        Assert.Equal(src.Length, audio.Samples.Length);
        for (var i = 0; i < src.Length; i++)
        {
            Assert.InRange(audio.Samples[i] - src[i], -1e-4f, 1e-4f);
        }
    }

    [Fact]
    public void Decode_Stereo_AveragesChannels()
    {
        var left = Enumerable.Repeat(0.5f, 100).ToArray();
        var right = Enumerable.Repeat(-0.25f, 100).ToArray();
        var audio = TestAudio.Decode(TestAudio.Wav16(44100, left, right));

        Assert.Equal(2, audio.SourceChannels);
        Assert.Equal(100, audio.Samples.Length);
        Assert.All(audio.Samples, s => Assert.InRange(s, 0.124f, 0.126f));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(24)]
    [InlineData(32)]
    public void Decode_OtherBitDepths_ProduceNormalizedSamples(int bits)
    {
        var src = TestAudio.Sine(100, 0.05, 8000, 0.8);
        var bytes = bits switch
        {
            8 => TestAudio.Wav8(8000, src),
            24 => TestAudio.Wav24(8000, src),
            _ => TestAudio.WavFloat(8000, src),
        };
        var audio = TestAudio.Decode(bytes);
        var tolerance = bits == 8 ? 0.01f : 1e-4f;

        Assert.Equal(src.Length, audio.Samples.Length);
        for (var i = 0; i < src.Length; i++)
        {
            Assert.InRange(audio.Samples[i] - src[i], -tolerance, tolerance);
        }
    }

    [Fact]
    public void Decode_SkipsUnknownOddSizedChunks()
    {
        var list = "LIST"u8.ToArray().Concat(BitConverter.GetBytes(3)).Concat(new byte[] { 1, 2, 3, 0 }).ToArray();
        var data = new byte[] { 0x00, 0x40, 0x00, 0xC0 };
        var wav = TestAudio.WavContainer(1, 1, 8000, 16, data, list);

        var audio = TestAudio.Decode(wav);

        Assert.Equal([0.5f, -0.5f], audio.Samples);
    }

    [Fact]
    public void Decode_NotRiff_Throws()
    {
        var bytes = Encoding.ASCII.GetBytes("OggS-not-a-wave-file");
        Assert.Throws<AudioFormatException>(() => new WavDecoder().Decode(new MemoryStream(bytes)));
    }

    [Fact]
    public void Decode_MissingDataChunk_Throws()
    {
        var wav = TestAudio.Wav16(8000, new float[10]);
        var truncated = wav.AsSpan(0, 36).ToArray();
        Assert.Throws<AudioFormatException>(() => new WavDecoder().Decode(new MemoryStream(truncated)));
    }

    [Fact]
    public void Decode_UnsupportedFormatTag_Throws()
    {
        var wav = TestAudio.WavContainer(2, 1, 8000, 4, new byte[8]);
        Assert.Throws<AudioFormatException>(() => new WavDecoder().Decode(new MemoryStream(wav)));
    }
}
