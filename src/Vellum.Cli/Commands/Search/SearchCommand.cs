using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Vellum.Cli.Infrastructure;
using Vellum.Core.Abstractions;
using Vellum.Core.Configuration;
using Vellum.Core.Federation;
using Vellum.Core.Serialization;

namespace Vellum.Cli.Commands.Search;

public sealed class SearchCommand : BaseCommand
{
    private readonly CatalogSearchService _searchService;

    private readonly Argument<string?> _queryArgument = new("query")
    {
        Description = "Free-text query or canonical Work Identifier (DOI, ISBN, content hash, or arXiv ID).",
        Arity = ArgumentArity.ZeroOrOne
    };

    private readonly Option<string?> _authorOption = new("--author")
    {
        Description = "Filter Works by author name."
    };

    private readonly Option<string?> _titleOption = new("--title")
    {
        Description = "Filter Works by title."
    };

    private readonly Option<string?> _catalogOption = new("--catalog")
    {
        Description = "Target Catalog name or 'all' to search all installed Catalogs (default: all)."
    };

    private readonly Option<int?> _limitOption = new("--limit")
    {
        Description = "Maximum number of Works to return (defaults to configured search_limit)."
    };

    private readonly Option<int?> _offsetOption = new("--offset")
    {
        Description = "Number of ranked Works to skip before returning results (default: 0)."
    };

    public SearchCommand(
        CatalogSearchService searchService,
        GlobalOptions globalOptions,
        VellumConfigLoader configLoader,
        ConsoleStreams streams)
        : base(
            "search",
            "Search local Catalogs completely offline using BM25 full-text ranking or exact Identifier lookup.",
            globalOptions,
            configLoader,
            streams)
    {
        _searchService = searchService;

        Arguments.Add(_queryArgument);
        Options.Add(_authorOption);
        Options.Add(_titleOption);
        Options.Add(_catalogOption);
        Options.Add(_limitOption);
        Options.Add(_offsetOption);
    }

    protected override async Task<int> ExecuteAsync(
        ParseResult parseResult,
        CommandExecutionContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var queryText = parseResult.GetValue(_queryArgument);
        var author = parseResult.GetValue(_authorOption);
        var title = parseResult.GetValue(_titleOption);
        var catalog = parseResult.GetValue(_catalogOption);
        var limit = parseResult.GetValue(_limitOption) ?? context.Config.SearchLimit;
        var offset = parseResult.GetValue(_offsetOption) ?? 0;

        if (string.IsNullOrWhiteSpace(queryText) &&
            string.IsNullOrWhiteSpace(author) &&
            string.IsNullOrWhiteSpace(title))
        {
            throw new VellumUsageException(
                "Provide a search query or at least one filter (--author, --title).");
        }

        if (limit <= 0)
        {
            throw new VellumUsageException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Search limit must be a positive integer (got {0}).",
                    limit));
        }

        if (offset < 0)
        {
            throw new VellumUsageException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Search offset must be zero or a positive integer (got {0}).",
                    offset));
        }

        var searchQuery = new SearchQuery(
            Query: queryText,
            Author: author,
            Title: title,
            Catalog: string.IsNullOrWhiteSpace(catalog) ? CatalogSearchService.AllCatalogsFilter : catalog,
            Limit: limit,
            Offset: offset);

        var result = await _searchService.SearchAsync(
            context.Config.LibraryDirectory,
            searchQuery,
            cancellationToken);

        if (context.Config.Format == OutputFormat.Json)
        {
            var json = JsonSerializer.Serialize(result, VellumJsonContext.Default.SearchResult);
            context.Interaction.WriteStdoutLine(json);
            return CliExitCodes.Success;
        }

        if (result.SearchedCatalogs.Count == 0)
        {
            context.Interaction.WriteStderrLine(
                $"No Catalogs installed in Library Directory '{context.Config.LibraryDirectory}'. Import a dataset with 'vellum catalog import <file> --name <catalog>'.");
            return CliExitCodes.Success;
        }

        if (result.Hits.Count == 0)
        {
            context.Interaction.WriteStderrLine("No matching Works found.");
            return CliExitCodes.Success;
        }

        var rows = result.Hits
            .Select(static hit => (IReadOnlyList<string>)
            [
                hit.Catalog,
                hit.Title,
                hit.Authors ?? string.Empty,
                hit.Year.HasValue ? hit.Year.Value.ToString(CultureInfo.InvariantCulture) : string.Empty,
                FormatIdentifiers(hit)
            ])
            .ToList();

        context.Interaction.WriteTable(["Catalog", "Title", "Authors", "Year", "Identifiers"], rows);

        context.Interaction.WriteVerbose(
            string.Format(
                CultureInfo.InvariantCulture,
                "Searched {0} Catalog(s); returned {1} Work(s).",
                result.SearchedCatalogs.Count,
                result.TotalReturned));

        return CliExitCodes.Success;
    }

    private static string FormatIdentifiers(SearchHit hit)
    {
        var parts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(hit.Doi))
        {
            parts.Add($"doi:{hit.Doi}");
        }

        if (!string.IsNullOrWhiteSpace(hit.Isbn))
        {
            parts.Add($"isbn:{hit.Isbn}");
        }

        if (!string.IsNullOrWhiteSpace(hit.ContentHash))
        {
            var shortHash = hit.ContentHash.Length > 12
                ? hit.ContentHash[..12]
                : hit.ContentHash;
            parts.Add($"hash:{shortHash}");
        }

        if (!string.IsNullOrWhiteSpace(hit.ExternalId))
        {
            parts.Add(hit.ExternalId);
        }

        return parts.Count == 0 ? "-" : string.Join(" | ", parts);
    }
}
