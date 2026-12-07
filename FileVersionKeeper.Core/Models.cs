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
    LocationInfo? Location = null);

public sealed record FileNode(
    string Type,
    string Name,
    IReadOnlyList<Checksum> Checksums,
    long Size,
    string? CreationDate,
    string? RemovingDate,
    LocationInfo? Location,
    IReadOnlyList<FileMetadata> History);

public sealed record FolderNode(
    string Type,
    string Name,
    IReadOnlyList<object> Files);

public sealed record DatabaseRoot(
    string Type,
    string Name,
    IReadOnlyList<object> Files);
