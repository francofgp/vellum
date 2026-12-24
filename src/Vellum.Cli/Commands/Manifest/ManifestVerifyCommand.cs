using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Vellum.Cli.Infrastructure;
using Vellum.Core.Abstractions;
using Vellum.Core.Configuration;
using Vellum.Core.Manifests;
using Vellum.Core.Serialization;

namespace Vellum.Cli.Commands.Manifest;

public sealed class ManifestVerifyCommand : BaseCommand
{
    private readonly IEnvironmentProvider _environment;
    private readonly Argument<string> _fileArgument = new("file")
    {
        Description = "Path to the local Manifest file."
    };

    private readonly Option<string> _infoHashOption = new("--infohash")
    {
        Description = "Expected 40-character hexadecimal SHA-1 infohash.",
        Required = true
    };

    public ManifestVerifyCommand(
        IEnvironmentProvider environment,
        GlobalOptions globalOptions,
        VellumConfigLoader configLoader,
        ConsoleStreams streams)
        : base(
            "verify",
            "Verify a Manifest offline against an expected SHA-1 infohash.",
            globalOptions,
            configLoader,
            streams)
    {
        _environment = environment;
        Arguments.Add(_fileArgument);
        Options.Add(_infoHashOption);
    }

    protected override async Task<int> ExecuteAsync(
        ParseResult parseResult,
        CommandExecutionContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var rawPath = parseResult.GetValue(_fileArgument);
        var rawInfoHash = parseResult.GetValue(_infoHashOption);

        var normalizedExpected = ManifestParser.NormalizeInfoHashHex(rawInfoHash ?? string.Empty);

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            throw new VellumUsageException("Manifest file path must not be empty.");
        }

        var fullPath = Path.GetFullPath(rawPath, _environment.CurrentDirectory);
        context.Interaction.WriteVerbose($"Verifying Manifest offline: {fullPath}");

        var manifest = await ManifestParser.ParseFileAsync(fullPath, cancellationToken);
        ManifestParser.VerifyInfoHash(manifest, normalizedExpected);

        var verification = new ManifestVerificationResult(
            Verified: true,
            InfoHashHex: manifest.InfoHashHex,
            ExpectedInfoHashHex: normalizedExpected,
            Name: manifest.Name,
            FileCount: manifest.Files.Count,
            TotalLengthBytes: manifest.TotalLengthBytes);

        if (context.Config.Format == OutputFormat.Json)
        {
            var json = JsonSerializer.Serialize(verification, VellumJsonContext.Default.ManifestVerificationResult);
            context.Interaction.WriteStdoutLine(json);
            return CliExitCodes.Success;
        }

        IReadOnlyList<IReadOnlyList<string>> rows =
        [
            ["Status", "VERIFIED"],
            ["InfoHash", verification.InfoHashHex],
            ["Name", verification.Name],
            ["Files", verification.FileCount.ToString(CultureInfo.InvariantCulture)],
            ["Total Size", ByteSizeFormatter.FormatWithExactBytes(verification.TotalLengthBytes)]
        ];

        context.Interaction.WriteTable(["Field", "Value"], rows);

        return CliExitCodes.Success;
    }
}
