using System.Data;
using System.Data.Common;

namespace JustyBase.NetezzaDriver;

/// <summary>ADO.NET transaction over a single <see cref="NzConnection"/> session. NPS runs every transaction as <see cref="System.Data.IsolationLevel.Serializable"/>, which is what <see cref="IsolationLevel"/> always reports; requesting ReadCommitted or Unspecified maps onto it.</summary>
public sealed class NzTransaction : DbTransaction
{
    private readonly NzConnection _connection;
    private readonly IsolationLevel _isolationLevel;
    private bool _completed;
    private bool _disposed;

    internal NzTransaction(NzConnection connection, IsolationLevel isolationLevel)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _isolationLevel = isolationLevel;
    }

    /// <inheritdoc/>
    public override IsolationLevel IsolationLevel => _isolationLevel;

    internal NzConnection OwningConnection => _connection;

    internal bool IsActive => !_disposed && !_completed;

    internal void EnsureActive() => ThrowIfDisposedOrCompleted();

    /// <inheritdoc/>
    protected override DbConnection DbConnection => _connection;

    /// <inheritdoc/>
    public override void Commit()
    {
        ThrowIfDisposedOrCompleted();
        _connection.Commit();
        _connection.AutoCommit = true;
        _completed = true;
    }

    /// <inheritdoc/>
    public override void Rollback()
    {
        ThrowIfDisposedOrCompleted();
        _connection.Rollback();
        _connection.AutoCommit = true;
        _completed = true;
    }

    /// <inheritdoc/>
    public override async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposedOrCompleted();
        await _connection.CommitAsync(cancellationToken).ConfigureAwait(false);
        _connection.AutoCommit = true;
        _completed = true;
    }

    /// <inheritdoc/>
    public override async Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposedOrCompleted();
        await _connection.RollbackAsync(cancellationToken).ConfigureAwait(false);
        _connection.AutoCommit = true;
        _completed = true;
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (_disposed || !disposing)
        {
            base.Dispose(disposing);
            return;
        }

        if (!_completed && _connection.State == ConnectionState.Open && _connection.InTransaction)
        {
            _connection.Rollback();
        }

        _connection.AutoCommit = true;
        _disposed = true;
        base.Dispose(disposing);
    }

    /// <inheritdoc/>
    public override async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            if (!_completed && _connection.State == ConnectionState.Open && _connection.InTransaction)
            {
                await _connection.RollbackAsync().ConfigureAwait(false);
            }

            _connection.AutoCommit = true;
            _disposed = true;
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }

    private void ThrowIfDisposedOrCompleted()
    {
        ObjectDisposedException.ThrowIf(_disposed, nameof(NzTransaction));

        if (_completed)
        {
            throw new InvalidOperationException("The transaction has already been completed.");
        }
    }
}
