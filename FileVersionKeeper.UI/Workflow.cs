using System.Text.Json;
using System.Text.Json.Serialization;
using System.Globalization;
using FileVersionKeeper.Core;

namespace FileVersionKeeper.UI;

public sealed record UiSettings
{
    public string Root { get; init; } = "";
    public string Scope { get; init; } = "";
    public int Processor { get; init; }
    public int Container { get; init; }
    public int Codec { get; init; }
    public int Resolution { get; init; }
    public int Verifier { get; init; }
    public int JsonFormat { get; init; }
    public bool Hardware { get; init; }
    public string Quality { get; init; } = "22";
    public string Percentage { get; init; } = "50";
    public string Reduction { get; init; } = "10";
    public string Match { get; init; } = "92";
    public string HandBrake { get; init; } = "HandBrakeCLI";
    public string Ffmpeg { get; init; } = "ffmpeg";
    public string Ffprobe { get; init; } = "ffprobe";
    public string OllamaEndpoint { get; init; } = "http://localhost:11434";
    public string OllamaModel { get; init; } = "llava";
    public string Checksums { get; init; } = "SHA-256";
}

public sealed class UiSettingsStore(string path)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public UiSettings Load()
    {
        string json;
        try { json = File.ReadAllText(path); }
        catch (FileNotFoundException) { return new UiSettings(); }
        catch (DirectoryNotFoundException) { return new UiSettings(); }
        var settings = JsonSerializer.Deserialize<UiSettings>(json, Options) ?? throw new InvalidDataException("Settings are empty.");
        Validate(settings);
        return settings;
    }

    public void Save(UiSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Validate(settings);
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        var staging = Path.Combine(directory, $".settings-{Guid.NewGuid():N}.pending");
        try
        {
            File.WriteAllText(staging, JsonSerializer.Serialize(settings, Options));
            File.Move(staging, path, true);
        }
        finally { if (File.Exists(staging)) File.Delete(staging); }
    }

    private static void Validate(UiSettings settings)
    {
        if (typeof(UiSettings).GetProperties().Any(p => p.PropertyType == typeof(string) && p.GetValue(settings) is null) ||
            settings.Processor is < 0 or > 1 || settings.Verifier is < 0 or > 1 ||
            settings.Container is < 0 or > 1 || settings.Codec is < 0 or > 1 ||
            settings.Resolution is < 0 or > 3 || settings.JsonFormat is < 0 or > 1)
            throw new InvalidDataException("Settings contain invalid or null values.");
    }
}

public sealed record ResolutionPreview(string Path, VideoInfo Source, ResolutionAssessment Target);

