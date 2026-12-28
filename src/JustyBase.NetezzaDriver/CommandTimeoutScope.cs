namespace JustyBase.NetezzaDriver;

/// <summary>
/// One command deadline used by both the synchronous and asynchronous execution
/// paths. On expiry it sends a cancel request, signals the async read token and
/// records a timeout error on the connection. For readers the same scope stays
/// alive until the reader is closed, so <c>CommandTimeout</c> covers the whole
/// result stream instead of only the first response byte.
/// </summary>
internal sealed class CommandTimeoutScope : IDisposable
{
    private readonly NzConnection _connection;
    private readonly long _executionId;
    private readonly CancellationTokenSource? _cts;
    private readonly Timer? _timer;
    private int _timedOut;
    private int _stopped;

    internal CancellationToken Token { get; }

    internal bool TimedOut => Volatile.Read(ref _timedOut) != 0;

    internal CommandTimeoutScope(
        NzConnection connection,
        TimeSpan timeout,
        bool useCancellationToken,
        CancellationToken callerToken)
    {
        _connection = connection;
        _executionId = connection.ExecutionId;

        if (timeout <= TimeSpan.Zero || timeout == Timeout.InfiniteTimeSpan)
        {
            Token = callerToken;
            return;
        }

        if (useCancellationToken)
        {
            _cts = callerToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(callerToken)
                : new CancellationTokenSource();
            Token = _cts.Token;
        }
        else
        {
            Token = callerToken;
        }

        var dueMilliseconds = (long)Math.Ceiling(timeout.TotalMilliseconds);
        dueMilliseconds = Math.Clamp(dueMilliseconds, 1, int.MaxValue);
        _timer = new Timer(
            static state => ((CommandTimeoutScope)state!).OnTimeout(),
            this,
            (int)dueMilliseconds,
            Timeout.Infinite);
    }

    private void OnTimeout()
    {
        if (Interlocked.CompareExchange(ref _timedOut, 1, 0) != 0)
        {
            return;
        }

        if (Volatile.Read(ref _stopped) != 0)
        {
            return;
        }

        // The query may have completed between the timer firing and this
        // callback running. Do not send a stray cancel for an idle session.
        if (!_connection.IsCommandInFlight || _connection.ExecutionId != _executionId)
        {
            return;
        }

        try
        {
            _connection.CancelExecutionAsync(_executionId, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception error)
        {
            _connection.LogCancelFailure(error);
        }

        try
        {
            _cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The operation finished while the timer callback was starting.
        }

        if (Volatile.Read(ref _stopped) == 0 && _connection.ExecutionId == _executionId)
        {
            _connection.MarkCommandTimedOut(_executionId);
        }
    }

    /// <summary>
    /// Stops the deadline after the operation completed. The scope can still be
    /// disposed afterwards; both methods are idempotent.
    /// </summary>
    internal void Stop()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        _timer?.Dispose();
        _cts?.Dispose();
    }

    public void Dispose() => Stop();
}
