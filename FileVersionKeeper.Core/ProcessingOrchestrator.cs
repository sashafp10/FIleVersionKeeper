namespace FileVersionKeeper.Core;

public sealed record ProcessingBatchRequest(
    string RootPath, string InputPath, decimal RequiredReductionPercent, bool AutoDelete,
    string? Resolution = null, string? Codec = null, string? Container = null,
    bool HardwareAcceleration = false, double Quality = 22, bool AllowUpscaling = false,
    LocationInfo? OriginalLocation = null, JsonStorageFormat DatabaseFormat = JsonStorageFormat.Compact,
    IReadOnlyList<string>? ChecksumAlgorithms = null);

public sealed record FileProcessingOutcome(
    string InputPath, string? OutputPath, bool Success, bool OriginalDeleted, string Message,
    ProcessingResult? Processing = null, VerificationResult? Verification = null,
    ProcessingDecision? Decision = null);

public interface IProcessingDatabaseStorage
{
    DatabaseRoot Load(string rootPath);
    void Save(string rootPath, DatabaseRoot database, JsonStorageFormat format);
}

public sealed class ProcessingDatabaseStorage : IProcessingDatabaseStorage
{
    private readonly JsonDatabase _database = new();

    public DatabaseRoot Load(string rootPath)
    {
        var path = Path.Combine(rootPath, JsonDatabase.FileName);
        if (new FileInfo(path).LinkTarget is not null)
            throw new InvalidDataException("The root database cannot be a symbolic link.");
        return File.Exists(path) ? _database.Read(path)
            : new DatabaseRoot("folder", new DirectoryInfo(rootPath).Name, Array.Empty<DatabaseNode>());
    }

    public void Save(string rootPath, DatabaseRoot database, JsonStorageFormat format)
    {
        var path = Path.Combine(rootPath, JsonDatabase.FileName);
        if (new FileInfo(path).LinkTarget is not null)
            throw new InvalidDataException("The root database cannot be a symbolic link.");
        _database.Write(path, database, format);
    }
}

