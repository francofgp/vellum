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
    private readonly CatalogProviderRegistry _providerRegistry;

    private readonly Option<bool> _providersOption = new("--providers")
    {
        Description = "List registered built-in Catalog Providers instead of installed Catalogs."
    };

    public CatalogListCommand(
        CatalogRepository repository,
        CatalogProviderRegistry providerRegistry,
        GlobalOptions globalOptions,
        VellumConfigLoader configLoader,
        ConsoleStreams streams)
        : base(
            "list",
            "List installed Catalogs in the Library Directory (or registered Catalog Providers with --providers).",
            globalOptions,
            configLoader,
            streams)
    {
        _repository = repository;
        _providerRegistry = providerRegistry;

        Options.Add(_providersOption);
    }

    protected override Task<int> ExecuteAsync(
        ParseResult parseResult,
        CommandExecutionContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (parseResult.GetValue(_providersOption))
        {
            return ListProviders(context);
        }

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

    private Task<int> ListProviders(CommandExecutionContext context)
    {
        var providers = _providerRegistry.GetAll()
            .Select(static p => new CatalogProviderInfo(
                Name: p.Name,
                Description: p.Description,
                DefaultSourceUrl: p.DefaultSourceUrl))
            .ToList();

        if (context.Config.Format == OutputFormat.Json)
        {
            var result = new CatalogProviderListResult(
                ProviderCount: providers.Count,
                Providers: providers);
            var json = JsonSerializer.Serialize(result, VellumJsonContext.Default.CatalogProviderListResult);
            context.Interaction.WriteStdoutLine(json);
            return Task.FromResult(CliExitCodes.Success);
        }

        if (providers.Count == 0)
        {
            context.Interaction.WriteStdoutLine("No Catalog Providers registered.");
            return Task.FromResult(CliExitCodes.Success);
        }

        var rows = providers
            .Select(static p => (IReadOnlyList<string>)
            [
                p.Name,
                p.Description,
                p.DefaultSourceUrl
            ])
            .ToList();

        context.Interaction.WriteTable(["Provider", "Description", "Default Source"], rows);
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
