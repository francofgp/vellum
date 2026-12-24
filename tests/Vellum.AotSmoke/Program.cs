using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Parquet;
using Parquet.Schema;
using SharpCompress.Compressors.Xz;
using SharpCompress.Readers;
using Vellum.Cli;
using Vellum.Cli.Commands.Serve;
using Vellum.Cli.Infrastructure;
using Vellum.Core.Abstractions;
using Vellum.Core.Bencode;
using Vellum.Core.Diagnostics;
using Vellum.Core.Federation;
using Vellum.Core.Manifests;
using Vellum.Core.Retrieval;
using Vellum.Core.Serialization;

var verifyStaticSqlite = false;
foreach (var arg in args)
{
    if (string.Equals(arg, "--verify-static-sqlite", StringComparison.Ordinal))
    {
        verifyStaticSqlite = true;
    }
    else
    {
        Console.Error.WriteLine($"AOT smoke failed: unknown argument '{arg}'.");
        return 2;
    }
}

var tempDir = Path.Combine(Path.GetTempPath(), "vellum-aot-smoke", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempDir);

try
{
    var sqliteVersion = await VerifyCliDoctorAndCompletionsAsync(tempDir);
    await VerifyManifestAndRetrievalSmokeAsync(tempDir);
    await VerifyCatalogCliSmokeAsync(tempDir);
    await VerifyParquetAndArxivCatalogCliSmokeAsync(tempDir);
    await VerifyServeWebUiSmokeAsync(tempDir);

    if (verifyStaticSqlite)
    {
        VerifyStaticSqlitePackaging();
    }

    VerifySqliteFts5Bm25Catalog(tempDir, verifyStaticSqlite);
    await VerifyParquetColumnarRoundTripAsync(tempDir, CompressionMethod.Snappy);
    await VerifyParquetColumnarRoundTripAsync(tempDir, CompressionMethod.Zstd);
    VerifyParquetNullablePrimitiveSchemas();
    VerifySharpCompressXzAndGzip();

    var staticModeLabel = verifyStaticSqlite ? "static-linked" : "bundled";
    Console.WriteLine(
        $"AOT smoke OK: SQLite {sqliteVersion} ({staticModeLabel}) FTS5+BM25, Parquet.Net columnar (Snappy+Zstd), SharpCompress XZ+TarGz, CLI completions, catalog, search, manifest, get, and serve UI verified.");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"AOT smoke failed: {ex}");
    return 1;
}
finally
{
    try
    {
        Directory.Delete(tempDir, recursive: true);
    }
    catch (IOException)
    {
    }
}

