using System.Diagnostics;
using System.Globalization;

namespace FileVersionKeeper.Core;

/// <summary>Sampling settings for both verification providers.</summary>
public sealed record VideoVerificationSettings(
    int Width = 128, int Height = 72, double RetryIntervalSeconds = 0.25,
    int RetryCount = 2, double MaximumDurationDifferenceSeconds = 1,
    double MaximumDurationDifferenceFraction = 0.02)
{
    internal void Validate()
    {
        if (Width < 8 || Height < 8 || Width > 1024 || Height > 1024 || Width % 8 != 0 || Height % 8 != 0 ||
            !double.IsFinite(RetryIntervalSeconds) || RetryIntervalSeconds <= 0 || RetryCount < 0 || RetryCount > 10 ||
            !double.IsFinite(MaximumDurationDifferenceSeconds) || MaximumDurationDifferenceSeconds < 0 ||
            !double.IsFinite(MaximumDurationDifferenceFraction) || MaximumDurationDifferenceFraction < 0)
            throw new ArgumentException("Invalid video verification settings.");
    }
}

public sealed record BinaryProcessResult(int ExitCode, byte[] StandardOutput, string StandardError);

public interface IBinaryProcessRunner
{
    Task<BinaryProcessResult> RunAsync(string executable, IReadOnlyList<string> arguments, int outputLimit,
        CancellationToken cancellationToken = default);
}

public sealed class BinaryProcessRunner : IBinaryProcessRunner
{
    public async Task<BinaryProcessResult> RunAsync(string executable, IReadOnlyList<string> arguments, int outputLimit,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(executable) || outputLimit <= 0) throw new ArgumentException("Invalid process settings.");
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start frame extractor.");
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = ReadOutputAsync(process.StandardOutput.BaseStream, outputLimit, cancellationToken);
        try
        {
            var bytes = await stdout;
            await process.WaitForExitAsync(cancellationToken);
            return new BinaryProcessResult(process.ExitCode, bytes, await stderr);
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync(CancellationToken.None);
            try { await stdout; } catch { }
            await stderr;
            throw;
        }
    }

    private static async Task<byte[]> ReadOutputAsync(Stream stream, int limit, CancellationToken token)
    {
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, token)) != 0)
        {
            if (output.Length + read > limit) throw new InvalidDataException("Frame extractor exceeded its output limit.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }
}

internal sealed class VideoFrameSampler
{
    private readonly string _ffmpeg;
    private readonly IMediaProbe _probe;
    private readonly IBinaryProcessRunner _runner;
    internal VideoVerificationSettings Settings { get; }

    internal VideoFrameSampler(string ffmpeg, string ffprobe, VideoVerificationSettings? settings,
        IMediaProbe? probe, IBinaryProcessRunner? runner)
    {
        Settings = settings ?? new();
        Settings.Validate();
        _ffmpeg = ffmpeg;
        _probe = probe ?? new FfprobeMediaProbe(ffprobe);
        _runner = runner ?? new BinaryProcessRunner();
    }

    internal async Task<(double Original, double Processed)> ProbeAsync(string original, string processed, CancellationToken token)
    {
        if (!File.Exists(original) || !File.Exists(processed)) throw new FileNotFoundException("One or both video files do not exist.");
        var source = await _probe.ProbeAsync(original, token);
        var output = await _probe.ProbeAsync(processed, token);
        var a = source.Duration.TotalSeconds;
        var b = output.Duration.TotalSeconds;
        if (!double.IsFinite(a) || !double.IsFinite(b) || a <= 0 || b <= 0 || source.Width <= 0 || source.Height <= 0 || output.Width <= 0 || output.Height <= 0)
            throw new InvalidDataException("Invalid video metadata.");
        if (Math.Abs(a - b) > Math.Min(Settings.MaximumDurationDifferenceSeconds, a * Settings.MaximumDurationDifferenceFraction))
            throw new InvalidDataException($"Video durations differ: {a:F3}s and {b:F3}s.");
        return (a, b);
    }

    internal IEnumerable<double> Timestamps(double nominal, double duration)
    {
        yield return nominal;
        for (var i = 1; i <= Settings.RetryCount; i++)
        {
            var plus = nominal + i * Settings.RetryIntervalSeconds;
            var minus = nominal - i * Settings.RetryIntervalSeconds;
            if (plus < duration) yield return plus;
            if (minus >= 0) yield return minus;
        }
    }

    internal async Task<byte[]?> ExtractAsync(string path, double seconds, CancellationToken token)
    {
        var dimensions = $"{Settings.Width}:{Settings.Height}";
        var result = await _runner.RunAsync(_ffmpeg,
            ["-v", "error", "-ss", seconds.ToString("0.#########", CultureInfo.InvariantCulture), "-i", Path.GetFullPath(path),
             "-map", "0:v:0", "-frames:v", "1", "-vf", $"scale={dimensions}:force_original_aspect_ratio=decrease,pad={dimensions}:(ow-iw)/2:(oh-ih)/2,setsar=1,format=gray",
             "-f", "rawvideo", "-pix_fmt", "gray", "pipe:1"], Settings.Width * Settings.Height, token);
        if (result.ExitCode != 0) throw new InvalidDataException($"FFmpeg failed (exit {result.ExitCode}): {result.StandardError}");
        return result.StandardOutput.Length == Settings.Width * Settings.Height ? result.StandardOutput : null;
    }

    internal static readonly (string Name, double Fraction)[] Samples = [("beginning", 0.1), ("middle", 0.5), ("end", 0.9)];
}
