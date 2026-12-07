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
    private readonly JsonSerializerOptions _readOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public DatabaseRoot Read(string path)
    {
        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<DatabaseRoot>(json, _readOptions)
            ?? throw new InvalidDataException($"Database is empty or invalid: {path}");
    }

    public void Write(string path, DatabaseRoot database, JsonStorageFormat format)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = format == JsonStorageFormat.Formatted
        };

        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        File.WriteAllText(path, JsonSerializer.Serialize(database, options));
    }
}
