using System.CommandLine;
using Vellum.Cli.Commands.Catalog;
using Vellum.Cli.Commands.Completions;
using Vellum.Cli.Commands.Doctor;
using Vellum.Cli.Commands.Manifest;
using Vellum.Cli.Commands.Retrieval;
using Vellum.Cli.Commands.Search;

namespace Vellum.Cli.Commands;

public sealed class VellumRootCommand : RootCommand
{
    public VellumRootCommand(
        GlobalOptions globalOptions,
        SearchCommand searchCommand,
        CatalogCommand catalogCommand,
        GetCommand getCommand,
        DoctorCommand doctorCommand,
        CompletionsCommand completionsCommand,
        ManifestCommand manifestCommand)
        : base("Vellum — offline-first bibliographic catalog search and verified file retrieval.")
    {
        globalOptions.RegisterOn(this);

        completionsCommand.BindRootCommand(this);
        Subcommands.Add(searchCommand);
        Subcommands.Add(catalogCommand);
        Subcommands.Add(getCommand);
        Subcommands.Add(doctorCommand);
        Subcommands.Add(completionsCommand);
        Subcommands.Add(manifestCommand);
    }
}
