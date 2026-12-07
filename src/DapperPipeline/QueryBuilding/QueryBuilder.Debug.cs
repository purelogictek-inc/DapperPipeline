using DapperPipeline.Abstractions;

namespace DapperPipeline.QueryBuilding;

internal sealed partial class QueryBuilder
{
    /// <inheritdoc />
    public string ToDebug() => ToDebug(fullValues: false);

    /// <inheritdoc />
    public string ToDebug(bool fullValues)
    {
        return debugRenderer.Render(Sql, _parameters.AsReadOnly(), fullValues);
    }
}
