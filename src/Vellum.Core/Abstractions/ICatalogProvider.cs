using Vellum.Core.Catalogs;

namespace Vellum.Core.Abstractions;

public sealed record CatalogBuildRequest(
    string LibraryDirectory,
    string? CatalogNameOverride = null,
    string? SourcePathOverride = null,
    Uri? SourceUrlOverride = null,
    long MaxDownloadBytes = CatalogBuildRequest.DefaultMaxDownloadBytes,
    IProgress<string>? Progress = null)
{
    public const long DefaultMaxDownloadBytes = 2L * 1024 * 1024 * 1024;
}

public interface ICatalogProvider
{
    string Name { get; }
    string Description { get; }
    string DefaultSourceUrl { get; }

    Task<CatalogImportResult> BuildAsync(
        CatalogBuildRequest request,
        CancellationToken cancellationToken = default);
}
