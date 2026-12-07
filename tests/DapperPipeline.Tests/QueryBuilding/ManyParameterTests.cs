using Dapper;
using DapperPipeline.Abstractions;
using DapperPipeline.Dialects.Sqlite;
using DapperPipeline.Processing;
using DapperPipeline.QueryBuilding;
using DapperPipeline.RowSets;
using Microsoft.Data.Sqlite;

namespace DapperPipeline.Tests.QueryBuilding;

/// <summary>Parameter storage and naming when a run binds many of them.</summary>
public sealed class ManyParameterTests
{
    private static readonly SqliteDialect Dialect = new("Data Source=:memory:");

    private static QueryBuilder NewBuilder(IRowSetRenderer? renderer = null)
    {
        var qb = new QueryBuilder(Dialect.Scanner, renderer ?? Dialect.RowSetRenderer, Dialect.DebugRenderer);
        qb.BeginCommandScope(1);
        return qb;
    }

    private static IDictionary<string, object?> Params(QueryBuilder qb) => (IDictionary<string, object?>)qb.Parameters;

    [Fact]
    public void The_parameter_object_has_no_public_properties_for_Dapper_to_read_as_parameters()
    {
        // Dapper reads the public properties of a parameter object's type when it sets up a result
        // reader. A Dictionary's Comparer, Keys and Count would be taken for parameters.
        Assert.Empty(NewBuilder().Parameters.GetType().GetProperties());
    }

    [Fact]
    public void One_expression_appended_in_a_loop_numbers_its_parameters_in_order()
    {
        var qb = NewBuilder();

        for (var i = 0; i < 500; i++)
            qb.Append($"INSERT INTO t VALUES ({i});\n");

        var names = Params(qb).Keys.ToList();
        Assert.Equal(500, names.Count);
        Assert.Equal("@p001_I", names[0]);
        Assert.Equal("@p001_I__2", names[1]);
        Assert.Equal("@p001_I__500", names[^1]);
        Assert.Equal(Enumerable.Range(0, 500).Cast<object?>(), Params(qb).Values);
    }

    [Fact]
    public void A_value_seen_before_in_the_loop_reuses_its_parameter()
    {
        var qb = NewBuilder();
        int[] values = [1, 2, 1, 3, 2];

        foreach (var v in values)
            qb.Append($"({v})");

        Assert.Equal("(@p001_V)(@p001_V__2)(@p001_V)(@p001_V__3)(@p001_V__2)", qb.Sql);
    }

    [Fact]
    public void Nulls_in_a_loop_share_one_parameter()
    {
        var qb = NewBuilder();
        int?[] values = [1, null, 2, null, null];

        foreach (var v in values)
            qb.Append($"({v})");

        Assert.Equal("(@p001_V)(@p001_V__2)(@p001_V__3)(@p001_V__2)(@p001_V__2)", qb.Sql);
        Assert.Null(Params(qb)["@p001_V__2"]);
    }

    [Fact]
    public void A_values_rowset_numbers_each_columns_cells()
    {
        var qb = NewBuilder(ValuesRowSetRenderer.Instance);
        var rows = Enumerable.Range(1, 300).Select(i => (Id: i, Name: "n" + i)).ToList();

        var set = qb.RowSet("r", rows, map =>
        {
            map.Column("id", x => x.Id);
            map.Column("name", x => x.Name);
        });
        qb.Append($"SELECT * FROM {set}");

        Assert.Equal(600, Params(qb).Count);
        Assert.Equal(1, Params(qb)["@p001_R_id"]);
        Assert.Equal(300, Params(qb)["@p001_R_id__300"]);
        Assert.Equal("n300", Params(qb)["@p001_R_name__300"]);
    }

    [Fact]
    public void Optimize_keeps_the_parameters_the_SQL_names_and_drops_the_rest()
    {
        var qb = NewBuilder();
        qb.RegisterBinding("TenantId", 7);
        qb.RegisterBinding("Unused", 8);
        qb.RegisterBinding("Id", 9);
        var id2 = 5;

        qb.AppendRaw("SELECT 1 WHERE tenant = @TenantId AND note = 'mail@Unused.example' AND x = ");
        qb.Append($"{id2}");
        qb.Optimize();

        // A name inside a string literal still counts, as it always has; "@Id" is not "@p001_Id2".
        Assert.Equal(["@TenantId", "@Unused", "@p001_Id2"], Params(qb).Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_long_string_is_bound_without_looking_for_an_equal_one()
    {
        var qb = NewBuilder();
        var body = new string('x', QueryBuilder.MaxIndexedStringLength + 1);
        var same = new string('x', QueryBuilder.MaxIndexedStringLength + 1);
        var shortText = "abc";
        var shortSame = "abc";

        qb.Append($"{body.SqlParam()} {same.SqlParam()} {body.SqlParam()} {shortText.SqlParam()} {shortSame.SqlParam()}");

        Assert.Equal("@p001_Body @p001_Same @p001_Body @p001_ShortText @p001_ShortText", qb.Sql);
    }

    [Fact]
    public void A_placeholder_is_found_only_when_it_is_complete()
    {
        var qb = NewBuilder();
        qb.AppendRaw("SELECT 10 % 3, name FROM t WHERE name LIKE '%a%' AND note LIKE '100%%'");
        Assert.False(qb.HasReplaceableStatements);

        qb.AppendRaw(new string(' ', 40_000) + "%%WHERE%%");
        Assert.True(qb.HasReplaceableStatements);
    }

    [Fact]
    public void SQLite_refuses_a_values_rowset_over_its_compound_select_limit()
    {
        var qb = NewBuilder(new SqliteDialect("Data Source=:memory:") { RowSetStrategy = SqliteRowSetStrategy.Values }.RowSetRenderer);
        var set = qb.RowSet("r", Enumerable.Range(1, 501).ToList(), map => map.Column("id", x => x));

        var ex = Assert.Throws<InvalidOperationException>(() => qb.Append($"SELECT * FROM {set}"));
        Assert.Contains("501 rows", ex.Message);
        Assert.Contains("JsonEach", ex.Message);
    }

    private sealed class Parent
    {
        public int Id { get; set; }
        public List<Child> Children { get; } = [];
    }

    private sealed class Child
    {
        public int Id { get; set; }
    }

    [Fact]
    public void A_grouped_read_starts_fresh_when_a_retry_reads_it_again()
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        conn.Execute("CREATE TABLE p (id int); CREATE TABLE c (id int, pid int); INSERT INTO p VALUES (1); INSERT INTO c VALUES (10, 1), (11, 1);");

        var processor = new DapperResultProcessor();
        List<Parent> parents = [];
        processor.ReadGrouped<Parent, Child, int>(p => p.Id, (p, c) => p.Children.Add(c), rows => parents = rows.ToList(), "Id");
        var reader = processor.Readers.Single();

        // A retried run invokes the same reader on a new result set.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var grid = conn.QueryMultiple("SELECT p.id, c.id FROM p JOIN c ON c.pid = p.id ORDER BY c.id");
            reader(grid);

            Assert.Equal([10, 11], Assert.Single(parents).Children.Select(c => c.Id));
        }
    }
}
