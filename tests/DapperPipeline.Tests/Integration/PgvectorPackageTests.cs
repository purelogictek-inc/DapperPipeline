using DapperPipeline.Abstractions;
using DapperPipeline.Commands;
using DapperPipeline.Debugging;
using DapperPipeline.Dialects.PostgreSql;
using DapperPipeline.QueryBuilding;
using DapperPipeline.Tests.Documentation;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pgvector;

namespace DapperPipeline.Tests.Integration;

/// <summary>The PureLogicTek.DapperPipeline.PostgreSql.Pgvector package.</summary>
public sealed class PgvectorPackageTests : IDisposable
{
    private const string SkipReason = "PostgreSQL with pgvector not reachable — start the pgvector container";

    private readonly string _schema = $"dp_{Guid.NewGuid():N}"[..12];
    private readonly bool _available = Db.PgvectorAvailable;

    public PgvectorPackageTests()
    {
        if (!_available) return;
        using var conn = new NpgsqlConnection(Db.PostgresConnection);
        conn.Open();
        Db.Exec(conn, $"""
            CREATE SCHEMA {_schema};
            CREATE TABLE {_schema}.chunk (id bigint PRIMARY KEY, body text NOT NULL, embedding vector(3) NOT NULL);
            """);
    }

    public void Dispose()
    {
        if (!_available) return;
        using var conn = new NpgsqlConnection(Db.PostgresConnection);
        conn.Open();
        Db.Exec(conn, $"DROP SCHEMA IF EXISTS {_schema} CASCADE;");
    }

    private sealed class TestCommand : BaseQueryCommand
    {
        public Action<IQueryBuilder> OnBuild { get; set; } = _ => { };
        public Action<IDapperResultProcessor> OnProcess { get; set; } = _ => { };
        public override void Build(IQueryBuilder builder, IPipelineState state) => OnBuild(builder);
        public override void Process(IDapperResultProcessor processor) => OnProcess(processor);
    }

    private sealed class Hit
    {
        public long Id { get; set; }
        public Vector? Embedding { get; set; }
    }

    private static ServiceProvider Provider() =>
        new ServiceCollection()
            .AddDapperPipelineWithPgvector(Db.PostgresConnection)
            .AddTransient<TestCommand>()
            .BuildServiceProvider();

    private static Task Run(ServiceProvider sp, Action<IQueryBuilder> build, Action<IDapperResultProcessor>? process = null) =>
        sp.GetRequiredService<IDapperPipeline>()
            .ResolveAndRegister<TestCommand>(c => { c.OnBuild = build; if (process is not null) c.OnProcess = process; })
            .RunAsync(CancellationToken.None);

    [SkippableFact]
    public async Task One_line_setup_inserts_and_searches_vectors()
    {
        Skip.IfNot(_available, SkipReason);
        await using var sp = Provider();

        var chunks = new[]
        {
            (Id: 1L, Body: "near", Embedding: new Vector(new float[] { 1, 0, 0 })),
            (Id: 2L, Body: "far", Embedding: new Vector(new float[] { 0, 1, 0 })),
        };
        await Run(sp, b =>
        {
            var rows = b.RowSet("c", chunks, map =>
            {
                map.Column("id", x => x.Id);
                map.Column("body", x => x.Body);
                map.Column("embedding", x => x.Embedding);
            });
            b.Append($"INSERT INTO {_schema.SqlIdentifier()}.chunk SELECT c.id, c.body, c.embedding FROM {rows}");
        });

        var queryVector = new Vector(new float[] { 0.9f, 0.1f, 0 });
        var limit = 1;
        List<Hit> hits = [];
        await Run(sp,
            b => b.Append($"""
                SELECT id, embedding FROM {_schema.SqlIdentifier()}.chunk
                ORDER BY embedding <=> {queryVector.SqlParam()} LIMIT {limit}
                """),
            p => p.Read<Hit>(rows => hits = rows.ToList()));

        var hit = Assert.Single(hits);
        Assert.Equal(1L, hit.Id);
        Assert.Equal(new float[] { 1, 0, 0 }, hit.Embedding!.ToArray());
    }

