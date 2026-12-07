using System.Text;
using DapperPipeline.Abstractions;

namespace DapperPipeline.Dialects.PostgreSql;

/// <summary>
/// Renders a rowset as <c>unnest(@a, @b) AS alias(col_a, col_b)</c> — one parameter per column.
/// </summary>
/// <remarks>
/// <para>
/// Npgsql binds CLR arrays (<c>int[]</c>, <c>string[]</c>, <c>Guid[]</c>, …) natively, so each
/// column travels as a single array parameter and <c>unnest</c> expands them into rows in lockstep.
/// </para>
/// <para>
/// <strong>The row count never touches the parameter budget</strong> — a 50,000-row import binds the
/// same two parameters as a two-row one. That is what makes this safe against PostgreSQL's
/// 65535-parameter cap.
/// </para>
/// <para>
/// A vector column (<c>AsVector()</c>) travels as one binary <c>real[]</c> of every row's
/// components, sliced back into rows in SQL, unless pgvector's encoding is set; then it is an array
/// of pgvector's own type in the <c>unnest</c>.
/// </para>
/// </remarks>
internal sealed class PostgreSqlRowSetRenderer(PgvectorEncoding? encoding = null) : IRowSetRenderer
{
    public static readonly PostgreSqlRowSetRenderer Instance = new();

    /// <inheritdoc />
    public string Render(ISqlRowSet rowSet, IRowSetBindContext bind)
    {
        ArgumentNullException.ThrowIfNull(rowSet);
        ArgumentNullException.ThrowIfNull(bind);

        var columns = rowSet.Columns;
        if (columns.Count == 0)
            throw new InvalidOperationException($"Rowset '{rowSet.Alias}' declares no columns.");

        if (encoding is null && columns.Any(IsVector))
            return RenderWithSlicedVectors(rowSet, bind);

        // unnest() of empty arrays yields zero rows, which is exactly the degenerate case we want —
        // the surrounding SELECT still parses and simply matches nothing. No special-casing needed.
        var sb = new StringBuilder("unnest(");

        for (var i = 0; i < columns.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            var array = IsVector(columns[i]) ? encoding!.Many(VectorsOf(columns[i])) : ToTypedArray(columns[i]);
            sb.Append(bind.Bind(array, $"{rowSet.Alias}_{columns[i].Name}"));
        }

        sb.Append(") AS ").Append(rowSet.Alias).Append('(');
        for (var i = 0; i < columns.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append(columns[i].Name);
        }
        sb.Append(')');

        return sb.ToString();
    }

    /// <summary>
    /// <c>(SELECT u.a, (@flat)[(u.ord - 1) * 3 + 1 : u.ord * 3]::vector AS embedding
    /// FROM unnest(@a) WITH ORDINALITY AS u(a, ord)) AS c</c>: every row's vector in one binary
    /// array, cut back into rows by position. No Npgsql plugin is needed.
    /// </summary>
    private static string RenderWithSlicedVectors(ISqlRowSet rowSet, IRowSetBindContext bind)
    {
        var alias = rowSet.Alias;
        var u = $"{alias}_u";
        var ord = $"{alias}_ord";
        var columns = rowSet.Columns;
        var rows = columns[0].Values.Count;
        var plain = columns.Where(c => !IsVector(c)).ToList();

        var select = new List<string>(columns.Count);
        foreach (var column in columns)
        {
            if (!IsVector(column))
            {
                select.Add($"{u}.{column.Name}");
                continue;
            }

            var (flat, dimensions) = Flatten(column);
            var name = bind.Bind(flat, $"{alias}_{column.Name}");
            select.Add($"({name})[({u}.{ord}::int - 1) * {dimensions} + 1 : {u}.{ord}::int * {dimensions}]::vector AS {column.Name}");
        }

        string source;
        if (plain.Count == 0)
        {
            source = $"generate_series(1, {rows}) AS {u}({ord})";
        }
        else
        {
            var arrays = plain.Select(c => bind.Bind(ToTypedArray(c), $"{alias}_{c.Name}"));
            source = $"unnest({string.Join(", ", arrays)}) WITH ORDINALITY AS {u}({string.Join(", ", plain.Select(c => c.Name))}, {ord})";
        }

        return $"(SELECT {string.Join(", ", select)} FROM {source}) AS {alias}";
    }

    private static (float[] Flat, int Dimensions) Flatten(RowSetColumn column)
    {
        var vectors = VectorsOf(column);
        var dimensions = vectors.Count == 0 ? 0 : vectors[0].Length;
        var flat = new float[vectors.Count * dimensions];

        for (var i = 0; i < vectors.Count; i++)
        {
            if (vectors[i].Length != dimensions)
                throw new InvalidOperationException(
                    $"Rowset column '{column.Name}' has vectors of different lengths: row 1 has {dimensions} " +
                    $"dimensions and row {i + 1} has {vectors[i].Length}. A vector column needs one length.");
            vectors[i].Span.CopyTo(flat.AsSpan(i * dimensions, dimensions));
        }

        return (flat, dimensions);
    }

    private static bool IsVector(RowSetColumn column) => column.ClrType == typeof(VectorValue);

    private static IReadOnlyList<ReadOnlyMemory<float>> VectorsOf(RowSetColumn column)
    {
        if (column.CellsOf<VectorValue>() is { } cells)
        {
            var vectors = new ReadOnlyMemory<float>[cells.Length];
            for (var i = 0; i < cells.Length; i++) vectors[i] = cells[i].Values;
            return vectors;
        }

        return [.. column.Values.Select(v => ((VectorValue)v!).Values)];
    }

    /// <summary>
    /// Packs a column's values into an array of its actual CLR type (<c>int[]</c>, not
    /// <c>object[]</c>), which is what Npgsql needs to infer the PostgreSQL array type.
    /// </summary>
    private static Array ToTypedArray(RowSetColumn column)
    {
        // An array of arrays is jagged, which Npgsql cannot bind.
        if (column.ClrType.IsArray && column.ClrType != typeof(byte[]))
            throw new InvalidOperationException(
                $"Rowset column '{column.Name}' is {column.ClrType.Name}, and PostgreSQL cannot bind an array of arrays. " +
                "For a vector, map the column with AsVector(); otherwise use a provider type, or a string column cast in the SELECT.");

        // Built by the pipeline as an array of the column's type already: bind it as it is.
        if (column.TypedValues is { } typed && typed.GetType().GetElementType() == column.ClrType)
            return typed;

        var array = Array.CreateInstance(column.ClrType, column.Values.Count);
        for (var i = 0; i < column.Values.Count; i++)
            array.SetValue(column.Values[i], i);
        return array;
    }
}
