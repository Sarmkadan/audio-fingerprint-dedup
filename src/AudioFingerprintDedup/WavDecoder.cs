using System.Buffers.Binary;

namespace AudioFingerprintDedup;

/// <summary>
/// Pure managed RIFF/WAVE reader supporting 8/16/24/32-bit integer PCM and 32/64-bit IEEE float.
/// </summary>
public sealed class WavDecoder : IPcmDecoder
{
    private const ushort FormatPcm = 1;
    private const ushort FormatFloat = 3;
    private const ushort FormatExtensible = 0xFFFE;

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

        if (!TryReadTag(reader, tag) || !tag.SequenceEqual("RIFF"u8))
        {
            throw new AudioFormatException("Not a RIFF file.");
        }

        reader.ReadUInt32();
        if (!TryReadTag(reader, tag) || !tag.SequenceEqual("WAVE"u8))
        {
            throw new AudioFormatException("RIFF file is not WAVE.");
        }

        ushort format = 0;
        int channels = 0;
        int sampleRate = 0;
        int bits = 0;
        byte[]? data = null;

        while (TryReadTag(reader, tag))
        {
            var size = reader.ReadUInt32();
            if (tag.SequenceEqual("fmt "u8))
            {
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
            else if (tag.SequenceEqual("data"u8))
            {
                var available = stream.CanSeek ? stream.Length - stream.Position : size;
                data = ReadExact(reader, (uint)Math.Min(size, available));
            }
            else
            {
                Skip(reader, size);
            }

            if ((size & 1) == 1 && stream.Position < (stream.CanSeek ? stream.Length : long.MaxValue))
            {
                reader.ReadByte();
            }

            if (data is not null && channels > 0)
            {
                break;
            }
        }

        if (channels <= 0 || sampleRate <= 0)
        {
            throw new AudioFormatException("Missing or invalid fmt chunk.");
        }

        if (data is null)
        {
            throw new AudioFormatException("Missing data chunk.");
        }

        var interleaved = ConvertSamples(data, format, bits);
        return new PcmAudio(PcmAudio.Downmix(interleaved, channels), sampleRate, channels);
    }

    private static float[] ConvertSamples(byte[] data, ushort format, int bits)
    {
        var bytesPerSample = bits / 8;
        if (bytesPerSample == 0 || bits % 8 != 0)
        {
            throw new AudioFormatException($"Unsupported bit depth {bits}.");
        }

        var count = data.Length / bytesPerSample;
        var result = new float[count];
        var span = data.AsSpan();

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

        return result;
    }

    private static bool TryReadTag(BinaryReader reader, Span<byte> tag) => reader.Read(tag) == 4;

    private static byte[] ReadExact(BinaryReader reader, uint size)
    {
        var bytes = reader.ReadBytes(checked((int)size));
        if (bytes.Length != size)
        {
            throw new AudioFormatException("Unexpected end of WAVE stream.");
        }

        return bytes;
    }

    private static void Skip(BinaryReader reader, uint size)
    {
        if (reader.BaseStream.CanSeek)
        {
            reader.BaseStream.Seek(size, SeekOrigin.Current);
        }
        else
        {
            ReadExact(reader, size);
        }
    }
}
