using Dapper;
using DapperPipeline.Abstractions;
using DapperPipeline.Commands;
using DapperPipeline.Dialects.PostgreSql;
using DapperPipeline.Interpolation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Pgvector;
using Pgvector.Dapper;

namespace DapperPipeline.Tests.Integration;

/// <summary>
/// Runs the pipeline against PostgreSQL with the pgvector extension, through a data-source dialect.
/// Skipped when the server has no pgvector (a plain <c>postgres</c> image).
/// </summary>
public sealed class PgvectorIntegrationTests : IDisposable
{
    private const string SkipReason = "PostgreSQL with pgvector not reachable — start the pgvector container";

    private readonly string _schema = $"dp_{Guid.NewGuid():N}"[..12];
    private readonly bool _available = Db.PgvectorAvailable;
    private readonly NpgsqlDataSource? _dataSource;

    static PgvectorIntegrationTests() => SqlMapper.AddTypeHandler(new VectorTypeHandler());

    public PgvectorIntegrationTests()
    {
        if (!_available) return;

        var builder = new NpgsqlDataSourceBuilder(Db.PostgresConnection);
        builder.UseVector();
        _dataSource = builder.Build();

        using var conn = _dataSource.OpenConnection();
        Db.Exec(conn, $"""
            CREATE SCHEMA {_schema};
            CREATE TABLE {_schema}.chunk (
                id        bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                tenant_id bigint NOT NULL,
                body      text   NOT NULL,
                rank      int    NULL,
                body_tsv  tsvector GENERATED ALWAYS AS (to_tsvector('english', body)) STORED,
                embedding vector(3) NOT NULL,
                UNIQUE (tenant_id, body)
            );
            CREATE TABLE {_schema}.big_chunk (
                tenant_id bigint NOT NULL,
                body      text   NOT NULL,
                embedding vector(1024) NOT NULL
            );
            """);
    }

    public void Dispose()
    {
        if (_dataSource is null) return;
        using (var conn = _dataSource.OpenConnection())
            Db.Exec(conn, $"DROP SCHEMA IF EXISTS {_schema} CASCADE;");
        _dataSource.Dispose();
    }

    private sealed record Chunk(long TenantId, string Body, Vector Embedding, int? Rank = null);

    private sealed class Hit
    {
        public string Body { get; set; } = "";
        public Vector? Embedding { get; set; }
    }

    /// <summary>A command whose SQL and result handling are supplied by the test.</summary>
    private sealed class TestCommand : BaseQueryCommand
    {
        public Action<IQueryBuilder> OnBuild { get; set; } = _ => { };
        public Action<IDapperResultProcessor> OnProcess { get; set; } = _ => { };

        public override void Build(IQueryBuilder builder, IPipelineState state) => OnBuild(builder);
        public override void Process(IDapperResultProcessor processor) => OnProcess(processor);
    }

    private IDapperPipeline Pipeline() =>
        Db.Pipeline(new PostgreSqlDialect(_dataSource!), s => s.AddTransient<TestCommand>());

    private Task Run(Action<IQueryBuilder> build, Action<IDapperResultProcessor>? process = null) =>
        Pipeline()
            .ResolveAndRegister<TestCommand>(c => { c.OnBuild = build; if (process is not null) c.OnProcess = process; })
            .RunAsync(CancellationToken.None);

    private void InsertChunks(IQueryBuilder builder, IReadOnlyList<Chunk> chunks, string table = "chunk")
    {
        var rows = builder.RowSet("c", chunks, map =>
        {
            map.Column("tenant_id", x => x.TenantId);
            map.Column("body", x => x.Body);
            map.Column("rank", x => x.Rank);
            map.Column("embedding", x => x.Embedding);
        });

        if (table == "chunk")
            builder.Append($"""
                INSERT INTO {_schema.SqlIdentifier()}.chunk (tenant_id, body, rank, embedding)
                SELECT c.tenant_id, c.body, c.rank, c.embedding FROM {rows}
                """);
        else
            builder.Append($"""
                INSERT INTO {_schema.SqlIdentifier()}.big_chunk (tenant_id, body, embedding)
                SELECT c.tenant_id, c.body, c.embedding FROM {rows}
                """);
    }

    private static readonly Chunk[] Sample =
    [
        new(1, "the quick brown fox", new Vector(new float[] { 1, 0, 0 }), 10),
        new(1, "a lazy sleeping dog", new Vector(new float[] { 0, 1, 0 })),
        new(1, "foxes hunt at night", new Vector(new float[] { 0.9f, 0.1f, 0 }), 30),
        new(2, "another tenant's fox", new Vector(new float[] { 1, 0, 0 })),
    ];

