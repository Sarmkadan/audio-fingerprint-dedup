namespace AudioFingerprintDedup;

/// <summary>Container kinds that <see cref="AudioSniffer"/> can recognise from their first bytes.</summary>
internal enum AudioKind
{
    Unknown,
    Wav,
    Flac,
}

/// <summary>
/// Classifies an audio stream by its leading bytes, independent of the file extension.
/// </summary>
internal static class AudioSniffer
{
    /// <summary>How many leading bytes of a file are needed to classify it.</summary>
    internal const int SniffBytes = 4096;

    private const int Id3HeaderBytes = 10;

    /// <summary>
    /// Returns the kind of the stream whose first bytes are <paramref name="head"/>. An ID3v2 tag at the start is skipped
    /// using its header (syncsafe size, plus a 10-byte footer when flagged). A truncated tag, or one that extends past
    /// <paramref name="head"/>, yields <see cref="AudioKind.Unknown"/>.
    /// </summary>
    public static AudioKind Sniff(ReadOnlySpan<byte> head)
    {
        while (head.Length >= Id3HeaderBytes && head[..3].SequenceEqual("ID3"u8))
        {
            var size = ((head[6] & 0x7F) << 21) | ((head[7] & 0x7F) << 14) | ((head[8] & 0x7F) << 7) | (head[9] & 0x7F);
            var footer = (head[5] & 0x10) != 0 ? Id3HeaderBytes : 0;
            var total = Id3HeaderBytes + size + footer;
            if (total >= head.Length)
            {
                return AudioKind.Unknown;
            }

            head = head[total..];
        }

        if (head.Length >= 4 && head[..4].SequenceEqual("fLaC"u8))
        {
            return AudioKind.Flac;
        }

        if (head.Length >= 12 && head[..4].SequenceEqual("RIFF"u8) && head[8..12].SequenceEqual("WAVE"u8))
        {
            return AudioKind.Wav;
        }

        return AudioKind.Unknown;
    }
}
