<div align="center">

# Vellum

**Search millions of books and academic papers completely offline — and retrieve only the single file you need, cryptographically verified before it touches your folder.**

*One self-contained native executable for Windows, macOS, and Linux. Built for Anna's Archive metadata & multi-file torrent releases, arXiv, OpenAlex, and your own bibliographic datasets.*

[![CI](https://github.com/francofgp/vellum/actions/workflows/ci.yml/badge.svg)](https://github.com/francofgp/vellum/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/francofgp/vellum?display_name=tag)](https://github.com/francofgp/vellum/releases)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![.NET 11 Native AOT](https://img.shields.io/badge/.NET%2011-Native%20AOT-512BD4)](docs/adr/0001-native-aot-single-binary-with-static-sqlite.md)

[Download & Install](#download--install) ·
[Browser UI (No Terminal Needed)](#prefer-a-visual-interface-built-in-browser-ui) ·
[Using with Anna's Archive](#using-vellum-with-annas-archive) ·
[Open Access (arXiv & OpenAlex)](#open-access-papers-arxiv--openalex) ·
[CLI Reference](#cli-reference) ·
[Privacy & Security](#privacy--security-guarantees)

</div>

---

## What Is Vellum?

Large preservation libraries and open bibliographic archives — such as **Anna's Archive** metadata dumps and torrent collections, **arXiv**, and **OpenAlex** — publish huge catalogs alongside multi-terabyte torrent bundles containing thousands of files each.

Working with them usually means juggling Python scripts, DuckDB, `aria2c`, a separate BitTorrent client, and fragile shell pipelines just to look up a title and pull one PDF or EPUB.

**Vellum replaces that entire stack with a single native binary:**

1. **Import** any `.parquet`, `.jsonl[.gz]`, or `.csv[.gz]` bibliographic metadata dump into a compact local SQLite FTS5 **Catalog** (or build the built-in `arXiv` Catalog in one command).
2. **Search 100% offline** in milliseconds — by title, author, DOI, ISBN, arXiv ID, or MD5/SHA-256 content hash — from the terminal or from Vellum's **built-in local Web UI** (`vellum serve --open`).
3. **Retrieve only the file you want** — either an Open Access PDF via OpenAlex HTTPS, or a **single file selectively extracted from a large multi-file `.torrent` Manifest or magnet URI** without downloading or keeping the surrounding bundle. Every file is staged in isolation, checked for integrity, and saved atomically.

> [!IMPORTANT]
> **Bring-your-own-data design:** Vellum is an offline search and retrieval engine. It ships with **no** bundled books, catalogs, `.torrent` files, magnet links, or mirrors. You supply your own open datasets, Anna's Archive metadata/torrent releases, or local bibliographic exports, and you are responsible for complying with applicable laws in your jurisdiction.

---

## Download & Install

Vellum compiles to a **single standalone executable** with SQLite FTS5 linked statically inside. You do **not** need `.NET`, Python, Node.js, `aria2c`, `curl`, or any DLL/SO sidecars installed.

### Option 1 — One-Command Install (Recommended)

#### Windows (PowerShell)

1. Press **Start**, type **PowerShell**, and open it.
2. Paste the command below and press **Enter**:

```powershell
irm https://github.com/francofgp/vellum/releases/latest/download/install.ps1 | iex
```

#### macOS & Linux (Terminal)

Open your Terminal, paste the command below, and press **Enter**:

```sh
curl -fsSL https://github.com/francofgp/vellum/releases/latest/download/install.sh | sh
```

> [!TIP]
> Both installers automatically detect your CPU architecture (`x64` or `arm64`), download the matching archive from GitHub Releases, **verify its SHA-256 checksum against `SHA256SUMS` before extracting**, confirm the archive contains strictly one binary, and add `vellum` to your `PATH`.

### Option 2 — Direct Download (No Script Needed)

Go to the [**Latest GitHub Release**](https://github.com/francofgp/vellum/releases/latest), download the file for your computer, unzip it, and run `vellum`:

| Your Computer | File to Download |
|---|---|
| **Windows** (most PCs & laptops, Intel/AMD) | `vellum-<version>-win-x64.zip` |
| **Windows on ARM** (Snapdragon / Surface Pro X) | `vellum-<version>-win-arm64.zip` |
| **Mac — Apple Silicon** (M1 / M2 / M3 / M4) | `vellum-<version>-osx-arm64.tar.gz` |
| **Mac — Intel** (older Macs) | `vellum-<version>-osx-x64.tar.gz` |
| **Linux** (x86_64) | `vellum-<version>-linux-x64.tar.gz` |
| **Linux** (ARM64 / Raspberry Pi / ARM VMs) | `vellum-<version>-linux-arm64.tar.gz` |

<details>
<summary>How to verify the SHA-256 checksum manually</summary>

Download `SHA256SUMS` from the same release page, then run:

```powershell
# Windows (PowerShell)
(Get-FileHash .\vellum-<version>-win-x64.zip -Algorithm SHA256).Hash.ToLower()
Select-String -Path .\SHA256SUMS -Pattern "vellum-<version>-win-x64.zip"
```

```sh
# macOS
shasum -a 256 -c SHA256SUMS --ignore-missing

# Linux
sha256sum -c SHA256SUMS --ignore-missing
```

</details>

### Option 3 — Package Managers (Developers)

- **Scoop (Windows):** works directly from GitHub Releases with zero extra setup:
  ```powershell
  scoop install https://github.com/francofgp/vellum/releases/latest/download/vellum.json
  ```
- **.NET Global Tool (RID-specific Native AOT):**
  ```sh
  dotnet tool install -g Vellum
  ```
  *(Native AOT `.nupkg` packages for all 6 RIDs are attached to every GitHub Release; see [`packaging/README.md`](packaging/README.md) for local feed and NuGet.org details.)*
- **Homebrew & WinGet:** verified `vellum.rb` Homebrew formulas and WinGet `1.6.0` portable-zip manifests are generated and attached to every release. See [`packaging/README.md`](packaging/README.md).

### Verify Your Installation

```sh
vellum doctor
```

You should see `Healthy: true`, `SQLite Version: 3.55.0`, and `FTS5 Available: true`.

---

## Prefer a Visual Interface? Built-In Browser UI

If you prefer clicking and typing in a web browser instead of remembering terminal flags, Vellum ships with a **self-contained local Web UI** embedded directly inside the executable:

```sh
vellum serve --open
```

This starts a local server strictly on `http://127.0.0.1:8743` and opens it in your default browser:

- Search across all imported Catalogs (or filter to a specific Catalog, title, or author).
- Inspect your Library Directory and Catalog health.
- Trigger explicit Open Access or selective BitTorrent Retrievals on demand — never automatically while browsing.
- **100% offline UI:** HTML, vanilla JS, and `simple.css` are embedded inside the binary (zero external CDNs, zero telemetry, zero Node.js).

Press `Ctrl+C` in the terminal whenever you want to stop the local server.

---

## Using Vellum with Anna's Archive

Vellum was designed from day one for the **Anna's Archive** workflow: indexing large bibliographic metadata exports locally for offline search, inspecting `.torrent` release manifests without touching the network, and pulling **a single book or paper** out of a multi-file archival torrent bundle without downloading gigabytes of unrelated files.

### Step 1 — Import an Anna's Archive Metadata Dump

Download any metadata export you have (`.parquet`, `.jsonl`, `.jsonl.gz`, `.ndjson.gz`, `.csv`, or `.csv.gz`) and stream it into a local Vellum **Catalog**:

```sh
# Auto-detects standard columns (title, authors, year, doi, isbn, md5/sha256, language, format, id)
vellum catalog import ./annas-metadata.jsonl.gz --name annas

# Or map custom column names explicitly and keep unmapped metadata fields in JSON
vellum catalog import ./annas-metadata.parquet --name annas \
  --col-title title \
  --col-authors author \
  --col-hash md5 \
  --keep-extra
```

Vellum streams rows in batches into a temporary database, builds the FTS5 index, runs SQLite's FTS5 `integrity-check`, and swaps the Catalog into place atomically — an interrupted import never leaves a corrupted Catalog.

> [!TIP]
> Have a custom schema? You can pass `--mapping columns.json` with keys `title`, `authors`, `year`, `doi`, `isbn`, `external_id`, `language`, `format`, and `content_hash`.

### Step 2 — Search Completely Offline

Once imported, you can disconnect from the internet and search instantly with BM25 relevance ranking (titles weighted 2x over authors, diacritic-insensitive) or exact B-Tree lookup by **Identifier** (MD5/SHA-256 hash, DOI, ISBN, or arXiv ID):

```sh
# Full-text BM25 search across your Anna's Archive catalog
vellum search "art of computer programming" --catalog annas

# Filter by author and title across all local catalogs
vellum search --author "Knuth" --title "sorting" --catalog all

# Instant exact lookup by MD5 content hash, ISBN, or DOI (hits partial B-Tree index directly)
vellum search d41d8cd98f00b204e9800998ecf8427e
vellum search 978-0201896831
vellum search 10.1145/359545.359563
```

`vellum search` **never touches the network**.

### Step 3 — Inspect & Verify a `.torrent` Manifest Offline

Before joining any BitTorrent swarm, inspect the `.torrent` file offline to verify its SHA-1 infohash and locate the exact file index or filename you want:

```sh
# List infohash, piece length, and all file entries offline
vellum manifest inspect ./aa_derived_mirror_metadata.torrent

# Fail closed (exit code 3) if the SHA-1 infohash does not match
vellum manifest verify ./aa_derived_mirror_metadata.torrent --infohash <40-char-sha1-hex>
```

Have only a magnet link? Explicitly opt in to fetch the `.torrent` metadata via BEP-9 and cache it in your Library Directory:

```sh
vellum manifest fetch "magnet:?xt=urn:btih:<infohash>" --peers
```

### Step 4 — Selectively Retrieve Just One File

Download **only** the single **Artifact** you want from the multi-file torrent release — by 0-based index (`--file 42`) or filename (`--file book.epub`):

```sh
vellum get \
  --manifest ./aa_derived_mirror_metadata.torrent \
  --file 42 \
  --hash md5:<expected-32-char-md5> \
  --out ./downloads
```

What Vellum does under the hood:
- Prints a clear IP-privacy notice to `stderr` before touching any peers.
- Sets every other file in the torrent to `DoNotDownload` and downloads in an isolated temporary staging directory so neighbor bytes from shared edge pieces **never** leak into your output folder.
- Verifies BitTorrent piece hashes and (when provided or resolved from your Catalog) the expected MD5, SHA-1, or SHA-256 content hash.
- Rejects symlinks and path traversal, then atomically moves the verified file into `./downloads` (refusing to overwrite existing files unless `--force` is passed).

---

## Open Access Papers (arXiv & OpenAlex)

Vellum also works out of the box for open academic literature without BitTorrent:

```sh
# Build the built-in arXiv Catalog from open Parquet metadata (or pass --source ./local.parquet offline)
vellum catalog build arxiv

# Search locally across arXiv and your other Catalogs
vellum search "attention is all you need" --catalog arxiv

# Retrieve an Open Access PDF by DOI via OpenAlex (HTTPS-only, SSRF-hardened, validates %PDF- / %%EOF)
vellum get 10.21105/joss.00024 --oa --out ./downloads
```

---

## Why Vellum?

| Capability | Vellum | Typical Ad-Hoc Toolchain |
|---|---|---|
| **Install footprint** | **1 native binary** (~10–20 MB, zero dependencies) | Python + DuckDB + `aria2c` + BitTorrent client + Node UI |
| **Offline full-text search** | Built-in static SQLite 3.55.0 FTS5 + BM25 + B-Tree ID indexes | Manual SQL/DuckDB queries |
| **Selective BitTorrent** | Pure-C# (`MonoTorrent`) with isolated staging & hash check | External daemon (`aria2c` / `libtorrent`) |
| **Local Web UI** | Embedded (`vellum serve --open`), bound to `127.0.0.1` | Separate web server / Electron app |
| **Scripting & automation** | Clean `--json` on `stdout`, diagnostics on `stderr`, fixed exit codes | Mixed output streams |
| **Cross-platform** | Native AOT for `win`, `osx`, `linux` (`x64` & `arm64`) | Platform-specific setup |

---

## CLI Reference

```text
vellum search [query] [--author <name>] [--title <text>] [--catalog <name|all>] [--limit <n>] [--offset <n>]
vellum get [identifier] [--oa] [--manifest <path|magnet>] [--file <index|name>] [--hash <hex>] [--peers] [--out <dir>] [--force] [--timeout <sec>]
vellum catalog list | status | build <provider> [--source <file>] [--name <catalog>] [--timeout <sec>] | import <file> --name <catalog> [--col-* ...] [--mapping <json>] [--keep-extra] | remove <name>
vellum manifest inspect <file> | verify <file> --infohash <40-hex> | fetch <magnet> --peers [--timeout <sec>]
vellum serve [--port 8743] [--open]
vellum completions <bash|zsh|pwsh|fish>
vellum doctor
```

<details>
<summary>Global options, exit codes, Library Directory &amp; configuration precedence</summary>

### Global Options (available on every command)

| Flag | Description |
|---|---|
| `--data-dir <path>` | Override the **Library Directory** path (`VELLUM_DATA_DIR`). |
| `--format <table\|json>` | Output format (`table` default; `json` writes machine-readable JSON strictly to `stdout`). |
| `--json` | Shorthand for `--format json`. |
| `--non-interactive` | Disable interactive prompts and animations (ideal for CI/scripts). |
| `--verbose` | Emit detailed diagnostics to `stderr`. |
| `--no-color` | Disable ANSI colors (`NO_COLOR` also honored). |
| `--version` / `--help` | Show version or command help. |

### Semantic Exit Codes

| Code | Meaning |
|---|---|
| `0` | Success |
| `1` | Operational error (I/O, network, timeout, missing resource) |
| `2` | Usage or argument validation error |
| `3` | Integrity or cryptographic verification failure (checksum / infohash / PDF header mismatch) |
| `130` | Cancelled by user (`Ctrl+C`) |

### Default Library Directory

- **Windows:** `%LOCALAPPDATA%\vellum`
- **macOS:** `~/Library/Application Support/vellum`
- **Linux:** `$XDG_DATA_HOME/vellum` (fallback `~/.local/share/vellum`)

### Configuration Precedence (highest to lowest)

1. CLI flags (`--data-dir`, `--format`, `--out`, etc.)
2. Environment variables (`VELLUM_DATA_DIR`, `VELLUM_FORMAT`, `VELLUM_OUTPUT_DIR`, `VELLUM_SEARCH_LIMIT`, `VELLUM_TIMEOUT_SECONDS`, `VELLUM_NON_INTERACTIVE`, `VELLUM_NO_COLOR`, `NO_COLOR`)
3. Local project config: `./.vellum.json`
4. User config: `<Library Directory>/config.json`
5. Built-in defaults (`./downloads`, `limit = 20`, `timeout = 600s`)

</details>

<details>
<summary>Shell tab completions (PowerShell, Bash, Zsh, Fish)</summary>

```powershell
# PowerShell (add to $PROFILE)
vellum completions pwsh | Out-String | Invoke-Expression
```

```sh
# Bash (add to ~/.bashrc)
eval "$(vellum completions bash)"

# Zsh (add to ~/.zshrc)
eval "$(vellum completions zsh)"

# Fish
vellum completions fish > ~/.config/fish/completions/vellum.fish
```

</details>

---

## Privacy & Security Guarantees

Every invariant below is enforced in code and covered by automated tests in CI:

- **Offline-first search:** `vellum search` performs zero network I/O.
- **Explicit P2P opt-in & IP notice:** Vellum never joins BitTorrent swarms or DHT unless you explicitly run a Manifest/peer Retrieval (`--manifest` or `--peers`), and always prints a visible warning to `stderr` that BitTorrent peers can see your public IP address.
- **SSRF-hardened HTTPS downloader:** External HTTP requests require HTTPS, block private, loopback, link-local, and multicast IPs inside `SocketsHttpHandler.ConnectCallback` (preventing SSRF and DNS rebinding), enforce size caps (64 MiB default for Open Access PDFs), and check available disk space before writing.
- **Path safety & atomic publication:** All archives, torrent file entries, and destinations reject path traversal (`..`), absolute paths, NUL bytes, and symlinks. Every Artifact is verified in temporary staging before an atomic move into `--out`, never overwriting an existing file unless `--force` is given.
- **Loopback-only Web UI:** `vellum serve` binds exclusively to `127.0.0.1` and validates `Host` and same-origin `Origin` headers on every `POST` request to prevent DNS rebinding and CSRF.
- **Stream discipline:** Primary output (`--json`, tables, paths) goes strictly to `stdout`; warnings, progress, privacy notices, and errors go strictly to `stderr`.

---

## Building from Source

Requires the [`.NET 11` SDK](https://dotnet.microsoft.com/download) (pinned in [`global.json`](global.json)):

```sh
git clone https://github.com/francofgp/vellum.git
cd vellum
dotnet build -c Release
dotnet test --solution Vellum.slnx -c Release
```

For a single-file Native AOT release build with statically linked SQLite FTS5, see [`scripts/build-static-sqlite.sh`](scripts/build-static-sqlite.sh) (Linux/macOS), [`scripts/build-static-sqlite.ps1`](scripts/build-static-sqlite.ps1) (Windows), and [`.github/workflows/release.yml`](.github/workflows/release.yml).

---

## Architecture & Documentation

- [`docs/architecture.md`](docs/architecture.md) — Hexagonal Core + Vertical CLI Slices, unified SQLite FTS5 schema, security boundaries, test seams, and 6-RID Native AOT release pipeline.
- [`GLOSSARY.md`](GLOSSARY.md) — Canonical domain vocabulary (`Work`, `Catalog`, `Catalog Provider`, `Identifier`, `Manifest`, `Artifact`, `Retrieval`, `Library Directory`).
- [`docs/adr/`](docs/adr/) — Architecture Decision Records (`0001`–`0006`).
- [`packaging/README.md`](packaging/README.md) — Release channels, checksum verification, `.NET Tool` packaging, and package manager manifests.
- [`AGENTS.md`](AGENTS.md) — Engineering invariants for contributors and coding agents.

## Roadmap

- **Milestone 1 (Complete):** Static SQLite 3.55.0 FTS5 Native AOT single-binary linking, unified FTS5 Catalog engine, federated BM25 search & B-Tree Identifier lookup, generic Parquet/JSONL/CSV importer, built-in arXiv provider, SSRF-hardened OpenAlex OA retrieval, pure-C# Bencode & selective BitTorrent (`MonoTorrent`), embedded `vellum serve` Web UI, and 6-RID release pipeline.
- **Post-M1 Catalog Providers (`ICatalogProvider`):** Project Gutenberg, IACR ePrint Archive, Internet Archive, and community-defined external providers.

## License

[MIT](LICENSE)
