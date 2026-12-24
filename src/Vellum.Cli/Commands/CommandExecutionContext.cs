using Vellum.Core.Abstractions;
using Vellum.Core.Configuration;

namespace Vellum.Cli.Commands;

public sealed class CommandExecutionContext
{
    public CommandExecutionContext(VellumConfig config, IInteractionService interaction)
    {
        Config = config;
        Interaction = interaction;
    }

    public VellumConfig Config { get; }
    public IInteractionService Interaction { get; }
}
