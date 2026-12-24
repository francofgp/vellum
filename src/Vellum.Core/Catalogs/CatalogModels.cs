using System.Text.Json.Serialization;

namespace Vellum.Core.Catalogs;

public sealed record WorkRecord
{
    public string? ExternalId { get; init; }
    public required string Title { get; init; }
    public string? Authors { get; init; }
    public int? Year { get; init; }
    public string? Language { get; init; }
    public string? Format { get; init; }
    public string? Doi { get; init; }
    public string? Isbn { get; init; }
    public string? ContentHash { get; init; }
    public string? MetadataJson { get; init; }
}

public sealed record CatalogInfo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("schema_version")] string SchemaVersion,
    [property: JsonPropertyName("built_at_utc")] DateTimeOffset? BuiltAtUtc,
    [property: JsonPropertyName("work_count")] long WorkCount,
    [property: JsonPropertyName("size_bytes")] long SizeBytes,
    [property: JsonPropertyName("source_sha256")] string? SourceSha256,
    [property: JsonPropertyName("database_path")] string DatabasePath);

public sealed record CatalogListResult(
    [property: JsonPropertyName("library_directory")] string LibraryDirectory,
    [property: JsonPropertyName("catalog_count")] int CatalogCount,
    [property: JsonPropertyName("total_works")] long TotalWorks,
    [property: JsonPropertyName("total_size_bytes")] long TotalSizeBytes,
    [property: JsonPropertyName("catalogs")] IReadOnlyList<CatalogInfo> Catalogs);

public sealed record CatalogBuildOptions
{
    public required string LibraryDirectory { get; init; }
    public required string CatalogName { get; init; }
    public required string Provider { get; init; }
    public string? SourceSha256 { get; init; }
    public int BatchSize { get; init; } = CatalogBuilder.DefaultBatchSize;
}

public sealed record CatalogBuildResult(
    CatalogInfo Catalog,
    long WorksImported,
    long RowsSkipped);

public sealed record CatalogImportRequest
{
    public required string LibraryDirectory { get; init; }
    public required string CatalogName { get; init; }
    public required string SourceFilePath { get; init; }
    public ColumnMappingOverrides? ColumnOverrides { get; init; }
    public bool KeepExtra { get; init; }
    public int BatchSize { get; init; } = CatalogBuilder.DefaultBatchSize;
}

public sealed record CatalogImportResult(
    [property: JsonPropertyName("catalog")] CatalogInfo Catalog,
    [property: JsonPropertyName("rows_read")] long RowsRead,
    [property: JsonPropertyName("works_imported")] long WorksImported,
    [property: JsonPropertyName("rows_skipped")] long RowsSkipped,
    [property: JsonPropertyName("duration_ms")] long DurationMs);

public sealed record CatalogRemoveResult(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("database_path")] string DatabasePath,
    [property: JsonPropertyName("removed")] bool Removed);

public sealed record CatalogProviderInfo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("default_source_url")] string DefaultSourceUrl);

public sealed record CatalogProviderListResult(
    [property: JsonPropertyName("provider_count")] int ProviderCount,
    [property: JsonPropertyName("providers")] IReadOnlyList<CatalogProviderInfo> Providers);

public sealed record ColumnMappingOverrides
{
    public string? Title { get; init; }
    public string? Authors { get; init; }
    public string? Year { get; init; }
    public string? Doi { get; init; }
    public string? Isbn { get; init; }
    public string? ExternalId { get; init; }
    public string? Language { get; init; }
    public string? Format { get; init; }
    public string? ContentHash { get; init; }

    public ColumnMappingOverrides MergeWith(ColumnMappingOverrides? higherPrecedence)
    {
        if (higherPrecedence is null)
        {
            return this;
        }

        return new ColumnMappingOverrides
        {
            Title = FirstNonWhiteSpace(higherPrecedence.Title, Title),
            Authors = FirstNonWhiteSpace(higherPrecedence.Authors, Authors),
            Year = FirstNonWhiteSpace(higherPrecedence.Year, Year),
            Doi = FirstNonWhiteSpace(higherPrecedence.Doi, Doi),
            Isbn = FirstNonWhiteSpace(higherPrecedence.Isbn, Isbn),
            ExternalId = FirstNonWhiteSpace(higherPrecedence.ExternalId, ExternalId),
            Language = FirstNonWhiteSpace(higherPrecedence.Language, Language),
            Format = FirstNonWhiteSpace(higherPrecedence.Format, Format),
            ContentHash = FirstNonWhiteSpace(higherPrecedence.ContentHash, ContentHash)
        };
    }

    private static string? FirstNonWhiteSpace(string? primary, string? fallback) =>
        !string.IsNullOrWhiteSpace(primary) ? primary.Trim() :
        !string.IsNullOrWhiteSpace(fallback) ? fallback.Trim() :
        null;
}

public sealed class ColumnMappingFile
{
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("authors")]
    public string? Authors { get; set; }

    [JsonPropertyName("year")]
    public string? Year { get; set; }

    [JsonPropertyName("doi")]
    public string? Doi { get; set; }

    [JsonPropertyName("isbn")]
    public string? Isbn { get; set; }

    [JsonPropertyName("external_id")]
    public string? ExternalId { get; set; }

    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("language")]
    public string? Language { get; set; }

    [JsonPropertyName("format")]
    public string? Format { get; set; }

    [JsonPropertyName("content_hash")]
    public string? ContentHash { get; set; }

    [JsonPropertyName("hash")]
    public string? Hash { get; set; }

    public ColumnMappingOverrides ToOverrides() =>
        new()
        {
            Title = Title,
            Authors = Authors,
            Year = Year,
            Doi = Doi,
            Isbn = Isbn,
            ExternalId = !string.IsNullOrWhiteSpace(ExternalId) ? ExternalId : Id,
            Language = Language,
            Format = Format,
            ContentHash = !string.IsNullOrWhiteSpace(ContentHash) ? ContentHash : Hash
        };
}
