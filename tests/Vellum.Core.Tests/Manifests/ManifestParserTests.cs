using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Vellum.Core.Abstractions;
using Vellum.Core.Bencode;
using Vellum.Core.Manifests;
using Vellum.Core.Tests.TestSupport;

namespace Vellum.Core.Tests.Manifests;

public sealed class ManifestParserTests
{
    private static readonly byte[] s_onePieceHash = Enumerable.Range(0, 20).Select(static i => (byte)i).ToArray();

    [Fact]
    public void Parse_KnownIndependentSha1Vectors_MatchesExactCanonicalHex()
    {
        // Verified independently with sha1sum on raw BEP-3 'info' dictionaries:
        var singleFileBytes =
            "d4:infod6:lengthi1024e4:name9:paper.pdf12:piece lengthi16384e6:pieces20:0123456789abcdefghijee"u8;
        var single = ManifestParser.Parse(singleFileBytes);
        Assert.Equal("b92c890cd69f6345515bd8c97f54b290e96c1cf8", single.InfoHashHex);

        var multiFileBytes =
            "d4:infod5:filesld6:lengthi100e4:pathl3:dir5:a.pdfeed6:lengthi200e4:pathl5:b.txteee4:name6:bundle12:piece lengthi16384e6:pieces20:0123456789abcdefghijee"u8;
        var multi = ManifestParser.Parse(multiFileBytes);
        Assert.Equal("232eab2aeb63284c9332cd94c9065d61093c59e5", multi.InfoHashHex);
        Assert.Equal(300, multi.TotalLengthBytes);
    }

    [Fact]
    public void Parse_HostileFallbackPathWithSafeUtf8Path_ThrowsIntegrityException()
    {
        var fileDict = BencodeDictionary.FromUtf8Keys(
            ("length", new BencodeInteger(100)),
            ("path", new BencodeList([BencodeBytes.FromUtf8(".."), BencodeBytes.FromUtf8("evil.pdf")])),
            ("path.utf-8", new BencodeList([BencodeBytes.FromUtf8("safe"), BencodeBytes.FromUtf8("good.pdf")])));

        var infoDict = BencodeDictionary.FromUtf8Keys(
            ("files", new BencodeList([fileDict])),
            ("name", BencodeBytes.FromUtf8("bundle")),
            ("piece length", new BencodeInteger(16384)),
            ("pieces", new BencodeBytes(s_onePieceHash)));

        var raw = BencodeEncoder.Encode(BencodeDictionary.FromUtf8Keys(("info", infoDict)));

        Assert.Throws<VellumIntegrityException>(() => ManifestParser.Parse(raw));
    }

    [Fact]
    public void Parse_SingleFileManifest_ComputesCanonicalSha1InfoHash()
    {
        // Canonical single-file info dict:
        // d6:lengthi1024e4:name9:paper.pdf12:piece lengthi16384e6:pieces20:<0x00..0x13>e
        var infoDict = BencodeDictionary.FromUtf8Keys(
            ("length", new BencodeInteger(1024)),
            ("name", BencodeBytes.FromUtf8("paper.pdf")),
            ("piece length", new BencodeInteger(16384)),
            ("pieces", new BencodeBytes(s_onePieceHash)));

        var root = BencodeDictionary.FromUtf8Keys(
            ("announce", BencodeBytes.FromUtf8("http://127.0.0.1:6969/announce")),
            ("info", infoDict));

        var rawManifest = BencodeEncoder.Encode(root);
        var rawInfo = BencodeEncoder.Encode(infoDict);
        var expectedHash = ComputeSha1Lower(rawInfo);

        var manifest = ManifestParser.Parse(rawManifest);

        Assert.Equal(expectedHash, manifest.InfoHashHex);
        Assert.Equal(40, manifest.InfoHashHex.Length);
        Assert.Equal("paper.pdf", manifest.Name);
        Assert.Equal(16384, manifest.PieceLength);
        Assert.Equal(1024, manifest.TotalLengthBytes);
        Assert.True(manifest.IsSingleFile);
        Assert.Equal(["http://127.0.0.1:6969/announce"], manifest.Trackers);
        var file = Assert.Single(manifest.Files);
        Assert.Equal(new ManifestFileEntry(0, "paper.pdf", 1024), file);
    }

