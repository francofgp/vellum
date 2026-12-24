using Vellum.Core.Manifests;

namespace Vellum.Core.Abstractions;

public sealed record TorrentEngineOptions
{
    public bool LoopbackOnly { get; init; }
    public bool EnableDht { get; init; } = true;
    public int ListenPort { get; init; }
}

public sealed record TorrentMetadataFetchResult(
    byte[] TorrentBytes,
    TorrentManifest Manifest,
    string CachedManifestPath);

public sealed record TorrentFileSelection(
    int? FileIndex,
    string? FileName);

public sealed record TorrentSelectiveDownloadRequest(
    byte[]? ManifestBytes,
    string? MagnetUri,
    TorrentFileSelection Selection,
    string StagingDirectory,
    TimeSpan Timeout,
    IProgress<string>? Progress);

public sealed record TorrentSelectiveDownloadResult(
    TorrentManifest Manifest,
    ManifestFileEntry SelectedFile,
    string StagedFilePath);

public interface ITorrentEngine
{
    Task<byte[]> FetchMetadataAsync(
        string magnetUri,
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken ct = default);

    Task<TorrentSelectiveDownloadResult> DownloadSingleFileAsync(
        TorrentSelectiveDownloadRequest request,
        CancellationToken ct = default);
}
