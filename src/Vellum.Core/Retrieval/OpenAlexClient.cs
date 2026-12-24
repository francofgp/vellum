using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Vellum.Core.Abstractions;
using Vellum.Core.Serialization;

namespace Vellum.Core.Retrieval;

public sealed record OpenAlexOptions
{
    public static readonly Uri DefaultBaseUri = new("https://api.openalex.org");
    public const long DefaultMaxResponseBytes = 4L * 1024 * 1024;

    public Uri BaseUri { get; init; } = DefaultBaseUri;
    public long MaxResponseBytes { get; init; } = DefaultMaxResponseBytes;
}

public sealed class OpenAlexWorkResponse
{
    [JsonPropertyName("id")]
    public string? OpenAlexId { get; set; }

    [JsonPropertyName("doi")]
    public string? Doi { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("publication_year")]
    public int? PublicationYear { get; set; }

    [JsonPropertyName("open_access")]
    public OpenAlexOpenAccessInfo? OpenAccess { get; set; }

    [JsonPropertyName("best_oa_location")]
    public OpenAlexLocation? BestOaLocation { get; set; }

    [JsonPropertyName("locations")]
    public List<OpenAlexLocation>? Locations { get; set; }
}

public sealed class OpenAlexOpenAccessInfo
{
    [JsonPropertyName("is_oa")]
    public bool? IsOa { get; set; }

    [JsonPropertyName("oa_status")]
    public string? OaStatus { get; set; }

    [JsonPropertyName("oa_url")]
    public string? OaUrl { get; set; }
}

public sealed class OpenAlexLocation
{
    [JsonPropertyName("is_oa")]
    public bool? IsOa { get; set; }

    [JsonPropertyName("pdf_url")]
    public string? PdfUrl { get; set; }

    [JsonPropertyName("landing_page_url")]
    public string? LandingPageUrl { get; set; }
}

public sealed record OpenAlexWork(
    string NormalizedDoi,
    string? Title,
    Uri BestPdfUri,
    IReadOnlyList<Uri> CandidatePdfUris);

public sealed partial class OpenAlexClient
{
    private static readonly string[] s_doiPrefixes =
    [
        "https://doi.org/",
        "http://doi.org/",
        "https://dx.doi.org/",
        "http://dx.doi.org/",
        "doi:"
    ];

    private readonly IHttpDownloader _downloader;
    private readonly OpenAlexOptions _options;

    public OpenAlexClient(IHttpDownloader downloader, OpenAlexOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(downloader);
        _downloader = downloader;
        _options = options ?? new OpenAlexOptions();
    }

    public static string NormalizeDoi(string? rawIdentifier)
    {
        if (!TryNormalizeDoi(rawIdentifier, out var normalized))
        {
            throw new VellumUsageException(
                $"Invalid DOI Identifier '{rawIdentifier}'. Expected format '10.<4-9 digits>/<suffix>' (for example '10.1038/s41586-020-2649-2').");
        }

        return normalized;
    }

    public static bool TryNormalizeDoi(string? rawIdentifier, out string normalizedDoi)
    {
        normalizedDoi = string.Empty;
        if (string.IsNullOrWhiteSpace(rawIdentifier))
        {
            return false;
        }

        var candidate = rawIdentifier.Trim();
        var strippedPrefix = true;
        while (strippedPrefix)
        {
            strippedPrefix = false;
            foreach (var prefix in s_doiPrefixes)
            {
                if (candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    candidate = candidate[prefix.Length..].Trim();
                    strippedPrefix = true;
                    break;
                }
            }
        }

        if (candidate.Length == 0)
        {
            return false;
        }

        foreach (var ch in candidate)
        {
            if (char.IsControl(ch))
            {
                return false;
            }
        }

        if (!DoiRegex().IsMatch(candidate))
        {
            return false;
        }

        normalizedDoi = candidate.ToLowerInvariant();
        return true;
    }

    public Uri BuildWorkUri(string normalizedDoi)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedDoi);

        var escapedDoi = string.Join(
            '/',
            normalizedDoi.Split('/').Select(Uri.EscapeDataString));

        var baseText = _options.BaseUri.AbsoluteUri.TrimEnd('/');
        return new Uri($"{baseText}/works/https://doi.org/{escapedDoi}", UriKind.Absolute);
    }

    public async Task<OpenAlexWork> GetWorkByDoiAsync(
        string identifier,
        CancellationToken cancellationToken = default)
    {
        var normalizedDoi = NormalizeDoi(identifier);
        var requestUri = BuildWorkUri(normalizedDoi);

        var json = await _downloader.GetStringAsync(
            requestUri,
            _options.MaxResponseBytes,
            cancellationToken);

        OpenAlexWorkResponse? workResponse;
        try
        {
            workResponse = JsonSerializer.Deserialize(json, VellumJsonContext.Default.OpenAlexWorkResponse);
        }
        catch (JsonException ex)
        {
            throw new VellumIntegrityException(
                $"Failed to parse OpenAlex JSON response for DOI '{normalizedDoi}': {ex.Message}",
                ex);
        }

        if (workResponse is null)
        {
            throw new VellumIntegrityException(
                $"OpenAlex returned an empty JSON response for DOI '{normalizedDoi}'.");
        }

        if (!TryNormalizeDoi(workResponse.Doi, out var returnedDoi))
        {
            throw new VellumIntegrityException(
                $"OpenAlex response for DOI '{normalizedDoi}' did not include a valid DOI ('{workResponse.Doi ?? "<null>"}').");
        }

        if (!string.Equals(returnedDoi, normalizedDoi, StringComparison.Ordinal))
        {
            throw new VellumIntegrityException(
                $"OpenAlex DOI mismatch: requested '{normalizedDoi}', but upstream Work returned '{returnedDoi}'.");
        }

        var candidates = CollectCandidatePdfUris(workResponse);
        if (candidates.Count == 0)
        {
            throw new VellumOperationalException(
                $"No Open Access PDF URL found in OpenAlex for DOI '{normalizedDoi}'.");
        }

        return new OpenAlexWork(
            NormalizedDoi: normalizedDoi,
            Title: string.IsNullOrWhiteSpace(workResponse.Title) ? null : workResponse.Title.Trim(),
            BestPdfUri: candidates[0],
            CandidatePdfUris: candidates);
    }

    private static List<Uri> CollectCandidatePdfUris(OpenAlexWorkResponse response)
    {
        var result = new List<Uri>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        TryAddCandidate(response.BestOaLocation?.PdfUrl, result, seen);

        if (response.Locations is not null)
        {
            foreach (var location in response.Locations)
            {
                if (location is null || location.IsOa == false)
                {
                    continue;
                }

                TryAddCandidate(location.PdfUrl, result, seen);
            }
        }

        TryAddCandidate(response.OpenAccess?.OaUrl, result, seen);

        return result;
    }

    private static void TryAddCandidate(string? rawUrl, List<Uri> result, HashSet<string> seen)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return;
        }

        var trimmed = rawUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return;
        }

        if (seen.Add(uri.AbsoluteUri))
        {
            result.Add(uri);
        }
    }

    [GeneratedRegex(@"^10\.\d{4,9}/[^\s]+$", RegexOptions.CultureInvariant)]
    private static partial Regex DoiRegex();
}
