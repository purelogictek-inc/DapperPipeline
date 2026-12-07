using System.Runtime.InteropServices;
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
        encoding is null ? WholeArrayOrCopy(vector.Values) : encoding.One(vector.Values);

    /// <summary>The array behind <paramref name="values"/> when it is exactly that array; a copy otherwise.</summary>
    internal static float[] WholeArrayOrCopy(ReadOnlyMemory<float> values) =>
        MemoryMarshal.TryGetArray(values, out var segment) && segment.Array is { } array
            && segment.Offset == 0 && segment.Count == array.Length
            ? array
            : values.ToArray();

    public string Reference(string parameterName) => $"{parameterName}::vector";
}
