namespace AudioFingerprintDedup;

/// <summary>
/// Picks the first decoder that accepts a file. Managed WAV and FLAC readers come first, ffmpeg is an optional fallback.
/// </summary>
public sealed class AudioDecoder : IPcmDecoder
{
    private readonly IReadOnlyList<IPcmDecoder> _decoders;

    /// <summary>Creates a composite decoder over the given decoders, tried in order.</summary>
    public AudioDecoder(IEnumerable<IPcmDecoder> decoders)
    {
        ArgumentNullException.ThrowIfNull(decoders);
        _decoders = decoders.ToArray();
    }

    /// <summary>Creates the default decoder chain, optionally with an ffmpeg fallback.</summary>
    public static AudioDecoder CreateDefault(FfmpegPcmDecoder? ffmpeg = null)
    {
        var list = new List<IPcmDecoder> { new WavDecoder(), new FlacDecoder() };
        if (ffmpeg is not null)
        {
            list.Add(ffmpeg);
        }

        return new AudioDecoder(list);
    }

    /// <inheritdoc />
    public bool CanDecode(string path) => _decoders.Any(d => d.CanDecode(path));

    /// <summary>
    /// Decodes a file by path. A WAV or FLAC signature in the first bytes is tried first, whatever the extension, using
    /// the matching registered decoder; then the decoders that accept the extension run in order. Format errors move on to the next decoder.
    /// </summary>
    public PcmAudio DecodeFile(string path)
    {
        var contentDecoder = RegisteredDecoderFor(SniffFile(path));
        var ordered = new List<IPcmDecoder>();
        if (contentDecoder is not null)
        {
            ordered.Add(contentDecoder);
        }

        ordered.AddRange(_decoders.Where(d => d.CanDecode(path) && !ReferenceEquals(d, contentDecoder)));

        AudioFormatException? last = null;
        foreach (var decoder in ordered)
        {
            try
            {
                if (decoder is FfmpegPcmDecoder ffmpeg)
                {
                    return ffmpeg.DecodeFile(path);
                }

                using var stream = File.OpenRead(path);
                return decoder.Decode(stream);
            }
            catch (AudioFormatException ex)
            {
                last = ex;
            }
        }

        throw last ?? new AudioFormatException($"No decoder accepts '{path}'.");
    }

    /// <inheritdoc />
    public PcmAudio Decode(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var rest = new MemoryStream();
        stream.CopyTo(rest);
        rest.Position = 0;

        var head = rest.GetBuffer().AsSpan(0, (int)Math.Min(rest.Length, AudioSniffer.SniffBytes));
        IPcmDecoder decoder = AudioSniffer.Sniff(head) switch
        {
            AudioKind.Flac => _decoders.OfType<FlacDecoder>().FirstOrDefault() ?? new FlacDecoder(),
            AudioKind.Wav => _decoders.OfType<WavDecoder>().FirstOrDefault() ?? new WavDecoder(),
            _ => _decoders.OfType<FfmpegPcmDecoder>().FirstOrDefault()
                ?? throw new AudioFormatException("Unrecognized audio stream and no ffmpeg fallback configured."),
        };
        return decoder.Decode(rest);
    }

    /// <summary>Reads the head of a file and classifies it. I/O errors yield Unknown so the extension path reports them as before.</summary>
    private static AudioKind SniffFile(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> head = stackalloc byte[AudioSniffer.SniffBytes];
            var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            return AudioSniffer.Sniff(head[..read]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return AudioKind.Unknown;
        }
    }

    /// <summary>Returns the registered managed decoder for a sniffed kind; null when the kind is unknown or no such decoder was supplied.</summary>
    private IPcmDecoder? RegisteredDecoderFor(AudioKind kind) => kind switch
    {
        AudioKind.Wav => _decoders.OfType<WavDecoder>().FirstOrDefault(),
        AudioKind.Flac => _decoders.OfType<FlacDecoder>().FirstOrDefault(),
        _ => null,
    };
}
