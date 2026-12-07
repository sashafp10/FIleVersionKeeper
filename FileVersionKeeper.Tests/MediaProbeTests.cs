using FileVersionKeeper.Core;

namespace FileVersionKeeper.Tests;

public sealed class MediaProbeTests : IDisposable
{
    private readonly string _directory = Path.Combine(Environment.CurrentDirectory, "probe-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;

    public MediaProbeTests()
    {
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, "a ; $ video.mkv");
        File.WriteAllText(_path, "input");
    }

    public void Dispose() => Directory.Delete(_directory, true);

    [Fact]
    public async Task ReadsDurationAndDimensionsFromFfprobe()
    {
        // Arrange
        var runner = new FakeRunner(new(0, "{\"streams\":[{\"width\":1920,\"height\":1080}],\"format\":{\"duration\":\"12.5\"}}", "warning"));
        var probe = new FfprobeMediaProbe("ffprobe", runner);

        // Act
        var result = await probe.ProbeAsync(_path);

        // Assert
        Assert.Equal(1920, result.Width);
        Assert.Equal(1080, result.Height);
        Assert.Equal(TimeSpan.FromSeconds(12.5), result.Duration);
        Assert.Contains(_path, runner.Arguments!);
    }

    [Theory]
    [InlineData(1, "", "failed")]
    [InlineData(0, "{}", "invalid")]
    [InlineData(0, "{\"streams\":[],\"format\":{\"duration\":\"1\"}}", "invalid")]
    [InlineData(0, "{\"streams\":[{\"width\":10,\"height\":10}],\"format\":{\"duration\":\"NaN\"}}", "invalid")]
    [InlineData(0, "{\"streams\":[{\"width\":10,\"height\":10,\"sample_aspect_ratio\":\"4:3\"}],\"format\":{\"duration\":\"1\"}}", "unsupported")]
    [InlineData(0, "{\"streams\":[{\"width\":10,\"height\":10,\"side_data_list\":[{\"rotation\":90}]}],\"format\":{\"duration\":\"1\"}}", "unsupported")]
    public async Task RejectsFailedOrMalformedProbe(int exitCode, string stdout, string expected)
    {
        // Arrange
        var probe = new FfprobeMediaProbe("ffprobe", new FakeRunner(new(exitCode, stdout, "diagnostic")));

        // Act
        var error = await Record.ExceptionAsync(() => probe.ProbeAsync(_path));

        // Assert
        Assert.NotNull(error);
        Assert.Contains(expected, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("diagnostic", error.Message);
    }

    private sealed class FakeRunner(ProcessExecutionResult result) : IProcessRunner
    {
        public IReadOnlyList<string>? Arguments { get; private set; }
        public Task<ProcessExecutionResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken = default)
        {
            Arguments = arguments;
            return Task.FromResult(result);
        }
    }
}
