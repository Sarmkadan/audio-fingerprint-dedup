using System.Security.Cryptography;

namespace AudioFingerprintDedup;

/// <summary>
/// Pure managed FLAC decoder (CONSTANT, VERBATIM, FIXED and LPC subframes, all stereo decorrelation modes).
/// </summary>
public sealed class FlacDecoder : IPcmDecoder
{
    /// <inheritdoc />
    public bool CanDecode(string path) => path.EndsWith(".flac", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public PcmAudio Decode(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var data = buffer.ToArray();

        var offset = SkipId3v2(data);
        if (data.Length < offset + 8 || data[offset] != 'f' || data[offset + 1] != 'L' || data[offset + 2] != 'a' || data[offset + 3] != 'C')
        {
            throw new AudioFormatException("Not a FLAC stream.");
        }

        var info = ReadMetadata(data, offset + 4, out var position);
        var reader = new FlacBitReader(data, position);
        // STREAMINFO's total is untrusted, so the initial capacity is bounded by input size; the list still grows as needed.
        var capacityHint = info.TotalSamples > 0 ? Math.Min(info.TotalSamples, (long)data.Length * 8) : 1 << 16;
        var output = new List<float>((int)Math.Min(capacityHint, 1 << 24));
        var warnings = new List<string>();
        using var md5 = info.Md5 is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var frames = 0;
        var intactFrames = 0;

        while (FindSync(data, reader))
        {
            var frameStart = reader.BytePosition;
            FrameHeader header;
            try
            {
                header = ReadFrameHeader(reader, info, data, frameStart);
            }
            catch (AudioFormatException) when (frames > 0)
            {
                reader.SeekToByte(frameStart + 1);
                continue;
            }

            frames++;
            long[][] channels;
            try
            {
                channels = DecodeFrame(reader, header);
                reader.AlignToByte();
                var frameEnd = reader.BytePosition;
                if (reader.ReadBits(16) != Crc16(data.AsSpan(frameStart, frameEnd - frameStart)))
                {
                    throw new AudioFormatException("CRC-16 mismatch.");
                }
            }
            catch (AudioFormatException ex)
            {
                warnings.Add($"FLAC frame at byte {frameStart} skipped: {ex.Message}");
                reader.SeekToByte(frameStart + 1);
                continue;
            }

            intactFrames++;
            if (md5 is not null)
            {
                var remaining = info.TotalSamples > 0 ? (int)Math.Min(info.TotalSamples - output.Count, int.MaxValue) : int.MaxValue;
                HashPcm(md5, channels, Math.Min(header.BlockSize, remaining), info.BitsPerSample);
            }

            var frameScale = 1.0f / (1L << (header.BitsPerSample - 1));
            for (var i = 0; i < header.BlockSize; i++)
            {
                float sum = 0;
                for (var c = 0; c < channels.Length; c++)
                {
                    sum += channels[c][i];
                }

                output.Add(sum / channels.Length * frameScale);
            }

            if (info.TotalSamples > 0 && output.Count >= info.TotalSamples)
            {
                break;
            }
        }

        if (intactFrames == 0 && info.TotalSamples > 0)
        {
            throw new AudioFormatException("FLAC stream contains no decodable frames.");
        }

        // A skipped frame makes the signature meaningless, so only verify it when every frame was intact.
        if (md5 is not null && intactFrames == frames && !md5.GetHashAndReset().AsSpan().SequenceEqual(info.Md5))
        {
            warnings.Add("Decoded audio MD5 does not match the STREAMINFO signature.");
        }

        var samples = output.ToArray();
        if (info.TotalSamples > 0 && samples.Length > info.TotalSamples)
        {
            Array.Resize(ref samples, (int)info.TotalSamples);
        }

        return new PcmAudio(samples, info.SampleRate, info.Channels) { Warnings = warnings };
    }

    private static void HashPcm(IncrementalHash md5, long[][] channels, int frameCount, int bitsPerSample)
    {
        var bytesPerSample = (bitsPerSample + 7) / 8;
        var buffer = new byte[frameCount * channels.Length * bytesPerSample];
        var k = 0;
        for (var i = 0; i < frameCount; i++)
        {
            for (var c = 0; c < channels.Length; c++)
            {
                var value = channels[c][i];
                for (var b = 0; b < bytesPerSample; b++)
                {
                    buffer[k++] = (byte)(value >> (8 * b));
                }
            }
        }

        md5.AppendData(buffer);
    }

    /// <summary>
    /// Returns the offset just past a leading ID3v2 tag, or 0 when the stream does not start with one.
    /// </summary>
    private static int SkipId3v2(byte[] data)
    {
        if (data.Length < 10 || data[0] != 'I' || data[1] != 'D' || data[2] != '3')
        {
            return 0;
        }

        // Each size byte is a syncsafe integer; a set high bit means this is not a real ID3v2 header.
        if (data[6] >= 0x80 || data[7] >= 0x80 || data[8] >= 0x80 || data[9] >= 0x80)
        {
            return 0;
        }

        var size = (data[6] << 21) | (data[7] << 14) | (data[8] << 7) | data[9];
        var offset = 10 + size;
        if ((data[5] & 0x10) != 0)
        {
            offset += 10;
        }

        if (offset > data.Length - 4)
        {
            throw new AudioFormatException("Truncated ID3v2 tag.");
        }

        return offset;
    }

    private static StreamInfo ReadMetadata(byte[] data, int start, out int position)
    {
        position = start;
        StreamInfo? info = null;
        var last = false;
        while (!last)
        {
            if (position + 4 > data.Length)
            {
                throw new AudioFormatException("Truncated FLAC metadata.");
            }

            last = (data[position] & 0x80) != 0;
            var type = data[position] & 0x7F;
            var length = (data[position + 1] << 16) | (data[position + 2] << 8) | data[position + 3];
            position += 4;
            if (position + length > data.Length)
            {
                throw new AudioFormatException("Truncated FLAC metadata block.");
            }

            if (type == 0)
            {
                if (length < 34)
                {
                    throw new AudioFormatException("Invalid FLAC STREAMINFO block.");
                }

                var r = new FlacBitReader(data, position);
                r.ReadBits(16);
                r.ReadBits(16);
                r.ReadBits(24);
                r.ReadBits(24);
                var sampleRate = (int)r.ReadBits(20);
                var channels = (int)r.ReadBits(3) + 1;
                var bps = (int)r.ReadBits(5) + 1;
                var total = ((long)r.ReadBits(4) << 32) | r.ReadBits(32);
                if (sampleRate == 0)
                {
                    throw new AudioFormatException("FLAC STREAMINFO declares a zero sample rate.");
                }

                if (bps < 4)
                {
                    throw new AudioFormatException($"Unsupported FLAC bits per sample {bps}.");
                }

                // All-zero MD5 means the encoder did not write a signature.
                var md5 = data[(position + 18)..(position + 34)];
                info = new StreamInfo(sampleRate, channels, bps, total, md5.Any(b => b != 0) ? md5 : null);
            }

            position += length;
        }

        return info ?? throw new AudioFormatException("FLAC stream has no STREAMINFO block.");
    }

    private static bool FindSync(byte[] data, FlacBitReader reader)
    {
        reader.AlignToByte();
        for (var p = reader.BytePosition; p + 1 < data.Length; p++)
        {
            if (data[p] == 0xFF && (data[p + 1] & 0xFE) == 0xF8)
            {
                reader.SeekToByte(p);
                return true;
            }
        }

        return false;
    }

    private static FrameHeader ReadFrameHeader(FlacBitReader reader, StreamInfo info, byte[] data, int frameStart)
    {
        reader.ReadBits(14);
        reader.ReadBits(1);
        reader.ReadBits(1);
        var blockSizeCode = (int)reader.ReadBits(4);
        var sampleRateCode = (int)reader.ReadBits(4);
        var channelAssignment = (int)reader.ReadBits(4);
        var sampleSizeCode = (int)reader.ReadBits(3);
        reader.ReadBits(1);
        reader.ReadUtf8Number();

        var blockSize = blockSizeCode switch
        {
            1 => 192,
            >= 2 and <= 5 => 576 << (blockSizeCode - 2),
            6 => (int)reader.ReadBits(8) + 1,
            7 => (int)reader.ReadBits(16) + 1,
            >= 8 => 256 << (blockSizeCode - 8),
            _ => throw new AudioFormatException("Reserved FLAC block size code."),
        };

        switch (sampleRateCode)
        {
            case 12:
                reader.ReadBits(8);
                break;
            case 13:
            case 14:
                reader.ReadBits(16);
                break;
            case 15:
                throw new AudioFormatException("Invalid FLAC sample rate code.");
        }

        var bps = sampleSizeCode switch
        {
            0 => info.BitsPerSample,
            1 => 8,
            2 => 12,
            4 => 16,
            5 => 20,
            6 => 24,
            7 => 32,
            _ => throw new AudioFormatException("Reserved FLAC sample size code."),
        };

        if (channelAssignment > 10)
        {
            throw new AudioFormatException("Reserved FLAC channel assignment.");
        }

        var headerEnd = reader.BytePosition;
        var crc = reader.ReadBits(8);
        if (crc != Crc8(data.AsSpan(frameStart, headerEnd - frameStart)))
        {
            throw new AudioFormatException("FLAC frame header CRC mismatch.");
        }

        return new FrameHeader(blockSize, channelAssignment, bps);
    }

    private static long[][] DecodeFrame(FlacBitReader reader, FrameHeader header)
    {
        var assignment = header.ChannelAssignment;
        var channelCount = assignment <= 7 ? assignment + 1 : 2;
        var channels = new long[channelCount][];
        for (var c = 0; c < channelCount; c++)
        {
            var bps = header.BitsPerSample;
            if ((assignment == 8 && c == 1) || (assignment == 9 && c == 0) || (assignment == 10 && c == 1))
            {
                bps++;
            }

            channels[c] = DecodeSubframe(reader, header.BlockSize, bps);
        }

        var n = header.BlockSize;
        switch (assignment)
        {
            case 8:
                for (var i = 0; i < n; i++)
                {
                    channels[1][i] = channels[0][i] - channels[1][i];
                }

                break;
            case 9:
                for (var i = 0; i < n; i++)
                {
                    channels[0][i] += channels[1][i];
                }

                break;
            case 10:
                for (var i = 0; i < n; i++)
                {
                    var side = channels[1][i];
                    var mid = (channels[0][i] << 1) | (side & 1);
                    channels[0][i] = (mid + side) >> 1;
                    channels[1][i] = (mid - side) >> 1;
                }

                break;
        }

        return channels;
    }

    private static long[] DecodeSubframe(FlacBitReader reader, int blockSize, int bps)
    {
        if (reader.ReadBits(1) != 0)
        {
            throw new AudioFormatException("FLAC subframe padding bit set.");
        }

        var type = (int)reader.ReadBits(6);
        var wasted = 0;
        if (reader.ReadBits(1) == 1)
        {
            wasted = (int)Math.Min(reader.ReadUnary(), 64u) + 1;
        }

        bps -= wasted;
        if (bps is < 1 or > 32)
        {
            throw new AudioFormatException($"Unsupported FLAC sample width {bps}.");
        }

        var samples = new long[blockSize];

        if (type == 0)
        {
            var value = reader.ReadSigned(bps);
            Array.Fill(samples, value);
        }
        else if (type == 1)
        {
            for (var i = 0; i < blockSize; i++)
            {
                samples[i] = reader.ReadSigned(bps);
            }
        }
        else if (type is >= 8 and <= 12)
        {
            var order = type & 7;
            ReadWarmup(reader, samples, order, bps);
            ReadResidual(reader, samples, blockSize, order);
            RestoreFixed(samples, order);
        }
        else if (type >= 32)
        {
            var order = (type & 31) + 1;
            ReadWarmup(reader, samples, order, bps);
            var precision = (int)reader.ReadBits(4) + 1;
            if (precision == 16)
            {
                throw new AudioFormatException("Invalid FLAC LPC precision.");
            }

            var shift = reader.ReadSigned(5);
            if (shift < 0)
            {
                throw new AudioFormatException("Negative FLAC LPC shift.");
            }

            var coefs = new long[order];
            for (var i = 0; i < order; i++)
            {
                coefs[i] = reader.ReadSigned(precision);
            }

            ReadResidual(reader, samples, blockSize, order);
            for (var i = order; i < blockSize; i++)
            {
                long sum = 0;
                for (var j = 0; j < order; j++)
                {
                    sum += coefs[j] * samples[i - 1 - j];
                }

                samples[i] += sum >> shift;
            }
        }
        else
        {
            throw new AudioFormatException($"Reserved FLAC subframe type {type}.");
        }

        if (wasted > 0)
        {
            for (var i = 0; i < blockSize; i++)
            {
                samples[i] <<= wasted;
            }
        }

        return samples;
    }

    private static void ReadWarmup(FlacBitReader reader, long[] samples, int order, int bps)
    {
        if (order > samples.Length)
        {
            throw new AudioFormatException("FLAC predictor order exceeds block size.");
        }

        for (var i = 0; i < order; i++)
        {
            samples[i] = reader.ReadSigned(bps);
        }
    }

    private static void ReadResidual(FlacBitReader reader, long[] samples, int blockSize, int order)
    {
        var method = (int)reader.ReadBits(2);
        if (method > 1)
        {
            throw new AudioFormatException("Reserved FLAC residual coding method.");
        }

        var paramBits = method == 0 ? 4 : 5;
        var escape = method == 0 ? 15 : 31;
        var partitionOrder = (int)reader.ReadBits(4);
        var partitions = 1 << partitionOrder;
        var perPartition = blockSize >> partitionOrder;
        if (perPartition < order)
        {
            throw new AudioFormatException("Invalid FLAC partition order.");
        }

        var index = order;
        for (var p = 0; p < partitions; p++)
        {
            var count = p == 0 ? perPartition - order : perPartition;
            var parameter = (int)reader.ReadBits(paramBits);
            if (parameter == escape)
            {
                var rawBits = (int)reader.ReadBits(5);
                for (var i = 0; i < count; i++)
                {
                    samples[index++] = reader.ReadSigned(rawBits);
                }
            }
            else
            {
                for (var i = 0; i < count; i++)
                {
                    samples[index++] = reader.ReadRice(parameter);
                }
            }
        }
    }

    private static void RestoreFixed(long[] s, int order)
    {
        for (var i = order; i < s.Length; i++)
        {
            s[i] += order switch
            {
                0 => 0,
                1 => s[i - 1],
                2 => (2 * s[i - 1]) - s[i - 2],
                3 => (3 * s[i - 1]) - (3 * s[i - 2]) + s[i - 3],
                _ => (4 * s[i - 1]) - (6 * s[i - 2]) + (4 * s[i - 3]) - s[i - 4],
            };
        }
    }

    internal static byte Crc8(ReadOnlySpan<byte> bytes)
    {
        byte crc = 0;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 0x80) != 0 ? (byte)((crc << 1) ^ 0x07) : (byte)(crc << 1);
            }
        }

        return crc;
    }

    internal static ushort Crc16(ReadOnlySpan<byte> bytes)
    {
        ushort crc = 0;
        foreach (var b in bytes)
        {
            crc ^= (ushort)(b << 8);
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x8005) : (ushort)(crc << 1);
            }
        }

        return crc;
    }

    private sealed record StreamInfo(int SampleRate, int Channels, int BitsPerSample, long TotalSamples, byte[]? Md5);

    private readonly record struct FrameHeader(int BlockSize, int ChannelAssignment, int BitsPerSample);
}
