using System.Diagnostics.CodeAnalysis;
using System.Text;
using Vellum.Core.Abstractions;

namespace Vellum.Core.Bencode;

public abstract class BencodeValue
{
    protected BencodeValue(int startOffset, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(startOffset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);

        StartOffset = startOffset;
        Length = length;
    }

    public int StartOffset { get; }

    public int Length { get; }

    public ReadOnlySpan<byte> GetRawSpan(ReadOnlySpan<byte> source)
    {
        if (Length <= 0 || StartOffset + Length > source.Length)
        {
            throw new InvalidOperationException(
                "Bencode value does not carry a valid source byte span within the provided buffer.");
        }

        return source.Slice(StartOffset, Length);
    }
}

public sealed class BencodeInteger : BencodeValue
{
    public BencodeInteger(long value, int startOffset = 0, int length = 0)
        : base(startOffset, length)
    {
        Value = value;
    }

    public long Value { get; }
}

public sealed class BencodeBytes : BencodeValue
{
    private static readonly UTF8Encoding s_strictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    private readonly byte[] _bytes;

    public BencodeBytes(ReadOnlySpan<byte> bytes, int startOffset = 0, int length = 0)
        : base(startOffset, length)
    {
        _bytes = bytes.ToArray();
    }

    internal BencodeBytes(byte[] ownedBytes, int startOffset, int length, bool takeOwnership)
        : base(startOffset, length)
    {
        _bytes = takeOwnership ? ownedBytes : ownedBytes.ToArray();
    }

    public ReadOnlyMemory<byte> Value => _bytes;

    public ReadOnlySpan<byte> AsSpan() => _bytes;

    public string AsUtf8String() => Encoding.UTF8.GetString(_bytes);

    public string AsStrictUtf8String(string fieldDescription = "Bencode string")
    {
        try
        {
            return s_strictUtf8.GetString(_bytes);
        }
        catch (DecoderFallbackException ex)
        {
            throw new VellumIntegrityException(
                $"Invalid UTF-8 byte sequence in {fieldDescription}.",
                ex);
        }
    }

    public static BencodeBytes FromUtf8(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new BencodeBytes(Encoding.UTF8.GetBytes(value), 0, 0, takeOwnership: true);
    }
}

public sealed class BencodeList : BencodeValue
{
    public BencodeList(IReadOnlyList<BencodeValue> items, int startOffset = 0, int length = 0)
        : base(startOffset, length)
    {
        ArgumentNullException.ThrowIfNull(items);
        Items = items;
    }

    public IReadOnlyList<BencodeValue> Items { get; }
}

public sealed class BencodeDictionary : BencodeValue
{
    public BencodeDictionary(
        IReadOnlyList<KeyValuePair<BencodeBytes, BencodeValue>> entries,
        int startOffset = 0,
        int length = 0)
        : base(startOffset, length)
    {
        ArgumentNullException.ThrowIfNull(entries);
        Entries = entries;
    }

    public IReadOnlyList<KeyValuePair<BencodeBytes, BencodeValue>> Entries { get; }

    public bool TryGetValue(string utf8Key, [NotNullWhen(true)] out BencodeValue? value)
    {
        ArgumentNullException.ThrowIfNull(utf8Key);
        var keyBytes = Encoding.UTF8.GetBytes(utf8Key);
        return TryGetValue(keyBytes.AsSpan(), out value);
    }

    public bool TryGetValue(ReadOnlySpan<byte> key, [NotNullWhen(true)] out BencodeValue? value)
    {
        foreach (var pair in Entries)
        {
            if (pair.Key.AsSpan().SequenceEqual(key))
            {
                value = pair.Value;
                return true;
            }
        }

        value = null;
        return false;
    }

    public BencodeValue? GetValueOrDefault(string utf8Key) =>
        TryGetValue(utf8Key, out var value) ? value : null;

    public static BencodeDictionary FromUtf8Keys(params (string Key, BencodeValue Value)[] pairs)
    {
        ArgumentNullException.ThrowIfNull(pairs);

        var list = new KeyValuePair<BencodeBytes, BencodeValue>[pairs.Length];
        for (var i = 0; i < pairs.Length; i++)
        {
            list[i] = new KeyValuePair<BencodeBytes, BencodeValue>(
                BencodeBytes.FromUtf8(pairs[i].Key),
                pairs[i].Value);
        }

        return new BencodeDictionary(list);
    }
}
