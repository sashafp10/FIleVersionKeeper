namespace FileVersionKeeper.Core;

public sealed class SessionLogger : IDisposable
{
    private readonly StreamWriter _writer;
    private readonly TextWriter _console;
    private readonly object _gate = new();

    public SessionLogger(string logDirectory, TextWriter? console = null)
    {
        Directory.CreateDirectory(logDirectory);
        var fileName = $"session-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.log";
        LogPath = Path.Combine(logDirectory, fileName);
        _console = console ?? Console.Out;
        _writer = new StreamWriter(new FileStream(LogPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        {
            AutoFlush = true
        };
        Write("Session started.");
    }

    public string LogPath { get; }

    public void Write(string message)
    {
        lock (_gate)
        {
            var line = $"{DateTimeOffset.Now:O} {message}";
            _writer.WriteLine(line);
            _console.WriteLine(line);
        }
    }

    public void WriteOutcome(FileProcessingOutcome outcome)
    {
        var processing = outcome.Processing is null ? "not completed"
            : $"{(outcome.Processing.Success ? "passed" : "failed")} (exit {outcome.Processing.ExitCode})";
        var verification = outcome.Verification is null ? "not completed"
            : outcome.Verification.Passed ? "passed" : "failed";
        var size = outcome.Decision is null ? "not evaluated"
            : outcome.Decision.SizePassed ? "passed" : "failed";
        Write($"File outcome: {(outcome.Success ? "success" : "failure")}; processor {processing}; " +
              $"verification {verification}; size {size}; original {(outcome.OriginalDeleted ? "deleted" : "retained")}.");
    }

    public void Dispose()
    {
        lock (_gate) { _writer.Dispose(); }
    }
}
