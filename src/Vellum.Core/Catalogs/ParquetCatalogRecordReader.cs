using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Parquet;
using Parquet.Data;
using Parquet.Schema;
using Vellum.Core.Abstractions;

namespace Vellum.Core.Catalogs;

public sealed class ParquetCatalogRecordReader : ICatalogRecordReader
{
    public bool CanRead(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        return filePath.EndsWith(".parquet", StringComparison.OrdinalIgnoreCase);
    }

    public async IAsyncEnumerable<IReadOnlyList<CatalogField>> ReadRecordsAsync(
        Stream stream,
        string filePath,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        MemoryStream? bufferedStream = null;
        Stream readableStream = stream;
        if (!stream.CanSeek)
        {
            bufferedStream = new MemoryStream();
            await stream.CopyToAsync(bufferedStream, cancellationToken);
            bufferedStream.Position = 0;
            readableStream = bufferedStream;
        }

        var readerOptions = new ParquetOptions
        {
            UseDateOnlyTypeForDates = true
        };

        ParquetReader parquetReader;
        try
        {
            parquetReader = await ParquetReader.CreateAsync(
                readableStream,
                parquetOptions: readerOptions,
                leaveStreamOpen: true,
                cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException)
        {
            if (bufferedStream is not null)
            {
                await bufferedStream.DisposeAsync();
            }

            throw;
        }
        catch (Exception ex) when (ex is IOException or ParquetException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            if (bufferedStream is not null)
            {
                await bufferedStream.DisposeAsync();
            }

            throw new VellumIntegrityException(
                $"Malformed Parquet dataset '{Path.GetFileName(filePath)}': {ex.Message}",
                ex);
        }

        try
        {
            var bindings = BuildColumnBindings(parquetReader.Schema);
            if (bindings.Count == 0)
            {
                yield break;
            }

            for (var rgIndex = 0; rgIndex < parquetReader.RowGroupCount; rgIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                using var rowGroupReader = parquetReader.OpenRowGroupReader(rgIndex);
                if (rowGroupReader.RowCount <= 0)
                {
                    continue;
                }

                if (rowGroupReader.RowCount > int.MaxValue)
                {
                    throw new VellumOperationalException(
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Parquet row group {0} in '{1}' has {2} rows, exceeding maximum supported row group size.",
                            rgIndex,
                            Path.GetFileName(filePath),
                            rowGroupReader.RowCount));
                }

                var rowCount = (int)rowGroupReader.RowCount;
                var columnValues = new ColumnCell[bindings.Count][];

                try
                {
                    for (var colIndex = 0; colIndex < bindings.Count; colIndex++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        columnValues[colIndex] = await ReadBindingAsync(
                            rowGroupReader,
                            bindings[colIndex],
                            rowCount,
                            cancellationToken);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (VellumException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException or ParquetException or InvalidDataException or InvalidOperationException or NotSupportedException)
                {
                    throw new VellumIntegrityException(
                        $"Malformed Parquet row group {rgIndex} in '{Path.GetFileName(filePath)}': {ex.Message}",
                        ex);
                }

                for (var rowIndex = 0; rowIndex < rowCount; rowIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var fields = new CatalogField[bindings.Count];
                    for (var colIndex = 0; colIndex < bindings.Count; colIndex++)
                    {
                        var cell = columnValues[colIndex][rowIndex];
                        fields[colIndex] = new CatalogField(
                            bindings[colIndex].Name,
                            cell.StringValue,
                            cell.RawJsonValue);
                    }

                    yield return fields;
                }
            }
        }
        finally
        {
            await parquetReader.DisposeAsync();
            if (bufferedStream is not null)
            {
                await bufferedStream.DisposeAsync();
            }
        }
    }

    private static List<ColumnBinding> BuildColumnBindings(ParquetSchema schema)
    {
        var bindings = new List<ColumnBinding>();
        foreach (var field in schema.Fields)
        {
            AddFieldBindings(field, namePrefix: null, bindings);
        }

        return bindings;
    }

    private static void AddFieldBindings(Field field, string? namePrefix, List<ColumnBinding> bindings)
    {
        var qualifiedName = string.IsNullOrEmpty(namePrefix)
            ? field.Name
            : $"{namePrefix}.{field.Name}";

        switch (field)
        {
            case DataField dataField:
                if (dataField.MaxRepetitionLevel == 0)
                {
                    bindings.Add(new ScalarColumnBinding(qualifiedName, dataField));
                }
                else if (dataField.MaxRepetitionLevel == 1)
                {
                    bindings.Add(new ListColumnBinding(qualifiedName, dataField));
                }
                else if (dataField.MaxRepetitionLevel == 2)
                {
                    bindings.Add(new NestedListColumnBinding(qualifiedName, dataField));
                }

                break;

            case ListField listField:
                if (listField.Item is DataField itemDataField)
                {
                    bindings.Add(new ListColumnBinding(qualifiedName, itemDataField));
                }
                else if (listField.Item is ListField innerListField && innerListField.Item is DataField nestedLeafField)
                {
                    bindings.Add(new NestedListColumnBinding(qualifiedName, nestedLeafField));
                }
                else if (listField.Item is StructField itemStructField)
                {
                    var leafFields = new List<(string PropertyName, DataField Field)>();
                    foreach (var child in itemStructField.Fields)
                    {
                        if (child is DataField childDataField && childDataField.MaxRepetitionLevel == 1)
                        {
                            leafFields.Add((childDataField.Name, childDataField));
                        }
                    }

                    if (leafFields.Count > 0)
                    {
                        bindings.Add(new StructListColumnBinding(qualifiedName, leafFields));
                    }
                }

                break;

            case StructField structField:
                foreach (var child in structField.Fields)
                {
                    AddFieldBindings(child, qualifiedName, bindings);
                }

                break;
        }
    }

    private static Task<ColumnCell[]> ReadBindingAsync(
        ParquetRowGroupReader rowGroupReader,
        ColumnBinding binding,
        int rowCount,
        CancellationToken cancellationToken) =>
        binding switch
        {
            ScalarColumnBinding scalar => ReadScalarColumnAsync(rowGroupReader, scalar.Field, rowCount, cancellationToken),
            ListColumnBinding list => ReadListColumnAsync(rowGroupReader, list.Field, rowCount, cancellationToken),
            NestedListColumnBinding nested => ReadNestedListColumnAsync(rowGroupReader, nested.Field, rowCount, cancellationToken),
            StructListColumnBinding structList => ReadStructListColumnAsync(rowGroupReader, structList.LeafFields, rowCount, cancellationToken),
            _ => Task.FromResult(new ColumnCell[rowCount])
        };

    private static async Task<ColumnCell[]> ReadScalarColumnAsync(
        ParquetRowGroupReader rowGroupReader,
        DataField field,
        int rowCount,
        CancellationToken cancellationToken)
    {
        var clrType = Nullable.GetUnderlyingType(field.ClrType) ?? field.ClrType;

        if (clrType == typeof(string) || clrType == typeof(ReadOnlyMemory<char>))
        {
            var values = new string?[rowCount];
            await rowGroupReader.ReadAsync(field, values.AsMemory(), repetitionLevels: null, cancellationToken);
            var cells = new ColumnCell[rowCount];
            for (var i = 0; i < rowCount; i++)
            {
                cells[i] = new ColumnCell(values[i], null);
            }

            return cells;
        }

        if (clrType == typeof(byte[]) || clrType == typeof(ReadOnlyMemory<byte>))
        {
            byte[]?[] values = new byte[rowCount][];
            await rowGroupReader.ReadAsync(field, values.AsMemory(), repetitionLevels: null, cancellationToken);
            var cells = new ColumnCell[rowCount];
            for (var i = 0; i < rowCount; i++)
            {
                var bytes = values[i];
                cells[i] = bytes is null
                    ? default
                    : new ColumnCell(Convert.ToHexStringLower(bytes), null);
            }

            return cells;
        }

        if (clrType == typeof(int))
        {
            return await ReadScalarStructAsync<int>(rowGroupReader, field, rowCount, FormatInt32, cancellationToken);
        }

        if (clrType == typeof(long))
        {
            return await ReadScalarStructAsync<long>(rowGroupReader, field, rowCount, FormatInt64, cancellationToken);
        }

        if (clrType == typeof(short))
        {
            return await ReadScalarStructAsync<short>(rowGroupReader, field, rowCount, FormatInt16, cancellationToken);
        }

        if (clrType == typeof(ushort))
        {
            return await ReadScalarStructAsync<ushort>(rowGroupReader, field, rowCount, FormatUInt16, cancellationToken);
        }

        if (clrType == typeof(uint))
        {
            return await ReadScalarStructAsync<uint>(rowGroupReader, field, rowCount, FormatUInt32, cancellationToken);
        }

        if (clrType == typeof(ulong))
        {
            return await ReadScalarStructAsync<ulong>(rowGroupReader, field, rowCount, FormatUInt64, cancellationToken);
        }

        if (clrType == typeof(byte))
        {
            return await ReadScalarStructAsync<byte>(rowGroupReader, field, rowCount, FormatByte, cancellationToken);
        }

        if (clrType == typeof(sbyte))
        {
            return await ReadScalarStructAsync<sbyte>(rowGroupReader, field, rowCount, FormatSByte, cancellationToken);
        }

        if (clrType == typeof(double))
        {
            return await ReadScalarStructAsync<double>(rowGroupReader, field, rowCount, FormatDouble, cancellationToken);
        }

        if (clrType == typeof(float))
        {
            return await ReadScalarStructAsync<float>(rowGroupReader, field, rowCount, FormatSingle, cancellationToken);
        }

        if (clrType == typeof(decimal))
        {
            return await ReadScalarStructAsync<decimal>(rowGroupReader, field, rowCount, FormatDecimal, cancellationToken);
        }

        if (clrType == typeof(BigDecimal))
        {
            return await ReadScalarStructAsync<BigDecimal>(rowGroupReader, field, rowCount, FormatBigDecimal, cancellationToken);
        }

        if (clrType == typeof(bool))
        {
            return await ReadScalarStructAsync<bool>(rowGroupReader, field, rowCount, FormatBoolean, cancellationToken);
        }

        if (clrType == typeof(DateTime))
        {
            return await ReadScalarStructAsync<DateTime>(rowGroupReader, field, rowCount, FormatDateTime, cancellationToken);
        }

        if (clrType == typeof(DateOnly))
        {
            return await ReadScalarStructAsync<DateOnly>(rowGroupReader, field, rowCount, FormatDateOnly, cancellationToken);
        }

        if (clrType == typeof(TimeOnly))
        {
            return await ReadScalarStructAsync<TimeOnly>(rowGroupReader, field, rowCount, FormatTimeOnly, cancellationToken);
        }

        if (clrType == typeof(TimeSpan))
        {
            return await ReadScalarStructAsync<TimeSpan>(rowGroupReader, field, rowCount, FormatTimeSpan, cancellationToken);
        }

        if (clrType == typeof(Guid))
        {
            return await ReadScalarStructAsync<Guid>(rowGroupReader, field, rowCount, FormatGuid, cancellationToken);
        }

        return new ColumnCell[rowCount];
    }

    private static async Task<ColumnCell[]> ReadScalarStructAsync<T>(
        ParquetRowGroupReader rowGroupReader,
        DataField field,
        int rowCount,
        Func<T, ColumnCell> formatter,
        CancellationToken cancellationToken)
        where T : struct
    {
        var cells = new ColumnCell[rowCount];
        if (field.IsNullable)
        {
            var values = new T?[rowCount];
            await rowGroupReader.ReadAsync(field, values.AsMemory(), repetitionLevels: null, cancellationToken);
            for (var i = 0; i < rowCount; i++)
            {
                if (values[i].HasValue)
                {
                    cells[i] = formatter(values[i]!.Value);
                }
            }
        }
        else
        {
            var values = new T[rowCount];
            await rowGroupReader.ReadAsync(field, values.AsMemory(), repetitionLevels: null, cancellationToken);
            for (var i = 0; i < rowCount; i++)
            {
                cells[i] = formatter(values[i]);
            }
        }

        return cells;
    }

    private static async Task<ColumnCell[]> ReadListColumnAsync(
        ParquetRowGroupReader rowGroupReader,
        DataField field,
        int rowCount,
        CancellationToken cancellationToken)
    {
        var perRowItems = await ReadRepeatedItemsPerRowAsync(rowGroupReader, field, rowCount, cancellationToken);
        var cells = new ColumnCell[rowCount];

        for (var row = 0; row < rowCount; row++)
        {
            var items = perRowItems[row];
            if (items is null || items.Count == 0)
            {
                continue;
            }

            var nonEmptyStrings = new List<string>(items.Count);
            foreach (var item in items)
            {
                if (!string.IsNullOrWhiteSpace(item.StringValue))
                {
                    nonEmptyStrings.Add(item.StringValue.Trim());
                }
            }

            var joined = nonEmptyStrings.Count > 0 ? string.Join("; ", nonEmptyStrings) : null;
            var rawJson = SerializeJsonArray(items);
            cells[row] = new ColumnCell(joined, rawJson);
        }

        return cells;
    }

    private static async Task<ColumnCell[]> ReadNestedListColumnAsync(
        ParquetRowGroupReader rowGroupReader,
        DataField field,
        int rowCount,
        CancellationToken cancellationToken)
    {
        var clrType = Nullable.GetUnderlyingType(field.ClrType) ?? field.ClrType;
        if (clrType != typeof(string) && clrType != typeof(ReadOnlyMemory<char>))
        {
            return new ColumnCell[rowCount];
        }

        var numValues = checked((int)(rowGroupReader.GetMetadata(field)?.MetaData?.NumValues ?? 0));
        if (numValues == 0)
        {
            return new ColumnCell[rowCount];
        }

        var values = new ReadOnlyMemory<char>[numValues];
        var defLevels = field.MaxDefinitionLevel > 0 ? new int[numValues] : null;
        var repLevels = field.MaxRepetitionLevel > 0 ? new int[numValues] : null;

        await rowGroupReader.ReadRawAsync(
            field,
            values.AsMemory(),
            defLevels is not null ? defLevels.AsMemory() : null,
            repLevels is not null ? repLevels.AsMemory() : null,
            cancellationToken);

        var rows = new List<List<string?>>?[rowCount];
        var currentRow = -1;
        var valueIndex = 0;
        var maxDef = field.MaxDefinitionLevel;
        List<string?>? currentInner = null;

        for (var slot = 0; slot < numValues; slot++)
        {
            var rep = repLevels is not null ? repLevels[slot] : 0;
            var def = defLevels is not null ? defLevels[slot] : maxDef;

            if (rep == 0)
            {
                currentRow++;
                currentInner = null;
                if (currentRow >= rowCount)
                {
                    break;
                }
            }

            if (currentRow < 0)
            {
                continue;
            }

            if (def < maxDef)
            {
                // Keep nullable element placeholders inside an already-started inner list when only the leaf is null.
                if (field.IsNullable && def == maxDef - 1)
                {
                    rows[currentRow] ??= [];
                    if (rep <= 1 || currentInner is null)
                    {
                        currentInner = [];
                        rows[currentRow]!.Add(currentInner);
                    }

                    currentInner.Add(null);
                }

                continue;
            }

            if (valueIndex >= values.Length)
            {
                continue;
            }

            var val = values[valueIndex++].ToString();
            rows[currentRow] ??= [];

            if (rep <= 1 || currentInner is null)
            {
                currentInner = [];
                rows[currentRow]!.Add(currentInner);
            }

            currentInner.Add(val);
        }

        var cells = new ColumnCell[rowCount];
        for (var row = 0; row < rowCount; row++)
        {
            var outer = rows[row];
            if (outer is null || outer.Count == 0)
            {
                continue;
            }

            var formattedGroups = new List<string>(outer.Count);
            foreach (var inner in outer)
            {
                var nonEmpty = new List<string>(inner.Count);
                foreach (var item in inner)
                {
                    if (!string.IsNullOrWhiteSpace(item))
                    {
                        nonEmpty.Add(item.Trim());
                    }
                }

                if (nonEmpty.Count > 0)
                {
                    formattedGroups.Add(string.Join(' ', nonEmpty));
                }
            }

            var joined = formattedGroups.Count > 0 ? string.Join("; ", formattedGroups) : null;
            var rawJson = SerializeNestedStringArray(outer);
            cells[row] = new ColumnCell(joined, rawJson);
        }

        return cells;
    }

    private static async Task<ColumnCell[]> ReadStructListColumnAsync(
        ParquetRowGroupReader rowGroupReader,
        IReadOnlyList<(string PropertyName, DataField Field)> leafFields,
        int rowCount,
        CancellationToken cancellationToken)
    {
        var leafData = new List<ColumnCell>?[leafFields.Count][];
        for (var i = 0; i < leafFields.Count; i++)
        {
            leafData[i] = await ReadRepeatedItemsPerRowAsync(
                rowGroupReader,
                leafFields[i].Field,
                rowCount,
                preserveNullLeafPlaceholders: true,
                cancellationToken);
        }

        var nameFieldIndex = -1;
        for (var i = 0; i < leafFields.Count; i++)
        {
            if (string.Equals(leafFields[i].PropertyName, "name", StringComparison.OrdinalIgnoreCase))
            {
                nameFieldIndex = i;
                break;
            }
        }

        var cells = new ColumnCell[rowCount];
        for (var row = 0; row < rowCount; row++)
        {
            var entryCount = 0;
            for (var col = 0; col < leafFields.Count; col++)
            {
                var list = leafData[col][row];
                if (list is not null && list.Count > entryCount)
                {
                    entryCount = list.Count;
                }
            }

            if (entryCount == 0)
            {
                continue;
            }

            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false }))
            {
                writer.WriteStartArray();
                for (var entryIdx = 0; entryIdx < entryCount; entryIdx++)
                {
                    writer.WriteStartObject();
                    for (var col = 0; col < leafFields.Count; col++)
                    {
                        var list = leafData[col][row];
                        if (list is null || entryIdx >= list.Count)
                        {
                            continue;
                        }

                        var cell = list[entryIdx];
                        if (cell.StringValue is null && cell.RawJsonValue is null)
                        {
                            continue;
                        }

                        writer.WritePropertyName(leafFields[col].PropertyName);
                        if (!string.IsNullOrWhiteSpace(cell.RawJsonValue))
                        {
                            writer.WriteRawValue(cell.RawJsonValue, skipInputValidation: false);
                        }
                        else
                        {
                            writer.WriteStringValue(cell.StringValue);
                        }
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            var rawJson = Encoding.UTF8.GetString(buffer.WrittenSpan);

            string? stringValue = null;
            if (nameFieldIndex >= 0 && leafData[nameFieldIndex][row] is { Count: > 0 } nameItems)
            {
                var names = new List<string>(nameItems.Count);
                foreach (var item in nameItems)
                {
                    if (!string.IsNullOrWhiteSpace(item.StringValue))
                    {
                        names.Add(item.StringValue.Trim());
                    }
                }

                if (names.Count > 0)
                {
                    stringValue = string.Join("; ", names);
                }
            }

            cells[row] = new ColumnCell(stringValue ?? rawJson, rawJson);
        }

        return cells;
    }

    private static Task<List<ColumnCell>?[]> ReadRepeatedItemsPerRowAsync(
        ParquetRowGroupReader rowGroupReader,
        DataField field,
        int rowCount,
        CancellationToken cancellationToken) =>
        ReadRepeatedItemsPerRowAsync(rowGroupReader, field, rowCount, preserveNullLeafPlaceholders: false, cancellationToken);

    private static Task<List<ColumnCell>?[]> ReadRepeatedItemsPerRowAsync(
        ParquetRowGroupReader rowGroupReader,
        DataField field,
        int rowCount,
        bool preserveNullLeafPlaceholders,
        CancellationToken cancellationToken)
    {
        var clrType = Nullable.GetUnderlyingType(field.ClrType) ?? field.ClrType;

        if (clrType == typeof(string) || clrType == typeof(ReadOnlyMemory<char>))
        {
            return ReadRepeatedStructColumnAsync<ReadOnlyMemory<char>>(
                rowGroupReader,
                field,
                rowCount,
                FormatCharMemory,
                preserveNullLeafPlaceholders,
                cancellationToken);
        }

        if (clrType == typeof(byte[]) || clrType == typeof(ReadOnlyMemory<byte>))
        {
            return ReadRepeatedStructColumnAsync<ReadOnlyMemory<byte>>(
                rowGroupReader,
                field,
                rowCount,
                FormatByteMemory,
                preserveNullLeafPlaceholders,
                cancellationToken);
        }

        if (clrType == typeof(int))
        {
            return ReadRepeatedStructColumnAsync<int>(rowGroupReader, field, rowCount, FormatInt32, preserveNullLeafPlaceholders, cancellationToken);
        }

        if (clrType == typeof(long))
        {
            return ReadRepeatedStructColumnAsync<long>(rowGroupReader, field, rowCount, FormatInt64, preserveNullLeafPlaceholders, cancellationToken);
        }

        if (clrType == typeof(short))
        {
            return ReadRepeatedStructColumnAsync<short>(rowGroupReader, field, rowCount, FormatInt16, preserveNullLeafPlaceholders, cancellationToken);
        }

        if (clrType == typeof(double))
        {
            return ReadRepeatedStructColumnAsync<double>(rowGroupReader, field, rowCount, FormatDouble, preserveNullLeafPlaceholders, cancellationToken);
        }

        if (clrType == typeof(float))
        {
            return ReadRepeatedStructColumnAsync<float>(rowGroupReader, field, rowCount, FormatSingle, preserveNullLeafPlaceholders, cancellationToken);
        }

        if (clrType == typeof(decimal))
        {
            return ReadRepeatedStructColumnAsync<decimal>(rowGroupReader, field, rowCount, FormatDecimal, preserveNullLeafPlaceholders, cancellationToken);
        }

        if (clrType == typeof(bool))
        {
            return ReadRepeatedStructColumnAsync<bool>(rowGroupReader, field, rowCount, FormatBoolean, preserveNullLeafPlaceholders, cancellationToken);
        }

        if (clrType == typeof(DateTime))
        {
            return ReadRepeatedStructColumnAsync<DateTime>(rowGroupReader, field, rowCount, FormatDateTime, preserveNullLeafPlaceholders, cancellationToken);
        }

        if (clrType == typeof(DateOnly))
        {
            return ReadRepeatedStructColumnAsync<DateOnly>(rowGroupReader, field, rowCount, FormatDateOnly, preserveNullLeafPlaceholders, cancellationToken);
        }

        if (clrType == typeof(Guid))
        {
            return ReadRepeatedStructColumnAsync<Guid>(rowGroupReader, field, rowCount, FormatGuid, preserveNullLeafPlaceholders, cancellationToken);
        }

        return Task.FromResult(new List<ColumnCell>?[rowCount]);
    }

    private static async Task<List<ColumnCell>?[]> ReadRepeatedStructColumnAsync<T>(
        ParquetRowGroupReader rowGroupReader,
        DataField field,
        int rowCount,
        Func<T, ColumnCell> formatter,
        bool preserveNullLeafPlaceholders,
        CancellationToken cancellationToken)
        where T : struct
    {
        var numValues = checked((int)(rowGroupReader.GetMetadata(field)?.MetaData?.NumValues ?? 0));
        if (numValues == 0)
        {
            return new List<ColumnCell>?[rowCount];
        }

        var values = new T[numValues];
        var defLevels = field.MaxDefinitionLevel > 0 ? new int[numValues] : null;
        var repLevels = field.MaxRepetitionLevel > 0 ? new int[numValues] : null;

        await rowGroupReader.ReadRawAsync(
            field,
            values.AsMemory(),
            defLevels is not null ? defLevels.AsMemory() : null,
            repLevels is not null ? repLevels.AsMemory() : null,
            cancellationToken);

        var perRow = new List<ColumnCell>?[rowCount];
        var currentRow = -1;
        var valueIndex = 0;
        var maxDef = field.MaxDefinitionLevel;

        for (var slot = 0; slot < numValues; slot++)
        {
            var rep = repLevels is not null ? repLevels[slot] : 0;
            var def = defLevels is not null ? defLevels[slot] : maxDef;

            if (rep == 0)
            {
                currentRow++;
                if (currentRow >= rowCount)
                {
                    break;
                }
            }

            if (currentRow < 0)
            {
                continue;
            }

            if (def < maxDef)
            {
                if (preserveNullLeafPlaceholders && field.IsNullable && def == maxDef - 1)
                {
                    perRow[currentRow] ??= [];
                    perRow[currentRow]!.Add(default);
                }

                continue;
            }

            if (valueIndex < values.Length)
            {
                perRow[currentRow] ??= [];
                perRow[currentRow]!.Add(formatter(values[valueIndex++]));
            }
        }

        return perRow;
    }

    private static string? SerializeJsonArray(List<ColumnCell> items)
    {
        if (items.Count == 0)
        {
            return null;
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartArray();
            foreach (var item in items)
            {
                if (!string.IsNullOrWhiteSpace(item.RawJsonValue))
                {
                    writer.WriteRawValue(item.RawJsonValue, skipInputValidation: false);
                }
                else if (item.StringValue is not null)
                {
                    writer.WriteStringValue(item.StringValue);
                }
                else
                {
                    writer.WriteNullValue();
                }
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string? SerializeNestedStringArray(List<List<string?>> outer)
    {
        if (outer.Count == 0)
        {
            return null;
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartArray();
            foreach (var inner in outer)
            {
                writer.WriteStartArray();
                foreach (var item in inner)
                {
                    if (item is null)
                    {
                        writer.WriteNullValue();
                    }
                    else
                    {
                        writer.WriteStringValue(item);
                    }
                }

                writer.WriteEndArray();
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static ColumnCell FormatCharMemory(ReadOnlyMemory<char> value) =>
        new(value.ToString(), null);

    private static ColumnCell FormatByteMemory(ReadOnlyMemory<byte> value) =>
        new(Convert.ToHexStringLower(value.Span), null);

    private static ColumnCell FormatInt32(int value)
    {
        var text = value.ToString(CultureInfo.InvariantCulture);
        return new ColumnCell(text, text);
    }

    private static ColumnCell FormatInt64(long value)
    {
        var text = value.ToString(CultureInfo.InvariantCulture);
        return new ColumnCell(text, text);
    }

    private static ColumnCell FormatInt16(short value)
    {
        var text = value.ToString(CultureInfo.InvariantCulture);
        return new ColumnCell(text, text);
    }

    private static ColumnCell FormatUInt16(ushort value)
    {
        var text = value.ToString(CultureInfo.InvariantCulture);
        return new ColumnCell(text, text);
    }

    private static ColumnCell FormatUInt32(uint value)
    {
        var text = value.ToString(CultureInfo.InvariantCulture);
        return new ColumnCell(text, text);
    }

    private static ColumnCell FormatUInt64(ulong value)
    {
        var text = value.ToString(CultureInfo.InvariantCulture);
        return new ColumnCell(text, text);
    }

    private static ColumnCell FormatByte(byte value)
    {
        var text = value.ToString(CultureInfo.InvariantCulture);
        return new ColumnCell(text, text);
    }

    private static ColumnCell FormatSByte(sbyte value)
    {
        var text = value.ToString(CultureInfo.InvariantCulture);
        return new ColumnCell(text, text);
    }

    private static ColumnCell FormatDouble(double value)
    {
        var text = value.ToString("G", CultureInfo.InvariantCulture);
        return new ColumnCell(text, double.IsFinite(value) ? text : null);
    }

    private static ColumnCell FormatSingle(float value)
    {
        var text = value.ToString("G", CultureInfo.InvariantCulture);
        return new ColumnCell(text, float.IsFinite(value) ? text : null);
    }

    private static ColumnCell FormatDecimal(decimal value)
    {
        var text = value.ToString(CultureInfo.InvariantCulture);
        return new ColumnCell(text, text);
    }

    private static ColumnCell FormatBigDecimal(BigDecimal value)
    {
        var text = value.ToString();
        return new ColumnCell(text, null);
    }

    private static ColumnCell FormatBoolean(bool value)
    {
        var text = value ? "true" : "false";
        return new ColumnCell(text, text);
    }

    private static ColumnCell FormatDateTime(DateTime value)
    {
        var text = value.Kind == DateTimeKind.Unspecified
            ? value.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)
            : value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        return new ColumnCell(text, null);
    }

    private static ColumnCell FormatDateOnly(DateOnly value) =>
        new(value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), null);

    private static ColumnCell FormatTimeOnly(TimeOnly value) =>
        new(value.ToString("HH:mm:ss", CultureInfo.InvariantCulture), null);

    private static ColumnCell FormatTimeSpan(TimeSpan value) =>
        new(value.ToString("c", CultureInfo.InvariantCulture), null);

    private static ColumnCell FormatGuid(Guid value) =>
        new(value.ToString("D"), null);

    private readonly record struct ColumnCell(string? StringValue, string? RawJsonValue);

    private abstract record ColumnBinding(string Name);

    private sealed record ScalarColumnBinding(string Name, DataField Field) : ColumnBinding(Name);

    private sealed record ListColumnBinding(string Name, DataField Field) : ColumnBinding(Name);

    private sealed record NestedListColumnBinding(string Name, DataField Field) : ColumnBinding(Name);

    private sealed record StructListColumnBinding(
        string Name,
        IReadOnlyList<(string PropertyName, DataField Field)> LeafFields) : ColumnBinding(Name);
}
