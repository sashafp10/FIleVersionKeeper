using FileVersionKeeper.Core;

namespace FileVersionKeeper.Tests;

public sealed class VideoProcessorTests : IDisposable
{
    private readonly string _directory = Path.Combine(Environment.CurrentDirectory, "video-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _input;
    private readonly string _output;

    public VideoProcessorTests()
    {
        Directory.CreateDirectory(_directory);
        _input = Path.Combine(_directory, "input ; $(special) ' video.mkv");
        _output = Path.Combine(_directory, "output & special video.mkv");
        File.WriteAllText(_input, "original");
    }

    public void Dispose() => Directory.Delete(_directory, true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MapsOptionsAndPreservesPathsAsArguments(bool handBrake)
    {
        // Arrange
        var runner = new FakeRunner { OnRun = (_, _) => { File.WriteAllText(_output, "encoded"); return new(0, "out", "err"); } };
        var probe = new FakeProbe(new(TimeSpan.FromSeconds(10), 3840, 2160), _output, new(TimeSpan.FromSeconds(10), 1920, 1080));
        var processor = handBrake ? ExternalVideoProcessor.HandBrakeCli("tool", runner, probe) : ExternalVideoProcessor.Ffmpeg("tool", runner, probe);
        var request = new ProcessingRequest(_input, _output, "2K", "h265", "mp4", true, 23);

        // Act
        var result = await processor.ProcessAsync(request);

        // Assert
        Assert.True(result.Success);
        Assert.Equal("out", result.StandardOutput);
        Assert.Equal("err", result.StandardError);
        Assert.Equal(ResolutionChange.Downscale, result.Resolution!.Change);
        Assert.Contains(_input, runner.Arguments!);
        Assert.Contains(_output, runner.Arguments!);
        Assert.Contains(handBrake ? "qsv_h265" : "hevc_qsv", runner.Arguments!);
        Assert.Contains(handBrake ? "av_mp4" : "mp4", runner.Arguments!);
        Assert.Contains(handBrake ? "--quality" : "-global_quality", runner.Arguments!);
        Assert.Contains(handBrake ? "--width" : "-vf", runner.Arguments!);
        Assert.DoesNotContain("-y", runner.Arguments!);
    }

    [Theory]
    [InlineData(true, "x264", "av_mkv")]
    [InlineData(false, "libx264", "matroska")]
    public async Task DefaultsAreSpecificToProcessor(bool handBrake, string encoder, string container)
    {
        // Arrange
        var runner = new FakeRunner { OnRun = (_, _) => { File.WriteAllText(_output, "encoded"); return new(0, "", ""); } };
        var processor = handBrake ? ExternalVideoProcessor.HandBrakeCli("tool", runner, new FakeProbe(new(TimeSpan.FromSeconds(1), 1920, 1080))) : ExternalVideoProcessor.Ffmpeg("tool", runner, new FakeProbe(new(TimeSpan.FromSeconds(1), 1920, 1080)));
        var request = new ProcessingRequest(_input, _output, null, null, null, false);

        // Act
        var result = await processor.ProcessAsync(request);

        // Assert
        Assert.True(result.Success);
        Assert.Contains(encoder, runner.Arguments!);
        Assert.Contains(container, runner.Arguments!);
        Assert.Contains("22", runner.Arguments!);
    }

    [Theory]
    [InlineData("2K")]
    [InlineData("4K")]
    public async Task RequiresOptInBeforeUpscaling(string resolution)
    {
        // Arrange
        var runner = new FakeRunner { OnRun = (_, _) => { File.WriteAllText(_output, "encoded"); return new(0, "", ""); } };
        var processor = ExternalVideoProcessor.HandBrakeCli("tool", runner, new FakeProbe(new(TimeSpan.FromSeconds(1), 640, 360), _output, resolution == "2K" ? new(TimeSpan.FromSeconds(1), 1920, 1080) : new(TimeSpan.FromSeconds(1), 3840, 2160)));
        var request = new ProcessingRequest(_input, _output, resolution, null, null, false);

        // Act
        var blocked = await processor.ProcessAsync(request);
        var allowed = await processor.ProcessAsync(request with { AllowUpscaling = true });

        // Assert
        Assert.False(blocked.Success);
        Assert.Equal(ResolutionChange.Upscale, blocked.Resolution!.Change);
        Assert.Contains("explicit opt-in", blocked.Log);
        Assert.True(allowed.Success);
        Assert.Contains("--width", runner.Arguments!);
        Assert.DoesNotContain("--upscale", runner.Arguments!);
        Assert.Equal(1, runner.Calls);
    }

    [Fact]
    public async Task RejectsExistingOutputAndInvalidOptionsBeforeRunning()
    {
        // Arrange
        var runner = new FakeRunner();
        var processor = ExternalVideoProcessor.Ffmpeg("tool", runner);
        var request = new ProcessingRequest(_input, _output, null, null, null, false);
        File.WriteAllText(_output, "do not overwrite");

        // Act
        var existing = await processor.ProcessAsync(request);
        var same = await processor.ProcessAsync(request with { OutputPath = _input });
        File.Delete(_output);
        var invalid = await processor.ProcessAsync(request with { Codec = "unknown" });
        var quality = await processor.ProcessAsync(request with { Quality = double.NaN });
        var container = await processor.ProcessAsync(request with { Container = "avi" });
        var qsvQuality = await processor.ProcessAsync(request with { HardwareAcceleration = true, Quality = 0 });

        // Assert
        Assert.False(existing.Success);
        Assert.False(same.Success);
        Assert.False(invalid.Success);
        Assert.False(quality.Success);
        Assert.False(container.Success);
        Assert.False(qsvQuality.Success);
        Assert.Equal("original", File.ReadAllText(_input));
        Assert.Equal(0, runner.Calls);
    }

    [Fact]
    public async Task SurfacesFailureAndRejectsEmptyOrMissingOutput()
    {
        // Arrange
        var runner = new FakeRunner { OnRun = (_, _) => new(9, "stdout", "stderr") };
        var processor = ExternalVideoProcessor.Ffmpeg("tool", runner);
        var request = new ProcessingRequest(_input, _output, null, null, null, false);

        // Act
        var failure = await processor.ProcessAsync(request);
        runner.OnRun = (_, _) => new(0, "", "");
        var missing = await processor.ProcessAsync(request);
        runner.OnRun = (_, _) => { File.WriteAllText(_output, ""); return new(0, "", ""); };
        var empty = await processor.ProcessAsync(request);

        // Assert
        Assert.False(failure.Success);
        Assert.Equal(9, failure.ExitCode);
        Assert.Equal("stdout", failure.StandardOutput);
        Assert.Equal("stderr", failure.StandardError);
        Assert.False(missing.Success);
        Assert.False(empty.Success);
        Assert.Contains("non-empty", empty.Log);
    }

    [Fact]
    public async Task PropagatesCancellationAndMissingExecutable()
    {
        // Arrange
        var processor = ExternalVideoProcessor.Ffmpeg(Path.Combine(_directory, "not-an-executable"));
        var request = new ProcessingRequest(_input, _output, null, null, null, false);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.ProcessAsync(request, cancellationToken: cts.Token));
        var result = await processor.ProcessAsync(request);

        // Assert
        Assert.False(result.Success);
        Assert.Equal(-1, result.ExitCode);
        Assert.NotEmpty(result.StandardError);
    }

    [Theory]
    [InlineData(640, 360, "2K", ResolutionChange.Upscale)]
    [InlineData(3840, 2160, "2K", ResolutionChange.Downscale)]
    [InlineData(3840, 2160, "4K", ResolutionChange.Unchanged)]
    [InlineData(1080, 1920, "4K", ResolutionChange.Upscale)]
    [InlineData(1920, 1080, "50%", ResolutionChange.Downscale)]
    public void ClassifiesResolution(int width, int height, string target, ResolutionChange expected)
    {
        // Arrange
        var info = new VideoInfo(TimeSpan.FromSeconds(1), width, height);

        // Act
        var result = VideoResolution.Assess(info, target);

        // Assert
        Assert.Equal(expected, result.Change);
        Assert.True(result.Width > 0 && result.Height > 0);
    }

    [Fact]
    public async Task RejectsOutputWithUnexpectedDimensions()
    {
        // Arrange
        var runner = new FakeRunner { OnRun = (_, _) => { File.WriteAllText(_output, "encoded"); return new(0, "", ""); } };
        var probe = new FakeProbe(new(TimeSpan.FromSeconds(1), 1920, 1080), _output, new(TimeSpan.FromSeconds(1), 1920, 1080));
        var processor = ExternalVideoProcessor.Ffmpeg("tool", runner, probe);
        var request = new ProcessingRequest(_input, _output, "50%", null, null, false);

        // Act
        var result = await processor.ProcessAsync(request);

        // Assert
        Assert.False(result.Success);
        Assert.Contains("do not match", result.Log);
    }

    [Fact]
    public async Task RejectsInvalidOutputAndPreservesProcessDiagnostics()
    {
        // Arrange
        var runner = new FakeRunner { OnRun = (_, _) => { File.WriteAllText(_output, "not video"); return new(0, "processor stdout", "processor stderr"); } };
        var processor = ExternalVideoProcessor.Ffmpeg("tool", runner, new FailingProbe());
        var request = new ProcessingRequest(_input, _output, null, null, null, false);

        // Act
        var result = await processor.ProcessAsync(request);

        // Assert
        Assert.False(result.Success);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("processor stdout", result.StandardOutput);
        Assert.Contains("processor stderr", result.StandardError);
        Assert.Contains("Output validation failed", result.StandardError);
    }

    private sealed class FailingProbe : IMediaProbe
    {
        public Task<VideoInfo> ProbeAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromException<VideoInfo>(new InvalidDataException("Invalid video"));
    }

    private sealed class FakeProbe(VideoInfo info, string? output = null, VideoInfo? outputInfo = null) : IMediaProbe
    {
        public Task<VideoInfo> ProbeAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(path == output ? outputInfo! : info);
    }

    private sealed class FakeRunner : IProcessRunner
    {
        public int Calls { get; private set; }
        public IReadOnlyList<string>? Arguments { get; private set; }
        public Func<string, IReadOnlyList<string>, ProcessExecutionResult> OnRun { get; set; } = (_, _) => new(0, "", "");
        public Task<ProcessExecutionResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            Arguments = arguments;
            return Task.FromResult(OnRun(executable, arguments));
        }
    }
}
