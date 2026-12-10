namespace AudioFingerprintDedup;

/// <summary>
/// A sequence of 32-bit sub-fingerprints, one per analysis frame. A value of 0 marks a silent frame.
/// </summary>
/// <param name="Hashes">Per-frame hashes.</param>
/// <param name="FrameSeconds">Time between consecutive frames in seconds.</param>
/// <param name="DurationSeconds">Duration of the analysed audio.</param>
public sealed record Fingerprint(uint[] Hashes, double FrameSeconds, double DurationSeconds)
{
    /// <summary>Gets the number of non-silent frames.</summary>
    public int AudibleFrames => Hashes.Count(h => h != 0);

    /// <summary>
    /// Bits of a frame hash used for inverted-index lookup: the 24 chroma bits. The 8 band-energy bits are
    /// sensitive to broadband noise, so they only take part in verification, not in candidate retrieval.
    /// </summary>
    public const uint LookupKeyMask = 0x00FF_FFFF;

    /// <summary>Returns the inverted-index key of a frame hash.</summary>
    public static uint LookupKey(uint hash) => hash & LookupKeyMask;
}

/// <summary>
/// Computes acoustic fingerprints from PCM audio.
/// </summary>
public interface IFingerprinter
{
    /// <summary>Computes the fingerprint of the given audio, resampling it as needed.</summary>
    Fingerprint Compute(PcmAudio audio);
}
