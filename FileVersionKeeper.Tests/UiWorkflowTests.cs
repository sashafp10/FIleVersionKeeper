using FileVersionKeeper.Core;
using FileVersionKeeper.UI;

namespace FileVersionKeeper.Tests;

public sealed class UiWorkflowTests : IDisposable
{
    private readonly string _root = Path.Combine(Environment.CurrentDirectory, $"ui-test-{Guid.NewGuid():N}");

    public UiWorkflowTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void ScopeAcceptsFileAndFolderButRejectsSiblingAndLinks()
    {
        // Arrange
        var folder = Directory.CreateDirectory(Path.Combine(_root, "sub")).FullName;
        var file = Path.Combine(folder, "video.mp4");
        File.WriteAllText(file, "video");
        var sibling = _root + "-other";
        var link = Path.Combine(_root, "link");
        if (!OperatingSystem.IsWindows()) Directory.CreateSymbolicLink(link, folder);

        // Act / Assert
        Assert.Equal(file, Workflow.ValidateScope(_root, file));
        Assert.Equal(folder, Workflow.ValidateScope(_root, folder));
        Assert.Throws<ArgumentException>(() => Workflow.ValidateScope(_root, sibling));
        if (!OperatingSystem.IsWindows()) Assert.Throws<ArgumentException>(() => Workflow.ValidateScope(_root, link));
    }

    [Fact]
    public async Task PreviewReportsPerFileUpscaleAndDownscale()
    {
        // Arrange
        var small = Path.Combine(_root, "small.mp4");
        var large = Path.Combine(_root, "large.mkv");
        File.WriteAllText(small, "");
        File.WriteAllText(large, "");
        File.WriteAllText(Path.Combine(_root, "not-video.txt"), "");
        var probe = new FakeProbe(small);

        // Act
        var preview = await Workflow.PreviewAsync(_root, _root, "2K", probe, CancellationToken.None);

        // Assert
        Assert.Equal(2, preview.Count);
        Assert.Equal(ResolutionChange.Upscale, preview.Single(p => p.Path == small).Target.Change);
        Assert.Equal(ResolutionChange.Downscale, preview.Single(p => p.Path == large).Target.Change);
    }

