using Vellum.Core.Abstractions;

namespace Vellum.Core.Manifests;

public static class MagnetUriParser
{
    private const string MagnetPrefix = "magnet:?";
    private const string BtihPrefix = "urn:btih:";

    public static bool IsMagnetUri(string? candidate) =>
        !string.IsNullOrWhiteSpace(candidate) &&
        candidate.Trim().StartsWith(MagnetPrefix, StringComparison.OrdinalIgnoreCase);

    public static string ParseV1InfoHashHex(string magnetUri)
    {
        if (string.IsNullOrWhiteSpace(magnetUri))
        {
            throw new VellumUsageException("Magnet URI must not be empty.");
        }

        var trimmed = magnetUri.Trim();
        if (!trimmed.StartsWith(MagnetPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new VellumUsageException(
                $"Invalid magnet URI '{magnetUri}'. Expected URI starting with 'magnet:?xt=urn:btih:...'.");
        }

        var query = trimmed[MagnetPrefix.Length..];
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new VellumUsageException(
                $"Invalid magnet URI '{magnetUri}'. Missing 'xt=urn:btih:...' parameter.");
        }

        string? foundHex = null;
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equalsIndex = pair.IndexOf('=', StringComparison.Ordinal);
            if (equalsIndex <= 0)
            {
                continue;
            }

            var key = Uri.UnescapeDataString(pair[..equalsIndex]).Trim();
            if (!string.Equals(key, "xt", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = Uri.UnescapeDataString(pair[(equalsIndex + 1)..]).Trim();
            if (!value.StartsWith(BtihPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var encodedHash = value[BtihPrefix.Length..].Trim();
            foundHex = DecodeBtihToHexLower(encodedHash, magnetUri);
            break;
        }

        if (foundHex is null)
        {
            throw new VellumUsageException(
                "Magnet URI does not contain a v1 SHA-1 infohash ('xt=urn:btih:...').");
        }

        return foundHex;
    }

    private static string DecodeBtihToHexLower(string encodedHash, string originalUri)
    {
        if (encodedHash.Length == ManifestParser.Sha1HexLength)
        {
            foreach (var ch in encodedHash)
            {
                if (!char.IsAsciiHexDigit(ch))
                {
                    throw new VellumUsageException(
                        $"Invalid magnet URI '{originalUri}'. Infohash contains non-hexadecimal characters.");
                }
            }

            return encodedHash.ToLowerInvariant();
        }

        if (encodedHash.Length == 32)
        {
            Span<byte> decoded = stackalloc byte[ManifestParser.Sha1ByteLength];
            if (!TryDecodeBase32(encodedHash, decoded))
            {
                throw new VellumUsageException(
                    $"Invalid magnet URI '{originalUri}'. Base32 v1 infohash is malformed.");
            }

            return Convert.ToHexStringLower(decoded);
        }

        throw new VellumUsageException(
            $"Invalid magnet URI '{originalUri}'. Expected a 40-char hex or 32-char base32 v1 SHA-1 infohash.");
    }

    private static bool TryDecodeBase32(ReadOnlySpan<char> input, Span<byte> destination)
    {
        var buffer = 0;
        var bitsLeft = 0;
        var outputIndex = 0;

        foreach (var ch in input)
        {
            int value;
            if (ch is >= 'A' and <= 'Z')
            {
                value = ch - 'A';
            }
            else if (ch is >= 'a' and <= 'z')
            {
                value = ch - 'a';
            }
            else if (ch is >= '2' and <= '7')
            {
                value = (ch - '2') + 26;
            }
            else
            {
                return false;
            }

            buffer = (buffer << 5) | value;
            bitsLeft += 5;

            if (bitsLeft >= 8)
            {
                bitsLeft -= 8;
                if (outputIndex >= destination.Length)
                {
                    return false;
                }

                destination[outputIndex++] = (byte)((buffer >> bitsLeft) & 0xFF);
            }
        }

        return outputIndex == destination.Length && bitsLeft == 0;
    }
}
