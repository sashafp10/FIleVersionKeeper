using FileVersionKeeper.Core;

namespace FileVersionKeeper.Tests;

public sealed class ChecksumIdentityTests
{
    [Fact]
    public void IdentityMatches_WhenSizeAndChecksumMatch()
    {
        // Arrange
        var left = CreateMetadata("abc");
        var right = CreateMetadata("abc");

        // Act
        var result = ChecksumCalculator.IdentityMatches(left, right);

        // Assert
        Assert.True(result);
    }

    [Fact]
    public void IdentityMatches_WhenSizeDiffers()
    {
        // Arrange
        var left = CreateMetadata("abc");
        var right = left with { Size = 999 };

        // Act
        var result = ChecksumCalculator.IdentityMatches(left, right);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public void IdentityMatches_WhenChecksumDiffers()
    {
        // Arrange
        var left = CreateMetadata("abc");
        var right = CreateMetadata("def");

        // Act
        var result = ChecksumCalculator.IdentityMatches(left, right);

        // Assert
        Assert.False(result);
    }

    private static FileMetadata CreateMetadata(string checksum) =>
        new("video.mp4", null, null, 100,
            new[] { new Checksum("SHA-256", checksum) });
}
