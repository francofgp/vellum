using System.Buffers.Text;
using Vellum.Core.Abstractions;

namespace Vellum.Core.Bencode;

public static class BencodeDecoder
{
    public const int DefaultMaxDepth = 64;

    public static BencodeValue Decode(ReadOnlySpan<byte> data, int maxDepth = DefaultMaxDepth)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDepth, 1);

        if (data.IsEmpty)
        {
            throw new VellumIntegrityException("Bencode input is empty.");
        }

        var offset = 0;
        var value = ParseValue(data, ref offset, depth: 0, maxDepth);

        if (offset != data.Length)
        {
            throw new VellumIntegrityException(
                $"Unexpected trailing data in Bencode input at byte offset {offset} ({data.Length - offset} trailing byte(s)).");
        }

        return value;
    }

    private static BencodeValue ParseValue(ReadOnlySpan<byte> data, ref int offset, int depth, int maxDepth)
    {
        if (offset >= data.Length)
        {
            throw new VellumIntegrityException("Unexpected end of Bencode input.");
        }

        var token = data[offset];
        return token switch
        {
            (byte)'i' => ParseInteger(data, ref offset),
            (byte)'l' => ParseList(data, ref offset, depth, maxDepth),
            (byte)'d' => ParseDictionary(data, ref offset, depth, maxDepth),
            >= (byte)'0' and <= (byte)'9' => ParseBytes(data, ref offset),
            (byte)'-' => throw new VellumIntegrityException(
                $"Invalid Bencode byte string at offset {offset}: negative length is not allowed."),
            _ => throw new VellumIntegrityException(
                $"Unexpected byte 0x{token:X2} at offset {offset} in Bencode input.")
        };
    }

    private static BencodeInteger ParseInteger(ReadOnlySpan<byte> data, ref int offset)
    {
        var startOffset = offset;
        offset++; // consume 'i'

        var endRel = data[offset..].IndexOf((byte)'e');
        if (endRel < 0)
        {
            throw new VellumIntegrityException(
                $"Unterminated Bencode integer starting at offset {startOffset}.");
        }

        var digits = data.Slice(offset, endRel);
        if (digits.IsEmpty)
        {
            throw new VellumIntegrityException(
                $"Empty Bencode integer at offset {startOffset}.");
        }

        var isNegative = digits[0] == (byte)'-';
        var digitStart = isNegative ? 1 : 0;

        if (isNegative)
        {
            if (digits.Length == 1)
            {
                throw new VellumIntegrityException(
                    $"Invalid Bencode integer at offset {startOffset}: missing digits after '-'.");
            }

            if (digits[1] == (byte)'0')
            {
                throw new VellumIntegrityException(
                    $"Invalid Bencode integer at offset {startOffset}: negative zero and leading zeros are not allowed.");
            }
        }
        else if (digits[0] == (byte)'0' && digits.Length > 1)
        {
            throw new VellumIntegrityException(
                $"Invalid Bencode integer at offset {startOffset}: leading zeros are not allowed.");
        }

        for (var i = digitStart; i < digits.Length; i++)
        {
            if (digits[i] is < (byte)'0' or > (byte)'9')
            {
                throw new VellumIntegrityException(
                    $"Invalid Bencode integer at offset {startOffset}: non-digit byte 0x{digits[i]:X2}.");
            }
        }

        if (!Utf8Parser.TryParse(digits, out long value, out var consumed) || consumed != digits.Length)
        {
            throw new VellumIntegrityException(
                $"Bencode integer at offset {startOffset} overflows 64-bit signed integer range.");
        }

        offset += endRel + 1; // consume digits and 'e'
        return new BencodeInteger(value, startOffset, offset - startOffset);
    }

    private static BencodeBytes ParseBytes(ReadOnlySpan<byte> data, ref int offset)
    {
        var startOffset = offset;
        var colonRel = data[offset..].IndexOf((byte)':');
        if (colonRel < 0)
        {
            throw new VellumIntegrityException(
                $"Unterminated Bencode byte string length prefix at offset {startOffset}.");
        }

        var lengthSlice = data.Slice(offset, colonRel);
        if (lengthSlice.IsEmpty)
        {
            throw new VellumIntegrityException(
                $"Missing Bencode byte string length at offset {startOffset}.");
        }

        if (lengthSlice[0] == (byte)'0' && lengthSlice.Length > 1)
        {
            throw new VellumIntegrityException(
                $"Invalid Bencode byte string at offset {startOffset}: leading zero in length prefix.");
        }

        for (var i = 0; i < lengthSlice.Length; i++)
        {
            if (lengthSlice[i] is < (byte)'0' or > (byte)'9')
            {
                throw new VellumIntegrityException(
                    $"Invalid Bencode byte string length at offset {startOffset}: non-digit byte 0x{lengthSlice[i]:X2}.");
            }
        }

        if (!Utf8Parser.TryParse(lengthSlice, out long byteLength, out var consumed) ||
            consumed != lengthSlice.Length ||
            byteLength < 0)
        {
            throw new VellumIntegrityException(
                $"Invalid Bencode byte string length at offset {startOffset}.");
        }

        var contentStart = offset + colonRel + 1;
        var remaining = data.Length - contentStart;
        if (byteLength > remaining)
        {
            throw new VellumIntegrityException(
                $"Truncated Bencode byte string at offset {startOffset}: declared length {byteLength} exceeds remaining {remaining} byte(s).");
        }

        var count = (int)byteLength;
        var bytes = count == 0 ? [] : data.Slice(contentStart, count).ToArray();
        offset = contentStart + count;

        return new BencodeBytes(bytes, startOffset, offset - startOffset, takeOwnership: true);
    }

    private static BencodeList ParseList(ReadOnlySpan<byte> data, ref int offset, int depth, int maxDepth)
    {
        if (depth >= maxDepth)
        {
            throw new VellumIntegrityException(
                $"Bencode nesting depth exceeds maximum allowed depth of {maxDepth}.");
        }

        var startOffset = offset;
        offset++; // consume 'l'

        var items = new List<BencodeValue>();
        while (offset < data.Length && data[offset] != (byte)'e')
        {
            items.Add(ParseValue(data, ref offset, depth + 1, maxDepth));
        }

        if (offset >= data.Length)
        {
            throw new VellumIntegrityException(
                $"Unterminated Bencode list starting at offset {startOffset}.");
        }

        offset++; // consume 'e'
        return new BencodeList(items, startOffset, offset - startOffset);
    }

    private static BencodeDictionary ParseDictionary(ReadOnlySpan<byte> data, ref int offset, int depth, int maxDepth)
    {
        if (depth >= maxDepth)
        {
            throw new VellumIntegrityException(
                $"Bencode nesting depth exceeds maximum allowed depth of {maxDepth}.");
        }

        var startOffset = offset;
        offset++; // consume 'd'

        var entries = new List<KeyValuePair<BencodeBytes, BencodeValue>>();
        BencodeBytes? previousKey = null;

        while (offset < data.Length && data[offset] != (byte)'e')
        {
            if (data[offset] is < (byte)'0' or > (byte)'9')
            {
                throw new VellumIntegrityException(
                    $"Bencode dictionary keys must be byte strings (unexpected byte 0x{data[offset]:X2} at offset {offset}).");
            }

            var key = ParseBytes(data, ref offset);

            if (previousKey is not null)
            {
                var comparison = previousKey.AsSpan().SequenceCompareTo(key.AsSpan());
                if (comparison == 0)
                {
                    throw new VellumIntegrityException(
                        $"Duplicate key '{key.AsUtf8String()}' in Bencode dictionary at offset {key.StartOffset}.");
                }

                if (comparison > 0)
                {
                    throw new VellumIntegrityException(
                        $"Unsorted keys in Bencode dictionary at offset {key.StartOffset}: keys must be strictly sorted in ascending lexicographical byte order.");
                }
            }

            previousKey = key;

            if (offset >= data.Length || data[offset] == (byte)'e')
            {
                throw new VellumIntegrityException(
                    $"Bencode dictionary key at offset {key.StartOffset} is missing its corresponding value.");
            }

            var value = ParseValue(data, ref offset, depth + 1, maxDepth);
            entries.Add(new KeyValuePair<BencodeBytes, BencodeValue>(key, value));
        }

        if (offset >= data.Length)
        {
            throw new VellumIntegrityException(
                $"Unterminated Bencode dictionary starting at offset {startOffset}.");
        }

        offset++; // consume 'e'
        return new BencodeDictionary(entries, startOffset, offset - startOffset);
    }
}
