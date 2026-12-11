namespace AudioFingerprintDedup.Tests;

public class FlacId3Tests
{
    private static int[] Pcm(float[] s) => TestAudio.ToInt16(s).Select(v => (int)v).ToArray();

    private static byte[] Flac() =>
        FlacTestEncoder.Encode([Pcm(TestAudio.Melody(1, 0.5, 22050))], 22050, blockSize: 1000);

    private static byte[] Id3v23Header(int payloadSize, byte flags = 0, int declaredSize = -1)
    {
        var size = declaredSize >= 0 ? declaredSize : payloadSize;
        return
        [
            (byte)'I', (byte)'D', (byte)'3', 3, 0, flags,
            (byte)((size >> 21) & 0x7F), (byte)((size >> 14) & 0x7F), (byte)((size >> 7) & 0x7F), (byte)(size & 0x7F),
        ];
    }

    private static byte[] WithPrefix(byte[] prefix, byte[] flac) => [.. prefix, .. flac];

    [Fact]
    public void Decode_WithId3v2Prefix_GivesSameSamplesAsWithout()
    {
        var flac = Flac();
        var tag = Id3v23Header(300).Concat(new byte[300]).ToArray();

        var plain = new FlacDecoder().Decode(new MemoryStream(flac));
        var tagged = new FlacDecoder().Decode(new MemoryStream(WithPrefix(tag, flac)));

        Assert.Equal(plain.SampleRate, tagged.SampleRate);
        Assert.Equal(plain.Samples, tagged.Samples);
    }

    [Fact]
    public void Decode_WithId3v2PrefixAndFooter_Decodes()
    {
        var flac = Flac();
        var footer = "3DI"u8.ToArray().Concat(Id3v23Header(64).Skip(3)).ToArray();
        var tag = Id3v23Header(64, flags: 0x10).Concat(new byte[64]).Concat(footer).ToArray();

        var plain = new FlacDecoder().Decode(new MemoryStream(flac));
        var tagged = new FlacDecoder().Decode(new MemoryStream(WithPrefix(tag, flac)));

        Assert.Equal(plain.Samples, tagged.Samples);
    }

    [Fact]
    public void Decode_Id3SizeBeyondStream_Throws()
    {
        var flac = Flac();
        var tag = Id3v23Header(1_000_000);

        Assert.Throws<AudioFormatException>(() => new FlacDecoder().Decode(new MemoryStream(WithPrefix(tag, flac))));
    }

    [Fact]
    public void Decode_Id3SizeWithHighBitSet_IsNotATag_AndThrowsNotFlac()
    {
        var flac = Flac();
        var tag = Id3v23Header(0, declaredSize: 0);
        tag[9] = 0x80;

        var ex = Assert.Throws<AudioFormatException>(() => new FlacDecoder().Decode(new MemoryStream(WithPrefix(tag, flac))));
        Assert.Equal("Not a FLAC stream.", ex.Message);
    }

    [Fact]
    public void Decode_OnlyId3NoFlac_Throws()
    {
        var tag = Id3v23Header(16).Concat(new byte[16]).ToArray();

        Assert.Throws<AudioFormatException>(() => new FlacDecoder().Decode(new MemoryStream(tag)));
    }
}
