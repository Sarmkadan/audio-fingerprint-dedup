using System.Buffers.Binary;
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

    [Fact]
    public void Decode_Rf64_UsesDs64DataSize_IgnoringTrailingChunk()
    {
        var src = TestAudio.Sine(440, 0.05, 8000);
        var trailing = "LIST"u8.ToArray().Concat(BitConverter.GetBytes(8)).Concat(Enumerable.Repeat((byte)0xAB, 8)).ToArray();
        var wav = BuildRf64(1, 1, 8000, 16, Pcm16(src), trailing);

        var audio = TestAudio.Decode(wav);

        Assert.Equal(8000, audio.SampleRate);
        Assert.Equal(1, audio.SourceChannels);
        AssertSamplesClose(src, audio.Samples);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Decode_DataSizeOfFFFFFFFF_ReadsToEnd(bool seekable)
    {
        var src = TestAudio.Sine(330, 0.05, 8000);
        var wav = WithDataSize(TestAudio.Wav16(8000, src), 0xFFFFFFFF, src.Length * 2);

        var audio = TestAudio.Decode(wav, seekable);

        AssertSamplesClose(src, audio.Samples);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Decode_DataSizeLargerThanStream_ReadsToEnd(bool seekable)
    {
        var src = TestAudio.Sine(330, 0.05, 8000);
        var wav = WithDataSize(TestAudio.Wav16(8000, src), 1_000_000, src.Length * 2);

        var audio = TestAudio.Decode(wav, seekable);

        AssertSamplesClose(src, audio.Samples);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Decode_TruncatedDataChunk_KeepsOnlyWholeFrames(bool seekable)
    {
        var src = TestAudio.Sine(220, 0.1, 8000)[..10];
        var full = TestAudio.Wav16(8000, src);
        // Drop 3 bytes: 17 of the 20 data bytes remain, so only 8 whole 16-bit samples survive.
        var truncated = full[..^3];

        var audio = TestAudio.Decode(truncated, seekable);

        Assert.Equal(8, audio.Samples.Length);
        AssertSamplesClose(src[..8], audio.Samples);
    }

    [Fact]
    public void Decode_Extensible24BitStereo_DownmixesChannels()
    {
        var left = TestAudio.Sine(440, 0.05, 8000, 0.5);
        var right = TestAudio.Sine(660, 0.05, 8000, 0.25);
        var wav = TestAudio.WavContainer(1, 2, 8000, 24, Pcm24Stereo(left, right), extensible: true);

        var audio = TestAudio.Decode(wav);

        Assert.Equal(2, audio.SourceChannels);
        Assert.Equal(8000, audio.SampleRate);
        AssertSamplesClose(Enumerable.Range(0, left.Length).Select(i => (left[i] + right[i]) / 2).ToArray(), audio.Samples);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Decode_LargeStereo24Bit_CrossesBlockBoundaries(bool seekable)
    {
        // 100k frames of 6 bytes is not a multiple of the 64 KB block, so frames straddle block reads.
        var left = TestAudio.Sine(300, 12.5, 8000, 0.5);
        var right = TestAudio.Sine(500, 12.5, 8000, 0.25);
        var wav = TestAudio.WavContainer(1, 2, 8000, 24, Pcm24Stereo(left, right));

        var audio = TestAudio.Decode(wav, seekable);

        Assert.Equal(left.Length, audio.Samples.Length);
        AssertSamplesClose(Enumerable.Range(0, left.Length).Select(i => (left[i] + right[i]) / 2).ToArray(), audio.Samples);
    }

    [Fact]
    public void Decode_NonSeekableStream_SkipsOddSizedChunks()
    {
        var list = "LIST"u8.ToArray().Concat(BitConverter.GetBytes(3)).Concat(new byte[] { 1, 2, 3, 0 }).ToArray();
        var wav = TestAudio.WavContainer(1, 1, 8000, 16, new byte[] { 0x00, 0x40, 0x00, 0xC0 }, list);

        var audio = TestAudio.Decode(wav, seekable: false);

        Assert.Equal([0.5f, -0.5f], audio.Samples);
    }

    private static byte[] Pcm16(float[] mono)
    {
        var data = new byte[mono.Length * 2];
        for (var i = 0; i < mono.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(i * 2), (short)Math.Clamp(Math.Round(mono[i] * 32767.0), short.MinValue, short.MaxValue));
        }

        return data;
    }

    private static byte[] Pcm24Stereo(float[] left, float[] right)
    {
        var data = new byte[left.Length * 6];
        for (var i = 0; i < left.Length; i++)
        {
            WriteInt24(data.AsSpan(i * 6), left[i]);
            WriteInt24(data.AsSpan((i * 6) + 3), right[i]);
        }

        return data;
    }

    private static void WriteInt24(Span<byte> dest, float value)
    {
        var v = (int)Math.Clamp(Math.Round(value * 8388607.0), -8388608, 8388607);
        dest[0] = (byte)v;
        dest[1] = (byte)(v >> 8);
        dest[2] = (byte)(v >> 16);
    }

    /// <summary>Overwrites the size field of the trailing data chunk. The data chunk must be the last chunk in <paramref name="wav"/>.</summary>
    private static byte[] WithDataSize(byte[] wav, uint size, int dataLength)
    {
        var copy = (byte[])wav.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(copy.Length - dataLength - 4), size);
        return copy;
    }

    /// <summary>
    /// Builds an RF64 file: the RIFF header becomes "RF64" with size 0xFFFFFFFF, a ds64 chunk holds the real data size,
    /// and the data chunk header carries 0xFFFFFFFF. <paramref name="trailing"/> is written after the data chunk.
    /// </summary>
    private static byte[] BuildRf64(ushort format, int channels, int rate, int bits, byte[] data, byte[]? trailing = null)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.ASCII);
        w.Write("RF64"u8);
        w.Write(0xFFFFFFFF);
        w.Write("WAVE"u8);
        w.Write("ds64"u8);
        w.Write(28);
        w.Write(0L);
        w.Write((long)data.Length);
        w.Write(0L);
        w.Write(0);
        w.Write("fmt "u8);
        w.Write(16);
        w.Write(format);
        w.Write((ushort)channels);
        w.Write(rate);
        w.Write(rate * channels * bits / 8);
        w.Write((ushort)(channels * bits / 8));
        w.Write((ushort)bits);
        w.Write("data"u8);
        w.Write(0xFFFFFFFF);
        w.Write(data);
        if (trailing is not null)
        {
            w.Write(trailing);
        }

        w.Flush();
        return ms.ToArray();
    }

    private static void AssertSamplesClose(float[] expected, float[] actual, float tolerance = 1e-4f)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.InRange(actual[i] - expected[i], -tolerance, tolerance);
        }
    }
}
