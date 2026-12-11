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

    /// <summary>Decodes a file by path using the first decoder that accepts it; falls back to later decoders on format errors.</summary>
    public PcmAudio DecodeFile(string path)
    {
        AudioFormatException? last = null;
        foreach (var decoder in _decoders.Where(d => d.CanDecode(path)))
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
        Span<byte> magic = stackalloc byte[4];
        var read = stream.ReadAtLeast(magic, 4, throwOnEndOfStream: false);
        using var rest = new MemoryStream();
        rest.Write(magic[..read]);
        stream.CopyTo(rest);
        rest.Position = 0;

        IPcmDecoder decoder = magic[..read].SequenceEqual("fLaC"u8)
            ? _decoders.OfType<FlacDecoder>().FirstOrDefault() ?? new FlacDecoder()
            : magic[..read].SequenceEqual("RIFF"u8)
                ? _decoders.OfType<WavDecoder>().FirstOrDefault() ?? new WavDecoder()
                : _decoders.OfType<FfmpegPcmDecoder>().FirstOrDefault()
                    ?? throw new AudioFormatException("Unrecognized audio stream and no ffmpeg fallback configured.");
        return decoder.Decode(rest);
    }
}
