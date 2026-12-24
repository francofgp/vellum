using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Vellum.Core.Abstractions;
using Vellum.Core.Catalogs;
using Vellum.Core.Configuration;
using Vellum.Core.Diagnostics;
using Vellum.Core.Federation;
using Vellum.Core.Manifests;
using Vellum.Core.Query;
using Vellum.Core.Retrieval;
using Vellum.Core.Serialization;
using Vellum.Core.Web;

namespace Vellum.Cli.Commands.Serve;

public sealed class VellumWebServerDependencies
{
    public required VellumConfig Config { get; init; }
    public required IInteractionService Interaction { get; init; }
    public required IEnvironmentProvider Environment { get; init; }
    public required DoctorService DoctorService { get; init; }
    public required CatalogRepository CatalogRepository { get; init; }
    public required CatalogSearchService CatalogSearchService { get; init; }
    public required OpenAlexRetrievalService OpenAlexRetrievalService { get; init; }
    public required TorrentRetrievalService TorrentRetrievalService { get; init; }
}

/// <summary>
/// Lazily initialized ASP.NET Core Kestrel server bound strictly to 127.0.0.1.
/// Never constructed during normal CLI command execution.
/// </summary>
public sealed class VellumWebServer : IAsyncDisposable
{
    private const int DefaultSearchLimit = 20;
    private const int MaxSearchLimit = 200;

    private readonly WebApplication _app;
    private int _stopped;

    private VellumWebServer(WebApplication app, Uri boundUri)
    {
        _app = app;
        BoundUri = boundUri;
    }

    public Uri BoundUri { get; }

    public int Port => BoundUri.Port;

