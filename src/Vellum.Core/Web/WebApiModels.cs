using System.Text.Json.Serialization;
using Vellum.Core.Diagnostics;

namespace Vellum.Core.Web;

public sealed record WebStatusResponse(
    [property: JsonPropertyName("healthy")] bool Healthy,
    [property: JsonPropertyName("runtime_version")] string RuntimeVersion,
    [property: JsonPropertyName("operating_system")] string OperatingSystem,
    [property: JsonPropertyName("library_directory")] string LibraryDirectory,
    [property: JsonPropertyName("output_directory")] string OutputDirectory,
    [property: JsonPropertyName("sqlite_version")] string? SqliteVersion,
    [property: JsonPropertyName("fts5_available")] bool Fts5Available,
    [property: JsonPropertyName("available_disk_bytes")] long? AvailableDiskBytes,
    [property: JsonPropertyName("catalog_count")] int CatalogCount,
    [property: JsonPropertyName("total_works")] long TotalWorks,
    [property: JsonPropertyName("total_size_bytes")] long TotalSizeBytes,
    [property: JsonPropertyName("bound_url")] string BoundUrl,
    [property: JsonPropertyName("checks")] IReadOnlyList<DoctorCheck> Checks);

public sealed class WebRetrieveRequest
{
    [JsonPropertyName("mode")]
    public string? Mode { get; set; }

    [JsonPropertyName("identifier")]
    public string? Identifier { get; set; }

    [JsonPropertyName("manifest")]
    public string? Manifest { get; set; }

    [JsonPropertyName("file")]
    public string? File { get; set; }

    [JsonPropertyName("peers")]
    public bool Peers { get; set; }

    [JsonPropertyName("expected_hash")]
    public string? ExpectedHash { get; set; }

    [JsonPropertyName("force")]
    public bool Force { get; set; }

    [JsonPropertyName("timeout_seconds")]
    public int? TimeoutSeconds { get; set; }
}

public sealed record WebErrorResponse(
    [property: JsonPropertyName("error")] string Error,
    [property: JsonPropertyName("exit_code")] int ExitCode);
