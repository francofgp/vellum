using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Vellum.Core.Abstractions;

namespace Vellum.Core.Catalogs;

public sealed class JsonlCatalogRecordReader : ICatalogRecordReader
{
    private static readonly string[] s_extensions =
    [
        ".jsonl",
        ".jsonl.gz",
        ".ndjson",
        ".ndjson.gz"
    ];

    public bool CanRead(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        foreach (var ext in s_extensions)
        {
            if (filePath.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public async IAsyncEnumerable<IReadOnlyList<CatalogField>> ReadRecordsAsync(
        Stream stream,
        string filePath,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var isGzip = filePath.EndsWith(".gz", StringComparison.OrdinalIgnoreCase);
        Stream inputStream = isGzip
            ? new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true)
            : stream;

        try
        {
            using var reader = new StreamReader(
                inputStream,
                Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true,
                bufferSize: 16 * 1024,
                leaveOpen: true);

            long lineNumber = 0;
            while (true)
            {
                string? line;
                try
                {
                    line = await reader.ReadLineAsync(cancellationToken);
                }
                catch (InvalidDataException ex)
                {
                    throw new VellumIntegrityException(
                        $"Failed to decompress gzip dataset '{Path.GetFileName(filePath)}': {ex.Message}",
                        ex);
                }

                if (line is null)
                {
                    break;
                }

                lineNumber++;
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                yield return ParseJsonLine(line, lineNumber, filePath);
            }
        }
        finally
        {
            if (isGzip)
            {
                await inputStream.DisposeAsync();
            }
        }
    }

    private static List<CatalogField> ParseJsonLine(string line, long lineNumber, string filePath)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException ex)
        {
            throw new VellumIntegrityException(
                $"Malformed JSON on line {lineNumber} of '{Path.GetFileName(filePath)}': {ex.Message}",
                ex);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new VellumIntegrityException(
                    $"Expected a JSON object on line {lineNumber} of '{Path.GetFileName(filePath)}', found {doc.RootElement.ValueKind}.");
            }

            return ConvertObjectToFields(doc.RootElement);
        }
    }

    internal static List<CatalogField> ConvertObjectToFields(JsonElement objectElement)
    {
        var fields = new List<CatalogField>();
        foreach (var property in objectElement.EnumerateObject())
        {
            fields.Add(ConvertProperty(property));
        }

        return fields;
    }

    private static CatalogField ConvertProperty(JsonProperty property)
    {
        var value = property.Value;
        return value.ValueKind switch
        {
            JsonValueKind.String => new CatalogField(property.Name, value.GetString()),
            JsonValueKind.Number => CreateRawScalar(property.Name, value.GetRawText()),
            JsonValueKind.True => new CatalogField(property.Name, "true", "true"),
            JsonValueKind.False => new CatalogField(property.Name, "false", "false"),
            JsonValueKind.Array => ConvertArrayProperty(property.Name, value),
            JsonValueKind.Object => ConvertObjectProperty(property.Name, value),
            _ => new CatalogField(property.Name, null)
        };
    }

    private static CatalogField CreateRawScalar(string name, string rawText) =>
        new(name, rawText, rawText);

    private static CatalogField ConvertArrayProperty(string name, JsonElement arrayElement)
    {
        var parts = new List<string>();
        var hasAnyElement = false;

        foreach (var item in arrayElement.EnumerateArray())
        {
            hasAnyElement = true;
            switch (item.ValueKind)
            {
                case JsonValueKind.String:
                    var text = item.GetString();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        parts.Add(text.Trim());
                    }

                    break;

                case JsonValueKind.Number:
                    parts.Add(item.GetRawText());
                    break;

                case JsonValueKind.True:
                    parts.Add("true");
                    break;

                case JsonValueKind.False:
                    parts.Add("false");
                    break;

                case JsonValueKind.Object:
                    foreach (var nested in item.EnumerateObject())
                    {
                        if (string.Equals(nested.Name, "name", StringComparison.OrdinalIgnoreCase) &&
                            nested.Value.ValueKind == JsonValueKind.String)
                        {
                            var nestedName = nested.Value.GetString();
                            if (!string.IsNullOrWhiteSpace(nestedName))
                            {
                                parts.Add(nestedName.Trim());
                            }

                            break;
                        }
                    }

                    break;
            }
        }

        var joined = parts.Count > 0 ? string.Join("; ", parts) : null;
        var rawJson = hasAnyElement ? arrayElement.GetRawText() : null;
        return new CatalogField(name, joined, rawJson);
    }

    private static CatalogField ConvertObjectProperty(string name, JsonElement objectElement)
    {
        var hasProperties = false;
        foreach (var _ in objectElement.EnumerateObject())
        {
            hasProperties = true;
            break;
        }

        if (!hasProperties)
        {
            return new CatalogField(name, null);
        }

        var rawJson = objectElement.GetRawText();
        return new CatalogField(name, rawJson, rawJson);
    }
}
