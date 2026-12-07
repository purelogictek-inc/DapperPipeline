using DapperPipeline.Abstractions;
using DapperPipeline.Debugging;
using DapperPipeline.Dialects.PostgreSql;
using DapperPipeline.QueryBuilding;
using DapperPipeline.RowSets;

namespace DapperPipeline.Tests.RowSets;

/// <summary>A rowset column carries its values as an array of its own type, and renderers read that.</summary>
public sealed class TypedRowSetColumnTests
{
    private enum Kind { Home, Away }

    private sealed record Row(
        string? Text, bool Flag, int Int, int? MaybeInt, long Long, short Short, byte Byte, decimal Decimal,
        double Double, float Float, Guid Guid, DateTime DateTime, DateTimeOffset? MaybeOffset, Kind Kind, char Char, uint UInt);

    private static readonly Row[] Rows =
    [
        new("a \"quoted\" é", true, 1, 10, 100L, 7, 255, 1.5m, 2.5, 3.5f, Guid.Parse("11111111-2222-3333-4444-555555555555"),
            new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(-5)), Kind.Away, 'x', 4_000_000_000),
        new(null, false, -2, null, -200L, -7, 0, -1.5m, -2.5, -3.5f, Guid.Empty, DateTime.MinValue, null, Kind.Home, 'y', 0),
    ];

    private static QueryBuilder Postgres()
    {
        var qb = new QueryBuilder(new PostgreSqlParameterScanner(), PostgreSqlRowSetRenderer.Instance, InlineDebugRenderer.Instance);
        qb.BeginCommandScope(1);
        return qb;
    }

    private static ISqlRowSet AllTypes(QueryBuilder qb) => qb.RowSet("r", Rows, map =>
    {
        map.Column("text", x => x.Text);
        map.Column("flag", x => x.Flag);
        map.Column("int", x => x.Int);
        map.Column("maybe_int", x => x.MaybeInt);
        map.Column("long", x => x.Long);
        map.Column("short", x => x.Short);
        map.Column("byte", x => x.Byte);
        map.Column("decimal", x => x.Decimal);
        map.Column("double", x => x.Double);
        map.Column("float", x => x.Float);
        map.Column("guid", x => x.Guid);
        map.Column("date_time", x => x.DateTime);
        map.Column("maybe_offset", x => x.MaybeOffset);
        map.Column("kind", x => x.Kind);
        map.Column("char", x => x.Char);
        map.Column("uint", x => x.UInt);
    });

    /// <summary>The same columns as a renderer written before <c>TypedValues</c> existed would see them.</summary>
    private static ISqlRowSet WithoutTypedValues(ISqlRowSet rowSet) => new RowSet(
        rowSet.Alias,
        [.. rowSet.Columns.Select(c => new RowSetColumn(c.Name, c.ClrType, c.Values.ToArray()))],
        rowSet.RowCount);

    [Fact]
    public void A_column_carries_an_array_of_its_own_type()
    {
        var rowSet = AllTypes(Postgres());

        Assert.Equal([1, -2], Assert.IsType<int[]>(rowSet.Columns[2].TypedValues));
        Assert.Equal([10, null], Assert.IsType<int?[]>(rowSet.Columns[3].TypedValues));
        Assert.Equal(new string?[] { "a \"quoted\" é", null }, (IEnumerable<string?>)Assert.IsType<string[]>(rowSet.Columns[0].TypedValues));
        Assert.All(rowSet.Columns, c => Assert.Equal(c.ClrType, c.TypedValues!.GetType().GetElementType()));
    }

    [Fact]
    public void Values_still_reads_every_cell_as_an_object()
    {
        var rowSet = AllTypes(Postgres());

        Assert.Equal(2, rowSet.Columns[2].Values.Count);
        Assert.Equal([1, -2], rowSet.Columns[2].Values);
        Assert.Equal([10, null], rowSet.Columns[3].Values);
        Assert.Equal([Kind.Away, Kind.Home], rowSet.Columns[13].Values);
    }

    [Fact]
    public void CellsOf_answers_only_for_the_exact_type()
    {
        var rowSet = AllTypes(Postgres());

        Assert.NotNull(rowSet.Columns[2].CellsOf<int>());
        Assert.Null(rowSet.Columns[2].CellsOf<int?>());
        Assert.Null(rowSet.Columns[13].CellsOf<int>());   // an enum is not its underlying int
        Assert.Null(rowSet.Columns[15].CellsOf<int>());   // nor is a uint
        Assert.Null(new RowSetColumn("id", typeof(int), new object?[] { 1 }).CellsOf<int>());
    }

    [Fact]
    public void PostgreSQL_binds_the_columns_array_as_it_is()
    {
        var qb = Postgres();
        var rowSet = qb.RowSet("r", Rows, map => map.Column("int", x => x.Int));

        qb.Append($"SELECT r.int FROM {rowSet}");

        Assert.Same(rowSet.Columns[0].TypedValues, Assert.Single((IDictionary<string, object?>)qb.Parameters).Value);
    }

    [Fact]
    public void PostgreSQL_still_binds_a_column_built_without_a_typed_array()
    {
        var qb = Postgres();
        var rowSet = new RowSet("r", [new RowSetColumn("id", typeof(int?), new object?[] { 1, null, 3 })], 3);

        qb.Append($"SELECT r.id FROM {rowSet}");

        Assert.Equal([1, null, 3], Assert.IsType<int?[]>(Assert.Single((IDictionary<string, object?>)qb.Parameters).Value));
    }

    [Fact]
    public void Json_is_the_same_with_and_without_the_typed_arrays()
    {
        var rowSet = AllTypes(Postgres());

        var json = RowSetJson.Serialize(rowSet);

        Assert.Equal(RowSetJson.Serialize(WithoutTypedValues(rowSet)), json);
    }

    [Fact]
    public void Json_writes_each_type_as_it_always_has()
    {
        var json = RowSetJson.Serialize(AllTypes(Postgres()));

        // Single quotes stand in for double quotes, to keep the expected text readable.
        static string Q(string text) => text.Replace('\'', '"');

        Assert.StartsWith(Q(
            "[{'text':'a \\u0022quoted\\u0022 \\u00E9','flag':true,'int':1,'maybe_int':10,'long':100,'short':7,'byte':255," +
            "'decimal':1.5,'double':2.5,'float':3.5,'guid':'11111111-2222-3333-4444-555555555555'," +
            "'date_time':'2026-01-02T03:04:05Z','maybe_offset':'2026-01-02T03:04:05-05:00','kind':'Away','char':'x','uint':'4000000000'},"),
            json);
        Assert.Contains(Q("{'text':null,'flag':false,'int':-2,'maybe_int':null,"), json);
        Assert.Contains(Q("'maybe_offset':null,'kind':'Home','char':'y','uint':'0'}]"), json);
    }

    [Fact]
    public void Json_of_no_rows_is_an_empty_array()
    {
        var qb = Postgres();
        var rowSet = qb.RowSet("r", Array.Empty<Row>(), map => map.Column("int", x => x.Int));

        Assert.Equal("[]", RowSetJson.Serialize(rowSet));
    }
}
