using System.Buffers.Binary;

namespace AudioFingerprintDedup;

/// <summary>
/// Pure managed RIFF/WAVE reader supporting 8/16/24/32-bit integer PCM and 32/64-bit IEEE float.
/// Also reads RF64 and BW64 files (64-bit sizes from the ds64 chunk). The data chunk is converted block by block
/// straight into the mono buffer, so memory stays close to the size of the decoded output.
/// </summary>
public sealed class WavDecoder : IPcmDecoder
{
    private const ushort FormatPcm = 1;
    private const ushort FormatFloat = 3;
    private const ushort FormatExtensible = 0xFFFE;

    // Chunk size written by RF64/BW64 writers (real size is in ds64) and by streaming encoders (size unknown).
    private const uint SizeUnknown = 0xFFFFFFFF;
    private const int BlockBytes = 64 * 1024;
    private const int UnknownLengthCapacityFrames = 1 << 20;
    private const uint MaxFmtChunkBytes = 64 * 1024;

    /// <inheritdoc />
    public bool CanDecode(string path) =>
        path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".wave", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public PcmAudio Decode(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var reader = new BinaryReader(stream, System.Text.Encoding.ASCII, leaveOpen: true);
        Span<byte> tag = stackalloc byte[4];

        if (!TryReadTag(stream, tag) ||
            !(tag.SequenceEqual("RIFF"u8) || tag.SequenceEqual("RF64"u8) || tag.SequenceEqual("BW64"u8)))
        {
            throw new AudioFormatException("Not a RIFF file.");
        }

        ReadHeaderUInt32(reader);
        if (!TryReadTag(stream, tag) || !tag.SequenceEqual("WAVE"u8))
        {
            throw new AudioFormatException("RIFF file is not WAVE.");
        }

        ushort format = 0;
        int channels = 0;
        int sampleRate = 0;
        int bits = 0;
        long? ds64DataSize = null;

        while (TryReadTag(stream, tag))
        {
            var size = ReadHeaderUInt32(reader);
            if (tag.SequenceEqual("fmt "u8))
            {
                if (size > MaxFmtChunkBytes)
                {
                    throw new AudioFormatException("fmt chunk too large.");
                }

                var fmt = ReadExact(reader, size);
                if (fmt.Length < 16)
                {
                    throw new AudioFormatException("fmt chunk too short.");
                }

                format = BinaryPrimitives.ReadUInt16LittleEndian(fmt);
                channels = BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(2));
                sampleRate = BinaryPrimitives.ReadInt32LittleEndian(fmt.AsSpan(4));
                bits = BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(14));
                if (format == FormatExtensible)
                {
                    if (fmt.Length < 26)
                    {
                        throw new AudioFormatException("WAVE_FORMAT_EXTENSIBLE fmt chunk too short.");
                    }

                    format = BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(24));
                }
            }
            else if (tag.SequenceEqual("ds64"u8))
            {
                var ds64 = ReadExact(reader, size);
                if (ds64.Length < 16)
                {
                    throw new AudioFormatException("ds64 chunk too short.");
                }

                // riffSize (8 bytes) comes first; dataSize follows at offset 8.
                var dataSize = BinaryPrimitives.ReadUInt64LittleEndian(ds64.AsSpan(8));
                ds64DataSize = (long)Math.Min(dataSize, long.MaxValue);
            }
            else if (tag.SequenceEqual("data"u8))
            {
                if (channels <= 0 || sampleRate <= 0)
                {
                    throw new AudioFormatException("Missing or invalid fmt chunk.");
                }

                ValidateSampleFormat(format, bits);
                var declared = size != SizeUnknown ? size : (ds64DataSize ?? -1);
                return ReadData(stream, declared, channels, sampleRate, format, bits);
            }
            else
            {
                Skip(stream, size);
            }

            if ((size & 1) == 1 && (!stream.CanSeek || stream.Position < stream.Length))
            {
                stream.ReadByte();
            }
        }

        if (channels <= 0 || sampleRate <= 0)
        {
            throw new AudioFormatException("Missing or invalid fmt chunk.");
        }

        throw new AudioFormatException("Missing data chunk.");
    }

    /// <summary>
    /// Reads the data chunk in blocks and writes the mono samples. A declared size of -1 means unknown,
    /// and so does any size larger than the stream: both read to end of stream. A trailing partial frame is dropped.
    /// </summary>
    private static PcmAudio ReadData(Stream stream, long declaredBytes, int channels, int sampleRate, ushort format, int bits)
    {
        var bytesPerSample = bits / 8;
        var frameBytes = channels * bytesPerSample;
        var bytes = new byte[Math.Max(BlockBytes, frameBytes)];
        var scratch = new float[bytes.Length / bytesPerSample];
        var mono = new float[InitialCapacityFrames(stream, declaredBytes, frameBytes)];
        var limit = declaredBytes >= 0 ? declaredBytes : long.MaxValue;
        long consumed = 0;
        var frames = 0;
        var carry = 0;

        while (consumed < limit)
        {
            var want = (int)Math.Min(bytes.Length - carry, limit - consumed);
            var read = stream.ReadAtLeast(bytes.AsSpan(carry, want), want, throwOnEndOfStream: false);
            if (read == 0)
            {
                break;
            }

            consumed += read;
            var filled = carry + read;
            var whole = filled - (filled % frameBytes);
            var blockFrames = whole / frameBytes;

            ConvertBlock(bytes.AsSpan(0, whole), format, bits, scratch);
            if (frames + blockFrames > mono.Length)
            {
                Array.Resize(ref mono, (int)Math.Min(Math.Max(2L * mono.Length, frames + blockFrames), Array.MaxLength));
            }

            DownmixInto(scratch.AsSpan(0, whole / bytesPerSample), channels, mono.AsSpan(frames, blockFrames));
            frames += blockFrames;

            carry = filled - whole;
            bytes.AsSpan(whole, carry).CopyTo(bytes);
        }

        if (frames != mono.Length)
        {
            Array.Resize(ref mono, frames);
        }

        return new PcmAudio(mono, sampleRate, channels);
    }

    private static int InitialCapacityFrames(Stream stream, long declaredBytes, int frameBytes)
    {
        if (!stream.CanSeek)
        {
            return declaredBytes >= 0
                ? (int)Math.Min(declaredBytes / frameBytes, UnknownLengthCapacityFrames)
                : UnknownLengthCapacityFrames;
        }

        // A seekable stream bounds the data size, so the buffer is usually allocated exactly once.
        var remaining = Math.Max(0, stream.Length - stream.Position);
        var expected = declaredBytes >= 0 ? Math.Min(declaredBytes, remaining) : remaining;
        return (int)Math.Min(expected / frameBytes, Array.MaxLength);
    }

    private static void ValidateSampleFormat(ushort format, int bits)
    {
        if (bits <= 0 || bits % 8 != 0)
        {
            throw new AudioFormatException($"Unsupported bit depth {bits}.");
        }

        var supported = (format, bits) is (FormatPcm, 8 or 16 or 24 or 32) or (FormatFloat, 32 or 64);
        if (!supported)
        {
            throw new AudioFormatException($"Unsupported WAVE format {format} with {bits} bits.");
        }
    }

    private static void ConvertBlock(ReadOnlySpan<byte> span, ushort format, int bits, Span<float> result)
    {
        var bytesPerSample = bits / 8;
        var count = span.Length / bytesPerSample;

        switch (format, bits)
        {
            case (FormatPcm, 8):
                for (var i = 0; i < count; i++)
                {
                    result[i] = (span[i] - 128) / 128f;
                }

                break;
            case (FormatPcm, 16):
                for (var i = 0; i < count; i++)
                {
                    result[i] = BinaryPrimitives.ReadInt16LittleEndian(span[(i * 2)..]) / 32768f;
                }

                break;
            case (FormatPcm, 24):
                for (var i = 0; i < count; i++)
                {
                    var o = i * 3;
                    var v = span[o] | (span[o + 1] << 8) | ((sbyte)span[o + 2] << 16);
                    result[i] = v / 8388608f;
                }

                break;
            case (FormatPcm, 32):
                for (var i = 0; i < count; i++)
                {
                    result[i] = (float)(BinaryPrimitives.ReadInt32LittleEndian(span[(i * 4)..]) / 2147483648.0);
                }

                break;
            case (FormatFloat, 32):
                for (var i = 0; i < count; i++)
                {
                    result[i] = BinaryPrimitives.ReadSingleLittleEndian(span[(i * 4)..]);
                }

                break;
            case (FormatFloat, 64):
                for (var i = 0; i < count; i++)
                {
                    result[i] = (float)BinaryPrimitives.ReadDoubleLittleEndian(span[(i * 8)..]);
                }

                break;
            default:
                throw new AudioFormatException($"Unsupported WAVE format {format} with {bits} bits.");
        }
    }

    private static void DownmixInto(ReadOnlySpan<float> interleaved, int channels, Span<float> mono)
    {
        if (channels == 1)
        {
            interleaved.CopyTo(mono);
            return;
        }

        for (var i = 0; i < mono.Length; i++)
        {
            float sum = 0;
            for (var c = 0; c < channels; c++)
            {
                sum += interleaved[(i * channels) + c];
            }

            mono[i] = sum / channels;
        }
    }

    private static bool TryReadTag(Stream stream, Span<byte> tag) => stream.ReadAtLeast(tag, 4, throwOnEndOfStream: false) == 4;

    private static uint ReadHeaderUInt32(BinaryReader reader)
    {
        try
        {
            return reader.ReadUInt32();
        }
        catch (EndOfStreamException)
        {
            throw new AudioFormatException("Unexpected end of WAVE stream.");
        }
    }

    private static byte[] ReadExact(BinaryReader reader, uint size)
    {
        var stream = reader.BaseStream;
        if (size > int.MaxValue || (stream.CanSeek && size > Math.Max(0, stream.Length - stream.Position)))
        {
            throw new AudioFormatException("Unexpected end of WAVE stream.");
        }

        var bytes = reader.ReadBytes((int)size);
        if (bytes.Length != size)
        {
            throw new AudioFormatException("Unexpected end of WAVE stream.");
        }

        return bytes;
    }

    private static void Skip(Stream stream, uint size)
    {
        if (stream.CanSeek)
        {
            stream.Seek(size, SeekOrigin.Current);
            return;
        }

        var block = new byte[(int)Math.Min(size, (uint)BlockBytes)];
        var remaining = size;
        while (remaining > 0)
        {
            var want = (int)Math.Min(remaining, (uint)block.Length);
            if (stream.ReadAtLeast(block.AsSpan(0, want), want, throwOnEndOfStream: false) < want)
            {
                throw new AudioFormatException("Unexpected end of WAVE stream.");
            }

            remaining -= (uint)want;
        }
    }
}
