namespace Vellum.Core.Abstractions;

public interface IFileLock : IDisposable
{
    string LockPath { get; }
}

public interface ICatalogLockManager
{
    IFileLock AcquireExclusive(string libraryDirectory, string catalogName);
}
