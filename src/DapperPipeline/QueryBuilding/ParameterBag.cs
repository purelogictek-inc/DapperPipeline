using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace DapperPipeline.QueryBuilding;

/// <summary>
/// A run's parameters by name. Dapper sends it as it does any dictionary of names to values.
/// </summary>
/// <remarks>
/// It has no public properties on purpose. When Dapper reads a result set it looks at the parameter
/// object's <em>type</em>, and for anything but its own types it reads that type's public properties
/// as parameters: a <c>Dictionary</c>'s <c>Comparer</c>, <c>Keys</c> and <c>Count</c> among them,
/// which fails. The dictionary interface is implemented explicitly, so there is nothing for it to find.
/// </remarks>
internal sealed class ParameterBag(int capacity = 0) : IDictionary<string, object?>
{
    private readonly Dictionary<string, object?> _values = new(capacity, StringComparer.Ordinal);

    internal int Size => _values.Count;
    internal bool Has(string name) => _values.ContainsKey(name);
    internal bool TryGet(string name, out object? value) => _values.TryGetValue(name, out value);
    internal void Set(string name, object? value) => _values[name] = value;
    internal bool TryAdd(string name, object? value) => _values.TryAdd(name, value);
    internal IReadOnlyDictionary<string, object?> AsReadOnly() => _values;

    object? IDictionary<string, object?>.this[string key]
    {
        get => _values[key];
        set => _values[key] = value;
    }

    ICollection<string> IDictionary<string, object?>.Keys => _values.Keys;
    ICollection<object?> IDictionary<string, object?>.Values => _values.Values;
    int ICollection<KeyValuePair<string, object?>>.Count => _values.Count;
    bool ICollection<KeyValuePair<string, object?>>.IsReadOnly => false;

    void IDictionary<string, object?>.Add(string key, object? value) => _values.Add(key, value);
    bool IDictionary<string, object?>.ContainsKey(string key) => _values.ContainsKey(key);
    bool IDictionary<string, object?>.Remove(string key) => _values.Remove(key);

    bool IDictionary<string, object?>.TryGetValue(string key, [MaybeNullWhen(false)] out object? value) =>
        _values.TryGetValue(key, out value);

    void ICollection<KeyValuePair<string, object?>>.Add(KeyValuePair<string, object?> item) => _values.Add(item.Key, item.Value);
    void ICollection<KeyValuePair<string, object?>>.Clear() => _values.Clear();

    bool ICollection<KeyValuePair<string, object?>>.Contains(KeyValuePair<string, object?> item) =>
        ((ICollection<KeyValuePair<string, object?>>)_values).Contains(item);

    void ICollection<KeyValuePair<string, object?>>.CopyTo(KeyValuePair<string, object?>[] array, int arrayIndex) =>
        ((ICollection<KeyValuePair<string, object?>>)_values).CopyTo(array, arrayIndex);

    bool ICollection<KeyValuePair<string, object?>>.Remove(KeyValuePair<string, object?> item) =>
        ((ICollection<KeyValuePair<string, object?>>)_values).Remove(item);

    IEnumerator<KeyValuePair<string, object?>> IEnumerable<KeyValuePair<string, object?>>.GetEnumerator() => _values.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => _values.GetEnumerator();
}
