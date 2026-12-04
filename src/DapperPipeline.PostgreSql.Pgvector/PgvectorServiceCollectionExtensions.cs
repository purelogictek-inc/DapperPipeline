using Dapper;
using DapperPipeline.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pgvector.Dapper;

namespace DapperPipeline.Dialects.PostgreSql;

/// <summary>Registers DapperPipeline on PostgreSQL with pgvector enabled.</summary>
public static class PgvectorServiceCollectionExtensions
{
    /// <summary>
    /// Registers DapperPipeline on PostgreSQL with pgvector enabled: an <see cref="NpgsqlDataSource"/>
    /// with <c>UseVector()</c>, owned and disposed by the container, and the Dapper type handler for
    /// <c>Vector</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">The PostgreSQL connection string.</param>
    /// <param name="configure">Further data source configuration, such as other type plugins.</param>
    /// <remarks>
    /// The data source is registered as <see cref="NpgsqlDataSource"/>, so the rest of the app can
    /// share it. If you already build your own, use <see cref="UsePgvectorTypeHandlers"/> and pass the
    /// data source to <c>new PostgreSqlDialect(dataSource)</c> instead.
    /// </remarks>
    public static IServiceCollection AddDapperPipelineWithPgvector(
        this IServiceCollection services,
        string connectionString,
        Action<NpgsqlDataSourceBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        UsePgvectorTypeHandlers();

        services.AddSingleton(_ =>
        {
            var builder = new NpgsqlDataSourceBuilder(connectionString);
            builder.UseVector();
            configure?.Invoke(builder);
            return builder.Build();
        });

        return services.AddDapperPipeline(sp => new PostgreSqlDialect(sp.GetRequiredService<NpgsqlDataSource>()));
    }

    /// <summary>
    /// Registers the Dapper type handler for pgvector's <c>Vector</c>, which <c>vector.SqlParam()</c>
    /// and <c>Sql.Value(vector)</c> need. Safe to call more than once.
    /// </summary>
    public static void UsePgvectorTypeHandlers() => SqlMapper.AddTypeHandler(new VectorTypeHandler());
}
