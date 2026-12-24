using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Vellum.Core.Abstractions;
using Vellum.Core.Catalogs;

namespace Vellum.Core.Tests.Catalogs;

public sealed class GenericCatalogImporterTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _libraryDir;
    private readonly string _fixturesDir;
    private readonly GenericCatalogImporter _importer;

    public GenericCatalogImporterTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "vellum-importer-tests", Guid.NewGuid().ToString("N"));
        _libraryDir = Path.Combine(_rootDir, "library");
        _fixturesDir = Path.Combine(_rootDir, "fixtures");
        Directory.CreateDirectory(_libraryDir);
        Directory.CreateDirectory(_fixturesDir);

        var lockManager = new FileCatalogLock();
        var builder = new CatalogBuilder(lockManager);
        _importer = new GenericCatalogImporter(
            builder,
            [new JsonlCatalogRecordReader(), new CsvCatalogRecordReader()]);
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
    public async Task ImportAsync_Jsonl_AutoDetectsColumnsNormalizesIdentifiersAndJoinsAuthorArrays()
    {
        var ct = TestContext.Current.CancellationToken;
        var jsonl =
            """
            {"arxiv_id":"math/0101001","book_title":"On Formally Undecidable Propositions","authors":["Kurt Gödel","Jean van Heijenoort"],"pub_year":1931,"lang":"en","ext":"pdf","doi":"https://doi.org/10.1007/BF01700692","isbn13":"978-0-465-02656-2","sha256":"ABCDEF0123456789","publisher":"Springer","pages":38}
            {"id":"shannon-1948","paper_title":"A Mathematical Theory of Communication","author":"Claude E. Shannon","date":"1948-07-01","doi":"doi:10.1002/J.1538-7305.1948.TB01338.X","isbn10":"0 201 63361 2","md5":"DEADBEEF","open_access":true,"empty_note":""}
            {"author":"Missing Title Author","year":2020}
            """;

        var path = Path.Combine(_fixturesDir, "sample.jsonl");
        await File.WriteAllTextAsync(path, jsonl, Encoding.UTF8, ct);
        var expectedSha = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(path, ct)));

        var result = await _importer.ImportAsync(
            new CatalogImportRequest
            {
                LibraryDirectory = _libraryDir,
                CatalogName = "papers",
                SourceFilePath = path,
                KeepExtra = true
            },
            cancellationToken: ct);

        Assert.Equal("papers", result.Catalog.Name);
        Assert.Equal(GenericCatalogImporter.ProviderName, result.Catalog.Provider);
        Assert.Equal(expectedSha, result.Catalog.SourceSha256);
        Assert.Equal(3, result.RowsRead);
        Assert.Equal(2, result.WorksImported);
        Assert.Equal(1, result.RowsSkipped);

        var rows = ReadAllWorks(result.Catalog.DatabasePath);
        Assert.Equal(2, rows.Count);

        var first = rows[0];
        Assert.Equal("math/0101001", first.ExternalId);
        Assert.Equal("On Formally Undecidable Propositions", first.Title);
        Assert.Equal("Kurt Gödel; Jean van Heijenoort", first.Authors);
        Assert.Equal(1931, first.Year);
        Assert.Equal("en", first.Language);
        Assert.Equal("pdf", first.Format);
        Assert.Equal("10.1007/bf01700692", first.Doi);
        Assert.Equal("9780465026562", first.Isbn);
        Assert.Equal("abcdef0123456789", first.ContentHash);
        Assert.NotNull(first.MetadataJson);
        using (var metaDoc = JsonDocument.Parse(first.MetadataJson))
        {
            Assert.Equal("Springer", metaDoc.RootElement.GetProperty("publisher").GetString());
            Assert.Equal(38, metaDoc.RootElement.GetProperty("pages").GetInt32());
            Assert.False(metaDoc.RootElement.TryGetProperty("book_title", out _));
        }

        var second = rows[1];
        Assert.Equal("shannon-1948", second.ExternalId);
        Assert.Equal("A Mathematical Theory of Communication", second.Title);
        Assert.Equal("Claude E. Shannon", second.Authors);
        Assert.Equal(1948, second.Year);
        Assert.Equal("10.1002/j.1538-7305.1948.tb01338.x", second.Doi);
        Assert.Equal("0201633612", second.Isbn);
        Assert.Equal("deadbeef", second.ContentHash);
        Assert.NotNull(second.MetadataJson);
        using (var metaDoc = JsonDocument.Parse(second.MetadataJson))
        {
            Assert.True(metaDoc.RootElement.GetProperty("open_access").GetBoolean());
            Assert.False(metaDoc.RootElement.TryGetProperty("empty_note", out _));
        }
    }

    [Theory]
    [InlineData("works.jsonl.gz")]
    [InlineData("works.ndjson")]
    [InlineData("works.ndjson.gz")]
    public async Task ImportAsync_JsonlAndNdjsonVariants_IngestCleanly(string fileName)
    {
        var ct = TestContext.Current.CancellationToken;
        const string payload =
            "{\"title\":\"Work One\",\"authors\":[\"Alice\",\"Bob\"],\"year\":2021}\n" +
            "\n" +
            "{\"title\":\"Work Two\",\"author\":\"Carol\",\"published_year\":2022}\n";

        var path = Path.Combine(_fixturesDir, fileName);
        if (fileName.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
        {
            await WriteGzipTextAsync(path, payload, ct);
        }
        else
        {
            await File.WriteAllTextAsync(path, payload, Encoding.UTF8, ct);
        }

        var result = await _importer.ImportAsync(
            new CatalogImportRequest
            {
                LibraryDirectory = _libraryDir,
                CatalogName = "ndjson-variant",
                SourceFilePath = path
            },
            cancellationToken: ct);

        Assert.Equal(2, result.RowsRead);
        Assert.Equal(2, result.WorksImported);
        Assert.Equal(0, result.RowsSkipped);

        var rows = ReadAllWorks(result.Catalog.DatabasePath);
        Assert.Equal("Alice; Bob", rows[0].Authors);
        Assert.Equal(2022, rows[1].Year);
        Assert.Null(rows[0].MetadataJson);
    }

    [Fact]
    public async Task ImportAsync_CsvRfc4180_HandlesQuotedCommasEscapedQuotesAndEmbeddedNewlines()
    {
        var ct = TestContext.Current.CancellationToken;
        var csv =
            "id,title,creator,date,doi,isbn,language,filetype,notes\r\n" +
            "1,\"Gödel, Escher, Bach:\r\nAn \"\"Eternal\"\" Golden Braid\",\"Hofstadter, Douglas R.\",1979-04-01,https://dx.doi.org/10.1000/GEB,978-0-465-02656-2,en,epub,\"Line 1\nLine 2, with comma\"\r\n" +
            "\r\n" +
            "2,\"\",Anonymous,2020,,,,pdf,skipped\r\n" +
            "3,Simple Title,Single Author,May 1950,,,fr,pdf,";

        var path = Path.Combine(_fixturesDir, "books.csv");
        await File.WriteAllTextAsync(path, csv, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), ct);

        var result = await _importer.ImportAsync(
            new CatalogImportRequest
            {
                LibraryDirectory = _libraryDir,
                CatalogName = "csv-books",
                SourceFilePath = path,
                KeepExtra = true
            },
            cancellationToken: ct);

        Assert.Equal(3, result.RowsRead);
        Assert.Equal(2, result.WorksImported);
        Assert.Equal(1, result.RowsSkipped);

        var rows = ReadAllWorks(result.Catalog.DatabasePath);
        Assert.Equal(2, rows.Count);

        Assert.Equal("1", rows[0].ExternalId);
        Assert.Equal("Gödel, Escher, Bach:\r\nAn \"Eternal\" Golden Braid", rows[0].Title);
        Assert.Equal("Hofstadter, Douglas R.", rows[0].Authors);
        Assert.Equal(1979, rows[0].Year);
        Assert.Equal("10.1000/geb", rows[0].Doi);
        Assert.Equal("9780465026562", rows[0].Isbn);
        Assert.Equal("en", rows[0].Language);
        Assert.Equal("epub", rows[0].Format);
        Assert.NotNull(rows[0].MetadataJson);
        using (var meta = JsonDocument.Parse(rows[0].MetadataJson!))
        {
            Assert.Equal("Line 1\nLine 2, with comma", meta.RootElement.GetProperty("notes").GetString());
        }

        Assert.Equal("3", rows[1].ExternalId);
        Assert.Equal("Simple Title", rows[1].Title);
        Assert.Equal(1950, rows[1].Year);
        Assert.Null(rows[1].MetadataJson);
    }

    [Fact]
    public async Task ImportAsync_CsvGz_DecompressesAndImportsCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        const string csv =
            "name,creators,publication_year,hash\n" +
            "Compressed Paper,\"Ada Lovelace\",1843,CAFEBABE\n";

        var path = Path.Combine(_fixturesDir, "archive.csv.gz");
        await WriteGzipTextAsync(path, csv, ct);

        var result = await _importer.ImportAsync(
            new CatalogImportRequest
            {
                LibraryDirectory = _libraryDir,
                CatalogName = "csv-gz",
                SourceFilePath = path
            },
            cancellationToken: ct);

        Assert.Equal(1, result.WorksImported);
        var rows = ReadAllWorks(result.Catalog.DatabasePath);
        Assert.Single(rows);
        Assert.Equal("Compressed Paper", rows[0].Title);
        Assert.Equal("Ada Lovelace", rows[0].Authors);
        Assert.Equal(1843, rows[0].Year);
        Assert.Equal("cafebabe", rows[0].ContentHash);
    }

    [Fact]
    public async Task ImportAsync_MappingFileAndExplicitOverrides_CliOverridesTakePrecedence()
    {
        var ct = TestContext.Current.CancellationToken;
        const string csv =
            "headline,alt_title,writer,yr,ref_id,checksum,tag\n" +
            "Primary Headline,Fallback Title,Marie Curie,1903,curie-1903,AABBCC,physics\n";

        var csvPath = Path.Combine(_fixturesDir, "custom.csv");
        await File.WriteAllTextAsync(csvPath, csv, Encoding.UTF8, ct);

        const string mappingJson =
            """
            {
              "title": "alt_title",
              "authors": "writer",
              "year": "yr",
              "id": "ref_id",
              "hash": "checksum"
            }
            """;
        var mappingPath = Path.Combine(_fixturesDir, "mapping.json");
        await File.WriteAllTextAsync(mappingPath, mappingJson, Encoding.UTF8, ct);

        var fromFile = ColumnMappingLoader.LoadFromFile(mappingPath);
        var merged = fromFile.MergeWith(new ColumnMappingOverrides { Title = "headline" });

        var result = await _importer.ImportAsync(
            new CatalogImportRequest
            {
                LibraryDirectory = _libraryDir,
                CatalogName = "mapped",
                SourceFilePath = csvPath,
                ColumnOverrides = merged,
                KeepExtra = true
            },
            cancellationToken: ct);

        Assert.Equal(1, result.WorksImported);
        var row = Assert.Single(ReadAllWorks(result.Catalog.DatabasePath));
        Assert.Equal("Primary Headline", row.Title);
        Assert.Equal("Marie Curie", row.Authors);
        Assert.Equal(1903, row.Year);
        Assert.Equal("curie-1903", row.ExternalId);
        Assert.Equal("aabbcc", row.ContentHash);
        Assert.NotNull(row.MetadataJson);
        using var meta = JsonDocument.Parse(row.MetadataJson!);
        Assert.Equal("Fallback Title", meta.RootElement.GetProperty("alt_title").GetString());
        Assert.Equal("physics", meta.RootElement.GetProperty("tag").GetString());
    }

    [Fact]
    public async Task ImportAsync_MalformedJsonlOrCsvOrUnsupportedExtension_ThrowsExpectedExceptions()
    {
        var ct = TestContext.Current.CancellationToken;

        var unsupportedPath = Path.Combine(_fixturesDir, "data.txt");
        await File.WriteAllTextAsync(unsupportedPath, "hello", Encoding.UTF8, ct);
        await Assert.ThrowsAsync<VellumUsageException>(
            () => _importer.ImportAsync(
                new CatalogImportRequest
                {
                    LibraryDirectory = _libraryDir,
                    CatalogName = "bad-ext",
                    SourceFilePath = unsupportedPath
                },
                cancellationToken: ct));

        var badJsonlPath = Path.Combine(_fixturesDir, "broken.jsonl");
        await File.WriteAllTextAsync(badJsonlPath, "{not valid json}\n", Encoding.UTF8, ct);
        await Assert.ThrowsAsync<VellumIntegrityException>(
            () => _importer.ImportAsync(
                new CatalogImportRequest
                {
                    LibraryDirectory = _libraryDir,
                    CatalogName = "bad-jsonl",
                    SourceFilePath = badJsonlPath
                },
                cancellationToken: ct));

        var badCsvPath = Path.Combine(_fixturesDir, "broken.csv");
        await File.WriteAllTextAsync(badCsvPath, "title,authors\n\"unterminated quote,Alice", Encoding.UTF8, ct);
        await Assert.ThrowsAsync<VellumIntegrityException>(
            () => _importer.ImportAsync(
                new CatalogImportRequest
                {
                    LibraryDirectory = _libraryDir,
                    CatalogName = "bad-csv",
                    SourceFilePath = badCsvPath
                },
                cancellationToken: ct));

        var badGzPath = Path.Combine(_fixturesDir, "broken.jsonl.gz");
        await File.WriteAllBytesAsync(badGzPath, "not-gzip-bytes"u8.ToArray(), ct);
        await Assert.ThrowsAsync<VellumIntegrityException>(
            () => _importer.ImportAsync(
                new CatalogImportRequest
                {
                    LibraryDirectory = _libraryDir,
                    CatalogName = "bad-gz",
                    SourceFilePath = badGzPath
                },
                cancellationToken: ct));
    }

    private static async Task WriteGzipTextAsync(string path, string content, CancellationToken ct)
    {
        await using var fs = File.Create(path);
        await using var gzip = new GZipStream(fs, CompressionLevel.Fastest);
        var bytes = Encoding.UTF8.GetBytes(content);
        await gzip.WriteAsync(bytes, ct);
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
}
