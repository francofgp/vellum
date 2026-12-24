using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Parquet;
using Parquet.Schema;
using Vellum.Cli.Tests.TestSupport;
using Vellum.Core.Abstractions;
using Vellum.Core.Catalogs;
using Vellum.Core.Catalogs.Providers;
using Vellum.Core.Retrieval;
using Vellum.Core.Serialization;
using Vellum.TestSupport;

namespace Vellum.Cli.Tests;

public sealed class CatalogBuildAndParquetContractTests
{
    [Fact]
    public async Task CatalogImport_ParquetFile_ProducesCleanJsonAndQueryableCatalog()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();

        var parquetPath = Path.Combine(harness.WorkingDirectory, "works.parquet");
        await WriteSyntheticParquetAsync(parquetPath, ct);

        var importRes = await harness.RunAsync(
            ["catalog", "import", "works.parquet", "--name", "parquet-lib", "--keep-extra", "--json"],
            ct);

        Assert.Equal(CliExitCodes.Success, importRes.ExitCode);
        Assert.Contains("Importing Works", importRes.Stderr, StringComparison.Ordinal);

        var imported = JsonSerializer.Deserialize(importRes.Stdout, VellumJsonContext.Default.CatalogImportResult);
        Assert.NotNull(imported);
        Assert.Equal("parquet-lib", imported.Catalog.Name);
        Assert.Equal(GenericCatalogImporter.ProviderName, imported.Catalog.Provider);
        Assert.Equal(2, imported.RowsRead);
        Assert.Equal(2, imported.WorksImported);
        Assert.Equal(0, imported.RowsSkipped);
        Assert.True(File.Exists(imported.Catalog.DatabasePath));

