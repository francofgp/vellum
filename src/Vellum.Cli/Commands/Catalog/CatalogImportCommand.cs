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

public sealed class CatalogImportCommand : BaseCommand
{
    private readonly GenericCatalogImporter _importer;
    private readonly IEnvironmentProvider _environment;

    private readonly Argument<string> _fileArgument = new("file")
    {
        Description = "Path to the local .parquet, .jsonl, .jsonl.gz, .ndjson, .ndjson.gz, .csv, or .csv.gz dataset."
    };

    private readonly Option<string> _nameOption = new("--name")
    {
        Description = "Target Catalog name ([a-z0-9][a-z0-9_-]{0,63}).",
        Required = true
    };

    private readonly Option<string?> _colTitleOption = new("--col-title")
    {
        Description = "Explicit column name for Work title."
    };

    private readonly Option<string?> _colAuthorsOption = new("--col-authors")
    {
        Description = "Explicit column name for Work authors."
    };

    private readonly Option<string?> _colYearOption = new("--col-year")
    {
        Description = "Explicit column name for publication year."
    };

    private readonly Option<string?> _colDoiOption = new("--col-doi")
    {
        Description = "Explicit column name for DOI Identifier."
    };

    private readonly Option<string?> _colIsbnOption = new("--col-isbn")
    {
        Description = "Explicit column name for ISBN Identifier."
    };

    private readonly Option<string?> _colIdOption = new("--col-id")
    {
        Description = "Explicit column name for external Work Identifier."
    };

    private readonly Option<string?> _colLanguageOption = new("--col-language")
    {
        Description = "Explicit column name for Work language."
    };

    private readonly Option<string?> _colFormatOption = new("--col-format")
    {
        Description = "Explicit column name for Artifact format."
    };

    private readonly Option<string?> _colHashOption = new("--col-hash")
    {
        Description = "Explicit column name for content hash Identifier."
    };

    private readonly Option<string?> _mappingOption = new("--mapping")
    {
        Description = "Path to a JSON column mapping file."
    };

    private readonly Option<bool> _keepExtraOption = new("--keep-extra")
    {
        Description = "Preserve unmapped non-empty columns in metadata_json."
    };

    public CatalogImportCommand(
        GenericCatalogImporter importer,
        IEnvironmentProvider environment,
        GlobalOptions globalOptions,
        VellumConfigLoader configLoader,
        ConsoleStreams streams)
        : base(
            "import",
            "Import a local Parquet, JSONL, or CSV dataset into a named Catalog.",
            globalOptions,
            configLoader,
            streams)
    {
        _importer = importer;
        _environment = environment;

        Arguments.Add(_fileArgument);
        Options.Add(_nameOption);
        Options.Add(_colTitleOption);
        Options.Add(_colAuthorsOption);
        Options.Add(_colYearOption);
        Options.Add(_colDoiOption);
        Options.Add(_colIsbnOption);
        Options.Add(_colIdOption);
        Options.Add(_colLanguageOption);
        Options.Add(_colFormatOption);
        Options.Add(_colHashOption);
        Options.Add(_mappingOption);
        Options.Add(_keepExtraOption);
    }

    protected override async Task<int> ExecuteAsync(
        ParseResult parseResult,
        CommandExecutionContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var rawFilePath = parseResult.GetValue(_fileArgument);
        if (string.IsNullOrWhiteSpace(rawFilePath))
        {
            throw new VellumUsageException("Dataset file path must not be empty.");
        }

        var rawCatalogName = parseResult.GetValue(_nameOption);
        var catalogName = CatalogNameValidator.Validate(rawCatalogName);

        var sourceFilePath = Path.GetFullPath(rawFilePath, _environment.CurrentDirectory);

        ColumnMappingOverrides? fileOverrides = null;
        var rawMappingPath = parseResult.GetValue(_mappingOption);
        if (!string.IsNullOrWhiteSpace(rawMappingPath))
        {
            var mappingFullPath = Path.GetFullPath(rawMappingPath, _environment.CurrentDirectory);
            context.Interaction.WriteVerbose($"Loading column mapping from {mappingFullPath}");
            fileOverrides = ColumnMappingLoader.LoadFromFile(mappingFullPath);
        }

        var cliOverrides = new ColumnMappingOverrides
        {
            Title = parseResult.GetValue(_colTitleOption),
            Authors = parseResult.GetValue(_colAuthorsOption),
            Year = parseResult.GetValue(_colYearOption),
            Doi = parseResult.GetValue(_colDoiOption),
            Isbn = parseResult.GetValue(_colIsbnOption),
            ExternalId = parseResult.GetValue(_colIdOption),
            Language = parseResult.GetValue(_colLanguageOption),
            Format = parseResult.GetValue(_colFormatOption),
            ContentHash = parseResult.GetValue(_colHashOption)
        };

        var effectiveOverrides = fileOverrides is null
            ? cliOverrides
            : fileOverrides.MergeWith(cliOverrides);

        var request = new CatalogImportRequest
        {
            LibraryDirectory = context.Config.LibraryDirectory,
            CatalogName = catalogName,
            SourceFilePath = sourceFilePath,
            ColumnOverrides = effectiveOverrides,
            KeepExtra = parseResult.GetValue(_keepExtraOption)
        };

        var result = await _importer.ImportAsync(
            request,
            reportProgress: context.Interaction.WriteStderrLine,
            cancellationToken: cancellationToken);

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
}
