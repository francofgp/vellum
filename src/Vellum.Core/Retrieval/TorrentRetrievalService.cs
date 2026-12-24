using System.Globalization;
using Vellum.Core.Abstractions;
using Vellum.Core.Manifests;

namespace Vellum.Core.Retrieval;

public sealed record TorrentRetrievalRequest(
    string? ManifestPath,
    string? MagnetUri,
    TorrentFileSelection Selection,
    string OutputDirectory,
    bool Force,
    TimeSpan Timeout,
    string? Identifier = null,
    string? WorkTitle = null,
    string? ExpectedContentHash = null);

public sealed class TorrentRetrievalService
{
    public const string ProviderName = "bittorrent";
    public const string StagingDirectoryPrefix = ".vellum-bt-stage-";
    public const string PrivacyNotice =
        "Peer-to-peer notice: Connecting to BitTorrent swarms exposes your public IP address to trackers and peers.";

    private readonly ITorrentEngine _torrentEngine;
    private readonly ArtifactPublisher _publisher;

    public TorrentRetrievalService(
        ITorrentEngine torrentEngine,
        ArtifactPublisher publisher)
    {
        ArgumentNullException.ThrowIfNull(torrentEngine);
        ArgumentNullException.ThrowIfNull(publisher);

        _torrentEngine = torrentEngine;
        _publisher = publisher;
    }

    public async Task<RetrievalResult> RetrieveAsync(
        TorrentRetrievalRequest request,
        IInteractionService interaction,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(interaction);

        var hasManifestPath = !string.IsNullOrWhiteSpace(request.ManifestPath);
        var hasMagnetUri = !string.IsNullOrWhiteSpace(request.MagnetUri);
        if (hasManifestPath == hasMagnetUri)
        {
            throw new VellumUsageException("Specify either a local Manifest path or a magnet URI.");
        }

        if (string.IsNullOrWhiteSpace(request.OutputDirectory))
        {
            throw new VellumUsageException("Output directory cannot be empty.");
        }

        if (request.Timeout <= TimeSpan.Zero)
        {
            throw new VellumUsageException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Retrieval timeout must be positive (got {0:0.#} seconds).",
                    request.Timeout.TotalSeconds));
        }

        ParsedContentHash? expectedHash = null;
        if (!string.IsNullOrWhiteSpace(request.ExpectedContentHash))
        {
            expectedHash = ContentHashVerifier.Parse(request.ExpectedContentHash);
        }

        var fullOutputDir = Path.GetFullPath(request.OutputDirectory);
        byte[]? manifestBytes = null;

        if (hasManifestPath)
        {
            manifestBytes = await ReadValidatedManifestBytesAsync(request.ManifestPath!, cancellationToken);
            var preParsedManifest = ManifestParser.Parse(manifestBytes);
            var preSelected = ManifestFileSelector.Select(preParsedManifest, request.Selection);
            var preFileName = ManifestFileSelector.ExtractLeafFileName(preSelected.RelativePath);
            ArtifactPublisher.ValidateFileName(preFileName);
            ArtifactPublisher.EnsureDestinationWritable(fullOutputDir, preFileName, request.Force);
        }
        else
        {
            _ = MagnetUriParser.ParseV1InfoHashHex(request.MagnetUri!);
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Mandatory public-IP privacy warning routed strictly to stderr.
        interaction.WriteWarning(PrivacyNotice);

        Directory.CreateDirectory(fullOutputDir);
        var stagingDir = Path.Combine(fullOutputDir, $"{StagingDirectoryPrefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);

        try
        {
            var progress = new ImmediateProgress<string>(interaction.WriteStderrLine);
            var downloadRequest = new TorrentSelectiveDownloadRequest(
                ManifestBytes: manifestBytes,
                MagnetUri: hasMagnetUri ? request.MagnetUri!.Trim() : null,
                Selection: request.Selection,
                StagingDirectory: stagingDir,
                Timeout: request.Timeout,
                Progress: progress);

            var downloaded = await _torrentEngine.DownloadSingleFileAsync(downloadRequest, cancellationToken);

            var stagedPath = Path.GetFullPath(downloaded.StagedFilePath);
            EnsureInsideDirectory(stagedPath, stagingDir);

            var stagedInfo = new FileInfo(stagedPath);
            if (stagedInfo.LinkTarget is not null)
            {
                throw new VellumIntegrityException(
                    $"Staged Artifact '{stagedPath}' is a symbolic link; only regular files are accepted.");
            }

            if (Directory.Exists(stagedPath) || !stagedInfo.Exists)
            {
                throw new VellumIntegrityException(
                    $"Staged Artifact '{stagedPath}' does not exist or is not a regular file.");
            }

            if (stagedInfo.Length != downloaded.SelectedFile.LengthBytes)
            {
                throw new VellumIntegrityException(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Staged Artifact byte length mismatch for '{0}': expected {1} bytes, actual {2} bytes.",
                        downloaded.SelectedFile.RelativePath,
                        downloaded.SelectedFile.LengthBytes,
                        stagedInfo.Length));
            }

            var publishedFileName = ManifestFileSelector.ExtractLeafFileName(downloaded.SelectedFile.RelativePath);
            ArtifactPublisher.ValidateFileName(publishedFileName);

            interaction.WriteStderrLine("Verifying staged Artifact integrity and computing SHA-256...");
            var sha256 = await _publisher.ComputeSha256Async(stagedPath, cancellationToken);

            if (expectedHash is not null)
            {
                await ContentHashVerifier.VerifyFileAsync(stagedPath, expectedHash, sha256, cancellationToken);
            }

            var publishedPath = _publisher.PublishAtomically(
                stagedPath,
                fullOutputDir,
                publishedFileName,
                request.Force);

            interaction.WriteStderrLine($"Published verified Artifact to {publishedPath}");

            return new RetrievalResult(
                Identifier: string.IsNullOrWhiteSpace(request.Identifier)
                    ? downloaded.Manifest.InfoHashHex
                    : request.Identifier.Trim(),
                Provider: ProviderName,
                Title: string.IsNullOrWhiteSpace(request.WorkTitle)
                    ? downloaded.Manifest.Name
                    : request.WorkTitle.Trim(),
                ArtifactPath: publishedPath,
                FileName: publishedFileName,
                SizeBytes: downloaded.SelectedFile.LengthBytes,
                Sha256: sha256,
                OriginUrl: $"btih:{downloaded.Manifest.InfoHashHex}/{downloaded.SelectedFile.RelativePath}",
                Verified: true,
                InfoHash: downloaded.Manifest.InfoHashHex,
                ManifestFileIndex: downloaded.SelectedFile.Index,
                ManifestRelativePath: downloaded.SelectedFile.RelativePath,
                ExpectedHash: expectedHash?.HexLower);
        }
        finally
        {
            TryDeleteDirectory(stagingDir);
        }
    }

    internal static void TryDeleteDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (!Directory.Exists(path))
                {
                    return;
                }

                Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 4)
                {
                    return;
                }

