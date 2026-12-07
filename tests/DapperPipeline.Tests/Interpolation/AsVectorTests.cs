using DapperPipeline.Abstractions;
using DapperPipeline.Debugging;
using DapperPipeline.Dialects.PostgreSql;
using DapperPipeline.Dialects.Sqlite;
using DapperPipeline.Dialects.SqlServer;
using DapperPipeline.QueryBuilding;
using DapperPipeline.RowSets;

namespace DapperPipeline.Tests.Interpolation;

/// <summary><c>AsVector()</c>: the SQL each dialect writes for it, and the dialects that refuse it.</summary>
public sealed class AsVectorTests
{
    private static QueryBuilder Postgres()
    {
        var dialect = new PostgreSqlDialect("Host=localhost");
        var qb = new QueryBuilder(dialect.Scanner, dialect.RowSetRenderer, dialect.DebugRenderer, dialect.VectorBinder);
        qb.BeginCommandScope(1);
        return qb;
    }

    private static IDictionary<string, object?> Params(QueryBuilder qb) => (IDictionary<string, object?>)qb.Parameters;

    private sealed record Chunk(long Id, float[] Embedding);

    [Fact]
    public void A_float_array_is_sent_as_a_real_array_cast_to_vector()
    {
        var qb = Postgres();
        float[] queryVector = [0.1f, 0.2f, 0.3f];

        qb.Append($"ORDER BY embedding <=> {queryVector.AsVector()}");

        Assert.Equal("ORDER BY embedding <=> @p001_QueryVector::vector", qb.Sql);
        Assert.Equal(queryVector, Assert.IsType<float[]>(Params(qb)["@p001_QueryVector"]));
    }

    [Fact]
    public void ReadOnlyMemory_from_an_AI_SDK_works_the_same_way()
    {
        var qb = Postgres();
        ReadOnlyMemory<float> embedding = new float[] { 1, 2, 3 };

        qb.Append($"ORDER BY embedding <=> {embedding.AsVector()}");

        Assert.Equal("ORDER BY embedding <=> @p001_Embedding::vector", qb.Sql);
        Assert.Equal([1f, 2f, 3f], Assert.IsType<float[]>(Params(qb)["@p001_Embedding"]));
    }

    [Fact]
    public void Changing_the_array_after_the_append_does_not_change_what_is_sent()
    {
        var qb = Postgres();
        float[] queryVector = [0.1f, 0.2f, 0.3f];

        qb.Append($"SELECT {queryVector.AsVector()}");
        queryVector[0] = 99;

        Assert.Equal([0.1f, 0.2f, 0.3f], Assert.IsType<float[]>(Params(qb)["@p001_QueryVector"]));
    }

    [Fact]
    public void The_same_vector_used_twice_is_one_parameter()
    {
        var qb = Postgres();
        float[] queryVector = [0.1f, 0.2f, 0.3f];
        float[] sameNumbers = [0.1f, 0.2f, 0.3f];

        qb.Append($"SELECT embedding <=> {queryVector.AsVector()} FROM chunk ORDER BY embedding <=> {queryVector.AsVector()}");
        qb.Where(w => w.Append($"embedding <=> {sameNumbers.AsVector()} < 0.5"));

        Assert.Equal(
            "SELECT embedding <=> @p001_QueryVector::vector FROM chunk ORDER BY embedding <=> @p001_QueryVector::vector",
            qb.Sql);
        Assert.Single(Params(qb));
    }

    [Fact]
    public void One_array_refilled_between_appends_sends_each_set_of_contents()
    {
        var qb = Postgres();
        float[] buffer = [1, 2, 3];

        qb.Append($"SELECT {buffer.AsVector()}");
        buffer[0] = 7;
        qb.Append($", {buffer.AsVector()}");

        var sent = Params(qb).Values.Select(v => Assert.IsType<float[]>(v)).ToList();
        Assert.Equal(2, sent.Count);
        Assert.Contains(sent, v => v.SequenceEqual(new float[] { 1, 2, 3 }));
        Assert.Contains(sent, v => v.SequenceEqual(new float[] { 7, 2, 3 }));
    }

    [Fact]
    public void A_slice_of_a_larger_array_is_copied_out()
    {
        var qb = Postgres();
        float[] buffer = [9, 1, 2, 3, 9];
        var slice = new ReadOnlyMemory<float>(buffer, 1, 3);
        var prefix = new ReadOnlyMemory<float>(buffer, 0, 3);

        qb.Append($"SELECT {slice.AsVector()}, {prefix.AsVector()}");

        Assert.Equal([1f, 2f, 3f], Assert.IsType<float[]>(Params(qb)["@p001_Slice"]));
        Assert.Equal([9f, 1f, 2f], Assert.IsType<float[]>(Params(qb)["@p001_Prefix"]));
    }

