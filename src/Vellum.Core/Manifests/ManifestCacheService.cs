using System.Globalization;
using Vellum.Core.Abstractions;
using Vellum.Core.Retrieval;

namespace Vellum.Core.Manifests;

public sealed class ManifestCacheService
{
    private const string TempManifestPrefix = ".vellum-manifest-";
    private const string TempMetadataWorkPrefix = ".vellum-meta-work-";

    private readonly ITorrentEngine _torrentEngine;

    public ManifestCacheService(ITorrentEngine torrentEngine)
    {
        ArgumentNullException.ThrowIfNull(torrentEngine);
        _torrentEngine = torrentEngine;
    }

    public static string GetManifestsDirectory(string libraryDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryDirectory);
        return Path.Combine(Path.GetFullPath(libraryDirectory), "manifests");
    }

    public static string GetCachedManifestPath(string libraryDirectory, string infoHashHex)
    {
        var normalized = ManifestParser.NormalizeInfoHashHex(infoHashHex);
        return Path.Combine(GetManifestsDirectory(libraryDirectory), $"{normalized}.torrent");
    }

    public static bool TryGetExistingCachedManifestPath(
        string libraryDirectory,
        string infoHashHex,
        out string cachedPath)
    {
        cachedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(libraryDirectory) || string.IsNullOrWhiteSpace(infoHashHex))
        {
            return false;
        }

        try
        {
            var candidate = GetCachedManifestPath(libraryDirectory, infoHashHex);
            var info = new FileInfo(candidate);
            if (info.Exists && info.LinkTarget is null && !Directory.Exists(candidate))
            {
                cachedPath = candidate;
                return true;
            }
        }
        catch (VellumUsageException)
        {
        }

        return false;
    }

    public static TorrentMetadataFetchResult CacheManifest(
        string libraryDirectory,
        byte[] rawTorrentBytes,
        string? expectedInfoHashHex = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryDirectory);
        ArgumentNullException.ThrowIfNull(rawTorrentBytes);

        if (rawTorrentBytes.Length == 0)
        {
            throw new VellumIntegrityException("Manifest payload is empty.");
        }

        if (rawTorrentBytes.Length > ManifestParser.MaxManifestSizeBytes)
        {
            throw new VellumIntegrityException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Manifest payload exceeds maximum allowed size of {0} bytes.",
                    ManifestParser.MaxManifestSizeBytes));
        }

        var manifest = ManifestParser.Parse(rawTorrentBytes);
        if (!string.IsNullOrWhiteSpace(expectedInfoHashHex))
        {
            ManifestParser.VerifyInfoHash(manifest, expectedInfoHashHex);
        }

        var manifestsDir = GetManifestsDirectory(libraryDirectory);
        Directory.CreateDirectory(manifestsDir);

        var destinationPath = GetCachedManifestPath(libraryDirectory, manifest.InfoHashHex);
        var destinationInfo = new FileInfo(destinationPath);
        if (destinationInfo.LinkTarget is not null)
        {
            throw new VellumIntegrityException(
                $"Refusing to cache Manifest over symbolic link '{destinationPath}'.");
        }

        if (Directory.Exists(destinationPath))
        {
            throw new VellumOperationalException(
                $"Cannot cache Manifest because destination path '{destinationPath}' is a directory.");
        }

        var tempPath = Path.Combine(manifestsDir, $"{TempManifestPrefix}{Guid.NewGuid():N}.tmp");
        var moved = false;
        try
        {
            File.WriteAllBytes(tempPath, rawTorrentBytes);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            File.Move(tempPath, destinationPath, overwrite: true);
            moved = true;
        }
        catch (VellumException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new VellumOperationalException(
                $"Failed to cache Manifest to '{destinationPath}': {ex.Message}",
                ex);
        }
        finally
        {
            if (!moved)
            {
                ArtifactPublisher.TryDeleteStagedFile(tempPath);
            }
        }

        return new TorrentMetadataFetchResult(rawTorrentBytes, manifest, destinationPath);
    }

    public async Task<ManifestFetchResult> FetchAndCacheAsync(
        string libraryDirectory,
        string magnetUri,
        TimeSpan timeout,
        IInteractionService interaction,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryDirectory);
        ArgumentNullException.ThrowIfNull(interaction);

        var expectedInfoHashHex = MagnetUriParser.ParseV1InfoHashHex(magnetUri);

        if (timeout <= TimeSpan.Zero)
        {
            throw new VellumUsageException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Timeout must be a positive number of seconds (got {0:0.#}).",
                    timeout.TotalSeconds));
        }

        cancellationToken.ThrowIfCancellationRequested();

        interaction.WriteWarning(TorrentRetrievalService.PrivacyNotice);
        interaction.WriteStderrLine("Connecting to BitTorrent peers to fetch Manifest metadata via BEP-9...");

        var manifestsDir = GetManifestsDirectory(libraryDirectory);
        Directory.CreateDirectory(manifestsDir);
        var tempWorkingDir = Path.Combine(manifestsDir, $"{TempMetadataWorkPrefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempWorkingDir);

        try
        {
            var rawTorrentBytes = await _torrentEngine.FetchMetadataAsync(
                magnetUri.Trim(),
                tempWorkingDir,
                timeout,
                cancellationToken);

            var cached = CacheManifest(libraryDirectory, rawTorrentBytes, expectedInfoHashHex);
            interaction.WriteStderrLine(
                $"Cached verified Manifest '{cached.Manifest.Name}' ({cached.Manifest.InfoHashHex}) at {cached.CachedManifestPath}");

            return ToFetchResult(cached);
        }
        finally
        {
            TorrentRetrievalService.TryDeleteDirectory(tempWorkingDir);
        }
    }

    public static ManifestFetchResult ToFetchResult(TorrentMetadataFetchResult cached)
    {
        ArgumentNullException.ThrowIfNull(cached);

        var manifest = cached.Manifest;
        return new ManifestFetchResult(
            InfoHashHex: manifest.InfoHashHex,
            Name: manifest.Name,
            PieceLength: manifest.PieceLength,
            TotalLengthBytes: manifest.TotalLengthBytes,
            IsSingleFile: manifest.IsSingleFile,
            FileCount: manifest.Files.Count,
            CachedPath: cached.CachedManifestPath,
            Trackers: manifest.Trackers,
            Files: manifest.Files);
    }
}
