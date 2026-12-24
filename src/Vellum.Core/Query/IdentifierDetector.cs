using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.RegularExpressions;

namespace Vellum.Core.Query;

public enum IdentifierKind
{
    Doi,
    ContentHash,
    Isbn,
    ExternalId
}

public sealed record DetectedIdentifier(
    IdentifierKind Kind,
    string NormalizedValue,
    string RawValue);

public static partial class IdentifierDetector
{
    private static readonly string[] s_doiPrefixes =
    [
        "https://doi.org/",
        "http://doi.org/",
        "https://dx.doi.org/",
        "http://dx.doi.org/",
        "doi:"
    ];

    public static bool TryDetect(
        string? rawQuery,
        [NotNullWhen(true)] out DetectedIdentifier? detected)
    {
        detected = null;
        if (string.IsNullOrWhiteSpace(rawQuery))
        {
            return false;
        }

        var trimmed = rawQuery.Trim();
        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch))
            {
                return false;
            }
        }

        if (TryDetectDoi(trimmed, out var normalizedDoi))
        {
            detected = new DetectedIdentifier(IdentifierKind.Doi, normalizedDoi, trimmed);
            return true;
        }

        if (TryDetectContentHash(trimmed, out var normalizedHash))
        {
            detected = new DetectedIdentifier(IdentifierKind.ContentHash, normalizedHash, trimmed);
            return true;
        }

        if (TryDetectIsbn(trimmed, out var normalizedIsbn))
        {
            detected = new DetectedIdentifier(IdentifierKind.Isbn, normalizedIsbn, trimmed);
            return true;
        }

        if (TryDetectExternalId(trimmed, out var normalizedExternalId))
        {
            detected = new DetectedIdentifier(IdentifierKind.ExternalId, normalizedExternalId, trimmed);
            return true;
        }

        return false;
    }

    public static bool TryDetectDoi(string candidate, out string normalizedDoi)
    {
        normalizedDoi = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        var value = candidate.Trim();
        var stripped = true;
        while (stripped)
        {
            stripped = false;
            foreach (var prefix in s_doiPrefixes)
            {
                if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    value = value[prefix.Length..].Trim();
                    stripped = true;
                    break;
                }
            }
        }

        if (value.Length == 0 || !DoiRegex().IsMatch(value))
        {
            return false;
        }

        normalizedDoi = value.ToLowerInvariant();
        return true;
    }

    public static bool TryDetectContentHash(string candidate, out string normalizedHash)
    {
        normalizedHash = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        var value = candidate.Trim();
        int? requiredLength = null;

        if (value.StartsWith("md5:", StringComparison.OrdinalIgnoreCase))
        {
            value = value[4..].Trim();
            requiredLength = 32;
        }
        else if (value.StartsWith("sha1:", StringComparison.OrdinalIgnoreCase))
        {
            value = value[5..].Trim();
            requiredLength = 40;
        }
        else if (value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            value = value[7..].Trim();
            requiredLength = 64;
        }

        if (requiredLength.HasValue)
        {
            if (value.Length != requiredLength.Value)
            {
                return false;
            }
        }
        else if (value.Length is not (32 or 40 or 64))
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (!char.IsAsciiHexDigit(ch))
            {
                return false;
            }
        }

        normalizedHash = value.ToLowerInvariant();
        return true;
    }

    public static bool TryDetectIsbn(string candidate, out string normalizedIsbn)
    {
        normalizedIsbn = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        var value = candidate.Trim();
        var hasExplicitPrefix = false;
        int? requiredLength = null;

        if (value.StartsWith("isbn-13:", StringComparison.OrdinalIgnoreCase))
        {
            value = value[8..].Trim();
            hasExplicitPrefix = true;
            requiredLength = 13;
        }
        else if (value.StartsWith("isbn-10:", StringComparison.OrdinalIgnoreCase))
        {
            value = value[8..].Trim();
            hasExplicitPrefix = true;
            requiredLength = 10;
        }
        else if (value.StartsWith("isbn:", StringComparison.OrdinalIgnoreCase))
        {
            value = value[5..].Trim();
            hasExplicitPrefix = true;
        }

        if (value.Length == 0 || value[0] == '-' || value[^1] == '-')
        {
            return false;
        }

        var sb = new StringBuilder(13);
        var separatorCount = 0;
        var previousWasSeparator = false;

        foreach (var ch in value)
        {
            if (ch is '-' or ' ')
            {
                if (previousWasSeparator)
                {
                    return false;
                }

                separatorCount++;
                previousWasSeparator = true;
                continue;
            }

            previousWasSeparator = false;
            if (char.IsAsciiDigit(ch))
            {
                sb.Append(ch);
            }
            else if (ch is 'x' or 'X')
            {
                sb.Append('X');
            }
            else
            {
                return false;
            }
        }

        var stripped = sb.ToString();
        if (requiredLength.HasValue && stripped.Length != requiredLength.Value)
        {
            return false;
        }

        if (stripped.Length == 13)
        {
            if (separatorCount > 4)
            {
                return false;
            }

            if (!stripped.StartsWith("978", StringComparison.Ordinal) &&
                !stripped.StartsWith("979", StringComparison.Ordinal))
            {
                return false;
            }

            for (var i = 0; i < 13; i++)
            {
                if (!char.IsAsciiDigit(stripped[i]))
                {
                    return false;
                }
            }

            if (!hasExplicitPrefix && !IsValidIsbn13Checksum(stripped))
            {
                return false;
            }

            normalizedIsbn = stripped;
            return true;
        }

        if (stripped.Length == 10)
        {
            if (separatorCount > 3)
            {
                return false;
            }

            for (var i = 0; i < 9; i++)
            {
                if (!char.IsAsciiDigit(stripped[i]))
                {
                    return false;
                }
            }

            if (!hasExplicitPrefix && !IsValidIsbn10Checksum(stripped))
            {
                return false;
            }

            normalizedIsbn = stripped;
            return true;
        }

        return false;
    }

    public static bool TryDetectExternalId(string candidate, out string normalizedExternalId)
    {
        normalizedExternalId = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        var value = candidate.Trim();
        var hasArxivPrefix = value.StartsWith("arxiv:", StringComparison.OrdinalIgnoreCase);
        if (hasArxivPrefix)
        {
            value = value[6..].Trim();
            if (value.Length == 0)
            {
                return false;
            }

            if (PrefixedModernArxivRegex().IsMatch(value) || LegacyArxivRegex().IsMatch(value))
            {
                normalizedExternalId = NormalizeArxivVersionSuffix(value);
                return true;
            }

            return false;
        }

        if (BareModernArxivRegex().IsMatch(value) || LegacyArxivRegex().IsMatch(value))
        {
            normalizedExternalId = NormalizeArxivVersionSuffix(value);
            return true;
        }

        return false;
    }

    public static bool IsValidIsbn10Checksum(string strippedUpperIsbn10)
    {
        if (strippedUpperIsbn10.Length != 10)
        {
            return false;
        }

        var sum = 0;
        for (var i = 0; i < 9; i++)
        {
            if (!char.IsAsciiDigit(strippedUpperIsbn10[i]))
            {
                return false;
            }

            sum += (10 - i) * (strippedUpperIsbn10[i] - '0');
        }

        var last = strippedUpperIsbn10[9];
        if (last == 'X')
        {
            sum += 10;
        }
        else if (char.IsAsciiDigit(last))
        {
            sum += last - '0';
        }
        else
        {
            return false;
        }

        return sum % 11 == 0;
    }

    public static bool IsValidIsbn13Checksum(string strippedIsbn13)
    {
        if (strippedIsbn13.Length != 13)
        {
            return false;
        }

        var sum = 0;
        for (var i = 0; i < 13; i++)
        {
            if (!char.IsAsciiDigit(strippedIsbn13[i]))
            {
                return false;
            }

            var digit = strippedIsbn13[i] - '0';
            sum += (i & 1) == 0 ? digit : digit * 3;
        }

        return sum % 10 == 0;
    }

    private static string NormalizeArxivVersionSuffix(string value)
    {
        var versionIndex = value.LastIndexOf('V');
        if (versionIndex > 0 && versionIndex < value.Length - 1)
        {
            var allDigitsAfter = true;
            for (var i = versionIndex + 1; i < value.Length; i++)
            {
                if (!char.IsAsciiDigit(value[i]))
                {
                    allDigitsAfter = false;
                    break;
                }
            }

            if (allDigitsAfter)
            {
                return string.Concat(value.AsSpan(0, versionIndex), "v", value.AsSpan(versionIndex + 1));
            }
        }

        return value;
    }

    [GeneratedRegex(@"^10\.\d{4,9}/[^\s]+$", RegexOptions.CultureInvariant)]
    private static partial Regex DoiRegex();

    [GeneratedRegex(@"^\d{2}(?:0[1-9]|1[0-2])\.\d{4,5}(?:[vV]\d+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex BareModernArxivRegex();

    [GeneratedRegex(@"^\d{4}\.\d{4,5}(?:[vV]\d+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex PrefixedModernArxivRegex();

    [GeneratedRegex(@"^[a-zA-Z]{2,}(?:-[a-zA-Z]+)?(?:\.[a-zA-Z]{2,})?/\d{7}(?:[vV]\d+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex LegacyArxivRegex();
}
