using DapperPipeline.Abstractions;

namespace DapperPipeline.Dialects.PostgreSql;

/// <summary>
/// How pgvector's own types are made, supplied by the Pgvector package so this one needs no pgvector
/// reference. Set only together with <c>UseVector()</c> on the data source.
/// </summary>
internal sealed record PgvectorEncoding(
    Func<ReadOnlyMemory<float>, object> One,
    Func<IReadOnlyList<ReadOnlyMemory<float>>, Array> Many);

/// <summary>
/// Sends a vector as a binary <c>real[]</c> cast to <c>vector</c>, which needs no Npgsql plugin; or,
/// with pgvector's encoding, as pgvector's own binary type. The cast is then a no-op, and keeps
/// <c>{x.AsVector()}::halfvec</c> and pasted debug output working either way.
/// </summary>
internal sealed class PostgreSqlVectorBinder(PgvectorEncoding? encoding) : IVectorBinder
{
    public object ToParameter(VectorValue vector) =>
        encoding is null ? vector.Values.ToArray() : encoding.One(vector.Values);

    public string Reference(string parameterName) => $"{parameterName}::vector";
}