static async Task VerifyServeWebUiSmokeAsync(string tempDir)
{
    var urlTcs = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    using var serveStdout = new StringWriter();
    using var serveStderr = new StringWriter();

    var serveTask = VellumCliApplication.RunAsync(
        ["serve", "--port", "0", "--open", "--data-dir", tempDir],
        new ConsoleStreams(serveStdout, serveStderr, true, true, true),
        configureServices: services => services.Replace(
            ServiceDescriptor.Singleton<IBrowserLauncher>(new SmokeBrowserLauncher(urlTcs))),
        cancellationToken: serverCts.Token);

    var boundUri = await urlTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
    using var http = new HttpClient { BaseAddress = boundUri };

    try
    {
        var html = await http.GetStringAsync("/");
        if (!html.Contains("/assets/simple.min.css", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("serve GET / missing simple.min.css reference.");
        }

        var css = await http.GetStringAsync("/assets/simple.min.css");
        if (css.Length < 2000)
        {
            throw new InvalidOperationException("serve GET /assets/simple.min.css returned unexpectedly short CSS.");
        }

        var statusJson = await http.GetStringAsync("/api/status");
        var status = JsonSerializer.Deserialize(statusJson, VellumJsonContext.Default.WebStatusResponse);
        if (status is null || !status.Healthy || !status.Fts5Available)
        {
            throw new InvalidOperationException($"serve GET /api/status unhealthy: {statusJson}");
        }

        var searchJson = await http.GetStringAsync("/api/search?q=shannon");
        var search = JsonSerializer.Deserialize(searchJson, VellumJsonContext.Default.SearchResult);
        if (search is null || search.TotalReturned < 1)
        {
            throw new InvalidOperationException($"serve GET /api/search returned no hits: {searchJson}");
        }

        using var foreignReq = new HttpRequestMessage(HttpMethod.Get, "/api/status");
        foreignReq.Headers.Host = $"evil.example:{boundUri.Port}";
        using var foreignResp = await http.SendAsync(foreignReq);
        if (foreignResp.StatusCode != HttpStatusCode.Forbidden)
        {
            throw new InvalidOperationException($"Expected 403 for foreign Host, got {foreignResp.StatusCode}.");
        }

        using var csrfReq = new HttpRequestMessage(HttpMethod.Post, "/api/retrieve")
        {
            Content = new StringContent("{\"mode\":\"oa\",\"identifier\":\"10.1000/test\"}", Encoding.UTF8, "application/json")
        };
        csrfReq.Headers.TryAddWithoutValidation("Origin", "https://evil.example");
        using var csrfResp = await http.SendAsync(csrfReq);
        if (csrfResp.StatusCode != HttpStatusCode.Forbidden)
        {
            throw new InvalidOperationException($"Expected 403 for cross-origin POST, got {csrfResp.StatusCode}.");
        }
    }
    finally
    {
        await serverCts.CancelAsync();
    }

    var exitCode = await serveTask;
    if (exitCode != CliExitCodes.Success || serveStdout.ToString().Length > 0)
    {
        throw new InvalidOperationException(
            $"serve exited with {exitCode}. stdout={serveStdout} stderr={serveStderr}");
    }
}

static async Task<string> VerifyCliDoctorAndCompletionsAsync(string tempDir)
{
    using var doctorStdout = new StringWriter();
    using var doctorStderr = new StringWriter();
    var doctorExit = await VellumCliApplication.RunAsync(
        ["doctor", "--json", "--data-dir", tempDir],
        new ConsoleStreams(doctorStdout, doctorStderr, true, true, true));

    if (doctorExit != CliExitCodes.Success)
    {
        throw new InvalidOperationException(
            $"doctor exited with {doctorExit}. stderr={doctorStderr}");
    }

    var report = JsonSerializer.Deserialize(doctorStdout.ToString(), VellumJsonContext.Default.DoctorReport);
    if (report is null || !report.Healthy || !report.Fts5Available || string.IsNullOrWhiteSpace(report.SqliteVersion))
    {
        throw new InvalidOperationException($"Unhealthy doctor report: {doctorStdout}");
    }

    foreach (var shell in new[] { "bash", "zsh", "pwsh", "fish" })
    {
        using var compStdout = new StringWriter();
        using var compStderr = new StringWriter();
        var compExit = await VellumCliApplication.RunAsync(
            ["completions", shell],
            new ConsoleStreams(compStdout, compStderr, true, true, true));

        if (compExit != CliExitCodes.Success || string.IsNullOrWhiteSpace(compStdout.ToString()))
        {
            throw new InvalidOperationException(
                $"completions {shell} exited with {compExit}. stderr={compStderr}");
        }
    }

    return report.SqliteVersion;
}

static async Task VerifyManifestAndRetrievalSmokeAsync(string tempDir)
{
    var manifestPath = Path.Combine(tempDir, "smoke.torrent");
    var smokeInfo = BencodeDictionary.FromUtf8Keys(
        ("length", new BencodeInteger(512)),
        ("name", BencodeBytes.FromUtf8("smoke.pdf")),
        ("piece length", new BencodeInteger(16384)),
        ("pieces", new BencodeBytes(new byte[20])));
    var smokeBytes = BencodeEncoder.Encode(BencodeDictionary.FromUtf8Keys(("info", smokeInfo)));
    await File.WriteAllBytesAsync(manifestPath, smokeBytes);
    var expectedManifest = ManifestParser.Parse(smokeBytes);

    using var inspectStdout = new StringWriter();
    using var inspectStderr = new StringWriter();
    var inspectExit = await VellumCliApplication.RunAsync(
        ["manifest", "inspect", manifestPath, "--json", "--data-dir", tempDir],
        new ConsoleStreams(inspectStdout, inspectStderr, true, true, true));

    if (inspectExit != CliExitCodes.Success || inspectStderr.ToString().Length > 0)
    {
        throw new InvalidOperationException(
            $"manifest inspect exited with {inspectExit}. stderr={inspectStderr}");
    }

    var inspected = JsonSerializer.Deserialize(inspectStdout.ToString(), VellumJsonContext.Default.TorrentManifest);
    if (inspected is null || !string.Equals(inspected.InfoHashHex, expectedManifest.InfoHashHex, StringComparison.Ordinal))
    {
        throw new InvalidOperationException($"manifest inspect JSON mismatch: {inspectStdout}");
    }

    using var verifyStdout = new StringWriter();
    using var verifyStderr = new StringWriter();
    var verifyExit = await VellumCliApplication.RunAsync(
        ["manifest", "verify", manifestPath, "--infohash", expectedManifest.InfoHashHex, "--json", "--data-dir", tempDir],
        new ConsoleStreams(verifyStdout, verifyStderr, true, true, true));

    if (verifyExit != CliExitCodes.Success || verifyStderr.ToString().Length > 0)
    {
        throw new InvalidOperationException(
            $"manifest verify exited with {verifyExit}. stderr={verifyStderr}");
    }

    var verified = JsonSerializer.Deserialize(verifyStdout.ToString(), VellumJsonContext.Default.ManifestVerificationResult);
    if (verified is null || !verified.Verified)
    {
        throw new InvalidOperationException($"manifest verify JSON invalid: {verifyStdout}");
    }

    using var getStdout = new StringWriter();
    using var getStderr = new StringWriter();
    var getExit = await VellumCliApplication.RunAsync(
        ["get", "not-a-valid-doi", "--oa", "--json", "--data-dir", tempDir],
        new ConsoleStreams(getStdout, getStderr, true, true, true));

    if (getExit != CliExitCodes.UsageError || !string.IsNullOrEmpty(getStdout.ToString()))
    {
        throw new InvalidOperationException(
            $"get invalid DOI exited with {getExit}. stdout={getStdout} stderr={getStderr}");
    }

    var sampleResult = new RetrievalResult(
        Identifier: "10.1038/s41586-020-2649-2",
        Provider: OpenAlexRetrievalService.ProviderName,
        Title: "Smoke Test Work",
        ArtifactPath: Path.Combine(tempDir, "10.1038_s41586-020-2649-2.pdf"),
        FileName: "10.1038_s41586-020-2649-2.pdf",
        SizeBytes: 128,
        Sha256: "0000000000000000000000000000000000000000000000000000000000000000",
        OriginUrl: "https://example.org/paper.pdf",
        Verified: true);

    var roundTripped = JsonSerializer.Deserialize(
        JsonSerializer.Serialize(sampleResult, VellumJsonContext.Default.RetrievalResult),
        VellumJsonContext.Default.RetrievalResult);

    if (roundTripped?.Identifier != sampleResult.Identifier)
    {
        throw new InvalidOperationException("RetrievalResult source-gen JSON round-trip mismatch.");
    }

    using var fetchGuardStdout = new StringWriter();
    using var fetchGuardStderr = new StringWriter();
    var fetchGuardExit = await VellumCliApplication.RunAsync(
        ["manifest", "fetch", $"magnet:?xt=urn:btih:{expectedManifest.InfoHashHex}", "--json", "--data-dir", tempDir],
        new ConsoleStreams(fetchGuardStdout, fetchGuardStderr, true, true, true));

    if (fetchGuardExit != CliExitCodes.UsageError || !string.IsNullOrEmpty(fetchGuardStdout.ToString()))
    {
        throw new InvalidOperationException(
            $"manifest fetch without --peers exited with {fetchGuardExit}. stdout={fetchGuardStdout} stderr={fetchGuardStderr}");
    }

    var cached = ManifestCacheService.CacheManifest(tempDir, smokeBytes, expectedManifest.InfoHashHex);
    var fetchResult = ManifestCacheService.ToFetchResult(cached);
    var roundTrippedFetch = JsonSerializer.Deserialize(
        JsonSerializer.Serialize(fetchResult, VellumJsonContext.Default.ManifestFetchResult),
        VellumJsonContext.Default.ManifestFetchResult);

    if (roundTrippedFetch is null ||
        !string.Equals(roundTrippedFetch.InfoHashHex, expectedManifest.InfoHashHex, StringComparison.Ordinal) ||
        !File.Exists(roundTrippedFetch.CachedPath))
    {
        throw new InvalidOperationException("ManifestFetchResult source-gen JSON round-trip or cache mismatch.");
    }
}

static async Task VerifyCatalogCliSmokeAsync(string tempDir)
{
    var jsonlPath = Path.Combine(tempDir, "smoke-works.jsonl");
    const string payload =
        "{\"id\":\"smoke-1\",\"title\":\"Crónica de José Arcadio\",\"authors\":[\"Gabriel García Márquez\"],\"year\":1967,\"doi\":\"https://doi.org/10.1000/SMOKE-1\",\"publisher\":\"Sudamericana\"}\n" +
        "{\"id\":\"smoke-2\",\"title\":\"A Mathematical Theory of Communication\",\"authors\":\"Claude E. Shannon\",\"year\":1948}\n";
    await File.WriteAllTextAsync(jsonlPath, payload, Encoding.UTF8);

    using var importStdout = new StringWriter();
    using var importStderr = new StringWriter();
    var importExit = await VellumCliApplication.RunAsync(
        ["catalog", "import", jsonlPath, "--name", "smoke-cat", "--keep-extra", "--json", "--data-dir", tempDir],
        new ConsoleStreams(importStdout, importStderr, true, true, true));

    if (importExit != CliExitCodes.Success)
    {
        throw new InvalidOperationException(
            $"catalog import exited with {importExit}. stderr={importStderr}");
    }

    var importResult = JsonSerializer.Deserialize(
        importStdout.ToString(),
        VellumJsonContext.Default.CatalogImportResult);
    if (importResult is null || importResult.WorksImported != 2 || importResult.Catalog.Name != "smoke-cat")
    {
        throw new InvalidOperationException($"Unexpected catalog import JSON: {importStdout}");
    }

    using var statusStdout = new StringWriter();
    using var statusStderr = new StringWriter();
    var statusExit = await VellumCliApplication.RunAsync(
        ["catalog", "status", "--json", "--data-dir", tempDir],
        new ConsoleStreams(statusStdout, statusStderr, true, true, true));

    if (statusExit != CliExitCodes.Success || statusStderr.ToString().Length > 0)
    {
        throw new InvalidOperationException(
            $"catalog status exited with {statusExit}. stderr={statusStderr}");
    }

    var statusResult = JsonSerializer.Deserialize(
        statusStdout.ToString(),
        VellumJsonContext.Default.CatalogListResult);
    if (statusResult is null || statusResult.CatalogCount != 1 || statusResult.TotalWorks != 2)
    {
        throw new InvalidOperationException($"Unexpected catalog status JSON: {statusStdout}");
    }

    using var detailStdout = new StringWriter();
    using var detailStderr = new StringWriter();
    var detailExit = await VellumCliApplication.RunAsync(
        ["catalog", "status", "smoke-cat", "--json", "--data-dir", tempDir],
        new ConsoleStreams(detailStdout, detailStderr, true, true, true));

    if (detailExit != CliExitCodes.Success || detailStderr.ToString().Length > 0)
    {
        throw new InvalidOperationException(
            $"catalog status smoke-cat exited with {detailExit}. stderr={detailStderr}");
    }

    var detailResult = JsonSerializer.Deserialize(
        detailStdout.ToString(),
        VellumJsonContext.Default.CatalogInfo);
    if (detailResult is null || detailResult.WorkCount != 2)
    {
        throw new InvalidOperationException($"Unexpected catalog status detail JSON: {detailStdout}");
    }

    using var searchFtsStdout = new StringWriter();
    using var searchFtsStderr = new StringWriter();
    var searchFtsExit = await VellumCliApplication.RunAsync(
        ["search", "jose", "--json", "--data-dir", tempDir],
        new ConsoleStreams(searchFtsStdout, searchFtsStderr, true, true, true));

    if (searchFtsExit != CliExitCodes.Success || searchFtsStderr.ToString().Length > 0)
    {
        throw new InvalidOperationException(
            $"search jose exited with {searchFtsExit}. stderr={searchFtsStderr}");
    }

    var searchFtsResult = JsonSerializer.Deserialize(
        searchFtsStdout.ToString(),
        VellumJsonContext.Default.SearchResult);
    if (searchFtsResult is null ||
        searchFtsResult.TotalReturned != 1 ||
        searchFtsResult.Hits[0].Catalog != "smoke-cat" ||
        searchFtsResult.Hits[0].MatchMode != SearchMatchModes.Fts5 ||
        searchFtsResult.Hits[0].Score <= 0.0)
    {
        throw new InvalidOperationException($"Unexpected search FTS5 JSON: {searchFtsStdout}");
    }

    using var searchDoiStdout = new StringWriter();
    using var searchDoiStderr = new StringWriter();
    var searchDoiExit = await VellumCliApplication.RunAsync(
        ["search", "https://doi.org/10.1000/SMOKE-1", "--json", "--data-dir", tempDir],
        new ConsoleStreams(searchDoiStdout, searchDoiStderr, true, true, true));

    if (searchDoiExit != CliExitCodes.Success || searchDoiStderr.ToString().Length > 0)
    {
        throw new InvalidOperationException(
            $"search DOI exited with {searchDoiExit}. stderr={searchDoiStderr}");
    }

    var searchDoiResult = JsonSerializer.Deserialize(
        searchDoiStdout.ToString(),
        VellumJsonContext.Default.SearchResult);
    if (searchDoiResult is null ||
        searchDoiResult.TotalReturned != 1 ||
        searchDoiResult.Hits[0].MatchMode != SearchMatchModes.Identifier ||
        searchDoiResult.Hits[0].Doi != "10.1000/smoke-1")
    {
        throw new InvalidOperationException($"Unexpected search Identifier JSON: {searchDoiStdout}");
    }

    using var removeStdout = new StringWriter();
    using var removeStderr = new StringWriter();
    var removeExit = await VellumCliApplication.RunAsync(
        ["catalog", "remove", "smoke-cat", "--json", "--data-dir", tempDir],
        new ConsoleStreams(removeStdout, removeStderr, true, true, true));

    if (removeExit != CliExitCodes.Success || removeStderr.ToString().Length > 0)
    {
        throw new InvalidOperationException(
            $"catalog remove exited with {removeExit}. stderr={removeStderr}");
    }

    var removeResult = JsonSerializer.Deserialize(
        removeStdout.ToString(),
        VellumJsonContext.Default.CatalogRemoveResult);
    if (removeResult is null || !removeResult.Removed || removeResult.Name != "smoke-cat")
    {
        throw new InvalidOperationException($"Unexpected catalog remove JSON: {removeStdout}");
    }
}

static async Task VerifyParquetAndArxivCatalogCliSmokeAsync(string tempDir)
{
    // 1. Verify `catalog list --providers --json` discovers built-in `arxiv` provider.
    using (var providersStdout = new StringWriter())
    using (var providersStderr = new StringWriter())
    {
        var providersExit = await VellumCliApplication.RunAsync(
            ["catalog", "list", "--providers", "--json", "--data-dir", tempDir],
            new ConsoleStreams(providersStdout, providersStderr, true, true, true));

        if (providersExit != CliExitCodes.Success || providersStderr.ToString().Length > 0)
        {
            throw new InvalidOperationException(
                $"catalog list --providers exited with {providersExit}. stderr={providersStderr}");
        }

        var providerList = JsonSerializer.Deserialize(
            providersStdout.ToString(),
            VellumJsonContext.Default.CatalogProviderListResult);
        if (providerList is null || !providerList.Providers.Any(static p => string.Equals(p.Name, "arxiv", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"Expected arxiv provider in catalog list --providers JSON: {providersStdout}");
        }
    }

    // 2. Verify generic `catalog import <file.parquet>` including ListField + DateOnly? + --keep-extra.
    var genericParquetPath = Path.Combine(tempDir, "smoke-import.parquet");
    {
        var idField = new DataField<string>("id");
        var titleField = new DataField<string>("title");
        var authorElementField = new DataField<string>("element", nullable: true);
        var authorsListField = new ListField("authors", authorElementField);
        var dateField = new DataField<DateOnly?>("date");
        var doiField = new DataField<string>("doi", nullable: true);
        var topicField = new DataField<string>("topic", nullable: true);

        var schema = new ParquetSchema(idField, titleField, authorsListField, dateField, doiField, topicField);
        await using var fs = File.Create(genericParquetPath);
        await using var writer = await ParquetWriter.CreateAsync(schema, fs);
        using var rg = writer.CreateRowGroup();

        await rg.WriteAsync(idField, ["pq-1", "pq-2"]);
        await rg.WriteAsync(titleField, ["Gödel's Incompleteness Theorems", "Information Theory Foundations"]);
        await rg.WriteAsync(
            authorElementField,
            ["Kurt Gödel", "Claude Shannon", "Warren Weaver"],
            new ReadOnlyMemory<int>([0, 0, 1]));
        await rg.WriteAsync(
            dateField,
            new ReadOnlyMemory<DateOnly?>([new DateOnly(1931, 1, 1), new DateOnly(1949, 9, 1)]));
        await rg.WriteAsync(doiField, ["10.1007/bf01700692", null]);
        await rg.WriteAsync(topicField, ["logic", "communication"]);
    }

    using (var importStdout = new StringWriter())
    using (var importStderr = new StringWriter())
    {
        var importExit = await VellumCliApplication.RunAsync(
            ["catalog", "import", genericParquetPath, "--name", "smoke-parquet", "--keep-extra", "--json", "--data-dir", tempDir],
            new ConsoleStreams(importStdout, importStderr, true, true, true));

        if (importExit != CliExitCodes.Success)
        {
            throw new InvalidOperationException(
                $"catalog import parquet exited with {importExit}. stderr={importStderr}");
        }

        var importResult = JsonSerializer.Deserialize(
            importStdout.ToString(),
            VellumJsonContext.Default.CatalogImportResult);
        if (importResult is null || importResult.WorksImported != 2 || importResult.Catalog.Name != "smoke-parquet")
        {
            throw new InvalidOperationException($"Unexpected Parquet catalog import JSON: {importStdout}");
        }

        VerifyCatalogFtsAndIdentifierLookup(
            importResult.Catalog.DatabasePath,
            ftsQuery: "\"godel\"",
            expectedTitle: "Gödel's Incompleteness Theorems",
            expectedExternalId: "pq-1",
            expectedDoi: "10.1007/bf01700692");
    }

    // 3. Verify `catalog build arxiv --source <arxiv.parquet>` with nested authors_parsed + versions struct list.
    var arxivParquetPath = Path.Combine(tempDir, "smoke-arxiv.parquet");
    {
        var idField = new DataField<string>("id");
        var titleField = new DataField<string>("title");
        var authorsField = new DataField<string>("authors", nullable: true);
        var authorsLeafField = new DataField<string>("element", nullable: true);
        var authorsParsedField = new ListField("authors_parsed", new ListField("element", authorsLeafField));
        var versionTagField = new DataField<string>("version", nullable: true);
        var versionCreatedField = new DataField<string>("created", nullable: true);
        var versionsField = new ListField("versions", new StructField("element", versionTagField, versionCreatedField));
        var doiField = new DataField<string>("doi", nullable: true);
        var categoriesField = new DataField<string>("categories", nullable: true);

        var schema = new ParquetSchema(idField, titleField, authorsField, authorsParsedField, versionsField, doiField, categoriesField);
        await using var fs = File.Create(arxivParquetPath);
        await using var writer = await ParquetWriter.CreateAsync(schema, fs);
        using var rg = writer.CreateRowGroup();

        await rg.WriteAsync(idField, ["arXiv:2403.01234", "hep-th/9905001"]);
        await rg.WriteAsync(titleField, ["Attention Is All\n  You Need", "Large N Field Theories"]);
        await rg.WriteAsync(authorsField, ["Ashish Vaswani; Noam Shazeer", null]);
        await rg.WriteAsync(
            authorsLeafField,
            [null, "Maldacena", "Juan", ""],
            new ReadOnlyMemory<int>([0, 0, 2, 2]));
        await rg.WriteAsync(versionTagField, ["v1", "v1"], new ReadOnlyMemory<int>([0, 0]));
        await rg.WriteAsync(
            versionCreatedField,
            ["Mon, 12 Jun 2017 17:57:34 GMT", "Tue, 18 May 1999 00:00:00 GMT"],
            new ReadOnlyMemory<int>([0, 0]));
        await rg.WriteAsync(doiField, ["https://doi.org/10.48550/ARXIV.2403.01234", null]);
        await rg.WriteAsync(categoriesField, ["cs.CL cs.LG", "hep-th"]);
    }

    using (var buildStdout = new StringWriter())
    using (var buildStderr = new StringWriter())
    {
        var buildExit = await VellumCliApplication.RunAsync(
            ["catalog", "build", "arxiv", "--source", arxivParquetPath, "--json", "--data-dir", tempDir],
            new ConsoleStreams(buildStdout, buildStderr, true, true, true));

        if (buildExit != CliExitCodes.Success)
        {
            throw new InvalidOperationException(
                $"catalog build arxiv exited with {buildExit}. stderr={buildStderr}");
        }

        var buildResult = JsonSerializer.Deserialize(
            buildStdout.ToString(),
            VellumJsonContext.Default.CatalogImportResult);
        if (buildResult is null
            || buildResult.WorksImported != 2
            || buildResult.Catalog.Name != "arxiv"
            || buildResult.Catalog.Provider != "arxiv")
        {
            throw new InvalidOperationException($"Unexpected arXiv build JSON: {buildStdout}");
        }

        VerifyCatalogFtsAndIdentifierLookup(
            buildResult.Catalog.DatabasePath,
            ftsQuery: "\"attention\"",
            expectedTitle: "Attention Is All You Need",
            expectedExternalId: "2403.01234",
            expectedDoi: "10.48550/arxiv.2403.01234");

        VerifyCatalogFtsAndIdentifierLookup(
            buildResult.Catalog.DatabasePath,
            ftsQuery: "\"maldacena\"",
            expectedTitle: "Large N Field Theories",
            expectedExternalId: "hep-th/9905001",
            expectedDoi: null);
    }
}

static void VerifyCatalogFtsAndIdentifierLookup(
    string databasePath,
    string ftsQuery,
    string expectedTitle,
    string expectedExternalId,
    string? expectedDoi)
{
    DoctorService.EnsureSqliteInitialized();
    using var conn = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
    conn.Open();

    using (var ftsCmd = conn.CreateCommand())
    {
        ftsCmd.CommandText =
            """
            SELECT w.title
            FROM works_fts
            JOIN works w ON w.id = works_fts.rowid
            WHERE works_fts MATCH $q
            ORDER BY bm25(works_fts, 2.0, 1.0) ASC
            LIMIT 1;
            """;
        ftsCmd.Parameters.AddWithValue("$q", ftsQuery);
        var foundTitle = ftsCmd.ExecuteScalar() as string;
        if (!string.Equals(foundTitle, expectedTitle, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Expected FTS5 match '{expectedTitle}' for query {ftsQuery}, got '{foundTitle}'.");
        }
    }

    using (var idCmd = conn.CreateCommand())
    {
        idCmd.CommandText = "SELECT title FROM works WHERE external_id = $id LIMIT 1;";
        idCmd.Parameters.AddWithValue("$id", expectedExternalId);
        var foundById = idCmd.ExecuteScalar() as string;
        if (!string.Equals(foundById, expectedTitle, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Expected external_id lookup '{expectedExternalId}' to yield '{expectedTitle}', got '{foundById}'.");
        }
    }

    if (expectedDoi is not null)
    {
        using var doiCmd = conn.CreateCommand();
        doiCmd.CommandText = "SELECT title FROM works WHERE doi = $doi LIMIT 1;";
        doiCmd.Parameters.AddWithValue("$doi", expectedDoi);
        var foundByDoi = doiCmd.ExecuteScalar() as string;
        if (!string.Equals(foundByDoi, expectedTitle, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Expected DOI lookup '{expectedDoi}' to yield '{expectedTitle}', got '{foundByDoi}'.");
        }
    }
}

static void VerifyStaticSqlitePackaging()
{
    var baseDir = AppContext.BaseDirectory;
    var forbiddenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "e_sqlite3.dll",
        "libe_sqlite3.so",
        "libe_sqlite3.dylib",
        "sqlite3.dll",
        "libsqlite3.so",
        "libsqlite3.dylib"
    };

    var leakedLibraries = Directory
        .EnumerateFiles(baseDir, "*", SearchOption.AllDirectories)
        .Where(path =>
        {
            var fileName = Path.GetFileName(path);
            if (forbiddenNames.Contains(fileName))
            {
                return true;
            }

            return fileName.Contains("sqlite3", StringComparison.OrdinalIgnoreCase)
                   && (fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                       || fileName.EndsWith(".so", StringComparison.OrdinalIgnoreCase)
                       || fileName.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase));
        })
        .ToList();

    if (leakedLibraries.Count > 0)
    {
        throw new InvalidOperationException(
            $"Static SQLite verification failed: found loose native SQLite libraries under '{baseDir}': {string.Join(", ", leakedLibraries)}");
    }
}

static void VerifySqliteFts5Bm25Catalog(string tempDir, bool verifyStaticCompileOptions)
{
    DoctorService.EnsureSqliteInitialized();

    var catalogPath = Path.Combine(tempDir, "smoke-catalog.db");
    using var connection = new SqliteConnection($"Data Source={catalogPath};Pooling=False");
    connection.Open();

    if (verifyStaticCompileOptions)
    {
        var compileOptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var pragmaCmd = connection.CreateCommand())
        {
            pragmaCmd.CommandText = "PRAGMA compile_options;";
            using var reader = pragmaCmd.ExecuteReader();
            while (reader.Read())
            {
                compileOptions.Add(reader.GetString(0));
            }
        }

        foreach (var requiredOption in new[] { "ENABLE_FTS5", "OMIT_LOAD_EXTENSION", "THREADSAFE=1" })
        {
            if (!compileOptions.Contains(requiredOption))
            {
                throw new InvalidOperationException(
                    $"Static SQLite missing expected compile option '{requiredOption}'.");
            }
        }

        var extensionBlocked = false;
        try
        {
            connection.EnableExtensions(true);
        }
        catch (SqliteException)
        {
            extensionBlocked = true;
        }

        if (!extensionBlocked)
        {
            throw new InvalidOperationException(
                "Expected EnableExtensions(true) to fail when SQLITE_OMIT_LOAD_EXTENSION is enabled.");
        }
    }

    using (var schemaCmd = connection.CreateCommand())
    {
        schemaCmd.CommandText =
            """
            CREATE TABLE works (
                id            INTEGER PRIMARY KEY,
                external_id   TEXT,
                title         TEXT NOT NULL,
                authors       TEXT,
                year          INTEGER,
                doi           TEXT,
                isbn          TEXT
            );

            CREATE VIRTUAL TABLE works_fts USING fts5(
                title,
                authors,
                content='works',
                content_rowid='id',
                tokenize='unicode61 remove_diacritics 2'
            );

            INSERT INTO works (id, external_id, title, authors, year, doi, isbn) VALUES
                (1, 'work-1', 'On Formally Undecidable Propositions of Principia Mathematica', 'Kurt Gödel', 1931, '10.1007/bf01700692', NULL),
                (2, 'work-2', 'Gödel, Escher, Bach: An Eternal Golden Braid', 'Douglas R. Hofstadter', 1979, NULL, '9780465026562'),
                (3, 'work-3', 'A Mathematical Theory of Communication', 'Claude E. Shannon', 1948, '10.1002/j.1538-7305.1948.tb01338.x', NULL);

            INSERT INTO works_fts(works_fts) VALUES('rebuild');
            INSERT INTO works_fts(works_fts) VALUES('integrity-check');
            """;
        schemaCmd.ExecuteNonQuery();
    }

    var results = new List<(long Id, string Title, double Rank)>();
    using (var queryCmd = connection.CreateCommand())
    {
        queryCmd.CommandText =
            """
            SELECT w.id, w.title, bm25(works_fts, 2.0, 1.0) AS rank
            FROM works_fts
            JOIN works w ON w.id = works_fts.rowid
            WHERE works_fts MATCH '"godel"'
            ORDER BY rank ASC;
            """;
        using var reader = queryCmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add((reader.GetInt64(0), reader.GetString(1), reader.GetDouble(2)));
        }
    }

    if (results.Count != 2)
    {
        throw new InvalidOperationException(
            $"Expected 2 FTS5 matches for diacritic-folded query 'godel', got {results.Count}.");
    }

    if (results[0].Id != 2 || results[1].Id != 1)
    {
        throw new InvalidOperationException(
            $"Unexpected BM25 ranking order: [{results[0].Id} ({results[0].Rank.ToString(CultureInfo.InvariantCulture)}), {results[1].Id} ({results[1].Rank.ToString(CultureInfo.InvariantCulture)})].");
    }

    if (!(results[0].Rank < results[1].Rank && results[1].Rank < 0.0))
    {
        throw new InvalidOperationException(
            $"Expected strictly increasing negative BM25 scores, got {results[0].Rank} and {results[1].Rank}.");
    }
}

static async Task VerifyParquetColumnarRoundTripAsync(string tempDir, CompressionMethod compression)
{
    var idField = new DataField<long>("id");
    var titleField = new DataField<string>("title");
    var authorsField = new DataField<string>("authors", nullable: true);
    var yearField = new DataField<int?>("year");
    var doiField = new DataField<string>("doi", nullable: true);

    var schema = new ParquetSchema(idField, titleField, authorsField, yearField, doiField);

    long[] expectedIds = [101L, 102L, 103L];
    string[] expectedTitles =
    [
        "On Formally Undecidable Propositions",
        "Gödel, Escher, Bach",
        "A Mathematical Theory of Communication"
    ];
    string?[] expectedAuthors =
    [
        "Kurt Gödel",
        "Douglas R. Hofstadter",
        null
    ];
    int?[] expectedYears = [1931, 1979, null];
    string?[] expectedDois =
    [
        "10.1007/bf01700692",
        null,
        "10.1002/j.1538-7305.1948.tb01338.x"
    ];

    var parquetPath = Path.Combine(tempDir, $"works-{compression}.parquet");
    var options = new ParquetOptions { CompressionMethod = compression };

    await using (var writeStream = File.Create(parquetPath))
    await using (var writer = await ParquetWriter.CreateAsync(schema, writeStream, options))
    using (var rowGroupWriter = writer.CreateRowGroup())
    {
        await rowGroupWriter.WriteAsync(idField, new ReadOnlyMemory<long>(expectedIds));
        await rowGroupWriter.WriteAsync(titleField, expectedTitles);
        await rowGroupWriter.WriteAsync(authorsField, expectedAuthors);
        await rowGroupWriter.WriteAsync(yearField, new ReadOnlyMemory<int?>(expectedYears));
        await rowGroupWriter.WriteAsync(doiField, expectedDois);
    }

    await using var reader = await ParquetReader.CreateAsync(parquetPath, options);
    if (reader.RowGroupCount != 1)
    {
        throw new InvalidOperationException(
            $"Expected 1 Parquet row group ({compression}), got {reader.RowGroupCount}.");
    }

    var fields = reader.Schema.GetDataFields();
    if (fields.Length != 5)
    {
        throw new InvalidOperationException(
            $"Expected 5 Parquet data fields ({compression}), got {fields.Length}.");
    }

    using var rowGroupReader = reader.OpenRowGroupReader(0);
    if (rowGroupReader.RowCount != expectedIds.Length)
    {
        throw new InvalidOperationException(
            $"Expected {expectedIds.Length} Parquet rows ({compression}), got {rowGroupReader.RowCount}.");
    }

    var actualIds = new long[rowGroupReader.RowCount];
    var actualTitles = new string?[rowGroupReader.RowCount];
    var actualAuthors = new string?[rowGroupReader.RowCount];
    var actualYears = new int?[rowGroupReader.RowCount];
    var actualDois = new string?[rowGroupReader.RowCount];

    await rowGroupReader.ReadAsync(fields[0], actualIds.AsMemory());
    await rowGroupReader.ReadAsync(fields[1], actualTitles.AsMemory());
    await rowGroupReader.ReadAsync(fields[2], actualAuthors.AsMemory());
    await rowGroupReader.ReadAsync(fields[3], actualYears.AsMemory());
    await rowGroupReader.ReadAsync(fields[4], actualDois.AsMemory());

    for (var i = 0; i < expectedIds.Length; i++)
    {
        if (actualIds[i] != expectedIds[i]
            || !string.Equals(actualTitles[i], expectedTitles[i], StringComparison.Ordinal)
            || !string.Equals(actualAuthors[i], expectedAuthors[i], StringComparison.Ordinal)
            || actualYears[i] != expectedYears[i]
            || !string.Equals(actualDois[i], expectedDois[i], StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Parquet row mismatch at index {i} ({compression}): " +
                $"actual=({actualIds[i]}, '{actualTitles[i]}', '{actualAuthors[i]}', {actualYears[i]}, '{actualDois[i]}').");
        }
    }
}

static void VerifyParquetNullablePrimitiveSchemas()
{
    // Verify Parquet.Schema.DataField construction across all Parquet nullable
    // value types under Native AOT (guards against MissingMetadataException in GetNullable).
    Type[] parquetValueTypes =
    [
        typeof(bool),
        typeof(byte),
        typeof(sbyte),
        typeof(short),
        typeof(ushort),
        typeof(int),
        typeof(uint),
        typeof(long),
        typeof(ulong),
        typeof(float),
        typeof(double),
        typeof(decimal),
        typeof(DateTime),
        typeof(DateOnly),
        typeof(TimeOnly),
        typeof(Guid)
    ];

    foreach (var clrType in parquetValueTypes)
    {
        var field = new DataField($"col_{clrType.Name}", clrType, isNullable: true);
        if (!field.IsNullable || field.ClrNullableIfHasNullsType is null)
        {
            throw new InvalidOperationException(
                $"Unexpected DataField metadata for nullable {clrType.Name}.");
        }
    }
}

static void VerifySharpCompressXzAndGzip()
{
    const string expectedJsonl =
        "{\"title\":\"On Formally Undecidable Propositions\",\"authors\":\"Kurt Gödel\",\"year\":1931,\"doi\":\"10.1007/bf01700692\"}\n" +
        "{\"title\":\"A Mathematical Theory of Communication\",\"authors\":\"Claude E. Shannon\",\"year\":1948,\"doi\":\"10.1002/j.1538-7305.1948.tb01338.x\"}\n";

    // Authentic XZ-compressed UTF-8 fixture matching expectedJsonl (created with `xz -z -c --format=xz -6`).
    const string xzFixtureBase64 =
        "/Td6WFoAAATm1rRGBMDFAfgBIQEWAAAAAAAAAMQgNqngAPcAvV0APYiKhtRU6d03eNVbp/awkIPELTT08v7dLj61WVvWIQ587Z+TnFwKKSCaZNNMo0uHZK5QHspjY7UD8BCKMzfGifWdM1uIIRSpHpQBiLRUFiDWIGCxWJlJ9JyE3KLdjyN1EIArfnLKmWaJlpFGIuZad7G8+nav9rlE4vnAoEBA2kQPR8skJVPpMAswv/v5Bhyfe4CyE/L1hN0trDgC/D264TnWqLVctIKezAe+0puAcb0jSC/K6oZnU3+GPqAAAAAAAKHE3jLZ4KTCAAHhAfgBAAA1YT1hscRn+wIAAAAABFla";

    var xzBytes = Convert.FromBase64String(xzFixtureBase64);
    using (var probeStream = new MemoryStream(xzBytes, writable: false))
    {
        if (!XZStream.IsXZStream(probeStream))
        {
            throw new InvalidOperationException("SharpCompress XZStream.IsXZStream returned false for valid XZ fixture.");
        }
    }

    string extractedXzText;
    using (var inputStream = new MemoryStream(xzBytes, writable: false))
    using (var xzStream = new XZStream(inputStream))
    using (var reader = new StreamReader(xzStream, Encoding.UTF8))
    {
        extractedXzText = reader.ReadToEnd();
    }

    if (!string.Equals(extractedXzText, expectedJsonl, StringComparison.Ordinal))
    {
        throw new InvalidOperationException(
            $"SharpCompress XZStream output mismatch. Actual: {extractedXzText}");
    }

    // Verify BCL GZipStream + TarWriter round-tripped through SharpCompress ReaderFactory.
    using var tarGzBuffer = new MemoryStream();
    using (var gzipOut = new GZipStream(tarGzBuffer, CompressionLevel.Fastest, leaveOpen: true))
    using (var tarWriter = new TarWriter(gzipOut, TarEntryFormat.Pax, leaveOpen: false))
    {
        var payloadBytes = Encoding.UTF8.GetBytes(expectedJsonl);
        var entry = new PaxTarEntry(TarEntryType.RegularFile, "works.jsonl")
        {
            DataStream = new MemoryStream(payloadBytes, writable: false)
        };
        tarWriter.WriteEntry(entry);
    }

    tarGzBuffer.Position = 0;
    string? extractedTarText = null;
    using (var archiveReader = ReaderFactory.OpenReader(tarGzBuffer))
    {
        while (archiveReader.MoveToNextEntry())
        {
            if (archiveReader.Entry.IsDirectory)
            {
                continue;
            }

            if (string.Equals(archiveReader.Entry.Key, "works.jsonl", StringComparison.Ordinal))
            {
                using var entryStream = archiveReader.OpenEntryStream();
                using var entryReader = new StreamReader(entryStream, Encoding.UTF8);
                extractedTarText = entryReader.ReadToEnd();
            }
        }
    }

    if (!string.Equals(extractedTarText, expectedJsonl, StringComparison.Ordinal))
    {
        throw new InvalidOperationException(
            $"SharpCompress ReaderFactory tar.gz extraction mismatch. Actual: {extractedTarText}");
    }
}

sealed class SmokeBrowserLauncher(TaskCompletionSource<Uri> tcs) : IBrowserLauncher
{
    public bool TryOpen(Uri url, out string? errorMessage)
    {
        tcs.TrySetResult(url);
        errorMessage = null;
        return true;
    }
}
