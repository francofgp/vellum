using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Vellum.Core.Abstractions;

namespace Vellum.Core.Catalogs;

public sealed class CatalogBuilder
{
    public const int DefaultBatchSize = 25_000;

    private readonly ICatalogLockManager _lockManager;
    private readonly TimeProvider _timeProvider;

    public CatalogBuilder(
        ICatalogLockManager lockManager,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(lockManager);
        _lockManager = lockManager;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public Task<CatalogBuildResult> BuildAsync(
        CatalogBuildOptions options,
        IEnumerable<WorkRecord> works,
        Action<string>? reportProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(works);
        return BuildAsync(options, ToAsyncEnumerable(works, cancellationToken), reportProgress, cancellationToken);
    }

    public async Task<CatalogBuildResult> BuildAsync(
        CatalogBuildOptions options,
        IAsyncEnumerable<WorkRecord> works,
        Action<string>? reportProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(works);

        if (string.IsNullOrWhiteSpace(options.LibraryDirectory))
        {
            throw new VellumUsageException("Library Directory must not be empty.");
        }

        var catalogName = CatalogNameValidator.Validate(options.CatalogName);

        if (string.IsNullOrWhiteSpace(options.Provider))
        {
            throw new VellumUsageException("Catalog Provider name must not be empty.");
        }

        if (options.BatchSize <= 0)
        {
            throw new VellumUsageException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Batch size must be positive (got {0}).",
                    options.BatchSize));
        }

        SqliteInitializer.EnsureInitialized();

        using var catalogLock = _lockManager.AcquireExclusive(options.LibraryDirectory, catalogName);

        var catalogsDir = CatalogPaths.GetCatalogsDirectory(options.LibraryDirectory);
        var finalPath = CatalogPaths.GetCatalogDatabasePath(options.LibraryDirectory, catalogName);
        var tempPath = CatalogPaths.GetCatalogTempDatabasePath(options.LibraryDirectory, catalogName);

