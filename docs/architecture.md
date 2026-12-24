# Vellum Architecture

Vellum is an offline-first, single-binary `.NET 11` Native AOT CLI and embedded local web interface for searching local bibliographic **Catalogs** and performing explicit, verified **Retrievals** of **Artifacts** via Open Access HTTPS or selective BitTorrent.

All domain terms in this document follow [`GLOSSARY.md`](../GLOSSARY.md). Irreversible design choices and rejected alternatives live in [`docs/adr/`](./adr/).

---

## 1. Architectural Style

Vellum combines **Hexagonal Architecture (Ports & Adapters)** for the core engine with **Vertical Slices** per CLI command family and per `Catalog Provider`, adopting the modern Native AOT CLI patterns of Microsoft's `Aspire.Cli` (`dotnet/aspire`).

```text
                       ┌────────────────────────────────────┐
                       │            Vellum.Cli              │
                       │  (Native AOT Single Executable)    │
                       │                                    │
   Terminal (args) ───►│  System.CommandLine 3.x            │
                       │    RootCommand -> BaseCommand      │
                       │    Vertical Command Slices         │
                       │    ConsoleInteractionService       │
                       │      (stdout vs stderr IAnsiConsole)│
                       │                                    │
   Browser (127.0.0.1)─►  Serve Command (Lazy Kestrel Slim) │
                       │    Embedded HTML + simple.min.css  │
                       └─────────────────┬──────────────────┘
                                         │ calls use cases & ports
                                         ▼
                       ┌────────────────────────────────────┐
                       │           Vellum.Core              │
                       │   (Pure C#, zero CLI/Web/UI deps)  │
                       │                                    │
                       │  Catalogs / Federation / Query     │
                       │  Bencode / Manifests / Retrieval   │
                       │  Ports: ICatalogProvider,          │
                       │    ITorrentEngine, IHttpDownloader,│
                       │    IInteractionService, IFileLock  │
                       └─────────────────┬──────────────────┘
                                         │ adapters
                                         ▼
         ┌───────────────────┬───────────┴──────────┬──────────────────┐
         │ SQLite FTS5       │ Pure C# I/O          │ P2P & HTTP       │
         │ (Static-linked in │ Parquet.Net (column) │ SocketsHttpHandl │
         │  AOT releases)    │ SharpCompress (XZ)   │ (SSRF guard)     │
         │                   │ BCL GZip/Tar/Zip     │ MonoTorrent      │
         └───────────────────┴──────────────────────┴──────────────────┘
```

### Solution Layout

```text
vellum/
├── AGENTS.md
├── GLOSSARY.md
├── Directory.Build.props
├── global.json
├── docs/
│   ├── architecture.md
│   ├── adr/
│   └── agents/
├── src/
│   ├── Vellum.Core/                 # Domain, query engine, storage, bencode, retrieval, ports
│   │   ├── Abstractions/            # Ports (ICatalogProvider, ITorrentEngine, IHttpDownloader, IInteractionService, IFileLock)
│   │   ├── Bencode/                 # Strict pure-C# Bencode parser + v1 SHA-1 infohash
│   │   ├── Catalogs/                # Unified SQLite FTS5 schema, atomic builder, generic importer, ArxivProvider
│   │   ├── Configuration/           # Library Directory resolution & 5-level config precedence
│   │   ├── Federation/              # Parallel search across Catalogs, BM25 merging, Identifier dedup
│   │   ├── Manifests/               # Manifest verification, inspection, cache
│   │   ├── Query/                   # Safe literal FTS5 query builder
│   │   ├── Retrieval/               # OpenAlex OA, selective BitTorrent staging, hash verification, atomic publish
│   │   └── Serialization/           # System.Text.Json source-generated JsonSerializerContext
│   └── Vellum.Cli/                  # Composition root, thin CLI adapters, lazy Kestrel, infrastructure adapters
│       ├── Program.cs               # Early UTF-8/Ctrl+C setup, Host.CreateEmptyApplicationBuilder, exit codes
│       ├── Commands/
│       │   ├── BaseCommand.cs       # Shared cancellation, --format json stderr routing, exception -> exit code
│       │   ├── RootCommand.cs       # Global options + subcommand registration
│       │   ├── Search/
│       │   ├── Get/
│       │   ├── Catalog/
│       │   ├── Manifest/
│       │   ├── Serve/               # Lazy WebApplication.CreateSlimBuilder + embedded WebAssets/ (simple.min.css)
│       │   ├── Completions/         # System.CommandLine.StaticCompletions
│       │   └── Doctor/
│       └── Infrastructure/          # ConsoleInteractionService, SafeHttpDownloader, MonoTorrentEngine, FileLock
└── tests/
    ├── Vellum.Core.Tests/           # xUnit v3: SQLite temp dirs, Bencode, Parquet, OpenAlex, loopback BitTorrent
    ├── Vellum.Cli.Tests/            # xUnit v3: RootCommand in-memory contract tests (stdout/stderr/exit codes)
    └── Vellum.AotSmoke/             # PublishAot=true verification in CI (Win/macOS/Linux, 0 IL2xxx/IL3xxx warnings)
```

