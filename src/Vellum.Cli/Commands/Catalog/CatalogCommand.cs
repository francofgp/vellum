using System.CommandLine;

namespace Vellum.Cli.Commands.Catalog;

public sealed class CatalogCommand : Command
{
    public CatalogCommand(
        CatalogListCommand listCommand,
        CatalogStatusCommand statusCommand,
        CatalogBuildCommand buildCommand,
        CatalogImportCommand importCommand,
        CatalogRemoveCommand removeCommand)
        : base("catalog", "Manage local bibliographic Catalogs.")
    {
        Subcommands.Add(listCommand);
        Subcommands.Add(statusCommand);
        Subcommands.Add(buildCommand);
        Subcommands.Add(importCommand);
        Subcommands.Add(removeCommand);
    }
}
