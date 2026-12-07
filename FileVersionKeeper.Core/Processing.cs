using System.Globalization;

namespace FileVersionKeeper.Core;

public sealed record ProcessingRequest(
    string InputPath,
    string OutputPath,
    string? Resolution,
    string? Codec,
    string? Container,
    bool HardwareAcceleration,
    double Quality = 22,
    bool AllowUpscaling = false);

public sealed record ProcessingResult(
    bool Success,
    string OutputPath,
    string Log,
    int ExitCode,
    string StandardOutput = "",
    string StandardError = "",
    ResolutionAssessment? Resolution = null);

public interface IVideoProcessor
{
    string Name { get; }
    Task<ProcessingResult> ProcessAsync(ProcessingRequest request, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default);
}

public sealed class ExternalVideoProcessor : IVideoProcessor
{
    private readonly string _executable;
    private readonly bool _handBrake;
    private readonly IProcessRunner _runner;
    private readonly IMediaProbe _probe;

    private ExternalVideoProcessor(string name, string executable, bool handBrake, IProcessRunner? runner, IMediaProbe? probe)
    {
        Name = name;
        _executable = executable;
        _handBrake = handBrake;
        _runner = runner ?? new ProcessRunner();
        _probe = probe ?? new FfprobeMediaProbe(runner: _runner);
    }

    public string Name { get; }

    public async Task<ProcessingResult> ProcessAsync(ProcessingRequest request, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ResolutionAssessment? assessment = null;
        try
        {
            ValidatePaths(request);
            ValidateOptions(request);
            if (_handBrake || (!string.IsNullOrWhiteSpace(request.Resolution) && !request.Resolution.Trim().Equals("Same as original", StringComparison.OrdinalIgnoreCase)))
            {
                var info = await _probe.ProbeAsync(request.InputPath, cancellationToken);
                assessment = VideoResolution.Assess(info, string.IsNullOrWhiteSpace(request.Resolution) ? "Same as original" : request.Resolution);
                progress?.Report($"Resolution: {assessment.Change} to {assessment.Width}x{assessment.Height}.");
                if (assessment.Change == ResolutionChange.Upscale && !request.AllowUpscaling)
                    throw new InvalidOperationException("Upscaling requires explicit opt-in.");
            }
            var args = BuildArguments(request, assessment);
            var execution = await _runner.RunAsync(_executable, args, cancellationToken);
            var success = execution.ExitCode == 0 && File.Exists(request.OutputPath) && new FileInfo(request.OutputPath).Length > 0;
            var diagnostic = execution.ExitCode == 0 && !success ? "Processor did not produce a non-empty output file." : "";
            if (success)
            {
                try
                {
                    var outputInfo = await _probe.ProbeAsync(request.OutputPath, cancellationToken);
                    if (assessment is not null && (outputInfo.Width != assessment.Width || outputInfo.Height != assessment.Height))
                        throw new InvalidDataException($"Output dimensions {outputInfo.Width}x{outputInfo.Height} do not match requested {assessment.Width}x{assessment.Height}.");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is ArgumentException or InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    success = false;
                    diagnostic = $"Output validation failed: {ex.Message}";
                }
            }
            var stderr = string.Join(Environment.NewLine, new[] { execution.StandardError, diagnostic }.Where(x => !string.IsNullOrWhiteSpace(x)));
            var log = string.Join(Environment.NewLine, new[] { execution.StandardOutput, stderr }.Where(x => !string.IsNullOrWhiteSpace(x)));
            progress?.Report(log);
            return new ProcessingResult(success, request.OutputPath, log, execution.ExitCode, execution.StandardOutput, stderr, assessment);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            progress?.Report(ex.Message);
            return new ProcessingResult(false, request.OutputPath, ex.Message, -1, StandardError: ex.Message, Resolution: assessment);
        }
    }

