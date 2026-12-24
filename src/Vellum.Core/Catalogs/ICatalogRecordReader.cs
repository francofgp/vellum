namespace Vellum.Core.Catalogs;

public readonly record struct CatalogField(
    string Name,
    string? StringValue,
    string? RawJsonValue = null);

public interface ICatalogRecordReader
{
    bool CanRead(string filePath);

    IAsyncEnumerable<IReadOnlyList<CatalogField>> ReadRecordsAsync(
        Stream stream,
        string filePath,
        CancellationToken cancellationToken = default);
}
