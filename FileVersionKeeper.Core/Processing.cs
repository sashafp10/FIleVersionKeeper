using System.Diagnostics;

namespace FileVersionKeeper.Core;

public sealed record ProcessingRequest(
    string InputPath,
    string OutputPath,
    string? Resolution,
    string? Codec,
    string? Container,
    bool HardwareAcceleration);

public sealed record ProcessingResult(
    bool Success,
    string OutputPath,
    string Log,
    int ExitCode);

public interface IVideoProcessor
{
    string Name { get; }
    Task<ProcessingResult> ProcessAsync(
        ProcessingRequest request,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default);
}

public sealed class ExternalVideoProcessor : IVideoProcessor
{
    private readonly string _executable;
    private readonly Func<ProcessingRequest, IReadOnlyList<string>> _arguments;

    public ExternalVideoProcessor(
        string name,
        string executable,
        Func<ProcessingRequest, IReadOnlyList<string>> arguments)
    {
        Name = name;
        _executable = executable;
        _arguments = arguments;
    }

    public string Name { get; }

    public async Task<ProcessingResult> ProcessAsync(
        ProcessingRequest request,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _executable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var argument in _arguments(request))
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start processor '{Name}'.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        var log = string.Join(Environment.NewLine, new[] { stdout, stderr }.Where(x => !string.IsNullOrWhiteSpace(x)));
        progress?.Report(log);

        return new ProcessingResult(
            process.ExitCode == 0 && File.Exists(request.OutputPath),
            request.OutputPath,
            log,
            process.ExitCode);
    }

    public static ExternalVideoProcessor HandBrakeCli(string executable = "HandBrakeCLI") =>
        new("HandBrakeCLI", executable, request =>
        {
            var arguments = new List<string>
            {
                "--input", request.InputPath,
                "--output", request.OutputPath
            };

            if (!string.IsNullOrWhiteSpace(request.Resolution))
                arguments.AddRange(["--width", request.Resolution]);
            if (!string.IsNullOrWhiteSpace(request.Codec))
                arguments.AddRange(["--encoder", request.Codec]);
            if (request.HardwareAcceleration)
                arguments.AddRange(["--encoder", "vce_h264"]);

            return arguments;
        });

    public static ExternalVideoProcessor Ffmpeg(string executable = "ffmpeg") =>
        new("FFmpeg", executable, request =>
        {
            var arguments = new List<string>
            {
                "-hide_banner",
                "-y",
                "-i", request.InputPath
            };

            if (!string.IsNullOrWhiteSpace(request.Resolution))
                arguments.AddRange(["-vf", $"scale={request.Resolution}:-2"]);
            if (!string.IsNullOrWhiteSpace(request.Codec))
                arguments.AddRange(["-c:v", request.Codec]);

            arguments.Add(request.OutputPath);
            return arguments;
        });
}