---

## 2. CLI Layer & Startup Design (`Aspire.Cli` Pattern)

- **Bootstrap:** `Program.cs` sets UTF-8 console encoding, initializes Ctrl+C `CancellationTokenSource`, builds DI via `Host.CreateEmptyApplicationBuilder` (no default background host overhead), disables `System.CommandLine`'s built-in exception handler, parses `args`, and invokes asynchronously.
- **Command Tree:**

```text
vellum search <query> [--author ...] [--title ...] [--catalog <name|all>] [--limit 20]
vellum get <identifier> [--oa] [--manifest <path|magnet>] [--file <index|name>] [--out <dir>] [--peers] [--timeout 600]
vellum catalog list | status | build <provider> | import <file> --name <catalog> | remove <name>
vellum manifest inspect <file> | verify <file> --infohash <hex> | fetch <magnet> --peers
vellum serve [--port 8743] [--open]
vellum completions [bash|zsh|pwsh|fish]
vellum doctor
```

- **Global Options:** `--data-dir <path>`, `--format <table|json>` (`--json` alias), `--non-interactive`, `--verbose`, `--no-color`, `--version`, `--help`.
- **Stream Separation (`IInteractionService`):** `ConsoleInteractionService` wraps two distinct `IAnsiConsole` instances (`stdout` and `stderr`).
  - `stdout` receives **only** primary data (tables, JSON documents, saved paths, completion scripts).
  - `stderr` receives **everything else** (spinners, progress bars, P2P IP warnings, logs, prompts, errors). When `--format json` or output redirection is detected, interactive widgets degrade cleanly and never pollute `stdout`.
- **Exit Codes (`CliExitCodes`):**
  - `0` — Success
  - `1` — Operational failure (network, I/O, missing peer, runtime error)
  - `2` — Usage / argument validation error
  - `3` — Integrity / verification failure (infohash mismatch, Artifact hash mismatch, invalid PDF, path safety violation)
  - `130` — Cancelled by user (`Ctrl+C` / `SIGINT`)

---

## 3. Library Directory, Configuration & Concurrency

- **Default Library Directory:**
  - Windows: `%LOCALAPPDATA%\vellum`
  - macOS: `~/Library/Application Support/vellum`
  - Linux: `$XDG_DATA_HOME/vellum` (fallback `~/.local/share/vellum`)
  - Overridable via `--data-dir` or `VELLUM_DATA_DIR`.
- **Default Artifact Output Directory:** `./downloads` (overridable via `--out` or `config.json`). Existing files are never overwritten without `--force`.
- **Configuration Precedence (highest wins):**
  1. CLI flags
  2. Environment variables (`VELLUM_*`)
  3. Local project file (`.vellum.json` in current working directory)
  4. Global user config (`<Library Directory>/config.json`)
  5. Built-in defaults
- **Cross-Platform Locking:** Multiple readers (`search`, `serve`) run concurrently against SQLite Catalogs. Write operations (`catalog build`, `catalog import`, `catalog remove`) acquire a per-Catalog lock file using `FileStream(..., FileShare.None)`, working uniformly on Windows, macOS, and Linux without POSIX `fcntl`.

---

## 4. Unified Catalog Storage & Search Engine

Every Catalog is an independent SQLite file at `<Library Directory>/catalogs/<name>.db`:

