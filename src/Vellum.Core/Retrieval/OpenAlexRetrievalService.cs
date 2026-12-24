using System.Globalization;
using System.Text.Json.Serialization;
using Vellum.Core.Abstractions;

namespace Vellum.Core.Retrieval;

public sealed record OpenAlexRetrievalRequest(
    string Identifier,
    string OutputDirectory,
    long MaxBytes,
    bool Force,
    TimeSpan Timeout);

public sealed record RetrievalResult(
    [property: JsonPropertyName("identifier")] string Identifier,
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("artifact_path")] string ArtifactPath,
    [property: JsonPropertyName("file_name")] string FileName,
    [property: JsonPropertyName("size_bytes")] long SizeBytes,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("origin_url")] string OriginUrl,
    [property: JsonPropertyName("verified")] bool Verified,
    [property: JsonPropertyName("info_hash")] string? InfoHash = null,
    [property: JsonPropertyName("manifest_file_index")] int? ManifestFileIndex = null,
    [property: JsonPropertyName("manifest_relative_path")] string? ManifestRelativePath = null,
    [property: JsonPropertyName("expected_hash")] string? ExpectedHash = null);

public sealed class OpenAlexRetrievalService
{
    public const string ProviderName = "openalex";

    private readonly OpenAlexClient _openAlexClient;
    private readonly IHttpDownloader _downloader;
    private readonly ArtifactPublisher _publisher;

    public OpenAlexRetrievalService(
        OpenAlexClient openAlexClient,
        IHttpDownloader downloader,
        ArtifactPublisher publisher)
    {
        ArgumentNullException.ThrowIfNull(openAlexClient);
        ArgumentNullException.ThrowIfNull(downloader);
        ArgumentNullException.ThrowIfNull(publisher);

        _openAlexClient = openAlexClient;
        _downloader = downloader;
        _publisher = publisher;
    }

    public async Task<RetrievalResult> RetrieveAsync(
        OpenAlexRetrievalRequest request,
        Action<string>? reportProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.OutputDirectory))
        {
            throw new VellumUsageException("Output directory cannot be empty.");
        }

        if (request.MaxBytes <= 0)
        {
            throw new VellumUsageException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Maximum Artifact size must be positive (got {0}).",
                    request.MaxBytes));
        }

        if (request.Timeout <= TimeSpan.Zero)
        {
            throw new VellumUsageException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Retrieval timeout must be positive (got {0:0.#} seconds).",
                    request.Timeout.TotalSeconds));
        }

        var normalizedDoi = OpenAlexClient.NormalizeDoi(request.Identifier);
        var fileName = ArtifactPublisher.BuildSafeDoiFileName(normalizedDoi);
        var fullOutputDir = Path.GetFullPath(request.OutputDirectory);

        ArtifactPublisher.EnsureDestinationWritable(fullOutputDir, fileName, request.Force);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(request.Timeout);
        var effectiveCt = timeoutCts.Token;

        string? stagedPath = null;
        try
        {
            reportProgress?.Invoke($"Resolving Open Access Work for DOI {normalizedDoi} via OpenAlex...");
            var work = await _openAlexClient.GetWorkByDoiAsync(normalizedDoi, effectiveCt);

            stagedPath = ArtifactPublisher.CreateStagingPath(fullOutputDir);

            reportProgress?.Invoke($"Retrieving Open Access PDF Artifact from {work.BestPdfUri}...");
            var transfer = await _downloader.DownloadToFileAsync(
                work.BestPdfUri,
                stagedPath,
                request.MaxBytes,
                effectiveCt);

            reportProgress?.Invoke("Verifying PDF framing and computing SHA-256...");
            _publisher.ValidatePdfFile(stagedPath);
            var sha256 = await _publisher.ComputeSha256Async(stagedPath, effectiveCt);

            var publishedPath = _publisher.PublishAtomically(
                stagedPath,
                fullOutputDir,
                fileName,
                request.Force);

            reportProgress?.Invoke($"Published verified Artifact to {publishedPath}");

            return new RetrievalResult(
                Identifier: normalizedDoi,
                Provider: ProviderName,
                Title: work.Title,
                ArtifactPath: publishedPath,
                FileName: fileName,
                SizeBytes: transfer.BytesWritten,
                Sha256: sha256,
                OriginUrl: transfer.FinalUri.AbsoluteUri,
                Verified: true);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new VellumOperationalException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Retrieval for DOI '{0}' timed out after {1:0.#} seconds.",
                    normalizedDoi,
                    request.Timeout.TotalSeconds),
                ex);
        }
        finally
        {
            if (stagedPath is not null)
            {
                ArtifactPublisher.TryDeleteStagedFile(stagedPath);
            }
        }
    }
}
