using System.Text.Json.Serialization;
using Vellum.Core.Catalogs;
using Vellum.Core.Configuration;
using Vellum.Core.Diagnostics;
using Vellum.Core.Federation;
using Vellum.Core.Manifests;
using Vellum.Core.Retrieval;
using Vellum.Core.Web;

namespace Vellum.Core.Serialization;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(VellumConfigFile))]
[JsonSerializable(typeof(DoctorReport))]
[JsonSerializable(typeof(DoctorCheck))]
[JsonSerializable(typeof(ManifestFileEntry))]
[JsonSerializable(typeof(TorrentManifest))]
[JsonSerializable(typeof(ManifestVerificationResult))]
[JsonSerializable(typeof(ManifestFetchResult))]
[JsonSerializable(typeof(OpenAlexWorkResponse))]
[JsonSerializable(typeof(OpenAlexOpenAccessInfo))]
[JsonSerializable(typeof(OpenAlexLocation))]
[JsonSerializable(typeof(RetrievalResult))]
[JsonSerializable(typeof(CatalogInfo))]
[JsonSerializable(typeof(CatalogListResult))]
[JsonSerializable(typeof(CatalogImportResult))]
[JsonSerializable(typeof(CatalogRemoveResult))]
[JsonSerializable(typeof(CatalogProviderInfo))]
[JsonSerializable(typeof(CatalogProviderListResult))]
[JsonSerializable(typeof(ColumnMappingFile))]
[JsonSerializable(typeof(SearchHit))]
[JsonSerializable(typeof(SearchResult))]
[JsonSerializable(typeof(WebStatusResponse))]
[JsonSerializable(typeof(WebRetrieveRequest))]
[JsonSerializable(typeof(WebErrorResponse))]
public sealed partial class VellumJsonContext : JsonSerializerContext
{
}
