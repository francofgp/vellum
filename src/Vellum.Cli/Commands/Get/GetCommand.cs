using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Vellum.Cli.Infrastructure;
using Vellum.Core.Abstractions;
using Vellum.Core.Configuration;
using Vellum.Core.Federation;
using Vellum.Core.Manifests;
using Vellum.Core.Query;
using Vellum.Core.Retrieval;
using Vellum.Core.Serialization;

namespace Vellum.Cli.Commands.Retrieval;

public sealed class GetCommand : BaseCommand
{
    private readonly OpenAlexRetrievalService _openAlexRetrievalService;
    private readonly TorrentRetrievalService _torrentRetrievalService;
    private readonly CatalogSearchService _catalogSearchService;
    private readonly IEnvironmentProvider _environment;

    private readonly Argument<string?> _identifierArgument = new("identifier")
    {
        Arity = ArgumentArity.ZeroOrOne,
        Description = "Work Identifier to retrieve (DOI, ISBN, arXiv ID, content hash, or Catalog external ID)."
    };

    private readonly Option<bool> _openAccessOption = new("--oa")
    {
        Description = "Retrieve an Open Access PDF Artifact by DOI via OpenAlex (resolving Identifier in local Catalogs if needed)."
    };

    private readonly Option<string?> _manifestOption = new("--manifest")
    {
        Description = "Path to a local .torrent Manifest or a magnet:? URI for selective BitTorrent Retrieval."
    };

    private readonly Option<string?> _fileOption = new("--file")
    {
        Description = "Selected Artifact index (0-based) or relative path / unique file name within the Manifest."
    };

    private readonly Option<bool> _peersOption = new("--peers")
    {
        Description = "Authorize peer-to-peer BitTorrent Retrieval for a Catalog-linked Manifest (exposes your public IP address)."
    };

    private readonly Option<string?> _expectedHashOption = new("--hash")
    {
        Description = "Expected Artifact content hash (MD5, SHA-1, or SHA-256 hex) to verify before publication."
    };

    private readonly Option<string?> _outOption = new("--out")
    {
        Description = "Output directory for the published Artifact (defaults to configured output_dir)."
    };

    private readonly Option<bool> _forceOption = new("--force")
    {
        Description = "Overwrite an existing Artifact at the destination path."
    };

    private readonly Option<int?> _timeoutOption = new("--timeout")
    {
        Description = "Retrieval timeout in seconds (defaults to configured timeout_seconds)."
    };

    public GetCommand(
        OpenAlexRetrievalService openAlexRetrievalService,
        TorrentRetrievalService torrentRetrievalService,
        CatalogSearchService catalogSearchService,
        IEnvironmentProvider environment,
        GlobalOptions globalOptions,
        VellumConfigLoader configLoader,
        ConsoleStreams streams)
        : base(
            "get",
            "Perform an explicit, verified Retrieval of an Artifact by Work Identifier or Manifest.",
            globalOptions,
            configLoader,
            streams)
    {
        _openAlexRetrievalService = openAlexRetrievalService;
        _torrentRetrievalService = torrentRetrievalService;
        _catalogSearchService = catalogSearchService;
        _environment = environment;

        Arguments.Add(_identifierArgument);
        Options.Add(_openAccessOption);
        Options.Add(_manifestOption);
        Options.Add(_fileOption);
        Options.Add(_peersOption);
        Options.Add(_expectedHashOption);
        Options.Add(_outOption);
        Options.Add(_forceOption);
        Options.Add(_timeoutOption);
    }

