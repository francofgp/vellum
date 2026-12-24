using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Vellum.Core.Abstractions;
using Vellum.Core.Bencode;

namespace Vellum.Core.Manifests;

public static class ManifestParser
{
    public const int Sha1HexLength = 40;
    public const int Sha1ByteLength = 20;
    public const long MaxManifestSizeBytes = 64 * 1024 * 1024;

    public static async Task<TorrentManifest> ParseFileAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new VellumUsageException("Manifest file path must not be empty.");
        }

        if (Directory.Exists(filePath))
        {
            throw new VellumOperationalException($"Manifest path is a directory, not a file: '{filePath}'.");
        }

        if (!File.Exists(filePath))
        {
            throw new VellumOperationalException($"Manifest file not found: '{filePath}'.");
        }

        byte[] data;
        try
        {
            var info = new FileInfo(filePath);
            if (info.Length > MaxManifestSizeBytes)
            {
                throw new VellumIntegrityException(
                    $"Manifest file '{filePath}' exceeds maximum allowed size of {MaxManifestSizeBytes} bytes.");
            }

            data = await File.ReadAllBytesAsync(filePath, cancellationToken);
        }
        catch (VellumException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new VellumOperationalException($"Failed to read Manifest file '{filePath}': {ex.Message}", ex);
        }

        return Parse(data);
    }

    public static TorrentManifest Parse(ReadOnlySpan<byte> data)
    {
        var decoded = BencodeDecoder.Decode(data);
        if (decoded is not BencodeDictionary root)
        {
            throw new VellumIntegrityException("Manifest root must be a Bencode dictionary.");
        }

        if (!root.TryGetValue("info", out var infoValue) || infoValue is not BencodeDictionary infoDict)
        {
            throw new VellumIntegrityException("Manifest is missing a valid 'info' dictionary.");
        }

        var rawInfoBytes = infoDict.GetRawSpan(data);
        var infoHashHex = ComputeSha1HexLower(rawInfoBytes);

        var pieceLength = ReadRequiredPositiveInteger(infoDict, "piece length", "info.piece length");
        ValidatePiecesField(infoDict);

        var name = ReadValidatedName(infoDict);
        var trackers = ReadTrackers(root);

        var hasLength = infoDict.TryGetValue("length", out var lengthValue);
        var hasFiles = infoDict.TryGetValue("files", out var filesValue);

        if (hasLength && hasFiles)
        {
            throw new VellumIntegrityException(
                "Manifest 'info' dictionary cannot contain both 'length' and 'files'.");
        }

        if (!hasLength && !hasFiles)
        {
            throw new VellumIntegrityException(
                "Manifest 'info' dictionary must contain either 'length' or 'files'.");
        }

        if (hasLength)
        {
            ValidateNotSymlink(infoDict, "info");

            if (lengthValue is not BencodeInteger lengthInteger || lengthInteger.Value < 0)
            {
                throw new VellumIntegrityException(
                    "Manifest 'info.length' must be a non-negative integer.");
            }

            var files = new ManifestFileEntry[]
            {
                new(0, name, lengthInteger.Value)
            };

            return new TorrentManifest(
                InfoHashHex: infoHashHex,
                Name: name,
                PieceLength: pieceLength,
                TotalLengthBytes: lengthInteger.Value,
                IsSingleFile: true,
                Trackers: trackers,
                Files: files);
        }

        var (multiFiles, totalLength) = ReadMultiFileEntries(filesValue!);

        return new TorrentManifest(
            InfoHashHex: infoHashHex,
            Name: name,
            PieceLength: pieceLength,
            TotalLengthBytes: totalLength,
            IsSingleFile: false,
            Trackers: trackers,
            Files: multiFiles);
    }

    public static string NormalizeInfoHashHex(string expectedHex)
    {
        if (string.IsNullOrWhiteSpace(expectedHex))
        {
            throw new VellumUsageException(
                "Expected infohash must be a 40-character hexadecimal SHA-1 string.");
        }

        var trimmed = expectedHex.Trim();
        if (trimmed.Length != Sha1HexLength)
        {
            throw new VellumUsageException(
                $"Invalid infohash '{expectedHex}'. Expected a 40-character hexadecimal SHA-1 string.");
        }

        foreach (var ch in trimmed)
        {
            if (!char.IsAsciiHexDigit(ch))
            {
                throw new VellumUsageException(
                    $"Invalid infohash '{expectedHex}'. Expected a 40-character hexadecimal SHA-1 string.");
            }
        }

        return trimmed.ToLowerInvariant();
    }

    public static void VerifyInfoHash(TorrentManifest manifest, string expectedHex)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var normalizedExpected = NormalizeInfoHashHex(expectedHex);

        Span<byte> expectedBytes = stackalloc byte[Sha1ByteLength];
        Span<byte> actualBytes = stackalloc byte[Sha1ByteLength];

        var expectedStatus = Convert.FromHexString(normalizedExpected, expectedBytes, out _, out var expectedWritten);
        if (expectedStatus != OperationStatus.Done || expectedWritten != Sha1ByteLength)
        {
            throw new VellumUsageException(
                $"Invalid infohash '{expectedHex}'. Expected a 40-character hexadecimal SHA-1 string.");
        }

        if (manifest.InfoHashHex.Length != Sha1HexLength)
        {
            throw new VellumIntegrityException(
                $"Manifest carries an invalid SHA-1 infohash '{manifest.InfoHashHex}'.");
        }

        var actualStatus = Convert.FromHexString(manifest.InfoHashHex, actualBytes, out _, out var actualWritten);
        if (actualStatus != OperationStatus.Done || actualWritten != Sha1ByteLength)
        {
            throw new VellumIntegrityException(
                $"Manifest carries an invalid SHA-1 infohash '{manifest.InfoHashHex}'.");
        }

        if (!CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes))
        {
            throw new VellumIntegrityException(
                $"Manifest infohash mismatch: expected '{normalizedExpected}', actual '{manifest.InfoHashHex}'.");
        }
    }

    [SuppressMessage(
        "Security",
        "CA5350:Do Not Use Weak Cryptographic Algorithms",
        Justification = "BitTorrent v1 (BEP-3) mandates SHA-1 for infohash calculation.")]
    private static string ComputeSha1HexLower(ReadOnlySpan<byte> rawInfoBytes)
    {
        Span<byte> hash = stackalloc byte[Sha1ByteLength];
        SHA1.HashData(rawInfoBytes, hash);
        return Convert.ToHexStringLower(hash);
    }

    private static long ReadRequiredPositiveInteger(BencodeDictionary dict, string key, string fieldName)
    {
        if (!dict.TryGetValue(key, out var value) || value is not BencodeInteger integer)
        {
            throw new VellumIntegrityException($"Manifest is missing a valid integer '{fieldName}' field.");
        }

        if (integer.Value <= 0)
        {
            throw new VellumIntegrityException(
                $"Manifest '{fieldName}' must be a positive integer (got {integer.Value}).");
        }

        return integer.Value;
    }

    private static void ValidatePiecesField(BencodeDictionary infoDict)
    {
        if (!infoDict.TryGetValue("pieces", out var piecesValue) || piecesValue is not BencodeBytes piecesBytes)
        {
            throw new VellumIntegrityException("Manifest is missing a valid byte string 'info.pieces' field.");
        }

        var length = piecesBytes.AsSpan().Length;
        if (length == 0 || length % Sha1ByteLength != 0)
        {
            throw new VellumIntegrityException(
                $"Manifest 'info.pieces' length ({length} bytes) must be a non-zero multiple of {Sha1ByteLength}.");
        }
    }

    private static string ReadValidatedName(BencodeDictionary infoDict)
    {
        if (!infoDict.TryGetValue("name", out var nameValue) || nameValue is not BencodeBytes nameBytes)
        {
            throw new VellumIntegrityException("Manifest is missing a valid 'info.name' field.");
        }

        if (infoDict.TryGetValue("name.utf-8", out var utf8Value))
        {
            if (utf8Value is not BencodeBytes utf8Bytes)
            {
                throw new VellumIntegrityException("Manifest 'info.name.utf-8' must be a byte string.");
            }

            ValidatePathComponent(nameBytes.AsUtf8String(), "info.name");
            var utf8Name = utf8Bytes.AsStrictUtf8String("info.name.utf-8");
            ValidatePathComponent(utf8Name, "info.name.utf-8");
            return utf8Name;
        }

        var primaryName = nameBytes.AsStrictUtf8String("info.name");
        ValidatePathComponent(primaryName, "info.name");
        return primaryName;
    }

    private static List<string> ReadTrackers(BencodeDictionary root)
    {
        var trackers = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (root.TryGetValue("announce", out var announceValue))
        {
            if (announceValue is not BencodeBytes announceBytes)
            {
                throw new VellumIntegrityException("Manifest 'announce' must be a byte string.");
            }

            var url = announceBytes.AsStrictUtf8String("announce").Trim();
            if (!string.IsNullOrEmpty(url) && seen.Add(url))
            {
                trackers.Add(url);
            }
        }

        if (root.TryGetValue("announce-list", out var announceListValue))
        {
            if (announceListValue is not BencodeList tierList)
            {
                throw new VellumIntegrityException("Manifest 'announce-list' must be a list of tracker tiers.");
            }

            foreach (var tierItem in tierList.Items)
            {
                if (tierItem is not BencodeList tier)
                {
                    throw new VellumIntegrityException(
                        "Each tier in Manifest 'announce-list' must be a list of tracker URLs.");
                }

                foreach (var trackerItem in tier.Items)
                {
                    if (trackerItem is not BencodeBytes trackerBytes)
                    {
                        throw new VellumIntegrityException(
                            "Each tracker URL in Manifest 'announce-list' must be a byte string.");
                    }

                    var url = trackerBytes.AsStrictUtf8String("announce-list").Trim();
                    if (!string.IsNullOrEmpty(url) && seen.Add(url))
                    {
                        trackers.Add(url);
                    }
                }
            }
        }

        return trackers;
    }

    private static (IReadOnlyList<ManifestFileEntry> Files, long TotalLengthBytes) ReadMultiFileEntries(
        BencodeValue filesValue)
    {
        if (filesValue is not BencodeList filesList || filesList.Items.Count == 0)
        {
            throw new VellumIntegrityException("Manifest 'info.files' must be a non-empty list.");
        }

        var entries = new List<ManifestFileEntry>(filesList.Items.Count);
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        long totalLength = 0;

        for (var i = 0; i < filesList.Items.Count; i++)
        {
            var fieldPrefix = $"info.files[{i}]";
            if (filesList.Items[i] is not BencodeDictionary fileDict)
            {
                throw new VellumIntegrityException($"Manifest {fieldPrefix} must be a dictionary.");
            }

            ValidateNotSymlink(fileDict, fieldPrefix);

            if (!fileDict.TryGetValue("length", out var lengthValue) ||
                lengthValue is not BencodeInteger lengthInteger ||
                lengthInteger.Value < 0)
            {
                throw new VellumIntegrityException(
                    $"Manifest {fieldPrefix}.length must be a non-negative integer.");
            }

            try
            {
                totalLength = checked(totalLength + lengthInteger.Value);
            }
            catch (OverflowException ex)
            {
                throw new VellumIntegrityException(
                    "Manifest total byte length overflows 64-bit signed integer range.",
                    ex);
            }

            var relativePath = ReadValidatedRelativePath(fileDict, fieldPrefix);
            if (!seenPaths.Add(relativePath))
            {
                throw new VellumIntegrityException(
                    $"Manifest contains duplicate file path '{relativePath}'.");
            }

            entries.Add(new ManifestFileEntry(i, relativePath, lengthInteger.Value));
        }

        return (entries, totalLength);
    }

    private static string ReadValidatedRelativePath(BencodeDictionary fileDict, string fieldPrefix)
    {
        if (!fileDict.TryGetValue("path", out var pathValue))
        {
            throw new VellumIntegrityException($"Manifest {fieldPrefix} is missing a valid 'path' list.");
        }

        if (fileDict.TryGetValue("path.utf-8", out var utf8PathValue))
        {
            ReadValidatedPathList(pathValue, $"{fieldPrefix}.path", strictUtf8: false);
            var utf8Components = ReadValidatedPathList(utf8PathValue, $"{fieldPrefix}.path.utf-8", strictUtf8: true);
            return string.Join('/', utf8Components);
        }

        var primaryComponents = ReadValidatedPathList(pathValue, $"{fieldPrefix}.path", strictUtf8: true);
        return string.Join('/', primaryComponents);
    }

    private static List<string> ReadValidatedPathList(BencodeValue pathValue, string fieldName, bool strictUtf8)
    {
        if (pathValue is not BencodeList pathList || pathList.Items.Count == 0)
        {
            throw new VellumIntegrityException($"Manifest {fieldName} must be a non-empty list.");
        }

        var components = new List<string>(pathList.Items.Count);
        foreach (var part in pathList.Items)
        {
            if (part is not BencodeBytes partBytes)
            {
                throw new VellumIntegrityException($"Manifest {fieldName} components must be byte strings.");
            }

            var segment = strictUtf8
                ? partBytes.AsStrictUtf8String(fieldName)
                : partBytes.AsUtf8String();
            ValidatePathComponent(segment, fieldName);
            components.Add(segment);
        }

        return components;
    }

    private static void ValidateNotSymlink(BencodeDictionary dict, string fieldPrefix)
    {
        if (dict.TryGetValue("attr", out var attrValue))
        {
            if (attrValue is not BencodeBytes attrBytes)
            {
                throw new VellumIntegrityException($"Manifest {fieldPrefix}.attr must be a byte string.");
            }

            if (attrBytes.AsSpan().Contains((byte)'l'))
            {
                throw new VellumIntegrityException(
                    $"Manifest {fieldPrefix} declares a forbidden BEP-47 symlink attribute ('l').");
            }
        }

        if (dict.TryGetValue("symlink path", out _))
        {
            throw new VellumIntegrityException(
                $"Manifest {fieldPrefix} declares a forbidden BEP-47 'symlink path'.");
        }
    }

    private static void ValidatePathComponent(string component, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(component))
        {
            throw new VellumIntegrityException(
                $"Manifest {fieldName} contains an empty path component.");
        }

        if (component.Contains('\0', StringComparison.Ordinal))
        {
            throw new VellumIntegrityException(
                $"Manifest {fieldName} contains a forbidden NUL byte.");
        }

        if (component.Contains('/', StringComparison.Ordinal) ||
            component.Contains('\\', StringComparison.Ordinal))
        {
            throw new VellumIntegrityException(
                $"Manifest {fieldName} component '{component}' contains a forbidden path separator.");
        }

        if (component is "." or "..")
        {
            throw new VellumIntegrityException(
                $"Manifest {fieldName} contains a forbidden path traversal component '{component}'.");
        }

        if (component.Length >= 2 && char.IsAsciiLetter(component[0]) && component[1] == ':')
        {
            throw new VellumIntegrityException(
                $"Manifest {fieldName} component '{component}' contains a forbidden Windows drive letter.");
        }

        if (Path.IsPathRooted(component))
        {
            throw new VellumIntegrityException(
                $"Manifest {fieldName} component '{component}' must not be an absolute path.");
        }
    }
}
