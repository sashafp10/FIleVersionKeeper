using FileVersionKeeper.Core;

namespace FileVersionKeeper.Tests;

public sealed class FolderSyncTests : IDisposable
{
    private readonly string _root = Path.Combine(Directory.GetCurrentDirectory(), ".sync-test-" + Guid.NewGuid().ToString("N"));
    private readonly JsonDatabase _database = new();
    private readonly FolderSyncService _sync = new();

    public FolderSyncTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, true);

    [Theory]
    [InlineData(JsonStorageFormat.Compact)]
    [InlineData(JsonStorageFormat.Formatted)]
    public void RoundTrip_PreservesTypedNestedMetadataAndHistory(JsonStorageFormat format)
    {
        // Arrange
        var old = new FileMetadata("old.mp4", "2020-01-01", "2021-01-01", 42,
            new[] { new Checksum("SHA-256", "abc") }, new LocationInfo("hdd", "Linux", "disk"));
        var file = new FileNode("file", "new.mp4", new[] { new Checksum("SHA-256", "def") }, 20,
            "2022-01-01", null, null, new[] { old });
        var root = Root(new FolderNode("folder", "nested", new DatabaseNode[] { file }));
        var path = Path.Combine(_root, JsonDatabase.FileName);

        // Act
        _database.Write(path, root, format);
        var restored = _database.Read(path);

        // Assert
        var restoredFolder = Assert.IsType<FolderNode>(Assert.Single(restored.Files));
        var restoredFile = Assert.IsType<FileNode>(Assert.Single(restoredFolder.Files));
        Assert.Equal("new.mp4", restoredFile.Name);
        Assert.Equal("def", Assert.Single(restoredFile.Checksums).Value);
        var restoredOld = Assert.Single(restoredFile.History);
        Assert.Equal(old.Name, restoredOld.Name);
        Assert.Equal(old.Location, restoredOld.Location);
        Assert.Equal(old.RemovingDate, restoredOld.RemovingDate);
        Assert.Equal("abc", Assert.Single(restoredOld.Checksums).Value);
        Assert.Equal(format == JsonStorageFormat.Formatted, File.ReadAllText(path).Contains('\n'));
    }

    [Fact]
    public async Task Sync_TracksAddedMovedRenamedAndMissingWithoutDeletingFiles()
    {
        // Arrange
        var firstPath = Write("first.txt", "first");
        var missingPath = Write("missing.txt", "missing");
        await _sync.SyncAsync(_root);
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        File.Move(firstPath, Path.Combine(_root, "sub", "renamed.txt"));
        File.Delete(missingPath);
        var addedPath = Write("new.txt", "new");

        // Act
        var result = await _sync.SyncAsync(_root);

        // Assert
        Assert.Contains("new.txt", result.Added);
        Assert.Contains($"first.txt -> {Path.Combine("sub", "renamed.txt")}", result.Moved);
        Assert.Contains("missing.txt", result.Missing);
        Assert.True(File.Exists(addedPath));
        Assert.True(File.Exists(Path.Combine(_root, "sub", "renamed.txt")));
        Assert.Empty(result.Incomplete);
        Assert.Contains(result.Database.Files, n => n is FileNode f && f.Name == "missing.txt");
    }

    [Fact]
    public async Task Sync_MergesNestedConflictsAndHistoryIdempotently()
    {
        // Arrange
        var path = Write(Path.Combine("sub", "movie.mp4"), "actual");
        var actualChecksum = await new ChecksumCalculator().CalculateSha256Async(path);
        var oldA = Metadata("a.mp4", "a", 1);
        var oldB = Metadata("b.mp4", "b", 2);
        var rootFile = new FileNode("file", "movie.mp4", new[] { actualChecksum }, 6, null, null, null, new[] { oldA });
        var nestedFile = new FileNode("file", "movie.mp4", new[] { new Checksum("SHA-256", "different") },
            7, null, null, null, new[] { oldB });
        _database.Write(Path.Combine(_root, JsonDatabase.FileName),
            Root(new FolderNode("folder", "sub", new DatabaseNode[] { rootFile })), JsonStorageFormat.Compact);
        var nestedPath = Path.Combine(_root, "sub", JsonDatabase.FileName);
        _database.Write(nestedPath, Root(nestedFile), JsonStorageFormat.Formatted);

        // Act
        var result = await _sync.SyncAsync(_root);
        var repeated = await _sync.SyncAsync(_root);

        // Assert
        Assert.Contains(Path.Combine("sub", "movie.mp4"), result.Conflicts);
        var folder = Assert.IsType<FolderNode>(Assert.Single(repeated.Database.Files));
        var merged = Assert.IsType<FileNode>(Assert.Single(folder.Files));
        Assert.Equal(3, merged.History.Count);
        Assert.Contains(merged.History, h => h.Name == "a.mp4");
        Assert.Contains(merged.History, h => h.Name == "b.mp4");
        Assert.Contains(merged.History, h => h.Size == 7);
        Assert.True(File.Exists(nestedPath));
        Assert.Equal("actual", File.ReadAllText(path));
    }

    [Fact]
    public async Task Sync_ReportsUnrecoverableAndAmbiguousChecksumsWithoutTreatingThemAsIdentities()
    {
        // Arrange
        Write(Path.Combine("a", "same.txt"), "same");
        Write(Path.Combine("b", "same.txt"), "same");
        var missing = new FileNode("file", "same.txt", Array.Empty<Checksum>(), 4, null, null, null,
            new[] { new FileMetadata("gone.txt", null, null, 3, Array.Empty<Checksum>()) });
        _database.Write(Path.Combine(_root, JsonDatabase.FileName), Root(missing), JsonStorageFormat.Compact);

        // Act
        var result = await _sync.SyncAsync(_root);

        // Assert
        Assert.Contains("same.txt", result.Incomplete);
        Assert.Contains("same.txt (history 1)", result.Incomplete);
        Assert.Contains("same.txt", result.Missing);
        Assert.Equal(2, result.Added.Count);
        Assert.Empty(result.Moved);
    }

    [Fact]
    public async Task Sync_RecoversMissingChecksumsOnlyForMatchingNameAndSize()
    {
        // Arrange
        Write("present.txt", "hello");
        var matched = new FileNode("file", "present.txt", Array.Empty<Checksum>(), 5, null, null, null,
            new[] { new FileMetadata("other.txt", null, null, 5, Array.Empty<Checksum>()) });
        _database.Write(Path.Combine(_root, JsonDatabase.FileName), Root(matched), JsonStorageFormat.Compact);

        // Act
        var result = await _sync.SyncAsync(_root);

        // Assert
        var file = Assert.IsType<FileNode>(Assert.Single(result.Database.Files));
        Assert.Single(file.Checksums);
        Assert.Empty(Assert.Single(file.History).Checksums);
        Assert.Equal(new[] { "present.txt (history 1)" }, result.Incomplete);
    }

    [Fact]
    public async Task Sync_DoesNotInferMovedIdentityFromIncompleteRecordEvenAfterResync()
    {
        // Arrange
        Write(Path.Combine("new", "same.txt"), "hello");
        var old = new FileNode("file", "same.txt", Array.Empty<Checksum>(), 5, null, null, null, Array.Empty<FileMetadata>());
        _database.Write(Path.Combine(_root, JsonDatabase.FileName), Root(old), JsonStorageFormat.Compact);

        // Act
        var first = await _sync.SyncAsync(_root);
        var second = await _sync.SyncAsync(_root);

        // Assert
        Assert.Empty(first.Moved);
        Assert.Empty(second.Moved);
        Assert.Contains("same.txt", second.Incomplete);
        Assert.Contains("same.txt", second.Missing);
        var incomplete = Assert.IsType<FileNode>(second.Database.Files.Single(n => n is FileNode));
        Assert.Empty(incomplete.Checksums);
        Assert.Single(incomplete.InferredChecksums!);
    }

    [Fact]
    public async Task Sync_UsesSelectedChecksumAlgorithms()
    {
        // Arrange
        Write("file.txt", "hello");

        // Act
        var result = await _sync.SyncAsync(_root, checksumAlgorithms: new[] { "SHA-256", "MD5" });

        // Assert
        var file = Assert.IsType<FileNode>(Assert.Single(result.Database.Files));
        Assert.Equal(new[] { "SHA-256", "MD5" }, file.Checksums.Select(c => c.Type));
        Assert.Equal("5d41402abc4b2a76b9719d911017c592", file.Checksums[1].Value);
    }

    [Fact]
    public async Task Sync_DoesNotGuessWhichDuplicateWasMoved()
    {
        // Arrange
        var original = Write("old.txt", "duplicate");
        await _sync.SyncAsync(_root);
        File.Delete(original);
        Write("new1.txt", "duplicate");
        Write("new2.txt", "duplicate");

        // Act
        var result = await _sync.SyncAsync(_root);

        // Assert
        Assert.Empty(result.Moved);
        Assert.Equal(2, result.Added.Count);
        Assert.Contains("old.txt", result.Missing);
    }

    [Fact]
    public async Task Sync_PreservesReplacedSameSizeFileAsHistory()
    {
        // Arrange
        var path = Write("file.txt", "first");
        await _sync.SyncAsync(_root);
        File.WriteAllText(path, "other");

        // Act
        var result = await _sync.SyncAsync(_root);

        // Assert
        Assert.Contains("file.txt", result.Conflicts);
        var current = Assert.IsType<FileNode>(Assert.Single(result.Database.Files));
        var previous = Assert.Single(current.History);
        Assert.NotEqual(Assert.Single(current.Checksums).Value, Assert.Single(previous.Checksums).Value);
    }

    [Fact]
    public async Task Sync_RejectsMalformedNestedDatabaseBeforeWritingRoot()
    {
        // Arrange
        var rootDb = Path.Combine(_root, JsonDatabase.FileName);
        _database.Write(rootDb, Root(), JsonStorageFormat.Formatted);
        var before = File.ReadAllText(rootDb);
        Directory.CreateDirectory(Path.Combine(_root, "nested"));
        File.WriteAllText(Path.Combine(_root, "nested", JsonDatabase.FileName), "{");

        // Act
        await Assert.ThrowsAsync<InvalidDataException>(() => _sync.SyncAsync(_root));

        // Assert
        Assert.Equal(before, File.ReadAllText(rootDb));
    }

    [Fact]
    public async Task Sync_SkipsSymlinksInsteadOfReadingOutsideRoot()
    {
        if (OperatingSystem.IsWindows()) return;

        // Arrange
        var outside = Path.Combine(_root, "..", ".sync-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            File.WriteAllText(Path.Combine(outside, "outside.txt"), "outside");
            Directory.CreateSymbolicLink(Path.Combine(_root, "link"), outside);

            // Act
            var result = await _sync.SyncAsync(_root);

            // Assert
            Assert.Empty(result.Database.Files);
            Assert.Equal("outside", File.ReadAllText(Path.Combine(outside, "outside.txt")));
        }
        finally
        {
            Directory.Delete(outside, true);
        }
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"type\":\"folder\",\"name\":\"root\",\"files\":[{\"type\":\"folder\",\"name\":\"../escape\",\"files\":[]}]}")]
    [InlineData("{\"type\":\"folder\",\"name\":\"root\",\"files\":[{\"type\":\"unknown\",\"name\":\"x\"}]}")]
    [InlineData("{\"type\":\"folder\",\"name\":\"root\",\"files\":[{\"type\":\"file\",\"name\":\"x\"}]}")]
    public async Task Sync_RejectsMalformedDatabasesWithoutOverwritingThem(string json)
    {
        // Arrange
        var path = Path.Combine(_root, JsonDatabase.FileName);
        File.WriteAllText(path, json);

        // Act
        await Assert.ThrowsAsync<InvalidDataException>(() => _sync.SyncAsync(_root));

        // Assert
        Assert.Equal(json, File.ReadAllText(path));
    }

    [Fact]
    public void Read_HandlesMissingChecksumAndHistoryProperties()
    {
        // Arrange
        var path = Path.Combine(_root, JsonDatabase.FileName);
        File.WriteAllText(path, """{"type":"folder","name":"root","files":[{"name":"old.txt","size":12}]}""");

        // Act
        var file = Assert.IsType<FileNode>(Assert.Single(_database.Read(path).Files));

        // Assert
        Assert.Empty(file.Checksums);
        Assert.Empty(file.History);
    }

    private string Write(string relative, string contents)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
        return path;
    }

    private static DatabaseRoot Root(params DatabaseNode[] nodes) => new("folder", "root", nodes);
    private static FileMetadata Metadata(string name, string checksum, long size) =>
        new(name, null, null, size, new[] { new Checksum("SHA-256", checksum) });
}
