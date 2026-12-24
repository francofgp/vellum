using System.Globalization;
using Microsoft.Data.Sqlite;
using Vellum.Core.Abstractions;

namespace Vellum.Core.Catalogs;

public sealed class CatalogRepository
{
    private readonly ICatalogLockManager _lockManager;

    public CatalogRepository(ICatalogLockManager lockManager)
    {
        ArgumentNullException.ThrowIfNull(lockManager);
        _lockManager = lockManager;
    }

    public IReadOnlyList<CatalogInfo> ListCatalogs(string libraryDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryDirectory);

        var catalogsDir = CatalogPaths.GetCatalogsDirectory(libraryDirectory);
        if (!Directory.Exists(catalogsDir))
        {
            return [];
        }

        SqliteInitializer.EnsureInitialized();

        var results = new List<CatalogInfo>();
        foreach (var filePath in Directory.EnumerateFiles(catalogsDir, "*.db", SearchOption.TopDirectoryOnly))
        {
            if (!filePath.EndsWith(".db", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var catalogName = Path.GetFileNameWithoutExtension(filePath);
            if (!CatalogNameValidator.IsValid(catalogName))
            {
                continue;
            }

            results.Add(ReadCatalogInfo(filePath, catalogName));
        }

        results.Sort(static (left, right) =>
        {
            var cmp = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(left.Name, right.Name);
        });

        return results;
    }

    public CatalogInfo? GetCatalog(string libraryDirectory, string catalogName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryDirectory);
        var validatedName = CatalogNameValidator.Validate(catalogName);

        var dbPath = CatalogPaths.GetCatalogDatabasePath(libraryDirectory, validatedName);
        if (!File.Exists(dbPath))
        {
            return null;
        }

        SqliteInitializer.EnsureInitialized();
        return ReadCatalogInfo(dbPath, validatedName);
    }

    public CatalogRemoveResult RemoveCatalog(string libraryDirectory, string catalogName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryDirectory);
        var validatedName = CatalogNameValidator.Validate(catalogName);

        using var catalogLock = _lockManager.AcquireExclusive(libraryDirectory, validatedName);

        var dbPath = CatalogPaths.GetCatalogDatabasePath(libraryDirectory, validatedName);
        if (!File.Exists(dbPath))
        {
            throw new VellumOperationalException(
                $"Catalog '{validatedName}' does not exist in Library Directory '{Path.GetFullPath(libraryDirectory)}'.");
        }

        try
        {
            File.Delete(dbPath);
            TryDeleteSidecar(dbPath + "-wal");
            TryDeleteSidecar(dbPath + "-shm");
            TryDeleteSidecar(dbPath + "-journal");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new VellumOperationalException(
                $"Failed to remove Catalog '{validatedName}' at '{dbPath}': {ex.Message}",
                ex);
        }

        return new CatalogRemoveResult(
            Name: validatedName,
            DatabasePath: dbPath,
            Removed: true);
    }

    private static CatalogInfo ReadCatalogInfo(string dbPath, string catalogName)
    {
        var connString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        using var connection = new SqliteConnection(connString);
        try
        {
            connection.Open();

            var meta = new Dictionary<string, string>(StringComparer.Ordinal);
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT key, value FROM catalog_meta;";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    meta[reader.GetString(0)] = reader.GetString(1);
                }
            }

            var provider = meta.TryGetValue(CatalogSchema.MetaKeyProvider, out var providerVal) &&
                           !string.IsNullOrWhiteSpace(providerVal)
                ? providerVal
                : "unknown";

            var schemaVersion = meta.TryGetValue(CatalogSchema.MetaKeySchemaVersion, out var versionVal) &&
                                !string.IsNullOrWhiteSpace(versionVal)
                ? versionVal
                : "unknown";

            DateTimeOffset? builtAtUtc = null;
            if (meta.TryGetValue(CatalogSchema.MetaKeyBuiltAt, out var builtRaw) &&
                DateTimeOffset.TryParse(
                    builtRaw,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var parsedBuiltAt))
            {
                builtAtUtc = parsedBuiltAt;
            }

            long workCount;
            if (meta.TryGetValue(CatalogSchema.MetaKeyWorkCount, out var countRaw) &&
                long.TryParse(countRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCount))
            {
                workCount = parsedCount;
            }
            else
            {
                using var countCmd = connection.CreateCommand();
                countCmd.CommandText = "SELECT COUNT(*) FROM works;";
                workCount = Convert.ToInt64(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            meta.TryGetValue(CatalogSchema.MetaKeySourceSha256, out var sourceSha256);
            if (string.IsNullOrWhiteSpace(sourceSha256))
            {
                sourceSha256 = null;
            }

            var sizeBytes = new FileInfo(dbPath).Length;

            return new CatalogInfo(
                Name: catalogName,
                Provider: provider,
                SchemaVersion: schemaVersion,
                BuiltAtUtc: builtAtUtc,
                WorkCount: workCount,
                SizeBytes: sizeBytes,
                SourceSha256: sourceSha256,
                DatabasePath: dbPath);
        }
        catch (SqliteException ex)
        {
            throw new VellumIntegrityException(
                $"Catalog '{catalogName}' at '{dbPath}' is unreadable or does not match the Vellum Catalog schema: {ex.Message}",
                ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new VellumOperationalException(
                $"Unable to read Catalog '{catalogName}' at '{dbPath}': {ex.Message}",
                ex);
        }
        finally
        {
            connection.Close();
            SqliteConnection.ClearPool(connection);
        }
    }

    private static void TryDeleteSidecar(string path)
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
}