                Thread.Sleep(25 * (attempt + 1));
            }
        }
    }

    private static async Task<byte[]> ReadValidatedManifestBytesAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        if (Directory.Exists(filePath))
        {
            throw new VellumOperationalException($"Manifest path is a directory, not a file: '{filePath}'.");
        }

        if (!File.Exists(filePath))
        {
            throw new VellumOperationalException($"Manifest file not found: '{filePath}'.");
        }

        try
        {
            var info = new FileInfo(filePath);
            if (info.Length > ManifestParser.MaxManifestSizeBytes)
            {
                throw new VellumIntegrityException(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Manifest file '{0}' exceeds maximum allowed size of {1} bytes.",
                        filePath,
                        ManifestParser.MaxManifestSizeBytes));
            }

            return await File.ReadAllBytesAsync(filePath, cancellationToken);
        }
        catch (VellumException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new VellumOperationalException($"Failed to read Manifest file '{filePath}': {ex.Message}", ex);
        }
    }

    private static void EnsureInsideDirectory(string candidatePath, string rootDirectory)
    {
        var fullRoot = Path.GetFullPath(rootDirectory);
        var normalizedRoot = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        var fullCandidate = Path.GetFullPath(candidatePath);

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!fullCandidate.StartsWith(normalizedRoot, comparison))
        {
            throw new VellumIntegrityException(
                $"Staged Artifact path '{fullCandidate}' escapes staging directory '{fullRoot}'.");
        }
    }

    private sealed class ImmediateProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
