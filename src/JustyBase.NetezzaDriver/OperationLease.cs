namespace JustyBase.NetezzaDriver;

/// <summary>
/// Owns the single-operation slot of an <see cref="NzConnection"/>. The lease
/// starts when a command is sent and ends when a non-query command completes
/// or the associated reader is closed. Disposing it twice is harmless.
/// </summary>
internal sealed class OperationLease : IDisposable
{
    private NzConnection? _connection;
    private readonly string _description;

    internal OperationLease(NzConnection connection, string description)
    {
        _connection = connection;
        _description = description;
    }

    internal string Description => _description;

    public void Dispose()
    {
        var connection = Interlocked.Exchange(ref _connection, null);
        connection?.EndOperation(this);
    }
}