    public static async Task<VellumWebServer> StartAsync(
        int port,
        VellumWebServerDependencies deps,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(deps);
        if (port is < 0 or > 65_535)
        {
            throw new VellumUsageException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Port must be between 0 and 65535 (got {0}).",
                    port));
        }

        cancellationToken.ThrowIfCancellationRequested();

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = []
        });

        // Never leak ASP.NET Core startup/request logs onto stdout; route all CLI diagnostics to stderr.
        builder.Logging.ClearProviders();

        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = LocalRequestSecurity.MaxPostBodyBytes;
            options.Listen(IPAddress.Loopback, port);
        });

        var app = builder.Build();

        var boundPort = port;
        string? boundUrlSnapshot = null;

        app.Use(async (ctx, next) =>
        {
            var effectivePort = Volatile.Read(ref boundPort);
            if (effectivePort <= 0)
            {
                effectivePort = ctx.Connection.LocalPort;
            }

            var isApi = ctx.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase);
            LocalRequestSecurity.ApplySecurityHeaders(ctx.Response.Headers, isApi);

            var hostHeader = ctx.Request.Headers.Host.ToString();
            if (!LocalRequestSecurity.IsAllowedHostHeader(hostHeader, effectivePort))
            {
                await WriteJsonErrorAsync(
                    ctx,
                    StatusCodes.Status403Forbidden,
                    "Forbidden: Host header must match the local 127.0.0.1/localhost server binding.",
                    CliExitCodes.OperationalError,
                    ctx.RequestAborted);
                return;
            }

            if (LocalRequestSecurity.IsMutatingMethod(ctx.Request.Method))
            {
                var originHeader = ctx.Request.Headers.Origin.ToString();
                if (!LocalRequestSecurity.IsAllowedSameOrigin(originHeader, effectivePort))
                {
                    await WriteJsonErrorAsync(
                        ctx,
                        StatusCodes.Status403Forbidden,
                        "Forbidden: cross-origin or missing Origin header rejected by local CSRF guard.",
                        CliExitCodes.OperationalError,
                        ctx.RequestAborted);
                    return;
                }

                var fetchSite = ctx.Request.Headers["Sec-Fetch-Site"].ToString();
                if (!LocalRequestSecurity.IsAllowedFetchSite(fetchSite))
                {
                    await WriteJsonErrorAsync(
                        ctx,
                        StatusCodes.Status403Forbidden,
                        "Forbidden: cross-site Sec-Fetch-Site header rejected.",
                        CliExitCodes.OperationalError,
                        ctx.RequestAborted);
                    return;
                }

                if (ctx.Request.ContentLength is > LocalRequestSecurity.MaxPostBodyBytes)
                {
                    await WriteJsonErrorAsync(
                        ctx,
                        StatusCodes.Status413PayloadTooLarge,
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Request body exceeds maximum allowed size of {0} bytes.",
                            LocalRequestSecurity.MaxPostBodyBytes),
                        CliExitCodes.UsageError,
                        ctx.RequestAborted);
                    return;
                }
            }

            await next();
        });

        app.MapGet("/", (HttpContext ctx) => WriteAssetAsync(ctx, EmbeddedWebAssets.IndexHtml));
        app.MapGet("/assets/simple.min.css", (HttpContext ctx) => WriteAssetAsync(ctx, EmbeddedWebAssets.SimpleMinCss));
        app.MapGet("/assets/vellum.css", (HttpContext ctx) => WriteAssetAsync(ctx, EmbeddedWebAssets.VellumCss));
        app.MapGet("/assets/app.js", (HttpContext ctx) => WriteAssetAsync(ctx, EmbeddedWebAssets.AppJs));
        app.MapGet("/licenses/simple-css", (HttpContext ctx) => WriteAssetAsync(ctx, EmbeddedWebAssets.SimpleCssLicense));

        app.MapGet("/api/status", async (HttpContext ctx) =>
        {
            var report = deps.DoctorService.Run(deps.Config);
            var catalogs = BuildCatalogListResult(deps.CatalogRepository, deps.Config.LibraryDirectory);
            var resolvedUrl = Volatile.Read(ref boundUrlSnapshot)
                ?? $"http://127.0.0.1:{ctx.Connection.LocalPort}";

            var response = new WebStatusResponse(
                Healthy: report.Healthy,
                RuntimeVersion: report.RuntimeVersion,
                OperatingSystem: report.OperatingSystem,
                LibraryDirectory: report.LibraryDirectory,
                OutputDirectory: deps.Config.OutputDirectory,
                SqliteVersion: report.SqliteVersion,
                Fts5Available: report.Fts5Available,
                AvailableDiskBytes: report.AvailableDiskBytes,
                CatalogCount: catalogs.CatalogCount,
                TotalWorks: catalogs.TotalWorks,
                TotalSizeBytes: catalogs.TotalSizeBytes,
                BoundUrl: resolvedUrl,
                Checks: report.Checks);

            await WriteJsonAsync(
                ctx,
                StatusCodes.Status200OK,
                response,
                VellumJsonContext.Default.WebStatusResponse,
                ctx.RequestAborted);
        });

        app.MapGet("/api/catalogs", async (HttpContext ctx) =>
        {
            var summary = BuildCatalogListResult(deps.CatalogRepository, deps.Config.LibraryDirectory);
            await WriteJsonAsync(
                ctx,
                StatusCodes.Status200OK,
                summary,
                VellumJsonContext.Default.CatalogListResult,
                ctx.RequestAborted);
        });

        app.MapGet("/api/search", async (HttpContext ctx) =>
        {
            await HandleSearchAsync(ctx, deps);
        });

        app.MapPost("/api/retrieve", async (HttpContext ctx) =>
        {
            await HandleRetrieveAsync(ctx, deps);
        });

        try
        {
            await app.StartAsync(cancellationToken);

            var addresses = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()?
                .Addresses;

            var rawAddress = addresses?.FirstOrDefault()
                ?? throw new VellumOperationalException("Kestrel started without reporting a bound loopback address.");

            var boundUri = new Uri(rawAddress, UriKind.Absolute);
            Volatile.Write(ref boundPort, boundUri.Port);
            Volatile.Write(ref boundUrlSnapshot, $"http://127.0.0.1:{boundUri.Port}");

            return new VellumWebServer(app, new Uri($"http://127.0.0.1:{boundUri.Port}", UriKind.Absolute));
        }
        catch (Exception ex) when (ex is not VellumException and not OperationCanceledException)
        {
            await app.DisposeAsync();
            throw new VellumOperationalException(
                $"Failed to bind Vellum web server on 127.0.0.1:{port}: {ex.Message}",
                ex);
        }
    }

    public async Task WaitForShutdownAsync(CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellationToken.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), tcs);
        using var lifetimeReg = _app.Lifetime.ApplicationStopping.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), tcs);
        await tcs.Task;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        try
        {
            await _app.StopAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None);
        await _app.DisposeAsync();
    }

    private static async Task HandleSearchAsync(HttpContext ctx, VellumWebServerDependencies deps)
    {
        var query = ctx.Request.Query;
        var q = NullIfEmpty(query["q"].ToString());
        var author = NullIfEmpty(query["author"].ToString());
        var title = NullIfEmpty(query["title"].ToString());
        var catalog = NullIfEmpty(query["catalog"].ToString()) ?? CatalogSearchService.AllCatalogsFilter;

        var limit = DefaultSearchLimit;
        var rawLimit = NullIfEmpty(query["limit"].ToString());
        if (rawLimit is not null)
        {
            if (!int.TryParse(rawLimit, NumberStyles.Integer, CultureInfo.InvariantCulture, out limit) ||
                limit <= 0 ||
                limit > MaxSearchLimit)
            {
                await WriteJsonErrorAsync(
                    ctx,
                    StatusCodes.Status400BadRequest,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Query parameter 'limit' must be an integer between 1 and {0}.",
                        MaxSearchLimit),
                    CliExitCodes.UsageError,
                    ctx.RequestAborted);
                return;
            }
        }

        var offset = 0;
        var rawOffset = NullIfEmpty(query["offset"].ToString());
        if (rawOffset is not null)
        {
            if (!int.TryParse(rawOffset, NumberStyles.Integer, CultureInfo.InvariantCulture, out offset) ||
                offset < 0)
            {
                await WriteJsonErrorAsync(
                    ctx,
                    StatusCodes.Status400BadRequest,
                    "Query parameter 'offset' must be zero or a positive integer.",
                    CliExitCodes.UsageError,
                    ctx.RequestAborted);
                return;
            }
        }

        try
        {
            var result = await deps.CatalogSearchService.SearchAsync(
                deps.Config.LibraryDirectory,
                new SearchQuery(
                    Query: q,
                    Author: author,
                    Title: title,
                    Catalog: catalog,
                    Limit: limit,
                    Offset: offset),
                ctx.RequestAborted);

            await WriteJsonAsync(
                ctx,
                StatusCodes.Status200OK,
                result,
                VellumJsonContext.Default.SearchResult,
                ctx.RequestAborted);
        }
        catch (VellumUsageException ex)
        {
            await WriteJsonErrorAsync(ctx, StatusCodes.Status400BadRequest, ex.Message, ex.ExitCode, ctx.RequestAborted);
        }
        catch (VellumIntegrityException ex)
        {
            await WriteJsonErrorAsync(ctx, StatusCodes.Status422UnprocessableEntity, ex.Message, ex.ExitCode, ctx.RequestAborted);
        }
        catch (VellumOperationalException ex)
        {
            await WriteJsonErrorAsync(ctx, StatusCodes.Status500InternalServerError, ex.Message, ex.ExitCode, ctx.RequestAborted);
        }
    }

    private static async Task HandleRetrieveAsync(HttpContext ctx, VellumWebServerDependencies deps)
    {
        WebRetrieveRequest? request;
        try
        {
            var bodyBytes = await ReadBoundedBodyAsync(ctx.Request.Body, LocalRequestSecurity.MaxPostBodyBytes, ctx.RequestAborted);
            if (bodyBytes is null)
            {
                await WriteJsonErrorAsync(
                    ctx,
                    StatusCodes.Status413PayloadTooLarge,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Request body exceeds maximum allowed size of {0} bytes.",
                        LocalRequestSecurity.MaxPostBodyBytes),
                    CliExitCodes.UsageError,
                    ctx.RequestAborted);
                return;
            }

            if (bodyBytes.Length == 0)
            {
                await WriteJsonErrorAsync(
                    ctx,
                    StatusCodes.Status400BadRequest,
                    "Request body must be a JSON object specifying 'mode' ('oa' or 'bittorrent').",
                    CliExitCodes.UsageError,
                    ctx.RequestAborted);
                return;
            }

            request = JsonSerializer.Deserialize(bodyBytes, VellumJsonContext.Default.WebRetrieveRequest);
            if (request is null)
            {
                await WriteJsonErrorAsync(
                    ctx,
                    StatusCodes.Status400BadRequest,
                    "Request body could not be parsed as a retrieval request.",
                    CliExitCodes.UsageError,
                    ctx.RequestAborted);
                return;
            }
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            await WriteJsonErrorAsync(
                ctx,
                StatusCodes.Status413PayloadTooLarge,
                "Request body exceeds maximum allowed size.",
                CliExitCodes.UsageError,
                ctx.RequestAborted);
            return;
        }
        catch (JsonException ex)
        {
            await WriteJsonErrorAsync(
                ctx,
                StatusCodes.Status400BadRequest,
                $"Invalid JSON body: {ex.Message}",
                CliExitCodes.UsageError,
                ctx.RequestAborted);
            return;
        }

        try
        {
            var result = await ExecuteRetrieveAsync(request, deps, ctx.RequestAborted);
            await WriteJsonAsync(
                ctx,
                StatusCodes.Status200OK,
                result,
                VellumJsonContext.Default.RetrievalResult,
                ctx.RequestAborted);
        }
        catch (VellumUsageException ex)
        {
            await WriteJsonErrorAsync(ctx, StatusCodes.Status400BadRequest, ex.Message, ex.ExitCode, ctx.RequestAborted);
        }
        catch (VellumIntegrityException ex)
        {
            await WriteJsonErrorAsync(ctx, StatusCodes.Status422UnprocessableEntity, ex.Message, ex.ExitCode, ctx.RequestAborted);
        }
        catch (VellumOperationalException ex)
        {
            var status = ex.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase)
                ? StatusCodes.Status409Conflict
                : StatusCodes.Status502BadGateway;
            await WriteJsonErrorAsync(ctx, status, ex.Message, ex.ExitCode, ctx.RequestAborted);
        }
    }

    private static async Task<RetrievalResult> ExecuteRetrieveAsync(
        WebRetrieveRequest request,
        VellumWebServerDependencies deps,
        CancellationToken cancellationToken)
    {
        var timeoutSeconds = request.TimeoutSeconds ?? deps.Config.RetrievalTimeoutSeconds;
        if (timeoutSeconds <= 0)
        {
            throw new VellumUsageException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Timeout must be a positive number of seconds (got {0}).",
                    timeoutSeconds));
        }

        var timeout = TimeSpan.FromSeconds(timeoutSeconds);
        var mode = request.Mode?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(mode))
        {
            mode = !string.IsNullOrWhiteSpace(request.Manifest) || request.Peers ? "bittorrent" : "oa";
        }

        // Always publish into the server's configured Output Directory (never arbitrary client-supplied paths).
        var outputDirectory = deps.Config.OutputDirectory;

        if (string.Equals(mode, "oa", StringComparison.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(request.Identifier))
            {
                throw new VellumUsageException("Field 'identifier' is required for Open Access Retrieval.");
            }

            var identifier = request.Identifier.Trim();
            var effectiveDoi = identifier;

            if (!IdentifierDetector.TryDetectDoi(identifier, out _))
            {
                var hits = await TryLookupCatalogWorksAsync(deps, identifier, cancellationToken);
                var hitWithDoi = hits.FirstOrDefault(static h => !string.IsNullOrWhiteSpace(h.Doi));
                if (hitWithDoi is not null)
                {
                    effectiveDoi = hitWithDoi.Doi!;
                }
                else if (hits.Count > 0)
                {
                    throw new VellumOperationalException(
                        $"Work '{hits[0].Title}' found in Catalog '{hits[0].Catalog}' does not have a DOI for Open Access Retrieval.");
                }
            }

            return await deps.OpenAlexRetrievalService.RetrieveAsync(
                new OpenAlexRetrievalRequest(
                    Identifier: effectiveDoi,
                    OutputDirectory: outputDirectory,
                    MaxBytes: deps.Config.MaxOpenAccessBytes,
                    Force: request.Force,
                    Timeout: timeout),
                reportProgress: deps.Interaction.WriteStderrLine,
                cancellationToken: cancellationToken);
        }

        if (string.Equals(mode, "bittorrent", StringComparison.Ordinal))
        {
            return await ExecuteBitTorrentRetrieveAsync(request, deps, outputDirectory, timeout, cancellationToken);
        }

        throw new VellumUsageException(
            $"Unsupported Retrieval mode '{request.Mode}'. Expected 'oa' or 'bittorrent'.");
    }

    private static async Task<RetrievalResult> ExecuteBitTorrentRetrieveAsync(
        WebRetrieveRequest request,
        VellumWebServerDependencies deps,
        string outputDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var hasDirectManifest = !string.IsNullOrWhiteSpace(request.Manifest);
        if (!hasDirectManifest && !request.Peers)
        {
            throw new VellumUsageException(
                "Peer-to-peer BitTorrent Retrieval requires explicit confirmation ('peers': true or explicit 'manifest').");
        }

        SearchHit? matchedWork = null;
        WorkManifestLink? linkedManifest = null;
        if (!string.IsNullOrWhiteSpace(request.Identifier))
        {
            var hits = await TryLookupCatalogWorksAsync(deps, request.Identifier.Trim(), cancellationToken);
            if (hits.Count > 0)
            {
                matchedWork = hits.FirstOrDefault(static h => WorkManifestLink.TryExtract(h.MetadataJson)?.HasManifestReference == true)
                    ?? hits[0];
                linkedManifest = WorkManifestLink.TryExtract(matchedWork.MetadataJson);
            }
        }

        string? manifestPath = null;
        string? magnetUri = null;
        if (hasDirectManifest)
        {
            var rawManifest = request.Manifest!.Trim();
            if (MagnetUriParser.IsMagnetUri(rawManifest))
            {
                magnetUri = rawManifest;
            }
            else
            {
                manifestPath = ResolveLocalManifestPath(rawManifest, deps);
            }
        }
        else if (linkedManifest is { HasManifestReference: true })
        {
            if (!string.IsNullOrWhiteSpace(linkedManifest.ManifestPathOrMagnet))
            {
                var raw = linkedManifest.ManifestPathOrMagnet.Trim();
                if (MagnetUriParser.IsMagnetUri(raw))
                {
                    magnetUri = raw;
                }
                else
                {
                    manifestPath = ResolveLocalManifestPath(raw, deps);
                }
            }
            else if (!string.IsNullOrWhiteSpace(linkedManifest.InfoHashHex))
            {
                if (!ManifestCacheService.TryGetExistingCachedManifestPath(
                    deps.Config.LibraryDirectory,
                    linkedManifest.InfoHashHex,
                    out var cachedPath))
                {
                    var normalized = ManifestParser.NormalizeInfoHashHex(linkedManifest.InfoHashHex);
                    throw new VellumOperationalException(
                        $"Linked Manifest '{normalized}' is not cached in Library Directory. Fetch it first with 'vellum manifest fetch magnet:?xt=urn:btih:{normalized} --peers'.");
                }

                manifestPath = cachedPath;
            }
        }
        else
        {
            throw new VellumUsageException(
                "Provide a 'manifest' (local .torrent path or magnet URI) or an 'identifier' matching a Catalog Work with a linked Manifest.");
        }

        var selection = !string.IsNullOrWhiteSpace(request.File)
            ? ManifestFileSelector.ParseSelectionArgument(request.File)
            : linkedManifest is { HasFileSelection: true }
                ? new TorrentFileSelection(linkedManifest.FileIndex, linkedManifest.FileName)
                : new TorrentFileSelection(null, null);

        var expectedHash = !string.IsNullOrWhiteSpace(request.ExpectedHash)
            ? request.ExpectedHash.Trim()
            : matchedWork?.ContentHash;

        return await deps.TorrentRetrievalService.RetrieveAsync(
            new TorrentRetrievalRequest(
                ManifestPath: manifestPath,
                MagnetUri: magnetUri,
                Selection: selection,
                OutputDirectory: outputDirectory,
                Force: request.Force,
                Timeout: timeout,
                Identifier: request.Identifier?.Trim(),
                WorkTitle: matchedWork?.Title,
                ExpectedContentHash: expectedHash),
            deps.Interaction,
            cancellationToken);
    }

    private static string ResolveLocalManifestPath(string rawPath, VellumWebServerDependencies deps)
    {
        var trimmed = rawPath.Trim();
        var direct = Path.GetFullPath(trimmed, deps.Environment.CurrentDirectory);
        if (File.Exists(direct) || Path.IsPathRooted(trimmed))
        {
            return direct;
        }

        var cached = Path.GetFullPath(trimmed, ManifestCacheService.GetManifestsDirectory(deps.Config.LibraryDirectory));
        return File.Exists(cached) ? cached : direct;
    }

    private static async Task<IReadOnlyList<SearchHit>> TryLookupCatalogWorksAsync(
        VellumWebServerDependencies deps,
        string identifier,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(deps.Config.LibraryDirectory) ||
            !Directory.Exists(deps.Config.LibraryDirectory))
        {
            return [];
        }

        return await deps.CatalogSearchService.FindWorkByIdentifierAsync(
            deps.Config.LibraryDirectory,
            identifier,
            cancellationToken);
    }

    private static async Task<byte[]?> ReadBoundedBodyAsync(
        Stream body,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[4096];
        long total = 0;

        while (true)
        {
            var read = await body.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                return null;
            }

            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    private static Task WriteAssetAsync(HttpContext ctx, EmbeddedWebAsset asset)
    {
        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.ContentType = asset.ContentType;
        ctx.Response.ContentLength = asset.Bytes.Length;
        return ctx.Response.Body.WriteAsync(asset.Bytes, ctx.RequestAborted).AsTask();
    }

    private static async Task WriteJsonAsync<T>(
        HttpContext ctx,
        int statusCode,
        T value,
        JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken)
    {
        ctx.Response.StatusCode = statusCode;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        await JsonSerializer.SerializeAsync(ctx.Response.Body, value, typeInfo, cancellationToken);
    }

    private static Task WriteJsonErrorAsync(
        HttpContext ctx,
        int statusCode,
        string message,
        int exitCode,
        CancellationToken cancellationToken) =>
        WriteJsonAsync(
            ctx,
            statusCode,
            new WebErrorResponse(message, exitCode),
            VellumJsonContext.Default.WebErrorResponse,
            cancellationToken);

    private static CatalogListResult BuildCatalogListResult(
        CatalogRepository repository,
        string libraryDirectory)
    {
        var catalogs = repository.ListCatalogs(libraryDirectory);
        long totalWorks = 0;
        long totalSize = 0;
        foreach (var cat in catalogs)
        {
            totalWorks += cat.WorkCount;
            totalSize += cat.SizeBytes;
        }

        return new CatalogListResult(
            LibraryDirectory: Path.GetFullPath(libraryDirectory),
            CatalogCount: catalogs.Count,
            TotalWorks: totalWorks,
            TotalSizeBytes: totalSize,
            Catalogs: catalogs);
    }

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
