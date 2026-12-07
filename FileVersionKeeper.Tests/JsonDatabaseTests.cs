using FileVersionKeeper.Core;

namespace FileVersionKeeper.Tests;

public sealed class JsonDatabaseTests
{
    [Theory]
    [InlineData(JsonStorageFormat.Compact)]
    [InlineData(JsonStorageFormat.Formatted)]
    public void RoundTrip_PreservesDatabaseInBothFormats(JsonStorageFormat format)
    {
        // Arrange
        var database = new JsonDatabase();
        var path = Path.Combine(Path.GetTempPath(), $"file-version-keeper-{Guid.NewGuid():N}.json");
        var root = new DatabaseRoot(
            "folder",
            "root",
            new object[]
            {
                new FileNode(
                    "file",
                    "video.mp4",
                    new[] { new Checksum("SHA-256", "abc123") },
                    1234,
                    "2026-12-07T00:00:00Z",
                    null,
                    null,
                    Array.Empty<FileMetadata>())
            });

        try
        {
            // Act
            database.Write(path, root, format);
            var restored = database.Read(path);

            // Assert
            Assert.Equal("root", restored.Name);
            Assert.Single(restored.Files);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Read_AutomaticallyAcceptsFormattedJson()
    {
        // Arrange
        var database = new JsonDatabase();
        var path = Path.Combine(Path.GetTempPath(), $"file-version-keeper-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """
        {
          "type": "folder",
          "name": "root",
          "files": []
        }
        """);

        try
        {
            // Act
            var restored = database.Read(path);

            // Assert
            Assert.Equal("folder", restored.Type);
            Assert.Empty(restored.Files);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
