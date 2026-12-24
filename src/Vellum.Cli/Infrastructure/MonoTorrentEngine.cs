using System.Diagnostics;
using System.Globalization;
using System.Net;
using MonoTorrent;
using MonoTorrent.Client;
using Vellum.Core.Abstractions;
using Vellum.Core.Bencode;
using Vellum.Core.Manifests;

namespace Vellum.Cli.Infrastructure;

/// <summary>
/// Pure-C# BitTorrent engine adapter backed by MonoTorrent 3.0.2 behind <see cref="ITorrentEngine"/>.
/// Strictly enforces ADR-0006 Native AOT invariants: never calls SaveStateAsync/RestoreStateAsync,
/// disables all AutoSaveLoad* flags, and uses explicit per-operation cache directories.
/// </summary>
public sealed class MonoTorrentEngine : ITorrentEngine
{
    private static readonly TimeSpan s_stopGraceTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan s_progressReportInterval = TimeSpan.FromSeconds(2);

    private readonly TorrentEngineOptions _options;
    private readonly Func<string, long?> _availableDiskSpaceProvider;

    public MonoTorrentEngine(TorrentEngineOptions? options = null)
        : this(options ?? new TorrentEngineOptions(), QueryAvailableDiskSpaceBytes)
    {
    }

    internal MonoTorrentEngine(
        TorrentEngineOptions options,
        Func<string, long?> availableDiskSpaceProvider)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(availableDiskSpaceProvider);

