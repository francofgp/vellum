using System.Text;
using System.Text.Json;
using Vellum.Cli.Tests.TestSupport;
using Vellum.Core.Abstractions;
using Vellum.Core.Federation;
using Vellum.Core.Serialization;

namespace Vellum.Cli.Tests;

public sealed class SearchCommandContractTests
{
    [Fact]
    public async Task Search_WhenLibraryIsEmpty_EmitsGuidanceOnStderrAndCleanJsonInJsonMode()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();

        var table = await harness.RunAsync(["search", "quantum", "--no-color"], ct);
        Assert.Equal(CliExitCodes.Success, table.ExitCode);
        Assert.Equal(string.Empty, table.Stdout);
        Assert.Contains("No Catalogs installed", table.Stderr, StringComparison.Ordinal);
        Assert.Contains("vellum catalog import", table.Stderr, StringComparison.Ordinal);

        var jsonRes = await harness.RunAsync(["search", "quantum", "--json"], ct);
        Assert.Equal(CliExitCodes.Success, jsonRes.ExitCode);
        Assert.Equal(string.Empty, jsonRes.Stderr);

        var parsed = JsonSerializer.Deserialize(jsonRes.Stdout, VellumJsonContext.Default.SearchResult);
        Assert.NotNull(parsed);
        Assert.Equal("quantum", parsed.Query);
        Assert.Equal("all", parsed.CatalogFilter);
        Assert.Equal(0, parsed.TotalReturned);
        Assert.Empty(parsed.SearchedCatalogs);
        Assert.Empty(parsed.Hits);
    }

    [Fact]
    public async Task Search_AcrossMultipleImportedCatalogs_RanksDeduplicatesAndFormatsTableAndJson()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();

        var cat1Path = Path.Combine(harness.WorkingDirectory, "books.jsonl");
        const string cat1Jsonl =
            "{\"id\":\"b1\",\"title\":\"Gödel, Escher, Bach\",\"authors\":[\"Douglas R. Hofstadter\"],\"year\":1979,\"isbn\":\"978-0-465-02656-2\"}\n" +
            "{\"id\":\"b2\",\"title\":\"On Formally Undecidable Propositions\",\"authors\":\"Kurt Gödel\",\"year\":1931,\"doi\":\"https://doi.org/10.1007/BF01700692\"}\n" +
            "{\"id\":\"b3\",\"title\":\"A Mathematical Theory of Communication\",\"authors\":\"Claude E. Shannon\",\"year\":1948,\"doi\":\"10.1002/j.1538-7305.1948.tb01338.x\"}\n";
        await File.WriteAllTextAsync(cat1Path, cat1Jsonl, Encoding.UTF8, ct);

        var cat2Path = Path.Combine(harness.WorkingDirectory, "mirror.jsonl");
        const string cat2Jsonl =
            "{\"id\":\"m1\",\"title\":\"Undecidable Propositions Reprint\",\"authors\":\"Kurt Gödel\",\"year\":1931,\"doi\":\"10.1007/bf01700692\"}\n" +
            "{\"id\":\"m2\",\"title\":\"Gödel's Proof\",\"authors\":\"Ernest Nagel; James R. Newman\",\"year\":1958,\"isbn\":\"0-439-42089-x\"}\n";
        await File.WriteAllTextAsync(cat2Path, cat2Jsonl, Encoding.UTF8, ct);

        var import1 = await harness.RunAsync(["catalog", "import", cat1Path, "--name", "books", "--json"], ct);
        Assert.Equal(CliExitCodes.Success, import1.ExitCode);

        var import2 = await harness.RunAsync(["catalog", "import", cat2Path, "--name", "mirror", "--json"], ct);
        Assert.Equal(CliExitCodes.Success, import2.ExitCode);

        // 1. Federated FTS5 search in JSON mode (zero stderr, diacritics matched, DOI deduplicated)
        var jsonSearch = await harness.RunAsync(["search", "godel", "--format", "json"], ct);
        Assert.Equal(CliExitCodes.Success, jsonSearch.ExitCode);
        Assert.Equal(string.Empty, jsonSearch.Stderr);

        var result = JsonSerializer.Deserialize(jsonSearch.Stdout, VellumJsonContext.Default.SearchResult);
        Assert.NotNull(result);
        Assert.Equal("godel", result.Query);
        Assert.Equal("all", result.CatalogFilter);
        Assert.Equal(["books", "mirror"], result.SearchedCatalogs);
        // 4 rows match "godel", but b2 & m1 share DOI 10.1007/bf01700692 -> 3 deduplicated Works!
        Assert.Equal(3, result.TotalReturned);
        Assert.All(result.Hits, static h => Assert.Equal(SearchMatchModes.Fts5, h.MatchMode));
        // Title matches ("Gödel's Proof", "Gödel, Escher, Bach") rank ahead of author-only match!
        Assert.Contains("Gödel", result.Hits[0].Title, StringComparison.Ordinal);
        Assert.Contains("Gödel", result.Hits[1].Title, StringComparison.Ordinal);
        Assert.Equal("10.1007/bf01700692", result.Hits[2].Doi);

        // 2. Table mode output on stdout, clean stderr
        var tableSearch = await harness.RunAsync(["search", "godel", "--no-color"], ct);
        Assert.Equal(CliExitCodes.Success, tableSearch.ExitCode);
        Assert.Equal(string.Empty, tableSearch.Stderr);
        Assert.Contains("Catalog", tableSearch.Stdout, StringComparison.Ordinal);
        Assert.Contains("Title", tableSearch.Stdout, StringComparison.Ordinal);
        Assert.Contains("Authors", tableSearch.Stdout, StringComparison.Ordinal);
        Assert.Contains("Identifiers", tableSearch.Stdout, StringComparison.Ordinal);
        Assert.Contains("books", tableSearch.Stdout, StringComparison.Ordinal);
        Assert.Contains("mirror", tableSearch.Stdout, StringComparison.Ordinal);

        // 3. Direct Identifier lookup by DOI
        var doiSearch = await harness.RunAsync(["search", "doi:10.1002/J.1538-7305.1948.TB01338.X", "--json"], ct);
        Assert.Equal(CliExitCodes.Success, doiSearch.ExitCode);
        Assert.Equal(string.Empty, doiSearch.Stderr);
        var doiResult = JsonSerializer.Deserialize(doiSearch.Stdout, VellumJsonContext.Default.SearchResult);
        Assert.NotNull(doiResult);
        var shannon = Assert.Single(doiResult.Hits);
        Assert.Equal(SearchMatchModes.Identifier, shannon.MatchMode);
        Assert.Equal("A Mathematical Theory of Communication", shannon.Title);

        // 4. Direct Identifier lookup by ISBN-10 with X check digit
        var isbnSearch = await harness.RunAsync(["search", "0-439-42089-X", "--json"], ct);
        Assert.Equal(CliExitCodes.Success, isbnSearch.ExitCode);
        Assert.Equal(string.Empty, isbnSearch.Stderr);
        var isbnResult = JsonSerializer.Deserialize(isbnSearch.Stdout, VellumJsonContext.Default.SearchResult);
        Assert.NotNull(isbnResult);
        var proof = Assert.Single(isbnResult.Hits);
        Assert.Equal(SearchMatchModes.Identifier, proof.MatchMode);
        Assert.Equal("Gödel's Proof", proof.Title);

        // 5. Filter by --author and --catalog and --limit / --offset
        var authorFilter = await harness.RunAsync(
            ["search", "--author", "shannon", "--catalog", "books", "--limit", "5", "--offset", "0", "--json"],
            ct);
        Assert.Equal(CliExitCodes.Success, authorFilter.ExitCode);
        Assert.Equal(string.Empty, authorFilter.Stderr);
        var authorResult = JsonSerializer.Deserialize(authorFilter.Stdout, VellumJsonContext.Default.SearchResult);
        Assert.NotNull(authorResult);
        Assert.Equal("books", authorResult.CatalogFilter);
        Assert.Equal(["books"], authorResult.SearchedCatalogs);
        Assert.Single(authorResult.Hits);

        // 5b. Default --limit comes from config (VELLUM_SEARCH_LIMIT), overridable via CLI --limit
        harness.WithEnv("VELLUM_SEARCH_LIMIT", "1");
        var envLimited = await harness.RunAsync(["search", "godel", "--json"], ct);
        Assert.Equal(CliExitCodes.Success, envLimited.ExitCode);
        Assert.Equal(string.Empty, envLimited.Stderr);
        var envLimitedResult = JsonSerializer.Deserialize(envLimited.Stdout, VellumJsonContext.Default.SearchResult);
        Assert.NotNull(envLimitedResult);
        Assert.Equal(1, envLimitedResult.TotalReturned);

        var cliOverridden = await harness.RunAsync(["search", "godel", "--limit", "2", "--offset", "1", "--json"], ct);
        Assert.Equal(CliExitCodes.Success, cliOverridden.ExitCode);
        Assert.Equal(string.Empty, cliOverridden.Stderr);
        var cliOverriddenResult = JsonSerializer.Deserialize(cliOverridden.Stdout, VellumJsonContext.Default.SearchResult);
        Assert.NotNull(cliOverriddenResult);
        Assert.Equal(2, cliOverriddenResult.TotalReturned);
        Assert.Equal(result.Hits[1].Title, cliOverriddenResult.Hits[0].Title);
        Assert.Equal(result.Hits[2].Title, cliOverriddenResult.Hits[1].Title);
        harness.WithEnv("VELLUM_SEARCH_LIMIT", null);

        // 6. No results notice on stderr in table mode, clean empty JSON + empty stderr in JSON mode
        var noMatchTable = await harness.RunAsync(["search", "nonexistenttermxyz", "--no-color"], ct);
        Assert.Equal(CliExitCodes.Success, noMatchTable.ExitCode);
        Assert.Equal(string.Empty, noMatchTable.Stdout);
        Assert.Contains("No matching Works found", noMatchTable.Stderr, StringComparison.Ordinal);

        var noMatchJson = await harness.RunAsync(["search", "nonexistenttermxyz", "--json"], ct);
        Assert.Equal(CliExitCodes.Success, noMatchJson.ExitCode);
        Assert.Equal(string.Empty, noMatchJson.Stderr);
        var noMatchParsed = JsonSerializer.Deserialize(noMatchJson.Stdout, VellumJsonContext.Default.SearchResult);
        Assert.NotNull(noMatchParsed);
        Assert.Equal(0, noMatchParsed.TotalReturned);
        Assert.Empty(noMatchParsed.Hits);
    }

    [Fact]
    public async Task Search_UnknownCatalogOrInvalidUsage_ReturnsExitCode2WithEmptyStdout()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();

        // Missing query and filters
        var missingQuery = await harness.RunAsync(["search", "--json"], ct);
        Assert.Equal(CliExitCodes.UsageError, missingQuery.ExitCode);
        Assert.Equal(string.Empty, missingQuery.Stdout);
        Assert.Contains("error:", missingQuery.Stderr, StringComparison.Ordinal);

        // Unknown catalog
        var unknownCatalog = await harness.RunAsync(["search", "godel", "--catalog", "does-not-exist", "--json"], ct);
        Assert.Equal(CliExitCodes.UsageError, unknownCatalog.ExitCode);
        Assert.Equal(string.Empty, unknownCatalog.Stdout);
        Assert.Contains("does not exist", unknownCatalog.Stderr, StringComparison.OrdinalIgnoreCase);

        // Invalid catalog name
        var badCatalog = await harness.RunAsync(["search", "godel", "--catalog", "../bad", "--json"], ct);
        Assert.Equal(CliExitCodes.UsageError, badCatalog.ExitCode);
        Assert.Equal(string.Empty, badCatalog.Stdout);
        Assert.Contains("error:", badCatalog.Stderr, StringComparison.Ordinal);

        // Invalid --limit
        var badLimit = await harness.RunAsync(["search", "godel", "--limit", "0", "--json"], ct);
        Assert.Equal(CliExitCodes.UsageError, badLimit.ExitCode);
        Assert.Equal(string.Empty, badLimit.Stdout);
        Assert.Contains("limit", badLimit.Stderr, StringComparison.OrdinalIgnoreCase);

        // Invalid --offset
        var badOffset = await harness.RunAsync(["search", "godel", "--offset", "-1", "--json"], ct);
        Assert.Equal(CliExitCodes.UsageError, badOffset.ExitCode);
        Assert.Equal(string.Empty, badOffset.Stdout);
        Assert.Contains("offset", badOffset.Stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Completions_IncludesSearchCommandAndOptions()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();

        var result = await harness.RunAsync(["completions", "bash"], ct);

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Contains("search", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("--author", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("--title", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("--catalog", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("--limit", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("--offset", result.Stdout, StringComparison.Ordinal);
    }
}
