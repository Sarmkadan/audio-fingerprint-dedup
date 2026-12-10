namespace AudioFingerprintDedup;

/// <summary>
/// Decodes an audio file into mono PCM.
/// </summary>
public interface IPcmDecoder
{
    /// <summary>Returns true when the decoder can handle the given file path (by extension).</summary>
    bool CanDecode(string path);

    /// <summary>Decodes the whole stream into mono PCM at its native sample rate.</summary>
    PcmAudio Decode(Stream stream);
}

/// <summary>
/// Raised when an audio stream is malformed or uses an unsupported encoding.
/// </summary>
public sealed class AudioFormatException : Exception
{
    /// <summary>Creates a new exception.</summary>
    public AudioFormatException()
    {
    }

    /// <summary>Creates a new exception with a message.</summary>
    public AudioFormatException(string message)
        : base(message)
    {
    }

    /// <summary>Creates a new exception with a message and an inner exception.</summary>
    public AudioFormatException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
