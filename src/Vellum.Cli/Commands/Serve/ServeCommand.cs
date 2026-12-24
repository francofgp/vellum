using System.CommandLine;
using System.Globalization;
using Vellum.Cli.Infrastructure;
using Vellum.Core.Abstractions;
using Vellum.Core.Catalogs;
using Vellum.Core.Configuration;
using Vellum.Core.Diagnostics;
using Vellum.Core.Federation;
using Vellum.Core.Retrieval;

namespace Vellum.Cli.Commands.Serve;

public sealed class ServeCommand : BaseCommand
{
    public const int DefaultPort = 8743;

    private readonly DoctorService _doctorService;
    private readonly CatalogRepository _catalogRepository;
    private readonly CatalogSearchService _catalogSearchService;
    private readonly OpenAlexRetrievalService _openAlexRetrievalService;
    private readonly TorrentRetrievalService _torrentRetrievalService;
    private readonly IEnvironmentProvider _environment;
    private readonly IBrowserLauncher _browserLauncher;

    private readonly Option<int> _portOption = new("--port")
    {
        DefaultValueFactory = _ => DefaultPort,
        Description = "Loopback TCP port to bind on 127.0.0.1 (0 picks an ephemeral port; default: 8743)."
    };

    private readonly Option<bool> _openOption = new("--open")
    {
        Description = "Open the local Vellum Web UI in the default browser after startup."
    };

    public ServeCommand(
        DoctorService doctorService,
        CatalogRepository catalogRepository,
        CatalogSearchService catalogSearchService,
        OpenAlexRetrievalService openAlexRetrievalService,
        TorrentRetrievalService torrentRetrievalService,
        IEnvironmentProvider environment,
        IBrowserLauncher browserLauncher,
        GlobalOptions globalOptions,
        VellumConfigLoader configLoader,
        ConsoleStreams streams)
        : base(
            "serve",
            "Start the embedded local Web UI & API bound strictly to 127.0.0.1.",
            globalOptions,
            configLoader,
            streams)
    {
        _doctorService = doctorService;
        _catalogRepository = catalogRepository;
        _catalogSearchService = catalogSearchService;
        _openAlexRetrievalService = openAlexRetrievalService;
        _torrentRetrievalService = torrentRetrievalService;
        _environment = environment;
        _browserLauncher = browserLauncher;

        Options.Add(_portOption);
        Options.Add(_openOption);
    }

    protected override async Task<int> ExecuteAsync(
        ParseResult parseResult,
        CommandExecutionContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var port = parseResult.GetValue(_portOption);
        var openBrowser = parseResult.GetValue(_openOption);

        if (port is < 0 or > 65_535)
        {
            throw new VellumUsageException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Port must be between 0 and 65535 (got {0}).",
                    port));
        }

        var deps = new VellumWebServerDependencies
        {
            Config = context.Config,
            Interaction = context.Interaction,
            Environment = _environment,
            DoctorService = _doctorService,
            CatalogRepository = _catalogRepository,
            CatalogSearchService = _catalogSearchService,
            OpenAlexRetrievalService = _openAlexRetrievalService,
            TorrentRetrievalService = _torrentRetrievalService
        };

        // Kestrel initializes lazily strictly here — normal CLI commands never load ASP.NET Core.
        await using var server = await VellumWebServer.StartAsync(port, deps, cancellationToken);

        context.Interaction.WriteStderrLine($"Vellum Web UI listening on {server.BoundUri.AbsoluteUri.TrimEnd('/')} (loopback-only; press Ctrl+C to stop).");
        context.Interaction.WriteVerbose($"Library Directory: {context.Config.LibraryDirectory}");
        context.Interaction.WriteVerbose($"Output Directory: {context.Config.OutputDirectory}");

        if (openBrowser)
        {
            if (!_browserLauncher.TryOpen(server.BoundUri, out var launchError))
            {
                context.Interaction.WriteWarning(
                    $"Could not open browser automatically ({launchError ?? "unknown error"}). Open {server.BoundUri.AbsoluteUri.TrimEnd('/')} manually.");
            }
        }

        await server.WaitForShutdownAsync(cancellationToken);
        await server.StopAsync(CancellationToken.None);
        context.Interaction.WriteStderrLine("Vellum Web UI stopped.");

        return CliExitCodes.Success;
    }
}
