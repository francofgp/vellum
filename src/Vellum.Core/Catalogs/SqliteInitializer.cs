using SQLitePCL;

namespace Vellum.Core.Catalogs;

public static class SqliteInitializer
{
    private static readonly Lock s_lock = new();
    private static bool s_initialized;

    public static void EnsureInitialized()
    {
        if (Volatile.Read(ref s_initialized))
        {
            return;
        }

        lock (s_lock)
        {
            if (s_initialized)
            {
                return;
            }

            raw.SetProvider(new SQLite3Provider_e_sqlite3());
            Volatile.Write(ref s_initialized, true);
        }
    }
}
