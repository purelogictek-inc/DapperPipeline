using DapperPipeline.Abstractions;
using DapperPipeline.Commands;
using DapperPipeline.DependencyInjection;
using DapperPipeline.Dialects.PostgreSql;
using DapperPipeline.Interpolation;
using DapperPipeline.QueryBuilding;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pgvector;

namespace DapperPipeline.Tests.Integration;

/// <summary>
/// <c>AsVector()</c> against PostgreSQL with pgvector, both ways: a plain connection string with no
/// pgvector library ("plain"), and the Pgvector package's one-line setup ("pgvector").
/// </summary>
public sealed class AsVectorIntegrationTests : IDisposable
{
    private const string SkipReason = "PostgreSQL with pgvector not reachable — start the pgvector container";

    private readonly string _schema = $"dp_{Guid.NewGuid():N}"[..12];
    private readonly bool _available = Db.PgvectorAvailable;

    public AsVectorIntegrationTests()
    {
        if (!_available) return;
        using var conn = new NpgsqlConnection(Db.PostgresConnection);
        conn.Open();
        Db.Exec(conn, $"""
            CREATE SCHEMA {_schema};
            CREATE TABLE {_schema}.chunk (id bigint PRIMARY KEY, body text NOT NULL, embedding vector(3) NOT NULL);
            CREATE TABLE {_schema}.big (id bigint PRIMARY KEY, embedding vector(1024) NOT NULL);
            CREATE TABLE {_schema}.half (id bigint PRIMARY KEY, embedding halfvec(3) NOT NULL);
            CREATE TABLE {_schema}.kinds (id bigint PRIMARY KEY, h halfvec(3), s sparsevec(5));
            """);
    }

    public void Dispose()
    {
        if (!_available) return;
        using var conn = new NpgsqlConnection(Db.PostgresConnection);
        conn.Open();
        Db.Exec(conn, $"DROP SCHEMA IF EXISTS {_schema} CASCADE;");
    }

    private string T(string table) => $"{_schema}.{table}";

    private sealed class Cmd : BaseQueryCommand
    {
        public Action<IQueryBuilder> OnBuild { get; set; } = _ => { };
        public Action<IDapperResultProcessor> OnProcess { get; set; } = _ => { };
        public override void Build(IQueryBuilder builder, IPipelineState state) => OnBuild(builder);
        public override void Process(IDapperResultProcessor processor) => OnProcess(processor);
    }

    private sealed record Chunk(long Id, string Body, float[] Embedding);

    public static TheoryData<string> Modes => ["plain", "pgvector"];

    private static ServiceProvider Provider(string mode)
    {
        var services = new ServiceCollection();
        if (mode == "plain") services.AddDapperPipeline(new PostgreSqlDialect(Db.PostgresConnection));
        else services.AddDapperPipelineWithPgvector(Db.PostgresConnection);
        services.AddTransient<Cmd>();
        return services.BuildServiceProvider();
    }

    private static Task Run(ServiceProvider sp, Action<IQueryBuilder> build, Action<IDapperResultProcessor>? process = null) =>
        sp.GetRequiredService<IDapperPipeline>()
            .ResolveAndRegister<Cmd>(c => { c.OnBuild = build; if (process is not null) c.OnProcess = process; })
            .RunAsync(CancellationToken.None);

    private async Task<List<long>> Nearest(ServiceProvider sp, ReadOnlyMemory<float> query, int limit)
    {
        List<long> ids = [];
        await Run(sp,
            b => b.Append($"SELECT id FROM {_schema.SqlIdentifier()}.chunk ORDER BY embedding <=> {query.AsVector()} LIMIT {limit}"),
            p => p.Read<long>(rows => ids = rows.ToList()));
        return ids;
    }

    [SkippableTheory]
    [MemberData(nameof(Modes))]
    public async Task A_hole_inserts_and_searches(string mode)
    {
        Skip.IfNot(_available, SkipReason);
        await using var sp = Provider(mode);

        float[] near = [1, 0, 0];
        float[] far = [0, 1, 0];
        await Run(sp, b => b.Append($"""
            INSERT INTO {_schema.SqlIdentifier()}.chunk VALUES (1, 'near', {near.AsVector()}), (2, 'far', {far.AsVector()})
            """));

        ReadOnlyMemory<float> query = new float[] { 0.9f, 0.1f, 0 };
        Assert.Equal([1L, 2L], await Nearest(sp, query, 2));
    }