    [Fact]
    public async Task PreviewPropagatesCancellation()
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        // Act / Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Workflow.PreviewAsync(_root, _root, "4K", new FakeProbe(""), cancellation.Token));
    }

    [Fact]
    public void RequestMapsSafetyAndVideoOptionsAndRejectsInvalidReduction()
    {
        // Arrange
        var settings = new UiSettings { Root = _root, Processor = 1, Resolution = 2, Codec = 1, Container = 1, Reduction = "15", Hardware = true };

        // Act
        var request = Workflow.CreateRequest(settings, true, false);

        // Assert
        Assert.True(request.AutoDelete);
        Assert.False(request.AllowUpscaling);
        Assert.Equal("2K", request.Resolution);
        Assert.Equal("h265", request.Codec);
        Assert.Equal("mp4", request.Container);
        Assert.Equal(15, request.RequiredReductionPercent);
        Assert.Throws<ArgumentException>(() => Workflow.CreateRequest(settings with { Reduction = "101" }, true, true));
        Assert.Equal("125%", Workflow.CreateRequest(settings with { Resolution = 1, Percentage = "125" }, false, false).Resolution);
        Assert.Throws<ArgumentException>(() => Workflow.CreateRequest(settings with { Resolution = 1, Percentage = "401" }, false, false));
    }

    [Fact]
    public void SettingsRoundTripAndMalformedSettingsDoNotGetOverwritten()
    {
        // Arrange
        var path = Path.Combine(_root, "settings.json");
        var store = new UiSettingsStore(path);
        var settings = new UiSettings { Processor = 1, Reduction = "27", OllamaModel = "vision", Checksums = "SHA-512" };

        // Act
        store.Save(settings);
        var loaded = store.Load();

        // Assert
        Assert.Equal(settings, loaded);
        File.WriteAllText(path, "{broken");
        Assert.ThrowsAny<Exception>(() => store.Load());
        Assert.Equal("{broken", File.ReadAllText(path));
    }

    [Fact]
    public void MissingSettingsUseSafeDefaults()
    {
        // Arrange
        var store = new UiSettingsStore(Path.Combine(_root, "missing", "settings.json"));

        // Act
        var settings = store.Load();

        // Assert
        Assert.Equal(JsonStorageFormat.Compact, Workflow.Format(settings));
        Assert.Equal(0, settings.Processor);
        Assert.Equal(0, settings.Verifier);
        Assert.Equal("10", settings.Reduction);
        Assert.Equal("SHA-256", settings.Checksums);
        Assert.Equal("HandBrakeCLI", settings.HandBrake);
    }

    [Theory]
    [InlineData("{\"Reduction\":null}")]
    [InlineData("{\"Processor\":99}")]
    [InlineData("{\"UnknownFuturePreference\":true}")]
    public void InvalidSettingsAreReportedAndPreserved(string json)
    {
        // Arrange
        var path = Path.Combine(_root, "settings.json");
        File.WriteAllText(path, json);
        var store = new UiSettingsStore(path);

        // Act / Assert
        Assert.ThrowsAny<Exception>(() => store.Load());
        Assert.Equal(json, File.ReadAllText(path));
    }

    [Fact]
    public void SettingsReadErrorsAreNotTreatedAsMissing()
    {
        // Arrange
        var store = new UiSettingsStore(_root);

        // Act / Assert
        Assert.ThrowsAny<Exception>(() => store.Load());
    }

    [Fact]
    public async Task RunReportsVerificationFailureAndRetainsOriginalWithAutoDelete()
    {
        // Arrange
        var file = Path.Combine(_root, "video.mp4");
        File.WriteAllText(file, new string('x', 100));
        var settings = new UiSettings { Root = _root, Scope = file };
        var request = Workflow.CreateRequest(settings, true, false);
        var progress = new CaptureProgress();
        var console = new StringWriter();
        using var logger = new SessionLogger(Path.Combine(_root, "logs"), console);

        // Act
        var results = await Workflow.RunAsync(settings, request, progress, CancellationToken.None,
            new FakeProcessor(), new RejectingVerifier(), logger);

        // Assert
        Assert.False(Assert.Single(results).Success);
        Assert.Contains("Verification failed", Assert.Single(progress.Items).Message);
        Assert.True(File.Exists(file));
        Assert.False(File.Exists(Path.Combine(_root, JsonDatabase.FileName)));
        Assert.Contains("processor passed", console.ToString());
        Assert.Contains("verification failed", console.ToString());
        Assert.Contains("original retained", console.ToString());
    }

    [Fact]
    public async Task SyncUsesSelectedRootAndPersistsDatabase()
    {
        // Arrange
        var file = Path.Combine(_root, "video.mp4");
        File.WriteAllText(file, "video");
        var settings = new UiSettings { Root = _root, JsonFormat = 1 };

        // Act
        var result = await Workflow.SyncAsync(settings, CancellationToken.None);

        // Assert
        Assert.Single(result.Added);
        Assert.True(File.Exists(Path.Combine(_root, JsonDatabase.FileName)));
        Assert.Contains('\n', File.ReadAllText(Path.Combine(_root, JsonDatabase.FileName)));
    }

    private sealed class FakeProbe(string small) : IMediaProbe
    {
        public Task<VideoInfo> ProbeAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(path == small
                ? new VideoInfo(TimeSpan.FromSeconds(1), 640, 360)
                : new VideoInfo(TimeSpan.FromSeconds(1), 3840, 2160));
        }
    }

    private sealed class FakeProcessor : IVideoProcessor
    {
    public string Name => "fake";
    public Task<ProcessingResult> ProcessAsync(ProcessingRequest request, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        File.WriteAllText(request.OutputPath, "output");
        return Task.FromResult(new ProcessingResult(true, request.OutputPath, "", 0));
        }
    }

    private sealed class RejectingVerifier : IVideoVerifier
    {
    public Task<VerificationResult> VerifyAsync(string originalPath, string processedPath, CancellationToken cancellationToken = default) =>
        Task.FromResult(new VerificationResult(false, "fake", "different", "not a match"));
    }

    private sealed class CaptureProgress : IProgress<FileProcessingOutcome>
    {
    public List<FileProcessingOutcome> Items { get; } = [];
    public void Report(FileProcessingOutcome value) => Items.Add(value);
    }
}
