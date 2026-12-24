# System.CommandLine for parsing and Spectre.Console for terminal rendering

Status: accepted

Vellum uses `System.CommandLine` (3.x) for command-tree definition, argument parsing, invocation, and static shell completions (`System.CommandLine.StaticCompletions`), paired with `Spectre.Console` strictly for terminal UI rendering behind an `IInteractionService` abstraction modeled after `Aspire.Cli`.

## Considered Options

- **`Spectre.Console.Cli`:** Rejected. It discovers command settings via runtime reflection and explicitly marks `CommandApp` with `[RequiresDynamicCode]` (`IsAotCompatible=false`), making it incompatible with Native AOT.
- **`ConsoleAppFramework` (v5):** Rejected for this project. Although its source-generator AOT startup is minimal, `System.CommandLine` provides a first-party Microsoft command tree, POSIX/Windows conventions, static shell completion generation, and direct alignment with the `Aspire.Cli` `RootCommand`/`BaseCommand` architecture.
- **`CliFx` (v3):** Rejected. Despite adopting source generators in v3, `System.CommandLine` has stronger ecosystem backing, richer completion tooling, and direct alignment with Microsoft's modern Native AOT CLIs.

## Consequences

- `System.CommandLine`'s default exception handler is disabled so `BaseCommand` owns cancellation (`CancellationToken`), error formatting, structured exit codes (`0`/`1`/`2`/`3`/`130`), and automatic routing of human messages to `stderr` when `--format json` is active.
- `ConsoleInteractionService` holds separate `IAnsiConsole` instances for `stdout` and `stderr`, ensuring `stdout` stays clean and pipeable.
- Commands remain thin adapters using explicit `ParseResult.GetValue(...)` calls instead of reflection-based handler binding.
