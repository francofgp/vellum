using System.Globalization;
using Microsoft.Data.Sqlite;
using Vellum.Core.Abstractions;
using Vellum.Core.Catalogs;
using Vellum.Core.Query;

namespace Vellum.Core.Federation;

public sealed class CatalogSearchService
{
    public const string AllCatalogsFilter = "all";
    private const double IdentifierMatchScore = 1.0;
    private const int DefaultIdentifierLookupLimit = 100;

    private readonly CatalogRepository _repository;

    public CatalogSearchService(CatalogRepository repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        _repository = repository;
    }

    public async Task<SearchResult> SearchAsync(
        string libraryDirectory,
        SearchQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryDirectory);
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();

        var normalizedQuery = NormalizeOptionalText(query.Query);
        var normalizedAuthor = NormalizeOptionalText(query.Author);
        var normalizedTitle = NormalizeOptionalText(query.Title);

        if (normalizedQuery is null && normalizedAuthor is null && normalizedTitle is null)
        {
            throw new VellumUsageException(
                "Provide a search query or at least one filter (--author, --title).");
        }

        if (query.Limit <= 0)
        {
            throw new VellumUsageException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Search limit must be a positive integer (got {0}).",
                    query.Limit));
        }

        if (query.Offset < 0)
        {
            throw new VellumUsageException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Search offset must be zero or a positive integer (got {0}).",
                    query.Offset));
        }

        var (catalogFilter, targetCatalogs) = ResolveTargetCatalogs(libraryDirectory, query.Catalog);
        if (targetCatalogs.Count == 0)
        {
            return new SearchResult(
                Query: normalizedQuery,
                Author: normalizedAuthor,
                Title: normalizedTitle,
                CatalogFilter: catalogFilter,
                TotalReturned: 0,
                SearchedCatalogs: [],
                Hits: []);
        }

        var searchedCatalogNames = targetCatalogs.Select(static c => c.Name).ToArray();

        SearchPlan? plan;
        if (normalizedAuthor is null &&
            normalizedTitle is null &&
            normalizedQuery is not null &&
            IdentifierDetector.TryDetect(normalizedQuery, out var detectedIdentifier))
        {
            plan = SearchPlan.ForIdentifier(detectedIdentifier);
        }
        else
        {
            var ftsMatchExpression = Fts5QueryBuilder.BuildQuery(
                normalizedQuery,
                normalizedTitle,
                normalizedAuthor);

            if (ftsMatchExpression is null)
            {
                return new SearchResult(
                    Query: normalizedQuery,
                    Author: normalizedAuthor,
                    Title: normalizedTitle,
                    CatalogFilter: catalogFilter,
                    TotalReturned: 0,
                    SearchedCatalogs: searchedCatalogNames,
                    Hits: []);
            }

            plan = SearchPlan.ForFts5(ftsMatchExpression);
        }

        var perCatalogLimit = ComputePerCatalogLimit(query.Offset, query.Limit);
        var mergedHits = await ExecuteFederatedAsync(
            targetCatalogs,
            plan,
            perCatalogLimit,
            cancellationToken);

        var deduplicated = MergeAndDeduplicate(mergedHits);
        var paged = ApplyPagination(deduplicated, query.Offset, query.Limit);

        return new SearchResult(
            Query: normalizedQuery,
            Author: normalizedAuthor,
            Title: normalizedTitle,
            CatalogFilter: catalogFilter,
            TotalReturned: paged.Count,
            SearchedCatalogs: searchedCatalogNames,
            Hits: paged);
    }

    public Task<IReadOnlyList<SearchHit>> FindWorkByIdentifierAsync(
        string libraryDirectory,
        string identifier,
        CancellationToken cancellationToken = default) =>
        FindWorkByIdentifierAsync(libraryDirectory, identifier, AllCatalogsFilter, cancellationToken);

    public async Task<IReadOnlyList<SearchHit>> FindWorkByIdentifierAsync(
        string libraryDirectory,
        string identifier,
        string catalogFilter,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryDirectory);
        cancellationToken.ThrowIfCancellationRequested();

        var normalizedIdentifier = NormalizeOptionalText(identifier);
        if (normalizedIdentifier is null)
        {
            throw new VellumUsageException("Work Identifier must not be empty.");
        }

        var (_, targetCatalogs) = ResolveTargetCatalogs(libraryDirectory, catalogFilter);
        if (targetCatalogs.Count == 0)
        {
            return [];
        }

        var plan = IdentifierDetector.TryDetect(normalizedIdentifier, out var detected)
            ? SearchPlan.ForIdentifier(detected)
            : SearchPlan.ForRawExternalId(normalizedIdentifier);

        var rawHits = await ExecuteFederatedAsync(
            targetCatalogs,
            plan,
            DefaultIdentifierLookupLimit,
            cancellationToken);

        return MergeAndDeduplicate(rawHits);
    }

    private (string CatalogFilter, IReadOnlyList<CatalogInfo> Catalogs) ResolveTargetCatalogs(
        string libraryDirectory,
        string? requestedCatalog)
    {
        var filter = string.IsNullOrWhiteSpace(requestedCatalog)
            ? AllCatalogsFilter
            : requestedCatalog.Trim();

        if (string.Equals(filter, AllCatalogsFilter, StringComparison.OrdinalIgnoreCase))
        {
            var allCatalogs = _repository.ListCatalogs(libraryDirectory);
            return (AllCatalogsFilter, allCatalogs);
        }

        var validatedName = CatalogNameValidator.Validate(filter);
        var catalog = _repository.GetCatalog(libraryDirectory, validatedName);
        if (catalog is null)
        {
            throw new VellumUsageException(
                $"Catalog '{validatedName}' does not exist in Library Directory '{Path.GetFullPath(libraryDirectory)}'.");
        }

        return (validatedName, [catalog]);
    }

    private static async Task<List<SearchHit>> ExecuteFederatedAsync(
        IReadOnlyList<CatalogInfo> catalogs,
        SearchPlan plan,
        int perCatalogLimit,
        CancellationToken cancellationToken)
    {
        SqliteInitializer.EnsureInitialized();

        if (catalogs.Count == 1)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ExecuteCatalogQuery(catalogs[0], plan, perCatalogLimit, cancellationToken);
        }

        var tasks = new Task<List<SearchHit>>[catalogs.Count];
        for (var i = 0; i < catalogs.Count; i++)
        {
            var catalog = catalogs[i];
            tasks[i] = Task.Run(
                () => ExecuteCatalogQuery(catalog, plan, perCatalogLimit, cancellationToken),
                cancellationToken);
        }

        var batches = await Task.WhenAll(tasks);
        var totalCapacity = 0;
        foreach (var batch in batches)
        {
            totalCapacity += batch.Count;
        }

        var merged = new List<SearchHit>(totalCapacity);
        foreach (var batch in batches)
        {
            merged.AddRange(batch);
        }

        return merged;
    }

    private static List<SearchHit> ExecuteCatalogQuery(
        CatalogInfo catalog,
        SearchPlan plan,
        int limit,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var connString = new SqliteConnectionStringBuilder
        {
            DataSource = catalog.DatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        using var connection = new SqliteConnection(connString);
        try
        {
            connection.Open();
            cancellationToken.ThrowIfCancellationRequested();

            using var cmd = connection.CreateCommand();
            ConfigureCommand(cmd, plan, limit);

            using var cancelRegistration = cancellationToken.Register(
                static state => ((SqliteCommand)state!).Cancel(),
                cmd);

            var hits = new List<SearchHit>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                hits.Add(ReadSearchHit(reader, catalog.Name, plan));
            }

            return hits;
        }
        catch (SqliteException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("Catalog search cancelled.", ex, cancellationToken);
        }
        catch (SqliteException ex)
        {
            throw new VellumIntegrityException(
                $"Failed to search Catalog '{catalog.Name}' at '{catalog.DatabasePath}': {ex.Message}",
                ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new VellumOperationalException(
                $"Unable to open Catalog '{catalog.Name}' at '{catalog.DatabasePath}': {ex.Message}",
                ex);
        }
        finally
        {
            connection.Close();
            SqliteConnection.ClearPool(connection);
        }
    }

    private static void ConfigureCommand(SqliteCommand cmd, SearchPlan plan, int limit)
    {
        if (plan.MatchMode == SearchMatchModes.Fts5)
        {
            cmd.CommandText =
                """
                SELECT
                    w.id,
                    w.external_id,
                    w.title,
                    w.authors,
                    w.year,
                    w.language,
                    w.format,
                    w.doi,
                    w.isbn,
                    w.content_hash,
                    w.metadata_json,
                    bm25(works_fts, 2.0, 1.0) AS rank
                FROM works_fts
                JOIN works w ON w.id = works_fts.rowid
                WHERE works_fts MATCH $match
                ORDER BY rank ASC, w.year DESC, w.title ASC, w.id ASC
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$match", plan.FtsMatchExpression!);
            cmd.Parameters.AddWithValue("$limit", limit);
            return;
        }

        switch (plan.IdentifierKind)
        {
            case IdentifierKind.Doi:
                cmd.CommandText =
                    """
                    SELECT
                        id, external_id, title, authors, year, language, format, doi, isbn, content_hash, metadata_json
                    FROM works
                    WHERE doi IS NOT NULL AND doi = $id
                    ORDER BY year DESC, title ASC, id ASC
                    LIMIT $limit;
                    """;
                cmd.Parameters.AddWithValue("$id", plan.NormalizedIdentifier!);
                cmd.Parameters.AddWithValue("$limit", limit);
                break;

            case IdentifierKind.ContentHash:
                cmd.CommandText =
                    """
                    SELECT
                        id, external_id, title, authors, year, language, format, doi, isbn, content_hash, metadata_json
                    FROM works
                    WHERE content_hash IS NOT NULL AND content_hash = $id
                    ORDER BY year DESC, title ASC, id ASC
                    LIMIT $limit;
                    """;
                cmd.Parameters.AddWithValue("$id", plan.NormalizedIdentifier!);
                cmd.Parameters.AddWithValue("$limit", limit);
                break;

            case IdentifierKind.Isbn:
                if (plan.NormalizedIdentifier!.EndsWith('X'))
                {
                    cmd.CommandText =
                        """
                        SELECT
                            id, external_id, title, authors, year, language, format, doi, isbn, content_hash, metadata_json
                        FROM works
                        WHERE isbn IS NOT NULL AND isbn IN ($id_upper, $id_lower)
                        ORDER BY year DESC, title ASC, id ASC
                        LIMIT $limit;
                        """;
                    cmd.Parameters.AddWithValue("$id_upper", plan.NormalizedIdentifier);
                    cmd.Parameters.AddWithValue("$id_lower", plan.NormalizedIdentifier.ToLowerInvariant());
                }
                else
                {
                    cmd.CommandText =
                        """
                        SELECT
                            id, external_id, title, authors, year, language, format, doi, isbn, content_hash, metadata_json
                        FROM works
                        WHERE isbn IS NOT NULL AND isbn = $id
                        ORDER BY year DESC, title ASC, id ASC
                        LIMIT $limit;
                        """;
                    cmd.Parameters.AddWithValue("$id", plan.NormalizedIdentifier);
                }

                cmd.Parameters.AddWithValue("$limit", limit);
                break;

            case IdentifierKind.ExternalId:
                if (plan.IncludeArxivPrefixedAliases)
                {
                    cmd.CommandText =
                        """
                        SELECT
                            id, external_id, title, authors, year, language, format, doi, isbn, content_hash, metadata_json
                        FROM works
                        WHERE external_id IS NOT NULL AND external_id IN ($id, $arxiv_canon, $arxiv_lower)
                        ORDER BY year DESC, title ASC, id ASC
                        LIMIT $limit;
                        """;
                    cmd.Parameters.AddWithValue("$id", plan.NormalizedIdentifier!);
                    cmd.Parameters.AddWithValue("$arxiv_canon", $"arXiv:{plan.NormalizedIdentifier}");
                    cmd.Parameters.AddWithValue("$arxiv_lower", $"arxiv:{plan.NormalizedIdentifier}");
                }
                else
                {
                    cmd.CommandText =
                        """
                        SELECT
                            id, external_id, title, authors, year, language, format, doi, isbn, content_hash, metadata_json
                        FROM works
                        WHERE external_id IS NOT NULL AND external_id = $id
                        ORDER BY year DESC, title ASC, id ASC
                        LIMIT $limit;
                        """;
                    cmd.Parameters.AddWithValue("$id", plan.NormalizedIdentifier!);
                }

                cmd.Parameters.AddWithValue("$limit", limit);
                break;

            default:
                throw new InvalidOperationException($"Unsupported Identifier kind '{plan.IdentifierKind}'.");
        }
    }

    private static SearchHit ReadSearchHit(SqliteDataReader reader, string catalogName, SearchPlan plan)
    {
        double score;
        if (plan.MatchMode == SearchMatchModes.Fts5)
        {
            var rawBm25 = reader.GetDouble(11);
            score = rawBm25 == 0.0 ? 0.0 : -rawBm25;
        }
        else
        {
            score = IdentifierMatchScore;
        }

        return new SearchHit(
            Catalog: catalogName,
            RowId: reader.GetInt64(0),
            ExternalId: reader.IsDBNull(1) ? null : reader.GetString(1),
            Title: reader.GetString(2),
            Authors: reader.IsDBNull(3) ? null : reader.GetString(3),
            Year: reader.IsDBNull(4) ? null : reader.GetInt32(4),
            Language: reader.IsDBNull(5) ? null : reader.GetString(5),
            Format: reader.IsDBNull(6) ? null : reader.GetString(6),
            Doi: reader.IsDBNull(7) ? null : reader.GetString(7),
            Isbn: reader.IsDBNull(8) ? null : reader.GetString(8),
            ContentHash: reader.IsDBNull(9) ? null : reader.GetString(9),
            MetadataJson: reader.IsDBNull(10) ? null : reader.GetString(10),
            Score: score,
            MatchMode: plan.MatchMode);
    }

    internal static List<SearchHit> MergeAndDeduplicate(List<SearchHit> hits)
    {
        if (hits.Count <= 1)
        {
            return hits;
        }

        hits.Sort(CompareHits);

        var seenContentHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenDois = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenIsbns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenCatalogExternalIds = new HashSet<(string Catalog, string ExternalId)>();
        var seenCatalogRowIds = new HashSet<(string Catalog, long RowId)>();

        var deduplicated = new List<SearchHit>(hits.Count);
        foreach (var hit in hits)
        {
            var normalizedHash = ColumnMapper.NormalizeContentHash(hit.ContentHash);
            var normalizedDoi = ColumnMapper.NormalizeDoi(hit.Doi);
            var normalizedIsbn = ColumnMapper.NormalizeIsbn(hit.Isbn);
            var normalizedCatalog = hit.Catalog.ToLowerInvariant();
            var normalizedExternalId = NormalizeOptionalText(hit.ExternalId);

            // Strict ADR-0005 deduplication priority:
            // 1. content_hash -> 2. doi -> 3. isbn -> 4. (catalog, external_id) -> 5. (catalog, row_id)
            if (normalizedHash is not null && seenContentHashes.Contains(normalizedHash))
            {
                continue;
            }

            if (normalizedDoi is not null && seenDois.Contains(normalizedDoi))
            {
                continue;
            }

            if (normalizedIsbn is not null && seenIsbns.Contains(normalizedIsbn))
            {
                continue;
            }

            if (normalizedExternalId is not null &&
                seenCatalogExternalIds.Contains((normalizedCatalog, normalizedExternalId)))
            {
                continue;
            }

            if (seenCatalogRowIds.Contains((normalizedCatalog, hit.RowId)))
            {
                continue;
            }

            deduplicated.Add(hit);

            if (normalizedHash is not null)
            {
                seenContentHashes.Add(normalizedHash);
            }

            if (normalizedDoi is not null)
            {
                seenDois.Add(normalizedDoi);
            }

            if (normalizedIsbn is not null)
            {
                seenIsbns.Add(normalizedIsbn);
            }

            if (normalizedExternalId is not null)
            {
                seenCatalogExternalIds.Add((normalizedCatalog, normalizedExternalId));
            }

            seenCatalogRowIds.Add((normalizedCatalog, hit.RowId));
        }

        return deduplicated;
    }

    private static int CompareHits(SearchHit left, SearchHit right)
    {
        // Exact Identifier hits always rank ahead of FTS5 hits if ever merged.
        var leftIsIdentifier = string.Equals(left.MatchMode, SearchMatchModes.Identifier, StringComparison.Ordinal);
        var rightIsIdentifier = string.Equals(right.MatchMode, SearchMatchModes.Identifier, StringComparison.Ordinal);
        if (leftIsIdentifier != rightIsIdentifier)
        {
            return leftIsIdentifier ? -1 : 1;
        }

        // Higher positive score ranks first.
        var scoreCmp = right.Score.CompareTo(left.Score);
        if (scoreCmp != 0)
        {
            return scoreCmp;
        }

        // Deterministic tie-breaking: Year DESC (nulls last), Title ASC, Catalog ASC, RowId ASC.
        if (left.Year.HasValue != right.Year.HasValue)
        {
            return left.Year.HasValue ? -1 : 1;
        }

        if (left.Year.HasValue && right.Year.HasValue)
        {
            var yearCmp = right.Year.Value.CompareTo(left.Year.Value);
            if (yearCmp != 0)
            {
                return yearCmp;
            }
        }

        var titleCmp = StringComparer.OrdinalIgnoreCase.Compare(left.Title, right.Title);
        if (titleCmp != 0)
        {
            return titleCmp;
        }

        titleCmp = StringComparer.Ordinal.Compare(left.Title, right.Title);
        if (titleCmp != 0)
        {
            return titleCmp;
        }

        var catalogCmp = StringComparer.OrdinalIgnoreCase.Compare(left.Catalog, right.Catalog);
        if (catalogCmp != 0)
        {
            return catalogCmp;
        }

        catalogCmp = StringComparer.Ordinal.Compare(left.Catalog, right.Catalog);
        if (catalogCmp != 0)
        {
            return catalogCmp;
        }

        return left.RowId.CompareTo(right.RowId);
    }

    private static List<SearchHit> ApplyPagination(List<SearchHit> hits, int offset, int limit)
    {
        if (offset >= hits.Count)
        {
            return [];
        }

        var count = Math.Min(limit, hits.Count - offset);
        return hits.GetRange(offset, count);
    }

    private static int ComputePerCatalogLimit(int offset, int limit)
    {
        var needed = (long)offset + limit;
        var expanded = Math.Max(needed * 2, needed + 50);
        return expanded > int.MaxValue ? int.MaxValue : (int)expanded;
    }

    private static string? NormalizeOptionalText(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed record SearchPlan(
        string MatchMode,
        string? FtsMatchExpression,
        IdentifierKind? IdentifierKind,
        string? NormalizedIdentifier,
        bool IncludeArxivPrefixedAliases)
    {
        public static SearchPlan ForFts5(string matchExpression) =>
            new(SearchMatchModes.Fts5, matchExpression, null, null, false);

        public static SearchPlan ForIdentifier(DetectedIdentifier detected) =>
            new(
                SearchMatchModes.Identifier,
                null,
                detected.Kind,
                detected.NormalizedValue,
                IncludeArxivPrefixedAliases: detected.Kind == Query.IdentifierKind.ExternalId);

        public static SearchPlan ForRawExternalId(string rawExternalId) =>
            new(
                SearchMatchModes.Identifier,
                null,
                Query.IdentifierKind.ExternalId,
                rawExternalId,
                IncludeArxivPrefixedAliases: false);
    }
}
