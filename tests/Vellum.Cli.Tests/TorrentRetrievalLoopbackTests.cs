using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vellum.Cli.Infrastructure;
using Vellum.Cli.Tests.TestSupport;
using Vellum.Core.Abstractions;
using Vellum.Core.Bencode;
using Vellum.Core.Manifests;
using Vellum.Core.Retrieval;
using Vellum.Core.Serialization;
using Vellum.P2pSpike;
using Vellum.TestSupport;

namespace Vellum.Cli.Tests;

public sealed class TorrentRetrievalLoopbackTests
{
    private static readonly byte[] s_validPdfBytes = Encoding.ASCII.GetBytes(
        "%PDF-1.7\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<<>>\n%%EOF\n");

    [Fact]
    public async Task ManifestFetch_WithoutPeersFlag_ExitsUsage2WithZeroTrackerTraffic()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var swarm = await LoopbackSwarmHarness.StartAsync(ct);
        using var harness = new CliTestHarness();
        var announcesBefore = swarm.TrackerAnnounceCount;
        var magnet = BuildMagnetUri(swarm);

        var result = await harness.RunAsync(
            ["manifest", "fetch", magnet, "--json"],
            ConfigureLoopbackTorrentEngine(),
            ct);

        Assert.Equal(CliExitCodes.UsageError, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Contains("--peers", result.Stderr, StringComparison.Ordinal);
        Assert.Equal(announcesBefore, swarm.TrackerAnnounceCount);
    }

    [Fact]
    public async Task ManifestFetch_WithPeersFlag_FetchesBep9MetadataCachesAndPassesVerify()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var swarm = await LoopbackSwarmHarness.StartAsync(ct);
        using var harness = new CliTestHarness();
        var magnet = BuildMagnetUri(swarm);

        var fetchJsonResult = await harness.RunAsync(
            ["manifest", "fetch", magnet, "--peers", "--timeout", "30", "--json"],
            ConfigureLoopbackTorrentEngine(),
            ct);

        Assert.Equal(CliExitCodes.Success, fetchJsonResult.ExitCode);
        Assert.Contains("public IP", fetchJsonResult.Stderr, StringComparison.OrdinalIgnoreCase);