public sealed class ProcessingOrchestrator
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mkv", ".mp4", ".mov", ".avi", ".webm", ".mpeg", ".mpg", ".m4v", ".wmv", ".ts" };
    private readonly IVideoProcessor _processor;
    private readonly IVideoVerifier _verifier;
    private readonly IProcessingDatabaseStorage _storage;
    private readonly SizeReductionPolicy _policy = new();

    public ProcessingOrchestrator(IVideoProcessor processor, IVideoVerifier verifier,
        IProcessingDatabaseStorage? storage = null)
    {
        _processor = processor ?? throw new ArgumentNullException(nameof(processor));
        _verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
        _storage = storage ?? new ProcessingDatabaseStorage();
    }

    public async Task<IReadOnlyList<FileProcessingOutcome>> ProcessAsync(ProcessingBatchRequest request,
        IProgress<FileProcessingOutcome>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.RequiredReductionPercent is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(request), "Reduction must be between 0 and 100 percent.");
        var algorithms = SyncChecksums.Validate(request.ChecksumAlgorithms);
        var root = Path.GetFullPath(request.RootPath);
        var input = Path.GetFullPath(request.InputPath);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        EnsureContained(root, root);
        EnsureContained(root, input);
        var outcomes = new List<FileProcessingOutcome>();
        var files = new List<string>();
        if (File.Exists(input))
        {
            if (!VideoExtensions.Contains(Path.GetExtension(input)))
                throw new ArgumentException("Selected input is not a supported video file.");
            files.Add(input);
        }
        else if (Directory.Exists(input))
            Discover(root, input, files, outcomes, progress, cancellationToken);
        else throw new FileNotFoundException("Selected input does not exist.", input);

        foreach (var file in files.OrderBy(x => x, PathComparer))
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileProcessingOutcome result;
            try { result = await ProcessFileAsync(root, file, request, algorithms, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex) { result = new(file, null, false, false, ex.Message); }
            outcomes.Add(result);
            progress?.Report(result);
        }
        return outcomes;
    }

    private async Task<FileProcessingOutcome> ProcessFileAsync(string root, string input, ProcessingBatchRequest request,
        string[] algorithms, CancellationToken token)
    {
        EnsureContained(root, input);
        var extension = request.Container?.Trim().Equals("mp4", StringComparison.OrdinalIgnoreCase) == true ? ".mp4" : ".mkv";
        var output = Path.Combine(Path.GetDirectoryName(input)!, Path.GetFileNameWithoutExtension(input) + ".processed" + extension);
        EnsureContained(root, output);
        if (File.Exists(output) || Directory.Exists(output) || new FileInfo(output).LinkTarget is not null)
            return new(input, output, false, false, "Output already exists; it was not overwritten.");

        var before = _storage.Load(root);
        var sourceRelative = Path.GetRelativePath(root, input);
        var outputRelative = Path.GetRelativePath(root, output);
        if (Find(before.Files, outputRelative.Split(Path.DirectorySeparatorChar), 0) is not null)
            return new(input, output, false, false, "Output path already exists in the database.");
        var sourceEntry = Find(before.Files, sourceRelative.Split(Path.DirectorySeparatorChar), 0);
        if (sourceEntry is not null and not FileNode)
            return new(input, output, false, false, "Input path conflicts with a database folder.");
        var old = sourceEntry as FileNode;
        var source = await ReadMetadataAsync(input, algorithms, token);
        var history = old?.History.ToList() ?? new List<FileMetadata>();
        if (old is not null && !ChecksumCalculator.IdentityMatches(source, ToMetadata(old)))
            history.Add(ToMetadata(old));

        var processing = await _processor.ProcessAsync(new ProcessingRequest(input, output, request.Resolution,
            request.Codec, request.Container, request.HardwareAcceleration, request.Quality, request.AllowUpscaling),
            cancellationToken: token);
        if (!processing.Success || !PathComparer.Equals(Path.GetFullPath(processing.OutputPath), output))
            return new(input, output, false, false, $"Processing failed: {processing.Log}", processing);
        EnsureContained(root, output);
        if (!File.Exists(output) || new FileInfo(output).Length == 0)
            return new(input, output, false, false, "Processor produced no non-empty output.", processing);
        var processed = await ReadMetadataAsync(output, algorithms, token);
        var verification = await _verifier.VerifyAsync(input, output, token);
        if (!verification.Passed)
            return new(input, output, false, false, $"Verification failed: {verification.Details ?? verification.Evidence}", processing, verification);
        var decision = _policy.Evaluate(source.Size, processed.Size, request.RequiredReductionPercent, true, request.AutoDelete);
        if (!decision.SizePassed)
            return new(input, output, false, false, decision.Reason, processing, verification, decision);

        // Verify that the exact bytes approved by the verifier are still present before persistence/deletion.
        EnsureContained(root, input);
        EnsureContained(root, output);
        var sourceAfter = await ReadMetadataAsync(input, algorithms, token);
        var processedAfter = await ReadMetadataAsync(output, algorithms, token);
        if (!SameSnapshot(source, sourceAfter) || !SameSnapshot(processed, processedAfter))
            return new(input, output, false, false, "Input or output changed during processing or verification.", processing, verification, decision);
        token.ThrowIfCancellationRequested();

        var sourceNode = ToNode(source, history);
        var outputNode = ToNode(processed, Array.Empty<FileMetadata>());
        if (!request.AutoDelete)
        {
            var retained = Set(before, sourceRelative, sourceNode);
            retained = Set(retained, outputRelative, outputNode);
            _storage.Save(root, retained, request.DatabaseFormat);
            return new(input, output, true, false, "Verification and size checks passed; original retained.", processing, verification, decision);
        }

        var removal = source with
        {
            RemovingDate = DateTimeOffset.UtcNow.ToString("O"),
            Location = request.OriginalLocation ?? new LocationInfo("local", Environment.OSVersion.Platform.ToString(), input)
        };
        history.Add(removal);
        var updated = Set(before, sourceRelative, null);
        updated = Set(updated, outputRelative, ToNode(processed, history));

        // Move to a sibling first, so database failures can restore the original without copying it.
        var staged = input + ".fvk-" + Guid.NewGuid().ToString("N") + ".pending";
        File.Move(input, staged);
        var saved = false;
        try
        {
            _storage.Save(root, updated, request.DatabaseFormat);
            saved = true;
            EnsureContained(root, staged);
            EnsureContained(root, output);
            var stagedCheck = await ReadMetadataAsync(staged, algorithms, CancellationToken.None);
            var outputCheck = await ReadMetadataAsync(output, algorithms, CancellationToken.None);
            if (!SameSnapshot(source, stagedCheck) || !SameSnapshot(processed, outputCheck))
                throw new IOException("Input or output changed before deletion.");
            File.Delete(staged);
        }
        catch (Exception ex)
        {
            var errors = new List<string> { ex.Message };
            if (saved)
            {
                try { _storage.Save(root, before, request.DatabaseFormat); }
                catch (Exception rollback) { errors.Add("Database rollback failed: " + rollback.Message); }
            }
            try { File.Move(staged, input); }
            catch (Exception restore) { errors.Add($"Original remains at '{staged}': {restore.Message}"); }
            return new(input, output, false, false, string.Join(" ", errors), processing, verification, decision);
        }
        return new(input, output, true, true, "Verified replacement recorded; original deleted.", processing, verification, decision);
    }

    private static async Task<FileMetadata> ReadMetadataAsync(string path, string[] algorithms, CancellationToken token)
    {
        var info = new FileInfo(path);
        var size = info.Length;
        var modified = info.LastWriteTimeUtc;
        var checksums = await SyncChecksums.CalculateAsync(path, algorithms, token);
        info.Refresh();
        if (!info.Exists || info.Length != size || info.LastWriteTimeUtc != modified)
            throw new IOException($"File changed while checksumming: {path}");
        return new(info.Name, info.CreationTimeUtc.ToString("O"), null, size, checksums);
    }

    private static FileMetadata ToMetadata(FileNode node) =>
        new(node.Name, node.CreationDate, node.RemovingDate, node.Size, node.Checksums, node.Location, node.InferredChecksums);

    private static bool SameSnapshot(FileMetadata left, FileMetadata right) =>
        left.Size == right.Size && left.Checksums.SequenceEqual(right.Checksums);

    private static FileNode ToNode(FileMetadata metadata, IReadOnlyList<FileMetadata> history) =>
        new("file", metadata.Name, metadata.Checksums, metadata.Size, metadata.CreationDate,
            metadata.RemovingDate, metadata.Location, history, metadata.InferredChecksums);

    private static DatabaseNode? Find(IReadOnlyList<DatabaseNode> nodes, string[] parts, int index)
    {
        var node = nodes.FirstOrDefault(n => PathComparer.Equals(n is FileNode f ? f.Name : ((FolderNode)n).Name, parts[index]));
        if (index == parts.Length - 1) return node;
        if (node is FileNode) throw new InvalidDataException("Database path conflicts with a file.");
        return node is FolderNode folder ? Find(folder.Files, parts, index + 1) : null;
    }

    private static DatabaseRoot Set(DatabaseRoot root, string relative, FileNode? file) =>
        root with { Files = SetChildren(root.Files, relative.Split(Path.DirectorySeparatorChar), 0, file) };

    private static IReadOnlyList<DatabaseNode> SetChildren(IReadOnlyList<DatabaseNode> nodes, string[] parts, int index, FileNode? file)
    {
        var list = nodes.ToList();
        var position = list.FindIndex(n => PathComparer.Equals(n is FileNode f ? f.Name : ((FolderNode)n).Name, parts[index]));
        if (index == parts.Length - 1)
        {
            if (position >= 0) list.RemoveAt(position);
            if (file is not null) list.Add(file);
        }
        else
        {
            if (position >= 0 && list[position] is not FolderNode) throw new InvalidDataException("Database path conflicts with a file.");
            var folder = position < 0 ? new FolderNode("folder", parts[index], Array.Empty<DatabaseNode>()) : (FolderNode)list[position];
            var updated = folder with { Files = SetChildren(folder.Files, parts, index + 1, file) };
            if (position < 0) list.Add(updated); else list[position] = updated;
        }
        return list;
    }

    private static void EnsureContained(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("Input and output must be inside the selected root.");
        var current = root;
        if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Symbolic links are not allowed in processing paths.");
        if (relative == ".") return;
        foreach (var part in relative.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            if ((File.Exists(current) || Directory.Exists(current) || new FileInfo(current).LinkTarget is not null) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Symbolic links are not allowed in processing paths: {current}");
        }
    }

    private static void Discover(string root, string directory, List<string> files, List<FileProcessingOutcome> outcomes,
        IProgress<FileProcessingOutcome>? progress, CancellationToken token)
    {
        try
        {
            EnsureContained(root, directory);
            foreach (var entry in Directory.GetFileSystemEntries(directory))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0) continue;
                    if (Directory.Exists(entry)) Discover(root, entry, files, outcomes, progress, token);
                    else if (VideoExtensions.Contains(Path.GetExtension(entry))) files.Add(entry);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    var result = new FileProcessingOutcome(entry, null, false, false, ex.Message);
                    outcomes.Add(result);
                    progress?.Report(result);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var result = new FileProcessingOutcome(directory, null, false, false, ex.Message);
            outcomes.Add(result);
            progress?.Report(result);
        }
    }
}
