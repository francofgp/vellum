using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Vellum.Core.Abstractions;
using Vellum.Core.Catalogs;

namespace Vellum.Core.Tests.Catalogs;

public sealed class CatalogEngineTests : IDisposable
{
    private readonly string _libraryDir;
    private readonly FileCatalogLock _lockManager = new();
    private readonly CatalogBuilder _builder;
    private readonly CatalogRepository _repository;

    public CatalogEngineTests()
    {
        _libraryDir = Path.Combine(Path.GetTempPath(), "vellum-catalog-engine-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_libraryDir);
        _builder = new CatalogBuilder(_lockManager);
        _repository = new CatalogRepository(_lockManager);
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
    public async Task BuildAsync_CreatesUnifiedSchemaPartialIndexesAndDiacriticFoldingFts5()
    {
        var ct = TestContext.Current.CancellationToken;
        WorkRecord[] works =
        [
            new()
            {
                ExternalId = "work-1",
                Title = "Crónica de José Arcadio",
                Authors = "Gabriel García Márquez",
                Year = 1967,
                Language = "es",
                Format = "epub",
                Doi = "10.1000/jose-1",
                Isbn = "9780060883287",
                ContentHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                MetadataJson = "{\"edition\":1}"
            },
            new()
            {
                ExternalId = "work-2",
                Title = "Collected Essays on Logic",
                Authors = "José Ortega y Gasset",
                Year = 1930,
                Language = "es",
                Format = "pdf"
            },
            new()
            {
                ExternalId = "work-3",
                Title = "A Mathematical Theory of Communication",
                Authors = "Claude E. Shannon",
                Year = 1948,
                Language = "en",
                Format = "pdf",
                Doi = "10.1002/j.1538-7305.1948.tb01338.x"
            }
        ];

        var result = await _builder.BuildAsync(
            new CatalogBuildOptions
            {
                LibraryDirectory = _libraryDir,
                CatalogName = "literature",
                Provider = "test-provider",
                SourceSha256 = "0123456789abcdef"
            },
            works,
            cancellationToken: ct);

        Assert.Equal("literature", result.Catalog.Name);
        Assert.Equal("test-provider", result.Catalog.Provider);
        Assert.Equal(CatalogSchema.CurrentSchemaVersion, result.Catalog.SchemaVersion);
        Assert.Equal(3, result.WorksImported);
        Assert.Equal(0, result.RowsSkipped);
        Assert.Equal(3, result.Catalog.WorkCount);
        Assert.Equal("0123456789abcdef", result.Catalog.SourceSha256);
        Assert.True(result.Catalog.SizeBytes > 0);
        Assert.True(File.Exists(result.Catalog.DatabasePath));
        Assert.False(File.Exists(CatalogPaths.GetCatalogTempDatabasePath(_libraryDir, "literature")));

        using var conn = OpenReadOnly(result.Catalog.DatabasePath);

        // Verify journal mode is WAL.
        using (var pragmaCmd = conn.CreateCommand())
        {
            pragmaCmd.CommandText = "PRAGMA journal_mode;";
            var mode = pragmaCmd.ExecuteScalar() as string;
            Assert.Equal("wal", mode, ignoreCase: true);
        }

        // Verify tables and partial indexes in sqlite_master.
        var objects = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var masterCmd = conn.CreateCommand())
        {
            masterCmd.CommandText = "SELECT name, COALESCE(sql, '') FROM sqlite_master WHERE type IN ('table', 'index');";
            using var reader = masterCmd.ExecuteReader();
            while (reader.Read())
            {
                objects[reader.GetString(0)] = reader.GetString(1);
            }
        }

        Assert.True(objects.ContainsKey("catalog_meta"));
        Assert.True(objects.ContainsKey("works"));
        Assert.True(objects.ContainsKey("works_fts"));
        Assert.Contains("remove_diacritics 2", objects["works_fts"], StringComparison.Ordinal);

        Assert.Contains("WHERE doi IS NOT NULL", objects["idx_works_doi"], StringComparison.Ordinal);
        Assert.Contains("WHERE isbn IS NOT NULL", objects["idx_works_isbn"], StringComparison.Ordinal);
        Assert.Contains("WHERE content_hash IS NOT NULL", objects["idx_works_content_hash"], StringComparison.Ordinal);
        Assert.Contains("WHERE external_id IS NOT NULL", objects["idx_works_external_id"], StringComparison.Ordinal);

        // Verify FTS5 diacritic-insensitive search: "jose" matches "José" in both title and author,
        // and title hit (weight 2.0) ranks ahead of author hit (weight 1.0).
        var matchedIds = new List<string>();
        using (var searchCmd = conn.CreateCommand())
        {
            searchCmd.CommandText =
                """
                SELECT w.external_id, bm25(works_fts, 2.0, 1.0) AS rank
                FROM works_fts
                JOIN works w ON w.id = works_fts.rowid
                WHERE works_fts MATCH '"jose"'
                ORDER BY rank ASC;
                """;
            using var reader = searchCmd.ExecuteReader();
            while (reader.Read())
            {
                matchedIds.Add(reader.GetString(0));
            }
        }

        Assert.Equal(["work-1", "work-2"], matchedIds);

        // Verify partial B-tree index lookup by DOI.
        using (var doiCmd = conn.CreateCommand())
        {
            doiCmd.CommandText = "SELECT title FROM works WHERE doi = $doi;";
            doiCmd.Parameters.AddWithValue("$doi", "10.1000/jose-1");
            Assert.Equal("Crónica de José Arcadio", doiCmd.ExecuteScalar() as string);
        }
    }

    [Fact]
    public async Task BuildAsync_StreamsMultipleBatchesAndSkipsMissingTitles()
    {
        var ct = TestContext.Current.CancellationToken;
        var progressMessages = new List<string>();
        var works = Enumerable.Range(1, 10)
            .Select(i => new WorkRecord
            {
                ExternalId = $"w-{i}",
                Title = i == 5 ? "   " : $"Work Number {i}",
                Year = 2000 + i
            })
            .ToList();

        var result = await _builder.BuildAsync(
            new CatalogBuildOptions
            {
                LibraryDirectory = _libraryDir,
                CatalogName = "batched",
                Provider = "batch-test",
                BatchSize = 3
            },
            works,
            reportProgress: progressMessages.Add,
            cancellationToken: ct);

        Assert.Equal(9, result.WorksImported);
        Assert.Equal(1, result.RowsSkipped);
        Assert.Equal(9, result.Catalog.WorkCount);
        Assert.Contains(progressMessages, static m => m.Contains("Committed 3 Works", StringComparison.Ordinal));
        Assert.Contains(progressMessages, static m => m.Contains("Committed 6 Works", StringComparison.Ordinal));
        Assert.Contains(progressMessages, static m => m.Contains("Committed 9 Works", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AcquireExclusive_WhenCatalogAlreadyLocked_ThrowsOperationalExceptionAndAllowsOtherCatalogs()
    {
        var ct = TestContext.Current.CancellationToken;

        // Build an initial catalog so we can test both rebuild and remove contention.
        await _builder.BuildAsync(
            new CatalogBuildOptions
            {
                LibraryDirectory = _libraryDir,
                CatalogName = "locked-cat",
                Provider = "seed"
            },
            [new WorkRecord { Title = "Initial Work" }],
            cancellationToken: ct);

        using var activeLock = _lockManager.AcquireExclusive(_libraryDir, "locked-cat");

        // Second exclusive lock on same Catalog fails.
        var lockEx = Assert.Throws<VellumOperationalException>(
            () => _lockManager.AcquireExclusive(_libraryDir, "locked-cat"));
        Assert.Contains("locked-cat", lockEx.Message, StringComparison.Ordinal);

        // Concurrent build of same Catalog fails with VellumOperationalException.
        var buildEx = await Assert.ThrowsAsync<VellumOperationalException>(
            () => _builder.BuildAsync(
                new CatalogBuildOptions
                {
                    LibraryDirectory = _libraryDir,
                    CatalogName = "locked-cat",
                    Provider = "concurrent"
                },
                [new WorkRecord { Title = "Should Not Write" }],
                cancellationToken: ct));
        Assert.Contains("locked-cat", buildEx.Message, StringComparison.Ordinal);

        // Concurrent remove of same Catalog fails with VellumOperationalException.
        var removeEx = Assert.Throws<VellumOperationalException>(
            () => _repository.RemoveCatalog(_libraryDir, "locked-cat"));
        Assert.Contains("locked-cat", removeEx.Message, StringComparison.Ordinal);

        // A different Catalog in the same Library Directory is NOT blocked.
        var otherResult = await _builder.BuildAsync(
            new CatalogBuildOptions
            {
                LibraryDirectory = _libraryDir,
                CatalogName = "other-cat",
                Provider = "seed"
            },
            [new WorkRecord { Title = "Independent Catalog Work" }],
            cancellationToken: ct);
        Assert.Equal(1, otherResult.WorksImported);
    }

    [Fact]
    public async Task BuildAsync_WhenStreamFailsMidBuild_PreservesExistingLiveCatalogAndCleansTempFiles()
    {
        var ct = TestContext.Current.CancellationToken;

        // Build v1 live Catalog.
        var v1 = await _builder.BuildAsync(
            new CatalogBuildOptions
            {
                LibraryDirectory = _libraryDir,
                CatalogName = "resilient",
                Provider = "v1-provider",
                BatchSize = 1
            },
            [
                new WorkRecord { ExternalId = "v1-a", Title = "Original Work Alpha" },
                new WorkRecord { ExternalId = "v1-b", Title = "Original Work Beta" }
            ],
            cancellationToken: ct);

        Assert.Equal(2, v1.WorksImported);

        // Attempt v2 rebuild that fails after committing first batch.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _builder.BuildAsync(
                new CatalogBuildOptions
                {
                    LibraryDirectory = _libraryDir,
                    CatalogName = "resilient",
                    Provider = "v2-provider",
                    BatchSize = 1
                },
                FailingWorkStreamAsync(ct),
                cancellationToken: ct));

        // Existing live Catalog must be completely intact.
        var live = _repository.GetCatalog(_libraryDir, "resilient");
        Assert.NotNull(live);
        Assert.Equal("v1-provider", live.Provider);
        Assert.Equal(2, live.WorkCount);

        using (var conn = OpenReadOnly(live.DatabasePath))
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT title FROM works ORDER BY id ASC;";
            using var reader = cmd.ExecuteReader();
            var titles = new List<string>();
            while (reader.Read())
            {
                titles.Add(reader.GetString(0));
            }

            Assert.Equal(["Original Work Alpha", "Original Work Beta"], titles);
        }

        // No leftover .tmp files in catalogs directory.
        var catalogsDir = CatalogPaths.GetCatalogsDirectory(_libraryDir);
        Assert.Empty(Directory.GetFiles(catalogsDir, "*.tmp*"));
    }

    [Fact]
    public async Task BuildAsync_WhenCancelledMidBuild_PreservesExistingLiveCatalogAndCleansTempFiles()
    {
        var ct = TestContext.Current.CancellationToken;

        await _builder.BuildAsync(
            new CatalogBuildOptions
            {
                LibraryDirectory = _libraryDir,
                CatalogName = "cancellable",
                Provider = "v1-provider"
            },
            [new WorkRecord { Title = "Intact Before Cancel" }],
            cancellationToken: ct);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _builder.BuildAsync(
                new CatalogBuildOptions
                {
                    LibraryDirectory = _libraryDir,
                    CatalogName = "cancellable",
                    Provider = "v2-provider",
                    BatchSize = 1
                },
                CancellingWorkStreamAsync(cts),
                cancellationToken: cts.Token));

        var live = _repository.GetCatalog(_libraryDir, "cancellable");
        Assert.NotNull(live);
        Assert.Equal("v1-provider", live.Provider);
        Assert.Equal(1, live.WorkCount);

        var catalogsDir = CatalogPaths.GetCatalogsDirectory(_libraryDir);
        Assert.Empty(Directory.GetFiles(catalogsDir, "*.tmp*"));
    }

