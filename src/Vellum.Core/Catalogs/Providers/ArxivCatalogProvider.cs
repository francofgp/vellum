using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Vellum.Core.Abstractions;

namespace Vellum.Core.Catalogs.Providers;

public sealed record ArxivProviderOptions
{
    public static readonly Uri DefaultSourceUri = new(
        "https://huggingface.co/datasets/librarian-bots/arxiv-metadata-snapshot/resolve/main/data/train-00000-of-00001.parquet",
        UriKind.Absolute);

    public const long DefaultMaxDownloadBytes = CatalogBuildRequest.DefaultMaxDownloadBytes;

    public Uri SourceUri { get; init; } = DefaultSourceUri;
    public long MaxDownloadBytes { get; init; } = DefaultMaxDownloadBytes;
}

public sealed partial class ArxivCatalogProvider : ICatalogProvider
{
    public const string ProviderName = "arxiv";
    public const string DefaultFormat = "pdf";
    public const string DefaultLanguage = "en";

    private static readonly string[] s_supportedExtensions =
    [
        ".parquet",
        ".jsonl.gz",
        ".ndjson.gz",
        ".json.gz",
        ".jsonl",
        ".ndjson",
        ".json"
    ];

    private static readonly string[] s_arxivIdPrefixes =
    [
        "https://arxiv.org/abs/",
        "http://arxiv.org/abs/",
        "https://arxiv.org/pdf/",
        "http://arxiv.org/pdf/",
        "arxiv:"
    ];

    private static readonly string[] s_titleAliases = ["title", "papertitle"];
    private static readonly string[] s_idAliases = ["id", "arxivid", "externalid", "identifier"];
    private static readonly string[] s_authorsAliases = ["authors", "author", "creators", "creator"];
    private static readonly string[] s_authorsParsedAliases = ["authorsparsed"];
    private static readonly string[] s_yearAliases = ["year", "pubyear", "publicationyear", "publishedyear"];
    private static readonly string[] s_publishedAliases = ["published", "created", "submissiondate", "date"];
    private static readonly string[] s_versionsAliases = ["versions"];
    private static readonly string[] s_updateDateAliases = ["updatedate"];
    private static readonly string[] s_doiAliases = ["doi"];
    private static readonly string[] s_isbnAliases = ["isbn", "isbn13", "isbn10"];
    private static readonly string[] s_contentHashAliases = ["contenthash", "sha256", "md5", "hash"];
    private static readonly string[] s_formatAliases = ["format", "extension", "ext", "filetype"];
    private static readonly string[] s_languageAliases = ["language", "lang"];

    private static readonly (string JsonKey, string[] NormalizedAliases)[] s_metadataFields =
    [
        ("categories", ["categories", "category"]),
        ("abstract", ["abstract"]),
        ("journal-ref", ["journalref"]),
        ("comments", ["comments", "comment"]),
        ("license", ["license"]),
        ("report-no", ["reportno"])
    ];

    private readonly CatalogBuilder _catalogBuilder;
    private readonly IHttpDownloader _httpDownloader;
    private readonly IReadOnlyList<ICatalogRecordReader> _readers;
    private readonly ArxivProviderOptions _options;

    public ArxivCatalogProvider(
        CatalogBuilder catalogBuilder,
        IHttpDownloader httpDownloader,
        IEnumerable<ICatalogRecordReader>? readers = null,
        ArxivProviderOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(catalogBuilder);
        ArgumentNullException.ThrowIfNull(httpDownloader);

        _catalogBuilder = catalogBuilder;
        _httpDownloader = httpDownloader;
        _readers = readers is not null
            ? [.. readers]
            : [new ParquetCatalogRecordReader(), new JsonlCatalogRecordReader()];
        _options = options ?? new ArxivProviderOptions();
    }

    public string Name => ProviderName;

    public string Description =>
        "Official arXiv preprint bibliographic metadata Catalog (Parquet, JSONL, or JSON).";

    public string DefaultSourceUrl => _options.SourceUri.AbsoluteUri;

