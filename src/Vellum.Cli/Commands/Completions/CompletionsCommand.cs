using System.CommandLine;
using System.CommandLine.StaticCompletions.Shells;
using System.Runtime.InteropServices;
using Vellum.Cli.Infrastructure;
using Vellum.Core.Abstractions;
using Vellum.Core.Configuration;

namespace Vellum.Cli.Commands.Completions;

public sealed class CompletionsCommand : BaseCommand
{
    private readonly IEnvironmentProvider _environment;
    private readonly Argument<string?> _shellArgument = new("shell")
    {
        Description = "Target shell: bash, zsh, pwsh, or fish (auto-detected if omitted).",
        Arity = ArgumentArity.ZeroOrOne
    };

    private RootCommand? _rootCommand;

    public CompletionsCommand(
        IEnvironmentProvider environment,
        GlobalOptions globalOptions,
        VellumConfigLoader configLoader,
        ConsoleStreams streams)
        : base(
            "completions",
            "Generate a static shell completion script for bash, zsh, pwsh, or fish.",
            globalOptions,
            configLoader,
            streams)
    {
        _environment = environment;
        Arguments.Add(_shellArgument);
    }

    internal void BindRootCommand(RootCommand rootCommand)
    {
        _rootCommand = rootCommand;
    }

    protected override Task<int> ExecuteAsync(
        ParseResult parseResult,
        CommandExecutionContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_rootCommand is null)
        {
            throw new VellumOperationalException("Root command is not bound to completions generator.");
        }

        var shellName = parseResult.GetValue(_shellArgument);
        if (string.IsNullOrWhiteSpace(shellName))
        {
            shellName = DetectDefaultShell(_environment);
        }

        IShellProvider provider = shellName.Trim().ToLowerInvariant() switch
        {
            "bash" => new BashShellProvider(),
            "zsh" => new ZshShellProvider(),
            "pwsh" or "powershell" => new PowerShellShellProvider(),
            "fish" => new FishShellProvider(),
            _ => throw new VellumUsageException(
                $"Unsupported shell '{shellName}'. Supported shells: bash, zsh, pwsh, fish.")
        };

        var script = provider.GenerateCompletions(_rootCommand);
        context.Interaction.WriteStdout(script);
        if (!script.EndsWith('\n'))
        {
            context.Interaction.WriteStdoutLine(string.Empty);
        }

        return Task.FromResult(CliExitCodes.Success);
    }

    private static string DetectDefaultShell(IEnvironmentProvider environment)
    {
        var shellPath = environment.GetEnvironmentVariable("SHELL");
        if (!string.IsNullOrWhiteSpace(shellPath))
        {
            var leaf = Path.GetFileName(shellPath).ToLowerInvariant();
            if (leaf is "bash" or "zsh" or "fish" or "pwsh")
            {
                return leaf;
            }
        }

        if (environment.Platform == OSPlatform.Windows)
        {
            return "pwsh";
        }

        throw new VellumUsageException(
            "Could not detect target shell from $SHELL. Pass one explicitly: bash, zsh, pwsh, or fish.");
    }
}
