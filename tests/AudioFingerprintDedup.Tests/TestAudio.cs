using System.Buffers.Binary;
using System.Text;

namespace AudioFingerprintDedup.Tests;

/// <summary>
/// Deterministic synthetic signals and in-memory WAV writers for tests.
/// </summary>
internal static class TestAudio
{
    public static float[] Sine(double frequency, double seconds, int rate, double amplitude = 0.5)
    {
        var n = (int)(seconds * rate);
        var s = new float[n];
        for (var i = 0; i < n; i++)
        {
            s[i] = (float)(amplitude * Math.Sin(2 * Math.PI * frequency * i / rate));
        }

        return s;
    }

    public static float[] Sweep(double from, double to, double seconds, int rate, double amplitude = 0.5)
    {
        var n = (int)(seconds * rate);
        var s = new float[n];
        double phase = 0;
        for (var i = 0; i < n; i++)
        {
            var f = from * Math.Pow(to / from, (double)i / n);
            phase += 2 * Math.PI * f / rate;
            s[i] = (float)(amplitude * Math.Sin(phase));
        }

        return s;
    }

    public static float[] Noise(double seconds, int rate, int seed, double amplitude = 0.3)
    {
        var rng = new Random(seed);
        var n = (int)(seconds * rate);
        var s = new float[n];
        for (var i = 0; i < n; i++)
        {
            s[i] = (float)(amplitude * ((rng.NextDouble() * 2) - 1));
        }

        return s;
    }

    /// <summary>A pseudo-random melody of harmonic notes, like a simple synthesized song.</summary>
    public static float[] Melody(int seed, double seconds, int rate)
    {
        var rng = new Random(seed);
        var n = (int)(seconds * rate);
        var s = new float[n];
        var i = 0;
        while (i < n)
        {
            var len = (int)(rate * (0.25 + (rng.NextDouble() * 0.35)));
            var root = 48 + rng.Next(30);
            var notes = new[] { root, root + (rng.Next(2) == 0 ? 3 : 4), root + 7 };
            for (var k = 0; k < len && i < n; k++, i++)
            {
                var env = Math.Min(1.0, Math.Min(k, len - k) / (0.01 * rate));
                double v = 0;
                foreach (var note in notes)
                {
                    var f = 440.0 * Math.Pow(2, (note - 69) / 12.0);
                    v += Math.Sin(2 * Math.PI * f * i / rate) + (0.4 * Math.Sin(4 * Math.PI * f * i / rate));
                }

                s[i] = (float)(0.15 * env * v);
            }
        }

        return s;
    }

    public static float[] AddNoise(float[] signal, double amplitude, int seed)
    {
        var rng = new Random(seed);
        var r = new float[signal.Length];
        for (var i = 0; i < r.Length; i++)
        {
            r[i] = signal[i] + (float)(amplitude * ((rng.NextDouble() * 2) - 1));
        }

        return r;
    }

    public static float[] Slice(float[] signal, double startSeconds, double seconds, int rate)
    {
        var start = (int)(startSeconds * rate);
        var len = Math.Min(signal.Length - start, (int)(seconds * rate));
        return signal.AsSpan(start, len).ToArray();
    }

    public static short[] ToInt16(float[] s) =>
        s.Select(v => (short)Math.Clamp(Math.Round(v * 32767.0), short.MinValue, short.MaxValue)).ToArray();

    public static byte[] Wav16(int rate, params float[][] channels)
    {
        var frames = channels[0].Length;
        var data = new byte[frames * channels.Length * 2];
        for (var i = 0; i < frames; i++)
        {
            for (var c = 0; c < channels.Length; c++)
            {
                var v = (short)Math.Clamp(Math.Round(channels[c][i] * 32767.0), short.MinValue, short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(((i * channels.Length) + c) * 2), v);
            }
        }

        return WavContainer(1, channels.Length, rate, 16, data);
    }

    public static byte[] Wav24(int rate, float[] mono)
    {
        var data = new byte[mono.Length * 3];
        for (var i = 0; i < mono.Length; i++)
        {
            var v = (int)Math.Clamp(Math.Round(mono[i] * 8388607.0), -8388608, 8388607);
            data[i * 3] = (byte)v;
            data[(i * 3) + 1] = (byte)(v >> 8);
            data[(i * 3) + 2] = (byte)(v >> 16);
        }

        return WavContainer(1, 1, rate, 24, data);
    }

    public static byte[] WavFloat(int rate, float[] mono)
    {
        var data = new byte[mono.Length * 4];
        for (var i = 0; i < mono.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(i * 4), mono[i]);
        }

        return WavContainer(3, 1, rate, 32, data);
    }

    public static byte[] Wav8(int rate, float[] mono)
    {
        var data = mono.Select(v => (byte)Math.Clamp(Math.Round((v * 127.0) + 128), 0, 255)).ToArray();
        return WavContainer(1, 1, rate, 8, data);
    }

    /// <summary>Bytes 2-15 of the KSDATAFORMAT_SUBTYPE_PCM/IEEE_FLOAT GUIDs ({xxxxxxxx-0000-0010-8000-00AA00389B71}).</summary>
    private static readonly byte[] SubFormatTail = [0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71];

    /// <summary>
    /// Builds a RIFF file. With <paramref name="extensible"/> the fmt chunk is the 40-byte WAVE_FORMAT_EXTENSIBLE
    /// layout, and <paramref name="format"/> becomes the SubFormat tag.
    /// </summary>
    public static byte[] WavContainer(ushort format, int channels, int rate, int bits, byte[] data, byte[]? extraChunk = null, bool extensible = false)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.ASCII);
        w.Write("RIFF"u8);
        w.Write(0);
        w.Write("WAVE"u8);
        if (extraChunk is not null)
        {
            w.Write(extraChunk);
        }

        w.Write("fmt "u8);
        w.Write(extensible ? 40 : 16);
        w.Write(extensible ? (ushort)0xFFFE : format);
        w.Write((ushort)channels);
        w.Write(rate);
        w.Write(rate * channels * bits / 8);
        w.Write((ushort)(channels * bits / 8));
        w.Write((ushort)bits);
        if (extensible)
        {
            w.Write((ushort)22);
            w.Write((ushort)bits);
            w.Write(channels == 1 ? 0x4 : 0x3);
            w.Write(format);
            w.Write(SubFormatTail);
        }

        w.Write("data"u8);
        w.Write(data.Length);
        w.Write(data);
        w.Flush();
        var bytes = ms.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), bytes.Length - 8);
        return bytes;
    }

    public static PcmAudio Decode(byte[] wav) => new WavDecoder().Decode(new MemoryStream(wav));

    /// <summary>Decodes through a stream that reports CanSeek = false when <paramref name="seekable"/> is false.</summary>
    public static PcmAudio Decode(byte[] wav, bool seekable)
    {
        Stream stream = new MemoryStream(wav);
        return new WavDecoder().Decode(seekable ? stream : new ForwardOnlyStream(stream));
    }

    /// <summary>A read-only stream that reports CanSeek = false, like a pipe.</summary>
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
