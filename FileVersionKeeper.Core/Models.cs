using System.Text.Json.Serialization;

namespace FileVersionKeeper.Core;

public sealed record Checksum(string Type, string Value);

public sealed record LocationInfo(
    string StorageType,
    string OperatingSystem,
    string? Path);

public sealed record FileMetadata(
    string Name,
    string? CreationDate,
    string? RemovingDate,
    long Size,
    IReadOnlyList<Checksum> Checksums,
    LocationInfo? Location = null,
    IReadOnlyList<Checksum>? InferredChecksums = null);

public abstract record DatabaseNode;

public sealed record FileNode(
    string Type,
    string Name,
    IReadOnlyList<Checksum> Checksums,
    long Size,
    string? CreationDate,
    string? RemovingDate,
    LocationInfo? Location,
    IReadOnlyList<FileMetadata> History,
    IReadOnlyList<Checksum>? InferredChecksums = null) : DatabaseNode;

[method: JsonConstructor]
public sealed record FolderNode(
    string Type,
    string Name,
    IReadOnlyList<DatabaseNode> Files) : DatabaseNode
{
    public FolderNode(string type, string name, IReadOnlyList<object> files)
        : this(type, name, files.Cast<DatabaseNode>().ToArray()) { }
}

[method: JsonConstructor]
public sealed record DatabaseRoot(
    string Type,
    string Name,
    IReadOnlyList<DatabaseNode> Files)
{
    public DatabaseRoot(string type, string name, IReadOnlyList<object> files)
        : this(type, name, files.Cast<DatabaseNode>().ToArray()) { }
}