        var listRes = await harness.RunAsync(["catalog", "list", "--json"], ct);
        Assert.Equal(CliExitCodes.Success, listRes.ExitCode);
        Assert.Equal(string.Empty, listRes.Stderr);
        var list = JsonSerializer.Deserialize(listRes.Stdout, VellumJsonContext.Default.CatalogListResult);
        Assert.NotNull(list);
        Assert.Single(list.Catalogs);
        Assert.Equal("parquet-lib", list.Catalogs[0].Name);
    }

    [Fact]
    public async Task CatalogBuild_ArxivWithLocalParquetSource_WorksInJsonAndTableModesWithOptionalNameOverride()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();

        var parquetPath = Path.Combine(harness.WorkingDirectory, "arxiv-local.parquet");
        await WriteSyntheticArxivParquetAsync(parquetPath, ct);

        var jsonRes = await harness.RunAsync(
            ["catalog", "build", "arxiv", "--source", "arxiv-local.parquet", "--json"],
            ct);

        Assert.Equal(CliExitCodes.Success, jsonRes.ExitCode);
        Assert.Contains("Building arXiv Catalog", jsonRes.Stderr, StringComparison.Ordinal);

        var built = JsonSerializer.Deserialize(jsonRes.Stdout, VellumJsonContext.Default.CatalogImportResult);
        Assert.NotNull(built);
        Assert.Equal("arxiv", built.Catalog.Name);
        Assert.Equal(ArxivCatalogProvider.ProviderName, built.Catalog.Provider);
        Assert.Equal(2, built.RowsRead);
        Assert.Equal(2, built.WorksImported);
        Assert.Equal(0, built.RowsSkipped);
        Assert.True(File.Exists(built.Catalog.DatabasePath));

        var tableRes = await harness.RunAsync(
            ["catalog", "build", "arxiv", "--source", parquetPath, "--name", "arxiv-mirror", "--no-color"],
            ct);

        Assert.Equal(CliExitCodes.Success, tableRes.ExitCode);
        Assert.Contains("arxiv-mirror", tableRes.Stdout, StringComparison.Ordinal);
        Assert.Contains("arxiv", tableRes.Stdout, StringComparison.Ordinal);
        Assert.Contains("Works Imported", tableRes.Stdout, StringComparison.Ordinal);
        Assert.NotEmpty(tableRes.Stderr);
    }

    [Fact]
    public async Task CatalogBuild_ArxivRemoteViaLoopbackHttpDiOverride_DownloadsBuildsAndCleansStaging()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();

        var parquetPath = Path.Combine(harness.RootDirectory, "served-arxiv.parquet");
        await WriteSyntheticArxivParquetAsync(parquetPath, ct);
        var parquetBytes = await File.ReadAllBytesAsync(parquetPath, ct);

        await using var server = new LoopbackHttpServer(req =>
        {
            if (req.Target == "/arxiv-snapshot.parquet")
            {
                return new LoopbackResponse(
                    200,
                    "OK",
                    parquetBytes,
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Content-Type"] = "application/octet-stream"
                    });
            }

            return LoopbackHttpServer.NotFound();
        });

        var result = await harness.RunAsync(
            ["catalog", "build", "arxiv", "--json"],
            services =>
            {
                services.AddSingleton(new HttpSecurityOptions(AllowLoopbackForTesting: true, AllowHttpForTesting: true));
                services.AddSingleton(new ArxivProviderOptions { SourceUri = server.Url("/arxiv-snapshot.parquet") });
            },
            ct);

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Contains("Downloading arXiv dataset", result.Stderr, StringComparison.Ordinal);
        Assert.Single(server.Requests);

        var built = JsonSerializer.Deserialize(result.Stdout, VellumJsonContext.Default.CatalogImportResult);
        Assert.NotNull(built);
        Assert.Equal("arxiv", built.Catalog.Name);
        Assert.Equal(ArxivCatalogProvider.ProviderName, built.Catalog.Provider);
        Assert.Equal(2, built.WorksImported);

        var stagingDir = CatalogPaths.GetStagingDirectory(harness.LibraryDirectory);
        if (Directory.Exists(stagingDir))
        {
            Assert.Empty(Directory.GetFiles(stagingDir));
        }
    }

    [Fact]
    public async Task CatalogBuild_UnknownProvider_ReturnsUsageExitCode2WithEmptyStdout()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();

        var result = await harness.RunAsync(["catalog", "build", "nonexistent-provider", "--json"], ct);

        Assert.Equal(CliExitCodes.UsageError, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Contains("Unknown Catalog Provider", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("arxiv", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CatalogBuild_InvalidNameNonPositiveTimeoutAndMissingSource_ReturnExpectedExitCodes()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();

        var badName = await harness.RunAsync(["catalog", "build", "arxiv", "--name", "BadUpper", "--json"], ct);
        Assert.Equal(CliExitCodes.UsageError, badName.ExitCode);
        Assert.Equal(string.Empty, badName.Stdout);

        var badTimeout = await harness.RunAsync(["catalog", "build", "arxiv", "--timeout", "0", "--json"], ct);
        Assert.Equal(CliExitCodes.UsageError, badTimeout.ExitCode);
        Assert.Equal(string.Empty, badTimeout.Stdout);
        Assert.Contains("Timeout", badTimeout.Stderr, StringComparison.Ordinal);

        var missingSource = await harness.RunAsync(["catalog", "build", "arxiv", "--source", "missing.parquet", "--json"], ct);
        Assert.Equal(CliExitCodes.OperationalError, missingSource.ExitCode);
        Assert.Equal(string.Empty, missingSource.Stdout);
        Assert.Contains("not found", missingSource.Stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CatalogListProvidersAndBuildHelpAndCompletions_ExposeArxivProviderAndBuildSubcommand()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();

        var providersJson = await harness.RunAsync(["catalog", "list", "--providers", "--json"], ct);
        Assert.Equal(CliExitCodes.Success, providersJson.ExitCode);
        Assert.Equal(string.Empty, providersJson.Stderr);
        var providerList = JsonSerializer.Deserialize(
            providersJson.Stdout,
            VellumJsonContext.Default.CatalogProviderListResult);
        Assert.NotNull(providerList);
        Assert.Equal(1, providerList.ProviderCount);
        Assert.Equal("arxiv", providerList.Providers[0].Name);

        var providersTable = await harness.RunAsync(["catalog", "list", "--providers", "--no-color"], ct);
        Assert.Equal(CliExitCodes.Success, providersTable.ExitCode);
        Assert.Equal(string.Empty, providersTable.Stderr);
        Assert.Contains("arxiv", providersTable.Stdout, StringComparison.Ordinal);

        var helpRes = await harness.RunAsync(["catalog", "build", "--help"], ct);
        Assert.Equal(CliExitCodes.Success, helpRes.ExitCode);
        Assert.Contains("arxiv", helpRes.Stdout, StringComparison.Ordinal);

        var compRes = await harness.RunAsync(["completions", "bash"], ct);
        Assert.Equal(CliExitCodes.Success, compRes.ExitCode);
        Assert.Contains("build", compRes.Stdout, StringComparison.Ordinal);
    }

    private static async Task WriteSyntheticParquetAsync(string path, CancellationToken ct)
    {
        var idField = new DataField<string>("id");
        var titleField = new DataField<string>("title");
        var authorsField = new DataField<string>("authors", nullable: true);
        var yearField = new DataField<int?>("year");
        var doiField = new DataField<string>("doi", nullable: true);
        var topicField = new DataField<string>("topic", nullable: true);

        var schema = new ParquetSchema(idField, titleField, authorsField, yearField, doiField, topicField);

        await using var fs = File.Create(path);
        await using var writer = await ParquetWriter.CreateAsync(schema, fs, cancellationToken: ct);
        using var rg = writer.CreateRowGroup();

        await rg.WriteAsync(idField, ["p-1", "p-2"]);
        await rg.WriteAsync(titleField, ["On Formally Undecidable Propositions", "Gödel, Escher, Bach"]);
        await rg.WriteAsync(authorsField, ["Kurt Gödel", "Douglas R. Hofstadter"]);
        await rg.WriteAsync(yearField, new ReadOnlyMemory<int?>([1931, 1979]), cancellationToken: ct);
        await rg.WriteAsync(doiField, ["https://doi.org/10.1007/BF01700692", null]);
        await rg.WriteAsync(topicField, ["logic", "cognitive-science"]);
    }

    private static async Task WriteSyntheticArxivParquetAsync(string path, CancellationToken ct)
    {
        var idField = new DataField<string>("id");
        var titleField = new DataField<string>("title");
        var authorsField = new DataField<string>("authors", nullable: true);
        var doiField = new DataField<string>("doi", nullable: true);
        var categoriesField = new DataField<string>("categories", nullable: true);
        var abstractField = new DataField<string>("abstract", nullable: true);

        var schema = new ParquetSchema(idField, titleField, authorsField, doiField, categoriesField, abstractField);

        await using var fs = File.Create(path);
        await using var writer = await ParquetWriter.CreateAsync(schema, fs, cancellationToken: ct);
        using var rg = writer.CreateRowGroup();

        await rg.WriteAsync(idField, ["arXiv:2403.01234", "9801001"]);
        await rg.WriteAsync(titleField, ["Neural Scaling\n  Laws", "Quantum Decoherence Notes"]);
        await rg.WriteAsync(authorsField, ["Alice Smith; Bob Jones", "Carol Lee"]);
        await rg.WriteAsync(doiField, ["10.48550/ARXIV.2403.01234", null]);
        await rg.WriteAsync(categoriesField, ["cs.LG cs.AI", "quant-ph"]);
        await rg.WriteAsync(abstractField, ["Empirical scaling study.", "Decoherence bounds."]);
    }
}