```sql
CREATE TABLE catalog_meta (
    key   TEXT PRIMARY KEY,
    value TEXT NOT NULL
);

CREATE TABLE works (
    id            INTEGER PRIMARY KEY,
    external_id   TEXT,
    title         TEXT NOT NULL,
    authors       TEXT,
    year          INTEGER,
    language      TEXT,
    format        TEXT,
    doi           TEXT,
    isbn          TEXT,
    content_hash  TEXT,
    metadata_json TEXT
);

CREATE VIRTUAL TABLE works_fts USING fts5(
    title,
    authors,
    content='works',
    content_rowid='id',
    tokenize='unicode61 remove_diacritics 2'
);

CREATE INDEX idx_works_doi          ON works(doi)          WHERE doi IS NOT NULL;
CREATE INDEX idx_works_isbn         ON works(isbn)         WHERE isbn IS NOT NULL;
CREATE INDEX idx_works_content_hash ON works(content_hash) WHERE content_hash IS NOT NULL;
CREATE INDEX idx_works_external_id  ON works(external_id)  WHERE external_id IS NOT NULL;
```

### Build & Generic Import Pipeline
- Supported formats in M1: **Parquet** (`Parquet.Net` low-level columnar API, zero reflection), **JSONL / JSONL.gz** (`System.Text.Json` source gen + `GZipStream`), **CSV / CSV.gz**, and **XZ** (`SharpCompress`, `IsAotCompatible`).
- `vellum catalog import` auto-detects common column names (`title`, `authors`/`author`, `year`, `doi`, `isbn`, `id`, `language`, `format`, `md5`/`sha256`/`hash`), accepts explicit `--col-*` or `--mapping <file.json>` overrides, and preserves unmapped columns in `metadata_json` when `--keep-extra` is passed.
- Bulk ingestion streams batches (~25,000 rows per transaction) into `<name>.db.tmp` with `PRAGMA synchronous = OFF; PRAGMA journal_mode = OFF`, runs FTS5 `rebuild` + `integrity-check`, switches to safe journal settings, and atomically swaps `<name>.db`.

### Querying & Federated Search
- Bare canonical Identifiers (DOI, ISBN, content hash) take the direct B-Tree index path.
- Free-text queries are tokenized safely into literal quoted FTS5 clauses joined by `AND` (supporting controlled trailing `*` prefix wildcards while rejecting raw FTS5 syntax injection).
- Within each Catalog, results are ranked by `bm25(works_fts, 2.0, 1.0)` (title weighted 2x over authors).
- Federated search (`--catalog all`) queries installed Catalogs concurrently via `Task.WhenAll`, merges by normalized rank, and deduplicates by `Identifier` priority: `content_hash` -> `doi` -> `isbn` -> `(catalog, external_id)`.

---

## 5. Retrieval, Bencode & Security Invariants

1. **Offline-First & Explicit Privacy:** `vellum search` never performs network I/O. BitTorrent/DHT operations only run on explicit Retrieval (`vellum get --manifest ...`) or `vellum manifest fetch --peers`, emitting a clear notice on `stderr` regarding public IP visibility in P2P swarms.
2. **HTTP & SSRF Hardening (`SafeHttpDownloader`):**
   - Uses `SocketsHttpHandler.ConnectCallback` to resolve DNS and reject private, loopback, link-local, and multicast IP ranges (preventing DNS rebinding attacks). A test-only loopback policy is explicitly injected in automated tests.
   - Enforces HTTPS, maximum response size (default 64 MiB for Open Access PDFs), download deadlines, and free-disk-space checks before writing.
   - OpenAlex OA Retrieval verifies that the returned work matches the requested DOI and validates PDF header (`%PDF-`) and trailer (`%%EOF`).
3. **Pure-C# Bencode & Selective BitTorrent:**
   - Strict Bencode decoder computes the exact raw `info` dictionary SHA-1 (v1 infohash) and validates file paths (rejecting absolute paths, `..`, NUL bytes, and symlinks).
   - `ITorrentEngine` isolates each selective file download in a temporary staging directory so boundary pieces overlapping unselected neighbor files never touch the user's output directory.
   - After piece verification, Vellum checks file type (regular file, non-symlink), exact byte size, and expected cryptographic hash, then publishes atomically to the output directory (`File.Move(..., overwrite: false)`), applying `0600` permissions on Unix.

