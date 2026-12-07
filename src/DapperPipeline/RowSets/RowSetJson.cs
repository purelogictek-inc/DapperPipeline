using System.Buffers;
using System.Text;
using System.Text.Json;
using DapperPipeline.Abstractions;

namespace DapperPipeline.RowSets;

/// <summary>
/// Serializes a rowset as a JSON array of objects, <c>[{"source":"espn","id":1}]</c>, for dialects
/// that send one as a single JSON parameter (SQL Server's <c>OPENJSON</c>, SQLite's <c>json_each</c>).
/// </summary>
public static class RowSetJson
{
    /// <summary>The rowset as JSON text, one object per row with a property per column.</summary>
    public static string Serialize(ISqlRowSet rowSet)
    {
        ArgumentNullException.ThrowIfNull(rowSet);

        var columns = rowSet.Columns;
        var names = new JsonEncodedText[columns.Count];
        var cells = new Cells[columns.Count];
        for (var i = 0; i < columns.Count; i++)
        {
            names[i] = JsonEncodedText.Encode(columns[i].Name);
            cells[i] = Cells.For(columns[i]);
        }

        // The UTF-8 bytes are only a step towards the string, so they are written to rented memory.
        using var buffer = new RentedBuffer(Math.Max(256, rowSet.RowCount * columns.Count * 16));
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartArray();
            for (var row = 0; row < rowSet.RowCount; row++)
            {
                w.WriteStartObject();
                for (var col = 0; col < cells.Length; col++)
                {
                    w.WritePropertyName(names[col]);
                    cells[col].Write(w, row);
                }
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private sealed class RentedBuffer(int initialSize) : IBufferWriter<byte>, IDisposable
    {
        private byte[] _bytes = ArrayPool<byte>.Shared.Rent(initialSize);
        private int _written;

        public ReadOnlySpan<byte> WrittenSpan => _bytes.AsSpan(0, _written);

        public void Advance(int count) => _written += count;
        public Memory<byte> GetMemory(int sizeHint = 0) => Room(sizeHint).AsMemory(_written);
        public Span<byte> GetSpan(int sizeHint = 0) => Room(sizeHint).AsSpan(_written);

        private byte[] Room(int sizeHint)
        {
            var needed = _written + Math.Max(sizeHint, 1);
            if (needed > _bytes.Length)
            {
                var larger = ArrayPool<byte>.Shared.Rent(Math.Max(needed, _bytes.Length * 2));
                _bytes.AsSpan(0, _written).CopyTo(larger);
                ArrayPool<byte>.Shared.Return(_bytes);
                _bytes = larger;
            }

            return _bytes;
        }

        public void Dispose() => ArrayPool<byte>.Shared.Return(_bytes);
    }

    /// <summary>One column's cells, written without boxing when the column carries a typed array.</summary>
    private abstract class Cells
    {
        public abstract void Write(Utf8JsonWriter w, int row);

        public static Cells For(RowSetColumn column) =>
            Text(column)
            ?? Of<bool>(column, static (w, v) => w.WriteBooleanValue(v))
            ?? Of<int>(column, static (w, v) => w.WriteNumberValue(v))
            ?? Of<long>(column, static (w, v) => w.WriteNumberValue(v))
            ?? Of<short>(column, static (w, v) => w.WriteNumberValue(v))
            ?? Of<byte>(column, static (w, v) => w.WriteNumberValue(v))
            ?? Of<decimal>(column, static (w, v) => w.WriteNumberValue(v))
            ?? Of<double>(column, static (w, v) => w.WriteNumberValue(v))
            ?? Of<float>(column, static (w, v) => w.WriteNumberValue(v))
            ?? Of<Guid>(column, static (w, v) => w.WriteStringValue(v))
            ?? Of<DateTime>(column, static (w, v) => w.WriteStringValue(v))
            ?? Of<DateTimeOffset>(column, static (w, v) => w.WriteStringValue(v))
            ?? new Boxed(column.Values);

        private static Cells? Text(RowSetColumn column) =>
            column.CellsOf<string>() is { } cells ? new Strings(cells) : null;

        private static Cells? Of<T>(RowSetColumn column, Action<Utf8JsonWriter, T> write) where T : struct =>
            column.CellsOf<T>() is { } cells ? new Typed<T>(cells, write)
            : column.CellsOf<T?>() is { } nullable ? new TypedNullable<T>(nullable, write)
            : null;
    }

    private sealed class Strings(string?[] cells) : Cells
    {
        public override void Write(Utf8JsonWriter w, int row)
        {
            if (cells[row] is { } value) w.WriteStringValue(value);
            else w.WriteNullValue();
        }
    }

    private sealed class Typed<T>(T[] cells, Action<Utf8JsonWriter, T> write) : Cells where T : struct
    {
        public override void Write(Utf8JsonWriter w, int row) => write(w, cells[row]);
    }

    private sealed class TypedNullable<T>(T?[] cells, Action<Utf8JsonWriter, T> write) : Cells where T : struct
    {
        public override void Write(Utf8JsonWriter w, int row)
        {
            if (cells[row] is { } value) write(w, value);
            else w.WriteNullValue();
        }
    }

    /// <summary>Any other type, and a column built without a typed array.</summary>
    private sealed class Boxed(IReadOnlyList<object?> cells) : Cells
    {
        public override void Write(Utf8JsonWriter w, int row)
        {
            switch (cells[row])
            {
                case null: w.WriteNullValue(); break;
                case string s: w.WriteStringValue(s); break;
                case bool b: w.WriteBooleanValue(b); break;
                case int i: w.WriteNumberValue(i); break;
                case long l: w.WriteNumberValue(l); break;
                case short sh: w.WriteNumberValue(sh); break;
                case byte by: w.WriteNumberValue(by); break;
                case decimal d: w.WriteNumberValue(d); break;
                case double db: w.WriteNumberValue(db); break;
                case float f: w.WriteNumberValue(f); break;
                case Guid g: w.WriteStringValue(g); break;
                case DateTime dt: w.WriteStringValue(dt); break;
                case DateTimeOffset dto: w.WriteStringValue(dto); break;
                case var other: w.WriteStringValue(other.ToString()); break;
            }
        }
    }
}
