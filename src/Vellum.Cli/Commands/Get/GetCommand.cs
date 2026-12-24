using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Vellum.Cli.Infrastructure;
using Vellum.Core.Abstractions;
using Vellum.Core.Configuration;
using Vellum.Core.Retrieval;
using Vellum.Core.Serialization;

namespace Vellum.Cli.Commands.Retrieval;

public sealed class GetCommand : BaseCommand
{
    private readonly OpenAlexRetrievalService _openAlexRetrievalService;
    private readonly IEnvironmentProvider _environment;

    private readonly Argument<string> _identifierArgument = new("identifier")
    {
        Description = "Work Identifier to retrieve (for example a DOI)."
    };

    private readonly Option<bool> _openAccessOption = new("--oa")
    {
        Description = "Retrieve an Open Access PDF Artifact by DOI via OpenAlex."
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
        IEnvironmentProvider environment,
        GlobalOptions globalOptions,
        VellumConfigLoader configLoader,
        ConsoleStreams streams)
        : base(
            "get",
            "Perform an explicit, verified Retrieval of an Artifact by Work Identifier.",
            globalOptions,
            configLoader,
            streams)
    {
        _openAlexRetrievalService = openAlexRetrievalService;
        _environment = environment;

        Arguments.Add(_identifierArgument);
        Options.Add(_openAccessOption);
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
        var outOverride = parseResult.GetValue(_outOption);
        var force = parseResult.GetValue(_forceOption);
        var timeoutOverride = parseResult.GetValue(_timeoutOption);

        if (!openAccess)
        {
            throw new VellumUsageException(
                "Specify a Retrieval mode. Pass --oa to retrieve an Open Access PDF Artifact by DOI via OpenAlex.");
        }

        if (string.IsNullOrWhiteSpace(identifier))
        {
            throw new VellumUsageException("Work Identifier cannot be empty.");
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

        var outputDirectory = string.IsNullOrWhiteSpace(outOverride)
            ? context.Config.OutputDirectory
            : Path.GetFullPath(outOverride, _environment.CurrentDirectory);

        var request = new OpenAlexRetrievalRequest(
            Identifier: identifier,
            OutputDirectory: outputDirectory,
            MaxBytes: context.Config.MaxOpenAccessBytes,
            Force: force,
            Timeout: TimeSpan.FromSeconds(timeoutSeconds));

        var result = await _openAlexRetrievalService.RetrieveAsync(
            request,
            reportProgress: context.Interaction.WriteStderrLine,
            cancellationToken: cancellationToken);

        if (context.Config.Format == OutputFormat.Json)
        {
            var json = JsonSerializer.Serialize(result, VellumJsonContext.Default.RetrievalResult);
            context.Interaction.WriteStdoutLine(json);
        }
        else
        {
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

            context.Interaction.WriteTable(["Field", "Value"], rows);
        }

        return CliExitCodes.Success;
    }
}