    [SkippableTheory]
    [MemberData(nameof(Modes))]
    public async Task A_rowset_inserts_500_vectors_of_1024_dimensions(string mode)
    {
        Skip.IfNot(_available, SkipReason);
        await using var sp = Provider(mode);

        var random = new Random(7);
        var rows = Enumerable.Range(1, 500)
            .Select(i => (Id: (long)i, Embedding: Enumerable.Range(0, 1024).Select(_ => (float)random.NextDouble()).ToArray()))
            .ToList();

        await Run(sp, b =>
        {
            var set = b.RowSet("r", rows, map =>
            {
                map.Column("id", x => x.Id);
                map.Column("embedding", x => x.Embedding.AsVector());
            });
            b.Append($"INSERT INTO {_schema.SqlIdentifier()}.big (id, embedding) SELECT r.id, r.embedding FROM {set}");
        });

        float[]? stored = null;
        var probe = 317L;
        await Run(sp,
            b => b.Append($"SELECT embedding::real[] FROM {_schema.SqlIdentifier()}.big WHERE id = {probe}"),
            p => p.Read<float[]>(r => stored = r.Single()));

        Assert.Equal(rows[316].Embedding, stored);
    }

    [SkippableTheory]
    [MemberData(nameof(Modes))]
    public async Task A_rowset_with_other_columns_keeps_rows_together(string mode)
    {
        Skip.IfNot(_available, SkipReason);
        await using var sp = Provider(mode);

        var chunks = new[] { new Chunk(1, "x", [1, 0, 0]), new Chunk(2, "y", [0, 1, 0]), new Chunk(3, "z", [0, 0, 1]) };
        await Run(sp, b =>
        {
            var set = b.RowSet("c", chunks, map =>
            {
                map.Column("id", x => x.Id);
                map.Column("body", x => x.Body);
                map.Column("embedding", x => x.Embedding.AsVector());
            });
            b.Append($"INSERT INTO {_schema.SqlIdentifier()}.chunk (id, body, embedding) SELECT c.id, c.body, c.embedding FROM {set}");
        });

        List<string> pairs = [];
        await Run(sp,
            b => b.Append($"SELECT body || ':' || embedding::text FROM {_schema.SqlIdentifier()}.chunk ORDER BY id"),
            p => p.Read<string>(r => pairs = r.ToList()));

        Assert.Equal(["x:[1,0,0]", "y:[0,1,0]", "z:[0,0,1]"], pairs);
    }

    [SkippableTheory]
    [MemberData(nameof(Modes))]
    public async Task An_empty_rowset_inserts_nothing(string mode)
    {
        Skip.IfNot(_available, SkipReason);
        await using var sp = Provider(mode);

        var none = Array.Empty<Chunk>();
        await Run(sp, b =>
        {
            var set = b.RowSet("c", none, map =>
            {
                map.Column("id", x => x.Id);
                map.Column("body", x => x.Body);
                map.Column("embedding", x => x.Embedding.AsVector());
            });
            b.Append($"INSERT INTO {_schema.SqlIdentifier()}.chunk (id, body, embedding) SELECT c.id, c.body, c.embedding FROM {set}");
        });

        long count = -1;
        await Run(sp, b => b.Append($"SELECT count(*) FROM {_schema.SqlIdentifier()}.chunk"), p => p.Read<long>(r => count = r.Single()));
        Assert.Equal(0, count);
    }

    [SkippableTheory]
    [MemberData(nameof(Modes))]
    public async Task A_cast_in_the_SQL_sends_a_halfvec(string mode)
    {
        Skip.IfNot(_available, SkipReason);
        await using var sp = Provider(mode);

        float[] values = [0.5f, 0.25f, 0.125f];
        await Run(sp, b => b.Append($"INSERT INTO {_schema.SqlIdentifier()}.half VALUES (1, {values.AsVector()}::halfvec)"));

        string? text = null;
        await Run(sp, b => b.Append($"SELECT embedding::text FROM {_schema.SqlIdentifier()}.half"), p => p.Read<string>(r => text = r.Single()));
        Assert.Equal("[0.5,0.25,0.125]", text);
    }

