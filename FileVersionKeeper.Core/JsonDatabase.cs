using System.Text.Json;
using System.Text.Json.Serialization;

namespace FileVersionKeeper.Core;

public enum JsonStorageFormat
{
    Compact,
    Formatted
}

public sealed class JsonDatabase
{
    public const string FileName = "file-version-keeper.json";

    private static JsonSerializerOptions Options(bool indented = false)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = indented
        };
        options.Converters.Add(new NodeConverter());
        return options;
    }

    public DatabaseRoot Read(string path)
    {
        try
        {
            var root = JsonSerializer.Deserialize<DatabaseRoot>(File.ReadAllText(path), Options())
                ?? throw new JsonException("The root must be an object.");
            Validate(root);
            return root;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Invalid database '{path}': {ex.Message}", ex);
        }
    }

    public void Write(string path, DatabaseRoot database, JsonStorageFormat format)
    {
        Validate(database);
        var json = JsonSerializer.Serialize(database, Options(format == JsonStorageFormat.Formatted));
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var temporary = fullPath + "." + Guid.NewGuid().ToString("N") + ".new";
        try
        {
            File.WriteAllText(temporary, json);
            File.Move(temporary, fullPath, true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static void Validate(DatabaseRoot root)
    {
        if (root.Type != "folder" || string.IsNullOrWhiteSpace(root.Name) || root.Files is null)
            throw new InvalidDataException("Invalid database root.");
        ValidateChildren(root.Files);
    }

    private static void ValidateChildren(IReadOnlyList<DatabaseNode> nodes)
    {
        var names = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            var name = node switch { FileNode f => f.Name, FolderNode f => f.Name, _ => null };
            if (string.IsNullOrWhiteSpace(name) || name is "." or ".." ||
                name.IndexOfAny(new[] { '/', '\\', '\0' }) >= 0 ||
                (OperatingSystem.IsWindows() && name.Contains(':')) || !names.Add(name))
                throw new InvalidDataException($"Invalid or duplicate node name: '{name}'.");
            switch (node)
            {
                case FolderNode folder when folder.Type == "folder" && folder.Files is not null:
                    ValidateChildren(folder.Files);
                    break;
                case FileNode file when file.Type == "file" && file.Size >= 0 && file.Checksums is not null && file.History is not null:
                    ValidateChecksums(file.Checksums);
                    if (file.InferredChecksums is not null) ValidateChecksums(file.InferredChecksums);
                    foreach (var history in file.History)
                    {
                        if (history is null || string.IsNullOrWhiteSpace(history.Name) || history.Size < 0 || history.Checksums is null)
                            throw new InvalidDataException("Invalid history entry.");
                        ValidateChecksums(history.Checksums);
                        if (history.InferredChecksums is not null) ValidateChecksums(history.InferredChecksums);
                    }
                    break;
                default:
                    throw new InvalidDataException($"Invalid node '{name}'.");
            }
        }
    }

    private static void ValidateChecksums(IReadOnlyList<Checksum> checksums)
    {
        if (checksums.Any(c => c is null || string.IsNullOrWhiteSpace(c.Type) || string.IsNullOrWhiteSpace(c.Value)))
            throw new InvalidDataException("Invalid checksum.");
    }

    private sealed class NodeConverter : JsonConverter<DatabaseNode>
    {
        public override DatabaseNode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new JsonException("A node must be an object.");
            var type = document.RootElement.EnumerateObject()
                .FirstOrDefault(p => p.Name.Equals("type", StringComparison.OrdinalIgnoreCase)).Value;
            var kind = type.ValueKind == JsonValueKind.String ? type.GetString() : null;
            var json = document.RootElement.GetRawText();
            return kind switch
            {
                "folder" => JsonSerializer.Deserialize<FolderNode>(json, options)!,
                "file" or null when type.ValueKind == JsonValueKind.Undefined || kind == "file" =>
                    ReadFile(document.RootElement, json, options),
                _ => throw new JsonException("A node must have type 'file' or 'folder'.")
            };
        }

        private static FileNode ReadFile(JsonElement element, string json, JsonSerializerOptions options)
        {
            var size = element.EnumerateObject().FirstOrDefault(p => p.Name.Equals("size", StringComparison.OrdinalIgnoreCase)).Value;
            if (size.ValueKind != JsonValueKind.Number || !size.TryGetInt64(out _))
                throw new JsonException("A file must have an integer size.");
            var history = element.EnumerateObject().FirstOrDefault(p => p.Name.Equals("history", StringComparison.OrdinalIgnoreCase)).Value;
            if (history.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in history.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        throw new JsonException("A history entry must be an object.");
                    var historySize = item.EnumerateObject().FirstOrDefault(p => p.Name.Equals("size", StringComparison.OrdinalIgnoreCase)).Value;
                    if (historySize.ValueKind != JsonValueKind.Number || !historySize.TryGetInt64(out _))
                        throw new JsonException("A history entry must have an integer size.");
                }
            }
            var file = JsonSerializer.Deserialize<FileNode>(json, options)!;
            return file with
            {
                Type = file.Type ?? "file",
                Checksums = file.Checksums ?? Array.Empty<Checksum>(),
                History = (file.History ?? Array.Empty<FileMetadata>())
                    .Select(h => h is null ? h! : h with { Checksums = h.Checksums ?? Array.Empty<Checksum>() }).ToArray()
            };
        }

        public override void Write(Utf8JsonWriter writer, DatabaseNode value, JsonSerializerOptions options)
        {
            switch (value)
            {
                case FolderNode folder: JsonSerializer.Serialize(writer, folder, options); break;
                case FileNode file: JsonSerializer.Serialize(writer, file, options); break;
                default: throw new JsonException("Unknown node type.");
            }
        }
    }
}
