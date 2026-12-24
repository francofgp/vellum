using Microsoft.Data.Sqlite;
using Vellum.Core.Abstractions;
using Vellum.Core.Catalogs;
using Vellum.Core.Federation;

namespace Vellum.Core.Tests.Federation;

public sealed class CatalogSearchServiceTests : IDisposable
{
    private readonly string _libraryDir;
    private readonly FileCatalogLock _lockManager = new();
    private readonly CatalogBuilder _builder;
    private readonly CatalogRepository _repository;
    private readonly CatalogSearchService _searchService;

    public CatalogSearchServiceTests()
    {
        _libraryDir = Path.Combine(Path.GetTempPath(), "vellum-search-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_libraryDir);
        _builder = new CatalogBuilder(_lockManager);
        _repository = new CatalogRepository(_lockManager);
        _searchService = new CatalogSearchService(_repository);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_libraryDir))
            {
                Directory.Delete(_libraryDir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task SearchAsync_Bm25RanksTitleAheadOfAuthorAndMatchesDiacritics()
    {
        var ct = TestContext.Current.CancellationToken;

        await BuildCatalogAsync(
            "literature",
            [
                new WorkRecord
                {
                    ExternalId = "author-hit",
                    Title = "Collected Essays on Metaphysics",
                    Authors = "José Ortega y Gasset",
                    Year = 1930
                },
                new WorkRecord
                {
                    ExternalId = "title-hit",
                    Title = "Crónica de José Arcadio",
                    Authors = "Gabriel García Márquez",
                    Year = 1967
                },
                new WorkRecord
                {
                    ExternalId = "godel-author",
                    Title = "On Formally Undecidable Propositions",
                    Authors = "Kurt Gödel",
                    Year = 1931
                },
                new WorkRecord
                {
                    ExternalId = "godel-title",
                    Title = "Gödel, Escher, Bach: An Eternal Golden Braid",
                    Authors = "Douglas R. Hofstadter",
                    Year = 1979
                }
            ],
            ct);

        var joseResult = await _searchService.SearchAsync(
            _libraryDir,
            new SearchQuery(Query: "jose"),
            ct);

        Assert.Equal(["literature"], joseResult.SearchedCatalogs);
        Assert.Equal(2, joseResult.TotalReturned);
        Assert.Equal("title-hit", joseResult.Hits[0].ExternalId);
        Assert.Equal("author-hit", joseResult.Hits[1].ExternalId);
        Assert.Equal(SearchMatchModes.Fts5, joseResult.Hits[0].MatchMode);
        Assert.True(joseResult.Hits[0].Score > joseResult.Hits[1].Score);
        Assert.True(joseResult.Hits[1].Score > 0.0);

        var godelResult = await _searchService.SearchAsync(
            _libraryDir,
            new SearchQuery(Query: "godel"),
            ct);

        Assert.Equal(2, godelResult.TotalReturned);
        Assert.Equal("godel-title", godelResult.Hits[0].ExternalId);
        Assert.Equal("godel-author", godelResult.Hits[1].ExternalId);
        Assert.True(godelResult.Hits[0].Score > godelResult.Hits[1].Score);
    }

    [Fact]
    public async Task SearchAsync_AuthorTitleAndPrefixFilters_NarrowResultsAccurately()
    {
        var ct = TestContext.Current.CancellationToken;

        await BuildCatalogAsync(
            "cs",
            [
                new WorkRecord
                {
                    ExternalId = "taocp-1",
                    Title = "The Art of Computer Programming: Fundamental Algorithms",
                    Authors = "Donald E. Knuth",
                    Year = 1968
                },
                new WorkRecord
                {
                    ExternalId = "taocp-3",
                    Title = "The Art of Computer Programming: Sorting and Searching",
                    Authors = "Donald E. Knuth",
                    Year = 1973
                },
                new WorkRecord
                {
                    ExternalId = "clrs",
                    Title = "Introduction to Algorithms",
                    Authors = "Thomas H. Cormen; Charles E. Leiserson",
                    Year = 2009
                }
            ],
            ct);

        // Standalone --author filter
        var authorOnly = await _searchService.SearchAsync(
            _libraryDir,
            new SearchQuery(Author: "knuth"),
            ct);
        Assert.Equal(2, authorOnly.TotalReturned);
        Assert.All(authorOnly.Hits, static h => Assert.Contains("Knuth", h.Authors!, StringComparison.Ordinal));

        // Standalone --title filter with prefix wildcard
        var titleOnly = await _searchService.SearchAsync(
            _libraryDir,
            new SearchQuery(Title: "alg*"),
            ct);
        Assert.Equal(2, titleOnly.TotalReturned);
        Assert.Contains(titleOnly.Hits, static h => h.ExternalId == "taocp-1");
        Assert.Contains(titleOnly.Hits, static h => h.ExternalId == "clrs");

        // Combined positional + --author + --title
        var combined = await _searchService.SearchAsync(
            _libraryDir,
            new SearchQuery(Query: "sort*", Author: "knuth", Title: "programming"),
            ct);
        var single = Assert.Single(combined.Hits);
        Assert.Equal("taocp-3", single.ExternalId);
    }

    [Fact]
    public async Task SearchAsync_BareCanonicalIdentifiers_TakeDirectBTreeIndexPath()
    {
        var ct = TestContext.Current.CancellationToken;
        const string md5 = "d41d8cd98f00b204e9800998ecf8427e";
        const string sha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

        var buildResult = await BuildCatalogAsync(
            "identifiers",
            [
                new WorkRecord
                {
                    ExternalId = "2301.00001v2",
                    Title = "Quantum Error Correction Survey",
                    Authors = "Alice Researcher",
                    Year = 2023,
                    Doi = "10.1038/s41586-020-2649-2",
                    Isbn = "9780465026562",
                    ContentHash = sha256
                },
                new WorkRecord
                {
                    ExternalId = "math/0101001",
                    Title = "Algebraic Topology Notes",
                    Authors = "Bob Mathematician",
                    Year = 2001,
                    Isbn = "043942089X",
                    ContentHash = md5
                }
            ],
            ct);

        // DOI via URL prefix + mixed case
        var byDoi = await _searchService.SearchAsync(
            _libraryDir,
            new SearchQuery(Query: "https://doi.org/10.1038/S41586-020-2649-2"),
            ct);
        var doiHit = Assert.Single(byDoi.Hits);
        Assert.Equal(SearchMatchModes.Identifier, doiHit.MatchMode);
        Assert.Equal("2301.00001v2", doiHit.ExternalId);

        // ISBN-13 with hyphens
        var byIsbn13 = await _searchService.SearchAsync(
            _libraryDir,
            new SearchQuery(Query: "978-0-465-02656-2"),
            ct);
        var isbn13Hit = Assert.Single(byIsbn13.Hits);
        Assert.Equal(SearchMatchModes.Identifier, isbn13Hit.MatchMode);
        Assert.Equal("2301.00001v2", isbn13Hit.ExternalId);

        // ISBN-10 with lowercase 'x' check digit
        var byIsbn10 = await _searchService.SearchAsync(
            _libraryDir,
            new SearchQuery(Query: "0-439-42089-x"),
            ct);
        var isbn10Hit = Assert.Single(byIsbn10.Hits);
        Assert.Equal(SearchMatchModes.Identifier, isbn10Hit.MatchMode);
        Assert.Equal("math/0101001", isbn10Hit.ExternalId);

        // Content hash (SHA-256 & MD5, uppercase input)
        var bySha256 = await _searchService.SearchAsync(
            _libraryDir,
            new SearchQuery(Query: sha256.ToUpperInvariant()),
            ct);
        var shaHit = Assert.Single(bySha256.Hits);
        Assert.Equal(SearchMatchModes.Identifier, shaHit.MatchMode);
        Assert.Equal("2301.00001v2", shaHit.ExternalId);

        var byMd5 = await _searchService.SearchAsync(
            _libraryDir,
            new SearchQuery(Query: md5),
            ct);
        var md5Hit = Assert.Single(byMd5.Hits);
        Assert.Equal(SearchMatchModes.Identifier, md5Hit.MatchMode);
        Assert.Equal("math/0101001", md5Hit.ExternalId);

        // arXiv external ID (prefixed & legacy)
        var byArxiv = await _searchService.SearchAsync(
            _libraryDir,
            new SearchQuery(Query: "arXiv:2301.00001v2"),
            ct);
        var arxivHit = Assert.Single(byArxiv.Hits);
        Assert.Equal(SearchMatchModes.Identifier, arxivHit.MatchMode);
        Assert.Equal("2301.00001v2", arxivHit.ExternalId);

        var byLegacyArxiv = await _searchService.SearchAsync(
            _libraryDir,
            new SearchQuery(Query: "math/0101001"),
            ct);
        var legacyHit = Assert.Single(byLegacyArxiv.Hits);
        Assert.Equal(SearchMatchModes.Identifier, legacyHit.MatchMode);
        Assert.Equal("math/0101001", legacyHit.ExternalId);

        // Non-existent canonical Identifier stays on B-Tree path and returns 0 hits (no FTS5 fallback).
        var missingDoi = await _searchService.SearchAsync(
            _libraryDir,
            new SearchQuery(Query: "10.9999/does-not-exist"),
            ct);
        Assert.Empty(missingDoi.Hits);

        // Verify SQLite query planner uses the partial B-Tree indexes directly.
        VerifyQueryPlanUsesIndex(
            buildResult.Catalog.DatabasePath,
            "SELECT id FROM works WHERE doi IS NOT NULL AND doi = '10.1038/s41586-020-2649-2'",
            "idx_works_doi");
        VerifyQueryPlanUsesIndex(
            buildResult.Catalog.DatabasePath,
            "SELECT id FROM works WHERE isbn IS NOT NULL AND isbn = '9780465026562'",
            "idx_works_isbn");
        VerifyQueryPlanUsesIndex(
            buildResult.Catalog.DatabasePath,
            $"SELECT id FROM works WHERE content_hash IS NOT NULL AND content_hash = '{md5}'",
            "idx_works_content_hash");
        VerifyQueryPlanUsesIndex(
            buildResult.Catalog.DatabasePath,
            "SELECT id FROM works WHERE external_id IS NOT NULL AND external_id = '2301.00001v2'",
            "idx_works_external_id");
    }

    [Fact]
    public async Task SearchAsync_FederatedAcrossMultipleCatalogs_DeduplicatesByStrictPriorityAndPaginates()
    {
        var ct = TestContext.Current.CancellationToken;
        const string sharedHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

        // Catalog A: high-relevance title hits + shared identifiers
        await BuildCatalogAsync(
            "cat-a",
            [
                // 1. Shared content_hash (title match -> higher score)
                new WorkRecord
                {
                    ExternalId = "a-hash",
                    Title = "Quantum Cryptography Handbook",
                    Authors = "Alice",
                    Year = 2022,
                    ContentHash = sharedHash,
                    Doi = "10.1000/hash-winner"
                },
                // 2. Shared DOI (one catalog has hash+doi, other has only doi)
                new WorkRecord
                {
                    ExternalId = "a-doi",
                    Title = "Quantum Field Theory",
                    Authors = "Bob",
                    Year = 2020,
                    ContentHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                    Doi = "10.1000/shared-doi"
                },
                // 3. Shared ISBN (no hash, no doi)
                new WorkRecord
                {
                    ExternalId = "a-isbn",
                    Title = "Quantum Computation and Quantum Information",
                    Authors = "Nielsen; Chuang",
                    Year = 2010,
                    Isbn = "9780465026562"
                },
                // 4. Same external_id across different catalogs (no hash/doi/isbn) -> must NOT collide!
                new WorkRecord
                {
                    ExternalId = "local-1",
                    Title = "Quantum Notes Volume A",
                    Authors = "Carol",
                    Year = 2019
                },
                // 5. Duplicate (catalog, external_id) within SAME catalog -> MUST deduplicate!
                new WorkRecord
                {
                    ExternalId = "local-1",
                    Title = "Notes",
                    Authors = "Quantum Carol",
                    Year = 2018
                }
            ],
            ct);

        // Catalog B: duplicates overlapping by content_hash, doi, isbn, plus distinct same-external-id Work
        await BuildCatalogAsync(
            "cat-b",
            [
                // Duplicate by content_hash (lower score: author-only match)
                new WorkRecord
                {
                    ExternalId = "b-hash-dup",
                    Title = "Cryptography Handbook",
                    Authors = "Quantum Alice",
                    Year = 2022,
                    ContentHash = sharedHash.ToUpperInvariant(),
                    Doi = "10.1000/different-doi"
                },
                // Duplicate by DOI (lower score: author-only match, no content_hash)
                new WorkRecord
                {
                    ExternalId = "b-doi-dup",
                    Title = "Field Theory",
                    Authors = "Quantum Bob",
                    Year = 2020,
                    Doi = "https://doi.org/10.1000/SHARED-DOI"
                },
                // Duplicate by ISBN (lower score: author-only match)
                new WorkRecord
                {
                    ExternalId = "b-isbn-dup",
                    Title = "Computation and Information",
                    Authors = "Quantum Nielsen",
                    Year = 2010,
                    Isbn = "978-0-465-02656-2"
                },
                // Distinct Work with same external_id = "local-1" in a DIFFERENT catalog -> kept!
                new WorkRecord
                {
                    ExternalId = "local-1",
                    Title = "Quantum Notes Volume B",
                    Authors = "Dave",
                    Year = 2021
                }
            ],
            ct);

        // Catalog C: one additional unique Work
        await BuildCatalogAsync(
            "cat-c",
            [
                new WorkRecord
                {
                    ExternalId = "c-unique",
                    Title = "Quantum Mechanics Primer",
                    Authors = "Eve",
                    Year = 2024
                }
            ],
            ct);

        var federated = await _searchService.SearchAsync(
            _libraryDir,
            new SearchQuery(Query: "quantum", Catalog: "all", Limit: 20, Offset: 0),
            ct);

        Assert.Equal(["cat-a", "cat-b", "cat-c"], federated.SearchedCatalogs);
        Assert.Equal(6, federated.TotalReturned);

        // All 3 duplicates from cat-b + 1 intra-catalog duplicate from cat-a must be collapsed,
        // keeping the higher-ranked title hits!
        Assert.Contains(federated.Hits, static h => h.Catalog == "cat-a" && h.ExternalId == "a-hash");
        Assert.DoesNotContain(federated.Hits, static h => h.ExternalId == "b-hash-dup");

        Assert.Contains(federated.Hits, static h => h.Catalog == "cat-a" && h.ExternalId == "a-doi");
        Assert.DoesNotContain(federated.Hits, static h => h.ExternalId == "b-doi-dup");

        Assert.Contains(federated.Hits, static h => h.Catalog == "cat-a" && h.ExternalId == "a-isbn");
        Assert.DoesNotContain(federated.Hits, static h => h.ExternalId == "b-isbn-dup");

        // Both cat-a:local-1 and cat-b:local-1 survive (different catalogs), but cat-a's duplicate row is removed.
        Assert.Single(federated.Hits, static h => h.Catalog == "cat-a" && h.ExternalId == "local-1");
        Assert.Single(federated.Hits, static h => h.Catalog == "cat-b" && h.ExternalId == "local-1");
        Assert.Single(federated.Hits, static h => h.Catalog == "cat-c" && h.ExternalId == "c-unique");

        // Scores must be monotonically non-increasing.
        for (var i = 1; i < federated.Hits.Count; i++)
        {
            Assert.True(federated.Hits[i - 1].Score >= federated.Hits[i].Score);
        }

        // Pagination after dedup: offset=2, limit=2 matches slice [2..4] of full federated list.
        var page = await _searchService.SearchAsync(
            _libraryDir,
            new SearchQuery(Query: "quantum", Catalog: "all", Limit: 2, Offset: 2),
            ct);

        Assert.Equal(2, page.TotalReturned);
        Assert.Equal(federated.Hits[2].Title, page.Hits[0].Title);
        Assert.Equal(federated.Hits[3].Title, page.Hits[1].Title);

        // Offset past end returns empty cleanly.
        var pastEnd = await _searchService.SearchAsync(
            _libraryDir,
            new SearchQuery(Query: "quantum", Catalog: "all", Limit: 10, Offset: 50),
            ct);
        Assert.Empty(pastEnd.Hits);
        Assert.Equal(0, pastEnd.TotalReturned);

        // Single-catalog filter searches only cat-c.
        var singleCatalog = await _searchService.SearchAsync(
            _libraryDir,
            new SearchQuery(Query: "quantum", Catalog: "cat-c"),
            ct);
        Assert.Equal(["cat-c"], singleCatalog.SearchedCatalogs);
        var onlyHit = Assert.Single(singleCatalog.Hits);
        Assert.Equal("c-unique", onlyHit.ExternalId);
    }

    [Fact]
    public async Task SearchAsync_EmptyLibraryAndErrorCases_BehaveAsSpecified()
    {
        var ct = TestContext.Current.CancellationToken;

        // Empty Library Directory with --catalog all returns empty cleanly.
        var emptyResult = await _searchService.SearchAsync(
            _libraryDir,
            new SearchQuery(Query: "quantum"),
            ct);
        Assert.Empty(emptyResult.SearchedCatalogs);
        Assert.Empty(emptyResult.Hits);
        Assert.Equal(0, emptyResult.TotalReturned);

        // Unknown specific catalog throws VellumUsageException (exit code 2).
        var unknownCatEx = await Assert.ThrowsAsync<VellumUsageException>(
            () => _searchService.SearchAsync(
                _libraryDir,
                new SearchQuery(Query: "quantum", Catalog: "missing-cat"),
                ct));
        Assert.Equal(CliExitCodes.UsageError, unknownCatEx.ExitCode);
        Assert.Contains("does not exist", unknownCatEx.Message, StringComparison.OrdinalIgnoreCase);

        // Invalid catalog name throws VellumUsageException.
        await Assert.ThrowsAsync<VellumUsageException>(
            () => _searchService.SearchAsync(
                _libraryDir,
                new SearchQuery(Query: "quantum", Catalog: "../escape"),
                ct));

        // Missing query and filters throws VellumUsageException.
        await Assert.ThrowsAsync<VellumUsageException>(
            () => _searchService.SearchAsync(
                _libraryDir,
                new SearchQuery(),
                ct));

        // Invalid limit / offset throw VellumUsageException.
        await Assert.ThrowsAsync<VellumUsageException>(
            () => _searchService.SearchAsync(
                _libraryDir,
                new SearchQuery(Query: "quantum", Limit: 0),
                ct));

        await Assert.ThrowsAsync<VellumUsageException>(
            () => _searchService.SearchAsync(
                _libraryDir,
                new SearchQuery(Query: "quantum", Offset: -1),
                ct));

        // Pure punctuation query returns empty cleanly once a Catalog exists.
        await BuildCatalogAsync("sample", [new WorkRecord { Title = "Sample Work" }], ct);
        var punctResult = await _searchService.SearchAsync(
            _libraryDir,
            new SearchQuery(Query: "+++ --- ***"),
            ct);
        Assert.Equal(["sample"], punctResult.SearchedCatalogs);
        Assert.Empty(punctResult.Hits);
    }

    [Fact]
    public async Task FindWorkByIdentifierAsync_ResolvesCanonicalAndCustomExternalIdentifiers()
    {
        var ct = TestContext.Current.CancellationToken;

        await BuildCatalogAsync(
            "papers",
            [
                new WorkRecord
                {
                    ExternalId = "shannon-1948",
                    Title = "A Mathematical Theory of Communication",
                    Authors = "Claude E. Shannon",
                    Year = 1948,
                    Doi = "10.1002/j.1538-7305.1948.tb01338.x"
                }
            ],
            ct);

        var byDoi = await _searchService.FindWorkByIdentifierAsync(
            _libraryDir,
            "doi:10.1002/J.1538-7305.1948.TB01338.X",
            ct);
        Assert.Single(byDoi);
        Assert.Equal("shannon-1948", byDoi[0].ExternalId);

        var byCustomExternalId = await _searchService.FindWorkByIdentifierAsync(
            _libraryDir,
            "shannon-1948",
            ct);
        Assert.Single(byCustomExternalId);
        Assert.Equal("A Mathematical Theory of Communication", byCustomExternalId[0].Title);

        var missing = await _searchService.FindWorkByIdentifierAsync(
            _libraryDir,
            "does-not-exist",
            ct);
        Assert.Empty(missing);
    }

    [Fact]
    public void MergeAndDeduplicate_RanksIdentifierAboveFts5BreaksTiesDeterministicallyAndPreservesNullExternalIdRows()
    {
        List<SearchHit> input =
        [
            // FTS5 hit with huge score still ranks after exact Identifier hit
            new("cat-b", 1, null, "Beta Title", null, 2020, null, null, null, null, null, null, 99.5, SearchMatchModes.Fts5),
            new("cat-a", 1, null, "Alpha Title", null, 2020, null, null, null, null, null, null, 99.5, SearchMatchModes.Fts5),
            new("cat-a", 2, null, "No Year Title", null, null, null, null, null, null, null, null, 99.5, SearchMatchModes.Fts5),
            new("cat-a", 3, null, "Newer Title", null, 2024, null, null, null, null, null, null, 99.5, SearchMatchModes.Fts5),
            new("cat-c", 9, "ext-id", "Exact Identifier Work", null, 1999, null, null, "10.1000/exact", null, null, null, 1.0, SearchMatchModes.Identifier)
        ];

        var merged = CatalogSearchService.MergeAndDeduplicate(input);

        Assert.Equal(5, merged.Count);
        Assert.Equal("Exact Identifier Work", merged[0].Title);
        Assert.Equal("Newer Title", merged[1].Title);
        Assert.Equal("Alpha Title", merged[2].Title);
        Assert.Equal("Beta Title", merged[3].Title);
        Assert.Equal("No Year Title", merged[4].Title);
    }

    private Task<CatalogBuildResult> BuildCatalogAsync(
        string name,
        IReadOnlyList<WorkRecord> works,
        CancellationToken ct) =>
        _builder.BuildAsync(
            new CatalogBuildOptions
            {
                LibraryDirectory = _libraryDir,
                CatalogName = name,
                Provider = "test"
            },
            works,
            cancellationToken: ct);

    private static void VerifyQueryPlanUsesIndex(string dbPath, string sql, string expectedIndexName)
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
        cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
        var details = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            details.Add(reader.GetString(3));
        }

        Assert.Contains(details, line => line.Contains(expectedIndexName, StringComparison.Ordinal));
    }
}
