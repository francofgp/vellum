using System.CommandLine;
using System.Text.Json;
using Vellum.Cli.Infrastructure;
using Vellum.Core.Abstractions;
using Vellum.Core.Catalogs;
using Vellum.Core.Configuration;
using Vellum.Core.Serialization;

namespace Vellum.Cli.Commands.Catalog;

public sealed class CatalogRemoveCommand : BaseCommand
{
    private readonly CatalogRepository _repository;
    private readonly Argument<string> _nameArgument = new("name")
    {
        Description = "Name of the Catalog to remove."
    };

    public CatalogRemoveCommand(
        CatalogRepository repository,
        GlobalOptions globalOptions,
        VellumConfigLoader configLoader,
        ConsoleStreams streams)
        : base(
            "remove",
            "Remove an installed Catalog from the Library Directory.",
            globalOptions,
            configLoader,
            streams)
    {
        _repository = repository;
        Arguments.Add(_nameArgument);
    }

    protected override Task<int> ExecuteAsync(
        ParseResult parseResult,
        CommandExecutionContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var name = parseResult.GetValue(_nameArgument);
        var result = _repository.RemoveCatalog(context.Config.LibraryDirectory, name ?? string.Empty);

        if (context.Config.Format == OutputFormat.Json)
        {
            var json = JsonSerializer.Serialize(result, VellumJsonContext.Default.CatalogRemoveResult);
            context.Interaction.WriteStdoutLine(json);
            return Task.FromResult(CliExitCodes.Success);
        }

        IReadOnlyList<IReadOnlyList<string>> rows =
        [
            ["Catalog", result.Name],
            ["Status", "REMOVED"],
            ["Path", result.DatabasePath]
        ];

        context.Interaction.WriteTable(["Field", "Value"], rows);
        return Task.FromResult(CliExitCodes.Success);
    }
}
