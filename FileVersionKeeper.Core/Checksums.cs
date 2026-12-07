using System.Security.Cryptography;

namespace FileVersionKeeper.Core;

public sealed class ChecksumCalculator
{
    public async Task<Checksum> CalculateSha256Async(string path, CancellationToken cancellationToken = default)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return new Checksum("SHA-256", Convert.ToHexString(hash).ToLowerInvariant());
    }

    public static bool IdentityMatches(FileMetadata left, FileMetadata right)
    {
        if (left.Size != right.Size) return false;

        return left.Checksums.Any(leftChecksum =>
            right.Checksums.Any(rightChecksum =>
                leftChecksum.Type.Equals(rightChecksum.Type, StringComparison.OrdinalIgnoreCase) &&
                leftChecksum.Value.Equals(rightChecksum.Value, StringComparison.OrdinalIgnoreCase)));
    }
}
