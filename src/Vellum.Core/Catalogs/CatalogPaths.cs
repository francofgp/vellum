namespace Vellum.Core.Catalogs;

public static class CatalogPaths
{
    public static string GetCatalogsDirectory(string libraryDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryDirectory);
        return Path.Combine(Path.GetFullPath(libraryDirectory), "catalogs");
    }

    public static string GetLocksDirectory(string libraryDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryDirectory);
        return Path.Combine(Path.GetFullPath(libraryDirectory), "locks");
    }

    public static string GetStagingDirectory(string libraryDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryDirectory);
        return Path.Combine(Path.GetFullPath(libraryDirectory), "staging");
    }

    public static string GetCatalogDatabasePath(string libraryDirectory, string catalogName)
    {
        var validated = CatalogNameValidator.Validate(catalogName);
        return Path.Combine(GetCatalogsDirectory(libraryDirectory), $"{validated}.db");
    }

    public static string GetCatalogTempDatabasePath(string libraryDirectory, string catalogName)
    {
        var validated = CatalogNameValidator.Validate(catalogName);
        return Path.Combine(GetCatalogsDirectory(libraryDirectory), $"{validated}.db.tmp");
    }

    public static string GetCatalogLockPath(string libraryDirectory, string catalogName)
    {
        var validated = CatalogNameValidator.Validate(catalogName);
        return Path.Combine(GetLocksDirectory(libraryDirectory), $"{validated}.lock");
    }
}
