namespace AudioFingerprintDedup;

/// <summary>
/// MSB-first bit reader over an in-memory FLAC byte buffer.
/// </summary>
internal sealed class FlacBitReader
{
    private readonly byte[] _data;
    private long _bitPosition;

    public FlacBitReader(byte[] data, int bytePosition)
    {
        _data = data;
        _bitPosition = (long)bytePosition * 8;
    }

    public int BytePosition => (int)(_bitPosition >> 3);

    public bool IsAtEnd => _bitPosition >= (long)_data.Length * 8;

    public bool IsByteAligned => (_bitPosition & 7) == 0;

    public uint ReadBits(int count)
    {
        if (count == 0)
        {
            return 0;
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, 32);

        if (_bitPosition + count > (long)_data.Length * 8)
        {
            throw new AudioFormatException("Unexpected end of FLAC stream.");
        }

        ulong value = 0;
        for (var i = 0; i < count; i++)
        {
            var b = _data[_bitPosition >> 3];
            var bit = (b >> (7 - (int)(_bitPosition & 7))) & 1;
            value = (value << 1) | (uint)bit;
            _bitPosition++;
        }

        return (uint)value;
    }

    public int ReadSigned(int count)
    {
        if (count == 0)
        {
            return 0;
        }

        var raw = ReadBits(count);
        var shift = 32 - count;
        return (int)(raw << shift) >> shift;
    }

    public uint ReadUnary()
    {
        uint zeros = 0;
        while (ReadBits(1) == 0)
        {
            zeros++;
        }

        return zeros;
    }

    public int ReadRice(int parameter)
    {
        var q = ReadUnary();
        var low = ReadBits(parameter);
        var value = (q << parameter) | low;
        return (int)(value >> 1) ^ -(int)(value & 1);
    }

    public ulong ReadUtf8Number()
    {
        var first = ReadBits(8);
        if ((first & 0x80) == 0)
        {
            return first;
        }

        var extra = 0;
        var mask = 0x40u;
        while ((first & mask) != 0)
        {
            extra++;
            mask >>= 1;
        }

        if (extra is 0 or > 6)
        {
            throw new AudioFormatException("Invalid UTF-8 coded frame number.");
        }

        ulong value = first & (mask - 1);
        for (var i = 0; i < extra; i++)
        {
            var next = ReadBits(8);
            if ((next & 0xC0) != 0x80)
            {
                throw new AudioFormatException("Invalid UTF-8 continuation byte.");
            }

            value = (value << 6) | (next & 0x3F);
        }

        return value;
    }

    public void AlignToByte() => _bitPosition = (_bitPosition + 7) & ~7L;

    public void SeekToByte(int position) => _bitPosition = (long)position * 8;
}
