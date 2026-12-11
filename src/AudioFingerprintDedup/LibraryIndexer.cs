using System.Security.Cryptography;

namespace AudioFingerprintDedup;

/// <summary>
/// Outcome counters of an indexing run.
/// </summary>
public sealed record IndexSummary(int Added, int Updated, int Unchanged, int Removed, IReadOnlyList<string> Failed)
{
    /// <summary>Gets the number of files that were decoded and fingerprinted.</summary>
    public int Fingerprinted => Added + Updated;
}

/// <summary>
/// Walks a directory and keeps the store in sync. Files whose size and modification time are unchanged are
/// skipped; files whose stat changed but whose SHA-256 is the same only get their stat refreshed.
/// </summary>
public sealed class LibraryIndexer
{
    private readonly IFingerprintStore _store;
    private readonly AudioDecoder _decoder;
    private readonly IFingerprinter _fingerprinter;

    /// <summary>Creates an indexer.</summary>
    public LibraryIndexer(IFingerprintStore store, AudioDecoder decoder, IFingerprinter fingerprinter)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(decoder);
        ArgumentNullException.ThrowIfNull(fingerprinter);
        _store = store;
        _decoder = decoder;
        _fingerprinter = fingerprinter;
    }

    /// <summary>Indexes all supported files under <paramref name="directory"/> recursively.</summary>
    /// <param name="directory">Root directory.</param>
    /// <param name="progress">Optional per-file progress callback.</param>
    /// <param name="removeMissing">Drop index entries under the root whose files no longer exist.</param>
    public IndexSummary Index(string directory, IProgress<string>? progress = null, bool removeMissing = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var root = Path.GetFullPath(directory);
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException($"Directory not found: {root}");
        }

        int added = 0, updated = 0, unchanged = 0, removed = 0;
        var failed = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };

        foreach (var path in Directory.EnumerateFiles(root, "*", options).Order(StringComparer.Ordinal))
        {
            if (!_decoder.CanDecode(path))
            {
                continue;
            }

            seen.Add(path);
            progress?.Report(path);
            try
            {
                switch (IndexFileCore(path, failed))
                {
                    case IndexOutcome.Added:
                        added++;
                        break;
                    case IndexOutcome.Updated:
                        updated++;
                        break;
                    default:
                        unchanged++;
                        break;
                }
            }
            catch (Exception ex) when (!IsFatal(ex))
            {
                failed.Add(ex is AudioFormatException or IOException or UnauthorizedAccessException
                    ? $"{path}: {ex.Message}"
                    : $"{path}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (removeMissing)
        {
            var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            foreach (var record in _store.ListFiles())
            {
                if (record.Path.StartsWith(prefix, StringComparison.Ordinal) && !seen.Contains(record.Path) && !File.Exists(record.Path))
                {
                    _store.Remove(record.Path);
                    removed++;
                }
            }
        }

        return new IndexSummary(added, updated, unchanged, removed, failed);
    }

    /// <summary>Indexes a single file, reusing the stored fingerprint when the file is unchanged.</summary>
    public IndexOutcome IndexFile(string path) => IndexFileCore(path, null);

    /// <summary>Exceptions that must abort the run instead of being recorded as a per-file failure.</summary>
    private static bool IsFatal(Exception ex) => ex is OutOfMemoryException or OperationCanceledException;

    /// <param name="failed">When not null, decoder warnings for a freshly decoded file are appended here as "path: warning".</param>
    private IndexOutcome IndexFileCore(string path, List<string>? failed)
    {
        var full = Path.GetFullPath(path);
        var info = new FileInfo(full);
        var existing = _store.GetFile(full);
        var mtime = info.LastWriteTimeUtc.Ticks;
        if (existing is not null && existing.Size == info.Length && existing.ModifiedTicks == mtime)
        {
            return IndexOutcome.Unchanged;
        }

        var contentHash = ComputeContentHash(full);
        if (existing is not null && existing.ContentHash == contentHash)
        {
            _store.UpdateFileStat(existing.Id, info.Length, mtime);
            return IndexOutcome.Unchanged;
        }

        var audio = _decoder.DecodeFile(full);
        failed?.AddRange(audio.Warnings.Select(w => $"{full}: {w}"));
        var fingerprint = _fingerprinter.Compute(audio);
        _store.Upsert(
            new FileRecord(0, full, info.Length, mtime, contentHash, fingerprint.DurationSeconds, fingerprint.Hashes.Length),
            fingerprint);
        return existing is null ? IndexOutcome.Added : IndexOutcome.Updated;
    }

    /// <summary>Computes the hex SHA-256 of a file.</summary>
    public static string ComputeContentHash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
}

/// <summary>
/// What happened to a single file during indexing.
/// </summary>
public enum IndexOutcome
{
    /// <summary>The file was already indexed with identical content.</summary>
    Unchanged,

    /// <summary>The file was new and has been fingerprinted.</summary>
    Added,

    /// <summary>The file content changed and has been re-fingerprinted.</summary>
    Updated,
}
