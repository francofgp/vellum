using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using Vellum.Core.Configuration;

namespace Vellum.Core.Diagnostics;

public sealed class DoctorService
{
    private static int s_sqliteInitialized;

    public static void EnsureSqliteInitialized()
    {
        if (Interlocked.Exchange(ref s_sqliteInitialized, 1) == 0)
        {
            raw.SetProvider(new SQLite3Provider_e_sqlite3());
        }
    }

    public DoctorReport Run(VellumConfig config)
    {
        var checks = new List<DoctorCheck>();

        var runtimeDescription = RuntimeInformation.FrameworkDescription;
        var osDescription = $"{RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture})";
        checks.Add(new DoctorCheck("runtime", "ok", $"{runtimeDescription} on {osDescription}"));

        var libDir = config.LibraryDirectory;
        var exists = Directory.Exists(libDir);
        var writable = ProbeDirectoryWritable(libDir, exists, out var dirDetail);
        checks.Add(new DoctorCheck("library_directory", writable ? "ok" : "error", dirDetail));

        var (sqliteVersion, fts5Available, sqliteDetail) = ProbeSqliteFts5();
        checks.Add(new DoctorCheck("sqlite_fts5", fts5Available ? "ok" : "error", sqliteDetail));

        var availableBytes = ProbeAvailableDiskBytes(libDir, out var diskDetail);
        checks.Add(new DoctorCheck("disk_space", availableBytes.HasValue ? "ok" : "warn", diskDetail));

        var healthy = writable && fts5Available;

        return new DoctorReport(
            Healthy: healthy,
            RuntimeVersion: runtimeDescription,
            OperatingSystem: osDescription,
            LibraryDirectory: libDir,
            LibraryDirectoryExists: exists,
            LibraryDirectoryWritable: writable,
            SqliteVersion: sqliteVersion,
            Fts5Available: fts5Available,
            AvailableDiskBytes: availableBytes,
            Checks: checks);
    }

    private static bool ProbeDirectoryWritable(string libraryDir, bool exists, out string detail)
    {
        try
        {
            var probeTarget = exists ? libraryDir : FindNearestExistingAncestor(libraryDir);
            if (probeTarget is null)
            {
                detail = $"No existing ancestor directory for '{libraryDir}'.";
                return false;
            }

            var probeFile = Path.Combine(probeTarget, $".vellum-write-probe-{Guid.NewGuid():N}.tmp");
            using (var stream = new FileStream(probeFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.WriteByte(0);
            }

            File.Delete(probeFile);
            detail = exists
                ? $"Writable ({libraryDir})"
                : $"Not yet created; parent directory is writable ({libraryDir})";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            detail = $"Not writable ({libraryDir}): {ex.Message}";
            return false;
        }
    }

    private static (string? Version, bool Fts5Available, string Detail) ProbeSqliteFts5()
    {
        try
        {
            EnsureSqliteInitialized();
            using var connection = new SqliteConnection("Data Source=:memory:");
            connection.Open();

            string? version;
            using (var verCmd = connection.CreateCommand())
            {
                verCmd.CommandText = "SELECT sqlite_version();";
                version = verCmd.ExecuteScalar() as string;
            }

            using (var ftsCmd = connection.CreateCommand())
            {
                ftsCmd.CommandText =
                    "CREATE VIRTUAL TABLE _fts5_probe USING fts5(title, tokenize='unicode61 remove_diacritics 2');" +
                    "INSERT INTO _fts5_probe(title) VALUES ('Vellum FTS5');" +
                    "SELECT count(*) FROM _fts5_probe WHERE _fts5_probe MATCH 'vellum';";
                var count = Convert.ToInt64(ftsCmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
                if (count != 1)
                {
                    return (version, false, $"SQLite {version} FTS5 probe returned unexpected count {count}.");
                }
            }

            return (version, true, $"SQLite {version} with FTS5 (unicode61) enabled");
        }
        catch (Exception ex)
        {
            return (null, false, $"SQLite FTS5 probe failed: {ex.Message}");
        }
    }

    private static long? ProbeAvailableDiskBytes(string libraryDir, out string detail)
    {
        try
        {
            var anchor = FindNearestExistingAncestor(libraryDir) ?? libraryDir;
            var root = Path.GetPathRoot(Path.GetFullPath(anchor));
            if (string.IsNullOrWhiteSpace(root))
            {
                detail = "Unable to determine filesystem root.";
                return null;
            }

            var drive = new DriveInfo(root);
            var bytes = drive.AvailableFreeSpace;
            var gib = bytes / (1024.0 * 1024.0 * 1024.0);
            detail = string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "{0:F2} GiB available on {1}",
                gib,
                drive.Name);
            return bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            detail = $"Unable to query free disk space: {ex.Message}";
            return null;
        }
    }

    private static string? FindNearestExistingAncestor(string path)
    {
        var current = Path.GetFullPath(path);
        while (!string.IsNullOrEmpty(current))
        {
            if (Directory.Exists(current))
            {
                return current;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, StringComparison.Ordinal))
            {
                break;
            }

            current = parent;
        }

        return null;
    }
}
