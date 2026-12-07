using System.Diagnostics;
using FileVersionKeeper.Core;

namespace FileVersionKeeper.Tests;

public sealed class ProcessRunnerTests
{
    [Fact]
    public async Task PassesSpecialCharactersWithoutShellInterpretation()
    {
        if (OperatingSystem.IsWindows()) return;
        // Arrange
        var runner = new ProcessRunner();
        var value = "spaces ; $(not-a-command) ' &";

        // Act
        var result = await runner.RunAsync("/usr/bin/printf", ["%s", value]);

        // Assert
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(value, result.StandardOutput);
    }

    [Fact]
    public async Task CancellationTerminatesRunningProcess()
    {
        if (OperatingSystem.IsWindows()) return;
        // Arrange
        var directory = Path.Combine(Environment.CurrentDirectory, "process-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var marker = Path.Combine(directory, "pid");
        using var cts = new CancellationTokenSource();
        try
        {
            var runner = new ProcessRunner();
            var task = runner.RunAsync("/bin/sh", ["-c", "echo $$ > \"$1\"; exec sleep 30", "sh", marker], cts.Token);
            for (var i = 0; i < 100 && !File.Exists(marker); i++) await Task.Delay(20);
            Assert.True(File.Exists(marker), "Child process did not start.");
            var pid = int.Parse(await File.ReadAllTextAsync(marker));

            // Act
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);

            // Assert
            Assert.Throws<ArgumentException>(() => Process.GetProcessById(pid));
        }
        finally
        {
            cts.Cancel();
            Directory.Delete(directory, true);
        }
    }
}