    [Fact]
    public void Parse_MultiFileManifest_PreservesOrderTrackersAndSumsTotalSize()
    {
        var twoPieceHashes = new byte[40];
        Array.Fill(twoPieceHashes, (byte)0xAB);

        var files = new BencodeList(
        [
            BencodeDictionary.FromUtf8Keys(
                ("length", new BencodeInteger(20480)),
                ("path", new BencodeList([BencodeBytes.FromUtf8("papers"), BencodeBytes.FromUtf8("Volume 1: Intro.pdf")]))),
            BencodeDictionary.FromUtf8Keys(
                ("attr", BencodeBytes.FromUtf8("x")),
                ("length", new BencodeInteger(512)),
                ("path", new BencodeList([BencodeBytes.FromUtf8("notes"), BencodeBytes.FromUtf8("Übung.txt")]))),
            BencodeDictionary.FromUtf8Keys(
                ("length", new BencodeInteger(0)),
                ("path", new BencodeList([BencodeBytes.FromUtf8("empty.marker")])))
        ]);

        var infoDict = BencodeDictionary.FromUtf8Keys(
            ("files", files),
            ("name", BencodeBytes.FromUtf8("arxiv-bundle")),
            ("piece length", new BencodeInteger(16384)),
            ("pieces", new BencodeBytes(twoPieceHashes)));

        var announceList = new BencodeList(
        [
            new BencodeList([BencodeBytes.FromUtf8("http://127.0.0.1:6969/announce"), BencodeBytes.FromUtf8("http://127.0.0.1:6970/announce")]),
            new BencodeList([BencodeBytes.FromUtf8("http://127.0.0.1:6971/announce")])
        ]);

        var root = BencodeDictionary.FromUtf8Keys(
            ("announce", BencodeBytes.FromUtf8("http://127.0.0.1:6969/announce")),
            ("announce-list", announceList),
            ("info", infoDict));

        var rawManifest = BencodeEncoder.Encode(root);
        var expectedHash = ComputeSha1Lower(BencodeEncoder.Encode(infoDict));

        var manifest = ManifestParser.Parse(rawManifest);

        Assert.Equal(expectedHash, manifest.InfoHashHex);
        Assert.Equal("arxiv-bundle", manifest.Name);
        Assert.Equal(16384, manifest.PieceLength);
        Assert.Equal(20992, manifest.TotalLengthBytes);
        Assert.False(manifest.IsSingleFile);
        Assert.Equal(
            [
                "http://127.0.0.1:6969/announce",
                "http://127.0.0.1:6970/announce",
                "http://127.0.0.1:6971/announce"
            ],
            manifest.Trackers);
        Assert.Equal(
            [
                new ManifestFileEntry(0, "papers/Volume 1: Intro.pdf", 20480),
                new ManifestFileEntry(1, "notes/Übung.txt", 512),
                new ManifestFileEntry(2, "empty.marker", 0)
            ],
            manifest.Files);
    }

    [Fact]
    public void Parse_HashesExactRawInfoSpanIncludingCustomKeysWithoutReEncoding()
    {
        var customBinary = new byte[] { 0xFF, 0xFE, 0x00, 0x80 };
        var infoDict = BencodeDictionary.FromUtf8Keys(
            ("length", new BencodeInteger(256)),
            ("name", BencodeBytes.FromUtf8("custom.pdf")),
            ("piece length", new BencodeInteger(16384)),
            ("pieces", new BencodeBytes(s_onePieceHash)),
            ("private", new BencodeInteger(1)),
            ("source", BencodeBytes.FromUtf8("vellum-offline-test")),
            ("x-raw", new BencodeBytes(customBinary)));

        var root = BencodeDictionary.FromUtf8Keys(
            ("comment", BencodeBytes.FromUtf8("custom info keys must be hashed verbatim")),
            ("info", infoDict));

        var rawManifest = BencodeEncoder.Encode(root);
        var rawInfo = BencodeEncoder.Encode(infoDict);
        var expectedHash = ComputeSha1Lower(rawInfo);

        var manifest = ManifestParser.Parse(rawManifest);

        Assert.Equal(expectedHash, manifest.InfoHashHex);
        Assert.Empty(manifest.Trackers);
    }

