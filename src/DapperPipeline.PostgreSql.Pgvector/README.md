# PureLogicTek.DapperPipeline.PostgreSql.Pgvector

[pgvector](https://github.com/pgvector/pgvector) support for the
[DapperPipeline PostgreSQL dialect](https://www.nuget.org/packages/PureLogicTek.DapperPipeline.PostgreSql).

```
dotnet add package PureLogicTek.DapperPipeline.PostgreSql.Pgvector
```

```csharp
services.AddDapperPipelineWithPgvector(connectionString);
```

That registers an `NpgsqlDataSource` with `UseVector()` (owned by the container) and the Dapper type
handler for `Vector`. Then bind a vector with `.SqlParam()`, and use one in a rowset like any column:

```csharp
builder.Append($"""
    SELECT id, body
    FROM   chunk
    WHERE  tenant_id = {tenantId}
    ORDER  BY embedding <=> {queryVector.SqlParam()}
    LIMIT  {limit}
    """);

var rows = builder.RowSet("c", chunks, map => {
    map.Column("body",      x => x.Body);
    map.Column("embedding", x => x.Embedding);   // Pgvector.Vector
});
builder.Append($"INSERT INTO chunk (body, embedding) SELECT c.body, c.embedding FROM {rows}");
```

For more than one database or role, register each under a marker type and ask for
`IDapperPipeline<AppDb>`:

```csharp
services.AddDapperPipelineWithPgvector<AppDb>(appConnectionString);
services.AddDapperPipelineWithPgvector<WorkerDb>(workerConnectionString);
```

Already building your own data source? Call `PgvectorServiceCollectionExtensions.UsePgvectorTypeHandlers()`
once, call `UseVector()` on your builder, and pass the data source to `new PostgreSqlDialect(dataSource)`.

See the [main DapperPipeline README](https://github.com/purelogictek-inc/DapperPipeline) for full usage.
