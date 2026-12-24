using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Vellum.Core.Abstractions;

namespace Vellum.Core.Retrieval;

public enum ContentHashAlgorithm
{
    Md5,
    Sha1,
    Sha256
}

public sealed record ParsedContentHash(
    ContentHashAlgorithm Algorithm,
    string AlgorithmName,
    string HexLower);

public static class ContentHashVerifier
{
    public static ParsedContentHash Parse(string rawHash)
    {
        if (string.IsNullOrWhiteSpace(rawHash))
        {
            throw new VellumUsageException(
                "Expected content hash must be a hexadecimal MD5 (32 chars), SHA-1 (40 chars), or SHA-256 (64 chars) digest.");
        }

        var value = rawHash.Trim();
        ContentHashAlgorithm? explicitAlgorithm = null;

        if (value.StartsWith("md5:", StringComparison.OrdinalIgnoreCase))
        {
            explicitAlgorithm = ContentHashAlgorithm.Md5;
            value = value[4..].Trim();
        }
        else if (value.StartsWith("sha1:", StringComparison.OrdinalIgnoreCase))
        {
            explicitAlgorithm = ContentHashAlgorithm.Sha1;
            value = value[5..].Trim();
        }
        else if (value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            explicitAlgorithm = ContentHashAlgorithm.Sha256;
            value = value[7..].Trim();
        }

        var algorithm = explicitAlgorithm ?? value.Length switch
        {
            32 => ContentHashAlgorithm.Md5,
            40 => ContentHashAlgorithm.Sha1,
            64 => ContentHashAlgorithm.Sha256,
            _ => throw new VellumUsageException(
                $"Invalid content hash '{rawHash}'. Expected a 32-char MD5, 40-char SHA-1, or 64-char SHA-256 hexadecimal string.")
        };

        var expectedLength = algorithm switch
        {
            ContentHashAlgorithm.Md5 => 32,
            ContentHashAlgorithm.Sha1 => 40,
            ContentHashAlgorithm.Sha256 => 64,
            _ => throw new InvalidOperationException($"Unsupported hash algorithm '{algorithm}'.")
        };

        if (value.Length != expectedLength)
        {
            throw new VellumUsageException(
                $"Invalid {GetAlgorithmName(algorithm)} content hash '{rawHash}'. Expected {expectedLength} hexadecimal characters.");
        }

        foreach (var ch in value)
        {
            if (!char.IsAsciiHexDigit(ch))
            {
                throw new VellumUsageException(
                    $"Invalid content hash '{rawHash}'. Expected hexadecimal digits only.");
            }
        }

        return new ParsedContentHash(algorithm, GetAlgorithmName(algorithm), value.ToLowerInvariant());
    }

    public static async Task VerifyFileAsync(
        string filePath,
        ParsedContentHash expected,
        string? precomputedSha256Hex = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(expected);

        var fullPath = Path.GetFullPath(filePath);
        var info = new FileInfo(fullPath);
        if (info.LinkTarget is not null)
        {
            throw new VellumIntegrityException($"Refusing to hash symbolic link '{fullPath}'.");
        }

        if (Directory.Exists(fullPath) || !info.Exists)
        {
            throw new VellumIntegrityException($"Staged Artifact '{fullPath}' does not exist or is not a regular file.");
        }

        byte[] actualBytes;
        if (expected.Algorithm == ContentHashAlgorithm.Sha256 && !string.IsNullOrWhiteSpace(precomputedSha256Hex))
        {
            actualBytes = Convert.FromHexString(precomputedSha256Hex);
        }
        else
        {
            actualBytes = await ComputeHashBytesAsync(fullPath, expected.Algorithm, cancellationToken);
        }

        var expectedBytes = Convert.FromHexString(expected.HexLower);
        if (actualBytes.Length != expectedBytes.Length ||
            !CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes))
        {
            var actualHex = Convert.ToHexStringLower(actualBytes);
            throw new VellumIntegrityException(
                $"Artifact {expected.AlgorithmName} hash mismatch: expected '{expected.HexLower}', actual '{actualHex}'.");
        }
    }

    private static async Task<byte[]> ComputeHashBytesAsync(
        string fullPath,
        ContentHashAlgorithm algorithm,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81_920,
            useAsync: true);

        return algorithm switch
        {
            ContentHashAlgorithm.Md5 => await ComputeMd5Async(stream, cancellationToken),
            ContentHashAlgorithm.Sha1 => await ComputeSha1Async(stream, cancellationToken),
            ContentHashAlgorithm.Sha256 => await SHA256.HashDataAsync(stream, cancellationToken),
            _ => throw new InvalidOperationException($"Unsupported hash algorithm '{algorithm}'.")
        };
    }

    [SuppressMessage(
        "Security",
        "CA5351:Do Not Use Broken Cryptographic Algorithms",
        Justification = "Bibliographic Catalogs store legacy MD5 content hashes; verification is strictly against an explicit expected digest.")]
    private static ValueTask<byte[]> ComputeMd5Async(Stream stream, CancellationToken cancellationToken) =>
        MD5.HashDataAsync(stream, cancellationToken);

    [SuppressMessage(
        "Security",
        "CA5350:Do Not Use Weak Cryptographic Algorithms",
        Justification = "Bibliographic Catalogs store legacy SHA-1 content hashes; verification is strictly against an explicit expected digest.")]
    private static ValueTask<byte[]> ComputeSha1Async(Stream stream, CancellationToken cancellationToken) =>
        SHA1.HashDataAsync(stream, cancellationToken);

    private static string GetAlgorithmName(ContentHashAlgorithm algorithm) => algorithm switch
    {
        ContentHashAlgorithm.Md5 => "MD5",
        ContentHashAlgorithm.Sha1 => "SHA-1",
        ContentHashAlgorithm.Sha256 => "SHA-256",
        _ => algorithm.ToString()
    };
}
