using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vellum.Cli.Commands;
using Vellum.Cli.Commands.Catalog;
using Vellum.Cli.Commands.Completions;
using Vellum.Cli.Commands.Doctor;
using Vellum.Cli.Commands.Manifest;
using Vellum.Cli.Commands.Retrieval;
using Vellum.Cli.Commands.Search;
using Vellum.Cli.Commands.Serve;
using Vellum.Cli.Infrastructure;
using Vellum.Core.Abstractions;
using Vellum.Core.Catalogs;
using Vellum.Core.Catalogs.Providers;
using Vellum.Core.Configuration;
using Vellum.Core.Diagnostics;
using Vellum.Core.Federation;
using Vellum.Core.Manifests;
using Vellum.Core.Retrieval;

namespace Vellum.Cli;

public static class VellumCliApplication
{
    public static IHost BuildHost(
        ConsoleStreams? streams = null,
        IEnvironmentProvider? environment = null,
        Action<IServiceCollection>? configureServices = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true
        });

        builder.Services.AddSingleton(streams ?? ConsoleStreams.System());
        builder.Services.AddSingleton(environment ?? new SystemEnvironmentProvider());
        builder.Services.AddSingleton(TimeProvider.System);

        builder.Services.AddSingleton<VellumConfigLoader>();
        builder.Services.AddSingleton<DoctorService>();

        builder.Services.AddSingleton<ICatalogLockManager, FileCatalogLock>();
        builder.Services.AddSingleton<CatalogBuilder>();
        builder.Services.AddSingleton<CatalogRepository>();
        builder.Services.AddSingleton<ICatalogRecordReader, ParquetCatalogRecordReader>();
        builder.Services.AddSingleton<ICatalogRecordReader, JsonlCatalogRecordReader>();
        builder.Services.AddSingleton<ICatalogRecordReader, CsvCatalogRecordReader>();
        builder.Services.AddSingleton<GenericCatalogImporter>();
        builder.Services.AddSingleton<CatalogSearchService>();

        builder.Services.AddSingleton(new HttpSecurityOptions());
        builder.Services.AddSingleton(new OpenAlexOptions());
        builder.Services.AddSingleton(new ArxivProviderOptions());
        builder.Services.AddSingleton<IHttpDownloader>(sp =>
            new SafeHttpDownloader(sp.GetRequiredService<HttpSecurityOptions>()));
        builder.Services.AddSingleton<ICatalogProvider, ArxivCatalogProvider>();
        builder.Services.AddSingleton<CatalogProviderRegistry>();
        builder.Services.AddSingleton<ArtifactPublisher>();
        builder.Services.AddSingleton<OpenAlexClient>();
        builder.Services.AddSingleton<OpenAlexRetrievalService>();
        builder.Services.AddSingleton(new TorrentEngineOptions());
        builder.Services.AddSingleton<ITorrentEngine>(sp =>
            new MonoTorrentEngine(sp.GetRequiredService<TorrentEngineOptions>()));
        builder.Services.AddSingleton<ManifestCacheService>();
        builder.Services.AddSingleton<TorrentRetrievalService>();

        builder.Services.AddSingleton<GlobalOptions>();
        builder.Services.AddSingleton<SearchCommand>();
        builder.Services.AddSingleton<CatalogListCommand>();
        builder.Services.AddSingleton<CatalogStatusCommand>();
        builder.Services.AddSingleton<CatalogBuildCommand>();
        builder.Services.AddSingleton<CatalogImportCommand>();
        builder.Services.AddSingleton<CatalogRemoveCommand>();
        builder.Services.AddSingleton<CatalogCommand>();
        builder.Services.AddSingleton<IBrowserLauncher, SystemBrowserLauncher>();
        builder.Services.AddSingleton<ServeCommand>();
        builder.Services.AddSingleton<GetCommand>();
        builder.Services.AddSingleton<DoctorCommand>();
        builder.Services.AddSingleton<CompletionsCommand>();
        builder.Services.AddSingleton<ManifestInspectCommand>();
        builder.Services.AddSingleton<ManifestVerifyCommand>();
        builder.Services.AddSingleton<ManifestFetchCommand>();
        builder.Services.AddSingleton<ManifestCommand>();
        builder.Services.AddSingleton<VellumRootCommand>();

        configureServices?.Invoke(builder.Services);

        return builder.Build();
    }

    public static async Task<int> RunAsync(
        string[] args,
        ConsoleStreams? streams = null,
        IEnvironmentProvider? environment = null,
        Action<IServiceCollection>? configureServices = null,
        CancellationToken cancellationToken = default)
    {
        var activeStreams = streams ?? ConsoleStreams.System();
        using var host = BuildHost(activeStreams, environment, configureServices);
        var rootCommand = host.Services.GetRequiredService<VellumRootCommand>();

        var parseResult = rootCommand.Parse(args);
        if (parseResult.Errors.Count > 0)
        {
            foreach (var error in parseResult.Errors)
            {
                activeStreams.Stderr.WriteLine($"error: {error.Message}");
            }

            return CliExitCodes.UsageError;
        }

        var invocationConfig = new InvocationConfiguration
        {
            EnableDefaultExceptionHandler = false,
            Output = activeStreams.Stdout,
            Error = activeStreams.Stderr
        };

        try
        {
            return await parseResult.InvokeAsync(invocationConfig, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            activeStreams.Stderr.WriteLine("error: Operation cancelled.");
            return CliExitCodes.Cancelled;
        }
    }
}
