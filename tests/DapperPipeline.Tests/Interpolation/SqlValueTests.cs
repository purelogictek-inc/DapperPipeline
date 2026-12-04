using DapperPipeline.Abstractions;
using DapperPipeline.Debugging;
using DapperPipeline.Dialects.SqlServer;
using DapperPipeline.Interpolation;
using DapperPipeline.QueryBuilding;
using DapperPipeline.RowSets;
using DapperPipeline.Tests.Documentation;

namespace DapperPipeline.Tests.Interpolation;

public sealed class SqlValueTests
{
    /// <summary>Stands in for a provider type the handler has no overload for.</summary>
    private sealed class Embedding(float[] values)
    {
        public float[] Values { get; } = values;
    }

    private static QueryBuilder NewBuilder()
    {
        var qb = new QueryBuilder(new SqlServerParameterScanner(), ValuesRowSetRenderer.Instance, InlineDebugRenderer.Instance);
        qb.BeginCommandScope(1);
        return qb;
    }

    private static IDictionary<string, object?> Params(QueryBuilder qb) =>
        (IDictionary<string, object?>)qb.Parameters;

    [Fact]
    public void Value_binds_the_same_instance_as_one_parameter()
    {
        var qb = NewBuilder();
        var embedding = new Embedding([1f, 2f, 3f]);

        qb.Append($"SELECT 1 ORDER BY e <=> {Sql.Value(embedding)}");

        var (name, value) = Assert.Single(Params(qb));
        Assert.Same(embedding, value);
        Assert.Equal($"SELECT 1 ORDER BY e <=> {name}", qb.Sql);
    }

    [Fact]
    public void Value_names_the_parameter_from_the_wrapped_expression()
    {
        var qb = NewBuilder();
        var embedding = new Embedding([1f]);

        qb.Append($"SELECT {Sql.Value(embedding)}");

        Assert.Equal("@p001_Embedding", Assert.Single(Params(qb)).Key);
    }

    [Fact]
    public void Value_of_an_inline_expression_still_gets_a_valid_parameter_name()
    {
        var qb = NewBuilder();

        qb.Append($"SELECT {Sql.Value(new Embedding([1f]))}");

        Assert.Matches(@"^@p001_\w+$", Assert.Single(Params(qb)).Key);
    }

    [Fact]
    public void Value_of_a_string_is_bound_never_inlined()
    {
        var qb = NewBuilder();
        var name = "o'brien";

        qb.Append($"WHERE Name = {Sql.Value(name)}");

        Assert.DoesNotContain("o'brien", qb.Sql);
        Assert.Equal("o'brien", Assert.Single(Params(qb)).Value);
    }

    [Fact]
    public void Value_binds_inside_a_where_clause()
    {
        var qb = NewBuilder();
        var embedding = new Embedding([1f]);

        var where = qb.Where(w => w.Append($"e = {Sql.Value(embedding)}"));
        qb.Append($"SELECT 1 {where}");

        Assert.Same(embedding, Assert.Single(Params(qb)).Value);
    }

    [Fact]
    public void A_bare_provider_object_still_does_not_compile()
    {
        var errors = ReadmeCompilationTests.Compile(
            """
            var embedding = new System.Version(1, 0);
            builder.Append($"ORDER BY e <=> {embedding}");
            """);

        var error = Assert.Single(errors, e => e.Id == "CS0619");
        Assert.Contains("Sql.Value(x)", error.GetMessage());
    }

    [Fact]
    public void The_same_object_wrapped_in_Value_compiles()
        => Assert.Empty(ReadmeCompilationTests.Compile(
            """
            var embedding = new System.Version(1, 0);
            builder.Append($"ORDER BY e <=> {DapperPipeline.Interpolation.Sql.Value(embedding)}");
            var where = builder.Where(w => w.Append($"e = {DapperPipeline.Interpolation.Sql.Value(embedding)}"));
            """));
}
