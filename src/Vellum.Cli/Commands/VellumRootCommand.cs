using System.CommandLine;
using Vellum.Cli.Commands.Completions;
using Vellum.Cli.Commands.Doctor;

namespace Vellum.Cli.Commands;

public sealed class VellumRootCommand : RootCommand
{
    public VellumRootCommand(
        GlobalOptions globalOptions,
        DoctorCommand doctorCommand,
        CompletionsCommand completionsCommand)
        : base("Vellum — offline-first bibliographic catalog search and verified file retrieval.")
    {
        globalOptions.RegisterOn(this);

        completionsCommand.BindRootCommand(this);
        Subcommands.Add(doctorCommand);
        Subcommands.Add(completionsCommand);
    }
}
