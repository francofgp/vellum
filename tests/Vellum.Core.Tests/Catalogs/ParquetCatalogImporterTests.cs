using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Parquet;
using Parquet.Schema;
using Vellum.Core.Abstractions;
using Vellum.Core.Catalogs;

namespace Vellum.Core.Tests.Catalogs;

public sealed class ParquetCatalogImporterTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _libraryDir;
    private readonly string _fixturesDir;
    private readonly GenericCatalogImporter _importer;

    public ParquetCatalogImporterTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "vellum-parquet-tests", Guid.NewGuid().ToString("N"));
        _libraryDir = Path.Combine(_rootDir, "library");
        _fixturesDir = Path.Combine(_rootDir, "fixtures");
        Directory.CreateDirectory(_libraryDir);
        Directory.CreateDirectory(_fixturesDir);

        var lockManager = new FileCatalogLock();
        var builder = new CatalogBuilder(lockManager);
        _importer = new GenericCatalogImporter(
            builder,
            [new ParquetCatalogRecordReader(), new JsonlCatalogRecordReader(), new CsvCatalogRecordReader()]);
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

    [Theory]
    [InlineData(CompressionMethod.Snappy)]
    [InlineData(CompressionMethod.Zstd)]
    public async Task ImportAsync_ParquetMultiRowGroupAndNullableTypes_BuildsQueryableFts5Catalog(
        CompressionMethod compression)
    {
        var ct = TestContext.Current.CancellationToken;
        var parquetPath = Path.Combine(_fixturesDir, $"works-{compression}.parquet");

        var idField = new DataField<long>("id");
        var titleField = new DataField<string>("title", nullable: true);
        var authorsField = new DataField<string>("authors", nullable: true);
        var yearField = new DataField<int?>("year");
        var publishedField = new DataField<DateTime?>("published_at");
        var doiField = new DataField<string>("doi", nullable: true);
        var isbnField = new DataField<string>("isbn", nullable: true);
        var ratingField = new DataField<double?>("rating");
        var priceField = new DataField<decimal?>("price");
        var oaField = new DataField<bool?>("open_access");

        var schema = new ParquetSchema(
            idField,
            titleField,
            authorsField,
            yearField,
            publishedField,
            doiField,
            isbnField,
            ratingField,
            priceField,
            oaField);

        var parquetOptions = new ParquetOptions { CompressionMethod = compression };
        await using (var fs = File.Create(parquetPath))
        await using (var writer = await ParquetWriter.CreateAsync(schema, fs, parquetOptions, cancellationToken: ct))
        {
            // Row group 1
            using (var rg1 = writer.CreateRowGroup())
            {
                await rg1.WriteAsync(idField, new ReadOnlyMemory<long>([101L, 102L]), cancellationToken: ct);
                await rg1.WriteAsync(titleField, ["On Formally Undecidable Propositions", "Gödel, Escher, Bach"]);
                await rg1.WriteAsync(authorsField, ["Kurt Gödel", "Douglas R. Hofstadter"]);
                await rg1.WriteAsync(yearField, new ReadOnlyMemory<int?>([1931, 1979]), cancellationToken: ct);
                await rg1.WriteAsync(
                    publishedField,
                    new ReadOnlyMemory<DateTime?>([new DateTime(1931, 1, 1, 0, 0, 0, DateTimeKind.Utc), null]),
                    cancellationToken: ct);
                await rg1.WriteAsync(doiField, ["https://doi.org/10.1007/BF01700692", null]);
                await rg1.WriteAsync(isbnField, [null, "978-0-465-02656-2"]);
                await rg1.WriteAsync(ratingField, new ReadOnlyMemory<double?>([4.95, null]), cancellationToken: ct);
                await rg1.WriteAsync(priceField, new ReadOnlyMemory<decimal?>([0.00m, 24.50m]), cancellationToken: ct);
                await rg1.WriteAsync(oaField, new ReadOnlyMemory<bool?>([true, false]), cancellationToken: ct);
            }

            // Row group 2 (includes a row with null title that must be skipped)
            using (var rg2 = writer.CreateRowGroup())
            {
                await rg2.WriteAsync(idField, new ReadOnlyMemory<long>([103L, 104L]), cancellationToken: ct);
                await rg2.WriteAsync(titleField, [null, "A Mathematical Theory of Communication"]);
                await rg2.WriteAsync(authorsField, ["Missing Title", "Claude E. Shannon"]);
                await rg2.WriteAsync(yearField, new ReadOnlyMemory<int?>([2020, 1948]), cancellationToken: ct);
                await rg2.WriteAsync(
                    publishedField,
                    new ReadOnlyMemory<DateTime?>([null, new DateTime(1948, 7, 1, 0, 0, 0, DateTimeKind.Utc)]),
                    cancellationToken: ct);
                await rg2.WriteAsync(doiField, [null, "doi:10.1002/J.1538-7305.1948.TB01338.X"]);
                await rg2.WriteAsync(isbnField, new string?[] { null, null });
                await rg2.WriteAsync(ratingField, new ReadOnlyMemory<double?>([null, 5.0]), cancellationToken: ct);
                await rg2.WriteAsync(priceField, new ReadOnlyMemory<decimal?>([null, null]), cancellationToken: ct);
                await rg2.WriteAsync(oaField, new ReadOnlyMemory<bool?>([null, true]), cancellationToken: ct);
            }
        }

        var expectedSha = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(parquetPath, ct)));

        var result = await _importer.ImportAsync(
            new CatalogImportRequest
            {
                LibraryDirectory = _libraryDir,
                CatalogName = $"parquet-{compression.ToString().ToLowerInvariant()}",
                SourceFilePath = parquetPath,
                KeepExtra = true
            },
            cancellationToken: ct);

        Assert.Equal(GenericCatalogImporter.ProviderName, result.Catalog.Provider);
        Assert.Equal(expectedSha, result.Catalog.SourceSha256);
        Assert.Equal(4, result.RowsRead);
        Assert.Equal(3, result.WorksImported);
        Assert.Equal(1, result.RowsSkipped);

        var works = ReadAllWorks(result.Catalog.DatabasePath);
        Assert.Equal(3, works.Count);

        Assert.Equal("101", works[0].ExternalId);
        Assert.Equal("On Formally Undecidable Propositions", works[0].Title);
        Assert.Equal("Kurt Gödel", works[0].Authors);
        Assert.Equal(1931, works[0].Year);
        Assert.Equal("10.1007/bf01700692", works[0].Doi);
        Assert.NotNull(works[0].MetadataJson);
        using (var meta0 = JsonDocument.Parse(works[0].MetadataJson!))
        {
            Assert.Equal(4.95, meta0.RootElement.GetProperty("rating").GetDouble(), precision: 2);
            Assert.Equal(0.00m, meta0.RootElement.GetProperty("price").GetDecimal());
            Assert.True(meta0.RootElement.GetProperty("open_access").GetBoolean());
            Assert.Contains("1931-01-01", meta0.RootElement.GetProperty("published_at").GetString(), StringComparison.Ordinal);
        }

        Assert.Equal("102", works[1].ExternalId);
        Assert.Equal("Gödel, Escher, Bach", works[1].Title);
        Assert.Equal("9780465026562", works[1].Isbn);
        Assert.NotNull(works[1].MetadataJson);
        using (var meta1 = JsonDocument.Parse(works[1].MetadataJson!))
        {
            Assert.Equal(24.50m, meta1.RootElement.GetProperty("price").GetDecimal());
            Assert.False(meta1.RootElement.GetProperty("open_access").GetBoolean());
            Assert.False(meta1.RootElement.TryGetProperty("rating", out _));
        }

        Assert.Equal("104", works[2].ExternalId);
        Assert.Equal("A Mathematical Theory of Communication", works[2].Title);
        Assert.Equal("Claude E. Shannon", works[2].Authors);
        Assert.Equal(1948, works[2].Year);
        Assert.Equal("10.1002/j.1538-7305.1948.tb01338.x", works[2].Doi);

        // Verify FTS5 diacritic-folded query + BM25 ordering directly against built SQLite Catalog.
        var matches = QueryFtsTitles(result.Catalog.DatabasePath, "\"godel\"");
        Assert.Equal(["Gödel, Escher, Bach", "On Formally Undecidable Propositions"], matches);
    }

    [Fact]
    public async Task ImportAsync_ParquetWithListsAndDateOnly_JoinsListsAndPreservesExtraArray()
    {
        var ct = TestContext.Current.CancellationToken;
        var parquetPath = Path.Combine(_fixturesDir, "lists-and-dates.parquet");

        var titleField = new DataField<string>("title");
        var authorsItemField = new DataField<string>("element", nullable: true);
        var authorsListField = new ListField("authors", authorsItemField);
        var dateField = new DataField<DateOnly?>("date");
        var scoresItemField = new DataField<int?>("element");
        var scoresListField = new ListField("scores", scoresItemField);

        var schema = new ParquetSchema(titleField, authorsListField, dateField, scoresListField);

        await using (var fs = File.Create(parquetPath))
        await using (var writer = await ParquetWriter.CreateAsync(schema, fs, cancellationToken: ct))
        using (var rg = writer.CreateRowGroup())
        {
            await rg.WriteAsync(titleField, ["Multi Author Paper", "Single Author Paper", "Empty Authors Paper"]);

            // Row 0: ["Alice Smith", null, "Bob Jones"] (rep: 0, 1, 1)
            // Row 1: ["Carol Lee"] (rep: 0)
            // Row 2: [null] (rep: 0)
            await rg.WriteAsync(
                authorsItemField,
                ["Alice Smith", null, "Bob Jones", "Carol Lee", null],
                new ReadOnlyMemory<int>([0, 1, 1, 0, 0]));

            await rg.WriteAsync(
                dateField,
                new ReadOnlyMemory<DateOnly?>([new DateOnly(2023, 5, 14), new DateOnly(2021, 11, 2), null]),
                cancellationToken: ct);

            // Row 0: [10, 20], Row 1: [30], Row 2: [40]
            await rg.WriteAsync(
                scoresItemField,
                new ReadOnlyMemory<int?>([10, 20, 30, 40]),
                new ReadOnlyMemory<int>([0, 1, 0, 0]),
                cancellationToken: ct);
        }

        var result = await _importer.ImportAsync(
            new CatalogImportRequest
            {
                LibraryDirectory = _libraryDir,
                CatalogName = "list-dates",
                SourceFilePath = parquetPath,
                KeepExtra = true
            },
            cancellationToken: ct);

        Assert.Equal(3, result.WorksImported);
        var works = ReadAllWorks(result.Catalog.DatabasePath);
        Assert.Equal(3, works.Count);

        Assert.Equal("Alice Smith; Bob Jones", works[0].Authors);
        Assert.Equal(2023, works[0].Year);
        Assert.NotNull(works[0].MetadataJson);
        using (var meta = JsonDocument.Parse(works[0].MetadataJson!))
        {
            var scores = meta.RootElement.GetProperty("scores").EnumerateArray().Select(static e => e.GetInt32()).ToArray();
            Assert.Equal([10, 20], scores);
        }

        Assert.Equal("Carol Lee", works[1].Authors);
        Assert.Equal(2021, works[1].Year);

        Assert.Null(works[2].Authors);
        Assert.Null(works[2].Year);
    }

    [Fact]
    public async Task ImportAsync_ParquetWithColumnOverrides_AppliesExplicitMappingAndKeepExtra()
    {
        var ct = TestContext.Current.CancellationToken;
        var parquetPath = Path.Combine(_fixturesDir, "custom-schema.parquet");

        var headingField = new DataField<string>("doc_heading");
        var bylineField = new DataField<string>("byline", nullable: true);
        var pubDateField = new DataField<DateTime>("published_on");
        var refDoiField = new DataField<string>("paper_doi", nullable: true);
        var noteField = new DataField<string>("curator_note", nullable: true);

        var schema = new ParquetSchema(headingField, bylineField, pubDateField, refDoiField, noteField);

        await using (var fs = File.Create(parquetPath))
        await using (var writer = await ParquetWriter.CreateAsync(schema, fs, cancellationToken: ct))
        using (var rg = writer.CreateRowGroup())
        {
            await rg.WriteAsync(headingField, ["Computing Machinery and Intelligence"]);
            await rg.WriteAsync(bylineField, ["Alan M. Turing"]);
            await rg.WriteAsync(
                pubDateField,
                new ReadOnlyMemory<DateTime>([new DateTime(1950, 10, 1, 0, 0, 0, DateTimeKind.Utc)]),
                cancellationToken: ct);
            await rg.WriteAsync(refDoiField, ["https://doi.org/10.1093/mind/LIX.236.433"]);
            await rg.WriteAsync(noteField, ["Foundational AI paper"]);
        }

        var result = await _importer.ImportAsync(
            new CatalogImportRequest
            {
                LibraryDirectory = _libraryDir,
                CatalogName = "override-parquet",
                SourceFilePath = parquetPath,
                ColumnOverrides = new ColumnMappingOverrides
                {
                    Title = "doc_heading",
                    Authors = "byline",
                    Year = "published_on",
                    Doi = "paper_doi"
                },
                KeepExtra = true
            },
            cancellationToken: ct);

        Assert.Equal(1, result.WorksImported);
        var work = Assert.Single(ReadAllWorks(result.Catalog.DatabasePath));
        Assert.Equal("Computing Machinery and Intelligence", work.Title);
        Assert.Equal("Alan M. Turing", work.Authors);
        Assert.Equal(1950, work.Year);
        Assert.Equal("10.1093/mind/lix.236.433", work.Doi);
        Assert.NotNull(work.MetadataJson);
        using var meta = JsonDocument.Parse(work.MetadataJson!);
        Assert.Equal("Foundational AI paper", meta.RootElement.GetProperty("curator_note").GetString());
        Assert.False(meta.RootElement.TryGetProperty("doc_heading", out _));
    }

    [Fact]
    public async Task ImportAsync_MalformedParquetFile_ThrowsVellumIntegrityExceptionWithoutLeavingCatalog()
    {
        var ct = TestContext.Current.CancellationToken;
        var badPath = Path.Combine(_fixturesDir, "corrupt.parquet");
        await File.WriteAllBytesAsync(badPath, "NOT_A_PARQUET_FILE"u8.ToArray(), ct);

        await Assert.ThrowsAsync<VellumIntegrityException>(
            () => _importer.ImportAsync(
                new CatalogImportRequest
                {
                    LibraryDirectory = _libraryDir,
                    CatalogName = "corrupt-cat",
                    SourceFilePath = badPath
                },
                cancellationToken: ct));

        Assert.False(File.Exists(CatalogPaths.GetCatalogDatabasePath(_libraryDir, "corrupt-cat")));
    }

    [Fact]
    public async Task ReadRecordsAsync_NonSeekableStream_ReadsParquetRecordsCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        using var buffer = new MemoryStream();
        var titleField = new DataField<string>("title");
        var schema = new ParquetSchema(titleField);

        await using (var writer = await ParquetWriter.CreateAsync(schema, buffer, cancellationToken: ct))
        using (var rg = writer.CreateRowGroup())
        {
            await rg.WriteAsync(titleField, ["Buffered Work"]);
        }

        var reader = new ParquetCatalogRecordReader();
        using var nonSeekable = new NonSeekableReadStream(buffer.ToArray());

        var rows = new List<IReadOnlyList<CatalogField>>();
        await foreach (var row in reader.ReadRecordsAsync(nonSeekable, "stream.parquet", ct))
        {
            rows.Add(row);
        }

        var onlyRow = Assert.Single(rows);
        Assert.Equal("title", onlyRow[0].Name);
        Assert.Equal("Buffered Work", onlyRow[0].StringValue);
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

    private sealed class NonSeekableReadStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data, writable: false);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
