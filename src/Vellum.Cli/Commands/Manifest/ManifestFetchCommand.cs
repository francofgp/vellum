using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Vellum.Cli.Infrastructure;
using Vellum.Core.Abstractions;
using Vellum.Core.Configuration;
using Vellum.Core.Manifests;
using Vellum.Core.Serialization;

namespace Vellum.Cli.Commands.Manifest;

public sealed class ManifestFetchCommand : BaseCommand
{
    private readonly ManifestCacheService _manifestCacheService;

    private readonly Argument<string> _magnetArgument = new("magnet")
    {
        Description = "BitTorrent magnet URI (magnet:?xt=urn:btih:...) to fetch Manifest metadata for."
    };

    private readonly Option<bool> _peersOption = new("--peers")
    {
        Description = "Explicitly authorize contacting BitTorrent peers via BEP-9 (exposes your public IP address)."
    };

    private readonly Option<int?> _timeoutOption = new("--timeout")
    {
        Description = "Metadata fetch timeout in seconds (defaults to configured timeout_seconds)."
    };

    public ManifestFetchCommand(
        ManifestCacheService manifestCacheService,
        GlobalOptions globalOptions,
        VellumConfigLoader configLoader,
        ConsoleStreams streams)
        : base(
            "fetch",
            "Fetch BEP-9 Manifest metadata from BitTorrent peers and cache it in the Library Directory.",
            globalOptions,
            configLoader,
            streams)
    {
        _manifestCacheService = manifestCacheService;

        Arguments.Add(_magnetArgument);
        Options.Add(_peersOption);
        Options.Add(_timeoutOption);
    }

    protected override async Task<int> ExecuteAsync(
        ParseResult parseResult,
        CommandExecutionContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var magnetUri = parseResult.GetValue(_magnetArgument);
        var peers = parseResult.GetValue(_peersOption);
        var timeoutOverride = parseResult.GetValue(_timeoutOption);

        if (!peers)
        {
            throw new VellumUsageException(
                "Refusing to contact BitTorrent peers without explicit opt-in. Pass --peers to fetch Manifest metadata via BEP-9 (warning: BitTorrent swarms expose your public IP address).");
        }

        if (string.IsNullOrWhiteSpace(magnetUri))
        {
            throw new VellumUsageException("Magnet URI must not be empty.");
        }

        var timeoutSeconds = timeoutOverride ?? context.Config.RetrievalTimeoutSeconds;
        if (timeoutSeconds <= 0)
        {
            throw new VellumUsageException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Timeout must be a positive number of seconds (got {0}).",
                    timeoutSeconds));
        }

        var fetched = await _manifestCacheService.FetchAndCacheAsync(
            context.Config.LibraryDirectory,
            magnetUri,
            TimeSpan.FromSeconds(timeoutSeconds),
            context.Interaction,
            cancellationToken);

        if (context.Config.Format == OutputFormat.Json)
        {
            var json = JsonSerializer.Serialize(fetched, VellumJsonContext.Default.ManifestFetchResult);
            context.Interaction.WriteStdoutLine(json);
            return CliExitCodes.Success;
        }

        IReadOnlyList<IReadOnlyList<string>> summaryRows =
        [
            ["Name", fetched.Name],
            ["InfoHash", fetched.InfoHashHex],
            ["Layout", fetched.IsSingleFile ? "Single-file" : "Multi-file"],
            ["Piece Length", ByteSizeFormatter.FormatWithExactBytes(fetched.PieceLength)],
            ["Total Size", ByteSizeFormatter.FormatWithExactBytes(fetched.TotalLengthBytes)],
            ["Files", fetched.FileCount.ToString(CultureInfo.InvariantCulture)],
            ["Cached Path", fetched.CachedPath],
            ["Trackers", fetched.Trackers.Count == 0 ? "(none)" : string.Join(", ", fetched.Trackers)]
        ];

        context.Interaction.WriteTable(["Field", "Value"], summaryRows);

        var fileRows = fetched.Files
            .Select(static f => (IReadOnlyList<string>)
            [
                f.Index.ToString(CultureInfo.InvariantCulture),
                f.RelativePath,
                ByteSizeFormatter.Format(f.LengthBytes)
            ])
            .ToList();

        context.Interaction.WriteTable(["Index", "Path", "Size"], fileRows);

        return CliExitCodes.Success;
    }
}
