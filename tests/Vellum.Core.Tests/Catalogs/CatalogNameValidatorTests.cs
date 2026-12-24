using Vellum.Core.Abstractions;
using Vellum.Core.Catalogs;

namespace Vellum.Core.Tests.Catalogs;

public sealed class CatalogNameValidatorTests
{
    [Theory]
    [InlineData("a")]
    [InlineData("0")]
    [InlineData("arxiv")]
    [InlineData("my-catalog")]
    [InlineData("catalog_2026-04")]
    [InlineData("a123456789012345678901234567890123456789012345678901234567890123")]
    public void Validate_ValidCatalogNames_Succeeds(string name)
    {
        Assert.True(CatalogNameValidator.IsValid(name));
        Assert.Equal(name, CatalogNameValidator.Validate(name));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Arxiv")]
    [InlineData("MY_CATALOG")]
    [InlineData("-leading-hyphen")]
    [InlineData("_leading_underscore")]
    [InlineData("has space")]
    [InlineData("has.dot")]
    [InlineData("..")]
    [InlineData("../escape")]
    [InlineData("dir/name")]
    [InlineData("dir\\name")]
    [InlineData("bad@name")]
    [InlineData("a1234567890123456789012345678901234567890123456789012345678901234")]
    [InlineData("con")]
    [InlineData("prn")]
    [InlineData("aux")]
    [InlineData("nul")]
    [InlineData("com1")]
    [InlineData("com9")]
    [InlineData("lpt1")]
    [InlineData("lpt9")]
    public void Validate_InvalidCatalogNames_ThrowsVellumUsageException(string? name)
    {
        Assert.False(CatalogNameValidator.IsValid(name));
        var ex = Assert.Throws<VellumUsageException>(() => CatalogNameValidator.Validate(name));
        Assert.Equal(CliExitCodes.UsageError, ex.ExitCode);
    }
}
