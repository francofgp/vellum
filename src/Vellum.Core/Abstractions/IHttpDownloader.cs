namespace Vellum.Core.Abstractions;

public sealed record HttpTransferResult(long BytesWritten, Uri FinalUri);

public interface IHttpDownloader
{
    Task<string> GetStringAsync(
        Uri uri,
        long maxBytes,
        CancellationToken cancellationToken = default);

    Task<HttpTransferResult> DownloadToFileAsync(
        Uri uri,
        string destinationPath,
        long maxBytes,
        CancellationToken cancellationToken = default);
}