    private static void ValidatePaths(ProcessingRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.InputPath) || !File.Exists(request.InputPath))
            throw new ArgumentException("Input must be an existing file.");
        if (string.IsNullOrWhiteSpace(request.OutputPath)) throw new ArgumentException("Output path is required.");
        var input = Path.GetFullPath(request.InputPath);
        var output = Path.GetFullPath(request.OutputPath);
        if (string.Equals(input, output, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new ArgumentException("Output must not be the input file.");
        if (File.Exists(output) || Directory.Exists(output) || new FileInfo(output).LinkTarget != null)
            throw new ArgumentException("Output path already exists; existing files are never overwritten.");
        if (!Directory.Exists(Path.GetDirectoryName(output))) throw new ArgumentException("Output directory does not exist.");
    }

    private void ValidateOptions(ProcessingRequest request)
    {
        if (!double.IsFinite(request.Quality) || request.Quality < 0 || request.Quality > 51)
            throw new ArgumentException("Quality must be between 0 and 51.");
        if (!_handBrake && request.HardwareAcceleration && (request.Quality < 1 || request.Quality != Math.Truncate(request.Quality)))
            throw new ArgumentException("FFmpeg QSV quality must be a whole number between 1 and 51.");
        var codec = (request.Codec ?? "h264").Trim().ToLowerInvariant();
        if (codec is not ("h264" or "h265" or "hevc"))
            throw new ArgumentException("Supported codecs are h264 and h265/hevc.");
        var container = (request.Container ?? "mkv").Trim().ToLowerInvariant();
        if (container is not ("mkv" or "matroska" or "mp4"))
            throw new ArgumentException("Supported containers are mkv/matroska and mp4.");
    }

    private IReadOnlyList<string> BuildArguments(ProcessingRequest request, ResolutionAssessment? resolution)
    {
        var hevc = request.Codec?.Trim().Equals("h265", StringComparison.OrdinalIgnoreCase) == true || request.Codec?.Trim().Equals("hevc", StringComparison.OrdinalIgnoreCase) == true;
        var mp4 = request.Container?.Trim().Equals("mp4", StringComparison.OrdinalIgnoreCase) == true;
        var quality = request.Quality.ToString(CultureInfo.InvariantCulture);
        var encoder = _handBrake
            ? request.HardwareAcceleration ? (hevc ? "qsv_h265" : "qsv_h264") : (hevc ? "x265" : "x264")
            : request.HardwareAcceleration ? (hevc ? "hevc_qsv" : "h264_qsv") : (hevc ? "libx265" : "libx264");
        var args = _handBrake
            ? new List<string> { "--input", Path.GetFullPath(request.InputPath), "--output", Path.GetFullPath(request.OutputPath), "--format", mp4 ? "av_mp4" : "av_mkv", "--encoder", encoder, "--quality", quality }
            : new List<string> { "-hide_banner", "-n", "-i", Path.GetFullPath(request.InputPath), "-c:v", encoder, request.HardwareAcceleration ? "-global_quality" : "-crf", quality };
        if (resolution != null)
        {
            if (_handBrake)
            {
                args.AddRange(["--width", resolution.Width.ToString(CultureInfo.InvariantCulture), "--height", resolution.Height.ToString(CultureInfo.InvariantCulture), "--non-anamorphic", "--crop", "0:0:0:0"]);
            }
            else args.AddRange(["-vf", $"scale={resolution.Width}:{resolution.Height}"]);
        }
        if (!_handBrake) args.AddRange(["-f", mp4 ? "mp4" : "matroska", Path.GetFullPath(request.OutputPath)]);
        return args;
    }

    public static ExternalVideoProcessor HandBrakeCli(string executable = "HandBrakeCLI", IProcessRunner? runner = null, IMediaProbe? probe = null) =>
        new("HandBrakeCLI", executable, true, runner, probe);

    public static ExternalVideoProcessor Ffmpeg(string executable = "ffmpeg", IProcessRunner? runner = null, IMediaProbe? probe = null) =>
        new("FFmpeg", executable, false, runner, probe);
}