    [SkippableTheory]
    [MemberData(nameof(Modes))]
    public async Task Debug_output_runs_when_pasted(string mode)
    {
        Skip.IfNot(_available, SkipReason);
        var dialect = mode == "plain"
            ? new PostgreSqlDialect(Db.PostgresConnection)
            : new PostgreSqlDialect(Db.PostgresConnection) { Pgvector = PgvectorEncodingForTests() };
        var qb = new QueryBuilder(dialect.Scanner, dialect.RowSetRenderer, dialect.DebugRenderer, dialect.VectorBinder);
        qb.BeginCommandScope(1);

        float[] one = [0.1f, 0.2f, 0.3f];
        var chunks = new[] { new Chunk(2, "b", [1, 2, 3]), new Chunk(3, "c", [4, 5, 6]) };
        qb.Append($"INSERT INTO {_schema.SqlIdentifier()}.chunk VALUES (1, 'a', {one.AsVector()});\n");
        var set = qb.RowSet("c", chunks, map =>
        {
            map.Column("id", x => x.Id);
            map.Column("body", x => x.Body);
            map.Column("embedding", x => x.Embedding.AsVector());
        });
        qb.Append($"INSERT INTO {_schema.SqlIdentifier()}.chunk SELECT c.id, c.body, c.embedding FROM {set}");

        await using var conn = new NpgsqlConnection(Db.PostgresConnection);
        await conn.OpenAsync();
        await using (var cmd = new NpgsqlCommand(qb.ToDebug(), conn)) await cmd.ExecuteNonQueryAsync();
        await using var count = new NpgsqlCommand($"SELECT count(*) FROM {T("chunk")}", conn);
        Assert.Equal(3L, await count.ExecuteScalarAsync());
    }

    // The same encoding the Pgvector package sets, without registering anything.
    private static PgvectorEncoding PgvectorEncodingForTests() =>
        new(v => new Vector(v), list => list.Select(v => new Vector(v)).ToArray());

    private sealed class Readback
    {
        public long Id { get; set; }
        public float[] AsArray { get; set; } = [];
        public ReadOnlyMemory<float> AsMemory { get; set; }
        public Vector AsVector { get; set; } = null!;
    }

    [SkippableFact]
    public async Task With_the_package_a_vector_column_reads_into_float_array_memory_or_Vector()
    {
        Skip.IfNot(_available, SkipReason);
        await using var sp = Provider("pgvector");

        float[] stored = [1, 2, 3];
        await Run(sp, b => b.Append($"INSERT INTO {_schema.SqlIdentifier()}.chunk VALUES (1, 'a', {stored.AsVector()})"));

        Readback? row = null;
        await Run(sp,
            b => b.Append($"SELECT id, embedding AS asarray, embedding AS asmemory, embedding AS asvector FROM {_schema.SqlIdentifier()}.chunk"),
            p => p.Read<Readback>(r => row = r.Single()));

        Assert.Equal(stored, row!.AsArray);
        Assert.Equal(stored, row.AsMemory.ToArray());
        Assert.Equal(stored, row.AsVector.ToArray());
    }

    [SkippableFact]
    public async Task Without_the_package_a_real_array_cast_reads_a_vector()
    {
        Skip.IfNot(_available, SkipReason);
        await using var sp = Provider("plain");

        float[] stored = [1, 2, 3];
        await Run(sp, b => b.Append($"INSERT INTO {_schema.SqlIdentifier()}.chunk VALUES (1, 'a', {stored.AsVector()})"));

        float[]? read = null;
        await Run(sp,
            b => b.Append($"SELECT embedding::real[] FROM {_schema.SqlIdentifier()}.chunk"),
            p => p.Read<float[]>(r => read = r.Single()));
        Assert.Equal(stored, read);
    }

    private sealed class Kinds
    {
        public long Id { get; set; }
        public HalfVector H { get; set; } = null!;
        public SparseVector S { get; set; } = null!;
    }

    [SkippableFact]
    public async Task With_the_package_halfvec_and_sparsevec_bind_and_read()
    {
        Skip.IfNot(_available, SkipReason);
        await using var sp = Provider("pgvector");

        var h = new HalfVector(new[] { (Half)1, (Half)2, (Half)3 });
        var s = new SparseVector(new Dictionary<int, float> { [0] = 1, [3] = 2 }, 5);
        await Run(sp, b => b.Append($"INSERT INTO {_schema.SqlIdentifier()}.kinds VALUES (1, {Sql.Value(h)}, {Sql.Value(s)})"));

        Kinds? row = null;
        await Run(sp, b => b.Append($"SELECT id, h, s FROM {_schema.SqlIdentifier()}.kinds"), p => p.Read<Kinds>(r => row = r.Single()));

        Assert.Equal(h.ToArray(), row!.H.ToArray());
        Assert.Equal(s.ToArray(), row.S.ToArray());
    }

    [Fact]
    public void The_package_switches_the_dialect_to_send_pgvector_values()
    {
        using var sp = new ServiceCollection().AddDapperPipelineWithPgvector("Host=localhost").BuildServiceProvider();
        var dialect = sp.GetRequiredService<IDatabaseDialect>();

        Assert.IsType<Vector>(dialect.VectorBinder!.ToParameter(new float[] { 1, 2 }.AsVector()));
        Assert.IsType<float[]>(new PostgreSqlDialect("Host=localhost").VectorBinder.ToParameter(new float[] { 1, 2 }.AsVector()));
    }
}