    protected override async Task<int> ExecuteAsync(
        ParseResult parseResult,
        CommandExecutionContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var identifier = parseResult.GetValue(_identifierArgument);
        var openAccess = parseResult.GetValue(_openAccessOption);
        var manifestArg = parseResult.GetValue(_manifestOption);
        var fileArg = parseResult.GetValue(_fileOption);
        var peers = parseResult.GetValue(_peersOption);
        var expectedHashArg = parseResult.GetValue(_expectedHashOption);
        var outOverride = parseResult.GetValue(_outOption);
        var force = parseResult.GetValue(_forceOption);
        var timeoutOverride = parseResult.GetValue(_timeoutOption);

        var hasManifestArg = !string.IsNullOrWhiteSpace(manifestArg);

        if (openAccess && hasManifestArg)
        {
            throw new VellumUsageException("Options --oa and --manifest cannot be used together.");
        }

        if (openAccess && !string.IsNullOrWhiteSpace(fileArg))
        {
            throw new VellumUsageException("Option --file is only valid for BitTorrent Manifest Retrieval.");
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

        var timeout = TimeSpan.FromSeconds(timeoutSeconds);
        var outputDirectory = string.IsNullOrWhiteSpace(outOverride)
            ? context.Config.OutputDirectory
            : Path.GetFullPath(outOverride, _environment.CurrentDirectory);

        RetrievalResult result;
        if (openAccess)
        {
            result = await ExecuteOpenAccessRetrievalAsync(
                identifier,
                outputDirectory,
                force,
                timeout,
                context,
                cancellationToken);
        }
        else if (hasManifestArg)
        {
            result = await ExecuteDirectManifestRetrievalAsync(
                identifier,
                manifestArg!,
                fileArg,
                expectedHashArg,
                outputDirectory,
                force,
                timeout,
                context,
                cancellationToken);
        }
        else
        {
            result = await ExecuteCatalogLinkedRetrievalAsync(
                identifier,
                fileArg,
                peers,
                expectedHashArg,
                outputDirectory,
                force,
                timeout,
                context,
                cancellationToken);
        }

        RenderResult(result, context);
        return CliExitCodes.Success;
    }

    private async Task<RetrievalResult> ExecuteOpenAccessRetrievalAsync(
        string? rawIdentifier,
        string outputDirectory,
        bool force,
        TimeSpan timeout,
        CommandExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(rawIdentifier))
        {
            throw new VellumUsageException("Work Identifier cannot be empty.");
        }

        var identifier = rawIdentifier.Trim();
        var effectiveDoi = identifier;

        if (!IdentifierDetector.TryDetectDoi(identifier, out _))
        {
            var hits = await TryLookupCatalogWorksAsync(
                context.Config.LibraryDirectory,
                identifier,
                cancellationToken);

            var hitWithDoi = hits.FirstOrDefault(static h => !string.IsNullOrWhiteSpace(h.Doi));
            if (hitWithDoi is not null)
            {
                effectiveDoi = hitWithDoi.Doi!;
                context.Interaction.WriteStderrLine(
                    $"Resolved Identifier '{identifier}' to DOI '{effectiveDoi}' from Catalog '{hitWithDoi.Catalog}'.");
            }
            else if (hits.Count > 0)
            {
                throw new VellumOperationalException(
                    $"Work '{hits[0].Title}' (Identifier '{identifier}') found in Catalog '{hits[0].Catalog}' does not have a DOI for Open Access Retrieval.");
            }
        }

        var request = new OpenAlexRetrievalRequest(
            Identifier: effectiveDoi,
            OutputDirectory: outputDirectory,
            MaxBytes: context.Config.MaxOpenAccessBytes,
            Force: force,
            Timeout: timeout);

        return await _openAlexRetrievalService.RetrieveAsync(
            request,
            reportProgress: context.Interaction.WriteStderrLine,
            cancellationToken: cancellationToken);
    }

    private async Task<RetrievalResult> ExecuteDirectManifestRetrievalAsync(
        string? rawIdentifier,
        string rawManifest,
        string? rawFileSelection,
        string? rawExpectedHash,
        string outputDirectory,
        bool force,
        TimeSpan timeout,
        CommandExecutionContext context,
        CancellationToken cancellationToken)
    {
        SearchHit? matchedWork = null;
        WorkManifestLink? linkedManifest = null;

        if (!string.IsNullOrWhiteSpace(rawIdentifier))
        {
            var hits = await TryLookupCatalogWorksAsync(
                context.Config.LibraryDirectory,
                rawIdentifier.Trim(),
                cancellationToken);

            if (hits.Count > 0)
            {
                matchedWork = hits.FirstOrDefault(static h => WorkManifestLink.TryExtract(h.MetadataJson) is not null)
                    ?? hits[0];
                linkedManifest = WorkManifestLink.TryExtract(matchedWork.MetadataJson);
                context.Interaction.WriteVerbose(
                    $"Matched Identifier '{rawIdentifier.Trim()}' to Work '{matchedWork.Title}' in Catalog '{matchedWork.Catalog}'.");
            }
        }

        var selection = !string.IsNullOrWhiteSpace(rawFileSelection)
            ? ManifestFileSelector.ParseSelectionArgument(rawFileSelection)
            : linkedManifest is { HasFileSelection: true }
                ? new TorrentFileSelection(linkedManifest.FileIndex, linkedManifest.FileName)
                : new TorrentFileSelection(null, null);

        var expectedHash = !string.IsNullOrWhiteSpace(rawExpectedHash)
            ? rawExpectedHash.Trim()
            : matchedWork?.ContentHash;

        string? manifestPath = null;
        string? magnetUri = null;
        if (MagnetUriParser.IsMagnetUri(rawManifest))
        {
            magnetUri = rawManifest.Trim();
        }
        else
        {
            manifestPath = ResolveLocalManifestPath(rawManifest, context.Config.LibraryDirectory);
        }

        var request = new TorrentRetrievalRequest(
            ManifestPath: manifestPath,
            MagnetUri: magnetUri,
            Selection: selection,
            OutputDirectory: outputDirectory,
            Force: force,
            Timeout: timeout,
            Identifier: rawIdentifier?.Trim(),
            WorkTitle: matchedWork?.Title,
            ExpectedContentHash: expectedHash);

        return await _torrentRetrievalService.RetrieveAsync(request, context.Interaction, cancellationToken);
    }

