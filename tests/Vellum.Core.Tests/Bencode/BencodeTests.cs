using System.Text;
using Vellum.Core.Abstractions;
using Vellum.Core.Bencode;

namespace Vellum.Core.Tests.Bencode;

public sealed class BencodeTests
{
    [Theory]
    [InlineData("i0e", 0L)]
    [InlineData("i1e", 1L)]
    [InlineData("i-1e", -1L)]
    [InlineData("i42e", 42L)]
    [InlineData("i9223372036854775807e", long.MaxValue)]
    [InlineData("i-9223372036854775808e", long.MinValue)]
    public void Decode_ValidIntegers_ParsesExactValueAndSpan(string raw, long expected)
    {
        var bytes = Encoding.ASCII.GetBytes(raw);

        var decoded = BencodeDecoder.Decode(bytes);

        var integer = Assert.IsType<BencodeInteger>(decoded);
        Assert.Equal(expected, integer.Value);
        Assert.Equal(0, integer.StartOffset);
        Assert.Equal(bytes.Length, integer.Length);
        Assert.True(integer.GetRawSpan(bytes).SequenceEqual(bytes));
    }

    [Theory]
    [InlineData("ie")]
    [InlineData("i-e")]
    [InlineData("i-0e")]
    [InlineData("i00e")]
    [InlineData("i01e")]
    [InlineData("i-01e")]
    [InlineData("i+1e")]
    [InlineData("i 1e")]
    [InlineData("i1 e")]
    [InlineData("i1.5e")]
    [InlineData("i1ae")]
    [InlineData("i123")]
    [InlineData("i9223372036854775808e")]
    [InlineData("i-9223372036854775809e")]
    [InlineData("i99999999999999999999999999e")]
    public void Decode_InvalidIntegers_ThrowsIntegrityException(string raw)
    {
        var bytes = Encoding.ASCII.GetBytes(raw);

        var ex = Assert.Throws<VellumIntegrityException>(() => BencodeDecoder.Decode(bytes));
        Assert.Equal(CliExitCodes.IntegrityError, ex.ExitCode);
    }

    [Fact]
    public void Decode_ValidByteStrings_SupportsEmptyAsciiAndBinary()
    {
        var empty = Assert.IsType<BencodeBytes>(BencodeDecoder.Decode("0:"u8));
        Assert.Empty(empty.AsSpan().ToArray());
        Assert.Equal(0, empty.StartOffset);
        Assert.Equal(2, empty.Length);

        var ascii = Assert.IsType<BencodeBytes>(BencodeDecoder.Decode("4:spam"u8));
        Assert.Equal("spam", ascii.AsUtf8String());
        Assert.Equal(6, ascii.Length);

        byte[] binaryInput = [(byte)'5', (byte)':', 0x00, 0x7F, 0x80, 0xFF, (byte)'e'];
        var binary = Assert.IsType<BencodeBytes>(BencodeDecoder.Decode(binaryInput));
        Assert.Equal(new byte[] { 0x00, 0x7F, 0x80, 0xFF, (byte)'e' }, binary.AsSpan().ToArray());
    }

    [Theory]
    [InlineData("-1:a")]
    [InlineData("00:")]
    [InlineData("01:a")]
    [InlineData("5:abc")]
    [InlineData("4spam")]
    [InlineData(":spam")]
    [InlineData("1a:x")]
    [InlineData("9999999999999999999999:a")]
    public void Decode_InvalidByteStrings_ThrowsIntegrityException(string raw)
    {
        var bytes = Encoding.ASCII.GetBytes(raw);

        var ex = Assert.Throws<VellumIntegrityException>(() => BencodeDecoder.Decode(bytes));
        Assert.Equal(CliExitCodes.IntegrityError, ex.ExitCode);
    }

    [Fact]
    public void Decode_ValidListsAndNestedDictionaries_RecordsExactByteSpans()
    {
        var raw = "d8:announce16:http://127.0.0.14:infod1:ai1e1:bl2:xyi-7eee1:z0:e"u8;

        var decoded = BencodeDecoder.Decode(raw);

        var root = Assert.IsType<BencodeDictionary>(decoded);
        Assert.Equal(0, root.StartOffset);
        Assert.Equal(raw.Length, root.Length);
        Assert.Equal(3, root.Entries.Count);

        Assert.True(root.TryGetValue("info", out var infoVal));
        var infoDict = Assert.IsType<BencodeDictionary>(infoVal);
        Assert.Equal("d1:ai1e1:bl2:xyi-7eee", Encoding.ASCII.GetString(infoDict.GetRawSpan(raw)));

        Assert.True(infoDict.TryGetValue("b", out var listVal));
        var list = Assert.IsType<BencodeList>(listVal);
        Assert.Equal(2, list.Items.Count);
        Assert.Equal("xy", Assert.IsType<BencodeBytes>(list.Items[0]).AsUtf8String());
        Assert.Equal(-7L, Assert.IsType<BencodeInteger>(list.Items[1]).Value);
    }

