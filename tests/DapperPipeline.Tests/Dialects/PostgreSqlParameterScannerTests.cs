using DapperPipeline.Dialects.PostgreSql;

namespace DapperPipeline.Tests.Dialects;

public sealed class PostgreSqlParameterScannerTests
{
    private readonly PostgreSqlParameterScanner _scanner = new();

    private string Process(string sql, ISet<string>? scoped = null) =>
        _scanner.Process(sql, scopeIndex: 2, scoped ?? new HashSet<string>());

    [Fact]
    public void ScopedParam_IsRewrittenWithScopeIndex()
    {
        var scoped = new HashSet<string> { "BranchId" };
        var result = Process("SELECT * FROM branch WHERE id = @BranchId", scoped);
        Assert.Equal("SELECT * FROM branch WHERE id = @p002_BranchId", result);
    }

    [Fact]
    public void UnknownParam_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => Process("SELECT @Unknown"));
    }

    // --- Operators that contain '@' ---

    [Theory]
    [InlineData("SELECT 1 FROM doc WHERE tsv @@ to_tsquery('x')")]
    [InlineData("SELECT 1 FROM doc WHERE tsv @@to_tsquery('x')")]
    [InlineData("SELECT 1 FROM doc WHERE tsv @@plainto_tsquery('english', 'x')")]
    [InlineData("SELECT 1 FROM doc WHERE tags @> ARRAY['a']")]
    [InlineData("SELECT 1 FROM doc WHERE tags <@ ARRAY['a']")]
    [InlineData("SELECT 1 FROM doc ORDER BY embedding <=> '[1,2,3]'")]
    [InlineData("SELECT 1 FROM doc ORDER BY embedding <-> '[1,2,3]'")]
    [InlineData("SELECT 1 FROM doc ORDER BY embedding <#> '[1,2,3]'")]
    [InlineData("SELECT '[1,2,3]'::vector")]
    public void Operators_AreLeftUntouched(string sql)
    {
        Assert.Equal(sql, Process(sql));
    }

    [Fact]
    public void FullTextMatch_WithoutSpace_StillRewritesTheRealParameter()
    {
        var scoped = new HashSet<string> { "Q" };
        var result = Process("WHERE tsv @@to_tsquery(@Q)", scoped);
        Assert.Equal("WHERE tsv @@to_tsquery(@p002_Q)", result);
    }

    [Fact]
    public void LessThanAParameter_WithoutSpaces_IsStillAParameter()
    {
        // "<@" is also the contained-by operator, but a known parameter name wins.
        var scoped = new HashSet<string> { "Limit" };
        Assert.Equal("WHERE n<@p002_Limit", Process("WHERE n<@Limit", scoped));
    }

    // --- Text the scanner must skip ---

    [Theory]
    [InlineData("SELECT 'it''s @notparam'")]
    [InlineData("SELECT 1 -- @word")]
    [InlineData("SELECT 1 /* @word */")]
    [InlineData("SELECT 1 /* first line\n   @word on the second */")]
    [InlineData("SELECT $$ body with @word $$")]
    [InlineData("SELECT $fn$ body with @word $fn$")]
    [InlineData("SELECT $fn$ body with $$ and @word $fn$")]
    public void StringsAndComments_AreSkipped(string sql)
    {
        Assert.Equal(sql, Process(sql));
    }

    [Fact]
    public void ParameterAfterADollarQuotedString_IsStillRewritten()
    {
        var scoped = new HashSet<string> { "Id" };
        var result = Process("SELECT $$ @word $$, @Id", scoped);
        Assert.Equal("SELECT $$ @word $$, @p002_Id", result);
    }

    [Fact]
    public void UnknownParam_AfterAnOperator_StillThrows()
    {
        Assert.Throws<InvalidOperationException>(() =>
            Process("WHERE tsv @@ to_tsquery(@Unknown)"));
    }
}
