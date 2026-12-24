using System.Text.RegularExpressions;
using Vellum.Core.Abstractions;

namespace Vellum.Core.Catalogs;

public static partial class CatalogNameValidator
{
    public const int MaxLength = 64;

    private static readonly HashSet<string> s_reservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "con",
        "prn",
        "aux",
        "nul",
        "com1",
        "com2",
        "com3",
        "com4",
        "com5",
        "com6",
        "com7",
        "com8",
        "com9",
        "lpt1",
        "lpt2",
        "lpt3",
        "lpt4",
        "lpt5",
        "lpt6",
        "lpt7",
        "lpt8",
        "lpt9"
    };

    public static bool IsValid(string? catalogName)
    {
        if (string.IsNullOrEmpty(catalogName))
        {
            return false;
        }

        if (catalogName.Length > MaxLength)
        {
            return false;
        }

        if (!ValidNameRegex().IsMatch(catalogName))
        {
            return false;
        }

        return !s_reservedNames.Contains(catalogName);
    }

    public static string Validate(string? catalogName)
    {
        if (string.IsNullOrWhiteSpace(catalogName))
        {
            throw new VellumUsageException(
                "Catalog name must not be empty. Expected 1 to 64 characters matching [a-z0-9][a-z0-9_-]{0,63}.");
        }

        if (!ValidNameRegex().IsMatch(catalogName))
        {
            throw new VellumUsageException(
                $"Invalid Catalog name '{catalogName}'. Use 1 to 64 lowercase ASCII letters, digits, hyphens, or underscores starting with a letter or digit ([a-z0-9][a-z0-9_-]{{0,63}}).");
        }

        if (s_reservedNames.Contains(catalogName))
        {
            throw new VellumUsageException(
                $"Invalid Catalog name '{catalogName}'. Reserved operating system device names are not allowed.");
        }

        return catalogName;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidNameRegex();
}
