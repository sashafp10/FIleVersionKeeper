using System.Text.Json;

namespace FileVersionKeeper.Core;

public sealed record SyncResult(
    DatabaseRoot Database,
    IReadOnlyList<string> Added,
    IReadOnlyList<string> Moved,
    IReadOnlyList<string> Missing,
    IReadOnlyList<string> Incomplete,
    IReadOnlyList<string> Conflicts);

public sealed class FolderSyncService
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly JsonDatabase _database = new();
    public async Task<SyncResult> SyncAsync(string rootPath, JsonStorageFormat format = JsonStorageFormat.Compact,
        CancellationToken cancellationToken = default, IReadOnlyList<string>? checksumAlgorithms = null)
    {
        var algorithms = SyncChecksums.Validate(checksumAlgorithms);
        var root = Path.GetFullPath(rootPath);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The selected root cannot be a symbolic link.");

        var diskFiles = new List<string>();
        var databases = new List<string>();
        var folders = new HashSet<string>(PathComparer);
        Scan(root, root, diskFiles, databases, folders, cancellationToken);
        var rootDatabase = Path.Combine(root, JsonDatabase.FileName);
        var entries = new Dictionary<string, FileNode>(PathComparer);
        var conflicts = new List<string>();

        foreach (var path in databases.OrderBy(p => PathComparer.Equals(p, rootDatabase) ? 0 : 1).ThenBy(p => p, PathComparer))
        {
            var db = _database.Read(path);
            var prefix = Path.GetRelativePath(root, Path.GetDirectoryName(path)!);
            if (prefix == ".") prefix = "";
            Flatten(db.Files, prefix, entries, folders, conflicts);
        }

        var physical = new Dictionary<string, FileNode>(PathComparer);
        foreach (var fullPath in diskFiles.OrderBy(p => p, PathComparer))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = new FileInfo(fullPath);
            var relative = Path.GetRelativePath(root, fullPath);
            var size = info.Length;
            var modified = info.LastWriteTimeUtc;
            // A newly discovered entry matches this file's name and size.
            var checksums = await SyncChecksums.CalculateAsync(fullPath, algorithms, cancellationToken);
            info.Refresh();
            if (!info.Exists || info.Length != size || info.LastWriteTimeUtc != modified)
                throw new IOException($"File changed during synchronization: {fullPath}");
            physical.Add(relative, new FileNode("file", info.Name, checksums, info.Length,
                info.CreationTimeUtc.ToString("O"), null, null, Array.Empty<FileMetadata>()));
        }

        // Recover incomplete records only when one matching-name-and-size file exists.
        var originallyIncomplete = entries.Where(pair => pair.Value.Checksums.Count == 0)
            .Select(pair => pair.Key).ToHashSet(PathComparer);
        foreach (var key in entries.Keys.ToArray())
        {
            var entry = entries[key];
            var current = Recover(ToMetadata(entry), physical, key);
            var history = entry.History.Select(h => Recover(h, physical, null)).ToArray();
            entries[key] = entry with { Checksums = current.Checksums, InferredChecksums = current.InferredChecksums, History = history };
        }

        var added = new List<string>();
        var moved = new List<string>();
        var unmatchedFiles = physical.Where(pair => !entries.ContainsKey(pair.Key)).ToArray();
        var unmatchedEntries = entries.Where(pair => !physical.ContainsKey(pair.Key) && !originallyIncomplete.Contains(pair.Key)).ToArray();
        foreach (var (path, file) in physical)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entries.TryGetValue(path, out var existing))
            {
                if (SameIdentity(existing, file))
                    entries[path] = Refresh(existing, file);
                else
                {
                    conflicts.Add(path);
                    entries[path] = Combine(file, existing);
                }
                continue;
            }

            var candidates = unmatchedEntries.Where(pair => SameIdentity(pair.Value, file)).Take(2).ToArray();
            if (candidates.Length == 1 &&
                unmatchedFiles.Where(pair => SameIdentity(pair.Value, file)).Take(2).Count() == 1)
            {
                entries.Remove(candidates[0].Key);
                entries[path] = Refresh(candidates[0].Value, file);
                moved.Add($"{candidates[0].Key} -> {path}");
            }
            else
            {
                entries[path] = file;
                added.Add(path);
            }
        }

        var missing = entries.Keys.Where(p => !physical.ContainsKey(p)).OrderBy(p => p, PathComparer).ToArray();
        var incomplete = new List<string>();
        foreach (var (path, entry) in entries.OrderBy(p => p.Key, PathComparer))
        {
            if (entry.Checksums.Count == 0) incomplete.Add(path);
            for (var i = 0; i < entry.History.Count; i++)
                if (entry.History[i].Checksums.Count == 0) incomplete.Add($"{path} (history {i + 1})");
        }

        var tree = BuildTree(entries, folders);
        var result = new DatabaseRoot("folder", new DirectoryInfo(root).Name, tree);
        cancellationToken.ThrowIfCancellationRequested();
        _database.Write(rootDatabase, result, format);
        return new SyncResult(result, added, moved, missing, incomplete, conflicts.Distinct(PathComparer).ToArray());
    }

    private static void Scan(string root, string directory, List<string> files, List<string> databases,
        HashSet<string> folders, CancellationToken token)
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            token.ThrowIfCancellationRequested();
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                if (Path.GetFileName(path).Equals(JsonDatabase.FileName, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Database cannot be a symbolic link: {path}");
                continue;
            }
            if ((attributes & FileAttributes.Directory) != 0)
            {
                folders.Add(Path.GetRelativePath(root, path));
                Scan(root, path, files, databases, folders, token);
            }
            else if (Path.GetFileName(path).Equals(JsonDatabase.FileName, StringComparison.OrdinalIgnoreCase))
                databases.Add(path);
            else
                files.Add(path);
        }
    }

    private static void Flatten(IReadOnlyList<DatabaseNode> nodes, string prefix, Dictionary<string, FileNode> entries,
        HashSet<string> folders, List<string> conflicts)
    {
        foreach (var node in nodes)
        {
            if (node is FolderNode folder)
            {
                var path = Path.Combine(prefix, folder.Name);
                folders.Add(path);
                Flatten(folder.Files, path, entries, folders, conflicts);
            }
            else if (node is FileNode file)
            {
                var path = Path.Combine(prefix, file.Name);
                if (entries.TryGetValue(path, out var existing))
                {
                    if (!SameIdentity(existing, file)) conflicts.Add(path);
                    entries[path] = Combine(existing, file);
                }
                else entries.Add(path, file);
            }
        }
    }

    private static FileMetadata Recover(FileMetadata entry, Dictionary<string, FileNode> physical, string? originalPath)
    {
        if (entry.Checksums.Count != 0) return entry;
        var matches = physical.Where(f => PathComparer.Equals(f.Value.Name, entry.Name) && f.Value.Size == entry.Size).Take(2).ToArray();
        if (matches.Length != 1) return entry with { InferredChecksums = null };
        return originalPath is not null && PathComparer.Equals(originalPath, matches[0].Key)
            ? entry with { Checksums = matches[0].Value.Checksums, InferredChecksums = null }
            : entry with { InferredChecksums = matches[0].Value.Checksums };
    }

    private static FileMetadata ToMetadata(FileNode file) =>
        new(file.Name, file.CreationDate, file.RemovingDate, file.Size, file.Checksums, file.Location, file.InferredChecksums);

    private static bool SameIdentity(FileNode left, FileNode right) =>
        ChecksumCalculator.IdentityMatches(ToMetadata(left), ToMetadata(right));

    private static FileNode Refresh(FileNode old, FileNode actual) =>
        old with { Name = actual.Name, Size = actual.Size, CreationDate = actual.CreationDate,
            RemovingDate = null, Checksums = MergeChecksums(old.Checksums, actual.Checksums) };

    private static IReadOnlyList<Checksum> MergeChecksums(IReadOnlyList<Checksum> left, IReadOnlyList<Checksum> right) =>
        left.Concat(right).DistinctBy(c => (c.Type.ToUpperInvariant(), c.Value.ToUpperInvariant())).ToArray();

    private static FileNode Combine(FileNode preferred, FileNode other)
    {
        var same = SameIdentity(preferred, other);
        var history = preferred.History.Concat(other.History);
        if (!same || JsonSerializer.Serialize(ToMetadata(preferred)) != JsonSerializer.Serialize(ToMetadata(other)))
            history = history.Append(ToMetadata(other));
        return preferred with
        {
            Checksums = same ? MergeChecksums(preferred.Checksums, other.Checksums) : preferred.Checksums,
            History = history.DistinctBy(h => JsonSerializer.Serialize(h)).ToArray()
        };
    }

    private static IReadOnlyList<DatabaseNode> BuildTree(Dictionary<string, FileNode> entries, HashSet<string> folders)
    {
        foreach (var path in entries.Keys)
        {
            var parent = Path.GetDirectoryName(path);
            while (!string.IsNullOrEmpty(parent))
            {
                folders.Add(parent);
                parent = Path.GetDirectoryName(parent);
            }
        }
        if (entries.Keys.Any(folders.Contains))
            throw new InvalidDataException("A database file and folder occupy the same path.");
        var foldersByParent = folders.ToLookup(f => Path.GetDirectoryName(f) ?? "", PathComparer);
        var filesByParent = entries.ToLookup(e => Path.GetDirectoryName(e.Key) ?? "", PathComparer);
        return Children("");

        IReadOnlyList<DatabaseNode> Children(string parent)
        {
            var children = new List<DatabaseNode>();
            foreach (var folder in foldersByParent[parent].OrderBy(f => f, PathComparer))
                children.Add(new FolderNode("folder", Path.GetFileName(folder), Children(folder)));
            foreach (var file in filesByParent[parent].OrderBy(e => e.Key, PathComparer))
                children.Add(file.Value);
            return children;
        }
    }
}
