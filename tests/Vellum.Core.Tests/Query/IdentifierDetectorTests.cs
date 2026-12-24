using Vellum.Core.Query;

namespace Vellum.Core.Tests.Query;

public sealed class IdentifierDetectorTests
{
    [Theory]
    [InlineData("10.1038/s41586-020-2649-2", "10.1038/s41586-020-2649-2")]
    [InlineData("10.1007/BF01700692", "10.1007/bf01700692")]
    [InlineData("https://doi.org/10.1007/BF01700692", "10.1007/bf01700692")]
    [InlineData("http://dx.doi.org/10.1002/J.1538-7305.1948.TB01338.X", "10.1002/j.1538-7305.1948.tb01338.x")]
    [InlineData("doi:10.1000/ABC-123", "10.1000/abc-123")]
    [InlineData("  DOI: https://doi.org/10.1000/XYZ  ", "10.1000/xyz")]
    public void TryDetect_DoiVariants_ReturnsNormalizedLowercaseDoi(string input, string expected)
    {
        var ok = IdentifierDetector.TryDetect(input, out var detected);

        Assert.True(ok);
        Assert.NotNull(detected);
        Assert.Equal(IdentifierKind.Doi, detected.Kind);
        Assert.Equal(expected, detected.NormalizedValue);
    }

    [Theory]
    [InlineData("D41D8CD98F00B204E9800998ECF8427E", "d41d8cd98f00b204e9800998ecf8427e")]
    [InlineData("md5:D41D8CD98F00B204E9800998ECF8427E", "d41d8cd98f00b204e9800998ecf8427e")]
    [InlineData("da39a3ee5e6b4b0d3255bfef95601890afd80709", "da39a3ee5e6b4b0d3255bfef95601890afd80709")]
    [InlineData("sha1:DA39A3EE5E6B4B0D3255BFEF95601890AFD80709", "da39a3ee5e6b4b0d3255bfef95601890afd80709")]
    [InlineData("E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855", "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")]
    [InlineData("sha256:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")]
    public void TryDetect_ContentHashes_ReturnsNormalizedLowercaseHex(string input, string expected)
    {
        var ok = IdentifierDetector.TryDetect(input, out var detected);

        Assert.True(ok);
        Assert.NotNull(detected);
        Assert.Equal(IdentifierKind.ContentHash, detected.Kind);
        Assert.Equal(expected, detected.NormalizedValue);
    }

    [Theory]
    [InlineData("9780465026562", "9780465026562")]
    [InlineData("978-0-465-02656-2", "9780465026562")]
    [InlineData("978 0 465 02656 2", "9780465026562")]
    [InlineData("979-10-90636-07-1", "9791090636071")]
    [InlineData("0201633612", "0201633612")]
    [InlineData("0-201-63361-2", "0201633612")]
    [InlineData("0 201 63361 2", "0201633612")]
    [InlineData("0-439-42089-X", "043942089X")]
    [InlineData("043942089x", "043942089X")]
    [InlineData("isbn:978-0-465-02656-2", "9780465026562")]
    [InlineData("ISBN-10: 0-439-42089-x", "043942089X")]
    public void TryDetect_Isbn10AndIsbn13_ReturnsStrippedUppercaseIsbn(string input, string expected)
    {
        var ok = IdentifierDetector.TryDetect(input, out var detected);

        Assert.True(ok);
        Assert.NotNull(detected);
        Assert.Equal(IdentifierKind.Isbn, detected.Kind);
        Assert.Equal(expected, detected.NormalizedValue);
    }

    [Theory]
    [InlineData("2301.00001", "2301.00001")]
    [InlineData("2301.00001v2", "2301.00001v2")]
    [InlineData("2301.00001V3", "2301.00001v3")]
    [InlineData("0704.0001", "0704.0001")]
    [InlineData("arXiv:2301.00001", "2301.00001")]
    [InlineData("ARXIV:2301.00001V2", "2301.00001v2")]
    [InlineData("math/0101001", "math/0101001")]
    [InlineData("hep-th/9901001v1", "hep-th/9901001v1")]
    [InlineData("arXiv:cs.AI/0501001", "cs.AI/0501001")]
    public void TryDetect_ArxivExternalIds_ReturnsNormalizedExternalId(string input, string expected)
    {
        var ok = IdentifierDetector.TryDetect(input, out var detected);

        Assert.True(ok);
        Assert.NotNull(detected);
        Assert.Equal(IdentifierKind.ExternalId, detected.Kind);
        Assert.Equal(expected, detected.NormalizedValue);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("godel")]
    [InlineData("1984")]
    [InlineData("quantum computing")]
    [InlineData("C++ programming")]
    [InlineData("foo:bar")]
    [InlineData("deadbeef")]
    [InlineData("10.1000")]
    [InlineData("10.1000/")]
    [InlineData("10.1000/foo bar")]
    [InlineData("978-0-465-02656-3")]
    [InlineData("0-201-63361-9")]
    [InlineData("1700000000000")]
    [InlineData("1234.56789")]
    [InlineData("2024-01-01")]
    [InlineData("978-0-465-02656-2 review")]
    [InlineData("shannon-1948")]
    public void TryDetect_NormalQueriesAndInvalidIdentifiers_ReturnsFalse(string? input)
    {
        var ok = IdentifierDetector.TryDetect(input, out var detected);

        Assert.False(ok);
        Assert.Null(detected);
    }
}
