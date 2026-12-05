using System.Reflection;
using DapperPipeline.Abstractions;
using DapperPipeline.Pipeline;
using DapperPipeline.Processing;
using DapperPipeline.QueryBuilding;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DapperPipeline.DependencyInjection;

/// <summary>
/// Extension methods for registering DapperPipeline services.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the DapperPipeline core services with the provided <paramref name="dialect"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="dialect">The database dialect (connection, scanner, retry, error code extraction).</param>
    /// <remarks>
    /// After calling this method, register your <see cref="IQueryCommand"/> implementations and
    /// optionally an <c>IErrorMapper</c> to map <see cref="System.Data.Common.DbException"/>
    /// instances to domain exceptions.
    /// </remarks>
    public static IServiceCollection AddDapperPipeline(
        this IServiceCollection services,
        IDatabaseDialect dialect) =>
        services.AddDapperPipeline(dialect, ServiceLifetime.Transient);

    /// <summary>
    /// Registers the DapperPipeline core services with the provided <paramref name="dialect"/>, and
    /// <see cref="IDapperPipeline"/> with the given <paramref name="lifetime"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="dialect">The database dialect.</param>
    /// <param name="lifetime">
    /// Transient (the default) gives every resolution its own pipeline. Scoped shares one per DI scope,
    /// so every handler in a request adds to the same run. Singleton is refused: a pipeline holds one
    /// run's commands at a time.
    /// </param>
    public static IServiceCollection AddDapperPipeline(
        this IServiceCollection services,
        IDatabaseDialect dialect,
        ServiceLifetime lifetime)
    {
        ArgumentNullException.ThrowIfNull(dialect);
        services.AddSingleton(dialect);
        RegisterCore(services, lifetime);
        return services;
    }

    /// <summary>
    /// Registers the DapperPipeline core services with a dialect built from the container — for a
    /// dialect that needs a registered service, such as an <c>NpgsqlDataSource</c>.
    /// </summary>
    public static IServiceCollection AddDapperPipeline(
        this IServiceCollection services,
        Func<IServiceProvider, IDatabaseDialect> dialectFactory) =>
        services.AddDapperPipeline(dialectFactory, ServiceLifetime.Transient);

    /// <summary>
    /// Registers the DapperPipeline core services with a dialect built from the container, and
    /// <see cref="IDapperPipeline"/> with the given <paramref name="lifetime"/>.
    /// </summary>
    public static IServiceCollection AddDapperPipeline(
        this IServiceCollection services,
        Func<IServiceProvider, IDatabaseDialect> dialectFactory,
        ServiceLifetime lifetime)
    {
        ArgumentNullException.ThrowIfNull(dialectFactory);
        services.AddSingleton(dialectFactory);
        RegisterCore(services, lifetime);
        return services;
    }

    /// <summary>
    /// Registers a pipeline for the database named by <typeparamref name="TDatabase"/>, resolved as
    /// <see cref="IDapperPipeline{TDatabase}"/> or created with <see cref="IDapperPipelineFactory"/>.
    /// Call once per database; commands are shared by all of them.
    /// </summary>
    /// <typeparam name="TDatabase">A marker type the application declares, typically an empty class.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="dialect">The dialect for this database.</param>
    /// <param name="lifetime">As for <c>AddDapperPipeline(dialect, lifetime)</c>.</param>
    public static IServiceCollection AddDapperPipeline<TDatabase>(
        this IServiceCollection services,
        IDatabaseDialect dialect,
        ServiceLifetime lifetime = ServiceLifetime.Transient)
    {
        ArgumentNullException.ThrowIfNull(dialect);
        return services.AddDapperPipeline<TDatabase>(_ => dialect, lifetime);
    }

    /// <summary>
    /// Registers a pipeline for the database named by <typeparamref name="TDatabase"/>, with a dialect
    /// built from the container, such as one over a registered <c>NpgsqlDataSource</c>.
    /// </summary>
    public static IServiceCollection AddDapperPipeline<TDatabase>(
        this IServiceCollection services,
        Func<IServiceProvider, IDatabaseDialect> dialectFactory,
        ServiceLifetime lifetime = ServiceLifetime.Transient)
    {
        ArgumentNullException.ThrowIfNull(dialectFactory);
        RefuseSingleton(lifetime);
        if (services.Any(s => s.ServiceType == typeof(PipelineDialect<TDatabase>)))
            throw new InvalidOperationException(
                $"A pipeline for {typeof(TDatabase).Name} is already registered. Register each database once.");

        services.AddSingleton(sp => new PipelineDialect<TDatabase>(dialectFactory(sp)));
        services.Add(new ServiceDescriptor(
            typeof(IDapperPipeline<TDatabase>),
            sp => sp.GetRequiredService<IDapperPipelineFactory>().Create<TDatabase>(),
            lifetime));
        RegisterShared(services);
        return services;
    }

    /// <summary>
    /// Registers the DapperPipeline core services, resolving the dialect from the container.
    /// </summary>
    public static IServiceCollection AddDapperPipeline<TDialect>(this IServiceCollection services)
        where TDialect : class, IDatabaseDialect
    {
        services.AddSingleton<IDatabaseDialect, TDialect>();
        RegisterCore(services);
        return services;
    }

    /// <summary>
    /// Scans <paramref name="assemblies"/> and registers all concrete <see cref="IQueryCommand"/>
    /// implementations as transient services, keyed by their specific command interfaces.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each concrete command type is registered against every interface it implements that
    /// extends <see cref="IQueryCommand"/>, excluding <see cref="IQueryCommand"/> itself and
    /// <c>IQueryCommand&lt;T&gt;</c> (too broad to be useful as a DI key).
    /// </para>
    /// <para>
    /// For Autofac users, use <c>RegisterAssemblyTypes</c> with
    /// <c>.Where(t => typeof(IQueryCommand).IsAssignableFrom(t)).AsImplementedInterfaces()</c>
    /// instead of this method.
    /// </para>
    /// </remarks>
    public static IServiceCollection AddDapperPipelineCommands(
        this IServiceCollection services,
        params Assembly[] assemblies)
    {
        var commandType = typeof(IQueryCommand);
        var genericCommandType = typeof(IQueryCommand<>);

        foreach (var assembly in assemblies)
        {
            foreach (var type in assembly.GetTypes())
            {
                if (!type.IsClass || type.IsAbstract) continue;
                if (!commandType.IsAssignableFrom(type)) continue;

                // Register as each consumer-defined command interface (e.g. IGetOrderCommand),
                // skipping the base IQueryCommand and IQueryCommand<T> — too broad to be useful keys.
                var registered = false;
                foreach (var iface in type.GetInterfaces())
                {
                    if (iface == commandType) continue;
                    if (iface.IsGenericType && iface.GetGenericTypeDefinition() == genericCommandType) continue;
                    if (!commandType.IsAssignableFrom(iface)) continue;

                    services.AddTransient(iface, type);
                    registered = true;
                }

                // If no specific interface was found, register as self so the pipeline can resolve it.
                if (!registered)
                    services.AddTransient(type);
            }
        }

        return services;
    }

    private static void RefuseSingleton(ServiceLifetime lifetime)
    {
        if (lifetime == ServiceLifetime.Singleton)
            throw new ArgumentException(
                "A pipeline holds one run's commands at a time, so a singleton would share them across " +
                "every caller. Use Transient, or Scoped to share one per DI scope.", nameof(lifetime));
    }

    private static void RegisterCore(IServiceCollection services, ServiceLifetime lifetime = ServiceLifetime.Transient)
    {
        RefuseSingleton(lifetime);

        // QueryBuilder needs the dialect's scanner. Derive it from the registered dialect —
        // a scanner that disagrees with its dialect is never what a consumer wants.
        services.TryAddSingleton<IParameterScanner>(sp =>
            sp.GetRequiredService<IDatabaseDialect>().Scanner);

        // Same for the rowset renderer — it is how the dialect turns RowSet(...) into its own
        // table expression (unnest / OPENJSON / portable UNION ALL).
        services.TryAddSingleton<IRowSetRenderer>(sp =>
            sp.GetRequiredService<IDatabaseDialect>().RowSetRenderer);

        // ToDebug() output is engine-specific too: SQL Server wants a DECLARE/SET preamble, while
        // psql and the sqlite3 shell want the values inlined.
        services.TryAddSingleton<ISqlDebugRenderer>(sp =>
            sp.GetRequiredService<IDatabaseDialect>().DebugRenderer);

        services.AddTransient<IQueryBuilderInternal>(sp => new QueryBuilder(
            sp.GetRequiredService<IParameterScanner>(),
            sp.GetRequiredService<IRowSetRenderer>(),
            sp.GetRequiredService<ISqlDebugRenderer>(),
            sp.GetRequiredService<IDatabaseDialect>().VectorBinder));
        services.AddTransient<IQueryBuilder>(sp => sp.GetRequiredService<IQueryBuilderInternal>());
        services.Add(new ServiceDescriptor(typeof(IDapperPipeline), typeof(Pipeline.DapperPipeline), lifetime));
        RegisterShared(services);
    }

    /// <summary>What every pipeline needs, whichever database it is for.</summary>
    private static void RegisterShared(IServiceCollection services)
    {
        // The pipeline logs, but logging must not be *mandatory*: a web host registers ILogger<T>,
        // while a console runner or a test fixture does not — and the failure is another opaque DI
        // resolution error.
        //
        // Registering the CLOSED generic is deliberate: it takes precedence over AddLogging's open
        // ILogger<>, so this factory always runs, and it hands back a real logger whenever the
        // consumer has an ILoggerFactory. TryAdd-ing a NullLogger instead would be a trap — it would
        // win over an AddLogging() call made *after* this one and silently kill their logging.
        services.TryAddSingleton<ILogger<Pipeline.DapperPipeline>>(sp =>
            sp.GetService<ILoggerFactory>()?.CreateLogger<Pipeline.DapperPipeline>()
            ?? NullLogger<Pipeline.DapperPipeline>.Instance);

        services.TryAddTransient<IDapperResultProcessor, DapperResultProcessor>();

        // Transient, so it is resolved from the caller's scope and its pipelines resolve commands there.
        services.TryAddTransient<IDapperPipelineFactory, DapperPipelineFactory>();
    }
}