    [Fact]
    public void The_where_builder_takes_a_vector()
    {
        var qb = Postgres();
        float[] q = [1, 2, 3];

        var where = qb.Where(w => w.Append($"embedding <=> {q.AsVector()} < 0.5"));

        Assert.Contains("embedding <=> @p001_Q::vector < 0.5", where.ToString());
    }

    [Fact]
    public void A_vector_rowset_column_is_one_flat_array_sliced_in_SQL()
    {
        var qb = Postgres();
        var chunks = new[] { new Chunk(1, [1, 2, 3]), new Chunk(2, [4, 5, 6]) };

        var rows = qb.RowSet("c", chunks, map =>
        {
            map.Column("id", x => x.Id);
            map.Column("embedding", x => x.Embedding.AsVector());
        });
        qb.Append($"INSERT INTO chunk (id, embedding) SELECT c.id, c.embedding FROM {rows}");

        Assert.Equal(
            "INSERT INTO chunk (id, embedding) SELECT c.id, c.embedding FROM " +
            "(SELECT c_u.id, (@p001_C_embedding)[(c_u.c_ord::int - 1) * 3 + 1 : c_u.c_ord::int * 3]::vector AS embedding " +
            "FROM unnest(@p001_C_id) WITH ORDINALITY AS c_u(id, c_ord)) AS c",
            qb.Sql);
        Assert.Equal([1f, 2f, 3f, 4f, 5f, 6f], Assert.IsType<float[]>(Params(qb)["@p001_C_embedding"]));
    }

    [Fact]
    public void A_rowset_of_only_vectors_counts_its_rows_with_generate_series()
    {
        var qb = Postgres();
        var vectors = new[] { new float[] { 1, 2 }, [3, 4], [5, 6] };

        var rows = qb.RowSet("v", vectors, map => map.Column("embedding", x => x.AsVector()));
        qb.Append($"SELECT v.embedding FROM {rows}");

        Assert.Contains("FROM generate_series(1, 3) AS v_u(v_ord)", qb.Sql);
    }

    [Fact]
    public void Vectors_of_different_lengths_in_one_rowset_column_are_refused()
    {
        var qb = Postgres();
        var chunks = new[] { new Chunk(1, [1, 2, 3]), new Chunk(2, [4, 5]) };

        var ex = Assert.Throws<InvalidOperationException>(() =>
        {
            var rows = qb.RowSet("c", chunks, map => map.Column("embedding", x => x.Embedding.AsVector()));
            qb.Append($"SELECT * FROM {rows}");
        });
        Assert.Contains("row 2 has 2", ex.Message);
    }

    [Fact]
    public void The_debug_output_casts_to_vector()
    {
        var qb = Postgres();
        float[] q = [1, 2, 3];

        qb.Append($"SELECT {q.AsVector()}");

        Assert.Contains("ARRAY[1,2,3]::vector", qb.ToDebug().Replace(" ", ""));
    }

    public static TheoryData<string> DialectsWithoutVectors => ["SqlServer", "Sqlite"];

    private static QueryBuilder Without(string dialect)
    {
        IDatabaseDialect d = dialect == "SqlServer" ? new SqlServerDialect("Server=x") : new SqliteDialect("Data Source=x");
        var qb = new QueryBuilder(d.Scanner, d.RowSetRenderer, d.DebugRenderer, d.VectorBinder);
        qb.BeginCommandScope(1);
        return qb;
    }

    [Theory]
    [MemberData(nameof(DialectsWithoutVectors))]
    public void A_dialect_without_vectors_refuses_one_in_a_hole(string dialect)
    {
        var qb = Without(dialect);
        float[] q = [1, 2, 3];

        var ex = Assert.Throws<InvalidOperationException>(() => qb.Append($"SELECT {q.AsVector()}"));
        Assert.Contains("no vector type", ex.Message);
    }

    [Theory]
    [MemberData(nameof(DialectsWithoutVectors))]
    public void A_dialect_without_vectors_refuses_one_in_a_rowset(string dialect)
    {
        var qb = Without(dialect);
        var chunks = new[] { new Chunk(1, [1, 2, 3]) };

        var ex = Assert.Throws<InvalidOperationException>(() =>
        {
            var rows = qb.RowSet("c", chunks, map => map.Column("embedding", x => x.Embedding.AsVector()));
            qb.Append($"SELECT * FROM {rows}");
        });
        Assert.Contains("no vector type", ex.Message);
    }

    [Fact]
    public void A_builder_made_without_a_vector_binder_refuses_one()
    {
        var qb = new QueryBuilder(new PostgreSqlParameterScanner(), ValuesRowSetRenderer.Instance, InlineDebugRenderer.Instance);
        qb.BeginCommandScope(1);
        float[] q = [1];

        Assert.Throws<InvalidOperationException>(() => qb.Append($"SELECT {q.AsVector()}"));
    }
}
