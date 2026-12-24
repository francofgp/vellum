# Unified per-Catalog SQLite FTS5 schema with BM25 ranking

Status: accepted

Every local Catalog is stored as an independent SQLite file (`<Library Directory>/catalogs/<name>.db`) sharing a single versioned schema (`catalog_meta`, `works`, external-content FTS5 `works_fts` with `unicode61 remove_diacritics 2`, and partial B-Tree indexes on canonical Identifiers) ranked by `bm25(works_fts, 2.0, 1.0)`.

## Considered Options

- **Provider-specific SQLite schemas per Catalog:** Rejected. Heterogeneous schemas force federated search and inventory reporting to carry per-provider query logic and couple core orchestration to each upstream dataset format.
- **One monolithic SQLite database for all Catalogs:** Rejected. Rebuilding, importing, removing, or locking a single Catalog would contend with every other Catalog and require vacuuming multi-gigabyte databases to reclaim space.

## Consequences

- Adding a new `Catalog Provider` requires implementing ingestion into the unified schema; federated search, deduplication, `catalog status`, and `vellum serve` work automatically without modifying orchestration code.
- Catalog builds and imports stream batches into `<name>.db.tmp`, build `works_fts`, run FTS5 `integrity-check`, and atomically swap `<name>.db` while holding a per-Catalog `FileStream(FileShare.None)` lock — failed builds never corrupt an existing Catalog.
- Exact lookups by `Identifier` (DOI, ISBN, content hash, external ID) hit partial B-Tree indexes in `O(log N)` without invoking FTS5.
- Provider-specific extra attributes that do not map to standard columns are optionally preserved in `metadata_json`.