---

## 6. Embedded Local Web UI (`vellum serve`)

- **Lazy Kestrel:** `WebApplication.CreateSlimBuilder` starts only inside `ServeCommand`, bound strictly to `127.0.0.1:<port>` (never `0.0.0.0`).
- **Local-Only Security:** Middleware validates `Host` is localhost/127.0.0.1 and enforces same-origin `Origin` checks + bounded request bodies on every `POST`.
- **Zero-Build Embedded Frontend:** Static assets (`index.html`, `app.js`, vendored MIT `simple.min.css` with a narrow CSS override widening the main grid for result tables) are embedded directly into the Native AOT binary as resources — zero Node toolchain, zero CDN requests, works 100% offline with automatic dark/light theme.
- **API Surface:**
  - `GET /` — Embedded Web UI
  - `GET /api/catalogs` — Installed Catalogs
  - `GET /api/status` — Library Directory coverage & health
  - `GET /api/search?q=&author=&title=&catalog=&limit=&offset=` — Federated search
  - `POST /api/retrieve` — Explicit user-initiated Retrieval (never triggered during search)

---

## 7. Testing Strategy & High-Level Seams

Vellum tests external behavior through **four high-level seams**, avoiding brittle mocks of internal classes:

1. **CLI Contract Seam (`ConsoleEnvironment` / `IInteractionService`):** Invokes the real `RootCommand` in memory with captured `stdout`/`stderr` streams and verifies parsed options, JSON output, stream isolation, and exit codes.
2. **HTTP Seam (`HttpMessageHandler` / `127.0.0.1` loopback HTTP server):** Tests OpenAlex OA resolution, SSRF IP blocking, byte/timeout limits, PDF validation, and `vellum serve` endpoints + CSRF guards.
3. **BitTorrent Seam (Loopback `127.0.0.1` HTTP tracker + local seeder behind `ITorrentEngine`):** Tests real selective single-file download, boundary-piece staging cleanup, BEP-9 magnet metadata download, and hash mismatch handling with **zero external internet or public DHT traffic** (runs cleanly behind corporate VPNs and on GitHub Actions).
4. **Storage & Filesystem Seam:** Real SQLite FTS5 databases and real filesystem operations in per-test temporary directories.

Test runner: **`xUnit v3`** (`Microsoft.Testing.Platform`) plus `Vellum.AotSmoke` published with `PublishAot=true` and `TreatWarningsAsErrors=true` in CI on Windows, macOS, and Linux.

---

## 8. Packaging, Static SQLite & Distribution

- **Local Development:** Uses `SQLitePCLRaw.bundle_e_sqlite3` so `dotnet build` / `dotnet test` require no C compiler step.
- **Release Native AOT Builds (GitHub Actions Matrix):** Compiles `sqlite3.c` amalgamation (`-DSQLITE_ENABLE_FTS5`) and links it statically via `<DirectPInvoke Include="e_sqlite3" />` into a single native executable across 6 RIDs: `win-x64`, `win-arm64`, `osx-arm64`, `osx-x64`, `linux-x64`, `linux-arm64` (+ `SHA256SUMS`).
- **One-Command Install Channels:**
  - GitHub Releases + `install.ps1` (Windows) and `install.sh` (macOS/Linux)
  - `.NET Tool` RID-specific Native AOT package (`ToolPackageRuntimeIdentifiers`, `dotnet tool install -g vellum`)
  - Automated release manifests for `winget`, `scoop`, and Homebrew tap (`francofgp/homebrew-tap`)

---

## 9. Roadmap (Post-Milestone 1)

Milestone 1 delivers the complete core architecture with **OpenAlex OA**, **arXiv (Parquet)**, the **generic Parquet/JSONL/CSV importer**, **pure-C# Bencode & selective BitTorrent**, and **`vellum serve`**.

Planned post-M1 `Catalog Providers` (plugging directly into `ICatalogProvider` without altering core orchestration):
- **Project Gutenberg** (official CSV.gz catalog)
- **IACR ePrint Archive** (JSONL metadata + local PDF mirror support)
- **Internet Archive** open collections & torrent manifests
- Community / user-defined external `Catalog Providers`