    [Fact]
    public async Task CatalogRepository_ListGetAndRemove_WorkCleanlyWithNoDanglingFileHandles()
    {
        var ct = TestContext.Current.CancellationToken;

        Assert.Empty(_repository.ListCatalogs(_libraryDir));
        Assert.Null(_repository.GetCatalog(_libraryDir, "nonexistent"));

        await _builder.BuildAsync(
            new CatalogBuildOptions { LibraryDirectory = _libraryDir, CatalogName = "zeta", Provider = "import" },
            [new WorkRecord { Title = "Zeta Work" }],
            cancellationToken: ct);

        await _builder.BuildAsync(
            new CatalogBuildOptions { LibraryDirectory = _libraryDir, CatalogName = "alpha", Provider = "import" },
            [new WorkRecord { Title = "Alpha Work 1" }, new WorkRecord { Title = "Alpha Work 2" }],
            cancellationToken: ct);

        var list = _repository.ListCatalogs(_libraryDir);
        Assert.Equal(["alpha", "zeta"], list.Select(static c => c.Name).ToArray());
        Assert.Equal(2, list[0].WorkCount);
        Assert.Equal(1, list[1].WorkCount);

        // Read single catalog, then immediately remove it (verifies Pooling=False releases handle on Windows).
        var alpha = _repository.GetCatalog(_libraryDir, "alpha");
        Assert.NotNull(alpha);

        var removed = _repository.RemoveCatalog(_libraryDir, "alpha");
        Assert.True(removed.Removed);
        Assert.Equal("alpha", removed.Name);
        Assert.False(File.Exists(alpha.DatabasePath));

        var remaining = _repository.ListCatalogs(_libraryDir);
        Assert.Single(remaining);
        Assert.Equal("zeta", remaining[0].Name);

        // Removing again throws VellumOperationalException.
        var missingEx = Assert.Throws<VellumOperationalException>(() => _repository.RemoveCatalog(_libraryDir, "alpha"));
        Assert.Equal(CliExitCodes.OperationalError, missingEx.ExitCode);
    }

    private static SqliteConnection OpenReadOnly(string dbPath)
    {
        SqliteInitializer.EnsureInitialized();
        var conn = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
        conn.Open();
        return conn;
    }

    private static async IAsyncEnumerable<WorkRecord> FailingWorkStreamAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        yield return new WorkRecord { ExternalId = "v2-a", Title = "Partial Replacement" };
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        throw new InvalidOperationException("Simulated mid-stream failure.");
    }

    private static async IAsyncEnumerable<WorkRecord> CancellingWorkStreamAsync(
        CancellationTokenSource cts)
    {
        yield return new WorkRecord { ExternalId = "v2-a", Title = "Before Cancel" };
        await cts.CancelAsync();
        cts.Token.ThrowIfCancellationRequested();
        yield return new WorkRecord { ExternalId = "v2-b", Title = "Never Reached" };
    }
}
