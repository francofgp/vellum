using System.Buffers.Text;
using Vellum.Core.Abstractions;

namespace Vellum.Core.Bencode;

public static class BencodeEncoder
{
    public static byte[] Encode(BencodeValue value, int maxDepth = BencodeDecoder.DefaultMaxDepth)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDepth, 1);

        using var buffer = new MemoryStream();
        Encode(value, buffer, maxDepth);
        return buffer.ToArray();
    }

    public static void Encode(BencodeValue value, Stream destination, int maxDepth = BencodeDecoder.DefaultMaxDepth)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDepth, 1);

        WriteValue(value, destination, depth: 0, maxDepth);
    }

    private static void WriteValue(BencodeValue value, Stream destination, int depth, int maxDepth)
    {
        switch (value)
        {
            case BencodeInteger integer:
                WriteInteger(integer.Value, destination);
                break;

            case BencodeBytes bytes:
                WriteBytes(bytes.AsSpan(), destination);
                break;

            case BencodeList list:
                if (depth >= maxDepth)
                {
                    throw new VellumIntegrityException(
                        $"Bencode nesting depth exceeds maximum allowed depth of {maxDepth}.");
                }

                destination.WriteByte((byte)'l');
                foreach (var item in list.Items)
                {
                    ArgumentNullException.ThrowIfNull(item);
                    WriteValue(item, destination, depth + 1, maxDepth);
                }

                destination.WriteByte((byte)'e');
                break;

            case BencodeDictionary dictionary:
                if (depth >= maxDepth)
                {
                    throw new VellumIntegrityException(
                        $"Bencode nesting depth exceeds maximum allowed depth of {maxDepth}.");
                }

                var sorted = dictionary.Entries.ToArray();
                Array.Sort(sorted, static (left, right) =>
                    left.Key.AsSpan().SequenceCompareTo(right.Key.AsSpan()));

                destination.WriteByte((byte)'d');
                for (var i = 0; i < sorted.Length; i++)
                {
                    if (i > 0 && sorted[i - 1].Key.AsSpan().SequenceEqual(sorted[i].Key.AsSpan()))
                    {
                        throw new VellumIntegrityException(
                            $"Cannot encode Bencode dictionary with duplicate key '{sorted[i].Key.AsUtf8String()}'.");
                    }

                    ArgumentNullException.ThrowIfNull(sorted[i].Value);
                    WriteBytes(sorted[i].Key.AsSpan(), destination);
                    WriteValue(sorted[i].Value, destination, depth + 1, maxDepth);
                }

                destination.WriteByte((byte)'e');
                break;

            default:
                throw new ArgumentException($"Unsupported Bencode value type '{value.GetType().Name}'.", nameof(value));
        }
    }

    private static void WriteInteger(long value, Stream destination)
    {
        Span<byte> scratch = stackalloc byte[32];
        if (!Utf8Formatter.TryFormat(value, scratch, out var written))
        {
            throw new InvalidOperationException("Failed to format Bencode integer.");
        }

        destination.WriteByte((byte)'i');
        destination.Write(scratch[..written]);
        destination.WriteByte((byte)'e');
    }

    private static void WriteBytes(ReadOnlySpan<byte> bytes, Stream destination)
    {
        Span<byte> scratch = stackalloc byte[16];
        if (!Utf8Formatter.TryFormat(bytes.Length, scratch, out var written))
        {
            throw new InvalidOperationException("Failed to format Bencode byte string length.");
        }

        destination.Write(scratch[..written]);
        destination.WriteByte((byte)':');
        if (!bytes.IsEmpty)
        {
            destination.Write(bytes);
        }
    }
}
