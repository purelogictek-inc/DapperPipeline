namespace DapperPipeline.Abstractions;

/// <summary>
/// A pipeline bound to one database, named by a marker type the application declares, for an
/// application that talks to more than one database or as more than one role.
/// </summary>
/// <typeparam name="TDatabase">Any type that names the database, typically an empty class.</typeparam>
/// <remarks>
/// <code>
/// public sealed class AppDb;
/// public sealed class WorkerDb;
///
/// services.AddDapperPipeline&lt;AppDb&gt;(new PostgreSqlDialect(appDataSource));
/// services.AddDapperPipeline&lt;WorkerDb&gt;(new PostgreSqlDialect(workerDataSource));
///
/// public sealed class SearchService(IDapperPipeline&lt;AppDb&gt; pipeline) { … }
/// </code>
/// </remarks>
public interface IDapperPipeline<TDatabase> : IDapperPipeline;

/// <summary>Creates a fresh pipeline on every call, whatever lifetime the pipeline is registered with.</summary>
/// <remarks>
/// For code that needs more than one pipeline at a time, such as a background job running work in
/// parallel. Resolve it from the scope the pipelines should run in.
/// </remarks>
public interface IDapperPipelineFactory
{
    /// <summary>A fresh pipeline for the database registered with <c>AddDapperPipeline(dialect)</c>.</summary>
    IDapperPipeline Create();

    /// <summary>A fresh pipeline for the database registered with <c>AddDapperPipeline&lt;TDatabase&gt;</c>.</summary>
    IDapperPipeline<TDatabase> Create<TDatabase>();
}
