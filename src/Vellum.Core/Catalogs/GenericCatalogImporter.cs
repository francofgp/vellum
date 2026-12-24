using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Vellum.Core.Abstractions;

namespace Vellum.Core.Catalogs;

public sealed class GenericCatalogImporter
{
    public const string ProviderName = "import";

    private readonly CatalogBuilder _catalogBuilder;
    private readonly IReadOnlyList<ICatalogRecordReader> _readers;

    public GenericCatalogImporter(
        CatalogBuilder catalogBuilder,
        IEnumerable<ICatalogRecordReader> readers)
    {
        ArgumentNullException.ThrowIfNull(catalogBuilder);
        ArgumentNullException.ThrowIfNull(readers);

        _catalogBuilder = catalogBuilder;
        _readers = [.. readers];
    }

    public async Task<CatalogImportResult> ImportAsync(
        CatalogImportRequest request,
        Action<string>? reportProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.LibraryDirectory))
        {
            throw new VellumUsageException("Library Directory must not be empty.");
        }

        var catalogName = CatalogNameValidator.Validate(request.CatalogName);

        if (string.IsNullOrWhiteSpace(request.SourceFilePath))
        {
            throw new VellumUsageException("Dataset file path must not be empty.");
        }

        var fullSourcePath = Path.GetFullPath(request.SourceFilePath);
        if (!File.Exists(fullSourcePath))
        {
            throw new VellumOperationalException($"Dataset file not found: '{fullSourcePath}'.");
        }

        var reader = FindReader(fullSourcePath);
        if (reader is null)
        {
            throw new VellumUsageException(
                $"Unsupported dataset format for '{Path.GetFileName(fullSourcePath)}'. Supported extensions: .parquet, .jsonl, .jsonl.gz, .ndjson, .ndjson.gz, .csv, .csv.gz.");
        }

        var stopwatch = Stopwatch.StartNew();

        reportProgress?.Invoke($"Computing SHA-256 for {Path.GetFileName(fullSourcePath)}...");
        var sourceSha256 = await ComputeFileSha256Async(fullSourcePath, cancellationToken);

        reportProgress?.Invoke($"Importing Works from {Path.GetFileName(fullSourcePath)} into Catalog '{catalogName}'...");

        var counters = new ImportCounters();

        await using var fileStream = new FileStream(
            fullSourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 64 * 1024,
            useAsync: true);

        var buildOptions = new CatalogBuildOptions
        {
            LibraryDirectory = request.LibraryDirectory,
            CatalogName = catalogName,
            Provider = ProviderName,
            SourceSha256 = sourceSha256,
            BatchSize = request.BatchSize
        };

        var workStream = StreamMappedWorksAsync(
            reader,
            fileStream,
            fullSourcePath,
            request.ColumnOverrides,
            request.KeepExtra,
            counters,
            cancellationToken);

        var buildResult = await _catalogBuilder.BuildAsync(
            buildOptions,
            workStream,
            reportProgress,
            cancellationToken);

        stopwatch.Stop();

        return new CatalogImportResult(
            Catalog: buildResult.Catalog,
            RowsRead: counters.RowsRead,
            WorksImported: buildResult.WorksImported,
            RowsSkipped: counters.RowsSkipped + buildResult.RowsSkipped,
            DurationMs: stopwatch.ElapsedMilliseconds);
    }

    private ICatalogRecordReader? FindReader(string filePath)
    {
        foreach (var reader in _readers)
        {
            if (reader.CanRead(filePath))
            {
                return reader;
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

    private static async IAsyncEnumerable<WorkRecord> StreamMappedWorksAsync(
        ICatalogRecordReader reader,
        Stream stream,
        string filePath,
        ColumnMappingOverrides? overrides,
        bool keepExtra,
        ImportCounters counters,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var fields in reader.ReadRecordsAsync(stream, filePath, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            counters.RowsRead++;

            var mapped = ColumnMapper.Map(fields, overrides, keepExtra);
            if (mapped is null)
            {
                counters.RowsSkipped++;
                continue;
            }

            yield return mapped;
        }
    }

    private sealed class ImportCounters
    {
        public long RowsRead { get; set; }
        public long RowsSkipped { get; set; }
    }
}