    private async Task<RetrievalResult> ExecuteCatalogLinkedRetrievalAsync(
        string? rawIdentifier,
        string? rawFileSelection,
        bool peers,
        string? rawExpectedHash,
        string outputDirectory,
        bool force,
        TimeSpan timeout,
        CommandExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(rawIdentifier))
        {
            throw new VellumUsageException(
                "Specify a Work Identifier or --manifest <path|magnet>. Pass --oa for Open Access PDF Retrieval or --manifest <path|magnet> [--file <index|name>] for selective BitTorrent Retrieval.");
        }

        var identifier = rawIdentifier.Trim();
        var hits = await TryLookupCatalogWorksAsync(
            context.Config.LibraryDirectory,
            identifier,
            cancellationToken);

        SearchHit? linkedHit = null;
        WorkManifestLink? link = null;
        foreach (var hit in hits)
        {
            var extracted = WorkManifestLink.TryExtract(hit.MetadataJson);
            if (extracted is { HasManifestReference: true })
            {
                linkedHit = hit;
                link = extracted;
                break;
            }
        }

        if (linkedHit is not null && link is not null)
        {
            if (!peers)
            {
                var oaHint = !string.IsNullOrWhiteSpace(linkedHit.Doi)
                    ? " or --oa for Open Access PDF Retrieval"
                    : string.Empty;
                throw new VellumUsageException(
                    $"Work '{linkedHit.Title}' in Catalog '{linkedHit.Catalog}' has a linked BitTorrent Manifest. Pass --peers to authorize selective BitTorrent Retrieval{oaHint} (warning: BitTorrent swarms expose your public IP address).");
            }

            var (manifestPath, magnetUri) = ResolveLinkedManifestSource(link, context.Config.LibraryDirectory);

            var selection = !string.IsNullOrWhiteSpace(rawFileSelection)
                ? ManifestFileSelector.ParseSelectionArgument(rawFileSelection)
                : link.HasFileSelection
                    ? new TorrentFileSelection(link.FileIndex, link.FileName)
                    : new TorrentFileSelection(null, null);

            var expectedHash = !string.IsNullOrWhiteSpace(rawExpectedHash)
                ? rawExpectedHash.Trim()
                : linkedHit.ContentHash;

            context.Interaction.WriteStderrLine(
                $"Resolved Identifier '{identifier}' to Work '{linkedHit.Title}' in Catalog '{linkedHit.Catalog}'.");

            var request = new TorrentRetrievalRequest(
                ManifestPath: manifestPath,
                MagnetUri: magnetUri,
                Selection: selection,
                OutputDirectory: outputDirectory,
                Force: force,
                Timeout: timeout,
                Identifier: identifier,
                WorkTitle: linkedHit.Title,
                ExpectedContentHash: expectedHash);

            return await _torrentRetrievalService.RetrieveAsync(request, context.Interaction, cancellationToken);
        }

        if (peers)
        {
            throw new VellumUsageException(
                $"No Catalog Work with a linked BitTorrent Manifest matched Identifier '{identifier}'. Pass --manifest <path|magnet> [--file <index|name>] for direct selective BitTorrent Retrieval.");
        }

