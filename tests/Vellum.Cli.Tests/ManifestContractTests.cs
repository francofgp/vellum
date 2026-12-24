using System.Text.Json;
using Vellum.Cli.Tests.TestSupport;
using Vellum.Core.Abstractions;
using Vellum.Core.Bencode;
using Vellum.Core.Manifests;
using Vellum.Core.Serialization;

namespace Vellum.Cli.Tests;

public sealed class ManifestContractTests
{
    private static readonly byte[] s_pieceHash = Enumerable.Range(0, 20).Select(static i => (byte)(i + 1)).ToArray();

    [Fact]
    public async Task ManifestInspect_TableMode_RendersSummaryAndOrderedFilesToStdout()
    {
        using var harness = new CliTestHarness();
        var (path, expected) = await WriteMultiFileFixtureAsync(harness, "collection.torrent");

        var result = await harness.RunAsync(
            ["manifest", "inspect", path, "--no-color"],
            TestContext.Current.CancellationToken);

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Equal(string.Empty, result.Stderr);
        Assert.Contains(expected.InfoHashHex, result.Stdout, StringComparison.Ordinal);
        Assert.Contains(expected.Name, result.Stdout, StringComparison.Ordinal);
        Assert.Contains("Multi-file", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("docs/guide.pdf", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("readme.txt", result.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManifestInspect_JsonMode_EmitsCleanJsonAndSupportsRelativePath()
    {
        using var harness = new CliTestHarness();
        var (_, expected) = await WriteMultiFileFixtureAsync(harness, "relative.torrent");

        var result = await harness.RunAsync(
            ["manifest", "inspect", "relative.torrent", "--json"],
            TestContext.Current.CancellationToken);

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Equal(string.Empty, result.Stderr);

        var actual = JsonSerializer.Deserialize(result.Stdout, VellumJsonContext.Default.TorrentManifest);
        Assert.NotNull(actual);
        Assert.Equal(expected.InfoHashHex, actual.InfoHashHex);
        Assert.Equal(expected.Name, actual.Name);
        Assert.Equal(expected.PieceLength, actual.PieceLength);
        Assert.Equal(expected.TotalLengthBytes, actual.TotalLengthBytes);
        Assert.False(actual.IsSingleFile);
        Assert.Equal(expected.Trackers, actual.Trackers);
        Assert.Equal(expected.Files, actual.Files);
    }

    [Fact]
    public async Task ManifestInspect_VerboseWithJson_RoutesDiagnosticsOnlyToStderr()
    {
        using var harness = new CliTestHarness();
        var (path, expected) = await WriteMultiFileFixtureAsync(harness, "verbose.torrent");

        var result = await harness.RunAsync(
            ["manifest", "inspect", path, "--format", "json", "--verbose"],
            TestContext.Current.CancellationToken);

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Contains("Inspecting Manifest offline", result.Stderr, StringComparison.Ordinal);

        var actual = JsonSerializer.Deserialize(result.Stdout, VellumJsonContext.Default.TorrentManifest);
        Assert.NotNull(actual);
        Assert.Equal(expected.InfoHashHex, actual.InfoHashHex);
    }

    [Fact]
    public async Task ManifestInspect_MissingFile_ReturnsOperationalErrorExitCode1()
    {
        using var harness = new CliTestHarness();

        var result = await harness.RunAsync(
            ["manifest", "inspect", "missing.torrent"],
            TestContext.Current.CancellationToken);

        Assert.Equal(CliExitCodes.OperationalError, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Contains("not found", result.Stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ManifestInspect_MalformedBencode_ReturnsIntegrityErrorExitCode3()
    {
        using var harness = new CliTestHarness();
        var path = Path.Combine(harness.WorkingDirectory, "corrupt.torrent");
        await File.WriteAllBytesAsync(path, "d1:bi2e1:ai1ee"u8.ToArray(), TestContext.Current.CancellationToken);

        var result = await harness.RunAsync(
            ["manifest", "inspect", path, "--json"],
            TestContext.Current.CancellationToken);

        Assert.Equal(CliExitCodes.IntegrityError, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Contains("error:", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManifestInspect_HostilePathTraversal_ReturnsIntegrityErrorExitCode3()
    {
        using var harness = new CliTestHarness();
        var infoDict = BencodeDictionary.FromUtf8Keys(
            ("files", new BencodeList([
                BencodeDictionary.FromUtf8Keys(
                    ("length", new BencodeInteger(128)),
                    ("path", new BencodeList([BencodeBytes.FromUtf8(".."), BencodeBytes.FromUtf8("escape.pdf")])))
            ])),
            ("name", BencodeBytes.FromUtf8("hostile")),
            ("piece length", new BencodeInteger(16384)),
            ("pieces", new BencodeBytes(s_pieceHash)));

        var path = Path.Combine(harness.WorkingDirectory, "hostile.torrent");
        await File.WriteAllBytesAsync(
            path,
            BencodeEncoder.Encode(BencodeDictionary.FromUtf8Keys(("info", infoDict))),
            TestContext.Current.CancellationToken);

        var result = await harness.RunAsync(
            ["manifest", "inspect", path],
            TestContext.Current.CancellationToken);

        Assert.Equal(CliExitCodes.IntegrityError, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Contains("traversal", result.Stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ManifestVerify_ExactMatchTableAndJson_ReturnsSuccessExitCode0()
    {
        using var harness = new CliTestHarness();
        var (path, expected) = await WriteMultiFileFixtureAsync(harness, "verify.torrent");

        var tableResult = await harness.RunAsync(
            ["manifest", "verify", path, "--infohash", expected.InfoHashHex, "--no-color"],
            TestContext.Current.CancellationToken);

        Assert.Equal(CliExitCodes.Success, tableResult.ExitCode);
        Assert.Equal(string.Empty, tableResult.Stderr);
        Assert.Contains("VERIFIED", tableResult.Stdout, StringComparison.Ordinal);
        Assert.Contains(expected.InfoHashHex, tableResult.Stdout, StringComparison.Ordinal);

        var jsonResult = await harness.RunAsync(
            ["manifest", "verify", path, "--infohash", expected.InfoHashHex.ToUpperInvariant(), "--json"],
            TestContext.Current.CancellationToken);

        Assert.Equal(CliExitCodes.Success, jsonResult.ExitCode);
        Assert.Equal(string.Empty, jsonResult.Stderr);

        var verified = JsonSerializer.Deserialize(jsonResult.Stdout, VellumJsonContext.Default.ManifestVerificationResult);
        Assert.NotNull(verified);
        Assert.True(verified.Verified);
        Assert.Equal(expected.InfoHashHex, verified.InfoHashHex);
        Assert.Equal(expected.InfoHashHex, verified.ExpectedInfoHashHex);
        Assert.Equal(expected.Name, verified.Name);
        Assert.Equal(expected.Files.Count, verified.FileCount);
        Assert.Equal(expected.TotalLengthBytes, verified.TotalLengthBytes);
    }

    [Fact]
    public async Task ManifestVerify_Mismatch_ReturnsIntegrityErrorExitCode3WithEmptyStdout()
    {
        using var harness = new CliTestHarness();
        var (path, expected) = await WriteMultiFileFixtureAsync(harness, "mismatch.torrent");
        var wrongHex = expected.InfoHashHex.StartsWith('a')
            ? "b" + expected.InfoHashHex[1..]
            : "a" + expected.InfoHashHex[1..];

        var result = await harness.RunAsync(
            ["manifest", "verify", path, "--infohash", wrongHex, "--json"],
            TestContext.Current.CancellationToken);

        Assert.Equal(CliExitCodes.IntegrityError, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Contains("mismatch", result.Stderr, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(wrongHex, result.Stderr, StringComparison.Ordinal);
        Assert.Contains(expected.InfoHashHex, result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManifestVerify_InvalidHex_ReturnsUsageErrorExitCode2WithEmptyStdout()
    {
        using var harness = new CliTestHarness();
        var (path, _) = await WriteMultiFileFixtureAsync(harness, "badhex.torrent");

        var result = await harness.RunAsync(
            ["manifest", "verify", path, "--infohash", "not-a-valid-sha1"],
            TestContext.Current.CancellationToken);

        Assert.Equal(CliExitCodes.UsageError, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Contains("40-character hexadecimal", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManifestVerify_MissingRequiredOption_ReturnsUsageErrorExitCode2()
    {
        using var harness = new CliTestHarness();
        var (path, _) = await WriteMultiFileFixtureAsync(harness, "noopt.torrent");

        var result = await harness.RunAsync(
            ["manifest", "verify", path],
            TestContext.Current.CancellationToken);

        Assert.Equal(CliExitCodes.UsageError, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Contains("error:", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManifestVerify_MissingFile_ReturnsOperationalErrorExitCode1()
    {
        using var harness = new CliTestHarness();
        var validHex = new string('f', 40);

        var result = await harness.RunAsync(
            ["manifest", "verify", "missing.torrent", "--infohash", validHex],
            TestContext.Current.CancellationToken);

        Assert.Equal(CliExitCodes.OperationalError, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Contains("not found", result.Stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ManifestVerify_MalformedFile_ReturnsIntegrityErrorExitCode3()
    {
        using var harness = new CliTestHarness();
        var path = Path.Combine(harness.WorkingDirectory, "broken.torrent");
        await File.WriteAllBytesAsync(path, "i01e"u8.ToArray(), TestContext.Current.CancellationToken);

        var result = await harness.RunAsync(
            ["manifest", "verify", path, "--infohash", new string('0', 40)],
            TestContext.Current.CancellationToken);

        Assert.Equal(CliExitCodes.IntegrityError, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Contains("error:", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Completions_IncludesManifestSubcommands()
    {
        using var harness = new CliTestHarness();

        var result = await harness.RunAsync(["completions", "bash"], TestContext.Current.CancellationToken);

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Contains("manifest", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("inspect", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("verify", result.Stdout, StringComparison.Ordinal);
    }

    private static async Task<(string FilePath, TorrentManifest Parsed)> WriteMultiFileFixtureAsync(
        CliTestHarness harness,
        string fileName)
    {
        var infoDict = BencodeDictionary.FromUtf8Keys(
            ("files", new BencodeList([
                BencodeDictionary.FromUtf8Keys(
                    ("length", new BencodeInteger(4096)),
                    ("path", new BencodeList([BencodeBytes.FromUtf8("docs"), BencodeBytes.FromUtf8("guide.pdf")]))),
                BencodeDictionary.FromUtf8Keys(
                    ("length", new BencodeInteger(256)),
                    ("path", new BencodeList([BencodeBytes.FromUtf8("readme.txt")])))
            ])),
            ("name", BencodeBytes.FromUtf8("vellum-fixture")),
            ("piece length", new BencodeInteger(16384)),
            ("pieces", new BencodeBytes(s_pieceHash)));

        var root = BencodeDictionary.FromUtf8Keys(
            ("announce", BencodeBytes.FromUtf8("http://127.0.0.1:6969/announce")),
            ("info", infoDict));

        var bytes = BencodeEncoder.Encode(root);
        var path = Path.Combine(harness.WorkingDirectory, fileName);
        await File.WriteAllBytesAsync(path, bytes, TestContext.Current.CancellationToken);

        return (path, ManifestParser.Parse(bytes));
    }
}