        _options = options;
        _availableDiskSpaceProvider = availableDiskSpaceProvider;
    }

    public async Task<byte[]> FetchMetadataAsync(
        string magnetUri,
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            throw new VellumUsageException("Working directory must not be empty.");
        }

        if (timeout <= TimeSpan.Zero)
        {
            throw new VellumUsageException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Metadata fetch timeout must be positive (got {0:0.#} seconds).",
                    timeout.TotalSeconds));
        }

        var magnetLink = ValidateAndParseMagnet(magnetUri);
        ct.ThrowIfCancellationRequested();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        var fullWorkDir = Path.GetFullPath(workingDirectory);
        Directory.CreateDirectory(fullWorkDir);
        var cacheDir = Path.Combine(fullWorkDir, $".mt-meta-{Guid.NewGuid():N}");

        try
        {
            var (torrentBytes, _) = await FetchAndValidateMetadataCoreAsync(
                magnetLink,
                cacheDir,
                timeout,
                timeoutCts.Token,
                ct);
            return torrentBytes;
        }
        finally
        {
            TryDeleteDirectory(cacheDir);
        }
    }

    public async Task<TorrentSelectiveDownloadResult> DownloadSingleFileAsync(
        TorrentSelectiveDownloadRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var hasManifestBytes = request.ManifestBytes is { Length: > 0 };
        var hasMagnetUri = !string.IsNullOrWhiteSpace(request.MagnetUri);
        if (hasManifestBytes == hasMagnetUri)
        {
            throw new VellumUsageException("Specify either Manifest bytes or a magnet URI.");
        }

        if (string.IsNullOrWhiteSpace(request.StagingDirectory))
        {
            throw new VellumUsageException("Staging directory must not be empty.");
        }

        if (request.Timeout <= TimeSpan.Zero)
        {
            throw new VellumUsageException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Download timeout must be positive (got {0:0.#} seconds).",
                    request.Timeout.TotalSeconds));
        }

        ct.ThrowIfCancellationRequested();

        var stagingRoot = Path.GetFullPath(request.StagingDirectory);
        Directory.CreateDirectory(stagingRoot);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(request.Timeout);
        var effectiveCt = timeoutCts.Token;

        byte[] torrentBytes;
        TorrentManifest manifest;

        if (hasManifestBytes)
        {
            torrentBytes = request.ManifestBytes!;
            // Strictly validate Bencode, infohash, and file path safety BEFORE starting any BitTorrent I/O.
            manifest = ManifestParser.Parse(torrentBytes);
        }
        else
        {
            var magnetLink = ValidateAndParseMagnet(request.MagnetUri!);
            request.Progress?.Report("Fetching Manifest metadata from BitTorrent peers via BEP-9...");

            var metaCacheDir = Path.Combine(stagingRoot, "meta-cache");
            try
            {
                (torrentBytes, manifest) = await FetchAndValidateMetadataCoreAsync(
                    magnetLink,
                    metaCacheDir,
                    request.Timeout,
                    effectiveCt,
                    ct);
            }
            finally
            {
                TryDeleteDirectory(metaCacheDir);
            }
        }

        var selectedFile = ManifestFileSelector.Select(manifest, request.Selection);

        var boundaryOverhead = manifest.IsSingleFile
            ? 0L
            : Math.Min(Math.Max(0L, manifest.TotalLengthBytes - selectedFile.LengthBytes), 2L * manifest.PieceLength);
        var requiredBytes = selectedFile.LengthBytes > long.MaxValue - boundaryOverhead
            ? long.MaxValue
            : selectedFile.LengthBytes + boundaryOverhead;
        EnsureSufficientDiskSpace(stagingRoot, requiredBytes);

        Torrent torrent;
        try
        {
            torrent = Torrent.Load(torrentBytes);
        }
        catch (Exception ex)
        {
            throw new VellumIntegrityException($"Failed to load validated Manifest into BitTorrent engine: {ex.Message}", ex);
        }

        var loadedInfoHashHex = torrent.InfoHashes.V1?.ToHex();
        if (string.IsNullOrWhiteSpace(loadedInfoHashHex) ||
            !string.Equals(loadedInfoHashHex, manifest.InfoHashHex, StringComparison.OrdinalIgnoreCase))
        {
            throw new VellumIntegrityException(
                $"BitTorrent engine loaded mismatched v1 infohash '{loadedInfoHashHex ?? "<null>"}' (expected '{manifest.InfoHashHex}').");
        }

        if (torrent.Files.Count != manifest.Files.Count)
        {
            throw new VellumIntegrityException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "BitTorrent engine loaded {0} file(s), but Manifest parser found {1}.",
                    torrent.Files.Count,
                    manifest.Files.Count));
        }

        var filesDir = Path.Combine(stagingRoot, "files");
        var cacheDir = Path.Combine(stagingRoot, "cache");
        Directory.CreateDirectory(filesDir);
        Directory.CreateDirectory(cacheDir);

        string stagedFilePath;
        ClientEngine? engine = null;
        try
        {
            engine = CreateEngine(cacheDir);
            var manager = await engine.AddAsync(torrent, filesDir, CreateTorrentSettings());

            if (manager.Files.Count != manifest.Files.Count)
            {
                throw new VellumIntegrityException(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "BitTorrent manager initialized {0} file(s), expected {1}.",
                        manager.Files.Count,
                        manifest.Files.Count));
            }

            var targetFile = manager.Files[selectedFile.Index];
            var normalizedManagerPath = targetFile.Path.Replace('\\', '/');
            if (targetFile.Length != selectedFile.LengthBytes ||
                !string.Equals(normalizedManagerPath, selectedFile.RelativePath, StringComparison.Ordinal))
            {
                throw new VellumIntegrityException(
                    $"Selected Manifest file mismatch at index {selectedFile.Index}: expected '{selectedFile.RelativePath}' ({selectedFile.LengthBytes} bytes), engine reported '{normalizedManagerPath}' ({targetFile.Length} bytes).");
            }

            for (var i = 0; i < manager.Files.Count; i++)
            {
                var priority = i == selectedFile.Index ? Priority.Normal : Priority.DoNotDownload;
                await manager.SetFilePriorityAsync(manager.Files[i], priority);
            }

            request.Progress?.Report(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Retrieving Artifact [{selectedFile.Index}] '{selectedFile.RelativePath}' ({selectedFile.LengthBytes} bytes) via selective BitTorrent..."));

            await manager.StartAsync();

            var lastReport = Stopwatch.StartNew();
            while (!targetFile.BitField.AllTrue)
            {
                effectiveCt.ThrowIfCancellationRequested();

                if (manager.State == TorrentState.Error)
                {
                    throw new VellumOperationalException(
                        $"BitTorrent engine entered error state: {manager.Error?.Reason}");
                }

                if (request.Progress is not null && lastReport.Elapsed >= s_progressReportInterval)
                {
                    var pct = targetFile.BitField.PercentComplete;
                    request.Progress.Report(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"BitTorrent progress for '{selectedFile.RelativePath}': {pct:F1}% (peers: {manager.Peers.Available})"));
                    lastReport.Restart();
                }

                await Task.Delay(25, effectiveCt);
            }

            stagedFilePath = Path.GetFullPath(targetFile.FullPath);

            await engine.DiskManager.FlushAsync(manager);
            await manager.StopAsync(s_stopGraceTimeout);
            await engine.StopAllAsync(s_stopGraceTimeout);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new VellumOperationalException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "BitTorrent Retrieval for '{0}' timed out after {1:0.#} seconds.",
                    selectedFile.RelativePath,
                    request.Timeout.TotalSeconds),
                ex);
        }
        catch (VellumException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new VellumOperationalException(
                $"BitTorrent Retrieval for '{selectedFile.RelativePath}' failed: {ex.Message}",
                ex);
        }
        finally
        {
            if (engine is not null)
            {
                await StopEngineSafelyAsync(engine);
                engine.Dispose();
            }
        }

        EnsureInsideDirectory(stagedFilePath, filesDir);

        if (selectedFile.LengthBytes == 0 && !File.Exists(stagedFilePath))
        {
            var parent = Path.GetDirectoryName(stagedFilePath);
            if (!string.IsNullOrEmpty(parent))
            {
                EnsureInsideDirectory(parent, filesDir);
                Directory.CreateDirectory(parent);
            }

            File.WriteAllBytes(stagedFilePath, []);
        }

        var stagedInfo = new FileInfo(stagedFilePath);
        if (stagedInfo.LinkTarget is not null)
        {
            throw new VellumIntegrityException(
                $"Staged Artifact '{stagedFilePath}' is a symbolic link; only regular files are accepted.");
        }

        if (Directory.Exists(stagedFilePath) || !stagedInfo.Exists)
        {
            throw new VellumIntegrityException(
                $"Expected staged Artifact missing at '{stagedFilePath}'.");
        }

        if (stagedInfo.Length != selectedFile.LengthBytes)
        {
            throw new VellumIntegrityException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Staged Artifact byte length mismatch for '{0}': expected {1} bytes, actual {2} bytes.",
                    selectedFile.RelativePath,
                    selectedFile.LengthBytes,
                    stagedInfo.Length));
        }

        return new TorrentSelectiveDownloadResult(manifest, selectedFile, stagedFilePath);
    }

    private async Task<(byte[] TorrentBytes, TorrentManifest Manifest)> FetchAndValidateMetadataCoreAsync(
        MagnetLink magnetLink,
        string cacheDir,
        TimeSpan timeout,
        CancellationToken effectiveCt,
        CancellationToken userCt)
    {
        var expectedInfoHashHex = magnetLink.InfoHashes.V1!.ToHex();
        Directory.CreateDirectory(cacheDir);

        ClientEngine? engine = null;
        try
        {
            engine = CreateEngine(cacheDir);
            var rawMetadata = await engine.DownloadMetadataAsync(magnetLink, effectiveCt);

            if (rawMetadata.IsEmpty)
            {
                throw new VellumIntegrityException(
                    "BEP-9 metadata exchange returned an empty payload.");
            }

            return BuildCanonicalTorrentBytes(rawMetadata.Span, magnetLink, expectedInfoHashHex);
        }
        catch (OperationCanceledException ex) when (!userCt.IsCancellationRequested)
        {
            throw new VellumOperationalException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Timed out after {0:0.#} seconds while fetching Manifest metadata from peers.",
                    timeout.TotalSeconds),
                ex);
        }
        catch (VellumException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new VellumOperationalException(
                $"Failed to fetch Manifest metadata from BitTorrent peers: {ex.Message}",
                ex);
        }
        finally
        {
            if (engine is not null)
            {
                await StopEngineSafelyAsync(engine);
                engine.Dispose();
            }
        }
    }

    private static MagnetLink ValidateAndParseMagnet(string magnetUri)
    {
        if (string.IsNullOrWhiteSpace(magnetUri))
        {
            throw new VellumUsageException("Magnet URI must not be empty.");
        }

        var trimmed = magnetUri.Trim();
        if (!trimmed.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase))
        {
            throw new VellumUsageException(
                $"Invalid magnet URI '{magnetUri}'. Expected URI starting with 'magnet:?xt=urn:btih:...'.");
        }

        if (!MagnetLink.TryParse(trimmed, out var magnetLink) || magnetLink is null)
        {
            throw new VellumUsageException(
                $"Invalid magnet URI '{magnetUri}'. Could not parse BitTorrent magnet link parameters.");
        }

        if (magnetLink.InfoHashes.V1 is null)
        {
            throw new VellumUsageException(
                "Magnet URI does not contain a v1 SHA-1 infohash ('urn:btih:').");
        }

        return magnetLink;
    }

    private static (byte[] TorrentBytes, TorrentManifest Manifest) BuildCanonicalTorrentBytes(
        ReadOnlySpan<byte> rawMetadata,
        MagnetLink magnetLink,
        string expectedInfoHashHex)
    {
        var decoded = BencodeDecoder.Decode(rawMetadata);
        if (decoded is not BencodeDictionary dict)
        {
            throw new VellumIntegrityException("BEP-9 metadata payload must be a Bencode dictionary.");
        }

        ReadOnlySpan<byte> rawInfoBytes;
        if (!dict.TryGetValue("pieces", out _) && dict.TryGetValue("info", out var infoValue))
        {
            if (infoValue is not BencodeDictionary infoDict)
            {
                throw new VellumIntegrityException("BEP-9 metadata 'info' entry must be a Bencode dictionary.");
            }

            rawInfoBytes = infoDict.GetRawSpan(rawMetadata);
        }
        else
        {
            // Standard BEP-9 ut_metadata payload is the raw bencoded info dictionary itself.
            rawInfoBytes = rawMetadata;
        }

        var trackers = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (magnetLink.AnnounceUrls is not null)
        {
            foreach (var rawTracker in magnetLink.AnnounceUrls)
            {
                var tracker = rawTracker?.Trim();
                if (!string.IsNullOrWhiteSpace(tracker) && seen.Add(tracker))
                {
                    trackers.Add(tracker);
                }
            }
        }

        // Assemble canonical .torrent root dictionary with strictly sorted keys
        // ("announce" < "announce-list" < "info") while preserving raw info bytes verbatim.
        using var ms = new MemoryStream(rawInfoBytes.Length + 256);
        ms.WriteByte((byte)'d');

        if (trackers.Count > 0)
        {
            BencodeEncoder.Encode(BencodeBytes.FromUtf8("announce"), ms);
            BencodeEncoder.Encode(BencodeBytes.FromUtf8(trackers[0]), ms);

            if (trackers.Count > 1)
            {
                BencodeEncoder.Encode(BencodeBytes.FromUtf8("announce-list"), ms);
                var tiers = new List<BencodeValue>(trackers.Count);
                foreach (var tracker in trackers)
                {
                    tiers.Add(new BencodeList([BencodeBytes.FromUtf8(tracker)]));
                }

                BencodeEncoder.Encode(new BencodeList(tiers), ms);
            }
        }

        BencodeEncoder.Encode(BencodeBytes.FromUtf8("info"), ms);
        ms.Write(rawInfoBytes);
        ms.WriteByte((byte)'e');

        var torrentBytes = ms.ToArray();
        var manifest = ManifestParser.Parse(torrentBytes);
        ManifestParser.VerifyInfoHash(manifest, expectedInfoHashHex);

        return (torrentBytes, manifest);
    }

    private ClientEngine CreateEngine(string cacheDirectory)
    {
        Directory.CreateDirectory(cacheDirectory);

        var listenPort = _options.ListenPort;
        if (_options.LoopbackOnly)
        {
            var loopbackSettings = new EngineSettingsBuilder
            {
                CacheDirectory = cacheDirectory,
                DhtEndPoint = null,
                AllowLocalPeerDiscovery = false,
                AllowPortForwarding = false,
                AutoSaveLoadDhtCache = false,
                AutoSaveLoadFastResume = false,
                AutoSaveLoadMagnetLinkMetadata = false,
                DiskCacheBytes = 0,
                ListenEndPoints = new Dictionary<string, IPEndPoint>
                {
                    ["ipv4"] = new IPEndPoint(IPAddress.Loopback, listenPort)
                }
            }.ToSettings();

            return new ClientEngine(loopbackSettings);
        }

        var prodSettings = new EngineSettingsBuilder
        {
            CacheDirectory = cacheDirectory,
            DhtEndPoint = _options.EnableDht ? new IPEndPoint(IPAddress.Any, listenPort) : null,
            AllowLocalPeerDiscovery = false,
            AllowPortForwarding = false,
            AutoSaveLoadDhtCache = false,
            AutoSaveLoadFastResume = false,
            AutoSaveLoadMagnetLinkMetadata = false,
            DiskCacheBytes = 0,
            ListenEndPoints = new Dictionary<string, IPEndPoint>
            {
                ["ipv4"] = new IPEndPoint(IPAddress.Any, listenPort)
            }
        }.ToSettings();

        return new ClientEngine(prodSettings);
    }

    private TorrentSettings CreateTorrentSettings()
    {
        if (_options.LoopbackOnly)
        {
            return new TorrentSettingsBuilder
            {
                AllowDht = false,
                AllowPeerExchange = false,
                CreateContainingDirectory = true
            }.ToSettings();
        }

        return new TorrentSettingsBuilder
        {
            AllowDht = _options.EnableDht,
            AllowPeerExchange = true,
            CreateContainingDirectory = true
        }.ToSettings();
    }

    private void EnsureSufficientDiskSpace(string stagingRoot, long requiredBytes)
    {
        if (requiredBytes <= 0)
        {
            return;
        }

        var availableBytes = _availableDiskSpaceProvider(stagingRoot);
        if (availableBytes.HasValue && availableBytes.Value < requiredBytes)
        {
            throw new VellumOperationalException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Insufficient free disk space on staging volume '{0}': requires at least {1} bytes, only {2} bytes available.",
                    stagingRoot,
                    requiredBytes,
                    availableBytes.Value));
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

        if (!string.Equals(fullCandidate, fullRoot, comparison) &&
            !fullCandidate.StartsWith(normalizedRoot, comparison))
        {
            throw new VellumIntegrityException(
                $"Staged path '{fullCandidate}' escapes staging directory '{fullRoot}'.");
        }
    }

    private static async Task StopEngineSafelyAsync(ClientEngine engine)
    {
        try
        {
            await engine.StopAllAsync(s_stopGraceTimeout);
        }
        catch (Exception)
        {
            // Ensure Dispose() still runs cleanly even if StopAllAsync encountered cancellation/shutdown races.
        }
    }

    private static long? QueryAvailableDiskSpaceBytes(string directoryPath)
    {
        try
        {
            var anchor = FindNearestExistingAncestor(directoryPath) ?? directoryPath;
            var root = Path.GetPathRoot(Path.GetFullPath(anchor));
            if (string.IsNullOrWhiteSpace(root))
            {
                return null;
            }

            var drive = new DriveInfo(root);
            return drive.AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static string? FindNearestExistingAncestor(string path)
    {
        var current = Path.GetFullPath(path);
        while (!string.IsNullOrEmpty(current))
        {
            if (Directory.Exists(current))
            {
                return current;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, StringComparison.Ordinal))
            {
                break;
            }

            current = parent;
        }

        return null;
    }

    private static void TryDeleteDirectory(string path)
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
}
