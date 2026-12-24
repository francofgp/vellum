using System.Text.Json.Serialization;

namespace Vellum.Core.Manifests;

public sealed record ManifestFileEntry(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("relative_path")] string RelativePath,
    [property: JsonPropertyName("length_bytes")] long LengthBytes);

public sealed record TorrentManifest(
    [property: JsonPropertyName("info_hash")] string InfoHashHex,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("piece_length")] long PieceLength,
    [property: JsonPropertyName("total_length_bytes")] long TotalLengthBytes,
    [property: JsonPropertyName("is_single_file")] bool IsSingleFile,
    [property: JsonPropertyName("trackers")] IReadOnlyList<string> Trackers,
    [property: JsonPropertyName("files")] IReadOnlyList<ManifestFileEntry> Files);

public sealed record ManifestVerificationResult(
    [property: JsonPropertyName("verified")] bool Verified,
    [property: JsonPropertyName("info_hash")] string InfoHashHex,
    [property: JsonPropertyName("expected_info_hash")] string ExpectedInfoHashHex,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("file_count")] int FileCount,
    [property: JsonPropertyName("total_length_bytes")] long TotalLengthBytes);

public sealed record ManifestFetchResult(
    [property: JsonPropertyName("info_hash")] string InfoHashHex,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("piece_length")] long PieceLength,
    [property: JsonPropertyName("total_length_bytes")] long TotalLengthBytes,
    [property: JsonPropertyName("is_single_file")] bool IsSingleFile,
    [property: JsonPropertyName("file_count")] int FileCount,
    [property: JsonPropertyName("cached_path")] string CachedPath,
    [property: JsonPropertyName("trackers")] IReadOnlyList<string> Trackers,
    [property: JsonPropertyName("files")] IReadOnlyList<ManifestFileEntry> Files);
