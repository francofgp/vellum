using System.Text;
using System.Text.Json;
using Vellum.Cli.Tests.TestSupport;
using Vellum.Core.Abstractions;
using Vellum.Core.Catalogs;
using Vellum.Core.Serialization;

namespace Vellum.Cli.Tests;

public sealed class CatalogCommandContractTests
{
    [Fact]
    public async Task CatalogList_WhenEmpty_ReturnsEmptyTableAndCleanJson()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();

        var table = await harness.RunAsync(["catalog", "list", "--no-color"], ct);
        Assert.Equal(CliExitCodes.Success, table.ExitCode);
        Assert.Equal(string.Empty, table.Stderr);
        Assert.Contains("No Catalogs installed", table.Stdout, StringComparison.Ordinal);

        var jsonRes = await harness.RunAsync(["catalog", "list", "--json"], ct);
        Assert.Equal(CliExitCodes.Success, jsonRes.ExitCode);
        Assert.Equal(string.Empty, jsonRes.Stderr);

        var list = JsonSerializer.Deserialize(jsonRes.Stdout, VellumJsonContext.Default.CatalogListResult);
        Assert.NotNull(list);
        Assert.Equal(0, list.CatalogCount);
        Assert.Equal(0, list.TotalWorks);
        Assert.Equal(0, list.TotalSizeBytes);
        Assert.Empty(list.Catalogs);
    }

    [Fact]
    public async Task CatalogLifecycle_ImportListStatusRemove_WorksInTableAndJsonModesWithStrictStreamSeparation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();

        var jsonlPath = Path.Combine(harness.WorkingDirectory, "works.jsonl");
        const string jsonl =
            "{\"id\":\"w1\",\"title\":\"Gödel, Escher, Bach\",\"authors\":[\"Douglas R. Hofstadter\"],\"year\":1979,\"isbn\":\"978-0-465-02656-2\"}\n" +
            "{\"id\":\"w2\",\"title\":\"On Formally Undecidable Propositions\",\"authors\":\"Kurt Gödel\",\"year\":1931,\"doi\":\"https://doi.org/10.1007/BF01700692\"}\n" +
            "{\"id\":\"w3\",\"authors\":\"No Title Row\"}\n";
        await File.WriteAllTextAsync(jsonlPath, jsonl, Encoding.UTF8, ct);

        // 1. Import in JSON mode: stdout is pure JSON; progress and skipped-row warning go to stderr.
        var importJson = await harness.RunAsync(
            ["catalog", "import", "works.jsonl", "--name", "logic-classics", "--json"],
            ct);

        Assert.Equal(CliExitCodes.Success, importJson.ExitCode);
        Assert.Contains("Importing Works", importJson.Stderr, StringComparison.Ordinal);
        Assert.Contains("Skipped 1 row", importJson.Stderr, StringComparison.Ordinal);

        var imported = JsonSerializer.Deserialize(importJson.Stdout, VellumJsonContext.Default.CatalogImportResult);
        Assert.NotNull(imported);
        Assert.Equal("logic-classics", imported.Catalog.Name);
        Assert.Equal(GenericCatalogImporter.ProviderName, imported.Catalog.Provider);
        Assert.Equal(CatalogSchema.CurrentSchemaVersion, imported.Catalog.SchemaVersion);
        Assert.Equal(3, imported.RowsRead);
        Assert.Equal(2, imported.WorksImported);
        Assert.Equal(1, imported.RowsSkipped);
        Assert.True(File.Exists(imported.Catalog.DatabasePath));

        // 2. Import a second CSV catalog in table mode with --col-* and --keep-extra.
        var csvPath = Path.Combine(harness.WorkingDirectory, "papers.csv");
        const string csv =
            "headline,writer,pub_date,topic\n" +
            "\"A Mathematical Theory, Revisited\",\"Claude E. Shannon\",1948-07-01,information-theory\n";
        await File.WriteAllTextAsync(csvPath, csv, Encoding.UTF8, ct);

        var importTable = await harness.RunAsync(
            [
                "catalog", "import", csvPath,
                "--name", "comm-papers",
                "--col-title", "headline",
                "--col-authors", "writer",
                "--col-year", "pub_date",
                "--keep-extra",
                "--no-color"
            ],
            ct);

        Assert.Equal(CliExitCodes.Success, importTable.ExitCode);
        Assert.Contains("comm-papers", importTable.Stdout, StringComparison.Ordinal);
        Assert.Contains("Works Imported", importTable.Stdout, StringComparison.Ordinal);
        Assert.NotEmpty(importTable.Stderr);

        // 3. catalog list (table & JSON)
        var listTable = await harness.RunAsync(["catalog", "list", "--no-color"], ct);
        Assert.Equal(CliExitCodes.Success, listTable.ExitCode);
        Assert.Equal(string.Empty, listTable.Stderr);
        Assert.Contains("comm-papers", listTable.Stdout, StringComparison.Ordinal);
        Assert.Contains("logic-classics", listTable.Stdout, StringComparison.Ordinal);

        var listJson = await harness.RunAsync(["catalog", "list", "--format", "json"], ct);
        Assert.Equal(CliExitCodes.Success, listJson.ExitCode);
        Assert.Equal(string.Empty, listJson.Stderr);
        var listResult = JsonSerializer.Deserialize(listJson.Stdout, VellumJsonContext.Default.CatalogListResult);
        Assert.NotNull(listResult);
        Assert.Equal(2, listResult.CatalogCount);
        Assert.Equal(3, listResult.TotalWorks);
        Assert.Equal(["comm-papers", "logic-classics"], listResult.Catalogs.Select(static c => c.Name).ToArray());

        // 4. catalog status (all catalogs + single catalog, table & JSON)
        var statusAllTable = await harness.RunAsync(["catalog", "status", "--no-color"], ct);
        Assert.Equal(CliExitCodes.Success, statusAllTable.ExitCode);
        Assert.Equal(string.Empty, statusAllTable.Stderr);
        Assert.Contains("Total Works", statusAllTable.Stdout, StringComparison.Ordinal);
        Assert.Contains("logic-classics", statusAllTable.Stdout, StringComparison.Ordinal);

        var statusAllJson = await harness.RunAsync(["catalog", "status", "--json"], ct);
        Assert.Equal(CliExitCodes.Success, statusAllJson.ExitCode);
        Assert.Equal(string.Empty, statusAllJson.Stderr);
        var statusList = JsonSerializer.Deserialize(statusAllJson.Stdout, VellumJsonContext.Default.CatalogListResult);
        Assert.NotNull(statusList);
        Assert.Equal(2, statusList.CatalogCount);
        Assert.Equal(3, statusList.TotalWorks);

        var statusOneTable = await harness.RunAsync(["catalog", "status", "logic-classics", "--no-color"], ct);
        Assert.Equal(CliExitCodes.Success, statusOneTable.ExitCode);
        Assert.Equal(string.Empty, statusOneTable.Stderr);
        Assert.Contains("Schema Version", statusOneTable.Stdout, StringComparison.Ordinal);
        Assert.Contains("Source SHA-256", statusOneTable.Stdout, StringComparison.Ordinal);

        var statusOneJson = await harness.RunAsync(["catalog", "status", "logic-classics", "--json"], ct);
        Assert.Equal(CliExitCodes.Success, statusOneJson.ExitCode);
        Assert.Equal(string.Empty, statusOneJson.Stderr);
        var statusInfo = JsonSerializer.Deserialize(statusOneJson.Stdout, VellumJsonContext.Default.CatalogInfo);
        Assert.NotNull(statusInfo);
        Assert.Equal("logic-classics", statusInfo.Name);
        Assert.Equal(2, statusInfo.WorkCount);

        // 5. catalog remove (JSON + table)
        var removeJson = await harness.RunAsync(["catalog", "remove", "logic-classics", "--json"], ct);
        Assert.Equal(CliExitCodes.Success, removeJson.ExitCode);
        Assert.Equal(string.Empty, removeJson.Stderr);
        var removed = JsonSerializer.Deserialize(removeJson.Stdout, VellumJsonContext.Default.CatalogRemoveResult);
        Assert.NotNull(removed);
        Assert.Equal("logic-classics", removed.Name);
        Assert.True(removed.Removed);

        var removeTable = await harness.RunAsync(["catalog", "remove", "comm-papers", "--no-color"], ct);
        Assert.Equal(CliExitCodes.Success, removeTable.ExitCode);
        Assert.Equal(string.Empty, removeTable.Stderr);
        Assert.Contains("REMOVED", removeTable.Stdout, StringComparison.Ordinal);

        // Confirm empty after both removed.
        var afterList = await harness.RunAsync(["catalog", "list", "--json"], ct);
        var emptyResult = JsonSerializer.Deserialize(afterList.Stdout, VellumJsonContext.Default.CatalogListResult);
        Assert.NotNull(emptyResult);
        Assert.Equal(0, emptyResult.CatalogCount);
    }

    [Fact]
    public async Task CatalogImport_WithMappingFile_ImportsMappedColumns()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();

        var csvPath = Path.Combine(harness.WorkingDirectory, "custom.csv");
        await File.WriteAllTextAsync(csvPath, "doc_heading,byline,yr\nCustom Book,Ada Lovelace,1843\n", Encoding.UTF8, ct);

        var mappingPath = Path.Combine(harness.WorkingDirectory, "cols.json");
        await File.WriteAllTextAsync(
            mappingPath,
            "{\"title\":\"doc_heading\",\"authors\":\"byline\",\"year\":\"yr\"}",
            Encoding.UTF8,
            ct);

        var result = await harness.RunAsync(
            ["catalog", "import", "custom.csv", "--name", "from-map", "--mapping", "cols.json", "--json"],
            ct);

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        var imported = JsonSerializer.Deserialize(result.Stdout, VellumJsonContext.Default.CatalogImportResult);
        Assert.NotNull(imported);
        Assert.Equal(1, imported.WorksImported);
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("bad/name")]
    [InlineData("BadUpper")]
    [InlineData("con")]
    [InlineData("nul")]
    public async Task CatalogCommands_InvalidCatalogName_ReturnsUsageExitCode2WithEmptyStdout(string badName)
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();

        var csvPath = Path.Combine(harness.WorkingDirectory, "tiny.csv");
        await File.WriteAllTextAsync(csvPath, "title\nHello\n", Encoding.UTF8, ct);

        var importRes = await harness.RunAsync(["catalog", "import", csvPath, "--name", badName, "--json"], ct);
        Assert.Equal(CliExitCodes.UsageError, importRes.ExitCode);
        Assert.Equal(string.Empty, importRes.Stdout);
        Assert.Contains("error:", importRes.Stderr, StringComparison.Ordinal);

        var statusRes = await harness.RunAsync(["catalog", "status", badName, "--json"], ct);
        Assert.Equal(CliExitCodes.UsageError, statusRes.ExitCode);
        Assert.Equal(string.Empty, statusRes.Stdout);

        var removeRes = await harness.RunAsync(["catalog", "remove", badName, "--json"], ct);
        Assert.Equal(CliExitCodes.UsageError, removeRes.ExitCode);
        Assert.Equal(string.Empty, removeRes.Stdout);
    }

    [Fact]
    public async Task CatalogImport_MissingFile_ReturnsOperationalExitCode1WithEmptyStdout()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();

        var result = await harness.RunAsync(
            ["catalog", "import", "does-not-exist.jsonl", "--name", "valid-name", "--json"],
            ct);

        Assert.Equal(CliExitCodes.OperationalError, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Contains("not found", result.Stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CatalogStatusAndRemove_MissingCatalog_ReturnsOperationalExitCode1WithEmptyStdout()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();

        var statusRes = await harness.RunAsync(["catalog", "status", "missing-cat", "--json"], ct);
        Assert.Equal(CliExitCodes.OperationalError, statusRes.ExitCode);
        Assert.Equal(string.Empty, statusRes.Stdout);
        Assert.Contains("does not exist", statusRes.Stderr, StringComparison.OrdinalIgnoreCase);

        var removeRes = await harness.RunAsync(["catalog", "remove", "missing-cat", "--json"], ct);
        Assert.Equal(CliExitCodes.OperationalError, removeRes.ExitCode);
        Assert.Equal(string.Empty, removeRes.Stdout);
        Assert.Contains("does not exist", removeRes.Stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Completions_IncludesCatalogSubcommands()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();

        var result = await harness.RunAsync(["completions", "bash"], ct);

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Contains("catalog", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("list", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("status", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("import", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("remove", result.Stdout, StringComparison.Ordinal);
    }
}
