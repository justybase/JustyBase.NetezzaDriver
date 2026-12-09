namespace JustyBase.NetezzaDriver;

/// <summary>A connection rented from an <see cref="NzConnectionPool"/>. Disposing it returns the physical session to the pool instead of closing it.</summary>
public sealed class PooledNzConnection : IAsyncDisposable
{
    private NzConnectionPool? _pool;
    private bool _returned;

    internal PooledNzConnection(NzConnection connection, NzConnectionPool pool)
    {
        Connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
    }

    /// <summary>Gets the physical connection owned by this lease. Do not dispose it directly; dispose the lease instead.</summary>
    public NzConnection Connection { get; }

    /// <summary>Returns the leased connection to the pool. Subsequent calls are no-ops.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_returned)
            return;
        _returned = true;
        var pool = Interlocked.Exchange(ref _pool, null);
        if (pool is not null)
            await pool.ReturnAsync(Connection).ConfigureAwait(false);
    }
}