    [Fact]
    public void Parse_SupportsUtf8ExtensionFields()
    {
        // Legacy Latin-1 bytes in 'name' paired with canonical UTF-8 in 'name.utf-8'.
        byte[] legacyLatin1 = [(byte)'r', (byte)'e', (byte)'s', (byte)'u', (byte)'m', 0xE9, (byte)'.', (byte)'p', (byte)'d', (byte)'f'];
        var infoDict = BencodeDictionary.FromUtf8Keys(
            ("length", new BencodeInteger(128)),
            ("name", new BencodeBytes(legacyLatin1)),
            ("name.utf-8", BencodeBytes.FromUtf8("resumé.pdf")),
            ("piece length", new BencodeInteger(16384)),
            ("pieces", new BencodeBytes(s_onePieceHash)));

        var manifest = ManifestParser.Parse(BencodeEncoder.Encode(BencodeDictionary.FromUtf8Keys(("info", infoDict))));

        Assert.Equal("resumé.pdf", manifest.Name);
        Assert.Equal("resumé.pdf", manifest.Files[0].RelativePath);
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("../evil.pdf")]
    [InlineData("/etc/passwd")]
    [InlineData("\\windows\\system32\\cmd.exe")]
    [InlineData("C:\\evil.pdf")]
    [InlineData("C:evil.pdf")]
    [InlineData("dir/sub.pdf")]
    [InlineData("dir\\sub.pdf")]
    [InlineData("trailing/")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("null\0byte.pdf")]
    public void Parse_HostileSingleFileName_ThrowsIntegrityException(string hostileName)
    {
        var raw = BuildSingleFileManifest(name: hostileName);

        var ex = Assert.Throws<VellumIntegrityException>(() => ManifestParser.Parse(raw));
        Assert.Equal(CliExitCodes.IntegrityError, ex.ExitCode);
    }

    [Fact]
    public void Parse_HostileMultiFilePaths_ThrowsIntegrityException()
    {
        string[][] hostilePaths =
        [
            ["..", "evil.txt"],
            ["safe", "..", "evil.txt"],
            [".", "file.txt"],
            ["../evil.txt"],
            ["/etc/passwd"],
            ["C:\\evil.txt"],
            ["C:", "evil.txt"],
            ["c:relative-drive.txt"],
            ["\\unc\\share"],
            ["sub", "", "file.txt"],
            ["sub", "   ", "file.txt"],
            ["sub", "evil\0.pdf"],
            ["sub/nested", "file.txt"],
            ["sub\\nested", "file.txt"],
            ["dir/"]
        ];

        foreach (var pathSegments in hostilePaths)
        {
            var raw = BuildMultiFileManifest([(pathSegments, 100L, null)]);
            var ex = Assert.Throws<VellumIntegrityException>(() => ManifestParser.Parse(raw));
            Assert.Equal(CliExitCodes.IntegrityError, ex.ExitCode);
        }
    }

