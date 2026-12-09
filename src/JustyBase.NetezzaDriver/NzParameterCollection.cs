using System.Collections;
using System.Data;
using System.Data.Common;

namespace JustyBase.NetezzaDriver;

/// <summary>Ordered collection of <see cref="NzParameter"/> values belonging to an <see cref="NzCommand"/>.</summary>
public sealed class NzParameterCollection : DbParameterCollection
{
    private readonly List<NzParameter> _parameters = [];
    private readonly Dictionary<string, int> _nameIndex = new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc/>
    public override int Count => _parameters.Count;

    /// <inheritdoc/>
    public override object SyncRoot => this;

    /// <summary>Gets or replaces the parameter at the specified index.</summary>
    public new NzParameter this[int index]
    {
        get => _parameters[index];
        set
        {
            RemoveAt(index);
            Insert(index, value);
        }
    }

    /// <summary>Gets or replaces the parameter with the specified name (case-insensitive).</summary>
    public new NzParameter this[string name]
    {
        get => this[IndexOf(name)];
        set
        {
            var idx = IndexOf(name);
            if (idx >= 0)
                RemoveAt(idx);
            Add(value);
        }
    }

    /// <summary>Adds a parameter and returns its index. The DbParameterCollection.Add(object) overload validates the type.</summary>
    public int Add(NzParameter parameter)
    {
        var index = _parameters.Count;
        _parameters.Add(parameter);
        if (parameter.ParameterName is { Length: > 0 } && !parameter.IsPositional)
        {
            var resolved = parameter.ResolvedName ?? parameter.ParameterName;
            _nameIndex[resolved] = index;
        }
        return index;
    }

    /// <summary>Creates a parameter from a name and a value, adds it, and returns it.</summary>
    public NzParameter AddWithValue(string? parameterName, object? value)
    {
        var param = new NzParameter(parameterName, value);
        Add(param);
        return param;
    }

    /// <inheritdoc/>
    public override int Add(object value)
    {
        if (value is NzParameter p)
            return Add(p);
        throw new ArgumentException("Value must be of type NzParameter", nameof(value));
    }

    /// <inheritdoc/>
    public override void AddRange(Array values)
    {
        foreach (var v in values)
        {
            if (v is NzParameter p)
                Add(p);
        }
    }

    /// <inheritdoc/>
    public override void Clear()
    {
        _parameters.Clear();
        _nameIndex.Clear();
    }

    /// <summary>Determines whether the collection contains a specific parameter.</summary>
    public bool Contains(NzParameter value) => _parameters.Contains(value);

    /// <inheritdoc/>
    public override bool Contains(object value) => value is NzParameter p && Contains(p);

    /// <inheritdoc/>
    public override bool Contains(string value) => IndexOf(value) >= 0;

    /// <inheritdoc/>
    public override void CopyTo(Array array, int index)
    {
        ((ICollection)_parameters).CopyTo(array, index);
    }

    /// <inheritdoc/>
    public override IEnumerator GetEnumerator() => _parameters.GetEnumerator();

    /// <inheritdoc/>
    public override int IndexOf(object value) => value is NzParameter p ? _parameters.IndexOf(p) : -1;

    /// <inheritdoc/>
    public override int IndexOf(string parameterName)
    {
        if (string.IsNullOrEmpty(parameterName))
            return -1;

        var lookup = parameterName;
        if (lookup.Length > 0 && (lookup[0] == ':' || lookup[0] == '@'))
            lookup = lookup[1..];

        if (_nameIndex.TryGetValue(lookup, out var idx))
            return idx;

        for (int i = 0; i < _parameters.Count; i++)
        {
            if (string.Equals(_parameters[i].ParameterName, parameterName, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        return -1;
    }

    /// <inheritdoc/>
    public override void Insert(int index, object value)
    {
        if (value is NzParameter p)
        {
            _parameters.Insert(index, p);
            if (p.ParameterName is { Length: > 0 } && !p.IsPositional)
                _nameIndex[p.ResolvedName ?? p.ParameterName] = index;
        }
    }

    /// <inheritdoc/>
    public override void Remove(object value)
    {
        if (value is NzParameter p)
        {
            var idx = _parameters.IndexOf(p);
            if (idx >= 0)
                RemoveAt(idx);
        }
    }

    /// <inheritdoc/>
    public override void RemoveAt(int index)
    {
        var p = _parameters[index];
        _parameters.RemoveAt(index);
        if (p.ParameterName is { Length: > 0 } && !p.IsPositional)
        {
            var resolved = p.ResolvedName ?? p.ParameterName;
            _nameIndex.Remove(resolved);
        }
        RebuildNameIndex();
    }

    /// <inheritdoc/>
    public override void RemoveAt(string parameterName) => RemoveAt(IndexOf(parameterName));

    /// <inheritdoc/>
    protected override DbParameter GetParameter(int index) => _parameters[index];

    /// <inheritdoc/>
    protected override DbParameter GetParameter(string parameterName) => this[IndexOf(parameterName)];

    /// <inheritdoc/>
    protected override void SetParameter(int index, DbParameter value)
    {
        if (value is NzParameter p)
            this[index] = p;
    }

    /// <inheritdoc/>
    protected override void SetParameter(string parameterName, DbParameter value)
    {
        if (value is NzParameter p)
            this[parameterName] = p;
    }

    private void RebuildNameIndex()
    {
        _nameIndex.Clear();
        for (int i = 0; i < _parameters.Count; i++)
        {
            var p = _parameters[i];
            if (p.ParameterName is { Length: > 0 } && !p.IsPositional)
            {
                var resolved = p.ResolvedName ?? p.ParameterName;
                if (!_nameIndex.ContainsKey(resolved))
                    _nameIndex[resolved] = i;
            }
        }
    }
}