    private long Count(string table)
    {
        using var conn = _dataSource!.OpenConnection();
        using var cmd = new NpgsqlCommand($"SELECT COUNT(*) FROM {_schema}.{table}", conn);
        return (long)cmd.ExecuteScalar()!;
    }

    // ------------------------------------------------------------ data-source dialect

    [SkippableFact]
    public async Task A_batch_through_a_data_source_dialect_is_atomic()
    {
        Skip.IfNot(_available, SkipReason);

        var one = new[] { Sample[0] };

        // Three inserts in one batch; the third repeats the first and violates UNIQUE.
        await Assert.ThrowsAnyAsync<Exception>(() => Pipeline()
            .ResolveAndRegister<TestCommand>(c => c.OnBuild = b => InsertChunks(b, one))
            .ResolveAndRegister<TestCommand>(c => c.OnBuild = b => InsertChunks(b, [Sample[1]]))
            .ResolveAndRegister<TestCommand>(c => c.OnBuild = b => InsertChunks(b, one))
            .RunAsync(CancellationToken.None));

        Assert.Equal(0L, Count("chunk"));
    }

    // -------------------------------------------------------------------- Sql.Value

    [SkippableFact]
    public async Task Sql_Value_inserts_a_vector_and_reads_it_back()
    {
        Skip.IfNot(_available, SkipReason);

        var embedding = new Vector(new float[] { 1, 2, 3 });
        var tenantId = 7L;
        await Run(b => b.Append($"""
            INSERT INTO {_schema.SqlIdentifier()}.chunk (tenant_id, body, embedding)
            VALUES ({tenantId}, {"hello".SqlParam()}, {Sql.Value(embedding)})
            """));

        List<Hit> hits = [];
        await Run(
            b => b.Append($"SELECT body, embedding FROM {_schema.SqlIdentifier()}.chunk WHERE tenant_id = {tenantId}"),
            p => p.Read<Hit>(rows => hits = rows.ToList()));

        var hit = Assert.Single(hits);
        Assert.Equal("hello", hit.Body);
        Assert.Equal(new float[] { 1, 2, 3 }, hit.Embedding!.ToArray());
    }

    [SkippableFact]
    public async Task Filtered_similarity_search_orders_by_distance()
    {
        Skip.IfNot(_available, SkipReason);
        await Run(b => InsertChunks(b, Sample));

        var tenantId = 1L;
        var limit = 2;
        var queryVector = new Vector(new float[] { 1, 0, 0 });

        List<Hit> hits = [];
        await Run(
            b => b.Append($"""
                SELECT body
                FROM   {_schema.SqlIdentifier()}.chunk
                WHERE  tenant_id = {tenantId}
                ORDER  BY embedding <=> {Sql.Value(queryVector)}
                LIMIT  {limit}
                """),
            p => p.Read<Hit>(rows => hits = rows.ToList()));

        Assert.Equal(["the quick brown fox", "foxes hunt at night"], hits.Select(h => h.Body));
    }

    [SkippableTheory]
    [InlineData("@@ websearch_to_tsquery")]
    [InlineData("@@websearch_to_tsquery")]
    public async Task Full_text_match_and_vector_distance_in_one_statement(string match)
    {
        Skip.IfNot(_available, SkipReason);
        await Run(b => InsertChunks(b, Sample));

        var tenantId = 1L;
        var limit = 5;
        var question = "fox";
        var queryVector = new Vector(new float[] { 0, 1, 0 });

        List<Hit> hits = [];
        await Run(
            b =>
            {
                // Two spellings of the same statement: with and without a space after @@.
                if (match == "@@ websearch_to_tsquery")
                    b.Append($"""
                        SELECT body
                        FROM   {_schema.SqlIdentifier()}.chunk
                        WHERE  tenant_id = {tenantId}
                          AND  body_tsv @@ websearch_to_tsquery('english', {question.SqlParam()})
                        ORDER  BY embedding <=> {Sql.Value(queryVector)}
                        LIMIT  {limit}
                        """);
                else
                    b.Append($"""
                        SELECT body
                        FROM   {_schema.SqlIdentifier()}.chunk
                        WHERE  tenant_id = {tenantId}
                          AND  body_tsv @@websearch_to_tsquery('english', {question.SqlParam()})
                        ORDER  BY embedding <=> {Sql.Value(queryVector)}
                        LIMIT  {limit}
                        """);
            },
            p => p.Read<Hit>(rows => hits = rows.ToList()));

        // Both fox rows match the text; the one nearer (0,1,0) comes first.
        Assert.Equal(["foxes hunt at night", "the quick brown fox"], hits.Select(h => h.Body));
    }

