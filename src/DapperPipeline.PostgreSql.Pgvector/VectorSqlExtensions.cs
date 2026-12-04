using DapperPipeline.Interpolation;
using Pgvector;

// In DapperPipeline.Abstractions, like x.SqlParam() for strings, so it shows in IntelliSense with no
// extra using.
namespace DapperPipeline.Abstractions;

/// <summary>Binding pgvector values in an interpolation hole.</summary>
public static class VectorSqlExtensions
{
    /// <summary>
    /// Binds a vector as a SQL <em>parameter</em>, named from the variable:
    /// <c>{queryVector.SqlParam()}</c> becomes <c>@p001_QueryVector</c>.
    /// </summary>
    public static SqlValue<Vector> SqlParam(this Vector value) => new(value);
}
