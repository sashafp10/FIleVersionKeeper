using System.Security.Cryptography;

namespace FileVersionKeeper.Core;

internal static class SyncChecksums
{
    public static string[] Validate(IReadOnlyList<string>? algorithms)
    {
        var selected = algorithms ?? new[] { "SHA-256" };
        if (selected.Count == 0) throw new ArgumentException("At least one checksum algorithm is required.", nameof(algorithms));
        return selected.Select(name => name?.ToUpperInvariant() switch
        {
            "SHA-256" => "SHA-256",
            "SHA-512" => "SHA-512",
            "SHA-1" => "SHA-1",
            "MD5" => "MD5",
            _ => throw new ArgumentException($"Unsupported checksum algorithm: {name}", nameof(algorithms))
        }).Distinct(StringComparer.Ordinal).ToArray();
    }

    public static async Task<IReadOnlyList<Checksum>> CalculateAsync(string path, string[] algorithms, CancellationToken token)
    {
        var hashes = algorithms.Select(name => IncrementalHash.CreateHash(name switch
        {
            "SHA-256" => HashAlgorithmName.SHA256,
            "SHA-512" => HashAlgorithmName.SHA512,
            "SHA-1" => HashAlgorithmName.SHA1,
            _ => HashAlgorithmName.MD5
        })).ToArray();
        try
        {
            await using var stream = File.OpenRead(path);
            var buffer = new byte[81920];
            int count;
            while ((count = await stream.ReadAsync(buffer, token)) != 0)
                foreach (var hash in hashes) hash.AppendData(buffer, 0, count);
            return hashes.Select((hash, i) => new Checksum(algorithms[i],
                Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant())).ToArray();
        }
        finally
        {
            foreach (var hash in hashes) hash.Dispose();
        }
    }
}
