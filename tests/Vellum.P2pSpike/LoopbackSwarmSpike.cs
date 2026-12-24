using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Security.Cryptography;
using MonoTorrent;
using MonoTorrent.BEncoding;
using MonoTorrent.Client;

namespace Vellum.P2pSpike;

public sealed record SelectiveRetrievalResult(
    string TargetFileName,
    long TargetFileBytes,
    string ExpectedSha256Hex,
    string DownloadedSha256Hex,
    bool NeighborFilesExcludedFromDestination,
    bool UnselectedFilesSkippedSomePieces,
    bool StagingHadBoundaryNeighborFiles);

public sealed record Bep9MetadataResult(
    string ExpectedInfoHashV1Hex,
    string RecoveredInfoHashV1Hex,
    string IndependentSha1OfInfoMetadataHex,
    IReadOnlyDictionary<string, long> RecoveredFiles);

public sealed record LoopbackSwarmSpikeResult(
    string InfoHashV1Hex,
    int PieceLength,
    int PieceCount,
    int FileCount,
    SelectiveRetrievalResult SelectiveRetrieval,
    Bep9MetadataResult Bep9Metadata,
    int TrackerAnnounceCount,
    TimeSpan Elapsed);

/// <summary>
/// Self-contained 127.0.0.1 loopback BitTorrent fixture: in-process HTTP tracker,
/// synthetic 3-file multi-piece torrent spanning shared 16 KiB piece boundaries,
/// and local seeder with DHT, PEX, LPD, and port forwarding disabled.
/// </summary>
public sealed class LoopbackSwarmHarness : IAsyncDisposable
{
    public const int PieceLengthBytes = 16 * 1024; // 16 KiB
    public const int File1LengthBytes = 20 * 1024; // 20 KiB -> pieces 0..1
    public const int File2LengthBytes = 25 * 1024; // 25 KiB -> pieces 1..2 (shares piece 1 with file1, piece 2 with file3)
    public const int File3LengthBytes = 20 * 1024; // 20 KiB -> pieces 2..4

    private readonly string _workRoot;
    private readonly LoopbackTracker _tracker;
    private readonly ClientEngine _seederEngine;
    private readonly IReadOnlyDictionary<string, string> _expectedSha256ByFile;

    private LoopbackSwarmHarness(
        string workRoot,
        LoopbackTracker tracker,
        ClientEngine seederEngine,
        string torrentPath,
        Torrent torrent,
        InfoHash infoHashV1,
        IReadOnlyDictionary<string, string> expectedSha256ByFile)
    {
        _workRoot = workRoot;
        _tracker = tracker;
        _seederEngine = seederEngine;
        TorrentPath = torrentPath;
        Torrent = torrent;
        InfoHashV1 = infoHashV1;
        _expectedSha256ByFile = expectedSha256ByFile;
    }

    public string TorrentPath { get; }

    public Torrent Torrent { get; }

    public InfoHash InfoHashV1 { get; }

    public string InfoHashV1Hex => InfoHashV1.ToHex();

    public string AnnounceUrl => _tracker.AnnounceUrl;

    public int TrackerAnnounceCount => _tracker.AnnounceCount;

