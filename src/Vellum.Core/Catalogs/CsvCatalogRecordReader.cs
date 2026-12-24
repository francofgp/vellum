using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using Vellum.Core.Abstractions;

namespace Vellum.Core.Catalogs;

public sealed class CsvCatalogRecordReader : ICatalogRecordReader
{
    private const int ReadBufferSize = 16 * 1024;

    private enum ParseState
    {
        StartOfField,
        UnquotedField,
        QuotedField,
        AfterClosingQuote
    }

    public bool CanRead(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        return filePath.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ||
               filePath.EndsWith(".csv.gz", StringComparison.OrdinalIgnoreCase);
    }

    public async IAsyncEnumerable<IReadOnlyList<CatalogField>> ReadRecordsAsync(
        Stream stream,
        string filePath,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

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
                bufferSize: ReadBufferSize,
                leaveOpen: true);

            string[]? headers = null;
            await foreach (var row in ReadRowsAsync(reader, filePath, cancellationToken))
            {
                if (headers is null)
                {
                    headers = new string[row.Count];
                    for (var i = 0; i < row.Count; i++)
                    {
                        headers[i] = row[i].Trim();
                    }

                    continue;
                }

                var fields = new List<CatalogField>(headers.Length);
                for (var i = 0; i < headers.Length; i++)
                {
                    var value = i < row.Count ? row[i] : null;
                    fields.Add(new CatalogField(headers[i], value));
                }

                yield return fields;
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

    private static async IAsyncEnumerable<List<string>> ReadRowsAsync(
        StreamReader reader,
        string filePath,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var buffer = new char[ReadBufferSize];
        var state = ParseState.StartOfField;
        var currentRow = new List<string>();
        var currentField = new StringBuilder();
        var hasAnyCharInRow = false;
        var ignoreNextLf = false;
        long lineNumber = 1;

        while (true)
        {
            int charsRead;
            try
            {
                charsRead = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            }
            catch (InvalidDataException ex)
            {
                throw new VellumIntegrityException(
                    $"Failed to decompress gzip dataset '{Path.GetFileName(filePath)}': {ex.Message}",
                    ex);
            }

            if (charsRead == 0)
            {
                break;
            }

            for (var i = 0; i < charsRead; i++)
            {
                var ch = buffer[i];

                if (ignoreNextLf)
                {
                    ignoreNextLf = false;
                    if (ch == '\n')
                    {
                        continue;
                    }
                }

                switch (state)
                {
                    case ParseState.StartOfField:
                        if (ch == '"')
                        {
                            hasAnyCharInRow = true;
                            state = ParseState.QuotedField;
                        }
                        else if (ch == ',')
                        {
                            hasAnyCharInRow = true;
                            currentRow.Add(string.Empty);
                        }
                        else if (ch == '\r')
                        {
                            if (hasAnyCharInRow)
                            {
                                currentRow.Add(string.Empty);
                                yield return currentRow;
                                currentRow = [];
                                hasAnyCharInRow = false;
                            }

                            lineNumber++;
                            ignoreNextLf = true;
                        }
                        else if (ch == '\n')
                        {
                            if (hasAnyCharInRow)
                            {
                                currentRow.Add(string.Empty);
                                yield return currentRow;
                                currentRow = [];
                                hasAnyCharInRow = false;
                            }

                            lineNumber++;
                        }
                        else
                        {
                            hasAnyCharInRow = true;
                            currentField.Append(ch);
                            state = ParseState.UnquotedField;
                        }

                        break;

                    case ParseState.UnquotedField:
                        if (ch == ',')
                        {
                            currentRow.Add(currentField.ToString());
                            currentField.Clear();
                            state = ParseState.StartOfField;
                        }
                        else if (ch == '\r')
                        {
                            currentRow.Add(currentField.ToString());
                            currentField.Clear();
                            yield return currentRow;
                            currentRow = [];
                            hasAnyCharInRow = false;
                            lineNumber++;
                            ignoreNextLf = true;
                            state = ParseState.StartOfField;
                        }
                        else if (ch == '\n')
                        {
                            currentRow.Add(currentField.ToString());
                            currentField.Clear();
                            yield return currentRow;
                            currentRow = [];
                            hasAnyCharInRow = false;
                            lineNumber++;
                            state = ParseState.StartOfField;
                        }
                        else
                        {
                            currentField.Append(ch);
                        }

                        break;

                    case ParseState.QuotedField:
                        if (ch == '"')
                        {
                            state = ParseState.AfterClosingQuote;
                        }
                        else
                        {
                            if (ch == '\n')
                            {
                                lineNumber++;
                            }

                            currentField.Append(ch);
                        }

                        break;

                    case ParseState.AfterClosingQuote:
                        if (ch == '"')
                        {
                            currentField.Append('"');
                            state = ParseState.QuotedField;
                        }
                        else if (ch == ',')
                        {
                            currentRow.Add(currentField.ToString());
                            currentField.Clear();
                            state = ParseState.StartOfField;
                        }
                        else if (ch == '\r')
                        {
                            currentRow.Add(currentField.ToString());
                            currentField.Clear();
                            yield return currentRow;
                            currentRow = [];
                            hasAnyCharInRow = false;
                            lineNumber++;
                            ignoreNextLf = true;
                            state = ParseState.StartOfField;
                        }
                        else if (ch == '\n')
                        {
                            currentRow.Add(currentField.ToString());
                            currentField.Clear();
                            yield return currentRow;
                            currentRow = [];
                            hasAnyCharInRow = false;
                            lineNumber++;
                            state = ParseState.StartOfField;
                        }
                        else
                        {
                            throw new VellumIntegrityException(
                                $"Malformed CSV on line {lineNumber} of '{Path.GetFileName(filePath)}': unexpected character '{ch}' after closing quote.");
                        }

                        break;
                }
            }
        }

        switch (state)
        {
            case ParseState.QuotedField:
                throw new VellumIntegrityException(
                    $"Malformed CSV on line {lineNumber} of '{Path.GetFileName(filePath)}': unterminated quoted field.");

            case ParseState.UnquotedField:
            case ParseState.AfterClosingQuote:
                currentRow.Add(currentField.ToString());
                currentField.Clear();
                yield return currentRow;
                break;

            case ParseState.StartOfField:
                if (hasAnyCharInRow)
                {
                    currentRow.Add(string.Empty);
                    yield return currentRow;
                }

                break;
        }
    }
}
