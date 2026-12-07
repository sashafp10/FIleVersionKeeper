using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace FileVersionKeeper.Core;

public sealed record ProcessExecutionResult(int ExitCode, string StandardOutput, string StandardError);

public interface IProcessRunner
{
    Task<ProcessExecutionResult> RunAsync(string executable, IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default);
}

public sealed class ProcessRunner : IProcessRunner
{
    public async Task<ProcessExecutionResult> RunAsync(string executable, IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(executable))
            throw new ArgumentException("An executable is required.", nameof(executable));

        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start '{executable}'.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(stdout, stderr);
            throw;
        }

        return new ProcessExecutionResult(process.ExitCode, await stdout, await stderr);
    }
}

public sealed record VideoInfo(TimeSpan Duration, int Width, int Height);
public enum ResolutionChange { Unchanged, Downscale, Upscale }
public sealed record ResolutionAssessment(int Width, int Height, ResolutionChange Change);

public interface IMediaProbe
{
    Task<VideoInfo> ProbeAsync(string path, CancellationToken cancellationToken = default);
}

public sealed class FfprobeMediaProbe : IMediaProbe
{
    private readonly string _executable;
    private readonly IProcessRunner _runner;

    public FfprobeMediaProbe(string executable = "ffprobe", IProcessRunner? runner = null)
    {
        _executable = executable;
        _runner = runner ?? new ProcessRunner();
    }

    public async Task<VideoInfo> ProbeAsync(string path, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Media file does not exist.", path);
        var result = await _runner.RunAsync(_executable,
            ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height,sample_aspect_ratio:stream_tags=rotate:stream_side_data=rotation:format=duration", "-of", "json", "-i", Path.GetFullPath(path)], cancellationToken);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"FFprobe failed (exit {result.ExitCode}). stdout: {result.StandardOutput} stderr: {result.StandardError}");
        try
        {
            using var json = JsonDocument.Parse(result.StandardOutput);
            var stream = json.RootElement.GetProperty("streams")[0];
            var width = stream.GetProperty("width").GetInt32();
            var height = stream.GetProperty("height").GetInt32();
            if (stream.TryGetProperty("sample_aspect_ratio", out var sar) && sar.ValueKind == JsonValueKind.String && sar.GetString() is not ("1:1" or "N/A"))
                throw new FormatException("Non-square pixel aspect ratios are not supported.");
            if ((stream.TryGetProperty("tags", out var tags) && tags.TryGetProperty("rotate", out var tagRotation) && tagRotation.ToString() != "0") ||
                (stream.TryGetProperty("side_data_list", out var sideData) && sideData.EnumerateArray().Any(item => item.TryGetProperty("rotation", out var rotation) && rotation.ToString() != "0")))
                throw new FormatException("Rotated video metadata is not supported.");
            var durationValue = json.RootElement.GetProperty("format").GetProperty("duration");
            var durationText = durationValue.ValueKind == JsonValueKind.String ? durationValue.GetString() : durationValue.GetRawText();
            if (width <= 0 || height <= 0 || !double.TryParse(durationText, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) || !double.IsFinite(seconds) || seconds <= 0 || seconds > TimeSpan.MaxValue.TotalSeconds)
                throw new FormatException("Invalid video dimensions or duration.");
            return new VideoInfo(TimeSpan.FromSeconds(seconds), width, height);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException or FormatException or OverflowException)
        {
            throw new InvalidDataException($"FFprobe returned invalid or unsupported video metadata ({ex.Message}). stdout: {result.StandardOutput} stderr: {result.StandardError}", ex);
        }
    }
}

public static class VideoResolution
{
    // 2K is a 2048x1080 bounding box; 4K is 3840x2160. Aspect ratio is preserved.
    public static ResolutionAssessment Assess(VideoInfo source, string resolution)
    {
        if (source.Width <= 0 || source.Height <= 0) throw new ArgumentException("Source dimensions must be positive.", nameof(source));
        var value = resolution.Trim();
        double factor;
        if (value.Equals("2K", StringComparison.OrdinalIgnoreCase) || value.Equals("4K", StringComparison.OrdinalIgnoreCase))
        {
            var is2K = value.Equals("2K", StringComparison.OrdinalIgnoreCase);
            var boxWidth = is2K ? 2048 : 3840;
            var boxHeight = is2K ? 1080 : 2160;
            if (source.Height > source.Width) (boxWidth, boxHeight) = (boxHeight, boxWidth);
            factor = Math.Min((double)boxWidth / source.Width, (double)boxHeight / source.Height);
        }
        else if (value.EndsWith('%') && double.TryParse(value[..^1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var percentage) && percentage > 0 && percentage <= 400)
            factor = percentage / 100;
        else if (value.Equals("Same as original", StringComparison.OrdinalIgnoreCase))
            return new ResolutionAssessment(source.Width, source.Height, ResolutionChange.Unchanged);
        else
            throw new ArgumentException("Resolution must be 'Same as original', 2K, 4K, or a percentage from 0 to 400.", nameof(resolution));

        if (source.Width * factor > int.MaxValue - 1 || source.Height * factor > int.MaxValue - 1)
            throw new ArgumentException("Requested dimensions are too large.", nameof(resolution));
        var width = Math.Max(2, (int)Math.Floor(source.Width * factor / 2) * 2);
        var height = Math.Max(2, (int)Math.Floor(source.Height * factor / 2) * 2);
        var change = width > source.Width || height > source.Height ? ResolutionChange.Upscale
            : width < source.Width || height < source.Height ? ResolutionChange.Downscale : ResolutionChange.Unchanged;
        return new ResolutionAssessment(width, height, change);
    }
}
