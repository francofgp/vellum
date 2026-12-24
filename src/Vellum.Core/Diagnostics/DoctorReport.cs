using System.Text.Json.Serialization;

namespace Vellum.Core.Diagnostics;

public sealed record DoctorCheck(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("detail")] string Detail);

public sealed record DoctorReport(
    [property: JsonPropertyName("healthy")] bool Healthy,
    [property: JsonPropertyName("runtime_version")] string RuntimeVersion,
    [property: JsonPropertyName("os")] string OperatingSystem,
    [property: JsonPropertyName("library_directory")] string LibraryDirectory,
    [property: JsonPropertyName("library_directory_exists")] bool LibraryDirectoryExists,
    [property: JsonPropertyName("library_directory_writable")] bool LibraryDirectoryWritable,
    [property: JsonPropertyName("sqlite_version")] string? SqliteVersion,
    [property: JsonPropertyName("fts5_available")] bool Fts5Available,
    [property: JsonPropertyName("available_disk_bytes")] long? AvailableDiskBytes,
    [property: JsonPropertyName("checks")] IReadOnlyList<DoctorCheck> Checks);
