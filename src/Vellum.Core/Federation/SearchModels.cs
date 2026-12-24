using System.Text.Json.Serialization;

namespace Vellum.Core.Federation;

public static class SearchMatchModes
{
    public const string Identifier = "identifier";
    public const string Fts5 = "fts5";
}

public sealed record SearchQuery(
    string? Query = null,
    string? Author = null,
    string? Title = null,
    string Catalog = CatalogSearchService.AllCatalogsFilter,
    int Limit = 20,
    int Offset = 0);

public sealed record SearchHit(
    [property: JsonPropertyName("catalog")] string Catalog,
    [property: JsonPropertyName("row_id")] long RowId,
    [property: JsonPropertyName("external_id")] string? ExternalId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("authors")] string? Authors,
    [property: JsonPropertyName("year")] int? Year,
    [property: JsonPropertyName("language")] string? Language,
    [property: JsonPropertyName("format")] string? Format,
    [property: JsonPropertyName("doi")] string? Doi,
    [property: JsonPropertyName("isbn")] string? Isbn,
    [property: JsonPropertyName("content_hash")] string? ContentHash,
    [property: JsonPropertyName("metadata_json")] string? MetadataJson,
    [property: JsonPropertyName("score")] double Score,
    [property: JsonPropertyName("match_mode")] string MatchMode);

public sealed record SearchResult(
    [property: JsonPropertyName("query")] string? Query,
    [property: JsonPropertyName("author")] string? Author,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("catalog_filter")] string CatalogFilter,
    [property: JsonPropertyName("total_returned")] int TotalReturned,
    [property: JsonPropertyName("searched_catalogs")] IReadOnlyList<string> SearchedCatalogs,
    [property: JsonPropertyName("hits")] IReadOnlyList<SearchHit> Hits);
