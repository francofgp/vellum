using Vellum.Core.Abstractions;

namespace Vellum.Core.Catalogs;

public sealed class FileCatalogLock : ICatalogLockManager
{
    public IFileLock AcquireExclusive(string libraryDirectory, string catalogName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryDirectory);
        var validatedName = CatalogNameValidator.Validate(catalogName);

        var locksDir = CatalogPaths.GetLocksDirectory(libraryDirectory);
        var lockPath = CatalogPaths.GetCatalogLockPath(libraryDirectory, validatedName);

        try
        {
            Directory.CreateDirectory(locksDir);
            var stream = new FileStream(
                lockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None);

            return new FileLockHandle(lockPath, stream);
        }
        catch (IOException ex)
        {
            throw new VellumOperationalException(
                $"Catalog '{validatedName}' is currently locked by another write operation ({lockPath}). Wait for the other operation to finish and retry.",
                ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new VellumOperationalException(
                $"Unable to acquire exclusive write lock for Catalog '{validatedName}' at '{lockPath}': {ex.Message}",
                ex);
        }
    }

    private sealed class FileLockHandle : IFileLock
    {
        private FileStream? _stream;

        public FileLockHandle(string lockPath, FileStream stream)
        {
            LockPath = lockPath;
            _stream = stream;
        }

        public string LockPath { get; }

        public void Dispose()
        {
            var stream = Interlocked.Exchange(ref _stream, null);
            stream?.Dispose();
        }
    }
}
