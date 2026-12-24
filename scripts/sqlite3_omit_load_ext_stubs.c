/*
 * Minimal ABI stubs for sqlite3_enable_load_extension and sqlite3_load_extension
 * when compiling SQLite with -DSQLITE_OMIT_LOAD_EXTENSION.
 *
 * Microsoft.Data.Sqlite.Core declares virtual methods (EnableExtensions / LoadExtension)
 * that reference these SQLitePCLRaw DirectPInvoke symbols even when never called, so the
 * Native AOT linker requires the symbols to resolve while dynamic extension loading stays
 * compiled out of sqlite3.c.
 */
#include "sqlite3.h"

SQLITE_API int sqlite3_enable_load_extension(sqlite3 *db, int onoff)
{
    (void)db;
    return onoff ? SQLITE_ERROR : SQLITE_OK;
}

SQLITE_API int sqlite3_load_extension(
    sqlite3 *db,
    const char *zFile,
    const char *zProc,
    char **pzErrMsg)
{
    (void)db;
    (void)zFile;
    (void)zProc;
    if (pzErrMsg != 0)
    {
        *pzErrMsg = sqlite3_mprintf("extension loading is disabled (SQLITE_OMIT_LOAD_EXTENSION)");
    }
    return SQLITE_ERROR;
}
