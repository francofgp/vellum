# Domain Docs

How engineering skills consume Vellum's domain documentation when exploring the codebase.

## Before exploring, read these

- **`GLOSSARY.md`** at the repo root.
- **`docs/adr/`**: read ADRs that touch the area you are about to work in.
- **`docs/architecture.md`**: system boundaries, schemas, streams, security invariants, and test seams.

## File structure

Single-context repo:

```text
/
├── GLOSSARY.md
├── docs/
│   ├── architecture.md
│   └── adr/
│       ├── 0001-native-aot-single-binary-with-static-sqlite.md
│       └── ...
└── src/
```

## Use the glossary's vocabulary

When your output names a domain concept (in code symbols, CLI flags, issue titles, specs, or tests), use the exact term defined in `GLOSSARY.md`. Avoid synonyms listed under `_Avoid_`.

If a concept is missing from `GLOSSARY.md`, propose adding it via `/domain-modeling` rather than inventing ad-hoc terminology.

## Flag ADR conflicts

If a change contradicts an existing ADR, surface it explicitly before deviating:

> _Contradicts ADR-0001 (Native AOT single binary with static SQLite), worth reopening because…_
