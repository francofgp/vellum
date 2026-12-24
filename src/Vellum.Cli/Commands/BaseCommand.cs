using System.CommandLine;
using Vellum.Cli.Infrastructure;
using Vellum.Core.Abstractions;
using Vellum.Core.Configuration;

namespace Vellum.Cli.Commands;

public abstract class BaseCommand : Command
{
    private readonly GlobalOptions _globalOptions;
    private readonly VellumConfigLoader _configLoader;
    private readonly ConsoleStreams _streams;

    protected BaseCommand(
        string name,
        string description,
        GlobalOptions globalOptions,
        VellumConfigLoader configLoader,
        ConsoleStreams streams)
        : base(name, description)
    {
        _globalOptions = globalOptions;
        _configLoader = configLoader;
        _streams = streams;

        SetAction(InvokeWithErrorHandlingAsync);
    }

    protected abstract Task<int> ExecuteAsync(
        ParseResult parseResult,
        CommandExecutionContext context,
        CancellationToken cancellationToken);

    private async Task<int> InvokeWithErrorHandlingAsync(
        ParseResult parseResult,
        CancellationToken cancellationToken)
    {
        IInteractionService? interaction = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var overrides = _globalOptions.ReadOverrides(parseResult);
            var config = _configLoader.Load(overrides);
            interaction = new ConsoleInteractionService(
                _streams,
                config.Format,
                config.NonInteractive,
                config.Verbose,
                config.NoColor);

            var context = new CommandExecutionContext(config, interaction);
            return await ExecuteAsync(parseResult, context, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            WriteFallbackError(interaction, "Operation cancelled.");
            return CliExitCodes.Cancelled;
        }
        catch (VellumException ex)
        {
            WriteFallbackError(interaction, ex.Message);
            return ex.ExitCode;
        }
        catch (Exception ex)
        {
            WriteFallbackError(interaction, ex.Message);
            return CliExitCodes.OperationalError;
        }
    }

    private void WriteFallbackError(IInteractionService? interaction, string message)
    {
        if (interaction is not null)
        {
            interaction.WriteError(message);
            return;
        }

        _streams.Stderr.WriteLine($"error: {message}");
    }
}
