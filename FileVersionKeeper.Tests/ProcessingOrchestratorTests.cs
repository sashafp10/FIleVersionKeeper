using FileVersionKeeper.Core;

namespace FileVersionKeeper.Tests;

public sealed class ProcessingOrchestratorTests : IDisposable
{
    private readonly string _root = Path.Combine(Environment.CurrentDirectory, "orchestration-tests-" + Guid.NewGuid().ToString("N"));

    public ProcessingOrchestratorTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, true);

    [Theory]
    [InlineData(false, true, 50, true, false)]
    [InlineData(true, false, 50, true, false)]
    [InlineData(true, true, 95, true, false)]
    [InlineData(true, true, 50, false, true)]
    public async Task GatesPreserveOriginal(bool processorPasses, bool verifierPasses, int threshold, bool autoDelete, bool expectedSuccess)
    {
        // Arrange
        var input = CreateVideo("movie.mp4");
        var processor = new FakeProcessor { Pass = processorPasses };
        var verifier = new FakeVerifier { Pass = verifierPasses };
        var storage = new FakeStorage(_root);
        var service = new ProcessingOrchestrator(processor, verifier, storage);

        // Act
        var result = Assert.Single(await service.ProcessAsync(new(_root, input, threshold, autoDelete)));

        // Assert
        Assert.Equal(expectedSuccess, result.Success);
        Assert.False(result.OriginalDeleted);
        Assert.True(File.Exists(input));
        Assert.Equal(expectedSuccess ? 1 : 0, storage.Saves);
        if (expectedSuccess) Assert.Equal(2, storage.Database.Files.Count);
    }

    [Fact]
    public async Task SuccessfulReplacementPersistsHistoryInRootDatabase()
    {
        // Arrange
        var input = CreateVideo(Path.Combine("sub", "movie.mp4"));
        var location = new LocationInfo("archive disk", "Linux", "/archive/movie.mp4");
        var initial = new FolderSyncService();
        await initial.SyncAsync(_root);
        var db = new JsonDatabase();
        var rootPath = Path.Combine(_root, JsonDatabase.FileName);
        var original = Assert.IsType<FileNode>(Assert.Single(Assert.IsType<FolderNode>(Assert.Single(db.Read(rootPath).Files)).Files));
        var prior = new FileMetadata("old.mp4", null, "2024-01-01", 100, [new Checksum("SHA-256", "abc")]);
        var folder = Assert.IsType<FolderNode>(Assert.Single(db.Read(rootPath).Files));
        db.Write(rootPath, db.Read(rootPath) with { Files = [folder with { Files = [original with { History = [prior] }] }] }, JsonStorageFormat.Compact);
        var service = new ProcessingOrchestrator(new FakeProcessor(), new FakeVerifier());

        // Act
        var result = Assert.Single(await service.ProcessAsync(new(_root, input, 50, true, OriginalLocation: location)));

        // Assert
        Assert.True(result.Success);
        Assert.True(result.OriginalDeleted);
        Assert.False(File.Exists(input));
        Assert.True(File.Exists(result.OutputPath));
        var savedFolder = Assert.IsType<FolderNode>(Assert.Single(db.Read(rootPath).Files));
        var saved = Assert.IsType<FileNode>(Assert.Single(savedFolder.Files));
        Assert.Equal("movie.processed.mkv", saved.Name);
        Assert.Equal(2, saved.History.Count);
        Assert.Equal(prior.Name, saved.History[0].Name);
        Assert.Equal(prior.Checksums, saved.History[0].Checksums);
        Assert.Equal("movie.mp4", saved.History[1].Name);
        Assert.Equal(location, saved.History[1].Location);
        Assert.NotNull(saved.History[1].RemovingDate);
        Assert.Equal(original.Checksums, saved.History[1].Checksums);
        Assert.NotEmpty(saved.Checksums);
    }

    [Fact]
    public async Task BatchContinuesAfterFailureAndDoesNotProcessOtherFolders()
    {
        // Arrange
        var failed = CreateVideo(Path.Combine("selected", "a.mp4"));
        var passed = CreateVideo(Path.Combine("selected", "nested", "b.mp4"));
        var outside = CreateVideo(Path.Combine("other", "c.mp4"));
        var processor = new FakeProcessor { FailName = "a.mp4" };
        var service = new ProcessingOrchestrator(processor, new FakeVerifier());

        // Act
        var results = await service.ProcessAsync(new(_root, Path.Combine(_root, "selected"), 50, true));

        // Assert
        Assert.Equal(2, results.Count);
        Assert.False(results.Single(r => r.InputPath == failed).Success);
        Assert.True(results.Single(r => r.InputPath == passed).OriginalDeleted);
        Assert.True(File.Exists(failed));
        Assert.True(File.Exists(outside));
        Assert.True(File.Exists(Path.Combine(_root, JsonDatabase.FileName)));
    }

    [Fact]
    public async Task DatabaseFailureRestoresOriginal()
    {
        // Arrange
        var input = CreateVideo("movie.mp4");
        var storage = new FakeStorage(_root) { FailSave = true };
        var service = new ProcessingOrchestrator(new FakeProcessor(), new FakeVerifier(), storage);

        // Act
        var result = Assert.Single(await service.ProcessAsync(new(_root, input, 50, true)));

        // Assert
        Assert.False(result.Success);
        Assert.False(result.OriginalDeleted);
        Assert.True(File.Exists(input));
        Assert.Empty(storage.Database.Files);
        Assert.Empty(Directory.GetFiles(_root, "*.pending"));
    }

    [Fact]
    public async Task OutputChangeDuringSaveRollsBackDatabaseAndRestoresOriginal()
    {
        // Arrange
        var input = CreateVideo("movie.mp4");
        var storage = new FakeStorage(_root)
        {
            AfterSave = () => File.WriteAllBytes(Path.Combine(_root, "movie.processed.mkv"), [9])
        };
        var service = new ProcessingOrchestrator(new FakeProcessor(), new FakeVerifier(), storage);

        // Act
        var result = Assert.Single(await service.ProcessAsync(new(_root, input, 50, true)));

        // Assert
        Assert.False(result.Success);
        Assert.True(File.Exists(input));
        Assert.Empty(storage.Database.Files);
        Assert.Equal(2, storage.Saves);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangedInputOrOutputDuringVerificationPreventsDeletion(bool changeInput)
    {
        // Arrange
        var input = CreateVideo("movie.mp4");
        var verifier = new FakeVerifier { Mutate = (source, output) => File.WriteAllBytes(changeInput ? source : output, [1, 2, 3]) };
        var storage = new FakeStorage(_root);
        var service = new ProcessingOrchestrator(new FakeProcessor(), verifier, storage);

        // Act
        var result = Assert.Single(await service.ProcessAsync(new(_root, input, 50, true)));

        // Assert
        Assert.False(result.Success);
        Assert.True(File.Exists(input));
        Assert.Equal(0, storage.Saves);
    }

    [Fact]
    public async Task ExistingOutputIsNeverOverwritten()
    {
        // Arrange
        var input = CreateVideo("movie.mp4");
        var output = Path.Combine(_root, "movie.processed.mkv");
        File.WriteAllText(output, "keep");
        var service = new ProcessingOrchestrator(new FakeProcessor(), new FakeVerifier());

        // Act
        var result = Assert.Single(await service.ProcessAsync(new(_root, input, 0, true)));

        // Assert
        Assert.False(result.Success);
        Assert.Equal("keep", File.ReadAllText(output));
        Assert.True(File.Exists(input));
    }

    [Fact]
    public async Task InputOutsideRootIsRejected()
    {
        // Arrange
        var service = new ProcessingOrchestrator(new FakeProcessor(), new FakeVerifier());

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>(() => service.ProcessAsync(new(_root, Path.Combine(_root, "..", "outside.mp4"), 50, true)));
    }

    [Fact]
    public async Task SymbolicLinkSelectionIsRejected()
    {
        // Arrange
        if (OperatingSystem.IsWindows()) return;
        var input = CreateVideo("movie.mp4");
        var link = Path.Combine(_root, "link.mp4");
        File.CreateSymbolicLink(link, input);
        var service = new ProcessingOrchestrator(new FakeProcessor(), new FakeVerifier());

        // Act & Assert
        await Assert.ThrowsAsync<InvalidDataException>(() => service.ProcessAsync(new(_root, link, 50, true)));
        Assert.True(File.Exists(input));
    }

    [Fact]
    public async Task CancellationPreservesOriginal()
    {
        // Arrange
        var input = CreateVideo("movie.mp4");
        using var cancellation = new CancellationTokenSource();
        var verifier = new FakeVerifier { Mutate = (_, _) => cancellation.Cancel() };
        var service = new ProcessingOrchestrator(new FakeProcessor(), verifier);

        // Act & Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ProcessAsync(new(_root, input, 50, true), cancellationToken: cancellation.Token));
        Assert.True(File.Exists(input));
    }

    private string CreateVideo(string relative)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Enumerable.Repeat((byte)42, 100).ToArray());
        return path;
    }

    private sealed class FakeProcessor : IVideoProcessor
    {
        public string Name => "fake";
        public bool Pass { get; init; } = true;
        public string? FailName { get; init; }
        public Task<ProcessingResult> ProcessAsync(ProcessingRequest request, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        {
            if (!Pass || Path.GetFileName(request.InputPath) == FailName)
                return Task.FromResult(new ProcessingResult(false, request.OutputPath, "processing error", 1));
            File.WriteAllBytes(request.OutputPath, Enumerable.Repeat((byte)7, 20).ToArray());
            return Task.FromResult(new ProcessingResult(true, request.OutputPath, "ok", 0));
        }
    }

    private sealed class FakeVerifier : IVideoVerifier
    {
        public bool Pass { get; init; } = true;
        public Action<string, string>? Mutate { get; init; }
        public Task<VerificationResult> VerifyAsync(string originalPath, string processedPath, CancellationToken cancellationToken = default)
        {
            Mutate?.Invoke(originalPath, processedPath);
            return Task.FromResult(new VerificationResult(Pass, "fake", "evidence", Pass ? null : "verification error"));
        }
    }

    private sealed class FakeStorage(string root) : IProcessingDatabaseStorage
    {
        public DatabaseRoot Database { get; private set; } = new("folder", new DirectoryInfo(root).Name, Array.Empty<DatabaseNode>());
        public int Saves { get; private set; }
        public bool FailSave { get; init; }
        public Action? AfterSave { get; init; }
        public DatabaseRoot Load(string rootPath) => Database;
        public void Save(string rootPath, DatabaseRoot database, JsonStorageFormat format)
        {
            if (FailSave) throw new IOException("storage error");
            Saves++;
            Database = database;
            AfterSave?.Invoke();
        }
    }
}
