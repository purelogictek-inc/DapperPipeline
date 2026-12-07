using DapperPipeline.Abstractions;
using DapperPipeline.Debugging;
using DapperPipeline.Dialects.PostgreSql;
using DapperPipeline.Interpolation;
using DapperPipeline.QueryBuilding;
using Pgvector;

namespace DapperPipeline.Tests.QueryBuilding;

public sealed class DebugValueCapTests
{
    private sealed record Row(long Id, Vector Embedding);

    private static QueryBuilder NewBuilder()
    {
        var qb = new QueryBuilder(new PostgreSqlParameterScanner(), PostgreSqlRowSetRenderer.Instance, PostgreSqlDebugRenderer.Instance);
        qb.BeginCommandScope(1);
        return qb;
    }

    private static Vector VectorOf(int dimensions) =>
        new(Enumerable.Range(0, dimensions).Select(i => i / 1000f).ToArray());

    private static void AppendRows(QueryBuilder qb, IReadOnlyList<Row> rows)
    {
        var set = qb.RowSet("c", rows, map =>
        {
            map.Column("id", x => x.Id);
            map.Column("embedding", x => x.Embedding);
        });
        qb.Append($"INSERT INTO chunk SELECT c.id, c.embedding FROM {set}");
    }

    [Fact]
    public void A_small_vector_renders_whole_with_no_warning()
    {
        var qb = NewBuilder();
        var queryVector = new Vector(new float[] { 1, 2, 3 });

        qb.Append($"SELECT id FROM chunk ORDER BY embedding <=> {Sql.Value(queryVector)}");

        var debug = qb.ToDebug();
        Assert.Contains("ORDER BY embedding <=> '[1,2,3]'", debug);
        Assert.DoesNotContain("WARNING", debug);
    }

    [Fact]
    public void A_small_vector_rowset_renders_whole_and_is_cast_to_a_vector_array()
    {
        var qb = NewBuilder();
        AppendRows(qb, [new(1, new Vector(new float[] { 1, 2, 3 })), new(2, new Vector(new float[] { 4, 5, 6 }))]);

        var debug = qb.ToDebug();
        Assert.Contains("unnest(ARRAY[1, 2], ARRAY['[1,2,3]', '[4,5,6]']::vector[])", debug);
        Assert.DoesNotContain("WARNING", debug);
    }

    [Fact]
    public void A_large_vector_is_shortened_with_a_warning()
    {
        var qb = NewBuilder();
        var queryVector = VectorOf(1024);

        qb.Append($"SELECT id FROM chunk ORDER BY embedding <=> {Sql.Value(queryVector)} LIMIT 5");

        var debug = qb.ToDebug();
        Assert.Contains("-- WARNING: 1 value(s) longer than 4000 characters were shortened", debug);
        Assert.Contains("ToDebug(fullValues: true)", debug);
        Assert.Contains("more characters LIMIT 5", debug);
        Assert.True(debug.Length < 1000, $"expected a short rendering, got {debug.Length} characters");
    }

    [Fact]
    public void A_large_vector_rowset_keeps_its_leading_items_and_counts_the_rest()
    {
        var qb = NewBuilder();
        AppendRows(qb, Enumerable.Range(1, 500).Select(i => new Row(i, new Vector(new float[] { i, 2, 3 }))).ToList());

        var debug = qb.ToDebug();

        // 500 ids fit under the cap and render whole; the 500 vectors do not.
        Assert.Contains("-- WARNING: 1 value(s)", debug);
        Assert.Contains("ARRAY['[1,2,3]', '[2,2,3]', ", debug);
        Assert.Matches(@"\]::vector\[\] … \d+ more of 500 items\)", debug);
        Assert.Contains("498, 499, 500]", debug);
    }

    private sealed class CountingCollection(int count) : System.Collections.ICollection
    {
        public int Enumerated { get; private set; }
        public int Count => count;
        public bool IsSynchronized => false;
        public object SyncRoot => this;
        public void CopyTo(Array array, int index) => throw new NotSupportedException();

        public System.Collections.IEnumerator GetEnumerator()
        {
            for (var i = 0; i < count; i++)
            {
                Enumerated++;
                yield return 1.5f;
            }
        }
    }

    [Fact]
    public void Shortening_stops_reading_a_large_collection_at_the_cap()
    {
        var values = new CountingCollection(2_000_000);
        var parameters = new Dictionary<string, object?> { ["@p001_Flat"] = values };

        var debug = PostgreSqlDebugRenderer.Instance.Render("SELECT @p001_Flat", parameters, fullValues: false);

        Assert.Contains("of 2000000 items", debug);
        Assert.True(values.Enumerated < 10_000, $"read {values.Enumerated} items");
    }

    [Fact]
    public void Full_values_renders_everything_and_drops_the_warning()
    {
        var qb = NewBuilder();
        var queryVector = VectorOf(1024);

        qb.Append($"SELECT id FROM chunk ORDER BY embedding <=> {Sql.Value(queryVector)}");

        var debug = qb.ToDebug(fullValues: true);
        Assert.DoesNotContain("WARNING", debug);
        Assert.Contains(queryVector.ToString(), debug);
    }

    [Fact]
    public void A_long_string_is_never_shortened()
    {
        var qb = NewBuilder();
        var body = new string('x', 10_000);

        qb.Append($"SELECT {body.SqlParam()}");

        var debug = qb.ToDebug();
        Assert.DoesNotContain("WARNING", debug);
        Assert.Contains(body, debug);
    }

    [Fact]
    public void A_custom_renderer_without_the_new_overload_still_renders()
    {
        ISqlDebugRenderer custom = new TwoArgumentRenderer();
        Assert.Equal("custom", custom.Render("SELECT 1", new Dictionary<string, object?>(), fullValues: true));
    }

    private sealed class TwoArgumentRenderer : ISqlDebugRenderer
    {
        public string Render(string sql, IReadOnlyDictionary<string, object?> parameters) => "custom";
    }

    // ------------------------------------------------------ array-typed rowset column

    private sealed record ArrayRow(long Id, float[] Embedding);

    [Fact]
    public void A_rowset_column_of_arrays_is_refused_with_the_column_named()
    {
        var qb = NewBuilder();

        var ex = Assert.Throws<InvalidOperationException>(() =>
        {
            var set = qb.RowSet("c", new[] { new ArrayRow(1, [1f, 2f]) }, map =>
            {
                map.Column("id", x => x.Id);
                map.Column("embedding", x => x.Embedding);
            });
            qb.Append($"INSERT INTO chunk SELECT c.id, c.embedding FROM {set}");
        });

        Assert.Contains("'embedding'", ex.Message);
        Assert.Contains("AsVector()", ex.Message);
    }

    private sealed record BlobRow(long Id, byte[] Payload);

    [Fact]
    public void A_rowset_column_of_byte_arrays_is_still_allowed()
    {
        var qb = NewBuilder();
        var set = qb.RowSet("c", new[] { new BlobRow(1, [1, 2]) }, map =>
        {
            map.Column("id", x => x.Id);
            map.Column("payload", x => x.Payload);
        });
        qb.Append($"INSERT INTO blob SELECT c.id, c.payload FROM {set}");

        Assert.Contains("unnest(", qb.Sql);
    }
}
