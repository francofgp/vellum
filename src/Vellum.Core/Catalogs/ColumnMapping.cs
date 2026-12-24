using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Vellum.Core.Abstractions;
using Vellum.Core.Serialization;

namespace Vellum.Core.Catalogs;

public static partial class ColumnMapper
{
    private static readonly string[] s_titleAliases = ["title", "booktitle", "papertitle", "name"];
    private static readonly string[] s_authorsAliases = ["authors", "author", "creators", "creator"];
    private static readonly string[] s_yearAliases = ["year", "pubyear", "publicationyear", "publishedyear", "date"];
    private static readonly string[] s_doiAliases = ["doi"];
    private static readonly string[] s_isbnAliases = ["isbn", "isbn13", "isbn10"];
    private static readonly string[] s_externalIdAliases = ["externalid", "arxivid", "identifier", "id"];
    private static readonly string[] s_languageAliases = ["language", "lang"];
    private static readonly string[] s_formatAliases = ["format", "extension", "ext", "filetype"];
    private static readonly string[] s_contentHashAliases = ["contenthash", "sha256", "md5", "hash"];

    private static readonly string[] s_doiPrefixes =
    [
        "https://doi.org/",
        "http://doi.org/",
        "https://dx.doi.org/",
        "http://dx.doi.org/",
        "doi:"
    ];

    public static WorkRecord? Map(
        IReadOnlyList<CatalogField> fields,
        ColumnMappingOverrides? overrides = null,
        bool keepExtra = false)
    {
        ArgumentNullException.ThrowIfNull(fields);

        if (fields.Count == 0)
        {
            return null;
        }

        var normalizedNames = new string[fields.Count];
        for (var i = 0; i < fields.Count; i++)
        {
            normalizedNames[i] = NormalizeColumnName(fields[i].Name);
        }

        bool[]? mappedMask = keepExtra ? new bool[fields.Count] : null;

        var title = ExtractField(fields, normalizedNames, overrides?.Title, s_titleAliases, mappedMask);
        var normalizedTitle = NormalizeText(title);
        if (normalizedTitle is null)
        {
            return null;
        }

        var authors = NormalizeText(ExtractField(fields, normalizedNames, overrides?.Authors, s_authorsAliases, mappedMask));
        var year = NormalizeYear(ExtractField(fields, normalizedNames, overrides?.Year, s_yearAliases, mappedMask));
        var doi = NormalizeDoi(ExtractField(fields, normalizedNames, overrides?.Doi, s_doiAliases, mappedMask));
        var isbn = NormalizeIsbn(ExtractField(fields, normalizedNames, overrides?.Isbn, s_isbnAliases, mappedMask));
        var externalId = NormalizeText(ExtractField(fields, normalizedNames, overrides?.ExternalId, s_externalIdAliases, mappedMask));
        var language = NormalizeText(ExtractField(fields, normalizedNames, overrides?.Language, s_languageAliases, mappedMask));
        var format = NormalizeText(ExtractField(fields, normalizedNames, overrides?.Format, s_formatAliases, mappedMask));
        var contentHash = NormalizeContentHash(ExtractField(fields, normalizedNames, overrides?.ContentHash, s_contentHashAliases, mappedMask));

        string? metadataJson = null;
        if (keepExtra && mappedMask is not null)
        {
            metadataJson = SerializeExtraFields(fields, mappedMask);
        }

        return new WorkRecord
        {
            ExternalId = externalId,
            Title = normalizedTitle,
            Authors = authors,
            Year = year,
            Language = language,
            Format = format,
            Doi = doi,
            Isbn = isbn,
            ContentHash = contentHash,
            MetadataJson = metadataJson
        };
    }

    public static string NormalizeColumnName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (ch is '_' or '-' || char.IsWhiteSpace(ch))
            {
                continue;
            }

