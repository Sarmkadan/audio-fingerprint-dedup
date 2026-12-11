using System.Text;

namespace AudioFingerprintDedup.Tests;

public class WavHeaderValidationTests
{
    [Fact]
    public void Decode_FmtChunkSizeOverflow_ThrowsAudioFormatException()
    {
        var bytes = Riff("fmt "u8.ToArray(), [0xFF, 0xFF, 0xFF, 0xFF]);

        Assert.Throws<AudioFormatException>(() => new WavDecoder().Decode(new MemoryStream(bytes)));
    }

    [Fact]
    public void Decode_FmtChunkClaims2GB_ThrowsWithoutAllocating()
    {
        var bytes = Riff("fmt "u8.ToArray(), [0xF0, 0xFF, 0xFF, 0x7F], new byte[16]);

        Assert.Throws<AudioFormatException>(() => new WavDecoder().Decode(new MemoryStream(bytes)));
    }

    [Fact]
    public void Decode_TruncatedAfterRiffTag_ThrowsAudioFormatException()
    {
        var bytes = Encoding.ASCII.GetBytes("RIFF");

        Assert.Throws<AudioFormatException>(() => new WavDecoder().Decode(new MemoryStream(bytes)));
    }

    [Fact]
    public void Decode_TruncatedChunkHeader_ThrowsAudioFormatException()
    {
        var wav = TestAudio.Wav16(8000, TestAudio.Sine(440, 0.01, 8000));
        // RIFF header (12) + fmt chunk (24) puts the data chunk header at offset 36; keep "data" plus 2 bytes of its size.
        var truncated = wav.AsSpan(0, 36 + 4 + 2).ToArray();

        Assert.Throws<AudioFormatException>(() => new WavDecoder().Decode(new MemoryStream(truncated)));
    }

    [Fact]
    public void Decode_NonSeekableStreamWithOddChunk_Decodes()
    {
        var data = new byte[] { 0x00, 0x40, 0x00, 0xC0 };
        // A real odd-sized chunk (3 bytes plus pad byte) so the parser exercises the padding read on a forward-only stream.
        var junk = "junk"u8.ToArray().Concat(BitConverter.GetBytes(3)).Concat(new byte[] { 1, 2, 3, 0 }).ToArray();
        var wav = TestAudio.WavContainer(1, 1, 11025, 16, data, junk);

        var seekable = TestAudio.Decode(wav);
        var forward = new WavDecoder().Decode(new ForwardOnlyStream(new MemoryStream(wav)));

        Assert.Equal(seekable.Samples, forward.Samples);
        Assert.Equal([0.5f, -0.5f], forward.Samples);
    }

    private static byte[] Riff(byte[] chunkTag, byte[] sizeField, byte[]? payload = null)
    {
        using var ms = new MemoryStream();
        ms.Write("RIFF"u8);
        ms.Write(new byte[4]);
        ms.Write("WAVE"u8);
        ms.Write(chunkTag);
        ms.Write(sizeField);
        if (payload is not null)
        {
            ms.Write(payload);
        }

        return ms.ToArray();
    }

    /// <summary>A read-only stream that reports CanSeek = false and throws on Position and Length, like a pipe.</summary>
    private sealed class ForwardOnlyStream(Stream inner) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
