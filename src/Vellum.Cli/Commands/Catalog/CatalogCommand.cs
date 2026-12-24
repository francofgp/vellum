using System.CommandLine;

namespace Vellum.Cli.Commands.Catalog;

public sealed class CatalogCommand : Command
{
    public CatalogCommand(
        CatalogListCommand listCommand,
        CatalogStatusCommand statusCommand,
        CatalogImportCommand importCommand,
        CatalogRemoveCommand removeCommand)
        : base("catalog", "Manage local bibliographic Catalogs.")
    {
        Subcommands.Add(listCommand);
        Subcommands.Add(statusCommand);
        Subcommands.Add(importCommand);
        Subcommands.Add(removeCommand);
    }
}