    [Fact]
    public void Decode_DictionaryKeyOrdering_UsesUnsignedByteOrder()
    {
        // 0x7F (127) < 0x80 (128) < 0xFF (255) in unsigned byte order.
        byte[] valid =
        [
            (byte)'d',
            (byte)'1', (byte)':', 0x7F, (byte)'i', (byte)'1', (byte)'e',
            (byte)'1', (byte)':', 0x80, (byte)'i', (byte)'2', (byte)'e',
            (byte)'1', (byte)':', 0xFF, (byte)'i', (byte)'3', (byte)'e',
            (byte)'e'
        ];

        var dict = Assert.IsType<BencodeDictionary>(BencodeDecoder.Decode(valid));
        Assert.Equal(3, dict.Entries.Count);

        byte[] unsorted =
        [
            (byte)'d',
            (byte)'1', (byte)':', 0x80, (byte)'i', (byte)'1', (byte)'e',
            (byte)'1', (byte)':', 0x7F, (byte)'i', (byte)'2', (byte)'e',
            (byte)'e'
        ];

        Assert.Throws<VellumIntegrityException>(() => BencodeDecoder.Decode(unsorted));
    }

    [Theory]
    [InlineData("")]
    [InlineData("l")]
    [InlineData("li1e")]
    [InlineData("d")]
    [InlineData("d1:ae")]
    [InlineData("d1:a")]
    [InlineData("di1e1:ae")]
    [InlineData("dle1:ae")]
    [InlineData("dde1:ae")]
    [InlineData("d1:bi2e1:ai1ee")]
    [InlineData("d1:ai1e1:ai2ee")]
    [InlineData("d2:aai1e1:ai2ee")]
    [InlineData("i42eextra")]
    [InlineData("de0:")]
    [InlineData("4:spam ")]
    [InlineData("xe")]
    [InlineData("e")]
    public void Decode_MalformedStructuresAndTrailingBytes_ThrowsIntegrityException(string raw)
    {
        var bytes = Encoding.ASCII.GetBytes(raw);

        var ex = Assert.Throws<VellumIntegrityException>(() => BencodeDecoder.Decode(bytes));
        Assert.Equal(CliExitCodes.IntegrityError, ex.ExitCode);
    }

    [Fact]
    public void Decode_NestingDepthGuard_AllowsMaxDepthAndRejectsOverflow()
    {
        var maxAllowed = Encoding.ASCII.GetBytes(
            new string('l', BencodeDecoder.DefaultMaxDepth) +
            "i1e" +
            new string('e', BencodeDecoder.DefaultMaxDepth));

        var decoded = BencodeDecoder.Decode(maxAllowed);
        Assert.IsType<BencodeList>(decoded);

        var tooDeepLists = Encoding.ASCII.GetBytes(
            new string('l', BencodeDecoder.DefaultMaxDepth + 1) +
            "i1e" +
            new string('e', BencodeDecoder.DefaultMaxDepth + 1));

        Assert.Throws<VellumIntegrityException>(() => BencodeDecoder.Decode(tooDeepLists));

        var sb = new StringBuilder();
        for (var i = 0; i < BencodeDecoder.DefaultMaxDepth + 1; i++)
        {
            sb.Append("d1:a");
        }

        sb.Append("i1e");
        sb.Append('e', BencodeDecoder.DefaultMaxDepth + 1);
        var tooDeepDicts = Encoding.ASCII.GetBytes(sb.ToString());

        Assert.Throws<VellumIntegrityException>(() => BencodeDecoder.Decode(tooDeepDicts));
    }

    [Fact]
    public void Encode_SortsDictionaryKeysCanonicallyAndRoundTrips()
    {
        var value = BencodeDictionary.FromUtf8Keys(
            ("z", new BencodeInteger(-99)),
            ("a", BencodeBytes.FromUtf8("alpha")),
            ("m", new BencodeList([BencodeBytes.FromUtf8("one"), new BencodeInteger(2)])));

        var encoded = BencodeEncoder.Encode(value);
        Assert.Equal("d1:a5:alpha1:ml3:onei2ee1:zi-99ee", Encoding.ASCII.GetString(encoded));

        var roundTripped = Assert.IsType<BencodeDictionary>(BencodeDecoder.Decode(encoded));
        Assert.Equal(3, roundTripped.Entries.Count);
        Assert.Equal("a", roundTripped.Entries[0].Key.AsUtf8String());
        Assert.Equal("m", roundTripped.Entries[1].Key.AsUtf8String());
        Assert.Equal("z", roundTripped.Entries[2].Key.AsUtf8String());
    }

    [Fact]
    public void Encode_DuplicateDictionaryKeys_ThrowsIntegrityException()
    {
        var duplicateDict = BencodeDictionary.FromUtf8Keys(
            ("dup", new BencodeInteger(1)),
            ("dup", new BencodeInteger(2)));

        Assert.Throws<VellumIntegrityException>(() => BencodeEncoder.Encode(duplicateDict));
    }
}
