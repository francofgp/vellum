using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Vellum.Cli.Infrastructure;
using Vellum.Core.Abstractions;
using Vellum.Core.Configuration;
using Vellum.Core.Manifests;
using Vellum.Core.Serialization;

namespace Vellum.Cli.Commands.Manifest;

public sealed class ManifestInspectCommand : BaseCommand
{
    private readonly IEnvironmentProvider _environment;
    private readonly Argument<string> _fileArgument = new("file")
    {
        Description = "Path to the local Manifest file."
    };

    public ManifestInspectCommand(
        IEnvironmentProvider environment,
        GlobalOptions globalOptions,
        VellumConfigLoader configLoader,
        ConsoleStreams streams)
        : base(
            "inspect",
            "Inspect a Manifest offline and list its files.",
            globalOptions,
            configLoader,
            streams)
    {
        _environment = environment;
        Arguments.Add(_fileArgument);
    }

    protected override async Task<int> ExecuteAsync(
        ParseResult parseResult,
        CommandExecutionContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var rawPath = parseResult.GetValue(_fileArgument);
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            throw new VellumUsageException("Manifest file path must not be empty.");
        }

        var fullPath = Path.GetFullPath(rawPath, _environment.CurrentDirectory);
        context.Interaction.WriteVerbose($"Inspecting Manifest offline: {fullPath}");

        var manifest = await ManifestParser.ParseFileAsync(fullPath, cancellationToken);

        if (context.Config.Format == OutputFormat.Json)
        {
            var json = JsonSerializer.Serialize(manifest, VellumJsonContext.Default.TorrentManifest);
            context.Interaction.WriteStdoutLine(json);
            return CliExitCodes.Success;
        }

        IReadOnlyList<IReadOnlyList<string>> summaryRows =
        [
            ["Name", manifest.Name],
            ["InfoHash", manifest.InfoHashHex],
            ["Layout", manifest.IsSingleFile ? "Single-file" : "Multi-file"],
            ["Piece Length", ByteSizeFormatter.FormatWithExactBytes(manifest.PieceLength)],
            ["Total Size", ByteSizeFormatter.FormatWithExactBytes(manifest.TotalLengthBytes)],
            ["Files", manifest.Files.Count.ToString(CultureInfo.InvariantCulture)],
            ["Trackers", manifest.Trackers.Count == 0 ? "(none)" : string.Join(", ", manifest.Trackers)]
        ];

        context.Interaction.WriteTable(["Field", "Value"], summaryRows);

        var fileRows = manifest.Files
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
