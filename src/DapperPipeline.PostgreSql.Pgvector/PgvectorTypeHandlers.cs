using System.Data;
using Dapper;
using Pgvector;

namespace DapperPipeline.Dialects.PostgreSql;

// Dapper refuses a parameter or column type it has no handler for. With UseVector() on the data
// source, Npgsql reads a vector column as pgvector's Vector; these turn it into the type the
// property declares.

internal sealed class VectorHandler : SqlMapper.TypeHandler<Vector>
{
    public override void SetValue(IDbDataParameter parameter, Vector? value) => parameter.Value = (object?)value ?? DBNull.Value;
    public override Vector? Parse(object value) => (Vector)value;
}

internal sealed class HalfVectorHandler : SqlMapper.TypeHandler<HalfVector>
{
    public override void SetValue(IDbDataParameter parameter, HalfVector? value) => parameter.Value = (object?)value ?? DBNull.Value;
    public override HalfVector? Parse(object value) => (HalfVector)value;
}

internal sealed class SparseVectorHandler : SqlMapper.TypeHandler<SparseVector>
{
    public override void SetValue(IDbDataParameter parameter, SparseVector? value) => parameter.Value = (object?)value ?? DBNull.Value;
    public override SparseVector? Parse(object value) => (SparseVector)value;
}

/// <summary>A vector column read into a <c>float[]</c>; a <c>real[]</c> column passes through unchanged.</summary>
internal sealed class FloatArrayHandler : SqlMapper.TypeHandler<float[]>
{
    public override void SetValue(IDbDataParameter parameter, float[]? value) => parameter.Value = (object?)value ?? DBNull.Value;

    public override float[]? Parse(object value) => value switch
    {
        Vector v => PostgreSqlVectorBinder.WholeArrayOrCopy(v.Memory),
        float[] f => f,
        _ => throw new InvalidCastException($"Cannot read a {value.GetType().Name} column as float[]."),
    };
}

/// <summary>A vector column read into a <c>ReadOnlyMemory&lt;float&gt;</c>, and that type bound as a parameter.</summary>
internal sealed class FloatMemoryHandler : SqlMapper.TypeHandler<ReadOnlyMemory<float>>
{
    public override void SetValue(IDbDataParameter parameter, ReadOnlyMemory<float> value) => parameter.Value = PostgreSqlVectorBinder.WholeArrayOrCopy(value);

    public override ReadOnlyMemory<float> Parse(object value) => value switch
    {
        Vector v => v.Memory,
        float[] f => f,
        _ => throw new InvalidCastException($"Cannot read a {value.GetType().Name} column as ReadOnlyMemory<float>."),
    };
}
