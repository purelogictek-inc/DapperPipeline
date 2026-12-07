using System.Data;
using System.Text;
using System.Text.RegularExpressions;
using Dapper;
using DapperPipeline.Interpolation;

namespace DapperPipeline.QueryBuilding;
using Abstractions;
using Utilities;

internal sealed partial class QueryBuilder(
    IParameterScanner scanner,
    IRowSetRenderer rowSetRenderer,
    ISqlDebugRenderer debugRenderer,
    IVectorBinder? vectorBinder = null)
    : Pipeline.IQueryBuilderInternal
{
    private int _indents;
    private StringBuilder _fullSql = new();
    private ParameterBag _parameters = new();

    // The next free "__n" for a parameter name bound more than once, and the name already holding a
    // null under it, so a repeat does not search from 2 again.
    private readonly Dictionary<string, int> _nextOrdinal = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _nullOrdinal = new(StringComparer.Ordinal);

    // Per-command state — reset by BeginCommandScope()
    private readonly HashSet<string> _scopedParams = [];
    private readonly ParamNameRegistry _registry = new();

    // Pipeline-wide value index for cross-command bind-time deduplication.
    // Keyed by parameter value (using the value's own Equals); value is the parameter name (with @ prefix).
    private readonly Dictionary<object, string> _valueIndex = new(new ValueEqualityComparer());

    // Vectors already bound in this run, by contents; value is the parameter name.
    private readonly Dictionary<VectorContents, string> _vectorIndex = [];

    // 1-based. The first command's parameters are @p001_*, which is what the docs have always
    // promised and what a human expects to read. It was 0-based, so command #1 emitted @p000_* and
    // every example in the README was quietly describing command #2.
    private int _scopeIndex = 1;

    // -------------------------------------------------------------------------
    // Pipeline lifecycle (called by DapperPipeline, not by commands)
    // -------------------------------------------------------------------------

    void Pipeline.IQueryBuilderInternal.BeginCommandScope(int scopeIndex)
    {
        _scopeIndex = scopeIndex;
        _scopedParams.Clear();
        _registry.Reset();
    }

    void Pipeline.IQueryBuilderInternal.RegisterBinding(string name, object? value) =>
        RegisterBinding(name, value);

    // Keep internal accessor for tests (InternalsVisibleTo)
    internal void BeginCommandScope(int scopeIndex)
    {
        _scopeIndex = scopeIndex;
        _scopedParams.Clear();
        _registry.Reset();
    }

    public void EnsureStatementSeparator(string separator)
    {
        if (_fullSql.Length == 0 || string.IsNullOrEmpty(separator)) return;

        // Last non-whitespace character already written.
        var end = _fullSql.Length - 1;
        while (end >= 0 && char.IsWhiteSpace(_fullSql[end])) end--;
        if (end < 0) return;

        // If the previous command already terminated itself (the pre-fix workaround), don't double
        // the terminator — just guarantee a break so its last token can't fuse with the next one.
        var terminator = separator.Trim();
        if (terminator.Length > 0 && EndsWith(end, terminator))
        {
            _fullSql.Append('\n');
            return;
        }

        _fullSql.Append(separator);
    }

    /// <summary>Does the buffer, ignoring trailing whitespace, end with <paramref name="text"/>?</summary>
    private bool EndsWith(int lastNonWhitespace, string text)
    {
        if (lastNonWhitespace + 1 < text.Length) return false;
        for (var i = 0; i < text.Length; i++)
        {
            if (_fullSql[lastNonWhitespace - text.Length + 1 + i] != text[i]) return false;
        }
        return true;
    }

    internal void RegisterBinding(string name, object? value)
    {
        var fullName = name.StartsWith('@') ? name : $"@{name}";
        _parameters.Set(fullName, value);
        if (value is not null) _valueIndex[value] = fullName;
    }

    // -------------------------------------------------------------------------
    // IQueryBuilder — parameters
    // -------------------------------------------------------------------------

    public IQueryBuilder AppendRaw(string sql)
    {
        if (string.IsNullOrEmpty(sql)) return this;
        return UpdateSql(sql, false, false);
    }

    public IQueryBuilder Replace(string key, object clause)
    {
        _fullSql = _fullSql.Replace($"%%{key.ToUpper()}%%", clause.ToString());
        return this;
    }

    // -------------------------------------------------------------------------
    // Handler-dispatch surface (called by SqlInterpolatedHandler, not by user code)
    // -------------------------------------------------------------------------

    public void AppendScannedLiteral(string literal)
    {
        if (string.IsNullOrEmpty(literal)) return;
        _fullSql.Append(ScanLiteral(literal));
    }

    /// <summary>
    /// Runs a literal through the dialect's parameter scanner and returns it, without appending.
    /// The WHERE builder composes a clause of its own, so it needs the text back.
    /// </summary>
    internal string ScanLiteral(string literal) =>
        string.IsNullOrEmpty(literal) ? literal : scanner.Process(literal, _scopeIndex, _scopedParams);

    public void AppendIdentifier(string identifier)
    {
        if (string.IsNullOrEmpty(identifier)) return;
        _fullSql.Append(identifier);
    }

    public void BindAndEmit(object? value, string callerExpr)
        => _fullSql.Append(BindValue(value, callerExpr));

    public void BindVectorAndEmit(VectorValue vector, string callerExpr)
        => _fullSql.Append(BindVector(vector, callerExpr));

    internal string BindVector(VectorValue vector, string callerExpr)
    {
        var binder = RequireVectorBinder();

        // A vector with the same contents as one already bound reuses its parameter. Otherwise bind
        // a copy, so refilling the caller's array before the run cannot change what is sent.
        if (_vectorIndex.TryGetValue(new VectorContents(vector.Values), out var existing))
            return binder.Reference(existing);

        var snapshot = vector.Values.ToArray();
        var name = BindValue(binder.ToParameter(new VectorValue(snapshot)), callerExpr);
        _vectorIndex[new VectorContents(snapshot)] = name;
        return binder.Reference(name);
    }

    /// <summary>A vector compared by its contents, bit for bit.</summary>
    private readonly struct VectorContents(ReadOnlyMemory<float> values) : IEquatable<VectorContents>
    {
        private readonly ReadOnlyMemory<float> _values = values;
        private readonly int _hash = Hash(values.Span);

        public bool Equals(VectorContents other) =>
            _hash == other._hash && Bytes(_values.Span).SequenceEqual(Bytes(other._values.Span));

        public override bool Equals(object? obj) => obj is VectorContents other && Equals(other);
        public override int GetHashCode() => _hash;

        private static ReadOnlySpan<byte> Bytes(ReadOnlySpan<float> values) =>
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(values);

        private static int Hash(ReadOnlySpan<float> values)
        {
            var hash = new HashCode();
            hash.AddBytes(Bytes(values));
            return hash.ToHashCode();
        }
    }

    private IVectorBinder RequireVectorBinder() => vectorBinder ?? throw new InvalidOperationException(
        "This database's dialect has no vector type, so a value made with AsVector() cannot be sent to it. " +
        "Vectors are supported by PostgreSqlDialect.");

    /// <summary>
    /// Binds a value and returns the parameter name, <em>without</em> writing to the SQL buffer.
    /// </summary>
    /// <remarks>
    /// Callers that build a fragment elsewhere and place it later need the name, not an append —
    /// the WHERE builder composes a clause, and a rowset renderer returns a table expression.
    /// </remarks>
    internal string BindValue(object? value, string callerExpr)
    {
        // Cross-command value dedup — null doesn't dedupe (each null bind gets a fresh name), and
        // neither does a long string, which would be hashed in full to look it up.
        var indexed = value is not null and not string { Length: > MaxIndexedStringLength };
        if (indexed && _valueIndex.TryGetValue(value!, out var existing))
            return existing;

        // Auto-name with tier escalation
        foreach (var sanitized in ParamNameSanitizer.GenerateCandidates(callerExpr))
        {
            var fullName = $"@p{_scopeIndex:D3}_{sanitized}";
            if (_registry.TryClaim(fullName, callerExpr))
            {
                // Same expression, different value — the classic "append a row per loop iteration".
                // Mint the next ordinal instead of throwing; the engine's own parameter cap is the
                // backstop. (Same expression + same value never gets here: the value index above
                // already reused the existing parameter.)
                if (_parameters.TryGet(fullName, out var bound) && !Equals(bound, value))
                    fullName = NextOrdinal(fullName, value, callerExpr);

                _parameters.Set(fullName, value);
                if (indexed) _valueIndex[value!] = fullName;
                return fullName;
            }
            // Collision with different expression — try next tier
        }

        throw new InvalidOperationException(
            $"Cannot generate a unique parameter name for '{callerExpr}'; all candidates collide " +
            $"with already-claimed names in this command's scope. Rename the local variable.");
    }

    /// <summary>
    /// Allocates <c>@p000_Foo__2</c>, <c>__3</c>, … when one caller expression binds several
    /// different values — appending the same interpolated SQL inside a loop, typically.
    /// </summary>
    /// <remarks>
    /// For bulk inserts prefer <c>RowSet</c>: this grows parameters linearly with rows and will
    /// eventually hit the engine's cap (2100 on SQL Server, 65535 on PostgreSQL), whereas a rowset
    /// binds per column.
    /// </remarks>
    private string NextOrdinal(string baseName, object? value, string callerExpr)
    {
        // A null reuses the ordinal that already holds one. Any other value that reaches here is new:
        // one already bound was found by the value index, or by the caller's check of the base name.
        if (value is null && _nullOrdinal.TryGetValue(baseName, out var holdsNull)) return holdsNull;

        // A long string is not in the value index, so look through the ordinals for an equal one.
        var start = value is string { Length: > MaxIndexedStringLength } ? 2 : _nextOrdinal.GetValueOrDefault(baseName, 2);

        for (var n = start; ; n++)
        {
            var candidate = $"{baseName}__{n}";

            // Never steal a name a different expression already owns.
            if (!_registry.TryClaim(candidate, callerExpr)) continue;

            if (_parameters.TryGet(candidate, out var bound) && !Equals(bound, value)) continue;

            if (n >= _nextOrdinal.GetValueOrDefault(baseName, 2)) _nextOrdinal[baseName] = n + 1;
            if (value is null) _nullOrdinal[baseName] = candidate;
            return candidate;
        }
    }

    /// <summary>A string longer than this is bound without looking for an equal one already bound.</summary>
    internal const int MaxIndexedStringLength = 1024;

    public void BindShared(object? value, string name)
    {
        var fullName = name.StartsWith('@') ? name : $"@{name}";

        // Lazy materialization — only add to _parameters on first reference
        if (_parameters.TryAdd(fullName, value))
        {
            if (value is not null) _valueIndex[value] = fullName;
        }
        else if (value is not null && _parameters.TryGet(fullName, out var existing) && !Equals(existing, value))
        {
            throw new InvalidOperationException(
                $"Shared parameter '{fullName}' bound twice with different values. " +
                $"Use distinct names across state POCOs and Bind calls.");
        }

        _fullSql.Append(fullName);
    }

    /// <summary>
    /// Equality comparer for the value-dedup index. Delegates to <c>x.Equals(y)</c>, which gives
    /// value equality for primitives and records, reference equality for plain classes — the
    /// right behavior for each.
    /// </summary>
    private sealed class ValueEqualityComparer : IEqualityComparer<object>
    {
        public new bool Equals(object? x, object? y)
        {
            if (x is null || y is null) return ReferenceEquals(x, y);
            return x.GetType() == y.GetType() && x.Equals(y);
        }

        public int GetHashCode(object obj) => obj?.GetHashCode() ?? 0;
    }

    // -------------------------------------------------------------------------
    // IQueryBuilder — table-valued parameters
    // -------------------------------------------------------------------------

    public IQueryBuilder MapTable<T>(string paramName, string tableType, IEnumerable<T> source,
        Action<IDataTableMapper<T>> setup)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableType);

        var mapper = new ClassToDataTableMapper<T>();
        setup(mapper);
        var table = mapper.Fill(source);

        // Verbatim. Prefixing "dbo." made every other schema unreachable, and turned the
        // already-qualified name the README itself documents into "dbo.dbo.OrderLineType".
        // An unqualified name resolves against the connection's default schema.
        return RegisterTableParam(paramName, table.AsTableValuedParameter(tableType));
    }

    public IQueryBuilder AddTableParam(string paramName, DataTable table)
        => RegisterTableParam(paramName, table);

    public IQueryBuilder AddTableParam<T>(string paramName, IEnumerable<T> values, string columnName = "Id")
    {
        var table = new DataTable();
        table.Columns.Add(columnName, typeof(T));
        foreach (var v in values)
            table.Rows.Add(v);
        return RegisterTableParam(paramName, table);
    }

    /// <summary>
    /// Registers a table-valued parameter under a per-command-scoped name. The bare name
    /// (without <c>@</c>) joins the scoped-params set so the scanner rewrites <c>@name</c>
    /// references in subsequent literal SQL to <c>@p{NNN}_name</c>.
    /// </summary>
    private IQueryBuilder RegisterTableParam(string paramName, object? value)
    {
        var name = paramName.TrimStart('@');
        _scopedParams.Add(name);
        _parameters.Set($"@p{_scopeIndex:D3}_{name}", value);
        return this;
    }

    // -------------------------------------------------------------------------
    // IQueryBuilder — conditional SQL
    // -------------------------------------------------------------------------

    // -------------------------------------------------------------------------
    // IQueryBuilder — WHERE / JOIN
    // -------------------------------------------------------------------------

    public IWhereBuilder Where(Action<IWhereBuilder>? builder = null, bool upCase = false)
    {
        var where = new WhereClauseBuilder(this, _indents, upCase: upCase);
        builder?.Invoke(where);
        return where;
    }

    public IWhereBuilder Where(IWhereBuilder source, Action<IWhereBuilder>? builder = null, bool upCase = false)
    {
        var where = new WhereClauseBuilder(this, _indents, source, upCase);
        builder?.Invoke(where);
        return where;
    }

    public IQueryBuilder Where(out IWhereBuilder where, Action<IWhereBuilder>? builder = null, bool upCase = false)
    {
        where = new WhereClauseBuilder(this, _indents, upCase: upCase);
        builder?.Invoke(where);
        return this;
    }

    public IWhereBuilder Where(IWhereBuilder source, string target, string replacement)
        => new WhereClauseBuilder(this, _indents, source, target, replacement);

    // -------------------------------------------------------------------------
    // IQueryBuilder — CTE
    // -------------------------------------------------------------------------

    public IQueryBuilder WithCte(
        string name,
        Action<IQueryBuilder> cte,
        string fields = "",
        string description = "",
        bool first = false,
        bool terminate = false)
    {

        if (!description.IsEmpty())
            AppendRaw($"--{description}");

        var with = first ? $"WITH {name}" : name;
        if (fields.IsEmpty())
            UpdateSql($"{with} AS (", false, true);
        else
        {
            fields = fields.Trim().Replace("(", "").Replace(")", "");
            UpdateSql($"{with} ({fields}) AS (", false, true);
        }

        AddIndent();
        cte.Invoke(this);
        RemoveIndent();
        UpdateSql(terminate ? ")" : "),", false, true);
        return this;
    }

    // -------------------------------------------------------------------------
    // IQueryBuilder — indentation
    // -------------------------------------------------------------------------

    public IQueryBuilder AddIndent() { _indents++; return this; }
    public IQueryBuilder RemoveIndent() { _indents--; return this; }

    // -------------------------------------------------------------------------
    // IQueryBuilder — inspection / pipeline use
    // -------------------------------------------------------------------------

    public bool HasQuery => _fullSql.Length > 0;
    public bool HasReplaceableStatements =>
        ContainsPlaceholderMarker() && Regex.IsMatch(_fullSql.ToString(), "%%(.*?)%%");

    /// <summary>Is "%%" anywhere in the SQL? Asked after every command, so it reads the buffer in place.</summary>
    private bool ContainsPlaceholderMarker()
    {
        var endedWithPercent = false;
        foreach (var chunk in _fullSql.GetChunks())
        {
            var span = chunk.Span;
            if (span.IsEmpty) continue;
            if (endedWithPercent && span[0] == '%') return true;
            if (span.IndexOf("%%") >= 0) return true;
            endedWithPercent = span[^1] == '%';
        }

        return false;
    }
    public string Sql => _fullSql.ToString();
    public object Parameters => _parameters;

    public void Optimize()
    {
        if (_parameters.Size == 0) return;

        // One pass over the SQL for the names it refers to, not one search of it per parameter.
        var existing = _parameters;
        var used = new ParameterBag(existing.Size);
        var sql = _fullSql.ToString().AsSpan();

        for (var at = sql.IndexOf('@'); at >= 0 && at < sql.Length;)
        {
            var end = at + 1;
            while (end < sql.Length && (char.IsLetterOrDigit(sql[end]) || sql[end] == '_')) end++;

            if (end > at + 1)
            {
                var name = sql[at..end].ToString();
                if (!used.Has(name) && existing.TryGet(name, out var value)) used.Set(name, value);
            }

            var next = sql[end..].IndexOf('@');
            at = next < 0 ? -1 : end + next;
        }

        _parameters = used;
    }

    public void Clear()
    {
        _indents = 0;
        _fullSql.Clear();
        _parameters = new ParameterBag();
        _scopedParams.Clear();
        _registry.Reset();
        _valueIndex.Clear();
        _vectorIndex.Clear();
        _nextOrdinal.Clear();
        _nullOrdinal.Clear();
    }

    // -------------------------------------------------------------------------
    // Internal helpers
    // -------------------------------------------------------------------------

    internal IQueryBuilder UpdateSql(string command, bool includeSemiColon, bool newLine)
    {
        if (command.IsEmpty()) return this;
        var c = command.Trim();
        if (includeSemiColon && !c.EndsWith(";")) c += ";";

        var indent = new string('\t', _indents);
        c = indent + c.Replace("\n", $"\n{indent}");

        if (HasQuery) _fullSql.AppendLine(indent);
        if (newLine)
            _fullSql.AppendLine(c);
        else
            _fullSql.Append(c);
        return this;
    }
}
