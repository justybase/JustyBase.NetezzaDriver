using System.Collections;
using System.Data.Common;

namespace JustyBase.NetezzaDriver;

/// <summary>Ordered collection of <see cref="NzBatchCommand"/> instances belonging to an <see cref="NzBatch"/>.</summary>
public sealed class NzBatchCommandCollection : DbBatchCommandCollection
{
    private readonly List<DbBatchCommand> _commands = [];

    internal IReadOnlyList<DbBatchCommand> Commands => _commands;

    /// <inheritdoc/>
    public override IEnumerator<DbBatchCommand> GetEnumerator() => _commands.GetEnumerator();

    /// <inheritdoc/>
    public override int Count => _commands.Count;

    /// <inheritdoc/>
    public override bool IsReadOnly => false;

    /// <inheritdoc/>
    public override void Add(DbBatchCommand item)
    {
        EnsureNzBatchCommand(item);
        _commands.Add(item);
    }

    /// <inheritdoc/>
    public override void Clear() => _commands.Clear();

    /// <inheritdoc/>
    public override bool Contains(DbBatchCommand item) => _commands.Contains(item);

    /// <inheritdoc/>
    public override void CopyTo(DbBatchCommand[] array, int arrayIndex)
    {
        ArgumentNullException.ThrowIfNull(array);
        _commands.CopyTo(array, arrayIndex);
    }

    /// <inheritdoc/>
    public override bool Remove(DbBatchCommand item) => _commands.Remove(item);

    /// <inheritdoc/>
    public override int IndexOf(DbBatchCommand item) => _commands.IndexOf(item);

    /// <inheritdoc/>
    public override void Insert(int index, DbBatchCommand item)
    {
        EnsureNzBatchCommand(item);
        _commands.Insert(index, item);
    }

    /// <inheritdoc/>
    public override void RemoveAt(int index) => _commands.RemoveAt(index);

    /// <inheritdoc/>
    protected override DbBatchCommand GetBatchCommand(int index) => _commands[index];

    /// <inheritdoc/>
    protected override void SetBatchCommand(int index, DbBatchCommand batchCommand)
    {
        EnsureNzBatchCommand(batchCommand);
        _commands[index] = batchCommand;
    }

    private static void EnsureNzBatchCommand(DbBatchCommand item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item is not NzBatchCommand)
            throw new ArgumentException("Only NzBatchCommand instances are supported.", nameof(item));
    }
}
