namespace FileVersionKeeper.Core;

public sealed class SessionLogger : IDisposable
{
    private readonly StreamWriter _writer;

    public SessionLogger(string logDirectory)
    {
        Directory.CreateDirectory(logDirectory);
        var fileName = $"session-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.log";
        LogPath = Path.Combine(logDirectory, fileName);
        _writer = new StreamWriter(LogPath, append: false)
        {
            AutoFlush = true
        };
    }

    public string LogPath { get; }

    public void Write(string message)
    {
        var line = $"{DateTimeOffset.Now:O} {message}";
        _writer.WriteLine(line);
        Console.WriteLine(line);
    }

    public void Dispose() => _writer.Dispose();
}
