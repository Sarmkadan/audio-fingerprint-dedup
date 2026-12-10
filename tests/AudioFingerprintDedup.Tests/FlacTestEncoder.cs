using System.Security.Cryptography;

namespace AudioFingerprintDedup.Tests;

public enum FlacSubframeKind
{
    Verbatim,
    Fixed2,
    Constant,
}

public enum FlacStereoMode
{
    Independent = 1,
    LeftSide = 8,
    SideRight = 9,
    MidSide = 10,
}

/// <summary>
/// Minimal FLAC encoder used to produce valid test streams without external fixtures.
/// </summary>
internal static class FlacTestEncoder
{
    public static byte[] Encode(
        int[][] channels,
        int sampleRate,
        int bitsPerSample = 16,
        int blockSize = 1152,
        FlacSubframeKind kind = FlacSubframeKind.Fixed2,
        FlacStereoMode stereo = FlacStereoMode.Independent)
    {
        var total = channels[0].Length;
        var w = new BitWriter();
        w.WriteBytes("fLaC"u8);
        w.WriteBits(0x80, 8);
        w.WriteBits(34, 24);
        w.WriteBits((uint)blockSize, 16);
        w.WriteBits((uint)blockSize, 16);
        w.WriteBits(0, 24);
        w.WriteBits(0, 24);
        w.WriteBits((uint)sampleRate, 20);
        w.WriteBits((uint)(channels.Length - 1), 3);
        w.WriteBits((uint)(bitsPerSample - 1), 5);
        w.WriteBits((uint)((long)total >> 32), 4);
        w.WriteBits((uint)total, 32);
        w.WriteBytes(Md5OfPcm(channels, bitsPerSample));

        var frame = 0u;
        for (var start = 0; start < total; start += blockSize, frame++)
        {
            var n = Math.Min(blockSize, total - start);
            var headerStart = w.ByteLength;
            w.WriteBits(0x3FFE, 14);
            w.WriteBits(0, 1);
            w.WriteBits(0, 1);
            w.WriteBits(7, 4);
            w.WriteBits(0, 4);
            var assignment = channels.Length == 2 && stereo != FlacStereoMode.Independent ? (int)stereo : channels.Length - 1;
            w.WriteBits((uint)assignment, 4);
            w.WriteBits(bitsPerSample == 16 ? 4u : bitsPerSample == 24 ? 6u : 0u, 3);
            w.WriteBits(0, 1);
            w.WriteUtf8(frame);
            w.WriteBits((uint)(n - 1), 16);
            w.WriteBits(AudioFingerprintDedup.FlacDecoder.Crc8(w.Bytes(headerStart)), 8);

            var block = channels.Select(c => c.AsSpan(start, n).ToArray().Select(v => (long)v).ToArray()).ToArray();
            var bps = new int[block.Length];
            Array.Fill(bps, bitsPerSample);
            if (assignment >= 8)
            {
                var l = block[0];
                var r = block[1];
                var side = l.Zip(r, (a, b) => a - b).ToArray();
                switch (assignment)
                {
                    case 8:
                        block = [l, side];
                        bps[1]++;
                        break;
                    case 9:
                        block = [side, r];
                        bps[0]++;
                        break;
                    default:
                        block = [l.Zip(r, (a, b) => (a + b) >> 1).ToArray(), side];
                        bps[1]++;
                        break;
                }
            }

            for (var c = 0; c < block.Length; c++)
            {
                WriteSubframe(w, block[c], bps[c], kind);
            }

            w.Align();
            w.WriteBits(FlacDecoder.Crc16(w.Bytes(headerStart)), 16);
        }

        return w.ToArray();
    }

    /// <summary>MD5 over interleaved little-endian samples at the stream bit depth, as STREAMINFO requires.</summary>
    private static byte[] Md5OfPcm(int[][] channels, int bitsPerSample)
    {
        var bytesPerSample = (bitsPerSample + 7) / 8;
        var total = channels[0].Length;
        var pcm = new byte[total * channels.Length * bytesPerSample];
        var k = 0;
        for (var i = 0; i < total; i++)
        {
            foreach (var channel in channels)
            {
                for (var b = 0; b < bytesPerSample; b++)
                {
                    pcm[k++] = (byte)(channel[i] >> (8 * b));
                }
            }
        }

        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        md5.AppendData(pcm);
        return md5.GetHashAndReset();
    }

    private static void WriteSubframe(BitWriter w, long[] s, int bps, FlacSubframeKind kind)
    {
        w.WriteBits(0, 1);
        if (kind == FlacSubframeKind.Constant || s.All(v => v == s[0]))
        {
            w.WriteBits(0, 6);
            w.WriteBits(0, 1);
            w.WriteSigned(s[0], bps);
            return;
        }

        if (kind == FlacSubframeKind.Verbatim || s.Length < 3)
        {
            w.WriteBits(1, 6);
            w.WriteBits(0, 1);
            foreach (var v in s)
            {
                w.WriteSigned(v, bps);
            }

            return;
        }

        w.WriteBits(8 + 2, 6);
        w.WriteBits(0, 1);
        w.WriteSigned(s[0], bps);
        w.WriteSigned(s[1], bps);
        var residual = new long[s.Length - 2];
        for (var i = 2; i < s.Length; i++)
        {
            residual[i - 2] = s[i] - ((2 * s[i - 1]) - s[i - 2]);
        }

        var mean = residual.Length == 0 ? 0 : residual.Average(v => (double)Math.Abs(v));
        var k = mean < 1 ? 0 : Math.Min(14, (int)Math.Floor(Math.Log2(mean)));
        w.WriteBits(0, 2);
        w.WriteBits(0, 4);
        w.WriteBits((uint)k, 4);
        foreach (var r in residual)
        {
            var u = r >= 0 ? (ulong)(2 * r) : (ulong)((-2 * r) - 1);
            var q = u >> k;
            for (ulong z = 0; z < q; z++)
            {
                w.WriteBits(0, 1);
            }

            w.WriteBits(1, 1);
            w.WriteBits((uint)(u & ((1UL << k) - 1)), k);
        }
    }

    private sealed class BitWriter
    {
        private readonly List<byte> _bytes = [];
        private int _current;
        private int _used;

        public int ByteLength => _bytes.Count;

        public void WriteBits(uint value, int count)
        {
            for (var i = count - 1; i >= 0; i--)
            {
                _current = (_current << 1) | (int)((value >> i) & 1);
                _used++;
                if (_used == 8)
                {
                    _bytes.Add((byte)_current);
                    _current = 0;
                    _used = 0;
                }
            }
        }

        public void WriteSigned(long value, int count) => WriteBits((uint)(value & ((1L << count) - 1)), count);

        public void WriteBytes(ReadOnlySpan<byte> bytes)
        {
            foreach (var b in bytes)
            {
                WriteBits(b, 8);
            }
        }

        public void WriteUtf8(uint value)
        {
            if (value < 0x80)
            {
                WriteBits(value, 8);
            }
            else if (value < 0x800)
            {
                WriteBits(0xC0 | (value >> 6), 8);
                WriteBits(0x80 | (value & 0x3F), 8);
            }
            else
            {
                WriteBits(0xE0 | (value >> 12), 8);
                WriteBits(0x80 | ((value >> 6) & 0x3F), 8);
                WriteBits(0x80 | (value & 0x3F), 8);
            }
        }

        public void Align()
        {
            while (_used != 0)
            {
                WriteBits(0, 1);
            }
        }

        public byte[] Bytes(int from) => _bytes.Skip(from).ToArray();

        public byte[] ToArray()
        {
            Align();
            return [.. _bytes];
        }
    }
}
