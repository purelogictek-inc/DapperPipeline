using Dapper;
using DapperPipeline.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pgvector;

namespace DapperPipeline.Dialects.PostgreSql;

/// <summary>Registers DapperPipeline on PostgreSQL with pgvector enabled.</summary>
public static class PgvectorServiceCollectionExtensions
{
    /// <summary>
    /// Registers DapperPipeline on PostgreSQL with pgvector enabled: an <see cref="NpgsqlDataSource"/>
    /// with <c>UseVector()</c>, owned and disposed by the container; the dialect set to send
    /// <c>AsVector()</c> values as pgvector's binary type; and the Dapper type handlers (see
    /// <see cref="UsePgvectorTypeHandlers"/>).
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">The PostgreSQL connection string.</param>
    /// <param name="configure">Further data source configuration, such as other type plugins.</param>
    /// <param name="lifetime">The pipeline's lifetime, as for <c>AddDapperPipeline(dialect, lifetime)</c>.</param>
    /// <remarks>
    /// The data source is registered as <see cref="NpgsqlDataSource"/>, so the rest of the app can
    /// share it.
    /// </remarks>
    public static IServiceCollection AddDapperPipelineWithPgvector(
        this IServiceCollection services,
        string connectionString,
        Action<NpgsqlDataSourceBuilder>? configure = null,
        ServiceLifetime lifetime = ServiceLifetime.Transient)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        UsePgvectorTypeHandlers();
        services.AddSingleton(_ => BuildDataSource(connectionString, configure));

        return services.AddDapperPipeline(
            sp => new PostgreSqlDialect(sp.GetRequiredService<NpgsqlDataSource>()) { Pgvector = Encoding }, lifetime);
    }

    /// <summary>
    /// Registers a pipeline with pgvector enabled for the database named by
    /// <typeparamref name="TDatabase"/>, resolved as <c>IDapperPipeline&lt;TDatabase&gt;</c>. Call once
    /// per database or role.
    /// </summary>
    /// <remarks>
    /// The data source is registered as a keyed <see cref="NpgsqlDataSource"/>, keyed by
    /// <c>typeof(TDatabase)</c>, and the container disposes it.
    /// </remarks>
    public static IServiceCollection AddDapperPipelineWithPgvector<TDatabase>(
        this IServiceCollection services,
        string connectionString,
        Action<NpgsqlDataSourceBuilder>? configure = null,
        ServiceLifetime lifetime = ServiceLifetime.Transient)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        UsePgvectorTypeHandlers();
        services.AddKeyedSingleton(typeof(TDatabase), (_, _) => BuildDataSource(connectionString, configure));

        return services.AddDapperPipeline<TDatabase>(
            sp => new PostgreSqlDialect(sp.GetRequiredKeyedService<NpgsqlDataSource>(typeof(TDatabase))) { Pgvector = Encoding },
            lifetime);
    }

    private static NpgsqlDataSource BuildDataSource(string connectionString, Action<NpgsqlDataSourceBuilder>? configure)
    {
        var builder = new NpgsqlDataSourceBuilder(connectionString);
        builder.UseVector();
        configure?.Invoke(builder);
        return builder.Build();
    }

    // The data source and the dialect are set up in the same call, so the dialect only sends
    // pgvector's binary type to a data source that has UseVector().
    private static readonly PgvectorEncoding Encoding = new(
        v => new Vector(v),
        list =>
        {
            var vectors = new Vector[list.Count];
            for (var i = 0; i < list.Count; i++) vectors[i] = new Vector(list[i]);
            return vectors;
        });

    /// <summary>
    /// Registers the Dapper type handlers for pgvector's <c>Vector</c>, <c>HalfVector</c> and
    /// <c>SparseVector</c>, and for reading a vector column into a <c>float[]</c> or
    /// <c>ReadOnlyMemory&lt;float&gt;</c> property. The setup calls do this; call it yourself only
    /// with a data source you build, and before the first query, because Dapper caches how it reads
    /// each query. Safe to call more than once.
    /// </summary>
    /// <remarks>
    /// Dapper's handlers apply to the whole process. A <c>real[]</c> column read into a <c>float[]</c>
    /// and a <c>float[]</c> parameter behave as they do without them.
    /// </remarks>
    public static void UsePgvectorTypeHandlers()
    {
        SqlMapper.AddTypeHandler(new VectorHandler());
        SqlMapper.AddTypeHandler(new HalfVectorHandler());
        SqlMapper.AddTypeHandler(new SparseVectorHandler());
        SqlMapper.AddTypeHandler(new FloatArrayHandler());
        SqlMapper.AddTypeHandler(new FloatMemoryHandler());
    }
}
