# AGENTS.md — Vellum

Offline-first, single-binary `.NET 11` Native AOT CLI for searching local bibliographic **Catalogs** and performing verified **Retrievals** of **Artifacts** (Open Access HTTPS and selective BitTorrent).

## Context pointers

- **Domain terms**: read `GLOSSARY.md` before naming symbols, CLI flags, issues, or tests. Use canonical terms and avoid listed `_Avoid_` synonyms.
- **Architecture & schemas**: read `docs/architecture.md` when touching project boundaries, SQLite FTS5 schema, CLI stream routing, Kestrel `serve`, or security invariants.
- **Irreversible decisions**: read `docs/adr/` before changing Native AOT/SQLite linking (`0001`), CLI/Spectre split (`0002`), Hexagonal/Slice layout (`0003`), BitTorrent engine (`0004`), or FTS5 schema (`0005`).

## Hard invariants

- **100% pure C# + static SQLite only**: keep all application code, Parquet (`Parquet.Net` low-level columnar API), compression (`SharpCompress`/BCL), Bencode, and BitTorrent (`ITorrentEngine`) in managed C# with zero external binaries (`aria2c`, `curl`, `xz`, `duckdb`, `libtorrent`). Only SQLite FTS5 is linked natively (prebuilt bundle in dev, static `DirectPInvoke` in AOT release).
- **Native AOT clean**: every project compiles with `TreatWarningsAsErrors=true` and zero `IL2xxx`/`IL3xxx` trim/AOT warnings. Use `System.Text.Json` source generation (`JsonSerializerContext`) and explicit `ParseResult.GetValue(...)` bindings.
- **Strict stream discipline**: write primary data (`--json`, tables, paths) exclusively to `stdout`; route progress, logs, P2P privacy notices, prompts, and errors exclusively to `stderr` via `IInteractionService`.
- **Offline-first & safe I/O**: `search` performs zero network I/O; HTTP downloads enforce SSRF IP blocking (`SocketsHttpHandler.ConnectCallback`), HTTPS, and size limits; Artifacts stage in temporary directories, verify integrity, reject symlinks/path traversal, and publish atomically without overwriting unless `--force` is set.
- **Loopback-only P2P tests**: automated tests and CI run BitTorrent exclusively on `127.0.0.1` (local tracker + local seeder). Never connect tests or GitHub Actions to public swarms or public DHT.
- **English everywhere**: keep all code, CLI messages, docs, comments, commit messages, and GitHub issues in English.

## Verification

Run before committing or opening a PR:

```bash
dotnet build -c Release
dotnet test -c Release
dotnet publish tests/Vellum.AotSmoke -c Release -r <rid> -p:PublishAot=true
```

## Git conventions

- Write concise commit messages in English focusing on *why* (Conventional Commits: `feat(catalog): ...`, `fix(bencode): ...`).
- Keep commits free of AI tool attribution lines.

## Agent skills

### Issue tracker

Issues and specs are tracked in GitHub Issues on `francofgp/vellum`. See `docs/agents/issue-tracker.md`.

### Triage labels

Default five-role triage vocabulary (`needs-triage`, `needs-info`, `ready-for-agent`, `ready-for-human`, `wontfix`) plus area labels. See `docs/agents/triage-labels.md`.

### Domain docs

Single-context repo (`GLOSSARY.md` + `docs/adr/` at root). See `docs/agents/domain.md`.