    [SkippableFact]
    public async Task The_container_owns_the_data_source_and_disposes_it()
    {
        Skip.IfNot(_available, SkipReason);

        NpgsqlDataSource dataSource;
        await using (var sp = Provider())
        {
            sp.GetRequiredService<IDapperPipeline>();
            dataSource = sp.GetRequiredService<NpgsqlDataSource>();
            await using var conn = await dataSource.OpenConnectionAsync();
        }

        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await dataSource.OpenConnectionAsync());
    }

    private sealed class AppDb;
    private sealed class WorkerDb;

    [SkippableFact]
    public async Task Typed_setup_gives_each_database_its_own_data_source_and_pipeline()
    {
        Skip.IfNot(_available, SkipReason);

        NpgsqlDataSource app, worker;
        await using (var sp = new ServiceCollection()
            .AddDapperPipelineWithPgvector<AppDb>(Db.PostgresConnection + ";Application Name=dp_app")
            .AddDapperPipelineWithPgvector<WorkerDb>(Db.PostgresConnection + ";Application Name=dp_worker")
            .AddTransient<TestCommand>()
            .BuildServiceProvider())
        {
            app = sp.GetRequiredKeyedService<NpgsqlDataSource>(typeof(AppDb));
            worker = sp.GetRequiredKeyedService<NpgsqlDataSource>(typeof(WorkerDb));
            Assert.NotSame(app, worker);

            var vector = new Vector(new float[] { 1, 0, 0 });
            await sp.GetRequiredService<IDapperPipeline<AppDb>>()
                .ResolveAndRegister<TestCommand>(c => c.OnBuild = b => b.Append(
                    $"INSERT INTO {_schema.SqlIdentifier()}.chunk VALUES (1, current_setting('application_name'), {vector.SqlParam()})"))
                .RunAsync(CancellationToken.None);

            string? body = null;
            await sp.GetRequiredService<IDapperPipeline<WorkerDb>>()
                .ResolveAndRegister<TestCommand>(c =>
                {
                    c.OnBuild = b => b.Append($"SELECT body || '>' || current_setting('application_name') FROM {_schema.SqlIdentifier()}.chunk");
                    c.OnProcess = p => p.Read<string>(rows => body = rows.Single());
                })
                .RunAsync(CancellationToken.None);

            Assert.Equal("dp_app>dp_worker", body);
        }

        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await app.OpenConnectionAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await worker.OpenConnectionAsync());
    }

    [Fact]
    public void Configure_runs_against_the_data_source_builder()
    {
        var called = false;
        using var sp = new ServiceCollection()
            .AddDapperPipelineWithPgvector("Host=localhost", b => called = b is not null)
            .BuildServiceProvider();

        sp.GetRequiredService<IDatabaseDialect>();
        Assert.True(called);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_pipeline_uses_its_own_data_source_when_the_app_registers_another(bool appRegistersFirst)
    {
        using var other = NpgsqlDataSource.Create("Host=other-host;Database=other");
        var services = new ServiceCollection();
        if (appRegistersFirst) services.AddSingleton(other);
        services.AddDapperPipelineWithPgvector("Host=pipeline-host;Database=vectors");
        if (!appRegistersFirst) services.AddSingleton(other);
        using var sp = services.BuildServiceProvider();

        using var conn = sp.GetRequiredService<IDatabaseDialect>().CreateConnection();

        Assert.Contains("pipeline-host", conn.ConnectionString);
        Assert.Same(other, sp.GetRequiredService<NpgsqlDataSource>());
    }

    [Fact]
    public void With_the_package_a_refilled_array_also_sends_each_set_of_contents()
    {
        using var sp = new ServiceCollection().AddDapperPipelineWithPgvector("Host=localhost").BuildServiceProvider();
        var dialect = sp.GetRequiredService<IDatabaseDialect>();
        var qb = new QueryBuilder(dialect.Scanner, dialect.RowSetRenderer, dialect.DebugRenderer, dialect.VectorBinder);
        qb.BeginCommandScope(1);
        float[] buffer = [1, 2, 3];

        qb.Append($"SELECT {buffer.AsVector()}, {buffer.AsVector()}");
        buffer[0] = 7;
        qb.Append($", {buffer.AsVector()}");

        var sent = ((IDictionary<string, object?>)qb.Parameters).Values.Select(v => Assert.IsType<Vector>(v).ToArray()).ToList();
        Assert.Equal(2, sent.Count);
        Assert.Contains(sent, v => v.SequenceEqual(new float[] { 1, 2, 3 }));
        Assert.Contains(sent, v => v.SequenceEqual(new float[] { 7, 2, 3 }));
    }

    [Fact]
    public void Reading_a_vector_into_a_float_array_reuses_its_array()
    {
        float[] values = [1, 2, 3];
        float[] buffer = [9, 1, 2, 3, 9];

        Assert.Same(values, new FloatArrayHandler().Parse(new Vector(values)));
        Assert.Equal([1f, 2f, 3f], new FloatArrayHandler().Parse(new Vector(new ReadOnlyMemory<float>(buffer, 1, 3)))!);
        Assert.Same(values, new FloatArrayHandler().Parse(values));
    }

    [Fact]
    public void A_memory_parameter_is_sent_as_its_array_or_a_copy_of_a_slice()
    {
        float[] values = [1, 2, 3];
        float[] buffer = [9, 1, 2, 3, 9];
        var whole = new NpgsqlParameter();
        var slice = new NpgsqlParameter();

        new FloatMemoryHandler().SetValue(whole, values);
        new FloatMemoryHandler().SetValue(slice, new ReadOnlyMemory<float>(buffer, 1, 3));

        Assert.Same(values, whole.Value);
        Assert.Equal([1f, 2f, 3f], Assert.IsType<float[]>(slice.Value));
    }

    [Fact]
    public void SqlParam_names_the_parameter_from_the_variable()
    {
        var qb = new QueryBuilder(new PostgreSqlParameterScanner(), PostgreSqlRowSetRenderer.Instance, InlineDebugRenderer.Instance);
        qb.BeginCommandScope(1);
        var queryVector = new Vector(new float[] { 1, 2, 3 });

        qb.Append($"ORDER BY embedding <=> {queryVector.SqlParam()}");

        Assert.Equal("ORDER BY embedding <=> @p001_QueryVector", qb.Sql);
        Assert.Same(queryVector, Assert.Single((IDictionary<string, object?>)qb.Parameters).Value);
    }

    [Fact]
    public void A_bare_vector_in_a_hole_still_does_not_compile_with_the_package_referenced()
    {
        var errors = ReadmeCompilationTests.Compile(
            """
            var queryVector = new Pgvector.Vector(new float[] { 1, 2, 3 });
            builder.Append($"ORDER BY embedding <=> {queryVector}");
            """);

        Assert.Contains(errors, e => e.Id == "CS0619");
    }

    [Fact]
    public void SqlParam_on_a_vector_compiles_in_both_handlers()
        => Assert.Empty(ReadmeCompilationTests.Compile(
            """
            var queryVector = new Pgvector.Vector(new float[] { 1, 2, 3 });
            builder.Append($"ORDER BY embedding <=> {queryVector.SqlParam()}");
            var where = builder.Where(w => w.Append($"embedding = {queryVector.SqlParam()}"));
            """));
}
