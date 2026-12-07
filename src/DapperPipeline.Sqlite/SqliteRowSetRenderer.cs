using System.Text;
using System.Text.Json;
using DapperPipeline.Abstractions;
using DapperPipeline.RowSets;

namespace DapperPipeline.Dialects.Sqlite;

/// <summary>
/// Renders a rowset as <c>json_each(@json)</c> — one parameter, any number of rows.
/// </summary>
/// <remarks>
/// <para>
/// SQLite's JSON functions are the equivalent of SQL Server's <c>OPENJSON</c>: the rows travel as a
/// single JSON string parameter and <c>json_each</c> expands them. Row count therefore never touches
/// the parameter budget (SQLite's cap is 32766 variables since 3.32, 999 before that).
/// </para>
/// <para>
/// JSON is built into SQLite as of 3.38 and is compiled into the <c>e_sqlite3</c> builds that
/// Microsoft.Data.Sqlite ships, so this needs nothing installed. For an unusual build without JSON,
/// fall back with <see cref="SqliteRowSetStrategy.Values"/>.
/// </para>
/// </remarks>
internal sealed class SqliteRowSetRenderer(SqliteRowSetStrategy strategy) : IRowSetRenderer
{
    /// <inheritdoc />
    public string Render(ISqlRowSet rowSet, IRowSetBindContext bind)
    {
        ArgumentNullException.ThrowIfNull(rowSet);
        ArgumentNullException.ThrowIfNull(bind);

        if (rowSet.Columns.Count == 0)
            throw new InvalidOperationException($"Rowset '{rowSet.Alias}' declares no columns.");

        return strategy switch
        {
            SqliteRowSetStrategy.JsonEach => RenderJsonEach(rowSet, bind),
            SqliteRowSetStrategy.Values => RenderValues(rowSet, bind),
            _ => throw new InvalidOperationException($"Unknown rowset strategy '{strategy}'."),
        };
    }

    /// <summary>SQLite's default limit on the terms of a compound SELECT, which is what the Values strategy writes.</summary>
    internal const int MaxValuesRows = 500;

    private static string RenderValues(ISqlRowSet rowSet, IRowSetBindContext bind)
    {
        if (rowSet.RowCount > MaxValuesRows)
            throw new InvalidOperationException(
                $"Rowset '{rowSet.Alias}' has {rowSet.RowCount} rows, and the Values strategy writes one SELECT per row: " +
                $"SQLite allows {MaxValuesRows} by default. Use the default JsonEach strategy, which has no row limit, " +
                "or insert in batches.");

        return ValuesRowSetRenderer.Instance.Render(rowSet, bind);
    }

    private static string RenderJsonEach(ISqlRowSet rowSet, IRowSetBindContext bind)
    {
        var param = bind.Bind(RowSetJson.Serialize(rowSet), $"{rowSet.Alias}_json");

        // json_each yields one row per array element, exposing it as `value`; json_extract pulls the
        // columns back out. SQLite is dynamically typed, so a JSON number arrives as INTEGER/REAL and
        // a JSON bool as 1/0 — no casts needed.
        var sb = new StringBuilder("(SELECT ");
        for (var i = 0; i < rowSet.Columns.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            var col = rowSet.Columns[i];
            sb.Append("json_extract(je.value, '$.").Append(col.Name).Append("') AS ").Append(col.Name);
        }
        sb.Append(" FROM json_each(").Append(param).Append(") AS je) AS ").Append(rowSet.Alias);
        return sb.ToString();
    }
}
