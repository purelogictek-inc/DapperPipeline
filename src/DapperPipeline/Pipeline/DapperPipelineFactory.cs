using DapperPipeline.Abstractions;
using DapperPipeline.ErrorHandling;
using DapperPipeline.QueryBuilding;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DapperPipeline.Pipeline;

/// <summary>The dialect registered for <typeparamref name="TDatabase"/>.</summary>
internal sealed class PipelineDialect<TDatabase>(IDatabaseDialect dialect)
{
    public IDatabaseDialect Dialect { get; } = dialect;
}

internal sealed class DapperPipelineFactory(IServiceProvider services) : IDapperPipelineFactory
{
    public IDapperPipeline Create()
    {
        var dialect = services.GetService<IDatabaseDialect>() ?? throw new InvalidOperationException(
            "No default pipeline is registered. Call services.AddDapperPipeline(dialect), or ask for a " +
            "typed pipeline registered with AddDapperPipeline<TDatabase>.");

        return new DapperPipeline(
            services,
            services.GetRequiredService<IQueryBuilderInternal>(),
            services.GetRequiredService<IDapperResultProcessor>(),
            dialect,
            services.GetServices<IErrorMapper>(),
            services.GetRequiredService<ILogger<DapperPipeline>>());
    }

    public IDapperPipeline<TDatabase> Create<TDatabase>()
    {
        var dialect = services.GetService<PipelineDialect<TDatabase>>()?.Dialect ?? throw new InvalidOperationException(
            $"No pipeline is registered for {typeof(TDatabase).Name}. Call " +
            $"services.AddDapperPipeline<{typeof(TDatabase).Name}>(dialect).");

        return new DapperPipeline<TDatabase>(
            services,
            new QueryBuilder(dialect.Scanner, dialect.RowSetRenderer, dialect.DebugRenderer, dialect.VectorBinder),
            services.GetRequiredService<IDapperResultProcessor>(),
            dialect,
            services.GetServices<IErrorMapper>(),
            services.GetRequiredService<ILogger<DapperPipeline>>());
    }
}
