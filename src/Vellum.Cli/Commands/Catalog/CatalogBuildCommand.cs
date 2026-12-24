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

public sealed class CatalogBuildCommand : BaseCommand
{
    private readonly CatalogProviderRegistry _providerRegistry;
    private readonly IEnvironmentProvider _environment;

    private readonly Argument<string> _providerArgument;

    private readonly Option<string?> _sourceOption = new("--source")
    {
        Description = "Path to a local dataset file for offline Catalog build."
    };

    private readonly Option<string?> _nameOption = new("--name")
    {
        Description = "Target Catalog name override ([a-z0-9][a-z0-9_-]{0,63})."
    };

    private readonly Option<int?> _timeoutOption = new("--timeout")
    {
        Description = "Build and download timeout in seconds (defaults to configured timeout_seconds)."
    };

    public CatalogBuildCommand(
        CatalogProviderRegistry providerRegistry,
        IEnvironmentProvider environment,
        GlobalOptions globalOptions,
        VellumConfigLoader configLoader,
        ConsoleStreams streams)
        : base(
            "build",
            BuildCommandDescription(providerRegistry),
            globalOptions,
            configLoader,
            streams)
    {
        _providerRegistry = providerRegistry;
        _environment = environment;

        _providerArgument = new Argument<string>("provider")
        {
            Description = BuildProviderArgumentDescription(providerRegistry)
        };

        Arguments.Add(_providerArgument);
        Options.Add(_sourceOption);
        Options.Add(_nameOption);
        Options.Add(_timeoutOption);
    }

    protected override async Task<int> ExecuteAsync(
        ParseResult parseResult,
        CommandExecutionContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var rawProviderName = parseResult.GetValue(_providerArgument);
        var provider = _providerRegistry.Resolve(rawProviderName);

        var rawNameOverride = parseResult.GetValue(_nameOption);
        string? validatedNameOverride = null;
        if (rawNameOverride is not null)
        {
            validatedNameOverride = CatalogNameValidator.Validate(rawNameOverride);
        }

        var rawSourceOverride = parseResult.GetValue(_sourceOption);
        string? resolvedSourcePath = null;
        if (rawSourceOverride is not null)
        {
            if (string.IsNullOrWhiteSpace(rawSourceOverride))
            {
                throw new VellumUsageException("Source dataset file path must not be empty.");
            }

            resolvedSourcePath = Path.GetFullPath(rawSourceOverride, _environment.CurrentDirectory);
        }

        var timeoutOverride = parseResult.GetValue(_timeoutOption);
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
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        var request = new CatalogBuildRequest(
            LibraryDirectory: context.Config.LibraryDirectory,
            CatalogNameOverride: validatedNameOverride,
            SourcePathOverride: resolvedSourcePath,
            SourceUrlOverride: null,
            MaxDownloadBytes: CatalogBuildRequest.DefaultMaxDownloadBytes,
            Progress: new SynchronousProgress(context.Interaction.WriteStderrLine));

        CatalogImportResult result;
        try
        {
            result = await provider.BuildAsync(request, timeoutCts.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new VellumOperationalException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Catalog build for provider '{0}' timed out after {1:0.#} seconds.",
                    provider.Name,
                    timeout.TotalSeconds),
                ex);
        }

        if (result.RowsSkipped > 0)
        {
            context.Interaction.WriteWarning(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Skipped {0} row(s) missing a non-empty Work title.",
                    result.RowsSkipped));
        }

        if (context.Config.Format == OutputFormat.Json)
        {
            var json = JsonSerializer.Serialize(result, VellumJsonContext.Default.CatalogImportResult);
            context.Interaction.WriteStdoutLine(json);
            return CliExitCodes.Success;
        }

        IReadOnlyList<IReadOnlyList<string>> rows =
        [
            ["Catalog", result.Catalog.Name],
            ["Provider", result.Catalog.Provider],
            ["Schema Version", result.Catalog.SchemaVersion],
            ["Rows Read", result.RowsRead.ToString(CultureInfo.InvariantCulture)],
            ["Works Imported", result.WorksImported.ToString(CultureInfo.InvariantCulture)],
            ["Rows Skipped", result.RowsSkipped.ToString(CultureInfo.InvariantCulture)],
            ["Size", ByteSizeFormatter.FormatWithExactBytes(result.Catalog.SizeBytes)],
            ["Duration", string.Create(CultureInfo.InvariantCulture, $"{result.DurationMs} ms")],
            ["Source SHA-256", result.Catalog.SourceSha256 ?? "(none)"],
            ["Path", result.Catalog.DatabasePath]
        ];

        context.Interaction.WriteTable(["Field", "Value"], rows);
        return CliExitCodes.Success;
    }

    private static string BuildCommandDescription(CatalogProviderRegistry registry)
    {
        var providers = registry.GetAll();
        if (providers.Count == 0)
        {
            return "Build a local Catalog from a built-in Catalog Provider.";
        }

        var names = string.Join(", ", providers.Select(static p => p.Name));
        return $"Build a local Catalog from a built-in Catalog Provider (available: {names}).";
    }

    private static string BuildProviderArgumentDescription(CatalogProviderRegistry registry)
    {
        var providers = registry.GetAll();
        if (providers.Count == 0)
        {
            return "Built-in Catalog Provider name.";
        }

        var names = string.Join(", ", providers.Select(static p => p.Name));
        return $"Built-in Catalog Provider name (available: {names}).";
    }

    private sealed class SynchronousProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }
}
