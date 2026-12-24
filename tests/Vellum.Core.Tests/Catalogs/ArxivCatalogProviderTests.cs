using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Parquet;
using Parquet.Schema;
using Vellum.Core.Abstractions;
using Vellum.Core.Catalogs;
using Vellum.Core.Catalogs.Providers;
using Vellum.Core.Retrieval;
using Vellum.TestSupport;

namespace Vellum.Core.Tests.Catalogs;

public sealed class ArxivCatalogProviderTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _libraryDir;
    private readonly string _fixturesDir;
    private readonly CatalogBuilder _catalogBuilder;

    public ArxivCatalogProviderTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "vellum-arxiv-tests", Guid.NewGuid().ToString("N"));
        _libraryDir = Path.Combine(_rootDir, "library");
        _fixturesDir = Path.Combine(_rootDir, "fixtures");
        Directory.CreateDirectory(_libraryDir);
        Directory.CreateDirectory(_fixturesDir);

        _catalogBuilder = new CatalogBuilder(new FileCatalogLock());
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_rootDir))
            {
                Directory.Delete(_rootDir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task BuildAsync_LocalSyntheticParquet_NormalizesIdsYearsAuthorsDoiAndMetadataAndIsFts5Queryable()
    {
        var ct = TestContext.Current.CancellationToken;
        var parquetPath = Path.Combine(_fixturesDir, "arxiv-sample.parquet");
        await WriteSyntheticArxivParquetAsync(parquetPath, ct);

        using var downloader = new SafeHttpDownloader();
        var provider = new ArxivCatalogProvider(_catalogBuilder, downloader);

        var progressMessages = new List<string>();
        var result = await provider.BuildAsync(
            new CatalogBuildRequest(
                LibraryDirectory: _libraryDir,
                CatalogNameOverride: null,
                SourcePathOverride: parquetPath,
                SourceUrlOverride: null,
                MaxDownloadBytes: CatalogBuildRequest.DefaultMaxDownloadBytes,
                Progress: new SyncProgress(progressMessages.Add)),
            ct);

        Assert.Equal("arxiv", result.Catalog.Name);
        Assert.Equal(ArxivCatalogProvider.ProviderName, result.Catalog.Provider);
        Assert.Equal(5, result.RowsRead);
        Assert.Equal(4, result.WorksImported);
        Assert.Equal(1, result.RowsSkipped);
        Assert.NotEmpty(progressMessages);

        var works = ReadAllWorks(result.Catalog.DatabasePath);
        Assert.Equal(4, works.Count);

        // Row 0: arXiv:2403.01234 -> year derived as 2024, multiline title normalized, DOI normalized, metadata preserved
        var row0 = works[0];
        Assert.Equal("2403.01234", row0.ExternalId);
        Assert.Equal("Attention Is All You Need", row0.Title);
        Assert.Equal("Ashish Vaswani; Noam Shazeer", row0.Authors);
        Assert.Equal(2024, row0.Year);
        Assert.Equal("pdf", row0.Format);
        Assert.Equal("en", row0.Language);
        Assert.Equal("10.48550/arxiv.2403.01234", row0.Doi);
        Assert.NotNull(row0.MetadataJson);
        using (var meta0 = JsonDocument.Parse(row0.MetadataJson!))
        {
            Assert.Equal("cs.CL cs.LG", meta0.RootElement.GetProperty("categories").GetString());
            Assert.Equal("We propose a simple attention architecture.", meta0.RootElement.GetProperty("abstract").GetString());
            Assert.Equal("NeurIPS 2024", meta0.RootElement.GetProperty("journal-ref").GetString());
            Assert.Equal("15 pages, 5 figures", meta0.RootElement.GetProperty("comments").GetString());
            Assert.Equal("http://creativecommons.org/licenses/by/4.0/", meta0.RootElement.GetProperty("license").GetString());
            Assert.Equal("REPORT-2024-01", meta0.RootElement.GetProperty("report-no").GetString());
        }

        // Row 1: 9801001 -> legacy YYMM prefix derives 1998; authors from authors_parsed JSON
        var row1 = works[1];
        Assert.Equal("9801001", row1.ExternalId);
        Assert.Equal("Schrödinger's Cat in Quantum Field Theory", row1.Title);
        Assert.Equal("Albert Einstein; Nathan Rosen", row1.Authors);
        Assert.Equal(1998, row1.Year);
        Assert.Equal("pdf", row1.Format);
        Assert.Equal("en", row1.Language);
        Assert.Null(row1.Doi);

        // Row 2: hep-th/9905001 -> legacy archive/YYMMNNN derives 1999
        var row2 = works[2];
        Assert.Equal("hep-th/9905001", row2.ExternalId);
        Assert.Equal("Large N Field Theories and Gravity", row2.Title);
        Assert.Equal("Juan Maldacena", row2.Authors);
        Assert.Equal(1999, row2.Year);

        // Row 3: update_date fallback when no year/published/versions
        var row3 = works[3];
        Assert.Equal("0704.0001", row3.ExternalId);
        Assert.Equal("Calculation of Prompt Diphoton Production", row3.Title);
        Assert.Equal(2008, row3.Year);

        // Verify FTS5 free-text search (including diacritic folding) and exact Identifier lookups
        Assert.Equal(["Schrödinger's Cat in Quantum Field Theory"], QueryFtsTitles(result.Catalog.DatabasePath, "\"schrodinger\""));
        Assert.Equal(["Attention Is All You Need"], QueryFtsTitles(result.Catalog.DatabasePath, "\"attention\""));
        Assert.Equal("Attention Is All You Need", QueryTitleByExternalId(result.Catalog.DatabasePath, "2403.01234"));
        Assert.Equal("Attention Is All You Need", QueryTitleByDoi(result.Catalog.DatabasePath, "10.48550/arxiv.2403.01234"));
    }

    [Fact]
    public async Task BuildAsync_RemoteLoopbackHttpParquetDownload_BuildsCatalogAndCleansStagingFile()
    {
        var ct = TestContext.Current.CancellationToken;
        var parquetPath = Path.Combine(_fixturesDir, "remote-arxiv.parquet");
        await WriteSyntheticArxivParquetAsync(parquetPath, ct);
        var parquetBytes = await File.ReadAllBytesAsync(parquetPath, ct);
        var expectedSha = Convert.ToHexStringLower(SHA256.HashData(parquetBytes));

        await using var server = new LoopbackHttpServer(req =>
        {
            if (req.Target == "/datasets/arxiv.parquet")
            {
                return new LoopbackResponse(
                    200,
                    "OK",
                    parquetBytes,
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Content-Type"] = "application/octet-stream"
                    });
            }

            return LoopbackHttpServer.NotFound();
        });

        using var downloader = new SafeHttpDownloader(
            new HttpSecurityOptions(AllowLoopbackForTesting: true, AllowHttpForTesting: true));
        var options = new ArxivProviderOptions { SourceUri = server.Url("/datasets/arxiv.parquet") };
        var provider = new ArxivCatalogProvider(_catalogBuilder, downloader, options: options);

        var result = await provider.BuildAsync(
            new CatalogBuildRequest(
                LibraryDirectory: _libraryDir,
                CatalogNameOverride: null,
                SourcePathOverride: null,
                SourceUrlOverride: null,
                MaxDownloadBytes: 16L * 1024 * 1024,
                Progress: null),
            ct);

        Assert.Single(server.Requests);
        Assert.Equal("/datasets/arxiv.parquet", server.Requests.Single().Target);
        Assert.Equal("arxiv", result.Catalog.Name);
        Assert.Equal(ArxivCatalogProvider.ProviderName, result.Catalog.Provider);
        Assert.Equal(4, result.WorksImported);
        Assert.Equal(expectedSha, result.Catalog.SourceSha256);

        // Ensure no staged download files remain inside Library Directory
        var stagingDir = CatalogPaths.GetStagingDirectory(_libraryDir);
        if (Directory.Exists(stagingDir))
        {
            Assert.Empty(Directory.GetFiles(stagingDir));
        }
    }

    [Fact]
    public async Task BuildAsync_LocalJsonlJsonlGzAndJsonFixtures_IngestAllSupportedFormatsAndVersionsYear()
    {
        var ct = TestContext.Current.CancellationToken;
        const string jsonl =
            """
            {"id":"0704.0001","title":"Calculation of prompt diphoton\n  production cross sections","authors_parsed":[["Balázs","C.",""],["Berger","E. L.",""]],"categories":"hep-ph","abstract":"A full calculation.","versions":[{"version":"v1","created":"Mon, 2 Apr 2007 19:18:42 GMT"},{"version":"v2","created":"Tue, 24 Jul 2007 20:10:27 GMT"}],"update_date":"2008-11-26","doi":"10.1103/PhysRevD.76.013009"}
            {"id":"arXiv:2301.12345","title":"Offline Preprint","authors":["Ada Lovelace","Grace Hopper"],"categories":"cs.SE"}
            """;

        // 1. .jsonl
        var jsonlPath = Path.Combine(_fixturesDir, "arxiv.jsonl");
        await File.WriteAllTextAsync(jsonlPath, jsonl, Encoding.UTF8, ct);

        // 2. .jsonl.gz
        var jsonlGzPath = Path.Combine(_fixturesDir, "arxiv.jsonl.gz");
        await using (var fs = File.Create(jsonlGzPath))
        await using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
        {
            var bytes = Encoding.UTF8.GetBytes(jsonl);
            await gz.WriteAsync(bytes, ct);
        }

        // 3. .json (JSONL style like Kaggle snapshot)
        var kaggleJsonPath = Path.Combine(_fixturesDir, "arxiv-oai.json");
        await File.WriteAllTextAsync(kaggleJsonPath, jsonl, Encoding.UTF8, ct);

        // 4. .json (JSON array style)
        var arrayJsonPath = Path.Combine(_fixturesDir, "arxiv-array.json");
        const string jsonArray =
            """
            [
              {"id":"2403.01234","title":"Array Format Paper","authors":"Alan Turing","categories":"cs.LO"},
              {"id":"9905001","title":"Legacy Preprint","authors":"Emmy Noether","categories":"math.RA"}
            ]
            """;
        await File.WriteAllTextAsync(arrayJsonPath, jsonArray, Encoding.UTF8, ct);

        using var downloader = new SafeHttpDownloader();
        var provider = new ArxivCatalogProvider(_catalogBuilder, downloader);

        foreach (var (path, name) in new[]
                 {
                     (jsonlPath, "arxiv-jsonl"),
                     (jsonlGzPath, "arxiv-jsonl-gz"),
                     (kaggleJsonPath, "arxiv-oai-json")
                 })
        {
            var res = await provider.BuildAsync(
                new CatalogBuildRequest(_libraryDir, name, path, null, CatalogBuildRequest.DefaultMaxDownloadBytes, null),
                ct);

            Assert.Equal(2, res.WorksImported);
            var works = ReadAllWorks(res.Catalog.DatabasePath);
            Assert.Equal("0704.0001", works[0].ExternalId);
            Assert.Equal("Calculation of prompt diphoton production cross sections", works[0].Title);
            Assert.Equal("C. Balázs; E. L. Berger", works[0].Authors);
            Assert.Equal(2007, works[0].Year); // v1 created year wins over 2008 update_date
            Assert.Equal("10.1103/physrevd.76.013009", works[0].Doi);

            Assert.Equal("2301.12345", works[1].ExternalId);
            Assert.Equal("Ada Lovelace; Grace Hopper", works[1].Authors);
            Assert.Equal(2023, works[1].Year);
        }

        var arrayRes = await provider.BuildAsync(
            new CatalogBuildRequest(_libraryDir, "arxiv-array", arrayJsonPath, null, CatalogBuildRequest.DefaultMaxDownloadBytes, null),
            ct);

        Assert.Equal(2, arrayRes.WorksImported);
        var arrayWorks = ReadAllWorks(arrayRes.Catalog.DatabasePath);
        Assert.Equal(2024, arrayWorks[0].Year);
        Assert.Equal(1999, arrayWorks[1].Year);
    }

    [Fact]
    public async Task BuildAsync_ProductionHttpSecurity_BlocksLoopbackHttpDownload()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer(_ => LoopbackHttpServer.OkJson("{}"));

        using var productionDownloader = new SafeHttpDownloader();
        var provider = new ArxivCatalogProvider(_catalogBuilder, productionDownloader);

        await Assert.ThrowsAsync<VellumOperationalException>(
            () => provider.BuildAsync(
                new CatalogBuildRequest(
                    LibraryDirectory: _libraryDir,
                    CatalogNameOverride: null,
                    SourcePathOverride: null,
                    SourceUrlOverride: server.Url("/arxiv.parquet"),
                    MaxDownloadBytes: 1024 * 1024,
                    Progress: null),
                ct));

        Assert.Empty(server.Requests);
        Assert.False(File.Exists(CatalogPaths.GetCatalogDatabasePath(_libraryDir, "arxiv")));
    }

    [Fact]
    public void CatalogProviderRegistry_ResolvesCaseInsensitivelyAndThrowsUsageExceptionForUnknown()
    {
        using var downloader = new SafeHttpDownloader();
        var arxiv = new ArxivCatalogProvider(_catalogBuilder, downloader);
        var registry = new CatalogProviderRegistry([arxiv]);

        Assert.Single(registry.GetAll());
        Assert.Same(arxiv, registry.Resolve("arxiv"));
        Assert.Same(arxiv, registry.Resolve("ARXIV"));
        Assert.True(registry.TryGet("ArXiv", out var found));
        Assert.Same(arxiv, found);

        var ex = Assert.Throws<VellumUsageException>(() => registry.Resolve("unknown-provider"));
        Assert.Equal(CliExitCodes.UsageError, ex.ExitCode);
        Assert.Contains("arxiv", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("2301.12345", "2301.12345", 2023)]
    [InlineData("arXiv:2403.01234", "2403.01234", 2024)]
    [InlineData("ARXIV:0704.0001v3", "0704.0001v3", 2007)]
    [InlineData("https://arxiv.org/abs/2301.12345", "2301.12345", 2023)]
    [InlineData("https://arxiv.org/pdf/2403.01234.pdf", "2403.01234", 2024)]
    [InlineData("9905001", "9905001", 1999)]
    [InlineData("9801001", "9801001", 1998)]
    [InlineData("hep-th/9905001", "hep-th/9905001", 1999)]
    [InlineData("math.AG/0612001v2", "math.AG/0612001v2", 2006)]
    [InlineData("not-an-arxiv-id", "not-an-arxiv-id", null)]
    public void ArxivIdNormalizationAndYearDerivation_MatchesExpectedValues(
        string rawId,
        string expectedId,
        int? expectedYear)
    {
        Assert.Equal(expectedId, ArxivCatalogProvider.NormalizeArxivId(rawId));
        Assert.Equal(expectedYear, ArxivCatalogProvider.TryDeriveYearFromArxivId(rawId));
    }

    [Fact]
    public async Task BuildAsync_LocalParquetWithNestedAuthorsParsedAndVersionsStructList_ParsesNestedSchemas()
    {
        var ct = TestContext.Current.CancellationToken;
        var parquetPath = Path.Combine(_fixturesDir, "arxiv-nested.parquet");

        var idField = new DataField<string>("id");
        var titleField = new DataField<string>("title");
        var authorsLeafField = new DataField<string>("element", nullable: true);
        var authorsParsedField = new ListField(
            "authors_parsed",
            new ListField("element", authorsLeafField));
        var versionTagField = new DataField<string>("version", nullable: true);
        var versionCreatedField = new DataField<string>("created", nullable: true);
        var versionsField = new ListField(
            "versions",
            new StructField("element", versionTagField, versionCreatedField));

        var schema = new ParquetSchema(idField, titleField, authorsParsedField, versionsField);

        await using (var fs = File.Create(parquetPath))
        await using (var writer = await ParquetWriter.CreateAsync(schema, fs, cancellationToken: ct))
        using (var rg = writer.CreateRowGroup())
        {
            await rg.WriteAsync(idField, ["2401.00001", "2402.00002"]);
            await rg.WriteAsync(titleField, ["Nested Schema Paper", "Second Nested Paper"]);

            // Row 0: [["Doe", "Jane", ""], ["Smith", "John", "Jr."]]
            //   rep levels: 0 (row 0, tuple 0, item 0), 2 (item 1), 2 (item 2), 1 (tuple 1, item 0), 2, 2
            // Row 1: [["Noether", "Emmy", ""]]
            //   rep levels: 0 (row 1, tuple 0, item 0), 2, 2
            await rg.WriteAsync(
                authorsLeafField,
                ["Doe", "Jane", "", "Smith", "John", "Jr.", "Noether", "Emmy", ""],
                new ReadOnlyMemory<int>([0, 2, 2, 1, 2, 2, 0, 2, 2]));

            // Row 0: [{version: "v1", created: "Mon, 2 Apr 2007 19:18:42 GMT"}, {version: "v2", created: "Tue, 10 Jan 2024 00:00:00 GMT"}]
            // Row 1: [{version: null, created: "Fri, 15 Mar 2019 12:00:00 GMT"}]
            await rg.WriteAsync(
                versionTagField,
                ["v1", "v2", null],
                new ReadOnlyMemory<int>([0, 1, 0]));
            await rg.WriteAsync(
                versionCreatedField,
                ["Mon, 2 Apr 2007 19:18:42 GMT", "Tue, 10 Jan 2024 00:00:00 GMT", "Fri, 15 Mar 2019 12:00:00 GMT"],
                new ReadOnlyMemory<int>([0, 1, 0]));
        }

        using var downloader = new SafeHttpDownloader();
        var provider = new ArxivCatalogProvider(_catalogBuilder, downloader);

        var result = await provider.BuildAsync(
            new CatalogBuildRequest(
                LibraryDirectory: _libraryDir,
                CatalogNameOverride: "arxiv-nested",
                SourcePathOverride: parquetPath,
                SourceUrlOverride: null,
                MaxDownloadBytes: CatalogBuildRequest.DefaultMaxDownloadBytes,
                Progress: null),
            ct);

        Assert.Equal(2, result.WorksImported);
        var works = ReadAllWorks(result.Catalog.DatabasePath);
        Assert.Equal(2, works.Count);

        Assert.Equal("2401.00001", works[0].ExternalId);
        Assert.Equal("Jane Doe; John Smith Jr.", works[0].Authors);
        Assert.Equal(2007, works[0].Year);

        Assert.Equal("2402.00002", works[1].ExternalId);
        Assert.Equal("Emmy Noether", works[1].Authors);
        Assert.Equal(2019, works[1].Year);
    }

    private static async Task WriteSyntheticArxivParquetAsync(string path, CancellationToken ct)
    {
        var idField = new DataField<string>("id", nullable: true);
        var titleField = new DataField<string>("title", nullable: true);
        var authorsField = new DataField<string>("authors", nullable: true);
        var authorsParsedField = new DataField<string>("authors_parsed", nullable: true);
        var doiField = new DataField<string>("doi", nullable: true);
        var updateDateField = new DataField<string>("update_date", nullable: true);
        var categoriesField = new DataField<string>("categories", nullable: true);
        var abstractField = new DataField<string>("abstract", nullable: true);
        var journalRefField = new DataField<string>("journal-ref", nullable: true);
        var commentsField = new DataField<string>("comments", nullable: true);
        var licenseField = new DataField<string>("license", nullable: true);
        var reportNoField = new DataField<string>("report-no", nullable: true);

        var schema = new ParquetSchema(
            idField,
            titleField,
            authorsField,
            authorsParsedField,
            doiField,
            updateDateField,
            categoriesField,
            abstractField,
            journalRefField,
            commentsField,
            licenseField,
            reportNoField);

        await using var fs = File.Create(path);
        await using var writer = await ParquetWriter.CreateAsync(schema, fs, cancellationToken: ct);
        using var rg = writer.CreateRowGroup();

        await rg.WriteAsync(idField, [
            "arXiv:2403.01234",
            "9801001",
            "hep-th/9905001",
            "https://arxiv.org/abs/0704.0001",
            "2305.00001"
        ]);
        await rg.WriteAsync(titleField, [
            "Attention Is All\n  You   Need",
            "Schrödinger's Cat in Quantum Field Theory",
            "Large N Field Theories and Gravity",
            "Calculation of Prompt Diphoton Production",
            "   "
        ]);
        await rg.WriteAsync(authorsField, [
            "Ashish Vaswani; Noam Shazeer",
            null,
            "Juan Maldacena",
            "C. Balázs",
            "Skipped Author"
        ]);
        await rg.WriteAsync(authorsParsedField, [
            null,
            "[[\"Einstein\",\"Albert\",\"\"],[\"Rosen\",\"Nathan\",\"\"]]",
            null,
            null,
            null
        ]);
        await rg.WriteAsync(doiField, [
            "https://doi.org/10.48550/ARXIV.2403.01234",
            null,
            null,
            null,
            null
        ]);
        await rg.WriteAsync(updateDateField, [
            null,
            null,
            null,
            "2008-11-26",
            null
        ]);
        await rg.WriteAsync(categoriesField, [
            "cs.CL cs.LG",
            "quant-ph",
            "hep-th",
            "hep-ph",
            null
        ]);
        await rg.WriteAsync(abstractField, [
            "We propose a simple attention architecture.",
            "Quantum entanglement foundations.",
            null,
            null,
            null
        ]);
        await rg.WriteAsync(journalRefField, ["NeurIPS 2024", null, null, null, null]);
        await rg.WriteAsync(commentsField, ["15 pages, 5 figures", null, null, null, null]);
        await rg.WriteAsync(licenseField, ["http://creativecommons.org/licenses/by/4.0/", null, null, null, null]);
        await rg.WriteAsync(reportNoField, ["REPORT-2024-01", null, null, null, null]);
    }

    private static List<WorkRecord> ReadAllWorks(string dbPath)
    {
        SqliteInitializer.EnsureInitialized();
        using var conn = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            """
            SELECT external_id, title, authors, year, language, format, doi, isbn, content_hash, metadata_json
            FROM works
            ORDER BY id ASC;
            """;

        var works = new List<WorkRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            works.Add(new WorkRecord
            {
                ExternalId = reader.IsDBNull(0) ? null : reader.GetString(0),
                Title = reader.GetString(1),
                Authors = reader.IsDBNull(2) ? null : reader.GetString(2),
                Year = reader.IsDBNull(3) ? null : reader.GetInt32(3),
                Language = reader.IsDBNull(4) ? null : reader.GetString(4),
                Format = reader.IsDBNull(5) ? null : reader.GetString(5),
                Doi = reader.IsDBNull(6) ? null : reader.GetString(6),
                Isbn = reader.IsDBNull(7) ? null : reader.GetString(7),
                ContentHash = reader.IsDBNull(8) ? null : reader.GetString(8),
                MetadataJson = reader.IsDBNull(9) ? null : reader.GetString(9)
            });
        }

        return works;
    }

    private static List<string> QueryFtsTitles(string dbPath, string matchExpr)
    {
        SqliteInitializer.EnsureInitialized();
        using var conn = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            """
            SELECT w.title
            FROM works_fts
            JOIN works w ON w.id = works_fts.rowid
            WHERE works_fts MATCH $q
            ORDER BY bm25(works_fts, 2.0, 1.0) ASC;
            """;
        cmd.Parameters.AddWithValue("$q", matchExpr);

        var titles = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            titles.Add(reader.GetString(0));
        }

        return titles;
    }

    private static string? QueryTitleByExternalId(string dbPath, string externalId)
    {
        SqliteInitializer.EnsureInitialized();
        using var conn = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT title FROM works WHERE external_id = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", externalId);
        return cmd.ExecuteScalar() as string;
    }

    private static string? QueryTitleByDoi(string dbPath, string doi)
    {
        SqliteInitializer.EnsureInitialized();
        using var conn = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT title FROM works WHERE doi = $doi LIMIT 1;";
        cmd.Parameters.AddWithValue("$doi", doi);
        return cmd.ExecuteScalar() as string;
    }

    private sealed class SyncProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }
}
