# Native AOT single binary with statically linked SQLite FTS5

Status: accepted

Vellum targets `.NET 11` with `PublishAot=true` and writes all application, parsing, compression, HTTP, Bencode, and BitTorrent code in pure C#, while linking SQLite (`sqlite3.c` with `SQLITE_ENABLE_FTS5`) statically into release binaries via `DirectPInvoke`.

## Considered Options

- **Pure C# full-text search (Lucene.NET / LiteDB / custom inverted index):** Rejected. Lucene.NET (4.8 beta) fails at runtime under `.NET 10+` Native AOT (`apache/lucenenet#1278`) and LiteDB is incompatible with Native AOT (`#2907`). Writing a custom disk-backed full-text engine capable of tens of millions of Works would duplicate decades of SQLite FTS5 engineering.
- **Native C/C++ wrappers for Parquet/BitTorrent/XZ (DuckDB.NET, libtorrent, liblzma):** Rejected. They add ~50+ MB of per-platform native libraries and complex native build/distribution matrices. Pure-C# `Parquet.Net` (low-level columnar API), `SharpCompress` (`IsAotCompatible`), and `MonoTorrent` keep the entire stack managed.
- **Prebuilt dynamic `SQLitePCLRaw.bundle_e_sqlite3` in releases:** Used for fast local `dotnet run` development, but rejected for release artifacts because shipping a loose `e_sqlite3.dll`/`libe_sqlite3.so`/`libe_sqlite3.dylib` alongside the executable weakens the single-binary user experience.

## Consequences

- Release artifacts are literally one standalone native executable per platform (`win-x64`, `win-arm64`, `osx-arm64`, `osx-x64`, `linux-x64`, `linux-arm64`) with zero runtime or external CLI dependencies.
- Release CI builds compile the SQLite amalgamation (`sqlite3.c`) with `-DSQLITE_ENABLE_FTS5` using the C/C++ toolchain Native AOT already requires, and link it via `<DirectPInvoke Include="e_sqlite3" />`.
- All NuGet dependencies and application code must remain warning-free under AOT/trim analyzers (`TreatWarningsAsErrors=true`, `System.Text.Json` source generation, no reflection-based serializers).
