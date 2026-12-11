using System.Buffers.Binary;
using System.Text;

namespace AudioFingerprintDedup.Tests;

public class WavDecoderFormatTests
{
    [Fact]
    public void Decode_Pcm32Int_NormalizesToUnitRange()
    {
        var data = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0), 0);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), int.MaxValue);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), int.MinValue);
        var wav = TestAudio.WavContainer(1, 1, 8000, 32, data);

        var audio = TestAudio.Decode(wav);

        Assert.Equal(3, audio.Samples.Length);
        Assert.InRange(audio.Samples[0], -1e-7f, 1e-7f);
        Assert.InRange(audio.Samples[1], 1f - 1e-6f, 1f);
        Assert.Equal(-1f, audio.Samples[2]);
    }

    [Fact]
    public void Decode_Float64_RoundTrips()
    {
        var src = new double[] { 0.0, 0.5, -0.25, 0.123456789 };
        var data = new byte[src.Length * 8];
        for (var i = 0; i < src.Length; i++)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(data.AsSpan(i * 8), src[i]);
        }

        var audio = TestAudio.Decode(TestAudio.WavContainer(3, 1, 8000, 64, data));

        Assert.Equal(src.Length, audio.Samples.Length);
        for (var i = 0; i < src.Length; i++)
        {
            Assert.InRange(audio.Samples[i] - src[i], -1e-6, 1e-6);
        }
    }

    [Fact]
    public void Decode_ExtensiblePcm16_Decodes()
    {
        var src = TestAudio.Sine(440, 0.05, 8000, 0.5);
        var wav = TestAudio.WavContainer(1, 1, 8000, 16, Pcm16(src), extensible: true);

        var audio = TestAudio.Decode(wav);

        Assert.Equal(1, audio.SourceChannels);
        AssertSamplesClose(src, audio.Samples);
    }

    [Fact]
    public void Decode_ExtensibleFloat32_Decodes()
    {
        var src = TestAudio.Sine(440, 0.05, 8000, 0.5);
        var data = new byte[src.Length * 4];
        for (var i = 0; i < src.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(i * 4), src[i]);
        }

        var wav = TestAudio.WavContainer(3, 1, 8000, 32, data, extensible: true);

        var audio = TestAudio.Decode(wav);

        AssertSamplesClose(src, audio.Samples);
    }

    [Fact]
    public void Decode_ExtensibleShortFmt_Throws()
    {
        var wav = BuildWavWithFmt(ExtensibleFmtBody(24, 1, 8000, 16), Pcm16(new float[4]));

        var ex = Assert.Throws<AudioFormatException>(() => TestAudio.Decode(wav));
        Assert.Contains("too short", ex.Message);
    }

    [Fact]
    public void Decode_SixChannels_AveragesAll()
    {
        // Channel c holds (c + 1) * 1000 in every frame, so the mean of the six values is 3500 / 32768.
        var data = new byte[3 * 6 * 2];
        for (var i = 0; i < 3 * 6; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(i * 2), (short)((i % 6 + 1) * 1000));
        }

        var audio = TestAudio.Decode(TestAudio.WavContainer(1, 6, 8000, 16, data));

        Assert.Equal(6, audio.SourceChannels);
        Assert.Equal(3, audio.Samples.Length);
        var expected = 3500f / 32768f;
        Assert.All(audio.Samples, s => Assert.InRange(s - expected, -1e-6f, 1e-6f));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Decode_DataSizeLargerThanFile_DecodesAvailableBytes(bool seekable)
    {
        var src = TestAudio.Sine(330, 0.05, 8000, 0.5);
        var wav = WithDataSize(TestAudio.Wav16(8000, src), 1_000_000, src.Length * 2);

        var audio = TestAudio.Decode(wav, seekable);

        Assert.Equal(src.Length, audio.Samples.Length);
        AssertSamplesClose(src, audio.Samples);
    }

    [Fact]
    public void Decode_DataBeforeFmt_Throws()
    {
        // The data branch returns as soon as it is reached, so a fmt chunk that follows it is never seen.
        var wav = BuildWavChunks(
            Chunk("data", Pcm16(new float[] { 0.5f, -0.5f })),
            Chunk("fmt ", PcmFmtBody(1, 1, 8000, 16)));

        var ex = Assert.Throws<AudioFormatException>(() => TestAudio.Decode(wav));
        Assert.Contains("fmt", ex.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Decode_TrailingPartialSample_IsDropped(bool seekable)
    {
        // 5 bytes of 16-bit mono: two whole samples and one stray byte.
        var data = new byte[] { 0x00, 0x40, 0x00, 0xC0, 0x7F };
        var wav = TestAudio.WavContainer(1, 1, 8000, 16, data);

        var audio = TestAudio.Decode(wav, seekable);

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

    private static byte[] PcmFmtBody(ushort format, int channels, int rate, int bits)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.ASCII);
        w.Write(format);
        w.Write((ushort)channels);
        w.Write(rate);
        w.Write(rate * channels * bits / 8);
        w.Write((ushort)(channels * bits / 8));
        w.Write((ushort)bits);
        w.Flush();
        return ms.ToArray();
    }

    /// <summary>A WAVE_FORMAT_EXTENSIBLE fmt body of <paramref name="length"/> bytes, with the 16-byte base header and cbSize 22 when long enough.</summary>
    private static byte[] ExtensibleFmtBody(int length, int channels, int rate, int bits)
    {
        var body = new byte[length];
        PcmFmtBody(0xFFFE, channels, rate, bits).CopyTo(body, 0);
        if (length >= 18)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(16), 22);
        }

        if (length >= 26)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(18), (ushort)bits);
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(20), (uint)(channels == 1 ? 0x4 : 0x3));
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(24), 1);
        }

        return body;
    }

    private static byte[] Chunk(string tag, byte[] body)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.ASCII);
        w.Write(Encoding.ASCII.GetBytes(tag));
        w.Write(body.Length);
        w.Write(body);
        w.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildWavChunks(params byte[][] chunks)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.ASCII);
        w.Write("RIFF"u8);
        w.Write(0);
        w.Write("WAVE"u8);
        foreach (var chunk in chunks)
        {
            w.Write(chunk);
        }

        w.Flush();
        var bytes = ms.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), bytes.Length - 8);
        return bytes;
    }

    private static byte[] BuildWavWithFmt(byte[] fmtBody, byte[] data) =>
        BuildWavChunks(Chunk("fmt ", fmtBody), Chunk("data", data));

    /// <summary>Overwrites the size field of the trailing data chunk. The data chunk must be the last chunk in <paramref name="wav"/>.</summary>
    private static byte[] WithDataSize(byte[] wav, uint size, int dataLength)
    {
        var copy = (byte[])wav.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(copy.Length - dataLength - 4), size);
        return copy;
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