        try
        {
            Directory.CreateDirectory(catalogsDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new VellumOperationalException(
                $"Failed to create Catalogs directory '{catalogsDir}': {ex.Message}",
                ex);
        }

        CleanupDatabaseFiles(tempPath);

        try
        {
            var builtAtUtc = _timeProvider.GetUtcNow();
            var (worksImported, rowsSkipped) = await BuildIntoTempFileAsync(
                tempPath,
                options,
                builtAtUtc,
                works,
                reportProgress,
                cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();

            File.Move(tempPath, finalPath, overwrite: true);
            TryDeleteSidecars(finalPath);

            var sizeBytes = new FileInfo(finalPath).Length;
            var sourceSha256 = string.IsNullOrWhiteSpace(options.SourceSha256)
                ? null
                : options.SourceSha256.Trim().ToLowerInvariant();

            var catalogInfo = new CatalogInfo(
                Name: catalogName,
                Provider: options.Provider.Trim(),
                SchemaVersion: CatalogSchema.CurrentSchemaVersion,
                BuiltAtUtc: builtAtUtc,
                WorkCount: worksImported,
                SizeBytes: sizeBytes,
                SourceSha256: sourceSha256,
                DatabasePath: finalPath);

            return new CatalogBuildResult(catalogInfo, worksImported, rowsSkipped);
        }
        catch (OperationCanceledException)
        {
            CleanupDatabaseFiles(tempPath);
            throw;
        }
        catch (VellumException)
        {
            CleanupDatabaseFiles(tempPath);
            throw;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            CleanupDatabaseFiles(tempPath);
            throw new VellumOperationalException(
                $"Failed to build Catalog '{catalogName}': {ex.Message}",
                ex);
        }
        catch
        {
            CleanupDatabaseFiles(tempPath);
            throw;
        }
    }

    private static async Task<(long WorksImported, long RowsSkipped)> BuildIntoTempFileAsync(
        string tempPath,
        CatalogBuildOptions options,
        DateTimeOffset builtAtUtc,
        IAsyncEnumerable<WorkRecord> works,
        Action<string>? reportProgress,
        CancellationToken cancellationToken)
    {
        var connString = new SqliteConnectionStringBuilder
        {
            DataSource = tempPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();

        using var connection = new SqliteConnection(connString);
        try
        {
            connection.Open();

            ExecuteNonQuery(
                connection,
                """
                PRAGMA synchronous = OFF;
                PRAGMA journal_mode = OFF;
                PRAGMA temp_store = MEMORY;
                """);

            ExecuteNonQuery(connection, CatalogSchema.CreateTablesSql);

            long worksImported = 0;
            long rowsSkipped = 0;
            var batchCount = 0;

            using (var insertCmd = connection.CreateCommand())
            {
                insertCmd.CommandText =
                    """
                    INSERT INTO works (
                        external_id, title, authors, year, language, format, doi, isbn, content_hash, metadata_json
                    ) VALUES (
                        $external_id, $title, $authors, $year, $language, $format, $doi, $isbn, $content_hash, $metadata_json
                    );
                    """;

                var pExternalId = insertCmd.Parameters.Add("$external_id", SqliteType.Text);
                var pTitle = insertCmd.Parameters.Add("$title", SqliteType.Text);
                var pAuthors = insertCmd.Parameters.Add("$authors", SqliteType.Text);
                var pYear = insertCmd.Parameters.Add("$year", SqliteType.Integer);
                var pLanguage = insertCmd.Parameters.Add("$language", SqliteType.Text);
                var pFormat = insertCmd.Parameters.Add("$format", SqliteType.Text);
                var pDoi = insertCmd.Parameters.Add("$doi", SqliteType.Text);
                var pIsbn = insertCmd.Parameters.Add("$isbn", SqliteType.Text);
                var pContentHash = insertCmd.Parameters.Add("$content_hash", SqliteType.Text);
                var pMetadataJson = insertCmd.Parameters.Add("$metadata_json", SqliteType.Text);

                SqliteTransaction? transaction = null;
                try
                {
                    await foreach (var work in works.WithCancellation(cancellationToken))
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        if (work is null || string.IsNullOrWhiteSpace(work.Title))
                        {
                            rowsSkipped++;
                            continue;
                        }

                        if (transaction is null)
                        {
                            transaction = connection.BeginTransaction();
                            insertCmd.Transaction = transaction;
                        }

                        pExternalId.Value = ToDbValue(work.ExternalId);
                        pTitle.Value = work.Title.Trim();
                        pAuthors.Value = ToDbValue(work.Authors);
                        pYear.Value = work.Year.HasValue ? work.Year.Value : DBNull.Value;
                        pLanguage.Value = ToDbValue(work.Language);
                        pFormat.Value = ToDbValue(work.Format);
                        pDoi.Value = ToDbValue(work.Doi);
                        pIsbn.Value = ToDbValue(work.Isbn);
                        pContentHash.Value = ToDbValue(work.ContentHash);
                        pMetadataJson.Value = ToDbValue(work.MetadataJson);

                        insertCmd.ExecuteNonQuery();
                        worksImported++;
                        batchCount++;

                        if (batchCount >= options.BatchSize)
                        {
                            transaction.Commit();
                            transaction.Dispose();
                            transaction = null;
                            insertCmd.Transaction = null;
                            batchCount = 0;

                            reportProgress?.Invoke(
                                string.Format(
                                    CultureInfo.InvariantCulture,
                                    "Committed {0} Works...",
                                    worksImported));
                        }
                    }

                    if (transaction is not null)
                    {
                        transaction.Commit();
                        transaction.Dispose();
                        transaction = null;
                        insertCmd.Transaction = null;
                    }
                }
                finally
                {
                    if (transaction is not null)
                    {
                        try
                        {
                            transaction.Rollback();
                        }
                        catch (SqliteException)
                        {
                        }

                        transaction.Dispose();
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            reportProgress?.Invoke("Creating Identifier indexes...");
            ExecuteNonQuery(connection, CatalogSchema.CreateIndexesSql);

            WriteCatalogMeta(connection, options, builtAtUtc, worksImported);

            cancellationToken.ThrowIfCancellationRequested();

            reportProgress?.Invoke("Building FTS5 full-text search tables...");
            ExecuteNonQuery(connection, CatalogSchema.RebuildFtsSql);

            reportProgress?.Invoke("Running FTS5 integrity check...");
            ExecuteNonQuery(connection, CatalogSchema.IntegrityCheckFtsSql);

            ExecuteNonQuery(
                connection,
                """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA wal_checkpoint(TRUNCATE);
                """);

            return (worksImported, rowsSkipped);
        }
        finally
        {
            connection.Close();
            SqliteConnection.ClearPool(connection);
        }
    }

    private static void WriteCatalogMeta(
        SqliteConnection connection,
        CatalogBuildOptions options,
        DateTimeOffset builtAtUtc,
        long worksImported)
    {
        using var transaction = connection.BeginTransaction();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "INSERT INTO catalog_meta (key, value) VALUES ($key, $value);";
        var pKey = cmd.Parameters.Add("$key", SqliteType.Text);
        var pValue = cmd.Parameters.Add("$value", SqliteType.Text);

        void WriteMeta(string key, string value)
        {
            pKey.Value = key;
            pValue.Value = value;
            cmd.ExecuteNonQuery();
        }

        WriteMeta(CatalogSchema.MetaKeySchemaVersion, CatalogSchema.CurrentSchemaVersion);
        WriteMeta(CatalogSchema.MetaKeyProvider, options.Provider.Trim());
        WriteMeta(CatalogSchema.MetaKeyBuiltAt, builtAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        WriteMeta(CatalogSchema.MetaKeyWorkCount, worksImported.ToString(CultureInfo.InvariantCulture));

        if (!string.IsNullOrWhiteSpace(options.SourceSha256))
        {
            WriteMeta(CatalogSchema.MetaKeySourceSha256, options.SourceSha256.Trim().ToLowerInvariant());
        }

        transaction.Commit();
    }

    private static void ExecuteNonQuery(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static object ToDbValue(string? value) =>
        string.IsNullOrWhiteSpace(value) ? DBNull.Value : value;

    private static void CleanupDatabaseFiles(string dbPath)
    {
        TryDeleteFile(dbPath);
        TryDeleteSidecars(dbPath);
    }

    private static void TryDeleteSidecars(string dbPath)
    {
        TryDeleteFile(dbPath + "-wal");
        TryDeleteFile(dbPath + "-shm");
        TryDeleteFile(dbPath + "-journal");
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static async IAsyncEnumerable<WorkRecord> ToAsyncEnumerable(
        IEnumerable<WorkRecord> source,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var work in source)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return work;
        }

        await Task.CompletedTask;
    }
}
