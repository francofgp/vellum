using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Vellum.Core.Abstractions;
using Vellum.Core.Bencode;
using Vellum.Core.Manifests;
using Vellum.Core.Retrieval;

namespace Vellum.Core.Tests.Manifests;

public sealed class TorrentRetrievalCoreTests : IDisposable
{
    private readonly string _tempRoot;

    public TorrentRetrievalCoreTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "vellum-bt-core-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    [SuppressMessage("Security", "CA5350:Do Not Use Weak Cryptographic Algorithms", Justification = "Testing BEP-3 v1 SHA-1 magnet infohash parsing.")]
    public void MagnetUriParser_ValidHexAndBase32_NormalizesToLowercaseHex()
    {
        var rawHash = SHA1.HashData(Encoding.UTF8.GetBytes("vellum-magnet-test"));
        var hexUpper = Convert.ToHexString(rawHash);
        var hexLower = Convert.ToHexStringLower(rawHash);
        var base32 = EncodeBase32(rawHash);

        Assert.True(MagnetUriParser.IsMagnetUri($"magnet:?xt=urn:btih:{hexUpper}"));
        Assert.False(MagnetUriParser.IsMagnetUri("release.torrent"));

        Assert.Equal(
            hexLower,
            MagnetUriParser.ParseV1InfoHashHex($"magnet:?xt=urn:btih:{hexUpper}&dn=Test&tr=http%3A%2F%2F127.0.0.1%3A9999%2Fannounce"));

        Assert.Equal(
            hexLower,
            MagnetUriParser.ParseV1InfoHashHex($"magnet:?dn=Base32&xt=urn:btih:{base32}"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("http://example.org/file.torrent")]
    [InlineData("magnet:?")]
    [InlineData("magnet:?dn=MissingXt")]
    [InlineData("magnet:?xt=urn:btih:not-valid-length")]
    [InlineData("magnet:?xt=urn:btih:zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    [InlineData("magnet:?xt=urn:btih:11111111111111111111111111111111")]
    public void MagnetUriParser_InvalidUri_ThrowsUsageException(string rawUri)
    {
        Assert.Throws<VellumUsageException>(() => MagnetUriParser.ParseV1InfoHashHex(rawUri));
    }

    [Fact]
    public void ManifestFileSelector_ResolvesIndexExactPathAndUniqueLeafName()
    {
        var manifest = new TorrentManifest(
            InfoHashHex: new string('a', 40),
            Name: "collection",
            PieceLength: 16_384,
            TotalLengthBytes: 300,
            IsSingleFile: false,
            Trackers: [],
            Files:
            [
                new ManifestFileEntry(0, "dirA/paper.pdf", 100),
                new ManifestFileEntry(1, "dirB/paper.pdf", 100),
                new ManifestFileEntry(2, "dirB/unique.epub", 100)
            ]);

        Assert.Equal(1, ManifestFileSelector.Select(manifest, ManifestFileSelector.ParseSelectionArgument("1")).Index);
        Assert.Equal(0, ManifestFileSelector.Select(manifest, ManifestFileSelector.ParseSelectionArgument("dirA/paper.pdf")).Index);
        Assert.Equal(1, ManifestFileSelector.Select(manifest, ManifestFileSelector.ParseSelectionArgument("DIRB\\PAPER.PDF")).Index);
        Assert.Equal(2, ManifestFileSelector.Select(manifest, ManifestFileSelector.ParseSelectionArgument("unique.epub")).Index);

        var ambiguousEx = Assert.Throws<VellumUsageException>(() =>
            ManifestFileSelector.Select(manifest, ManifestFileSelector.ParseSelectionArgument("paper.pdf")));
        Assert.Contains("ambiguous", ambiguousEx.Message, StringComparison.OrdinalIgnoreCase);

        Assert.Throws<VellumUsageException>(() =>
            ManifestFileSelector.Select(manifest, ManifestFileSelector.ParseSelectionArgument("3")));
        Assert.Throws<VellumUsageException>(() =>
            ManifestFileSelector.Select(manifest, new TorrentFileSelection(null, null)));
    }

    [Fact]
    public void ManifestFileSelector_SingleFileManifest_AutoSelectsWithoutFileFlag()
    {
        var manifest = new TorrentManifest(
            InfoHashHex: new string('b', 40),
            Name: "solo.pdf",
            PieceLength: 16_384,
            TotalLengthBytes: 42,
            IsSingleFile: true,
            Trackers: [],
            Files: [new ManifestFileEntry(0, "solo.pdf", 42)]);

        var selected = ManifestFileSelector.Select(manifest, new TorrentFileSelection(null, null));
        Assert.Equal(0, selected.Index);
        Assert.Equal("solo.pdf", selected.RelativePath);
    }

    [Fact]
    [SuppressMessage("Security", "CA5350:Do Not Use Weak Cryptographic Algorithms", Justification = "Testing legacy SHA-1 Artifact content hash verification.")]
    [SuppressMessage("Security", "CA5351:Do Not Use Broken Cryptographic Algorithms", Justification = "Testing legacy MD5 Artifact content hash verification.")]
    public async Task ContentHashVerifier_SupportsMd5Sha1Sha256AndRejectsMismatch()
    {
        var ct = TestContext.Current.CancellationToken;
        var payload = Encoding.UTF8.GetBytes("verified-vellum-artifact-content");
        var filePath = Path.Combine(_tempRoot, "sample.bin");
        await File.WriteAllBytesAsync(filePath, payload, ct);

        var md5Hex = Convert.ToHexStringLower(MD5.HashData(payload));
        var sha1Hex = Convert.ToHexStringLower(SHA1.HashData(payload));
        var sha256Hex = Convert.ToHexStringLower(SHA256.HashData(payload));

        await ContentHashVerifier.VerifyFileAsync(filePath, ContentHashVerifier.Parse(md5Hex), cancellationToken: ct);
        await ContentHashVerifier.VerifyFileAsync(filePath, ContentHashVerifier.Parse($"md5:{md5Hex.ToUpperInvariant()}"), cancellationToken: ct);
        await ContentHashVerifier.VerifyFileAsync(filePath, ContentHashVerifier.Parse(sha1Hex), cancellationToken: ct);
        await ContentHashVerifier.VerifyFileAsync(filePath, ContentHashVerifier.Parse($"sha256:{sha256Hex}"), sha256Hex, ct);

        var wrongSha256 = new string('0', 64);
        var mismatch = await Assert.ThrowsAsync<VellumIntegrityException>(() =>
            ContentHashVerifier.VerifyFileAsync(filePath, ContentHashVerifier.Parse(wrongSha256), sha256Hex, ct));
        Assert.Contains("mismatch", mismatch.Message, StringComparison.OrdinalIgnoreCase);

        Assert.Throws<VellumUsageException>(() => ContentHashVerifier.Parse("not-hex-at-all"));
    }

    [Fact]
    public void WorkManifestLink_ExtractsCaseInsensitiveMetadataFields()
    {
        const string json = """
        {
          "INFO_HASH": "0123456789abcdef0123456789abcdef01234567",
          "manifest_file_index": "2",
          "file_name": "chapter2.pdf"
        }
        """;

        var link = WorkManifestLink.TryExtract(json);
        Assert.NotNull(link);
        Assert.True(link.HasManifestReference);
        Assert.True(link.HasFileSelection);
        Assert.Equal("0123456789abcdef0123456789abcdef01234567", link.InfoHashHex);
        Assert.Equal(2, link.FileIndex);
        Assert.Equal("chapter2.pdf", link.FileName);

        Assert.Null(WorkManifestLink.TryExtract("not-json"));
        Assert.Null(WorkManifestLink.TryExtract("{\"publisher\":\"MIT Press\"}"));
    }

    [Fact]
    public async Task ManifestCacheService_ValidatesMagnetBeforeContactingEngineAndVerifiesInfoHash()
    {
        var ct = TestContext.Current.CancellationToken;
        var libraryDir = Path.Combine(_tempRoot, "lib");
        var torrentBytes = CreateSyntheticTorrentBytes("book.pdf", 256);
        var parsed = ManifestParser.Parse(torrentBytes);

        var fakeEngine = new StubTorrentEngine(fetchHandler: (_, _, _, _) => Task.FromResult(torrentBytes));
        var cacheService = new ManifestCacheService(fakeEngine);
        var interaction = new RecordingInteractionService();

        // Invalid magnet must fail BEFORE writing privacy warning or contacting engine.
        await Assert.ThrowsAsync<VellumUsageException>(() =>
            cacheService.FetchAndCacheAsync(libraryDir, "not-a-magnet", TimeSpan.FromSeconds(10), interaction, ct));
        Assert.Equal(0, fakeEngine.FetchCalls);
        Assert.Empty(interaction.Warnings);

        // InfoHash mismatch returned by engine must raise VellumIntegrityException and NOT cache the manifest.
        var wrongHash = new string('f', 40);
        await Assert.ThrowsAsync<VellumIntegrityException>(() =>
            cacheService.FetchAndCacheAsync(libraryDir, $"magnet:?xt=urn:btih:{wrongHash}", TimeSpan.FromSeconds(10), interaction, ct));
        Assert.Equal(1, fakeEngine.FetchCalls);
        Assert.Single(interaction.Warnings);
        Assert.False(ManifestCacheService.TryGetExistingCachedManifestPath(libraryDir, parsed.InfoHashHex, out _));

        // Matching magnet caches verified Manifest cleanly.
        var fetched = await cacheService.FetchAndCacheAsync(
            libraryDir,
            $"magnet:?xt=urn:btih:{parsed.InfoHashHex}",
            TimeSpan.FromSeconds(10),
            interaction,
            ct);

        Assert.Equal(parsed.InfoHashHex, fetched.InfoHashHex);
        Assert.True(File.Exists(fetched.CachedPath));
        Assert.True(ManifestCacheService.TryGetExistingCachedManifestPath(libraryDir, parsed.InfoHashHex, out var cachedPath));
        Assert.Equal(fetched.CachedPath, cachedPath);
    }

    [Fact]
    public async Task TorrentRetrievalService_RejectsEscapingStagedPathAndCleansStaging()
    {
        var ct = TestContext.Current.CancellationToken;
        var outDir = Path.Combine(_tempRoot, "out-escape");
        var torrentPath = Path.Combine(_tempRoot, "escape.torrent");
        var torrentBytes = CreateSyntheticTorrentBytes("book.pdf", 16);
        await File.WriteAllBytesAsync(torrentPath, torrentBytes, ct);
        var manifest = ManifestParser.Parse(torrentBytes);

        var outsideFile = Path.Combine(_tempRoot, "outside.pdf");
        await File.WriteAllBytesAsync(outsideFile, new byte[16], ct);

        var engine = new StubTorrentEngine(downloadHandler: (req, _) =>
            Task.FromResult(new TorrentSelectiveDownloadResult(manifest, manifest.Files[0], outsideFile)));
        var service = new TorrentRetrievalService(engine, new ArtifactPublisher());
        var interaction = new RecordingInteractionService();

        var ex = await Assert.ThrowsAsync<VellumIntegrityException>(() =>
            service.RetrieveAsync(
                new TorrentRetrievalRequest(
                    ManifestPath: torrentPath,
                    MagnetUri: null,
                    Selection: new TorrentFileSelection(0, null),
                    OutputDirectory: outDir,
                    Force: false,
                    Timeout: TimeSpan.FromSeconds(10)),
                interaction,
                ct));

        Assert.Contains("escapes staging directory", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(TorrentRetrievalService.PrivacyNotice, interaction.Warnings);
        Assert.Empty(Directory.GetDirectories(outDir, $"{TorrentRetrievalService.StagingDirectoryPrefix}*"));
        Assert.Empty(Directory.GetFiles(outDir));
    }

    [Fact]
    public async Task TorrentRetrievalService_HashMismatch_ThrowsIntegrityAndLeavesOutputClean()
    {
        var ct = TestContext.Current.CancellationToken;
        var outDir = Path.Combine(_tempRoot, "out-hash");
        var torrentPath = Path.Combine(_tempRoot, "hash.torrent");
        var payload = Encoding.UTF8.GetBytes("actual-downloaded-bytes");
        var torrentBytes = CreateSyntheticTorrentBytes("paper.pdf", payload.Length);
        await File.WriteAllBytesAsync(torrentPath, torrentBytes, ct);
        var manifest = ManifestParser.Parse(torrentBytes);

        var engine = new StubTorrentEngine(downloadHandler: async (req, token) =>
        {
            var staged = Path.Combine(req.StagingDirectory, "paper.pdf");
            await File.WriteAllBytesAsync(staged, payload, token);
            var neighbor = Path.Combine(req.StagingDirectory, "neighbor.bin");
            await File.WriteAllBytesAsync(neighbor, [1, 2, 3], token);
            return new TorrentSelectiveDownloadResult(manifest, manifest.Files[0], staged);
        });

        var service = new TorrentRetrievalService(engine, new ArtifactPublisher());
        var interaction = new RecordingInteractionService();

        var ex = await Assert.ThrowsAsync<VellumIntegrityException>(() =>
            service.RetrieveAsync(
                new TorrentRetrievalRequest(
                    ManifestPath: torrentPath,
                    MagnetUri: null,
                    Selection: new TorrentFileSelection(0, null),
                    OutputDirectory: outDir,
                    Force: false,
                    Timeout: TimeSpan.FromSeconds(10),
                    ExpectedContentHash: new string('a', 64)),
                interaction,
                ct));

        Assert.Contains("hash mismatch", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetDirectories(outDir, $"{TorrentRetrievalService.StagingDirectoryPrefix}*"));
        Assert.Empty(Directory.GetFiles(outDir));
    }

    private static byte[] CreateSyntheticTorrentBytes(string fileName, long length)
    {
        var info = BencodeDictionary.FromUtf8Keys(
            ("length", new BencodeInteger(length)),
            ("name", BencodeBytes.FromUtf8(fileName)),
            ("piece length", new BencodeInteger(16_384)),
            ("pieces", new BencodeBytes(new byte[20])));
        return BencodeEncoder.Encode(BencodeDictionary.FromUtf8Keys(("info", info)));
    }

    private static string EncodeBase32(ReadOnlySpan<byte> bytes)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var sb = new StringBuilder((bytes.Length * 8 + 4) / 5);
        var buffer = 0;
        var bitsLeft = 0;

        foreach (var b in bytes)
        {
            buffer = (buffer << 8) | b;
            bitsLeft += 8;
            while (bitsLeft >= 5)
            {
                bitsLeft -= 5;
                sb.Append(alphabet[(buffer >> bitsLeft) & 0x1F]);
            }
        }

        if (bitsLeft > 0)
        {
            sb.Append(alphabet[(buffer << (5 - bitsLeft)) & 0x1F]);
        }

        return sb.ToString();
    }

    private sealed class StubTorrentEngine(
        Func<string, string, TimeSpan, CancellationToken, Task<byte[]>>? fetchHandler = null,
        Func<TorrentSelectiveDownloadRequest, CancellationToken, Task<TorrentSelectiveDownloadResult>>? downloadHandler = null)
        : ITorrentEngine
    {
        public int FetchCalls { get; private set; }
        public int DownloadCalls { get; private set; }

        public Task<byte[]> FetchMetadataAsync(
            string magnetUri,
            string workingDirectory,
            TimeSpan timeout,
            CancellationToken ct = default)
        {
            FetchCalls++;
            if (fetchHandler is null)
            {
                throw new NotSupportedException("FetchMetadataAsync not configured.");
            }

            return fetchHandler(magnetUri, workingDirectory, timeout, ct);
        }

        public Task<TorrentSelectiveDownloadResult> DownloadSingleFileAsync(
            TorrentSelectiveDownloadRequest request,
            CancellationToken ct = default)
        {
            DownloadCalls++;
            if (downloadHandler is null)
            {
                throw new NotSupportedException("DownloadSingleFileAsync not configured.");
            }

            return downloadHandler(request, ct);
        }
    }

    private sealed class RecordingInteractionService : IInteractionService
    {
        public OutputFormat Format => OutputFormat.Table;
        public bool IsInteractive => false;
        public bool Verbose => false;

        public List<string> Stdout { get; } = [];
        public List<string> Stderr { get; } = [];
        public List<string> Warnings { get; } = [];

        public void WriteStdout(string text) => Stdout.Add(text);
        public void WriteStdoutLine(string text) => Stdout.Add(text);
        public void WriteStderrLine(string text) => Stderr.Add(text);
        public void WriteVerbose(string text) => Stderr.Add(text);
        public void WriteWarning(string text) => Warnings.Add(text);
        public void WriteError(string text) => Stderr.Add(text);
        public void WriteTable(IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<string>> rows) { }
    }
}