            sb.Append(char.ToLowerInvariant(ch));
        }

        return sb.ToString();
    }

    public static int? NormalizeYear(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var exact))
        {
            return exact is >= 1 and <= 9999 ? exact : null;
        }

        foreach (Match match in DigitRunRegex().Matches(trimmed))
        {
            if (match.Length == 4 &&
                int.TryParse(match.ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out var extracted) &&
                extracted is >= 1000 and <= 2999)
            {
                return extracted;
            }
        }

        return null;
    }

    public static string? NormalizeDoi(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var candidate = raw.Trim();
        var stripped = true;
        while (stripped)
        {
            stripped = false;
            foreach (var prefix in s_doiPrefixes)
            {
                if (candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    candidate = candidate[prefix.Length..].Trim();
                    stripped = true;
                    break;
                }
            }
        }

        return candidate.Length == 0 ? null : candidate.ToLowerInvariant();
    }

    public static string? NormalizeIsbn(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (ch == '-' || char.IsWhiteSpace(ch))
            {
                continue;
            }

            sb.Append(char.ToUpperInvariant(ch));
        }

        return sb.Length == 0 ? null : sb.ToString();
    }

    public static string? NormalizeContentHash(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return raw.Trim().ToLowerInvariant();
    }

    private static string? NormalizeText(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();

    private static string? ExtractField(
        IReadOnlyList<CatalogField> fields,
        string[] normalizedNames,
        string? explicitColumnName,
        string[] aliases,
        bool[]? mappedMask)
    {
        if (!string.IsNullOrWhiteSpace(explicitColumnName))
        {
            var target = explicitColumnName.Trim();
            var matchIndex = FindExactOrCaseInsensitiveColumn(fields, target);
            if (matchIndex >= 0)
            {
                if (mappedMask is not null)
                {
                    mappedMask[matchIndex] = true;
                }

                return fields[matchIndex].StringValue;
            }

            return null;
        }

        var fallbackMatchIndex = -1;
        foreach (var alias in aliases)
        {
            for (var i = 0; i < fields.Count; i++)
            {
                if (!string.Equals(normalizedNames[i], alias, StringComparison.Ordinal))
                {
                    continue;
                }

                if (fallbackMatchIndex < 0)
                {
                    fallbackMatchIndex = i;
                }

                if (!string.IsNullOrWhiteSpace(fields[i].StringValue))
                {
                    if (mappedMask is not null)
                    {
                        mappedMask[i] = true;
                    }

                    return fields[i].StringValue;
                }
            }
        }

        if (fallbackMatchIndex >= 0 && mappedMask is not null)
        {
            mappedMask[fallbackMatchIndex] = true;
        }

        return null;
    }

    private static int FindExactOrCaseInsensitiveColumn(IReadOnlyList<CatalogField> fields, string target)
    {
        for (var i = 0; i < fields.Count; i++)
        {
            if (string.Equals(fields[i].Name, target, StringComparison.Ordinal))
            {
                return i;
            }
        }

        for (var i = 0; i < fields.Count; i++)
        {
            if (string.Equals(fields[i].Name, target, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static string? SerializeExtraFields(IReadOnlyList<CatalogField> fields, bool[] mappedMask)
    {
        var hasAny = false;
        for (var i = 0; i < fields.Count; i++)
        {
            if (mappedMask[i])
            {
                continue;
            }

            if (IsNonEmptyExtra(fields[i]))
            {
                hasAny = true;
                break;
            }
        }

        if (!hasAny)
        {
            return null;
        }

        var buffer = new ArrayBufferWriter<byte>();
        var writtenKeys = new HashSet<string>(StringComparer.Ordinal);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            for (var i = 0; i < fields.Count; i++)
            {
                if (mappedMask[i])
                {
                    continue;
                }

                var field = fields[i];
                if (string.IsNullOrWhiteSpace(field.Name) || !IsNonEmptyExtra(field))
                {
                    continue;
                }

                if (!writtenKeys.Add(field.Name))
                {
                    continue;
                }

                writer.WritePropertyName(field.Name);
                if (!string.IsNullOrWhiteSpace(field.RawJsonValue))
                {
                    writer.WriteRawValue(field.RawJsonValue, skipInputValidation: false);
                }
                else
                {
                    writer.WriteStringValue(field.StringValue!.Trim());
                }
            }

            writer.WriteEndObject();
        }

        return writtenKeys.Count == 0 ? null : Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static bool IsNonEmptyExtra(CatalogField field) =>
        !string.IsNullOrWhiteSpace(field.StringValue) || !string.IsNullOrWhiteSpace(field.RawJsonValue);

    [GeneratedRegex(@"\d+", RegexOptions.CultureInvariant)]
    private static partial Regex DigitRunRegex();
}

public static class ColumnMappingLoader
{
    public static ColumnMappingOverrides LoadFromFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new VellumUsageException("Mapping file path must not be empty.");
        }

        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            throw new VellumOperationalException($"Column mapping file not found: '{fullPath}'.");
        }

        try
        {
            using var stream = File.OpenRead(fullPath);
            var file = JsonSerializer.Deserialize(stream, VellumJsonContext.Default.ColumnMappingFile);
            if (file is null)
            {
                throw new VellumUsageException($"Column mapping file '{fullPath}' is empty.");
            }

            return file.ToOverrides();
        }
        catch (JsonException ex)
        {
            throw new VellumUsageException($"Invalid JSON in column mapping file '{fullPath}': {ex.Message}", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new VellumOperationalException($"Failed to read column mapping file '{fullPath}': {ex.Message}", ex);
        }
    }
}