    [Theory]
    [InlineData("l")]
    [InlineData("lx")]
    [InlineData("hl")]
    public void Parse_Bep47SymlinkAttributeInMultiFile_ThrowsIntegrityException(string attr)
    {
        var raw = BuildMultiFileManifest([(["link.pdf"], 0L, attr)]);

        var ex = Assert.Throws<VellumIntegrityException>(() => ManifestParser.Parse(raw));
        Assert.Equal(CliExitCodes.IntegrityError, ex.ExitCode);
        Assert.Contains("symlink", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_Bep47SymlinkAttributeInSingleFile_ThrowsIntegrityException()
    {
        var infoDict = BencodeDictionary.FromUtf8Keys(
            ("attr", BencodeBytes.FromUtf8("l")),
            ("length", new BencodeInteger(0)),
            ("name", BencodeBytes.FromUtf8("link.pdf")),
            ("piece length", new BencodeInteger(16384)),
            ("pieces", new BencodeBytes(s_onePieceHash)));

        var raw = BencodeEncoder.Encode(BencodeDictionary.FromUtf8Keys(("info", infoDict)));

        var ex = Assert.Throws<VellumIntegrityException>(() => ManifestParser.Parse(raw));
        Assert.Equal(CliExitCodes.IntegrityError, ex.ExitCode);
    }

    [Fact]
    public void Parse_Bep47SymlinkPathField_ThrowsIntegrityException()
    {
        var fileDict = BencodeDictionary.FromUtf8Keys(
            ("length", new BencodeInteger(0)),
            ("path", new BencodeList([BencodeBytes.FromUtf8("link.pdf")])),
            ("symlink path", new BencodeList([BencodeBytes.FromUtf8("etc"), BencodeBytes.FromUtf8("passwd")])));

        var infoDict = BencodeDictionary.FromUtf8Keys(
            ("files", new BencodeList([fileDict])),
            ("name", BencodeBytes.FromUtf8("bundle")),
            ("piece length", new BencodeInteger(16384)),
            ("pieces", new BencodeBytes(s_onePieceHash)));

        var raw = BencodeEncoder.Encode(BencodeDictionary.FromUtf8Keys(("info", infoDict)));

        var ex = Assert.Throws<VellumIntegrityException>(() => ManifestParser.Parse(raw));
        Assert.Equal(CliExitCodes.IntegrityError, ex.ExitCode);
    }

    [Fact]
    public void Parse_InvalidStructureAndFields_ThrowsIntegrityException()
    {
        // Root is not a dictionary
        Assert.Throws<VellumIntegrityException>(() => ManifestParser.Parse("li1ee"u8));

        // Missing info
        Assert.Throws<VellumIntegrityException>(() => ManifestParser.Parse("de"u8));

        // Zero or negative piece length
        Assert.Throws<VellumIntegrityException>(() => ManifestParser.Parse(BuildSingleFileManifest(pieceLength: 0)));
        Assert.Throws<VellumIntegrityException>(() => ManifestParser.Parse(BuildSingleFileManifest(pieceLength: -16384)));

        // Empty or non-multiple-of-20 pieces
        Assert.Throws<VellumIntegrityException>(() => ManifestParser.Parse(BuildSingleFileManifest(pieces: [])));
        Assert.Throws<VellumIntegrityException>(() => ManifestParser.Parse(BuildSingleFileManifest(pieces: new byte[19])));
        Assert.Throws<VellumIntegrityException>(() => ManifestParser.Parse(BuildSingleFileManifest(pieces: new byte[21])));

        // Negative file length
        Assert.Throws<VellumIntegrityException>(() => ManifestParser.Parse(BuildSingleFileManifest(length: -1)));

        // Both length and files present
        var bothDict = BencodeDictionary.FromUtf8Keys(
            ("files", new BencodeList([
                BencodeDictionary.FromUtf8Keys(
                    ("length", new BencodeInteger(10)),
                    ("path", new BencodeList([BencodeBytes.FromUtf8("a.pdf")])))
            ])),
            ("length", new BencodeInteger(10)),
            ("name", BencodeBytes.FromUtf8("bad")),
            ("piece length", new BencodeInteger(16384)),
            ("pieces", new BencodeBytes(s_onePieceHash)));
        Assert.Throws<VellumIntegrityException>(() =>
            ManifestParser.Parse(BencodeEncoder.Encode(BencodeDictionary.FromUtf8Keys(("info", bothDict)))));

        // Neither length nor files present
        var neitherDict = BencodeDictionary.FromUtf8Keys(
            ("name", BencodeBytes.FromUtf8("bad")),
            ("piece length", new BencodeInteger(16384)),
            ("pieces", new BencodeBytes(s_onePieceHash)));
        Assert.Throws<VellumIntegrityException>(() =>
            ManifestParser.Parse(BencodeEncoder.Encode(BencodeDictionary.FromUtf8Keys(("info", neitherDict)))));

        // Duplicate file paths
        var duplicatePaths = BuildMultiFileManifest([
            (["dir", "a.pdf"], 10L, null),
            (["dir", "a.pdf"], 20L, null)
        ]);
        Assert.Throws<VellumIntegrityException>(() => ManifestParser.Parse(duplicatePaths));

        // Total length overflow
        var overflowManifest = BuildMultiFileManifest([
            (["a.bin"], long.MaxValue, null),
            (["b.bin"], 1L, null)
        ]);
        Assert.Throws<VellumIntegrityException>(() => ManifestParser.Parse(overflowManifest));
    }

    [Fact]
    public void Parse_InvalidUtf8InName_ThrowsIntegrityException()
    {
        var invalidUtf8 = new byte[] { 0xFF, 0xFE, (byte)'.', (byte)'p', (byte)'d', (byte)'f' };
        var infoDict = BencodeDictionary.FromUtf8Keys(
            ("length", new BencodeInteger(64)),
            ("name", new BencodeBytes(invalidUtf8)),
            ("piece length", new BencodeInteger(16384)),
            ("pieces", new BencodeBytes(s_onePieceHash)));

        var raw = BencodeEncoder.Encode(BencodeDictionary.FromUtf8Keys(("info", infoDict)));

        Assert.Throws<VellumIntegrityException>(() => ManifestParser.Parse(raw));
    }

    [Fact]
    public void VerifyInfoHash_MatchesCaseInsensitivelyAndRejectsMismatchOrBadHex()
    {
        var manifest = ManifestParser.Parse(BuildSingleFileManifest());

        // Lowercase and uppercase exact matches succeed
        ManifestParser.VerifyInfoHash(manifest, manifest.InfoHashHex);
        ManifestParser.VerifyInfoHash(manifest, manifest.InfoHashHex.ToUpperInvariant());

        // Different valid 40-char hex -> IntegrityException (exit code 3)
        var wrongHex = manifest.InfoHashHex.StartsWith('0')
            ? "1" + manifest.InfoHashHex[1..]
            : "0" + manifest.InfoHashHex[1..];
        var mismatch = Assert.Throws<VellumIntegrityException>(() =>
            ManifestParser.VerifyInfoHash(manifest, wrongHex));
        Assert.Equal(CliExitCodes.IntegrityError, mismatch.ExitCode);
        Assert.Contains(wrongHex, mismatch.Message, StringComparison.Ordinal);
        Assert.Contains(manifest.InfoHashHex, mismatch.Message, StringComparison.Ordinal);

        // Invalid hex -> UsageException (exit code 2)
        string[] invalidHexes = ["", "   ", "abc123", new string('a', 39), new string('a', 41), new string('g', 40)];
        foreach (var bad in invalidHexes)
        {
            var usage = Assert.Throws<VellumUsageException>(() =>
                ManifestParser.VerifyInfoHash(manifest, bad));
            Assert.Equal(CliExitCodes.UsageError, usage.ExitCode);
        }
    }

    [Fact]
    public async Task ParseFileAsync_HandlesValidMissingAndDirectoryPaths()
    {
        using var temp = new TempDirectory();
        var filePath = temp.SubPath("sample.torrent");
        await File.WriteAllBytesAsync(filePath, BuildSingleFileManifest(), TestContext.Current.CancellationToken);

        var parsed = await ManifestParser.ParseFileAsync(filePath, TestContext.Current.CancellationToken);
        Assert.Equal("paper.pdf", parsed.Name);

        var missingEx = await Assert.ThrowsAsync<VellumOperationalException>(() =>
            ManifestParser.ParseFileAsync(temp.SubPath("does-not-exist.torrent"), TestContext.Current.CancellationToken));
        Assert.Equal(CliExitCodes.OperationalError, missingEx.ExitCode);

        var dirEx = await Assert.ThrowsAsync<VellumOperationalException>(() =>
            ManifestParser.ParseFileAsync(temp.Path, TestContext.Current.CancellationToken));
        Assert.Equal(CliExitCodes.OperationalError, dirEx.ExitCode);
    }

    private static byte[] BuildSingleFileManifest(
        string name = "paper.pdf",
        long length = 1024,
        long pieceLength = 16384,
        byte[]? pieces = null)
    {
        var infoDict = BencodeDictionary.FromUtf8Keys(
            ("length", new BencodeInteger(length)),
            ("name", BencodeBytes.FromUtf8(name)),
            ("piece length", new BencodeInteger(pieceLength)),
            ("pieces", new BencodeBytes(pieces ?? s_onePieceHash)));

        return BencodeEncoder.Encode(BencodeDictionary.FromUtf8Keys(("info", infoDict)));
    }

    private static byte[] BuildMultiFileManifest(
        IReadOnlyList<(string[] PathSegments, long Length, string? Attr)> entries)
    {
        var fileDicts = new List<BencodeValue>(entries.Count);
        foreach (var (segments, length, attr) in entries)
        {
            var pairs = new List<(string Key, BencodeValue Value)>
            {
                ("length", new BencodeInteger(length)),
                ("path", new BencodeList(segments.Select(BencodeBytes.FromUtf8).ToArray()))
            };

            if (attr is not null)
            {
                pairs.Add(("attr", BencodeBytes.FromUtf8(attr)));
            }

            fileDicts.Add(BencodeDictionary.FromUtf8Keys([.. pairs]));
        }

        var infoDict = BencodeDictionary.FromUtf8Keys(
            ("files", new BencodeList(fileDicts)),
            ("name", BencodeBytes.FromUtf8("bundle")),
            ("piece length", new BencodeInteger(16384)),
            ("pieces", new BencodeBytes(s_onePieceHash)));

        return BencodeEncoder.Encode(BencodeDictionary.FromUtf8Keys(("info", infoDict)));
    }

    [SuppressMessage(
        "Security",
        "CA5350:Do Not Use Weak Cryptographic Algorithms",
        Justification = "Test verifies canonical BitTorrent v1 (BEP-3) SHA-1 infohash.")]
    private static string ComputeSha1Lower(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexStringLower(SHA1.HashData(bytes));
}
