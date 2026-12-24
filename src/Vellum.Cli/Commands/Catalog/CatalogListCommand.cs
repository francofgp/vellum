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

public sealed class CatalogListCommand : BaseCommand
{
    private readonly CatalogRepository _repository;

    public CatalogListCommand(
        CatalogRepository repository,
        GlobalOptions globalOptions,
        VellumConfigLoader configLoader,
        ConsoleStreams streams)
        : base(
            "list",
            "List installed Catalogs in the Library Directory.",
            globalOptions,
            configLoader,
            streams)
    {
        _repository = repository;
    }

    protected override Task<int> ExecuteAsync(
        ParseResult parseResult,
        CommandExecutionContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var catalogs = _repository.ListCatalogs(context.Config.LibraryDirectory);
        var result = BuildListResult(context.Config.LibraryDirectory, catalogs);

        if (context.Config.Format == OutputFormat.Json)
        {
            var json = JsonSerializer.Serialize(result, VellumJsonContext.Default.CatalogListResult);
            context.Interaction.WriteStdoutLine(json);
            return Task.FromResult(CliExitCodes.Success);
        }

        if (catalogs.Count == 0)
        {
            context.Interaction.WriteStdoutLine("No Catalogs installed.");
            return Task.FromResult(CliExitCodes.Success);
        }

        var rows = catalogs
            .Select(static c => (IReadOnlyList<string>)
            [
                c.Name,
                c.Provider,
                c.WorkCount.ToString(CultureInfo.InvariantCulture),
                ByteSizeFormatter.Format(c.SizeBytes),
                FormatUtcTimestamp(c.BuiltAtUtc)
            ])
            .ToList();

        context.Interaction.WriteTable(["Name", "Provider", "Works", "Size", "Built (UTC)"], rows);

        return Task.FromResult(CliExitCodes.Success);
    }

    internal static CatalogListResult BuildListResult(
        string libraryDirectory,
        IReadOnlyList<CatalogInfo> catalogs)
    {
        long totalWorks = 0;
        long totalSize = 0;
        foreach (var catalog in catalogs)
        {
            totalWorks += catalog.WorkCount;
            totalSize += catalog.SizeBytes;
        }

        return new CatalogListResult(
            LibraryDirectory: libraryDirectory,
            CatalogCount: catalogs.Count,
            TotalWorks: totalWorks,
            TotalSizeBytes: totalSize,
            Catalogs: catalogs);
    }

    internal static string FormatUtcTimestamp(DateTimeOffset? timestamp) =>
        timestamp.HasValue
            ? timestamp.Value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
            : "(unknown)";
}
