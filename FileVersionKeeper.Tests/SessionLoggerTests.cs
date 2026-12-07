using FileVersionKeeper.Core;

namespace FileVersionKeeper.Tests;

public sealed class SessionLoggerTests : IDisposable
{
    private readonly string _root = Path.Combine(Environment.CurrentDirectory, $"log-test-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public void SessionsHaveUniqueFilesMatchingConsole()
    {
        // Arrange
        using var firstConsole = new StringWriter();
        using var secondConsole = new StringWriter();
        using var first = new SessionLogger(_root, firstConsole);
        using var second = new SessionLogger(_root, secondConsole);

        // Act
        first.Write("Diagnostic one.");
        second.Write("Diagnostic two.");

        // Assert
        Assert.NotEqual(first.LogPath, second.LogPath);
        Assert.Equal(firstConsole.ToString(), File.ReadAllText(first.LogPath));
        Assert.Equal(secondConsole.ToString(), File.ReadAllText(second.LogPath));
    }

    [Fact]
    public void OutcomeLogsGatesWithoutUntrustedContents()
    {
        // Arrange
        using var console = new StringWriter();
        using var logger = new SessionLogger(_root, console);
        var processing = new ProcessingResult(true, "secret-path", "secret-output", 0);
        var verification = new VerificationResult(true, "method", "secret-evidence", null);
        var decision = new ProcessingDecision(true, true, true, true, "secret-reason");
        var outcome = new FileProcessingOutcome("secret-input", "secret-path", true, true,
            "secret-message", processing, verification, decision);

        // Act
        logger.WriteOutcome(outcome);

        // Assert
        var log = File.ReadAllText(logger.LogPath);
        Assert.Contains("processor passed (exit 0)", log);
        Assert.Contains("verification passed", log);
        Assert.Contains("size passed", log);
        Assert.Contains("original deleted", log);
        Assert.DoesNotContain("secret", log);
        Assert.Equal(console.ToString(), log);
    }
}
