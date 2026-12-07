using FileVersionKeeper.Core;

namespace FileVersionKeeper.Tests;

public sealed class SizeReductionPolicyTests
{
    [Fact]
    public void Passes_WhenReductionMeetsThreshold()
    {
        // Arrange
        var policy = new SizeReductionPolicy();

        // Act
        var result = policy.Passes(1000, 750, 25);

        // Assert
        Assert.True(result);
    }

    [Fact]
    public void Passes_WhenReductionIsBelowThreshold()
    {
        // Arrange
        var policy = new SizeReductionPolicy();

        // Act
        var result = policy.Passes(1000, 800, 25);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public void Evaluate_RequiresVerificationBeforeApproval()
    {
        // Arrange
        var policy = new SizeReductionPolicy();

        // Act
        var result = policy.Evaluate(1000, 700, 20, verificationPassed: false, autoDeleteEnabled: true);

        // Assert
        Assert.False(result.Passed);
        Assert.True(result.SizePassed);
        Assert.False(result.VerificationPassed);
    }

    [Fact]
    public void Passes_WhenOriginalSizeIsZero()
    {
        // Arrange
        var policy = new SizeReductionPolicy();

        // Act
        var result = policy.Passes(0, 0, 0);

        // Assert
        Assert.False(result);
    }
}