public static class Workflow
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mkv", ".mp4", ".mov", ".avi", ".webm", ".mpeg", ".mpg", ".m4v", ".wmv", ".ts" };

    public static string ValidateScope(string root, string scope)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            throw new ArgumentException("Select an existing root folder.");
        root = Path.GetFullPath(root);
        var input = string.IsNullOrWhiteSpace(scope) ? root : Path.GetFullPath(scope);
        var relative = Path.GetRelativePath(root, input);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("The selected input must be inside the root folder.");
        if (!File.Exists(input) && !Directory.Exists(input))
            throw new ArgumentException("The selected input does not exist.");
        var current = root;
        if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            throw new ArgumentException("The root cannot be a symbolic link.");
        if (relative != ".")
            foreach (var part in relative.Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, part);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new ArgumentException("Input paths cannot contain symbolic links.");
            }
        return input;
    }

    public static async Task<IReadOnlyList<ResolutionPreview>> PreviewAsync(
        string root, string scope, string resolution, IMediaProbe probe, CancellationToken token)
    {
        var input = ValidateScope(root, scope);
        var files = new List<string>();
        if (File.Exists(input))
        {
            if (!Extensions.Contains(Path.GetExtension(input))) throw new ArgumentException("Select a supported video file.");
            files.Add(input);
        }
        else
        {
            var pending = new Stack<string>();
            pending.Push(input);
            while (pending.TryPop(out var folder))
            {
                token.ThrowIfCancellationRequested();
                foreach (var path in Directory.EnumerateFileSystemEntries(folder))
                {
                    token.ThrowIfCancellationRequested();
                    var attributes = File.GetAttributes(path);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if ((attributes & FileAttributes.Directory) != 0) pending.Push(path);
                    else if (Extensions.Contains(Path.GetExtension(path))) files.Add(path);
                }
            }
        }
        var previews = new List<ResolutionPreview>();
        foreach (var file in files.OrderBy(x => x, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var info = await probe.ProbeAsync(file, token);
                previews.Add(new(file, info, VideoResolution.Assess(info, resolution)));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { throw new InvalidOperationException($"Could not preview '{file}': {ex.Message}. No files were processed.", ex); }
        }
        return previews;
    }

    public static ProcessingBatchRequest CreateRequest(UiSettings settings, bool autoDelete, bool allowUpscaling)
    {
        var input = ValidateScope(settings.Root, settings.Scope);
        if (!decimal.TryParse(settings.Reduction, NumberStyles.Number, CultureInfo.InvariantCulture, out var reduction) || reduction is < 0 or > 100)
            throw new ArgumentException("Reduction must be between 0 and 100.");
        if (!double.TryParse(settings.Quality, NumberStyles.Float, CultureInfo.InvariantCulture, out var quality) || !double.IsFinite(quality) || quality is < 0 or > 51)
            throw new ArgumentException("Quality must be between 0 and 51.");
        if (settings.Processor == 1 && settings.Hardware && (quality < 1 || quality != Math.Truncate(quality)))
            throw new ArgumentException("FFmpeg QSV quality must be a whole number between 1 and 51.");
        if (settings.Processor is < 0 or > 1 || settings.Verifier is < 0 or > 1 ||
            settings.Container is < 0 or > 1 || settings.Codec is < 0 or > 1 ||
            settings.Resolution is < 0 or > 3 || settings.JsonFormat is < 0 or > 1)
            throw new ArgumentException("Invalid saved option. Select valid options.");
        if (new[] { settings.HandBrake, settings.Ffmpeg, settings.Ffprobe }.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Executable paths cannot be empty.");
        var resolution = settings.Resolution switch
        {
            0 => "Same as original",
            1 when decimal.TryParse(settings.Percentage, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var percent) && percent is > 0 and <= 400
                => percent.ToString(CultureInfo.InvariantCulture) + "%",
            1 => throw new ArgumentException("Resolution percentage must be greater than 0 and at most 400."),
            2 => "2K",
            _ => "4K"
        };
        var algorithms = Algorithms(settings);
        return new(settings.Root, input, reduction, autoDelete,
            resolution,
            settings.Codec == 0 ? "h264" : "h265", settings.Container == 0 ? "mkv" : "mp4",
            settings.Hardware, quality, allowUpscaling, DatabaseFormat: Format(settings), ChecksumAlgorithms: algorithms);
    }

    public static string[] Algorithms(UiSettings settings)
    {
        var algorithms = settings.Checksums.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var valid = new[] { "SHA-256", "SHA-512", "SHA-1", "MD5" };
        if (algorithms.Length == 0 || algorithms.Any(a => !valid.Contains(a, StringComparer.OrdinalIgnoreCase)))
            throw new ArgumentException("Choose supported checksum algorithms: SHA-256, SHA-512, SHA-1, MD5.");
        return algorithms;
    }

    public static JsonStorageFormat Format(UiSettings settings) => settings.JsonFormat switch
    {
        0 => JsonStorageFormat.Compact,
        1 => JsonStorageFormat.Formatted,
        _ => throw new ArgumentException("Select a valid database format.")
    };

    public static async Task<IReadOnlyList<FileProcessingOutcome>> RunAsync(UiSettings settings,
        ProcessingBatchRequest request, IProgress<FileProcessingOutcome> progress, CancellationToken token,
        IVideoProcessor? processor = null, IVideoVerifier? verifier = null, SessionLogger? logger = null)
    {
        logger?.Write($"Processing started: processor {(settings.Processor == 0 ? "HandBrakeCLI" : "FFmpeg")}; " +
                      $"verifier {(settings.Verifier == 0 ? "algorithmic" : "Ollama")}; " +
                      $"required reduction {request.RequiredReductionPercent}%; auto-delete {(request.AutoDelete ? "enabled" : "disabled")}.");
        try
        {
            var probe = new FfprobeMediaProbe(settings.Ffprobe);
            processor ??= settings.Processor == 0
                ? ExternalVideoProcessor.HandBrakeCli(settings.HandBrake, probe: probe)
                : ExternalVideoProcessor.Ffmpeg(settings.Ffmpeg, probe: probe);
            using var http = new HttpClient();
            if (verifier is null && settings.Verifier == 0)
            {
                if (!double.TryParse(settings.Match, NumberStyles.Float, CultureInfo.InvariantCulture, out var match) || !double.IsFinite(match) || match is < 0 or > 100)
                    throw new ArgumentException("Algorithmic minimum match must be between 0 and 100.");
                verifier = new FfmpegFrameVerifier(settings.Ffmpeg, settings.Ffprobe, match, probe: probe);
            }
            else if (verifier is null) verifier = new OllamaVideoVerifier(http, settings.OllamaEndpoint, settings.OllamaModel, settings.Ffmpeg, settings.Ffprobe, probe: probe);
            var orchestrator = new ProcessingOrchestrator(processor, verifier);
            var results = await Task.Run(() => orchestrator.ProcessAsync(request, new OutcomeProgress(progress, logger), token), token);
            logger?.Write($"Processing completed: {results.Count} results, {results.Count(r => !r.Success)} failed.");
            return results;
        }
        catch (OperationCanceledException) { logger?.Write("Processing cancelled."); throw; }
        catch (Exception ex) { logger?.Write($"Processing failed ({ex.GetType().Name})."); throw; }
    }

    private sealed class OutcomeProgress(IProgress<FileProcessingOutcome> progress, SessionLogger? logger) : IProgress<FileProcessingOutcome>
    {
        public void Report(FileProcessingOutcome value)
        {
            logger?.WriteOutcome(value);
            progress.Report(value);
        }
    }

    public static async Task<SyncResult> SyncAsync(UiSettings settings, CancellationToken token, SessionLogger? logger = null)
    {
        logger?.Write("Synchronization started.");
        try
        {
            ValidateScope(settings.Root, "");
            var algorithms = Algorithms(settings);
            var result = await Task.Run(() => new FolderSyncService().SyncAsync(settings.Root, Format(settings), token, algorithms), token);
            logger?.Write($"Synchronization completed: {result.Added.Count} added, {result.Moved.Count} moved, {result.Missing.Count} missing, {result.Incomplete.Count} incomplete, {result.Conflicts.Count} conflicts.");
            return result;
        }
        catch (OperationCanceledException) { logger?.Write("Synchronization cancelled."); throw; }
        catch (Exception ex) { logger?.Write($"Synchronization failed ({ex.GetType().Name})."); throw; }
    }
}
