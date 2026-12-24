using System.CommandLine;

namespace Vellum.Cli.Commands.Manifest;

public sealed class ManifestCommand : Command
{
    public ManifestCommand(
        ManifestInspectCommand inspectCommand,
        ManifestVerifyCommand verifyCommand,
        ManifestFetchCommand fetchCommand)
        : base("manifest", "Inspect, verify, and fetch Manifests.")
    {
        Subcommands.Add(inspectCommand);
        Subcommands.Add(verifyCommand);
        Subcommands.Add(fetchCommand);
    }
}
