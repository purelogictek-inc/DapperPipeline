using System.Collections;
using System.Globalization;
using System.Text;
using DapperPipeline.Abstractions;

namespace DapperPipeline.Debugging;

/// <summary>
/// Base for debug renderers that substitute each parameter into the SQL as a literal, producing
/// something you can paste straight into a client.
/// </summary>
/// <remarks>
/// <para>
/// The substitution itself is shared here because it has a trap in it — see <c>Render</c> —
/// while the <em>literal syntax</em> genuinely differs by engine (PostgreSQL wants <c>TRUE</c> and
/// <c>ARRAY[…]</c>; SQLite wants <c>1</c> and <c>x'…'</c>). Dialects override
/// <see cref="Literal"/> and nothing else.
/// </para>
/// <para>
/// ⚠️ Output is <strong>for reading, not for running</strong>. It is deliberately the concatenated
/// SQL this library exists to prevent; the pipeline executes the parameterized form instead.
/// </para>
/// </remarks>
public abstract class InlineDebugRendererBase : ISqlDebugRenderer
{
    /// <summary>
    /// A collection or provider object (a vector, say) whose literal is longer than this many
    /// characters is shortened in debug output, unless full values are asked for.
    /// </summary>
    public const int MaxValueLength = 4000;

    /// <inheritdoc />
    public string Render(string sql, IReadOnlyDictionary<string, object?> parameters) =>
        Render(sql, parameters, fullValues: false);

    /// <inheritdoc />
    public string Render(string sql, IReadOnlyDictionary<string, object?> parameters, bool fullValues)
    {
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(parameters);

        // Longest name first. @p001_Id is a prefix of @p001_Id__2, and loop-ordinal names make that
        // collision routine — substituting the short one first would corrupt the long one.
        var ordered = parameters.OrderByDescending(p => p.Key.Length);

        var shortened = 0;
        var sb = new StringBuilder(sql);
        foreach (var (name, value) in ordered)
        {
            var literal = fullValues ? Literal(value) : Capped(value, ref shortened);
            sb.Replace(name, literal);
        }

        var header = "-- Debug rendering: values inlined. Do not execute; the pipeline runs the parameterized form.\n";
        if (shortened > 0)
            header +=
                $"-- WARNING: {shortened} value(s) longer than {MaxValueLength} characters were shortened, each marked with '…'.\n" +
                "-- This SQL will not run as shown. For the full values use ToDebug(fullValues: true),\n" +
                "-- or Context(ctx => ctx.LogSqlFullValues = true) for logged SQL.\n";

        return header + sb;
    }

    /// <summary>
    /// Renders a value, shortening a large collection or provider object. Strings, byte arrays and
    /// primitives are always rendered whole.
    /// </summary>
    private string Capped(object? value, ref int shortened)
    {
        if (value is null or string or byte[]) return Literal(value);

        if (value is IEnumerable items)
        {
            // Keep the leading items that fit, and stop at the first that does not: a rowset of
            // vectors is millions of floats, and walking them all costs more than the run.
            var kept = new List<object?>();
            var length = 0;
            var fits = true;
            foreach (var item in items)
            {
                length += Literal(item).Length + 2;
                if (length > MaxValueLength)
                {
                    fits = false;
                    break;
                }

                kept.Add(item);
            }

            if (fits) return Collection(items);

            var total = items is ICollection collection ? collection.Count : items.Cast<object?>().Count();
            shortened++;
            var rest = kept.Count == 0 ? $"{total} items not shown" : $"{total - kept.Count} more of {total} items";
            return $"{Collection(SameElementType(items, kept))} … {rest}";
        }

        var literal = Literal(value);
        if (literal.Length <= MaxValueLength) return literal;

        shortened++;
        var head = literal[..40];
        if (literal[0] == '\'') head += "'";
        return $"{head} … {literal.Length - 40} more characters";
    }

    /// <summary>Copies the kept items into an array of the source's element type, so a dialect
    /// that renders by element type still sees it.</summary>
    private static IEnumerable SameElementType(IEnumerable source, List<object?> kept)
    {
        if (source.GetType().GetElementType() is not { } elementType) return kept;

        var array = Array.CreateInstance(elementType, kept.Count);
        for (var i = 0; i < kept.Count; i++) array.SetValue(kept[i], i);
        return array;
    }

    /// <summary>Renders a value as a SQL literal for this engine.</summary>
    /// <remarks>
    /// Culture matters: <c>1.5m</c> formatted under de-DE is <c>"1,5"</c>, which silently turns one
    /// literal into two arguments. Always format invariantly.
    /// </remarks>
    protected virtual string Literal(object? value) => value switch
    {
        null => "NULL",
        string s => Quote(s),
        char c => Quote(c.ToString()),
        bool b => Boolean(b),
        Guid g => Quote(g.ToString()),
        DateTime dt => Quote(dt.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)),
        DateTimeOffset dto => Quote(dto.ToString("yyyy-MM-dd HH:mm:ss.fffzzz", CultureInfo.InvariantCulture)),
        byte[] bytes => Blob(bytes),
        IEnumerable e and not string => Collection(e),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => Quote(value.ToString() ?? ""),
    };

    /// <summary>How this engine spells a boolean.</summary>
    protected abstract string Boolean(bool value);

    /// <summary>How this engine spells a byte array.</summary>
    protected abstract string Blob(byte[] value);

    /// <summary>
    /// How this engine spells a collection. PostgreSQL binds one array per rowset column, so this is
    /// the shape a rowset takes in debug output; engines with no array literal can only approximate.
    /// </summary>
    protected abstract string Collection(IEnumerable items);

    /// <summary>Renders each element with this renderer's own literal rules.</summary>
    protected string LiteralsOf(IEnumerable items) =>
        string.Join(", ", items.Cast<object?>().Select(Literal));

    /// <summary>Single-quotes a value, doubling any embedded quote.</summary>
    protected static string Quote(string s) => $"'{s.Replace("'", "''")}'";
}

/// <summary>
/// Generic fallback rendering, used by any dialect that does not supply its own.
/// </summary>
/// <remarks>
/// The default for <see cref="IDatabaseDialect.DebugRenderer"/>, so a custom dialect gets readable
/// debug output for free. The built-in dialects each override it: SQL Server emits a
/// <c>DECLARE</c>/<c>SET</c> preamble for SSMS, PostgreSQL and SQLite render literals their own way.
/// </remarks>
public sealed class InlineDebugRenderer : InlineDebugRendererBase
{
    /// <summary>The shared instance — the renderer is stateless.</summary>
    public static readonly InlineDebugRenderer Instance = new();

    private InlineDebugRenderer() { }

    /// <inheritdoc />
    protected override string Boolean(bool value) => value ? "TRUE" : "FALSE";

    /// <inheritdoc />
    protected override string Blob(byte[] value) => $"/* byte[{value.Length}] */";

    /// <inheritdoc />
    protected override string Collection(IEnumerable items) => $"({LiteralsOf(items)})";
}