        var fetched = JsonSerializer.Deserialize(
            fetchJsonResult.Stdout,
            VellumJsonContext.Default.ManifestFetchResult);
        Assert.NotNull(fetched);
        Assert.Equal(swarm.InfoHashV1Hex, fetched.InfoHashHex, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("bundle", fetched.Name);
        Assert.Equal(3, fetched.FileCount);
        Assert.False(fetched.IsSingleFile);
        Assert.True(File.Exists(fetched.CachedPath));
        Assert.StartsWith(
            ManifestCacheService.GetManifestsDirectory(harness.LibraryDirectory),
            fetched.CachedPath,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        // Cached manifest must pass offline `vellum manifest verify` with exact infohash.
        var verifyResult = await harness.RunAsync(
            ["manifest", "verify", fetched.CachedPath, "--infohash", swarm.InfoHashV1Hex, "--json"],
            ct);
        Assert.Equal(CliExitCodes.Success, verifyResult.ExitCode);
        Assert.Equal(string.Empty, verifyResult.Stderr);

        // Table output mode renders clean summary on stdout and privacy notice on stderr.
        var fetchTableResult = await harness.RunAsync(
            ["manifest", "fetch", magnet, "--peers", "--timeout", "30", "--no-color"],
            ConfigureLoopbackTorrentEngine(),
            ct);
        Assert.Equal(CliExitCodes.Success, fetchTableResult.ExitCode);
        Assert.Contains(swarm.InfoHashV1Hex, fetchTableResult.Stdout, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("file2.bin", fetchTableResult.Stdout, StringComparison.Ordinal);
        Assert.Contains("public IP", fetchTableResult.Stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Get_DirectManifestFileIndex_DownloadsOnlySelectedArtifactWithZeroNeighborLeakage()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var swarm = await LoopbackSwarmHarness.StartAsync(ct);
        using var harness = new CliTestHarness();
        var outDir = Path.Combine(harness.RootDirectory, "bt-out-index");

        // File index 1 is file2.bin (25 KiB), sharing boundary pieces with file1.bin and file3.bin.
        var expectedSha256 = ComputeExpectedDeterministicSha256(
            LoopbackSwarmHarness.File2LengthBytes,
            seed: 202);

        var result = await harness.RunAsync(
            ["get", "--manifest", swarm.TorrentPath, "--file", "1", "--out", outDir, "--timeout", "30", "--json"],
            ConfigureLoopbackTorrentEngine(),
            ct);

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Contains("public IP", result.Stderr, StringComparison.OrdinalIgnoreCase);

        var retrieval = JsonSerializer.Deserialize(result.Stdout, VellumJsonContext.Default.RetrievalResult);
        Assert.NotNull(retrieval);
        Assert.Equal(TorrentRetrievalService.ProviderName, retrieval.Provider);
        Assert.Equal("file2.bin", retrieval.FileName);
        Assert.Equal(LoopbackSwarmHarness.File2LengthBytes, retrieval.SizeBytes);
        Assert.Equal(expectedSha256, retrieval.Sha256);
        Assert.Equal(swarm.InfoHashV1Hex, retrieval.InfoHash, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(1, retrieval.ManifestFileIndex);
        Assert.Equal("file2.bin", retrieval.ManifestRelativePath);
        Assert.True(retrieval.Verified);

        // Strictly ONE file in --out (no file1.bin, no file3.bin) and ZERO staging directories left behind.
        var filesInOut = Directory.GetFiles(outDir, "*", SearchOption.AllDirectories);
        var singleFile = Assert.Single(filesInOut);
        Assert.Equal(Path.GetFullPath(retrieval.ArtifactPath), Path.GetFullPath(singleFile));
        Assert.Empty(Directory.GetDirectories(outDir));

        // Second attempt without --force refuses to overwrite (no-clobber).
        var noClobber = await harness.RunAsync(
            ["get", "--manifest", swarm.TorrentPath, "--file", "1", "--out", outDir, "--timeout", "30", "--json"],
            ConfigureLoopbackTorrentEngine(),
            ct);
        Assert.Equal(CliExitCodes.OperationalError, noClobber.ExitCode);
        Assert.Equal(string.Empty, noClobber.Stdout);
        Assert.Contains("--force", noClobber.Stderr, StringComparison.Ordinal);

        // With --force overwrites cleanly.
        var forceResult = await harness.RunAsync(
            ["get", "--manifest", swarm.TorrentPath, "--file", "1", "--out", outDir, "--timeout", "30", "--force", "--json"],
            ConfigureLoopbackTorrentEngine(),
            ct);
        Assert.Equal(CliExitCodes.Success, forceResult.ExitCode);
    }

    [Fact]
    public async Task Get_DirectMagnetAndFileName_ResolvesViaBep9AndDownloadsOnlySelectedFile()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var swarm = await LoopbackSwarmHarness.StartAsync(ct);
        using var harness = new CliTestHarness();
        var outDir = Path.Combine(harness.RootDirectory, "bt-out-magnet");
        var magnet = BuildMagnetUri(swarm);
        var expectedSha256 = ComputeExpectedDeterministicSha256(
            LoopbackSwarmHarness.File2LengthBytes,
            seed: 202);

        var result = await harness.RunAsync(
            ["get", "--manifest", magnet, "--file", "file2.bin", "--out", outDir, "--timeout", "30", "--json"],
            ConfigureLoopbackTorrentEngine(),
            ct);

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Contains("public IP", result.Stderr, StringComparison.OrdinalIgnoreCase);

        var retrieval = JsonSerializer.Deserialize(result.Stdout, VellumJsonContext.Default.RetrievalResult);
        Assert.NotNull(retrieval);
        Assert.Equal("file2.bin", retrieval.FileName);
        Assert.Equal(expectedSha256, retrieval.Sha256);

        var filesInOut = Directory.GetFiles(outDir, "*", SearchOption.AllDirectories);
        Assert.Single(filesInOut);
        Assert.Empty(Directory.GetDirectories(outDir));
    }

    [Fact]
    public async Task Get_CatalogIdentifierWithLinkedManifest_RequiresPeersAndVerifiesContentHash()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var swarm = await LoopbackSwarmHarness.StartAsync(ct);
        using var harness = new CliTestHarness();
        var outDir = Path.Combine(harness.RootDirectory, "bt-out-catalog");
        var expectedSha256 = ComputeExpectedDeterministicSha256(
            LoopbackSwarmHarness.File2LengthBytes,
            seed: 202);

        // 1. Cache the Manifest via BEP-9 into the Library Directory.
        var fetchResult = await harness.RunAsync(
            ["manifest", "fetch", BuildMagnetUri(swarm), "--peers", "--timeout", "30", "--json"],
            ConfigureLoopbackTorrentEngine(),
            ct);
        Assert.Equal(CliExitCodes.Success, fetchResult.ExitCode);

        // 2. Import a Catalog containing a Work linked by info_hash + file_index + content_hash.
        var jsonlPath = Path.Combine(harness.RootDirectory, "linked-works.jsonl");
        var workJson = $$"""
        {"id":"arxiv:2401.12345","title":"Linked BitTorrent Monograph","authors":"Ada Lovelace","year":2024,"hash":"{{expectedSha256}}","info_hash":"{{swarm.InfoHashV1Hex}}","file_index":1}
        """;
        await File.WriteAllTextAsync(jsonlPath, workJson + "\n", Encoding.UTF8, ct);

        var importResult = await harness.RunAsync(
            ["catalog", "import", jsonlPath, "--name", "linked-cat", "--keep-extra", "--json"],
            ct);
        Assert.Equal(CliExitCodes.Success, importResult.ExitCode);

        // 3. Running `vellum get <id>` WITHOUT --peers must refuse P2P with exit code 2.
        var refused = await harness.RunAsync(
            ["get", "arxiv:2401.12345", "--out", outDir, "--json"],
            ConfigureLoopbackTorrentEngine(),
            ct);
        Assert.Equal(CliExitCodes.UsageError, refused.ExitCode);
        Assert.Equal(string.Empty, refused.Stdout);
        Assert.Contains("--peers", refused.Stderr, StringComparison.Ordinal);

        // 4. Running `vellum get <id> --peers` resolves the cached Manifest, verifies content_hash, and publishes!
        var retrieved = await harness.RunAsync(
            ["get", "arxiv:2401.12345", "--peers", "--out", outDir, "--timeout", "30", "--json"],
            ConfigureLoopbackTorrentEngine(),
            ct);
        Assert.Equal(CliExitCodes.Success, retrieved.ExitCode);
        Assert.Contains("public IP", retrieved.Stderr, StringComparison.OrdinalIgnoreCase);

        var payload = JsonSerializer.Deserialize(retrieved.Stdout, VellumJsonContext.Default.RetrievalResult);
        Assert.NotNull(payload);
        Assert.Equal("arxiv:2401.12345", payload.Identifier);
        Assert.Equal("Linked BitTorrent Monograph", payload.Title);
        Assert.Equal(expectedSha256, payload.Sha256);
        Assert.Equal(expectedSha256, payload.ExpectedHash);
        Assert.Single(Directory.GetFiles(outDir, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Get_CatalogIdentifierResolvedToDoiForOpenAccessRetrieval()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();
        var outDir = Path.Combine(harness.RootDirectory, "oa-from-catalog");
        const string doi = "10.1000/resolved-from-catalog";

        var jsonlPath = Path.Combine(harness.RootDirectory, "oa-works.jsonl");
        var workJson = $$"""
        {"id":"arxiv:2305.99999","title":"Catalog Resolved OA Paper","authors":"Grace Hopper","year":2023,"doi":"{{doi}}"}
        """;
        await File.WriteAllTextAsync(jsonlPath, workJson + "\n", Encoding.UTF8, ct);

        var importResult = await harness.RunAsync(
            ["catalog", "import", jsonlPath, "--name", "oa-cat", "--json"],
            ct);
        Assert.Equal(CliExitCodes.Success, importResult.ExitCode);

        LoopbackHttpServer? server = null;
        server = new LoopbackHttpServer(req =>
        {
            if (req.Target == $"/works/https://doi.org/{doi}")
            {
                return LoopbackHttpServer.OkJson($$"""
                {
                  "doi": "https://doi.org/{{doi}}",
                  "title": "Catalog Resolved OA Paper",
                  "best_oa_location": {
                    "is_oa": true,
                    "pdf_url": "{{server!.Url("/paper.pdf").AbsoluteUri}}"
                  }
                }
                """);
            }

            if (req.Target == "/paper.pdf")
            {
                return LoopbackHttpServer.OkPdf(s_validPdfBytes);
            }

            return LoopbackHttpServer.NotFound();
        });

        await using (server)
        {
            var getResult = await harness.RunAsync(
                ["get", "arxiv:2305.99999", "--oa", "--out", outDir, "--json"],
                services =>
                {
                    services.AddSingleton(new HttpSecurityOptions(AllowLoopbackForTesting: true, AllowHttpForTesting: true));
                    services.AddSingleton(new OpenAlexOptions { BaseUri = server.BaseUri });
                },
                ct);

            Assert.Equal(CliExitCodes.Success, getResult.ExitCode);
            Assert.Contains("Resolved Identifier 'arxiv:2305.99999'", getResult.Stderr, StringComparison.Ordinal);

            var retrieval = JsonSerializer.Deserialize(getResult.Stdout, VellumJsonContext.Default.RetrievalResult);
            Assert.NotNull(retrieval);
            Assert.Equal(doi, retrieval.Identifier);
            Assert.True(File.Exists(retrieval.ArtifactPath));
        }
    }

    [Fact]
    public async Task Get_HashMismatchOnLoopbackDownload_ExitsIntegrity3WithZeroLeftovers()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var swarm = await LoopbackSwarmHarness.StartAsync(ct);
        using var harness = new CliTestHarness();
        var outDir = Path.Combine(harness.RootDirectory, "bt-out-mismatch");
        var wrongSha256 = new string('0', 64);

        var result = await harness.RunAsync(
            [
                "get", "--manifest", swarm.TorrentPath, "--file", "1",
                "--hash", wrongSha256, "--out", outDir, "--timeout", "30", "--json"
            ],
            ConfigureLoopbackTorrentEngine(),
            ct);

        Assert.Equal(CliExitCodes.IntegrityError, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Contains("hash mismatch", result.Stderr, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetFiles(outDir, "*", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetDirectories(outDir));
    }

    [Fact]
    public async Task Get_StalledSwarmTimeout_ExitsOperational1AndCleansStaging()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();
        var outDir = Path.Combine(harness.RootDirectory, "bt-out-timeout");
        var deadPort = ReserveUnusedLoopbackPort();
        var torrentPath = Path.Combine(harness.RootDirectory, "stalled.torrent");
        await File.WriteAllBytesAsync(
            torrentPath,
            CreateStalledLoopbackTorrent($"http://127.0.0.1:{deadPort}/announce"),
            ct);

        var result = await harness.RunAsync(
            ["get", "--manifest", torrentPath, "--file", "0", "--out", outDir, "--timeout", "1", "--json"],
            ConfigureLoopbackTorrentEngine(),
            ct);

        Assert.Equal(CliExitCodes.OperationalError, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Contains("timed out", result.Stderr, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetFiles(outDir, "*", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetDirectories(outDir));
    }

    [Fact]
    public async Task Get_CancellationMidDownload_Exits130AndCleansStaging()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();
        var outDir = Path.Combine(harness.RootDirectory, "bt-out-cancel");
        var deadPort = ReserveUnusedLoopbackPort();
        var torrentPath = Path.Combine(harness.RootDirectory, "cancel.torrent");
        await File.WriteAllBytesAsync(
            torrentPath,
            CreateStalledLoopbackTorrent($"http://127.0.0.1:{deadPort}/announce"),
            ct);

        using var cancelCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cancelCts.CancelAfter(TimeSpan.FromMilliseconds(400));

        var result = await harness.RunAsync(
            ["get", "--manifest", torrentPath, "--file", "0", "--out", outDir, "--timeout", "30", "--json"],
            ConfigureLoopbackTorrentEngine(),
            cancelCts.Token);

        Assert.Equal(CliExitCodes.Cancelled, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Empty(Directory.GetFiles(outDir, "*", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetDirectories(outDir));
    }

    private static Action<IServiceCollection> ConfigureLoopbackTorrentEngine() =>
        static services =>
        {
            services.Replace(ServiceDescriptor.Singleton(new TorrentEngineOptions
            {
                LoopbackOnly = true,
                EnableDht = false,
                ListenPort = 0
            }));
            services.Replace(ServiceDescriptor.Singleton<ITorrentEngine>(sp =>
                new MonoTorrentEngine(sp.GetRequiredService<TorrentEngineOptions>())));
        };

    private static string BuildMagnetUri(LoopbackSwarmHarness swarm) =>
        $"magnet:?xt=urn:btih:{swarm.InfoHashV1Hex}&tr={Uri.EscapeDataString(swarm.AnnounceUrl)}";

    private static string ComputeExpectedDeterministicSha256(int lengthBytes, int seed)
    {
        var data = new byte[lengthBytes];
        var rng = new Random(seed);
        rng.NextBytes(data);
        return Convert.ToHexStringLower(SHA256.HashData(data));
    }

    private static int ReserveUnusedLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static byte[] CreateStalledLoopbackTorrent(string announceUrl)
    {
        var info = BencodeDictionary.FromUtf8Keys(
            ("length", new BencodeInteger(16_384)),
            ("name", BencodeBytes.FromUtf8("stalled.pdf")),
            ("piece length", new BencodeInteger(16_384)),
            ("pieces", new BencodeBytes(new byte[20])));
        var root = BencodeDictionary.FromUtf8Keys(
            ("announce", BencodeBytes.FromUtf8(announceUrl)),
            ("info", info));
        return BencodeEncoder.Encode(root);
    }
}