    // ---------------------------------------------------------------------- rowsets

    [SkippableFact]
    public async Task RowSet_with_a_vector_column_mixes_with_other_column_types()
    {
        Skip.IfNot(_available, SkipReason);

        await Run(b => InsertChunks(b, Sample));

        using var conn = _dataSource!.OpenConnection();
        var stored = conn.Query<(long TenantId, string Body, int? Rank, Vector Embedding)>(
            $"SELECT tenant_id, body, rank, embedding FROM {_schema}.chunk ORDER BY id").ToList();

        Assert.Equal(Sample.Length, stored.Count);
        for (var i = 0; i < Sample.Length; i++)
        {
            Assert.Equal(Sample[i].TenantId, stored[i].TenantId);
            Assert.Equal(Sample[i].Body, stored[i].Body);
            Assert.Equal(Sample[i].Rank, stored[i].Rank);
            Assert.Equal(Sample[i].Embedding.ToArray(), stored[i].Embedding.ToArray());
        }
    }

    [SkippableFact]
    public async Task RowSet_inserts_500_rows_of_1024_dimension_vectors_on_one_round_trip()
    {
        Skip.IfNot(_available, SkipReason);

        var chunks = Enumerable.Range(0, 500)
            .Select(i => new Chunk(1, $"chunk {i}",
                new Vector(Enumerable.Range(0, 1024).Select(d => (float)((i * 31 + d) % 97) / 97f).ToArray())))
            .ToList();

        await Run(b => InsertChunks(b, chunks, table: "big_chunk"));

        Assert.Equal(500L, Count("big_chunk"));

        using var conn = _dataSource!.OpenConnection();
        var last = conn.QuerySingle<Vector>(
            $"SELECT embedding FROM {_schema}.big_chunk WHERE body = 'chunk 499'");
        Assert.Equal(chunks[499].Embedding.ToArray(), last.ToArray());
    }

    // ------------------------------------------------------------------ debug output

    [SkippableFact]
    public void Debug_output_for_a_vector_rowset_runs_when_pasted_into_postgres()
    {
        Skip.IfNot(_available, SkipReason);

        var qb = new global::DapperPipeline.QueryBuilding.QueryBuilder(
            new PostgreSqlParameterScanner(), PostgreSqlRowSetRenderer.Instance, PostgreSqlDebugRenderer.Instance);
        qb.BeginCommandScope(1);
        InsertChunks(qb, Sample);

        using (var conn = _dataSource!.OpenConnection())
            Db.Exec(conn, qb.ToDebug());

        Assert.Equal((long)Sample.Length, Count("chunk"));
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Logged_sql_shortens_a_large_vector_unless_full_values_are_asked_for(bool fullValues)
    {
        Skip.IfNot(_available, SkipReason);

        var log = new CapturingLoggerProvider();
        var queryVector = new Vector(Enumerable.Range(0, 1024).Select(i => i / 1024f).ToArray());

        await Db.Pipeline(new PostgreSqlDialect(_dataSource!), s =>
            {
                s.AddTransient<TestCommand>();
                s.AddLogging(b => b.AddProvider(log).SetMinimumLevel(LogLevel.Debug));
            })
            .Context(ctx => ctx.LogSqlFullValues = fullValues)
            .ResolveAndRegister<TestCommand>(c =>
            {
                c.OnBuild = b => b.Append($"""
                    SELECT body FROM {_schema.SqlIdentifier()}.big_chunk
                    ORDER BY embedding <=> {Sql.Value(queryVector)} LIMIT 1
                    """);
                c.OnProcess = p => p.Read<Hit>(_ => { });
            })
            .RunAsync(CancellationToken.None);

        var sql = Assert.Single(log.Messages, m => m.StartsWith("SQL:"));
        Assert.Equal(!fullValues, sql.Contains("-- WARNING: 1 value(s)"));
        Assert.Equal(fullValues, sql.Contains(queryVector.ToString()));
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider, ILogger
    {
        public List<string> Messages { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Dispose() { }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Messages) Messages.Add(formatter(state, exception));
        }
    }
}
