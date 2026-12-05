using System.Data;
using DapperPipeline.Abstractions;
using DapperPipeline.Commands;
using DapperPipeline.DependencyInjection;
using DapperPipeline.Dialects.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace DapperPipeline.Tests.Pipeline;

/// <summary>
/// Everything set or registered on a pipeline belongs to its next run, and every exit of
/// <c>RunAsync</c> clears it: a successful run, a throw before execution, and a batch whose
/// commands were all excluded.
/// </summary>
public sealed class RunClearsEverythingTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"dp_{Guid.NewGuid():N}.db");
    private string ConnectionString => $"Data Source={_dbPath}";

    public RunClearsEverythingTests()
    {
        using var conn = new SqliteConnection(ConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE audit (tenant INTEGER NOT NULL, marker TEXT NOT NULL);";
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
    }

    public sealed class DraftSession
    {
        public long TenantId { get; init; }
    }

    private interface IStampCommand : IQueryCommand;

    private sealed class StampCommand : BaseQueryCommand, IStampCommand
    {
        public override void Build(IQueryBuilder builder, IPipelineState state)
        {
            var session = state.Require<DraftSession>();
            builder.Append(
                $"INSERT INTO audit (tenant, marker) VALUES ({session.TenantId}, {state.Bound<string>("Marker")})");
        }
    }

    private sealed class MarkCommand(string marker) : BaseQueryCommand
    {
        public override void Build(IQueryBuilder builder, IPipelineState state) =>
            builder.Append($"INSERT INTO audit (tenant, marker) VALUES (1, {marker.SqlParam()})");
    }

    private sealed class ThrowingCommand : BaseQueryCommand
    {
        public override void Build(IQueryBuilder builder, IPipelineState state) =>
            throw new InvalidOperationException("build failed");
    }

    private sealed class ExcludedCommand : BaseQueryCommand
    {
        public override bool ShouldInclude(out string? reason) { reason = "not today"; return false; }
        public override void Build(IQueryBuilder builder, IPipelineState state) =>
            builder.Append($"INSERT INTO audit (tenant, marker) VALUES (1, 'excluded')");
    }

    private IDapperPipeline Pipeline()
    {
        var services = new ServiceCollection();
        services.AddDapperPipeline(new SqliteDialect(ConnectionString));
        services.AddTransient<IStampCommand, StampCommand>();
        return services.BuildServiceProvider().GetRequiredService<IDapperPipeline>();
    }

    private List<string> Markers()
    {
        using var conn = new SqliteConnection(ConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT marker FROM audit ORDER BY rowid";
        using var reader = cmd.ExecuteReader();
        var markers = new List<string>();
        while (reader.Read()) markers.Add(reader.GetString(0));
        return markers;
    }

    [Fact]
    public async Task State_and_bindings_belong_to_one_run()
    {
        var pipeline = Pipeline();
        await pipeline
            .SetState(new DraftSession { TenantId = 42 })
            .Bind("Marker", "first")
            .ResolveAndRegister<IStampCommand>()
            .RunAsync(CancellationToken.None);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => pipeline.ResolveAndRegister<IStampCommand>().RunAsync(CancellationToken.None));
        Assert.Contains(nameof(DraftSession), ex.Message);
        Assert.Equal(["first"], Markers());
    }

    [Fact]
    public async Task State_set_before_each_run_is_used_by_that_run()
    {
        var pipeline = Pipeline();
        foreach (var marker in new[] { "a", "b", "c" })
            await pipeline
                .SetState(new DraftSession { TenantId = 42 })
                .Bind("Marker", marker)
                .ResolveAndRegister<IStampCommand>()
                .RunAsync(CancellationToken.None);

        Assert.Equal(["a", "b", "c"], Markers());
    }

    [Fact]
    public async Task A_throw_before_execution_leaves_nothing_queued()
    {
        var pipeline = Pipeline().Register(new MarkCommand("never")).Register(new ThrowingCommand());

        await Assert.ThrowsAsync<InvalidOperationException>(() => pipeline.RunAsync(CancellationToken.None));
        Assert.Empty(pipeline.PendingCommands);

        await pipeline.Register(new MarkCommand("next")).RunAsync(CancellationToken.None);
        Assert.Equal(["next"], Markers());
    }

    [Fact]
    public async Task A_batch_with_every_command_excluded_leaves_nothing_queued()
    {
        var pipeline = Pipeline().Register(new ExcludedCommand());

        await pipeline.RunAsync(CancellationToken.None);
        Assert.Empty(pipeline.PendingCommands);

        await pipeline.Register(new MarkCommand("next")).RunAsync(CancellationToken.None);
        Assert.Equal(["next"], Markers());
    }

    [Fact]
    public async Task The_transaction_choice_belongs_to_one_run()
    {
        var pipeline = Pipeline();

        // SQLite opens a transaction by default, so an isolation level is only refused with WithoutTransaction.
        await Assert.ThrowsAsync<InvalidOperationException>(() => pipeline
            .WithoutTransaction()
            .Context(c => c.Level = IsolationLevel.Serializable)
            .Register(new MarkCommand("refused"))
            .RunAsync(CancellationToken.None));

        await pipeline
            .Context(c => c.Level = IsolationLevel.Serializable)
            .Register(new MarkCommand("next"))
            .RunAsync(CancellationToken.None);

        Assert.Equal(["next"], Markers());
    }

    [Fact]
    public void PendingCommands_lists_registrations_in_order()
    {
        var first = new MarkCommand("1");
        var second = new MarkCommand("2");

        var pipeline = Pipeline().Register(first).Register(second);

        Assert.Equal([first, second], pipeline.PendingCommands);
    }

    [Fact]
    public async Task A_fresh_resolution_starts_with_empty_state()
    {
        var services = new ServiceCollection();
        services.AddDapperPipeline(new SqliteDialect(ConnectionString));
        services.AddTransient<IStampCommand, StampCommand>();
        var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IDapperPipeline>()
            .SetState(new DraftSession { TenantId = 42 })
            .Bind("Marker", "first");

        var second = provider.GetRequiredService<IDapperPipeline>().ResolveAndRegister<IStampCommand>();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => second.RunAsync(CancellationToken.None));
        Assert.Contains(nameof(DraftSession), ex.Message);
    }
}
