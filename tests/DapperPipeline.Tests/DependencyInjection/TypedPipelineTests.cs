using DapperPipeline.Abstractions;
using DapperPipeline.Commands;
using DapperPipeline.DependencyInjection;
using DapperPipeline.Dialects.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace DapperPipeline.Tests.DependencyInjection;

/// <summary>Typed pipelines, the factory, and the pipeline's lifetime.</summary>
public sealed class TypedPipelineTests : IDisposable
{
    private sealed class AppDb;
    private sealed class WorkerDb;
    private sealed class UnregisteredDb;

    private readonly string _appPath = Path.Combine(Path.GetTempPath(), $"dp_app_{Guid.NewGuid():N}.db");
    private readonly string _workerPath = Path.Combine(Path.GetTempPath(), $"dp_worker_{Guid.NewGuid():N}.db");

    public TypedPipelineTests()
    {
        foreach (var path in new[] { _appPath, _workerPath })
        {
            using var conn = new SqliteConnection($"Data Source={path}");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE note (body TEXT NOT NULL);";
            cmd.ExecuteNonQuery();
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var path in new[] { _appPath, _workerPath })
            if (File.Exists(path)) File.Delete(path);
    }

    private sealed class NoteCommand : BaseQueryCommand
    {
        public string Body { get; set; } = "";
        public override void Build(IQueryBuilder builder, IPipelineState state) =>
            builder.Append($"INSERT INTO note (body) VALUES ({Body.SqlParam()})");
    }

    private ServiceProvider Provider(ServiceLifetime lifetime = ServiceLifetime.Transient)
    {
        var services = new ServiceCollection();
        services.AddDapperPipeline<AppDb>(new SqliteDialect($"Data Source={_appPath}"), lifetime);
        services.AddDapperPipeline<WorkerDb>(sp => new SqliteDialect($"Data Source={_workerPath}"), lifetime);
        services.AddTransient<NoteCommand>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    private static List<string> Notes(string path)
    {
        using var conn = new SqliteConnection($"Data Source={path}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT body FROM note ORDER BY rowid";
        using var reader = cmd.ExecuteReader();
        var notes = new List<string>();
        while (reader.Read()) notes.Add(reader.GetString(0));
        return notes;
    }

    [Fact]
    public async Task Each_typed_pipeline_runs_against_its_own_database()
    {
        await using var sp = Provider();

        await sp.GetRequiredService<IDapperPipeline<AppDb>>()
            .ResolveAndRegister<NoteCommand>(c => c.Body = "app")
            .RunAsync(CancellationToken.None);
        await sp.GetRequiredService<IDapperPipeline<WorkerDb>>()
            .ResolveAndRegister<NoteCommand>(c => c.Body = "worker")
            .RunAsync(CancellationToken.None);

        Assert.Equal(["app"], Notes(_appPath));
        Assert.Equal(["worker"], Notes(_workerPath));
    }

    [Fact]
    public async Task The_factory_creates_a_fresh_typed_pipeline_on_every_call()
    {
        await using var sp = Provider(ServiceLifetime.Scoped);
        using var scope = sp.CreateScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDapperPipelineFactory>();

        var first = factory.Create<AppDb>();
        var second = factory.Create<AppDb>();

        Assert.NotSame(first, second);
        await first.ResolveAndRegister<NoteCommand>(c => c.Body = "from factory").RunAsync(CancellationToken.None);
        Assert.Equal(["from factory"], Notes(_appPath));
    }

    [Fact]
    public async Task Scoped_shares_one_pipeline_per_scope()
    {
        await using var sp = Provider(ServiceLifetime.Scoped);

        using var scope1 = sp.CreateScope();
        using var scope2 = sp.CreateScope();

        Assert.Same(
            scope1.ServiceProvider.GetRequiredService<IDapperPipeline<AppDb>>(),
            scope1.ServiceProvider.GetRequiredService<IDapperPipeline<AppDb>>());
        Assert.NotSame(
            scope1.ServiceProvider.GetRequiredService<IDapperPipeline<AppDb>>(),
            scope2.ServiceProvider.GetRequiredService<IDapperPipeline<AppDb>>());
    }

    [Fact]
    public async Task Transient_gives_every_resolution_its_own_pipeline()
    {
        await using var sp = Provider();
        Assert.NotSame(
            sp.GetRequiredService<IDapperPipeline<AppDb>>(),
            sp.GetRequiredService<IDapperPipeline<AppDb>>());
    }

    [Fact]
    public async Task The_default_pipeline_takes_a_lifetime_too()
    {
        var services = new ServiceCollection();
        services.AddDapperPipeline(new SqliteDialect($"Data Source={_appPath}"), ServiceLifetime.Scoped);
        services.AddTransient<NoteCommand>();
        await using var sp = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        using var scope = sp.CreateScope();
        var shared = scope.ServiceProvider.GetRequiredService<IDapperPipeline>();
        Assert.Same(shared, scope.ServiceProvider.GetRequiredService<IDapperPipeline>());

        var fresh = scope.ServiceProvider.GetRequiredService<IDapperPipelineFactory>().Create();
        Assert.NotSame(shared, fresh);
        await fresh.ResolveAndRegister<NoteCommand>(c => c.Body = "default").RunAsync(CancellationToken.None);
        Assert.Equal(["default"], Notes(_appPath));
    }

    [Fact]
    public void Singleton_is_refused()
    {
        var services = new ServiceCollection();
        Assert.Throws<ArgumentException>(() =>
            services.AddDapperPipeline<AppDb>(new SqliteDialect($"Data Source={_appPath}"), ServiceLifetime.Singleton));
        Assert.Throws<ArgumentException>(() =>
            services.AddDapperPipeline(new SqliteDialect($"Data Source={_appPath}"), ServiceLifetime.Singleton));
    }

    [Fact]
    public void Registering_a_database_twice_is_refused()
    {
        var services = new ServiceCollection();
        services.AddDapperPipeline<AppDb>(new SqliteDialect($"Data Source={_appPath}"));

        var ex = Assert.Throws<InvalidOperationException>(() =>
            services.AddDapperPipeline<AppDb>(new SqliteDialect($"Data Source={_workerPath}")));
        Assert.Contains(nameof(AppDb), ex.Message);
    }

    [Fact]
    public async Task An_unregistered_database_names_the_fix()
    {
        await using var sp = Provider();
        var factory = sp.GetRequiredService<IDapperPipelineFactory>();

        var typed = Assert.Throws<InvalidOperationException>(() => factory.Create<UnregisteredDb>());
        Assert.Contains($"AddDapperPipeline<{nameof(UnregisteredDb)}>", typed.Message);

        var untyped = Assert.Throws<InvalidOperationException>(() => factory.Create());
        Assert.Contains("No default pipeline", untyped.Message);
    }
}
