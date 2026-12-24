using System.CommandLine;

namespace Vellum.Cli.Commands.Manifest;

public sealed class ManifestCommand : Command
{
    public ManifestCommand(
        ManifestInspectCommand inspectCommand,
        ManifestVerifyCommand verifyCommand)
        : base("manifest", "Inspect and verify Manifests offline.")
    {
        Subcommands.Add(inspectCommand);
        Subcommands.Add(verifyCommand);
    }
}
