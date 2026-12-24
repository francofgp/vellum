using System.Globalization;
using System.Text.Json;

namespace Vellum.Core.Retrieval;

public sealed record WorkManifestLink(
    string? ManifestPathOrMagnet,
    string? InfoHashHex,
    int? FileIndex,
    string? FileName)
{
    public bool HasManifestReference =>
        !string.IsNullOrWhiteSpace(ManifestPathOrMagnet) ||
        !string.IsNullOrWhiteSpace(InfoHashHex);

    public bool HasFileSelection =>
        FileIndex.HasValue || !string.IsNullOrWhiteSpace(FileName);

    public static WorkManifestLink? TryExtract(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(metadataJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var root = doc.RootElement;
            var manifest = TryReadString(root, "manifest", "manifest_path", "torrent", "magnet");
            var infoHash = TryReadString(root, "info_hash", "infohash");
            var fileIndex = TryReadInt(root, "file_index", "manifest_file_index");
            var fileName = TryReadString(root, "file_name", "manifest_file", "file");

            if (manifest is null && infoHash is null && !fileIndex.HasValue && fileName is null)
            {
                return null;
            }

            return new WorkManifestLink(manifest, infoHash, fileIndex, fileName);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? TryReadString(JsonElement root, params string[] propertyNames)
    {
        foreach (var name in propertyNames)
        {
            if (TryGetPropertyIgnoreCase(root, name, out var prop) &&
                prop.ValueKind == JsonValueKind.String)
            {
                var value = prop.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value;
                }
            }
        }

        return null;
    }

    private static int? TryReadInt(JsonElement root, params string[] propertyNames)
    {
        foreach (var name in propertyNames)
        {
            if (!TryGetPropertyIgnoreCase(root, name, out var prop))
            {
                continue;
            }

            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var intVal))
            {
                return intVal;
            }

            if (prop.ValueKind == JsonValueKind.String &&
                int.TryParse(prop.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement root, string name, out JsonElement value)
    {
        if (root.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}
