using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Vellum.Cli.Commands.Manifest;
using Vellum.Cli.Infrastructure;
using Vellum.Core.Abstractions;
using Vellum.Core.Catalogs;
using Vellum.Core.Configuration;
using Vellum.Core.Serialization;

namespace Vellum.Cli.Commands.Catalog;

public sealed class CatalogStatusCommand : BaseCommand
{
    private readonly CatalogRepository _repository;
    private readonly Argument<string?> _nameArgument = new("name")
    {
        Description = "Optional Catalog name to inspect in detail.",
        Arity = ArgumentArity.ZeroOrOne
    };

    public CatalogStatusCommand(
        CatalogRepository repository,
        GlobalOptions globalOptions,
        VellumConfigLoader configLoader,
        ConsoleStreams streams)
        : base(
            "status",
            "Show detailed inventory and status for installed Catalogs.",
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

        var requestedName = parseResult.GetValue(_nameArgument);
        if (!string.IsNullOrWhiteSpace(requestedName))
        {
            var catalog = _repository.GetCatalog(context.Config.LibraryDirectory, requestedName);
            if (catalog is null)
            {
                throw new VellumOperationalException(
                    $"Catalog '{requestedName}' does not exist in Library Directory '{context.Config.LibraryDirectory}'.");
            }

            if (context.Config.Format == OutputFormat.Json)
            {
                var json = JsonSerializer.Serialize(catalog, VellumJsonContext.Default.CatalogInfo);
                context.Interaction.WriteStdoutLine(json);
                return Task.FromResult(CliExitCodes.Success);
            }

            IReadOnlyList<IReadOnlyList<string>> detailRows =
            [
                ["Name", catalog.Name],
                ["Provider", catalog.Provider],
                ["Schema Version", catalog.SchemaVersion],
                ["Works", catalog.WorkCount.ToString(CultureInfo.InvariantCulture)],
                ["Size", ByteSizeFormatter.FormatWithExactBytes(catalog.SizeBytes)],
                ["Built (UTC)", CatalogListCommand.FormatUtcTimestamp(catalog.BuiltAtUtc)],
                ["Source SHA-256", catalog.SourceSha256 ?? "(none)"],
                ["Path", catalog.DatabasePath]
            ];

            context.Interaction.WriteTable(["Field", "Value"], detailRows);
            return Task.FromResult(CliExitCodes.Success);
        }

        var catalogs = _repository.ListCatalogs(context.Config.LibraryDirectory);
        var summary = CatalogListCommand.BuildListResult(context.Config.LibraryDirectory, catalogs);

        if (context.Config.Format == OutputFormat.Json)
        {
            var json = JsonSerializer.Serialize(summary, VellumJsonContext.Default.CatalogListResult);
            context.Interaction.WriteStdoutLine(json);
            return Task.FromResult(CliExitCodes.Success);
        }

        IReadOnlyList<IReadOnlyList<string>> summaryRows =
        [
            ["Library Directory", summary.LibraryDirectory],
            ["Installed Catalogs", summary.CatalogCount.ToString(CultureInfo.InvariantCulture)],
            ["Total Works", summary.TotalWorks.ToString(CultureInfo.InvariantCulture)],
            ["Total Size", ByteSizeFormatter.FormatWithExactBytes(summary.TotalSizeBytes)]
        ];

        context.Interaction.WriteTable(["Field", "Value"], summaryRows);

        if (catalogs.Count > 0)
        {
            var catalogRows = catalogs
                .Select(static c => (IReadOnlyList<string>)
                [
                    c.Name,
                    c.Provider,
                    c.SchemaVersion,
                    c.WorkCount.ToString(CultureInfo.InvariantCulture),
                    ByteSizeFormatter.Format(c.SizeBytes),
                    CatalogListCommand.FormatUtcTimestamp(c.BuiltAtUtc)
                ])
                .ToList();

            context.Interaction.WriteTable(
                ["Name", "Provider", "Schema", "Works", "Size", "Built (UTC)"],
                catalogRows);
        }

        return Task.FromResult(CliExitCodes.Success);
    }
}
