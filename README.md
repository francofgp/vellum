# Vellum

**Offline-first, single-binary `.NET 11` Native AOT CLI** for indexing local bibliographic catalogs (books and academic papers), searching them offline via SQLite FTS5 + BM25, and explicitly retrieving verified files via Open Access HTTPS or selective BitTorrent.

> **Status:** Milestone 1 complete — offline FTS5 catalogs, federated BM25 search, Parquet/arXiv ingestion, OpenAlex OA, pure-C# Bencode & selective BitTorrent, embedded local Web UI (`vellum serve`), and 6-RID single-binary Native AOT release pipeline. See [`docs/architecture.md`](docs/architecture.md).

## Installation

### Windows (PowerShell)

```powershell
irm https://github.com/francofgp/vellum/releases/latest/download/install.ps1 | iex
```

### macOS & Linux

```sh
curl -fsSL https://github.com/francofgp/vellum/releases/latest/download/install.sh | sh
```

### .NET Global Tool (RID-specific Native AOT)

```sh
dotnet tool install -g Vellum
```

### Homebrew & Scoop

```sh
brew install francofgp/tap/vellum
```

```powershell
scoop install https://github.com/francofgp/vellum/releases/latest/download/vellum.json
```

See [`packaging/README.md`](packaging/README.md) for SHA-256 verification and WinGet manifest details.

## Highlights

- **Single native executable** for Windows, macOS, and Linux (`x64` & `arm64`) — no Python, no `.NET` runtime, no `curl`, no `aria2c`, no `duckdb`, no loose `.dll`/`.so` sidecars in release builds.
- **Offline-first federated search** across independent SQLite FTS5 catalogs with BM25 ranking and fast exact lookups by DOI, ISBN, arXiv ID, or content hash.
- **Extensible catalog ingestion** — ships in M1 with OpenAlex (Open Access PDF resolution by DOI), arXiv (Parquet), and a generic streaming importer for local `.parquet`, `.jsonl[.gz]`, and `.csv[.gz]` datasets.
- **Pure-C# Bencode & selective BitTorrent** — inspect and verify `.torrent` manifests offline and retrieve individual files through isolated staging with cryptographic hash verification before publication.
- **Embedded local Web UI** — run `vellum serve --open` for a zero-dependency local browser UI bound strictly to `127.0.0.1` (powered by lazy Kestrel + embedded `simple.css`).
- **Script & CI friendly** — clean `stdout` (`--format json`), human output and progress on `stderr`, semantic exit codes (`0`/`1`/`2`/`3`/`130`), and static shell completions (`bash`, `zsh`, `pwsh`, `fish`).

## CLI Usage

```sh
vellum search "zero knowledge proofs" --catalog all
vellum search --author "Knuth" --title "art" --json
vellum get 10.21105/joss.00024 --oa
vellum get --manifest release.torrent --file 2 --out ./downloads
vellum catalog build arxiv
vellum catalog import ./books.parquet --name my-books
vellum catalog status
vellum manifest inspect release.torrent
vellum serve --open
vellum completions pwsh
vellum doctor
```

## Documentation

- [`docs/architecture.md`](docs/architecture.md) — System architecture, unified SQLite FTS5 schema, security invariants, test seams, and release strategy.
- [`GLOSSARY.md`](GLOSSARY.md) — Canonical domain vocabulary.
- [`docs/adr/`](docs/adr/) — Architecture Decision Records.
- [`AGENTS.md`](AGENTS.md) — Engineering guidelines and invariants for contributors and coding agents.

## Privacy & Safety Posture

- `vellum search` **never** accesses the network.
- BitTorrent / DHT peer discovery runs **only** when explicitly requested (`vellum get --manifest ...` or `vellum manifest fetch --peers`), displaying a warning on `stderr` that BitTorrent swarms expose your public IP address.
- All HTTP retrievals enforce HTTPS and block private/loopback IP ranges to prevent SSRF and DNS rebinding.
- All retrieved artifacts are staged in temporary directories, verified for format/hash and path safety, and published atomically without overwriting existing files unless `--force` is specified.

## Roadmap

- **Milestone 1:** Native AOT spikes (`MonoTorrent`, `Parquet.Net`, static SQLite FTS5), unified FTS5 catalog engine, generic importer, arXiv provider, OpenAlex OA retrieval, pure-C# Bencode + selective BitTorrent, embedded `vellum serve` Web UI, and 6-RID single-binary releases.
- **Post-M1 Catalog Providers:** Project Gutenberg, IACR ePrint Archive, Internet Archive, and community-defined external providers via `ICatalogProvider`.

## License

[MIT](LICENSE)
