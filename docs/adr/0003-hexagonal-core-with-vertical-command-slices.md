# Hexagonal core with vertical command slices and lazy Kestrel

Status: accepted

Vellum separates domain and application behavior into `Vellum.Core` (with zero references to CLI, terminal UI, or web frameworks) and exposes two thin driving adapters inside `Vellum.Cli`: vertical command slices under `Commands/` and a lazily initialized ASP.NET Core `WebApplication.CreateSlimBuilder` server under `Commands/Serve/`.

## Considered Options

- **Classic four-project Clean Architecture (Domain / Application / Infrastructure / Presentation):** Rejected. For a single-binary CLI with short-lived invocations, splitting four layered projects introduces mapping boilerplate and ceremony without proportional benefit.
- **Single flat CLI project (everything inside `Vellum.Cli`):** Rejected. Both CLI commands and the embedded HTTP web interface (`vellum serve`) execute the same search, catalog inspection, and Retrieval workflows; keeping `Vellum.Core` decoupled prevents CLI or Kestrel types from leaking into core logic and simplifies testing.
- **Eager Kestrel / full `Host.CreateApplicationBuilder` in `Program.cs`:** Rejected. Initializing ASP.NET Core on every CLI command hurts startup latency. Normal CLI commands use `Host.CreateEmptyApplicationBuilder` (following `Aspire.Cli`), while Kestrel only boots when `vellum serve` runs.

## Consequences

- Each CLI command family (`Search`, `Get`, `Catalog`, `Manifest`, `Serve`, `Completions`, `Doctor`) is a self-contained vertical slice that translates parsed inputs into `Vellum.Core` calls and formats results via `IInteractionService`.
- All I/O boundaries (`IInteractionService`, `ITorrentEngine`, `IHttpDownloader`, `ICatalogProvider`, `IFileLock`, `TimeProvider`) live as ports in `Vellum.Core`.
- Startup time for standard commands (`search`, `catalog status`, `--help`) stays minimal while `vellum serve` shares the same DI registrations and core services.
