# PureLogicTek.DapperPipeline.PostgreSql.Pgvector

[pgvector](https://github.com/pgvector/pgvector) support for the
[DapperPipeline PostgreSQL dialect](https://www.nuget.org/packages/PureLogicTek.DapperPipeline.PostgreSql).

```
dotnet add package PureLogicTek.DapperPipeline.PostgreSql.Pgvector
```

```csharp
services.AddDapperPipelineWithPgvector(connectionString);
```

That registers an `NpgsqlDataSource` with `UseVector()` (owned by the container), switches the dialect
to send vectors as pgvector's binary type, and registers Dapper type handlers. Mark a `float[]` or
`ReadOnlyMemory<float>` with `AsVector()`, in a hole or a rowset column:

```csharp
builder.Append($"""
    SELECT id, body
    FROM   chunk
    WHERE  tenant_id = {tenantId}
    ORDER  BY embedding <=> {queryVector.AsVector()}
    LIMIT  {limit}
    """);

var rows = builder.RowSet("c", chunks, map => {
    map.Column("body",      x => x.Body);
    map.Column("embedding", x => x.Embedding.AsVector());   // float[] or ReadOnlyMemory<float>
});
builder.Append($"INSERT INTO chunk (body, embedding) SELECT c.body, c.embedding FROM {rows}");
```

A vector column reads straight into a `float[]`, `ReadOnlyMemory<float>` or pgvector `Vector`
property. `Vector`, `HalfVector` and `SparseVector` bind with `Sql.Value(x)`.

For more than one database or role, register each under a marker type and ask for
`IDapperPipeline<AppDb>`:

```csharp
services.AddDapperPipelineWithPgvector<AppDb>(appConnectionString);
services.AddDapperPipelineWithPgvector<WorkerDb>(workerConnectionString);
```

`AsVector()` also works on PostgreSQL without this package, more slowly for bulk inserts, and reading a
vector column then needs `embedding::real[]`. See the
[main DapperPipeline README](https://github.com/purelogictek-inc/DapperPipeline) for full usage.
