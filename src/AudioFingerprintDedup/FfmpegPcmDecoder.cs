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
        using var process = Start(
        [
            "-hide_banner", "-loglevel", "error", "-i", "pipe:0",
            "-f", "f32le", "-ac", "1", "-ar", _sampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture), "pipe:1",
        ]);

        var feed = Task.Run(() =>
        {
            try
            {
                stream.CopyTo(process.StandardInput.BaseStream);
            }
            catch (IOException)
            {
                // ffmpeg may close stdin early once it has enough data.
            }
            finally
            {
                process.StandardInput.Close();
            }
        });
        var errors = process.StandardError.ReadToEndAsync();

        using var pcm = new MemoryStream();
        process.StandardOutput.BaseStream.CopyTo(pcm);
        feed.GetAwaiter().GetResult();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new AudioFormatException($"ffmpeg failed: {errors.GetAwaiter().GetResult().Trim()}");
        }

        var bytes = pcm.GetBuffer().AsSpan(0, (int)pcm.Length);
        var samples = new float[bytes.Length / 4];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(bytes[(i * 4)..]);
        }

        return new PcmAudio(samples, _sampleRate, 1);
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
