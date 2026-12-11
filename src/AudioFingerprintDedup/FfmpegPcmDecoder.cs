using System.Diagnostics;

namespace AudioFingerprintDedup;

/// <summary>
/// Optional decoder that pipes any format ffmpeg understands into 32-bit float mono PCM.
/// </summary>
public sealed class FfmpegPcmDecoder : IPcmDecoder
{
    private static readonly string[] _extensions =
    [
        ".mp3", ".m4a", ".aac", ".ogg", ".opus", ".wma", ".aiff", ".aif", ".mp4", ".webm", ".mka", ".wav", ".flac",
    ];

    private readonly string _executable;
    private readonly int _sampleRate;

    /// <summary>Creates a decoder that runs the given ffmpeg executable.</summary>
    /// <param name="executable">Path or name of the ffmpeg binary.</param>
    /// <param name="sampleRate">Output sample rate requested from ffmpeg.</param>
    public FfmpegPcmDecoder(string executable = "ffmpeg", int sampleRate = ChromaFingerprinter.TargetSampleRate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, 1000);
        _executable = executable;
        _sampleRate = sampleRate;
    }

    /// <summary>Gets the file extensions this decoder accepts.</summary>
    public static IReadOnlyList<string> Extensions => _extensions;

    /// <inheritdoc />
    public bool CanDecode(string path) =>
        _extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>Returns true when the ffmpeg executable can be started.</summary>
    public bool IsAvailable()
    {
        try
        {
            using var process = Start(["-hide_banner", "-version"]);
            process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public PcmAudio Decode(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return Run(OutputArguments("-hide_banner", "-loglevel", "error", "-i", "pipe:0"), stream);
    }

    /// <summary>
    /// Decodes a file by passing its path to ffmpeg instead of piping it through stdin, so containers that need
    /// seeking (MP4/M4A/MOV with the moov atom at the end, some WMA and Matroska files) can be read.
    /// </summary>
    /// <param name="path">Path to the audio file; made absolute before ffmpeg is started.</param>
    /// <exception cref="AudioFormatException">ffmpeg failed, timed out, or produced more than 2 GB of PCM.</exception>
    public PcmAudio DecodeFile(string path)
    {
        var fullPath = Path.GetFullPath(path);
        return Run(OutputArguments("-hide_banner", "-loglevel", "error", "-nostdin", "-i", fullPath), input: null);
    }

    /// <summary>Maximum time ffmpeg may run before it is killed. Infinite by default, so a hung ffmpeg blocks until it exits.</summary>
    public TimeSpan Timeout { get; init; } = System.Threading.Timeout.InfiniteTimeSpan;

    private const int MaxErrorChars = 4096;

    private string[] OutputArguments(params string[] head) =>
    [
        .. head,
        "-f", "f32le", "-ac", "1", "-ar", _sampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture), "pipe:1",
    ];

    private PcmAudio Run(string[] arguments, Stream? input)
    {
        using var process = Start(arguments);
        try
        {
            Task feed = Task.CompletedTask;
            if (input is null)
            {
                process.StandardInput.Close();
            }
            else
            {
                feed = Task.Run(() => FeedStdin(input, process));
            }

            var copy = Task.Run(() => ReadAll(process.StandardOutput.BaseStream));
            var errors = process.StandardError.ReadToEndAsync();

            var all = Task.WhenAll(feed, copy, errors);
            if (!ReferenceEquals(Task.WhenAny(all, Task.Delay(Timeout)).GetAwaiter().GetResult(), all))
            {
                throw new AudioFormatException($"ffmpeg timed out after {Timeout.TotalSeconds:0} s");
            }

            all.GetAwaiter().GetResult();
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                var text = errors.Result.Trim();
                if (text.Length > MaxErrorChars)
                {
                    text = text[..MaxErrorChars];
                }

                throw new AudioFormatException($"ffmpeg failed: {text}");
            }

            using var pcm = copy.Result;
            var bytes = pcm.GetBuffer().AsSpan(0, (int)pcm.Length);
            var samples = new float[bytes.Length / 4];
            for (var i = 0; i < samples.Length; i++)
            {
                samples[i] = System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(bytes[(i * 4)..]);
            }

            return new PcmAudio(samples, _sampleRate, 1);
        }
        catch (Exception)
        {
            KillTree(process);
            throw;
        }
    }

    private static void FeedStdin(Stream input, Process process)
    {
        try
        {
            input.CopyTo(process.StandardInput.BaseStream);
        }
        catch (IOException)
        {
            // ffmpeg may close stdin early once it has enough data.
        }
        finally
        {
            process.StandardInput.Close();
        }
    }

    private static MemoryStream ReadAll(Stream source)
    {
        var destination = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (destination.Length + read > Array.MaxLength)
            {
                throw new AudioFormatException("ffmpeg output exceeds 2 GB.");
            }

            destination.Write(buffer, 0, read);
        }

        return destination;
    }

    private static void KillTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // The process exited between the check and the kill.
        }
    }

    private Process Start(IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo(_executable)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        return Process.Start(info) ?? throw new InvalidOperationException("Could not start ffmpeg.");
    }
}
