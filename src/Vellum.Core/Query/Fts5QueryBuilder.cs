using System.Globalization;
using System.Text;

namespace Vellum.Core.Query;

public static class Fts5QueryBuilder
{
    public const string TitleColumn = "title";
    public const string AuthorsColumn = "authors";

    public static string? BuildQuery(string? freeText, string? title = null, string? author = null)
    {
        var hasFreeText = !string.IsNullOrWhiteSpace(freeText);
        var hasTitle = !string.IsNullOrWhiteSpace(title);
        var hasAuthor = !string.IsNullOrWhiteSpace(author);

        if (!hasFreeText && !hasTitle && !hasAuthor)
        {
            return null;
        }

        var parts = new List<string>(3);

        if (hasFreeText)
        {
            var freeTextClause = BuildTermClause(freeText);
            if (freeTextClause is null)
            {
                return null;
            }

            if ((hasTitle || hasAuthor) && freeTextClause.Contains(" AND ", StringComparison.Ordinal))
            {
                parts.Add($"({freeTextClause})");
            }
            else
            {
                parts.Add(freeTextClause);
            }
        }

        if (hasTitle)
        {
            var titleClause = BuildColumnClause(TitleColumn, title);
            if (titleClause is null)
            {
                return null;
            }

            parts.Add(titleClause);
        }

        if (hasAuthor)
        {
            var authorClause = BuildColumnClause(AuthorsColumn, author);
            if (authorClause is null)
            {
                return null;
            }

            parts.Add(authorClause);
        }

        return parts.Count == 0 ? null : string.Join(" AND ", parts);
    }

    public static string? BuildColumnClause(string columnName, string? text)
    {
        if (!string.Equals(columnName, TitleColumn, StringComparison.Ordinal) &&
            !string.Equals(columnName, AuthorsColumn, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Unsupported FTS5 column '{columnName}'. Expected '{TitleColumn}' or '{AuthorsColumn}'.",
                nameof(columnName));
        }

        var clause = BuildTermClause(text);
        return clause is null ? null : $"{columnName}:({clause})";
    }

    public static string? BuildTermClause(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var rawTokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (rawTokens.Length == 0)
        {
            return null;
        }

        var ftsTerms = new List<string>(rawTokens.Length);
        foreach (var rawToken in rawTokens)
        {
            var formatted = FormatSingleToken(rawToken);
            if (formatted is not null)
            {
                ftsTerms.Add(formatted);
            }
        }

        return ftsTerms.Count == 0 ? null : string.Join(" AND ", ftsTerms);
    }

    private static string? FormatSingleToken(string rawToken)
    {
        var sanitized = StripControlChars(rawToken);
        if (sanitized.Length == 0)
        {
            return null;
        }

        var endedWithWildcard = sanitized[^1] == '*';
        var core = endedWithWildcard ? sanitized.TrimEnd('*') : sanitized;
        if (core.Length == 0 || !HasTokenRune(core))
        {
            return null;
        }

        var enablePrefixWildcard = endedWithWildcard && EndsWithTokenRune(core);

        var sb = new StringBuilder(core.Length + 4);
        sb.Append('"');
        foreach (var ch in core)
        {
            if (ch == '"')
            {
                sb.Append("\"\"");
            }
            else
            {
                sb.Append(ch);
            }
        }

        sb.Append('"');
        if (enablePrefixWildcard)
        {
            sb.Append('*');
        }

        return sb.ToString();
    }

    private static string StripControlChars(string value)
    {
        var hasControl = false;
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
            {
                hasControl = true;
                break;
            }
        }

        if (!hasControl)
        {
            return value;
        }

        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (!char.IsControl(ch))
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }

    private static bool HasTokenRune(string value)
    {
        foreach (var rune in value.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune))
            {
                return true;
            }
        }

        return false;
    }

    private static bool EndsWithTokenRune(string value)
    {
        Rune lastRune = default;
        var hasAny = false;
        foreach (var rune in value.EnumerateRunes())
        {
            lastRune = rune;
            hasAny = true;
        }

        if (!hasAny)
        {
            return false;
        }

        if (Rune.IsLetterOrDigit(lastRune))
        {
            return true;
        }

        var category = Rune.GetUnicodeCategory(lastRune);
        return category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;
    }
}