    public static async Task<LoopbackSwarmHarness> StartAsync(CancellationToken cancellationToken)
    {
        var workRoot = Path.Combine(Path.GetTempPath(), "vellum-p2p-spike", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workRoot);

        LoopbackTracker? tracker = null;
        ClientEngine? seederEngine = null;

        try
        {
            tracker = LoopbackTracker.Start();

            var seederSaveDir = Path.Combine(workRoot, "seeder");
            var bundleDir = Path.Combine(seederSaveDir, "bundle");
            Directory.CreateDirectory(bundleDir);

            var file1Path = Path.Combine(bundleDir, "file1.bin");
            var file2Path = Path.Combine(bundleDir, "file2.bin");
            var file3Path = Path.Combine(bundleDir, "file3.bin");

            WriteDeterministicFile(file1Path, File1LengthBytes, seed: 101);
            WriteDeterministicFile(file2Path, File2LengthBytes, seed: 202);
            WriteDeterministicFile(file3Path, File3LengthBytes, seed: 303);

            var expectedHashes = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["file1.bin"] = ComputeFileSha256Hex(file1Path),
                ["file2.bin"] = ComputeFileSha256Hex(file2Path),
                ["file3.bin"] = ComputeFileSha256Hex(file3Path)
            };

            var torrentPath = Path.Combine(workRoot, "synthetic.torrent");
            var creator = new TorrentCreator(TorrentType.V1Only)
            {
                Announce = tracker.AnnounceUrl,
                PieceLength = PieceLengthBytes,
                Private = false,
                CreatedBy = "Vellum.P2pSpike"
            };

            var fileSource = new OrderedTorrentFileSource(
                "bundle",
                [
                    new FileMapping(file1Path, "file1.bin", File1LengthBytes),
                    new FileMapping(file2Path, "file2.bin", File2LengthBytes),
                    new FileMapping(file3Path, "file3.bin", File3LengthBytes)
                ]);
            await creator.CreateAsync(fileSource, torrentPath, cancellationToken);

            var torrent = await Torrent.LoadAsync(torrentPath);
            var infoHashV1 = torrent.InfoHashes.V1
                ?? throw new InvalidOperationException("Synthetic torrent missing v1 SHA-1 infohash.");

            ValidateSharedPieceBoundaries(torrent);

            seederEngine = CreateLoopbackEngine(Path.Combine(workRoot, "cache-seeder"));
            var seederManager = await seederEngine.AddAsync(torrent, seederSaveDir, CreateLoopbackTorrentSettings());
            await seederManager.HashCheckAsync(autoStart: false);

            if (!seederManager.Complete)
            {
                throw new InvalidOperationException(
                    $"Seeder did not verify 100% of synthetic payload before seeding (progress={seederManager.Progress:F2}%).");
            }

            await seederManager.StartAsync();
            await tracker.WaitForPeerCountAsync(infoHashV1.ToHex(), expectedPeers: 1, cancellationToken);

            var harness = new LoopbackSwarmHarness(
                workRoot,
                tracker,
                seederEngine,
                torrentPath,
                torrent,
                infoHashV1,
                expectedHashes);

            // Ownership transferred to harness.
            tracker = null;
            seederEngine = null;
            return harness;
        }
        finally
        {
            if (seederEngine is not null)
            {
                await seederEngine.StopAllAsync(TimeSpan.FromSeconds(5));
                seederEngine.Dispose();
            }

            if (tracker is not null)
            {
                await tracker.DisposeAsync();
            }

            if (seederEngine is not null || tracker is not null)
            {
                TryDeleteDirectory(workRoot);
            }
        }
    }

    public async Task<SelectiveRetrievalResult> RetrieveSingleFileAsync(
        string targetFileName,
        CancellationToken cancellationToken)
    {
        if (!_expectedSha256ByFile.TryGetValue(targetFileName, out var expectedSha256))
        {
            throw new ArgumentException($"Unknown synthetic file '{targetFileName}'.", nameof(targetFileName));
        }

        var runId = Guid.NewGuid().ToString("N");
        var stagingDir = Path.Combine(_workRoot, $"leecher-staging-{runId}");
        var destinationDir = Path.Combine(_workRoot, $"leecher-dest-{runId}");
        Directory.CreateDirectory(stagingDir);
        Directory.CreateDirectory(destinationDir);

        ITorrentManagerFile targetFile;
        bool unselectedSkipped;

        using (var leecherEngine = CreateLoopbackEngine(Path.Combine(_workRoot, $"cache-leecher-{runId}")))
        {
            var leecherTorrent = await Torrent.LoadAsync(TorrentPath);
            var manager = await leecherEngine.AddAsync(leecherTorrent, stagingDir, CreateLoopbackTorrentSettings());

            targetFile = FindFile(manager.Files, targetFileName);
            var unselectedFiles = manager.Files
                .Where(f => !string.Equals(Path.GetFileName(f.Path), targetFileName, StringComparison.Ordinal))
                .ToArray();

            foreach (var unselected in unselectedFiles)
            {
                await manager.SetFilePriorityAsync(unselected, Priority.DoNotDownload);
            }

            await manager.SetFilePriorityAsync(targetFile, Priority.Normal);
            await manager.StartAsync();

            while (!targetFile.BitField.AllTrue)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (manager.State == TorrentState.Error)
                {
                    throw new InvalidOperationException($"Leecher entered Error state: {manager.Error?.Reason}");
                }

                await Task.Delay(25, cancellationToken);
            }

            unselectedSkipped = unselectedFiles.All(static f => !f.BitField.AllTrue);

            await leecherEngine.DiskManager.FlushAsync(manager);
            await manager.StopAsync(TimeSpan.FromSeconds(5));
            await leecherEngine.StopAllAsync(TimeSpan.FromSeconds(5));
        }

        if (!unselectedSkipped)
        {
            throw new InvalidOperationException(
                "Expected unselected neighbor files to skip their non-boundary pieces.");
        }

        var stagedFilePath = targetFile.FullPath;
        if (!File.Exists(stagedFilePath))
        {
            throw new InvalidOperationException($"Expected staged target file missing at '{stagedFilePath}'.");
        }

        var stagedFilesBeforeCleanup = Directory.GetFiles(stagingDir, "*", SearchOption.AllDirectories);
        var stagingHadBoundaryNeighbors = stagedFilesBeforeCleanup.Length > 1;

        var stagedSha256 = ComputeFileSha256Hex(stagedFilePath);
        if (!string.Equals(stagedSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Staged {targetFileName} SHA-256 mismatch: expected {expectedSha256}, actual {stagedSha256}.");
        }

        var destinationFilePath = Path.Combine(destinationDir, targetFileName);
        File.Move(stagedFilePath, destinationFilePath, overwrite: false);

        // Remove staging directory so boundary-piece neighbor files never escape staging.
        Directory.Delete(stagingDir, recursive: true);

        var publishedFiles = Directory.GetFiles(destinationDir, "*", SearchOption.AllDirectories);
        var neighborFilesExcluded = publishedFiles.Length == 1
            && string.Equals(Path.GetFullPath(publishedFiles[0]), Path.GetFullPath(destinationFilePath), StringComparison.OrdinalIgnoreCase);

        if (!neighborFilesExcluded)
        {
            throw new InvalidOperationException(
                $"Destination directory must contain only {targetFileName}, found: [{string.Join(", ", publishedFiles)}].");
        }

        var finalInfo = new FileInfo(destinationFilePath);
        if (finalInfo.Length != targetFile.Length)
        {
            throw new InvalidOperationException(
                $"Published {targetFileName} byte length mismatch: expected {targetFile.Length}, actual {finalInfo.Length}.");
        }

        var finalSha256 = ComputeFileSha256Hex(destinationFilePath);
        if (!string.Equals(finalSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Published {targetFileName} SHA-256 mismatch: expected {expectedSha256}, actual {finalSha256}.");
        }

        return new SelectiveRetrievalResult(
            TargetFileName: targetFileName,
            TargetFileBytes: finalInfo.Length,
            ExpectedSha256Hex: expectedSha256,
            DownloadedSha256Hex: finalSha256,
            NeighborFilesExcludedFromDestination: neighborFilesExcluded,
            UnselectedFilesSkippedSomePieces: unselectedSkipped,
            StagingHadBoundaryNeighborFiles: stagingHadBoundaryNeighbors);
    }

    public async Task<Bep9MetadataResult> RetrieveBep9MetadataAsync(CancellationToken cancellationToken)
    {
        var runId = Guid.NewGuid().ToString("N");
        var magnetUri = $"magnet:?xt=urn:btih:{InfoHashV1Hex}&tr={Uri.EscapeDataString(AnnounceUrl)}";
        var magnetLink = MagnetLink.Parse(magnetUri);

        using var metadataEngine = CreateLoopbackEngine(Path.Combine(_workRoot, $"cache-bep9-{runId}"));
        try
        {
            var rawMetadata = await metadataEngine.DownloadMetadataAsync(magnetLink, cancellationToken);
            if (rawMetadata.IsEmpty)
            {
                throw new InvalidOperationException("BEP-9 DownloadMetadataAsync returned empty metadata.");
            }

            var recoveredTorrent = Torrent.Load(rawMetadata.Span);
            var recoveredV1 = recoveredTorrent.InfoHashes.V1
                ?? throw new InvalidOperationException("Recovered BEP-9 metadata missing v1 SHA-1 infohash.");

            if (!recoveredV1.Equals(InfoHashV1))
            {
                throw new InvalidOperationException(
                    $"BEP-9 recovered infohash mismatch: expected {InfoHashV1Hex}, actual {recoveredV1.ToHex()}.");
            }

            var independentSha1Hex = ComputeV1InfoHashFromRawMetadataHex(rawMetadata.Span);
            if (!string.Equals(independentSha1Hex, InfoHashV1Hex, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Independent SHA-1 of recovered metadata mismatch: expected {InfoHashV1Hex}, actual {independentSha1Hex}.");
            }

            var recoveredFiles = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var file in recoveredTorrent.Files)
            {
                recoveredFiles[Path.GetFileName(file.Path)] = file.Length;
            }

            var expectedSizes = new Dictionary<string, long>(StringComparer.Ordinal)
            {
                ["file1.bin"] = File1LengthBytes,
                ["file2.bin"] = File2LengthBytes,
                ["file3.bin"] = File3LengthBytes
            };

            if (recoveredFiles.Count != expectedSizes.Count
                || expectedSizes.Any(kvp => !recoveredFiles.TryGetValue(kvp.Key, out var actual) || actual != kvp.Value))
            {
                throw new InvalidOperationException(
                    $"BEP-9 metadata files mismatch: recovered [{string.Join(", ", recoveredFiles.Select(kvp => $"{kvp.Key}={kvp.Value}"))}].");
            }

            return new Bep9MetadataResult(
                ExpectedInfoHashV1Hex: InfoHashV1Hex,
                RecoveredInfoHashV1Hex: recoveredV1.ToHex(),
                IndependentSha1OfInfoMetadataHex: independentSha1Hex,
                RecoveredFiles: recoveredFiles);
        }
        finally
        {
            await metadataEngine.StopAllAsync(TimeSpan.FromSeconds(5));
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _seederEngine.StopAllAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            _seederEngine.Dispose();
            await _tracker.DisposeAsync();
            TryDeleteDirectory(_workRoot);
        }
    }

    private static ClientEngine CreateLoopbackEngine(string cacheDirectory)
    {
        Directory.CreateDirectory(cacheDirectory);

        var settings = new EngineSettingsBuilder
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
                ["ipv4"] = new IPEndPoint(IPAddress.Loopback, 0)
            }
        }.ToSettings();

        return new ClientEngine(settings);
    }

    private static TorrentSettings CreateLoopbackTorrentSettings()
    {
        return new TorrentSettingsBuilder
        {
            AllowDht = false,
            AllowPeerExchange = false,
            CreateContainingDirectory = true
        }.ToSettings();
    }

    private static void ValidateSharedPieceBoundaries(Torrent torrent)
    {
        if (torrent.Files.Count != 3)
        {
            throw new InvalidOperationException($"Expected 3 files in synthetic torrent, got {torrent.Files.Count}.");
        }

        var file1 = torrent.Files.Single(static f => string.Equals(Path.GetFileName(f.Path), "file1.bin", StringComparison.Ordinal));
        var file2 = torrent.Files.Single(static f => string.Equals(Path.GetFileName(f.Path), "file2.bin", StringComparison.Ordinal));
        var file3 = torrent.Files.Single(static f => string.Equals(Path.GetFileName(f.Path), "file3.bin", StringComparison.Ordinal));

        if (file1.EndPieceIndex != file2.StartPieceIndex || file2.EndPieceIndex != file3.StartPieceIndex)
        {
            throw new InvalidOperationException(
                $"Synthetic torrent files must span shared piece boundaries: " +
                $"file1=[{file1.StartPieceIndex}..{file1.EndPieceIndex}], " +
                $"file2=[{file2.StartPieceIndex}..{file2.EndPieceIndex}], " +
                $"file3=[{file3.StartPieceIndex}..{file3.EndPieceIndex}].");
        }
    }

    private static ITorrentManagerFile FindFile(IList<ITorrentManagerFile> files, string fileName)
    {
        return files.Single(f => string.Equals(Path.GetFileName(f.Path), fileName, StringComparison.Ordinal));
    }

    private static void WriteDeterministicFile(string path, int length, int seed)
    {
        var data = new byte[length];
        var rng = new Random(seed);
        rng.NextBytes(data);
        File.WriteAllBytes(path, data);
    }

    [SuppressMessage(
        "Security",
        "CA5350:Do Not Use Weak Cryptographic Algorithms",
        Justification = "BitTorrent v1 (BEP-3/BEP-9) protocol mandates SHA-1 for infohash computation.")]
    private static string ComputeV1InfoHashFromRawMetadataHex(ReadOnlySpan<byte> rawMetadata)
    {
        var decoded = BEncodedValue.Decode<BEncodedDictionary>(rawMetadata);
        if (decoded.TryGetValue(new BEncodedString("info"), out var infoValue))
        {
            return Convert.ToHexString(SHA1.HashData(infoValue.Encode()));
        }

        // Raw BEP-9 ut_metadata payload is the bencoded info dictionary itself.
        return Convert.ToHexString(SHA1.HashData(rawMetadata));
    }

    private static string ComputeFileSha256Hex(string path)
    {
        using var stream = File.OpenRead(path);
        var hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class OrderedTorrentFileSource(string torrentName, IReadOnlyList<FileMapping> files)
        : ITorrentFileSource
    {
        public IEnumerable<FileMapping> Files => files;

        public string TorrentName => torrentName;
    }
}

public static class LoopbackSwarmSpike
{
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(30);

    public static async Task<LoopbackSwarmSpikeResult> RunAsync(CancellationToken cancellationToken = default)
    {
        var startedAt = DateTimeOffset.UtcNow;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(OperationTimeout);
        var ct = timeoutCts.Token;

        await using var harness = await LoopbackSwarmHarness.StartAsync(ct);

        var selective = await harness.RetrieveSingleFileAsync("file2.bin", ct);
        var bep9 = await harness.RetrieveBep9MetadataAsync(ct);

        return new LoopbackSwarmSpikeResult(
            InfoHashV1Hex: harness.InfoHashV1Hex,
            PieceLength: harness.Torrent.PieceLength,
            PieceCount: harness.Torrent.PieceCount,
            FileCount: harness.Torrent.Files.Count,
            SelectiveRetrieval: selective,
            Bep9Metadata: bep9,
            TrackerAnnounceCount: harness.TrackerAnnounceCount,
            Elapsed: DateTimeOffset.UtcNow - startedAt);
    }
}
