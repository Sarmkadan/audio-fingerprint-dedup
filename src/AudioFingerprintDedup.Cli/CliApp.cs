using System.Globalization;
using System.Text;

namespace AudioFingerprintDedup.Cli;

/// <summary>
/// Command line front end: <c>index</c>, <c>find-dupes</c> and <c>match</c>.
/// </summary>
public static class CliApp
{
    /// <summary>Default database file name used when neither --db nor AFDEDUP_DB is given.</summary>
    public const string DefaultDatabase = "afdedup.db";

    private const string Usage =
        """
        afdedup - offline acoustic duplicate finder

        Usage:
          afdedup index <dir> [--db <file>] [--ffmpeg [path]] [--keep-missing]
          afdedup find-dupes [--db <file>] [--threshold 0.8] [--format json|csv] [--output <file>]
          afdedup match <file> [--db <file>] [--threshold 0.5] [--ffmpeg [path]]

        The database defaults to $AFDEDUP_DB or ./afdedup.db. Nothing is ever deleted; reports only.
        Put -- before paths that start with a dash, e.g. afdedup match -- --take2.wav.
        """;

    /// <summary>Runs the CLI and returns the process exit code.</summary>
    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            stdout.WriteLine(Usage);
            return args.Length == 0 ? 2 : 0;
        }

        try
        {
            var parsed = ParsedArgs.Parse(args.Skip(1));
            return args[0] switch
            {
                "index" => RunIndex(parsed, stdout, stderr),
                "find-dupes" => RunFindDupes(parsed, stdout),
                "match" => RunMatch(parsed, stdout),
                _ => Fail(stderr, $"Unknown command '{args[0]}'.\n\n{Usage}"),
            };
        }
        catch (ArgumentException ex)
        {
            return Fail(stderr, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or AudioFormatException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Fail(stderr, ex.Message);
        }
    }

    private static int RunIndex(ParsedArgs args, TextWriter stdout, TextWriter stderr)
    {
        var dir = args.Positional.Count == 1 ? args.Positional[0] : throw new ArgumentException("index expects exactly one directory.");
        using var store = OpenStore(args, mustExist: false);
        var indexer = new LibraryIndexer(store, CreateDecoder(args), new ChromaFingerprinter());
        var summary = indexer.Index(dir, removeMissing: !args.Flags.Contains("keep-missing"));
        stdout.WriteLine(
            $"indexed: added {summary.Added}, updated {summary.Updated}, unchanged {summary.Unchanged}, removed {summary.Removed}, failed {summary.Failed.Count}");
        foreach (var failure in summary.Failed)
        {
            stderr.WriteLine($"warning: {failure}");
        }

        return 0;
    }

    private static int RunFindDupes(ParsedArgs args, TextWriter stdout)
    {
        if (args.Positional.Count > 0)
        {
            throw new ArgumentException("find-dupes takes no positional arguments.");
        }

        var threshold = args.GetDouble("threshold", 0.8);
        var format = args.Options.GetValueOrDefault("format", "json");
        if (format is not ("json" or "csv"))
        {
            throw new ArgumentException("--format must be json or csv.");
        }

        var dbPath = Path.GetFullPath(ResolveDatabasePath(args));
        using var store = OpenStore(args, mustExist: true);
        var report = DuplicateReport.Build(store, new Matcher(store), threshold);
        var text = format == "json" ? report.ToJson() + "\n" : report.ToCsv();
        if (args.Options.TryGetValue("output", out var output))
        {
            WriteReport(output, dbPath, text);
            stdout.WriteLine($"wrote {report.Pairs.Count} pairs in {report.Groups.Count} groups to {output}");
        }
        else
        {
            stdout.Write(text);
        }

        return 0;
    }

    private static int RunMatch(ParsedArgs args, TextWriter stdout)
    {
        var file = args.Positional.Count == 1 ? args.Positional[0] : throw new ArgumentException("match expects exactly one file.");
        var threshold = args.GetDouble("threshold", 0.5);
        using var store = OpenStore(args, mustExist: true);
        var audio = CreateDecoder(args).DecodeFile(file);
        var fingerprint = new ChromaFingerprinter().Compute(audio);
        var self = store.GetFile(Path.GetFullPath(file));
        var matches = new Matcher(store).Match(fingerprint, threshold, self?.Id);
        if (matches.Count == 0)
        {
            stdout.WriteLine("no matches");
            return 1;
        }

        foreach (var m in matches)
        {
            stdout.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{m.Confidence:0.000}\t{m.OffsetSeconds:+0.00;-0.00;0.00}s\t{m.File.Path}"));
        }

        return 0;
    }

    private static SqliteFingerprintStore OpenStore(ParsedArgs args, bool mustExist)
    {
        var path = ResolveDatabasePath(args);
        return mustExist
            ? SqliteFingerprintStore.OpenExistingFile(path)
            : SqliteFingerprintStore.OpenFile(path);
    }

    private static string ResolveDatabasePath(ParsedArgs args)
    {
        var env = Environment.GetEnvironmentVariable("AFDEDUP_DB");
        return args.Options.GetValueOrDefault("db")
            ?? (string.IsNullOrWhiteSpace(env) ? null : env)
            ?? DefaultDatabase;
    }

    /// <summary>
    /// Writes <paramref name="text"/> to <paramref name="output"/> as UTF-8 without a BOM, replacing any existing file atomically.
    /// The text goes to a temporary sibling first, so a failed or interrupted write never leaves a partial report behind.
    /// </summary>
    /// <param name="output">Target file path. Its parent directory must already exist.</param>
    /// <param name="dbPath">Full path of the fingerprint database that is open; <paramref name="output"/> must not be it.</param>
    /// <param name="text">Report content to write.</param>
    /// <exception cref="ArgumentException"><paramref name="output"/> is the database, one of its SQLite side files, or an existing directory.</exception>
    /// <exception cref="DirectoryNotFoundException">The parent directory of <paramref name="output"/> does not exist.</exception>
    internal static void WriteReport(string output, string dbPath, string text)
    {
        var target = Path.GetFullPath(output);
        var db = Path.GetFullPath(dbPath);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var dbFile in new[] { db, db + "-wal", db + "-shm", db + "-journal" })
        {
            if (string.Equals(target, dbFile, comparison))
            {
                throw new ArgumentException("--output must not be the fingerprint database itself.");
            }
        }

        if (Directory.Exists(target))
        {
            throw new ArgumentException($"--output is a directory: {target}");
        }

        var parent = Path.GetDirectoryName(target)!;
        if (!Directory.Exists(parent))
        {
            throw new DirectoryNotFoundException($"Directory for --output does not exist: {parent}");
        }

        var temp = target + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.Write(text);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private static AudioDecoder CreateDecoder(ParsedArgs args)
    {
        if (!args.Flags.Contains("ffmpeg") && !args.Options.ContainsKey("ffmpeg"))
        {
            return AudioDecoder.CreateDefault();
        }

        var ffmpeg = new FfmpegPcmDecoder(args.Options.GetValueOrDefault("ffmpeg", "ffmpeg"));
        if (!ffmpeg.IsAvailable())
        {
            throw new InvalidOperationException("ffmpeg was requested but could not be started.");
        }

        return AudioDecoder.CreateDefault(ffmpeg);
    }

    private static int Fail(TextWriter stderr, string message)
    {
        stderr.WriteLine($"error: {message}");
        return 2;
    }

    internal sealed class ParsedArgs
    {
        private static readonly HashSet<string> _valued = ["db", "threshold", "format", "output", "ffmpeg"];
        private static readonly HashSet<string> _flags = ["keep-missing", "ffmpeg"];

        public List<string> Positional { get; } = [];

        public Dictionary<string, string> Options { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Flags { get; } = new(StringComparer.Ordinal);

        public static ParsedArgs Parse(IEnumerable<string> args)
        {
            var result = new ParsedArgs();
            var list = args.ToList();
            var endOfOptions = false;
            for (var i = 0; i < list.Count; i++)
            {
                var a = list[i];
                if (endOfOptions || a == "-")
                {
                    result.Positional.Add(a);
                    continue;
                }

                if (a == "--")
                {
                    endOfOptions = true;
                    continue;
                }

                if (!a.StartsWith('-'))
                {
                    result.Positional.Add(a);
                    continue;
                }

                if (!a.StartsWith("--", StringComparison.Ordinal))
                {
                    throw new ArgumentException($"Unknown option '{a}'. Run 'afdedup --help' for usage.");
                }

                var name = a[2..];
                string? inline = null;
                var eq = name.IndexOf('=', StringComparison.Ordinal);
                if (eq >= 0)
                {
                    inline = name[(eq + 1)..];
                    name = name[..eq];
                }

                if (!_valued.Contains(name) && !_flags.Contains(name))
                {
                    throw new ArgumentException($"Unknown option '--{name}'.");
                }

                if (inline is not null)
                {
                    if (!_valued.Contains(name))
                    {
                        throw new ArgumentException($"Option '--{name}' does not take a value.");
                    }

                    result.Options[name] = RequireNonEmpty(name, inline);
                }
                else if (_valued.Contains(name) && i + 1 < list.Count && CanTakeValue(name, list[i + 1]))
                {
                    result.Options[name] = RequireNonEmpty(name, list[++i]);
                }
                else if (_flags.Contains(name))
                {
                    result.Flags.Add(name);
                }
                else
                {
                    throw new ArgumentException($"Option '--{name}' requires a value.");
                }
            }

            return result;
        }

        public double GetDouble(string name, double fallback)
        {
            if (!Options.TryGetValue(name, out var raw))
            {
                return fallback;
            }

            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value) || value < 0 || value > 1)
            {
                throw new ArgumentException($"--{name} must be a number between 0 and 1 (got '{raw}').");
            }

            return value;
        }

        private static bool CanTakeValue(string name, string next)
        {
            if (next.StartsWith("--", StringComparison.Ordinal))
            {
                return false;
            }

            // --ffmpeg is also a switch, so only an executable-looking token that is not a directory is its value.
            return !_flags.Contains(name) || (LooksLikeExecutable(next) && !Directory.Exists(next));
        }

        private static string RequireNonEmpty(string name, string value) =>
            value.Length > 0 ? value : throw new ArgumentException($"Option '--{name}' requires a non-empty value.");

        private static bool LooksLikeExecutable(string value) =>
            Path.GetFileNameWithoutExtension(value).Contains("ffmpeg", StringComparison.OrdinalIgnoreCase);
    }
}
