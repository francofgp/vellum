using Microsoft.Data.Sqlite;
using Vellum.Core.Catalogs;
using Vellum.Core.Query;

namespace Vellum.Core.Tests.Query;

public sealed class Fts5QueryBuilderTests
{
    [Theory]
    [InlineData("quantum computing", "\"quantum\" AND \"computing\"")]
    [InlineData("C++", "\"C++\"")]
    [InlineData("foo:bar", "\"foo:bar\"")]
    [InlineData("\"quoted\"", "\"\"\"quoted\"\"\"")]
    [InlineData("a-b", "\"a-b\"")]
    [InlineData("NEAR/3", "\"NEAR/3\"")]
    [InlineData("NOT", "\"NOT\"")]
    [InlineData("alg*", "\"alg\"*")]
    [InlineData("crypto**", "\"crypto\"*")]
    [InlineData("José*", "\"José\"*")]
    [InlineData("C++ + alg*", "\"C++\" AND \"alg\"*")]
    [InlineData("NEAR/3 NOT OR AND ^title:x (a) -b", "\"NEAR/3\" AND \"NOT\" AND \"OR\" AND \"AND\" AND \"^title:x\" AND \"(a)\" AND \"-b\"")]
    public void BuildTermClause_TokenizesSafelyAndNeutralizesOperators(string input, string expected)
    {
        var actual = Fts5QueryBuilder.BuildTermClause(input);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("+++")]
    [InlineData("---")]
    [InlineData("*")]
    [InlineData("***")]
    [InlineData("\"\"\"")]
    [InlineData("() : ^ - +")]
    public void BuildTermClause_WhenNoSearchableTokensExist_ReturnsNull(string? input)
    {
        Assert.Null(Fts5QueryBuilder.BuildTermClause(input));
    }

    [Fact]
    public void BuildQuery_ColumnScopedAndCombinedClauses_ProduceValidFts5Expressions()
    {
        Assert.Equal(
            "title:(\"art\" AND \"programming\")",
            Fts5QueryBuilder.BuildQuery(null, title: "art programming"));

        Assert.Equal(
            "authors:(\"knuth\")",
            Fts5QueryBuilder.BuildQuery(null, author: "knuth"));

        Assert.Equal(
            "(\"sorting\" AND \"alg\"*) AND title:(\"art\"*) AND authors:(\"donald\" AND \"knuth\")",
            Fts5QueryBuilder.BuildQuery("sorting alg*", title: "art*", author: "donald knuth"));

        Assert.Equal(
            "\"sorting\" AND authors:(\"knuth\")",
            Fts5QueryBuilder.BuildQuery("sorting", author: "knuth"));

        // A non-empty filter that yields no searchable tokens must NOT be silently dropped.
        Assert.Null(Fts5QueryBuilder.BuildQuery("sorting", title: "---"));
        Assert.Null(Fts5QueryBuilder.BuildQuery("sorting", author: "***"));
        Assert.Null(Fts5QueryBuilder.BuildQuery("+++", author: "knuth"));
    }

    [Fact]
    public void BuildQuery_AdversarialInputs_NeverTriggerSqliteFts5SyntaxError()
    {
        SqliteInitializer.EnsureInitialized();

        using var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();

        using (var setup = conn.CreateCommand())
        {
            setup.CommandText = CatalogSchema.CreateTablesSql +
                """
                INSERT INTO works (id, title, authors) VALUES
                    (1, 'The Art of C++ Programming', 'Donald Knuth'),
                    (2, 'Why Not foo:bar and a-b Algorithms?', 'Ada Lovelace');
                INSERT INTO works_fts(works_fts) VALUES('rebuild');
                """;
            setup.ExecuteNonQuery();
        }

        string[] adversarialQueries =
        [
            "C++",
            "foo:bar",
            "\"quoted\"",
            "a-b",
            "NEAR/3",
            "NOT",
            "AND OR NOT NEAR",
            "^title:secret (foo OR bar) -baz",
            "alg*",
            "c++*",
            "\"alg\"*",
            "a\"b\"c",
            "+++ --- () : ^ *",
            "title:\"unterminated",
            "hello\0world",
            "state-of-the-art alg*"
        ];

        foreach (var raw in adversarialQueries)
        {
            var matchExpr = Fts5QueryBuilder.BuildQuery(raw);
            if (matchExpr is null)
            {
                continue;
            }

            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                """
                SELECT COUNT(*)
                FROM works_fts
                WHERE works_fts MATCH $match;
                """;
            cmd.Parameters.AddWithValue("$match", matchExpr);

            var count = Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(count >= 0);
        }
    }
}