        throw new VellumUsageException(
            "Specify a Retrieval mode. Pass --oa to retrieve an Open Access PDF Artifact by DOI via OpenAlex, or --manifest <path|magnet> [--file <index|name>] for selective BitTorrent Retrieval.");
    }

    private (string? ManifestPath, string? MagnetUri) ResolveLinkedManifestSource(
        WorkManifestLink link,
        string libraryDirectory)
    {
        if (!string.IsNullOrWhiteSpace(link.ManifestPathOrMagnet))
        {
            var raw = link.ManifestPathOrMagnet.Trim();
            if (MagnetUriParser.IsMagnetUri(raw))
            {
                return (null, raw);
            }

            return (ResolveLocalManifestPath(raw, libraryDirectory), null);
        }

        if (!string.IsNullOrWhiteSpace(link.InfoHashHex))
        {
            if (ManifestCacheService.TryGetExistingCachedManifestPath(
                libraryDirectory,
                link.InfoHashHex,
                out var cachedPath))
            {
                return (cachedPath, null);
            }

            var normalized = ManifestParser.NormalizeInfoHashHex(link.InfoHashHex);
            throw new VellumOperationalException(
                $"Linked Manifest '{normalized}' is not cached in Library Directory '{libraryDirectory}'. Fetch it first with 'vellum manifest fetch magnet:?xt=urn:btih:{normalized} --peers' or pass --manifest <path|magnet>.");
        }

        throw new VellumUsageException(
            "Linked Work metadata does not contain a Manifest path, magnet URI, or infohash.");
    }

    private string ResolveLocalManifestPath(string rawPath, string libraryDirectory)
    {
        var trimmed = rawPath.Trim();
        var directPath = Path.GetFullPath(trimmed, _environment.CurrentDirectory);
        if (File.Exists(directPath) || Path.IsPathRooted(trimmed))
        {
            return directPath;
        }

        var manifestsDir = ManifestCacheService.GetManifestsDirectory(libraryDirectory);
        var cachedCandidate = Path.GetFullPath(trimmed, manifestsDir);
        if (File.Exists(cachedCandidate))
        {
            return cachedCandidate;
        }

        return directPath;
    }

    private async Task<IReadOnlyList<SearchHit>> TryLookupCatalogWorksAsync(
        string libraryDirectory,
        string identifier,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(libraryDirectory) || !Directory.Exists(libraryDirectory))
        {
            return [];
        }

        return await _catalogSearchService.FindWorkByIdentifierAsync(
            libraryDirectory,
            identifier,
            cancellationToken);
    }

    private static void RenderResult(RetrievalResult result, CommandExecutionContext context)
    {
        if (context.Config.Format == OutputFormat.Json)
        {
            var json = JsonSerializer.Serialize(result, VellumJsonContext.Default.RetrievalResult);
            context.Interaction.WriteStdoutLine(json);
            return;
        }

        var rows = new List<IReadOnlyList<string>>
        {
            new[] { "Identifier", result.Identifier },
            new[] { "Provider", result.Provider },
            new[] { "Artifact", result.ArtifactPath },
            new[] { "Size (bytes)", result.SizeBytes.ToString(CultureInfo.InvariantCulture) },
            new[] { "SHA-256", result.Sha256 },
            new[] { "Origin URL", result.OriginUrl },
            new[] { "Verified", result.Verified ? "yes" : "no" }
        };

        if (!string.IsNullOrWhiteSpace(result.Title))
        {
            rows.Insert(1, ["Title", result.Title]);
        }

        if (!string.IsNullOrWhiteSpace(result.InfoHash))
        {
            rows.Add(["InfoHash", result.InfoHash]);
        }

        if (!string.IsNullOrWhiteSpace(result.ManifestRelativePath))
        {
            var fileLabel = result.ManifestFileIndex.HasValue
                ? string.Create(CultureInfo.InvariantCulture, $"[{result.ManifestFileIndex.Value}] {result.ManifestRelativePath}")
                : result.ManifestRelativePath;
            rows.Add(["Manifest File", fileLabel]);
        }

        if (!string.IsNullOrWhiteSpace(result.ExpectedHash))
        {
            rows.Add(["Expected Hash", result.ExpectedHash]);
        }

        context.Interaction.WriteTable(["Field", "Value"], rows);
    }
}