    public async Task<CatalogImportResult> BuildAsync(
        CatalogBuildRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.LibraryDirectory))
        {
            throw new VellumUsageException("Library Directory must not be empty.");
        }

        var catalogName = CatalogNameValidator.Validate(
            string.IsNullOrWhiteSpace(request.CatalogNameOverride)
                ? ProviderName
                : request.CatalogNameOverride);

        if (!string.IsNullOrWhiteSpace(request.SourcePathOverride) && request.SourceUrlOverride is not null)
        {
            throw new VellumUsageException(
                "Cannot specify both a local source file path and a remote source URL.");
        }

        var stopwatch = Stopwatch.StartNew();
        string? stagedDownloadPath = null;
        string sourceFilePath;
        string formatHintPath;

        try
        {
            if (!string.IsNullOrWhiteSpace(request.SourcePathOverride))
            {
                sourceFilePath = Path.GetFullPath(request.SourcePathOverride);
                if (!File.Exists(sourceFilePath))
                {
                    throw new VellumOperationalException($"Dataset file not found: '{sourceFilePath}'.");
                }

                if (!IsSupportedExtension(sourceFilePath))
                {
                    throw new VellumUsageException(
                        $"Unsupported arXiv dataset format for '{Path.GetFileName(sourceFilePath)}'. Supported extensions: .parquet, .jsonl, .jsonl.gz, .ndjson, .ndjson.gz, .json, .json.gz.");
                }

                formatHintPath = sourceFilePath;
            }
            else
            {
                var sourceUri = request.SourceUrlOverride ?? _options.SourceUri;
                var maxBytes = request.MaxDownloadBytes > 0
                    ? request.MaxDownloadBytes
                    : _options.MaxDownloadBytes;

                if (maxBytes <= 0)
                {
                    throw new VellumUsageException(
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Maximum download size must be positive (got {0}).",
                            maxBytes));
                }

                var stagingDir = CatalogPaths.GetStagingDirectory(request.LibraryDirectory);
                try
                {
                    Directory.CreateDirectory(stagingDir);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new VellumOperationalException(
                        $"Failed to create staging directory '{stagingDir}': {ex.Message}",
                        ex);
                }

                var initialExtension = DetectSupportedExtension(sourceUri.AbsolutePath) ?? ".parquet";
                stagedDownloadPath = Path.Combine(stagingDir, $"arxiv-{Guid.NewGuid():N}{initialExtension}");

                request.Progress?.Report($"Downloading arXiv dataset from {sourceUri}...");
                var transfer = await _httpDownloader.DownloadToFileAsync(
                    sourceUri,
                    stagedDownloadPath,
                    maxBytes,
                    cancellationToken);

                request.Progress?.Report(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Downloaded {0} bytes from {1}.",
                        transfer.BytesWritten,
                        transfer.FinalUri));

                sourceFilePath = stagedDownloadPath;
                var finalExtension = DetectSupportedExtension(transfer.FinalUri.AbsolutePath);
                formatHintPath = finalExtension is not null
                    ? $"arxiv-dataset{finalExtension}"
                    : stagedDownloadPath;
            }

            request.Progress?.Report($"Computing SHA-256 for {Path.GetFileName(sourceFilePath)}...");
            var sourceSha256 = await ComputeFileSha256Async(sourceFilePath, cancellationToken);

            request.Progress?.Report($"Building arXiv Catalog '{catalogName}'...");

            var counters = new BuildCounters();
            await using var fileStream = new FileStream(
                sourceFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 64 * 1024,
                useAsync: true);

            var recordStream = OpenRecordStream(fileStream, formatHintPath, cancellationToken);
            var workStream = StreamMappedWorksAsync(recordStream, counters, cancellationToken);

            var buildOptions = new CatalogBuildOptions
            {
                LibraryDirectory = request.LibraryDirectory,
                CatalogName = catalogName,
                Provider = ProviderName,
                SourceSha256 = sourceSha256
            };

            var buildResult = await _catalogBuilder.BuildAsync(
                buildOptions,
                workStream,
                reportProgress: request.Progress is not null ? request.Progress.Report : null,
                cancellationToken: cancellationToken);

            stopwatch.Stop();

            return new CatalogImportResult(
                Catalog: buildResult.Catalog,
                RowsRead: counters.RowsRead,
                WorksImported: buildResult.WorksImported,
                RowsSkipped: counters.RowsSkipped + buildResult.RowsSkipped,
                DurationMs: stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            if (stagedDownloadPath is not null)
            {
                TryDeleteFile(stagedDownloadPath);
            }
        }
    }

    public static WorkRecord? MapArxivWork(IReadOnlyList<CatalogField> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);

        if (fields.Count == 0)
        {
            return null;
        }

        var normalizedNames = new string[fields.Count];
        for (var i = 0; i < fields.Count; i++)
        {
            normalizedNames[i] = ColumnMapper.NormalizeColumnName(fields[i].Name);
        }

        var titleField = FindField(fields, normalizedNames, s_titleAliases);
        var title = NormalizeSingleLineText(titleField?.StringValue);
        if (title is null)
        {
            return null;
        }

        var externalId = NormalizeArxivId(FindField(fields, normalizedNames, s_idAliases)?.StringValue);

        var authors = NormalizeSingleLineText(FindField(fields, normalizedNames, s_authorsAliases)?.StringValue);
        if (authors is null)
        {
            var authorsParsedField = FindField(fields, normalizedNames, s_authorsParsedAliases);
            if (authorsParsedField.HasValue)
            {
                authors = ParseAuthorsParsed(authorsParsedField.Value);
            }
        }

        var year = ResolveYear(fields, normalizedNames, externalId);
        var doi = ColumnMapper.NormalizeDoi(FindField(fields, normalizedNames, s_doiAliases)?.StringValue);
        var isbn = ColumnMapper.NormalizeIsbn(FindField(fields, normalizedNames, s_isbnAliases)?.StringValue);
        var contentHash = ColumnMapper.NormalizeContentHash(FindField(fields, normalizedNames, s_contentHashAliases)?.StringValue);
        var format = NormalizeSingleLineText(FindField(fields, normalizedNames, s_formatAliases)?.StringValue) ?? DefaultFormat;
        var language = NormalizeSingleLineText(FindField(fields, normalizedNames, s_languageAliases)?.StringValue) ?? DefaultLanguage;
        var metadataJson = SerializeArxivMetadata(fields, normalizedNames);

        return new WorkRecord
        {
            ExternalId = externalId,
            Title = title,
            Authors = authors,
            Year = year,
            Language = language,
            Format = format,
            Doi = doi,
            Isbn = isbn,
            ContentHash = contentHash,
            MetadataJson = metadataJson
        };
    }

    public static string? NormalizeArxivId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var candidate = raw.Trim();
        var fromPdfUrl = false;
        var stripped = true;
        while (stripped)
        {
            stripped = false;
            foreach (var prefix in s_arxivIdPrefixes)
            {
                if (candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    if (prefix.Contains("/pdf/", StringComparison.OrdinalIgnoreCase))
                    {
                        fromPdfUrl = true;
                    }

                    candidate = candidate[prefix.Length..].Trim();
                    stripped = true;
                    break;
                }
            }
        }

        if (fromPdfUrl && candidate.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            candidate = candidate[..^4].Trim();
        }

        return candidate.Length == 0 ? null : candidate;
    }

    public static int? TryDeriveYearFromArxivId(string? arxivId)
    {
        var normalized = NormalizeArxivId(arxivId);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        var slashIndex = normalized.LastIndexOf('/');
        var numberPart = slashIndex >= 0 ? normalized[(slashIndex + 1)..] : normalized;

        var match = NewArxivIdRegex().Match(numberPart);
        if (!match.Success)
        {
            match = LegacyArxivIdRegex().Match(numberPart);
            if (!match.Success)
            {
                return null;
            }
        }

        if (!int.TryParse(match.Groups[1].ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out var yy) ||
            !int.TryParse(match.Groups[2].ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mm))
        {
            return null;
        }

        if (mm is < 1 or > 12)
        {
            return null;
        }

        return yy >= 91 ? 1900 + yy : 2000 + yy;
    }

    public static string? NormalizeSingleLineText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var sb = new StringBuilder(raw.Length);
        var inWhitespace = true;
        foreach (var ch in raw)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!inWhitespace)
                {
                    sb.Append(' ');
                    inWhitespace = true;
                }
            }
            else
            {
                sb.Append(ch);
                inWhitespace = false;
            }
        }

        if (sb.Length > 0 && sb[^1] == ' ')
        {
            sb.Length--;
        }

        return sb.Length == 0 ? null : sb.ToString();
    }

    private IAsyncEnumerable<IReadOnlyList<CatalogField>> OpenRecordStream(
        Stream stream,
        string formatHintPath,
        CancellationToken cancellationToken)
    {
        foreach (var reader in _readers)
        {
            if (reader.CanRead(formatHintPath))
            {
                return reader.ReadRecordsAsync(stream, formatHintPath, cancellationToken);
            }
        }

        if (formatHintPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
            formatHintPath.EndsWith(".json.gz", StringComparison.OrdinalIgnoreCase))
        {
            return ReadJsonOrJsonlAsync(stream, formatHintPath, cancellationToken);
        }

        throw new VellumUsageException(
            $"Unsupported arXiv dataset format for '{Path.GetFileName(formatHintPath)}'. Supported extensions: .parquet, .jsonl, .jsonl.gz, .ndjson, .ndjson.gz, .json, .json.gz.");
    }

    private static async IAsyncEnumerable<IReadOnlyList<CatalogField>> ReadJsonOrJsonlAsync(
        Stream stream,
        string filePath,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var isGzip = filePath.EndsWith(".gz", StringComparison.OrdinalIgnoreCase);
        Stream inputStream = isGzip
            ? new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true)
            : stream;

        try
        {
            using var reader = new StreamReader(
                inputStream,
                Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true,
                bufferSize: 16 * 1024,
                leaveOpen: true);

            string? firstNonEmptyLine = null;
            long lineNumber = 0;

            while (true)
            {
                string? line;
                try
                {
                    line = await reader.ReadLineAsync(cancellationToken);
                }
                catch (InvalidDataException ex)
                {
                    throw new VellumIntegrityException(
                        $"Failed to decompress gzip dataset '{Path.GetFileName(filePath)}': {ex.Message}",
                        ex);
                }

                if (line is null)
                {
                    yield break;
                }

                lineNumber++;
                if (!string.IsNullOrWhiteSpace(line))
                {
                    firstNonEmptyLine = line;
                    break;
                }
            }

            if (firstNonEmptyLine.TrimStart().StartsWith('['))
            {
                var remaining = await reader.ReadToEndAsync(cancellationToken);
                var fullJson = string.IsNullOrEmpty(remaining)
                    ? firstNonEmptyLine
                    : string.Concat(firstNonEmptyLine, "\n", remaining);

                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(fullJson);
                }
                catch (JsonException ex)
                {
                    throw new VellumIntegrityException(
                        $"Malformed JSON array in '{Path.GetFileName(filePath)}': {ex.Message}",
                        ex);
                }

                using (doc)
                {
                    if (doc.RootElement.ValueKind != JsonValueKind.Array)
                    {
                        throw new VellumIntegrityException(
                            $"Expected a JSON array in '{Path.GetFileName(filePath)}', found {doc.RootElement.ValueKind}.");
                    }

                    var index = 0;
                    foreach (var element in doc.RootElement.EnumerateArray())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        index++;
                        if (element.ValueKind != JsonValueKind.Object)
                        {
                            throw new VellumIntegrityException(
                                $"Expected a JSON object at index {index} of '{Path.GetFileName(filePath)}', found {element.ValueKind}.");
                        }

                        yield return JsonlCatalogRecordReader.ConvertObjectToFields(element);
                    }
                }

                yield break;
            }

            yield return ParseSingleJsonObjectLine(firstNonEmptyLine, lineNumber, filePath);

            while (true)
            {
                string? line;
                try
                {
                    line = await reader.ReadLineAsync(cancellationToken);
                }
                catch (InvalidDataException ex)
                {
                    throw new VellumIntegrityException(
                        $"Failed to decompress gzip dataset '{Path.GetFileName(filePath)}': {ex.Message}",
                        ex);
                }

                if (line is null)
                {
                    break;
                }

                lineNumber++;
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                yield return ParseSingleJsonObjectLine(line, lineNumber, filePath);
            }
        }
        finally
        {
            if (isGzip)
            {
                await inputStream.DisposeAsync();
            }
        }
    }

    private static List<CatalogField> ParseSingleJsonObjectLine(string line, long lineNumber, string filePath)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException ex)
        {
            throw new VellumIntegrityException(
                $"Malformed JSON on line {lineNumber} of '{Path.GetFileName(filePath)}': {ex.Message}",
                ex);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new VellumIntegrityException(
                    $"Expected a JSON object on line {lineNumber} of '{Path.GetFileName(filePath)}', found {doc.RootElement.ValueKind}.");
            }

            return JsonlCatalogRecordReader.ConvertObjectToFields(doc.RootElement);
        }
    }

    private static async IAsyncEnumerable<WorkRecord> StreamMappedWorksAsync(
        IAsyncEnumerable<IReadOnlyList<CatalogField>> records,
        BuildCounters counters,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var fields in records.WithCancellation(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            counters.RowsRead++;

            var mapped = MapArxivWork(fields);
            if (mapped is null)
            {
                counters.RowsSkipped++;
                continue;
            }

            yield return mapped;
        }
    }

    private static int? ResolveYear(
        IReadOnlyList<CatalogField> fields,
        string[] normalizedNames,
        string? externalId)
    {
        var year = ColumnMapper.NormalizeYear(FindField(fields, normalizedNames, s_yearAliases)?.StringValue);
        if (year.HasValue)
        {
            return year;
        }

        year = ColumnMapper.NormalizeYear(FindField(fields, normalizedNames, s_publishedAliases)?.StringValue);
        if (year.HasValue)
        {
            return year;
        }

        var versionsField = FindField(fields, normalizedNames, s_versionsAliases);
        if (versionsField.HasValue)
        {
            year = ExtractYearFromVersions(versionsField.Value);
            if (year.HasValue)
            {
                return year;
            }
        }

        year = ColumnMapper.NormalizeYear(FindField(fields, normalizedNames, s_updateDateAliases)?.StringValue);
        if (year.HasValue)
        {
            return year;
        }

        return TryDeriveYearFromArxivId(externalId);
    }

    private static int? ExtractYearFromVersions(CatalogField versionsField)
    {
        var jsonCandidate = !string.IsNullOrWhiteSpace(versionsField.RawJsonValue)
            ? versionsField.RawJsonValue
            : versionsField.StringValue;

        if (!string.IsNullOrWhiteSpace(jsonCandidate) && jsonCandidate.TrimStart().StartsWith('['))
        {
            try
            {
                using var doc = JsonDocument.Parse(jsonCandidate);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    int? firstCreatedYear = null;
                    foreach (var entry in doc.RootElement.EnumerateArray())
                    {
                        if (entry.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        string? versionTag = null;
                        string? createdText = null;
                        foreach (var prop in entry.EnumerateObject())
                        {
                            if (string.Equals(prop.Name, "version", StringComparison.OrdinalIgnoreCase) &&
                                prop.Value.ValueKind == JsonValueKind.String)
                            {
                                versionTag = prop.Value.GetString();
                            }
                            else if (string.Equals(prop.Name, "created", StringComparison.OrdinalIgnoreCase) &&
                                     prop.Value.ValueKind == JsonValueKind.String)
                            {
                                createdText = prop.Value.GetString();
                            }
                        }

                        var parsedYear = ColumnMapper.NormalizeYear(createdText);
                        if (parsedYear.HasValue)
                        {
                            if (string.Equals(versionTag, "v1", StringComparison.OrdinalIgnoreCase))
                            {
                                return parsedYear;
                            }

                            firstCreatedYear ??= parsedYear;
                        }
                    }

                    if (firstCreatedYear.HasValue)
                    {
                        return firstCreatedYear;
                    }
                }
            }
            catch (JsonException)
            {
            }
        }

        return ColumnMapper.NormalizeYear(versionsField.StringValue);
    }

    private static string? ParseAuthorsParsed(CatalogField field)
    {
        var jsonCandidate = !string.IsNullOrWhiteSpace(field.RawJsonValue)
            ? field.RawJsonValue
            : field.StringValue;

        if (!string.IsNullOrWhiteSpace(jsonCandidate) && jsonCandidate.TrimStart().StartsWith('['))
        {
            try
            {
                using var doc = JsonDocument.Parse(jsonCandidate);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var authors = new List<string>();
                    foreach (var entry in doc.RootElement.EnumerateArray())
                    {
                        if (entry.ValueKind == JsonValueKind.Array)
                        {
                            var tuple = new List<string>(3);
                            foreach (var part in entry.EnumerateArray())
                            {
                                tuple.Add(part.ValueKind == JsonValueKind.String
                                    ? (part.GetString() ?? string.Empty).Trim()
                                    : string.Empty);
                            }

                            if (tuple.Count == 0)
                            {
                                continue;
                            }

                            // Standard arXiv authors_parsed tuple order: [last_name, first_name, suffix]
                            var last = tuple[0];
                            var first = tuple.Count > 1 ? tuple[1] : string.Empty;
                            var suffix = tuple.Count > 2 ? tuple[2] : string.Empty;

                            var nameParts = new List<string>(3);
                            if (first.Length > 0)
                            {
                                nameParts.Add(first);
                            }

                            if (last.Length > 0)
                            {
                                nameParts.Add(last);
                            }

                            if (suffix.Length > 0)
                            {
                                nameParts.Add(suffix);
                            }

                            var formatted = NormalizeSingleLineText(string.Join(' ', nameParts));
                            if (formatted is not null)
                            {
                                authors.Add(formatted);
                            }
                        }
                        else if (entry.ValueKind == JsonValueKind.String)
                        {
                            var formatted = NormalizeSingleLineText(entry.GetString());
                            if (formatted is not null)
                            {
                                authors.Add(formatted);
                            }
                        }
                    }

                    if (authors.Count > 0)
                    {
                        return string.Join("; ", authors);
                    }
                }
            }
            catch (JsonException)
            {
            }
        }

        return NormalizeSingleLineText(field.StringValue);
    }

    private static string? SerializeArxivMetadata(
        IReadOnlyList<CatalogField> fields,
        string[] normalizedNames)
    {
        var extracted = new List<(string Key, string Value)>(s_metadataFields.Length);
        foreach (var (jsonKey, aliases) in s_metadataFields)
        {
            var matched = FindField(fields, normalizedNames, aliases);
            if (!matched.HasValue || string.IsNullOrWhiteSpace(matched.Value.StringValue))
            {
                continue;
            }

            extracted.Add((jsonKey, matched.Value.StringValue.Trim()));
        }

        if (extracted.Count == 0)
        {
            return null;
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            foreach (var (key, value) in extracted)
            {
                writer.WriteString(key, value);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static CatalogField? FindField(
        IReadOnlyList<CatalogField> fields,
        string[] normalizedNames,
        string[] aliases)
    {
        foreach (var alias in aliases)
        {
            for (var i = 0; i < fields.Count; i++)
            {
                if (!string.Equals(normalizedNames[i], alias, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(fields[i].StringValue) ||
                    !string.IsNullOrWhiteSpace(fields[i].RawJsonValue))
                {
                    return fields[i];
                }
            }
        }

        return null;
    }

    private static bool IsSupportedExtension(string path) =>
        DetectSupportedExtension(path) is not null;

    private static string? DetectSupportedExtension(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        foreach (var ext in s_supportedExtensions)
        {
            if (path.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                return ext;
            }
        }

        return null;
    }

    private static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 64 * 1024,
                useAsync: true);

            var hash = await SHA256.HashDataAsync(stream, cancellationToken);
            return Convert.ToHexStringLower(hash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new VellumOperationalException(
                $"Failed to read dataset file '{filePath}': {ex.Message}",
                ex);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [GeneratedRegex(@"^(\d{2})(\d{2})\.\d{4,5}(?:v\d+)?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex NewArxivIdRegex();

    [GeneratedRegex(@"^(\d{2})(\d{2})\d{3}(?:v\d+)?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex LegacyArxivIdRegex();

    private sealed class BuildCounters
    {
        public long RowsRead { get; set; }
        public long RowsSkipped { get; set; }
    }
}
