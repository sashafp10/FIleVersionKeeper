using FileVersionKeeper.Core;
using FileVersionKeeper.UI;

namespace FileVersionKeeper.Tests;

public sealed class PhaseOneIntegrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Environment.CurrentDirectory, "phase-one-" + Guid.NewGuid().ToString("N"));

    public PhaseOneIntegrationTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, true);

    [Theory]
    [InlineData(true, 20, true, true)]
    [InlineData(false, 20, true, false)]
    [InlineData(true, 90, true, false)]
    [InlineData(true, 20, false, false)]
    public async Task WorkflowRunsRealAdaptersAndPersistsOnlyWhenSafetyGatesPass(
        bool matchingFrames, int reduction, bool autoDelete, bool deleted)
    {
        // Arrange
        var folder = Path.Combine(_root, "sub folder");
        Directory.CreateDirectory(folder);
        var input = Path.Combine(folder, "movie & original.mp4");
        await File.WriteAllBytesAsync(input, Enumerable.Repeat((byte)42, 1000).ToArray());
        await new FolderSyncService().SyncAsync(_root);
        var tools = new FakeTextTools();
        var probe = new FfprobeMediaProbe("fake-probe", tools);
        var processor = ExternalVideoProcessor.Ffmpeg("fake-encoder", tools, probe);
        var frames = new FakeFrameTool(matchingFrames);
        var verifier = new FfmpegFrameVerifier("fake-frames", "fake-probe", settings: new(RetryCount: 0),
            probe: probe, runner: frames);
        var settings = new UiSettings { Root = _root, Scope = input, Processor = 1, Reduction = reduction.ToString() };
        var request = Workflow.CreateRequest(settings, autoDelete, false);

        // Act
        var outcome = Assert.Single(await Workflow.RunAsync(settings, request, new Progress<FileProcessingOutcome>(),
            CancellationToken.None, processor, verifier));

        // Assert
        Assert.Equal(deleted, outcome.OriginalDeleted);
        Assert.Equal(!deleted, File.Exists(input));
        Assert.Equal(matchingFrames && reduction <= 50, outcome.Success);
        Assert.Equal(matchingFrames, outcome.Verification!.Passed);
        Assert.Equal(6, frames.Paths.Count);
        Assert.Equal(3, frames.Paths.Count(path => path == input));
        Assert.Equal(3, frames.Paths.Count(path => path == outcome.OutputPath));
        Assert.Contains(input, tools.EncoderArguments!);
        Assert.True(File.Exists(outcome.OutputPath));
        var database = new JsonDatabase().Read(Path.Combine(_root, JsonDatabase.FileName));
        var entries = Assert.IsType<FolderNode>(Assert.Single(database.Files)).Files;
        if (deleted)
        {
            var output = Assert.IsType<FileNode>(Assert.Single(entries));
            Assert.Equal("movie & original.processed.mkv", output.Name);
            var previous = Assert.Single(output.History);
            Assert.Equal("movie & original.mp4", previous.Name);
            Assert.NotNull(previous.RemovingDate);
            Assert.NotEmpty(previous.Checksums);
        }
        else if (outcome.Success)
            Assert.Equal(2, entries.Count);
        else
            Assert.Equal("movie & original.mp4", Assert.IsType<FileNode>(Assert.Single(entries)).Name);
    }

    [Fact]
    public async Task WorkflowLaunchesFakeToolsThroughProductionProcessRunners()
    {
        if (OperatingSystem.IsWindows()) return;

        // Arrange
        var input = Path.Combine(_root, "movie & original.mp4");
        await File.WriteAllBytesAsync(input, new byte[1000]);
        var probe = Path.Combine(_root, "fake probe");
        var encoder = Path.Combine(_root, "fake encoder");
        await File.WriteAllTextAsync(probe, """
            #!/bin/sh
            printf '%s' '{"streams":[{"width":128,"height":72}],"format":{"duration":"10"}}'
            """);
        await File.WriteAllTextAsync(encoder, """
            #!/bin/sh
            for arg do last="$arg"; done
            if [ "$last" = "pipe:1" ]; then
                head -c 9216 /dev/zero
            else
                head -c 500 /dev/zero > "$last"
            fi
            """);
        File.SetUnixFileMode(probe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.SetUnixFileMode(encoder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var settings = new UiSettings { Root = _root, Scope = input, Processor = 1, Ffmpeg = encoder, Ffprobe = probe };
        var request = Workflow.CreateRequest(settings, true, false);

        // Act
        var outcome = Assert.Single(await Workflow.RunAsync(settings, request, new Progress<FileProcessingOutcome>(),
            CancellationToken.None));

        // Assert
        Assert.True(outcome.Success, outcome.Message);
        Assert.True(outcome.OriginalDeleted);
        Assert.False(File.Exists(input));
        Assert.True(File.Exists(outcome.OutputPath));
        var database = new JsonDatabase().Read(Path.Combine(_root, JsonDatabase.FileName));
        Assert.Equal("movie & original.mp4", Assert.Single(Assert.IsType<FileNode>(Assert.Single(database.Files)).History).Name);
    }

    private sealed class FakeTextTools : IProcessRunner
    {
        public IReadOnlyList<string>? EncoderArguments { get; private set; }

        public async Task<ProcessExecutionResult> RunAsync(string executable, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default)
        {
            if (executable == "fake-probe")
                return new(0, """{"streams":[{"width":128,"height":72}],"format":{"duration":"10"}}""", "");
            Assert.Equal("fake-encoder", executable);
            EncoderArguments = arguments.ToArray();
            await File.WriteAllBytesAsync(arguments[^1], new byte[500], cancellationToken);
            return new(0, "", "");
        }
    }

    private sealed class FakeFrameTool(bool matchingFrames) : IBinaryProcessRunner
    {
        public List<string> Paths { get; } = [];

        public Task<BinaryProcessResult> RunAsync(string executable, IReadOnlyList<string> arguments, int outputLimit,
            CancellationToken cancellationToken = default)
        {
            Assert.Equal("fake-frames", executable);
            var path = arguments[Array.IndexOf(arguments.ToArray(), "-i") + 1];
            Paths.Add(path);
            var value = !matchingFrames && path.Contains(".processed.", StringComparison.Ordinal) ? (byte)255 : (byte)0;
            return Task.FromResult(new BinaryProcessResult(0, Enumerable.Repeat(value, outputLimit).ToArray(), ""));
        }
    }
}
