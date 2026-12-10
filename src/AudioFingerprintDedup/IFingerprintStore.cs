namespace AudioFingerprintDedup;

/// <summary>
/// Metadata about an indexed file.
/// </summary>
/// <param name="Id">Store-assigned identifier.</param>
/// <param name="Path">Full path of the file.</param>
/// <param name="Size">File size in bytes at indexing time.</param>
/// <param name="ModifiedTicks">Last write time (UTC ticks) at indexing time.</param>
/// <param name="ContentHash">SHA-256 of the file content (hex).</param>
/// <param name="DurationSeconds">Decoded audio duration.</param>
/// <param name="FrameCount">Number of fingerprint frames.</param>
public sealed record FileRecord(
    long Id,
    string Path,
    long Size,
    long ModifiedTicks,
    string ContentHash,
    double DurationSeconds,
    int FrameCount);

/// <summary>
/// A single inverted-index hit: the query hash at <paramref name="QueryOffset"/> occurs in file
/// <paramref name="FileId"/> at <paramref name="StoredOffset"/>.
/// </summary>
public readonly record struct HashHit(long FileId, int StoredOffset, int QueryOffset);

/// <summary>
/// Persistent store of fingerprints with an inverted hash index.
/// </summary>
public interface IFingerprintStore
{
    /// <summary>Returns the record for a path, or null when it is not indexed.</summary>
    FileRecord? GetFile(string path);

    /// <summary>Returns the record with the given id, or null.</summary>
    FileRecord? GetFile(long id);

    /// <summary>Lists all indexed files ordered by path.</summary>
    IReadOnlyList<FileRecord> ListFiles();

    /// <summary>Inserts or replaces the file at <c>record.Path</c> together with its fingerprint. The id in <paramref name="record"/> is ignored.</summary>
    /// <returns>The id of the stored file.</returns>
    long Upsert(FileRecord record, Fingerprint fingerprint);

    /// <summary>Updates size and modification time without touching the fingerprint (content unchanged).</summary>
    void UpdateFileStat(long id, long size, long modifiedTicks);

    /// <summary>Removes a file and its index entries. Returns false when it was not indexed.</summary>
    bool Remove(string path);

    /// <summary>Loads the stored fingerprint of a file, or null.</summary>
    Fingerprint? GetFingerprint(long fileId);

    /// <summary>Finds every indexed frame whose lookup key (see <see cref="Fingerprint.LookupKey"/>) equals that of a non-silent hash in <paramref name="hashes"/>.</summary>
    IReadOnlyList<HashHit> Lookup(IReadOnlyList<uint> hashes);
}
