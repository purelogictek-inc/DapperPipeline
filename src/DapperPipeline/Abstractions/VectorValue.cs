namespace DapperPipeline.Abstractions;

/// <summary>
/// A list of floats to send as a vector, made with <c>AsVector()</c>. The dialect decides how it
/// travels: on PostgreSQL, as a <c>vector</c>.
/// </summary>
/// <param name="Values">The vector's components.</param>
public readonly record struct VectorValue(ReadOnlyMemory<float> Values)
{
    /// <summary>The number of components.</summary>
    public int Dimensions => Values.Length;
}

/// <summary>Marks a list of floats as a vector, for an interpolation hole or a rowset column.</summary>
/// <remarks>
/// A bare <c>float[]</c> in a hole stays a compile error: it could be a vector or an ordinary array,
/// so the call says which. <c>Sql.Value(floats)</c> sends an ordinary array.
/// In a hole the values are copied when the SQL is appended, so changing the array afterwards does not
/// change what is sent, and a vector with the same contents as an earlier one reuses its parameter.
/// </remarks>
public static class VectorExtensions
{
    /// <summary>Sends <paramref name="values"/> as a vector.</summary>
    public static VectorValue AsVector(this float[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return new VectorValue(values);
    }

    /// <summary>Sends <paramref name="values"/> as a vector, such as an embedding from an AI SDK.</summary>
    public static VectorValue AsVector(this ReadOnlyMemory<float> values) => new(values);
}

/// <summary>How a dialect sends a <see cref="VectorValue"/>.</summary>
public interface IVectorBinder
{
    /// <summary>The value to bind as the parameter for one vector.</summary>
    object ToParameter(VectorValue vector);

    /// <summary>The SQL that refers to a vector parameter, such as <c>@p001_Q::vector</c>.</summary>
    string Reference(string parameterName);
}
