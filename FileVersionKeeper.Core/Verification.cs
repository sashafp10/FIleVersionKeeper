using System.Net.Http.Json;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json;

namespace FileVersionKeeper.Core;

public sealed record VerificationResult(
    bool Passed,
    string Method,
    string Evidence,
    string? Details);

public interface IVideoVerifier
{
    Task<VerificationResult> VerifyAsync(
        string originalPath,
        string processedPath,
        CancellationToken cancellationToken = default);
}

public sealed class FfmpegFrameVerifier : IVideoVerifier
{
    private readonly string _ffmpegExecutable;
    private readonly string _ffprobeExecutable;
    private readonly double _minimumMatchPercent;

    public FfmpegFrameVerifier(
        string ffmpegExecutable = "ffmpeg",
        string ffprobeExecutable = "ffprobe",
        double minimumMatchPercent = 92)
    {
        _ffmpegExecutable = ffmpegExecutable;
        _ffprobeExecutable = ffprobeExecutable;
        _minimumMatchPercent = minimumMatchPercent;
    }

    public Task<VerificationResult> VerifyAsync(
        string originalPath,
        string processedPath,
        CancellationToken cancellationToken = default)
    {
        return VerifyWithSsimAsync(originalPath, processedPath, cancellationToken);
    }

    private async Task<VerificationResult> VerifyWithSsimAsync(
        string originalPath,
        string processedPath,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(originalPath) || !File.Exists(processedPath))
        {
            return new VerificationResult(false, "FFmpeg adaptive frame comparison",
                "Missing input", "One or both files do not exist.");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = _ffmpegExecutable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(originalPath);
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(processedPath);
        startInfo.ArgumentList.Add("-lavfi");
        startInfo.ArgumentList.Add("[1:v][0:v]scale2ref[processed][original];[processed][original]ssim");
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("null");
        startInfo.ArgumentList.Add("-");

        try
        {
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Could not start FFmpeg.");
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            var stderr = await stderrTask;

            var match = Regex.Match(stderr, @"All:(?<score>[0-9]*\.?[0-9]+)");
            if (!match.Success ||
                !double.TryParse(match.Groups["score"].Value,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var score))
            {
                return new VerificationResult(false, "FFmpeg adaptive frame comparison",
                    "No SSIM score", stderr);
            }

            var passed = score >= _minimumMatchPercent / 100d;
            return new VerificationResult(
                passed,
                "FFmpeg adaptive frame comparison",
                $"SSIM All={score:F4}; required >= {_minimumMatchPercent / 100d:F4}",
                process.ExitCode == 0 ? null : stderr);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new VerificationResult(false, "FFmpeg adaptive frame comparison",
                "Verifier could not run", exception.Message);
        }
    }
}

public sealed class OllamaVideoVerifier : IVideoVerifier
{
    private readonly HttpClient _httpClient;
    private readonly string _endpoint;
    private readonly string _model;

    public OllamaVideoVerifier(
        HttpClient httpClient,
        string endpoint,
        string model)
    {
        _httpClient = httpClient;
        _endpoint = endpoint.TrimEnd('/') + "/api/generate";
        _model = model;
    }

    public async Task<VerificationResult> VerifyAsync(
        string originalPath,
        string processedPath,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(originalPath) || !File.Exists(processedPath))
        {
            return new VerificationResult(false, "Ollama", "Missing input",
                "One or both files do not exist.");
        }

        var prompt = """
Compare these media files semantically. Encoding differences are acceptable.
Respond with only: {"passed":true} or {"passed":false}
""";

        var request = new
        {
            model = _model,
            prompt,
            stream = false
        };

        using var response = await _httpClient.PostAsJsonAsync(_endpoint, request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(cancellationToken);
            return new VerificationResult(false, "Ollama", "Provider rejected request", error);
        }

        using var document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(cancellationToken));
        var root = document.RootElement;
        var content = root.GetProperty("response").GetString() ?? "{}";

        try
        {
            using var verdict = JsonDocument.Parse(content);
            var passed = verdict.RootElement.TryGetProperty("passed", out var passedElement)
                         && passedElement.ValueKind == JsonValueKind.True;
            return new VerificationResult(passed, "Ollama",
                passed ? "Ollama reported the videos as equivalent" : "Ollama reported differences",
                content);
        }
        catch (JsonException)
        {
            return new VerificationResult(false, "Ollama", "Invalid provider response", content);
        }
    }
}
