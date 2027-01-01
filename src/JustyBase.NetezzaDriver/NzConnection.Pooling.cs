using JustyBase.NetezzaDriver.AbortQuery;
using System.Collections.Concurrent;
using System.Data;
using System.Net.Sockets;
using System.Text;

namespace JustyBase.NetezzaDriver;

/// <summary>
/// Transparent connection pooling for <see cref="NzConnection"/> when the
/// connection string sets <c>Pooling=true</c> (explicitly — the key being
/// absent means off, regardless of the builder's shaping default).
/// <see cref="Close"/> returns a clean session to a process-wide pool keyed
/// by the full connection string (including session settings) and the
/// physical-open parameters; a session a statement may have changed, an
/// aborted or faulted session, and a session closed during a statement are
/// closed physically instead (fail-closed session tracking). Rented sessions are validated
/// with <c>SELECT 1</c> before reuse. The explicit <see cref="NzConnectionPool"/>
/// API remains available and is unaffected.
/// </summary>
public sealed partial class NzConnection
{
    private bool _holdsPoolSession;
    private string? _activePoolKey;

    private sealed class PooledSessionState
    {
        public readonly Stack<PooledSession> Idle = new();
        public readonly LinkedList<TaskCompletionSource> Waiters = new();
        public int Total;

        public void SignalHead() => Waiters.First?.Value.TrySetResult();
    }

    internal readonly record struct TransparentPoolSnapshot(int Total, int Idle, int Waiters);

    /// <summary>
    /// Returns counters for the transparent pool matching
    /// <paramref name="connection"/>'s connection string without opening a
    /// session. Used by the pool soak diagnostics.
    /// </summary>
    internal static TransparentPoolSnapshot GetTransparentPoolSnapshot(NzConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        string poolKey = connection.BuildPoolKey(
            ClientTypeId.SqlDotnet, useBufferedStream: false, setSocketBufferSizes: false);
        if (!TransparentPools.TryGetValue(poolKey, out var state))
            return default;
        lock (state)
            return new TransparentPoolSnapshot(state.Total, state.Idle.Count, state.Waiters.Count);
    }

    private sealed class PooledSession
    {
        public required Socket Socket;
        public required Stream Stream;
        public required NzReadBuffer? ReadBuffer;
        public required BackendKeyDataMessage? BackendKey;
        public required string ServerVersion;
        public required int CommandNumber;
        public required long ProtocolRowNumber;
        public required long CurrentProtocolRowNumber;
        public required byte? ProtocolSyncPushback;
        public required int SessionGeneration;
        public required bool ShouldReadByte;
        public required int LastResponse;
        public required DbosTupleDesc Tupdesc;
        public required RowValue[]? Row;
        public required int[] VariableFieldOffsets;
        public required int VariableFieldOffsetCount;
        public required string Database;
        public required DateTime CreatedAt;
        public required ClientTypeId AnnouncedClientType;
        public required int? LastKerberosAuthCode;
        public DateTime IdleSince;
    }

    private static readonly ConcurrentDictionary<string, PooledSessionState> TransparentPools = new(StringComparer.Ordinal);

    internal static int TransparentPoolIdleCountForTests(string poolKey)
    {
        return TransparentPools.TryGetValue(poolKey, out var state)
            ? state.Idle.Count
            : 0;
    }

    /// <summary>
    /// Closes every idle pooled session for the same connection string and
    /// open parameters the given connection would use. Sessions currently
    /// rented out are unaffected; when returned dirty they close
    /// physically, otherwise they return normally (the pool state is
    /// recreated on demand).
    /// </summary>
    public static void ClearPool(NzConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ClearPoolKey(connection.BuildPoolKey(ClientTypeId.SqlDotnet, useBufferedStream: false, setSocketBufferSizes: false));
    }

    /// <summary>Closes every idle session in every transparent pool.</summary>
    public static void ClearAllPools()
    {
        foreach (string key in TransparentPools.Keys)
            ClearPoolKey(key);
    }

    private static void ClearPoolKey(string poolKey)
    {
        if (!TransparentPools.TryGetValue(poolKey, out var state))
            return;

        List<PooledSession> drained;
        lock (state)
        {
            drained = [.. state.Idle];
            state.Idle.Clear();
            state.Total -= drained.Count;
            if (drained.Count != 0)
                state.SignalHead();
        }

        foreach (var session in drained)
            ClosePooledSessionPhysical(session);
    }

    private string BuildPoolKey(ClientTypeId clientType, bool useBufferedStream, bool setSocketBufferSizes)
        => string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{ConnectionString}|clientType={(int)clientType}|buffered={useBufferedStream}|socketBuffers={setSocketBufferSizes}|identity={PoolIdentity()}");

    // The OS identity and the Kerberos ticket cache (KRB5CCNAME) select the
    // ambient credentials. Two identities in one process must never share a
    // pooled session, so both are part of the pool key.
    internal static string PoolIdentity()
    {
        string user = OperatingSystem.IsWindows()
            ? Environment.UserDomainName + "\\" + Environment.UserName
            : Environment.UserName;
        string cache = Environment.GetEnvironmentVariable("KRB5CCNAME") ?? string.Empty;
        return user + "|" + cache;
    }

    private static PooledSessionState GetPoolState(string poolKey)
        => TransparentPools.GetOrAdd(poolKey, static _ => new PooledSessionState());

    private static void DecrementPoolTotal(string poolKey)
    {
        var state = GetPoolState(poolKey);
        lock (state)
        {
            state.Total = Math.Max(0, state.Total - 1);
            state.SignalHead();
        }
    }

    private void ReleasePoolSlotIfHeld()
    {
        if (!_holdsPoolSession)
            return;

        _holdsPoolSession = false;
        if (_activePoolKey is not null)
            DecrementPoolTotal(_activePoolKey);
        _activePoolKey = null;
    }

    // Called under the pool lock. A returned session remains in Total, so every
    // waiter must check Idle before deciding whether the pool is exhausted.
    private bool TryAcquireLocked(PooledSessionState state, string poolKey, out PooledSession? snapshot)
    {
        PruneExpiredLocked(state);
        if (state.Idle.TryPop(out snapshot))
            return true;
        if (state.Total >= _poolMaxSize)
            return false;

        state.Total++;
        _activePoolKey = poolKey;
        _holdsPoolSession = true;
        return true;
    }

    private long RemainingPoolWait(long deadline)
    {
        long remaining = deadline - Environment.TickCount64;
        if (remaining <= 0)
            throw PoolTimeoutError();
        return remaining;
    }

    // One FIFO for Open and OpenAsync. The signalled head keeps its place
    // until it claims a slot. Cancellation never transfers a session to a
    // borrower that has already gone away.
    private async ValueTask<PooledSession?> AcquireAsync(
        PooledSessionState state, string poolKey, long deadline, CancellationToken token)
    {
        LinkedListNode<TaskCompletionSource> node;
        lock (state)
        {
            if (state.Waiters.Count == 0 && TryAcquireLocked(state, poolKey, out var available))
                return available;
            node = state.Waiters.AddLast(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        try
        {
            await node.Value.Task.WaitAsync(TimeSpan.FromMilliseconds(RemainingPoolWait(deadline)), token)
                .ConfigureAwait(false);
            lock (state)
            {
                token.ThrowIfCancellationRequested();
                if (state.Waiters.First != node || !TryAcquireLocked(state, poolKey, out var snapshot))
                    throw new InvalidOperationException("The pool signalled a waiter without available capacity.");
                return snapshot;
            }
        }
        catch (TimeoutException)
        {
            throw PoolTimeoutError();
        }
        finally
        {
            lock (state)
            {
                state.Waiters.Remove(node);
                if (state.Idle.Count != 0 || state.Total < _poolMaxSize)
                    state.SignalHead();
            }
        }
    }

    private NetezzaException PoolTimeoutError() => new(
        $"Connection pool timeout: no pooled session became available within {_poolTimeoutSeconds} seconds (MaxPoolSize={_poolMaxSize}).");

    private bool TryRentValidatedSync(string poolKey)
    {
        var state = GetPoolState(poolKey);
        long deadline = Environment.TickCount64 + _poolTimeoutSeconds * 1000L;
        while (true)
        {
            var pending = AcquireAsync(state, poolKey, deadline, CancellationToken.None);
            var snapshot = pending.IsCompletedSuccessfully ? pending.Result : pending.AsTask().GetAwaiter().GetResult();
            if (snapshot is null)
                return false; // Reserved a slot for a new physical session.

            if (!IsSnapshotUsable(snapshot))
            {
                ClosePooledSessionPhysical(snapshot);
                DecrementPoolTotal(poolKey);
                continue;
            }

            RestorePooledSession(snapshot, poolKey);
            try
            {
                Execute(_nzCommand, "SELECT 1");
                _state = ConnectionState.Open;
                return true;
            }
            catch (Exception)
            {
                DiscardCurrentSessionPhysical(poolKey);
                continue;
            }
        }
    }

    private async Task<bool> TryRentValidatedAsync(string poolKey, CancellationToken cancellationToken)
    {
        var state = GetPoolState(poolKey);
        long deadline = Environment.TickCount64 + _poolTimeoutSeconds * 1000L;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = await AcquireAsync(state, poolKey, deadline, cancellationToken).ConfigureAwait(false);
            if (snapshot is null)
                return false;

            if (!IsSnapshotUsable(snapshot))
            {
                ClosePooledSessionPhysical(snapshot);
                DecrementPoolTotal(poolKey);
                continue;
            }

            RestorePooledSession(snapshot, poolKey);
            try
            {
                await ExecuteAsync(_nzCommand, "SELECT 1", cancellationToken).ConfigureAwait(false);
                _state = ConnectionState.Open;
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                DiscardCurrentSessionPhysical(poolKey);
                throw;
            }
            catch (Exception)
            {
                DiscardCurrentSessionPhysical(poolKey);
                continue;
            }
        }
    }

    private bool IsSnapshotUsable(PooledSession snapshot)
    {
        if (!string.Equals(snapshot.Database, _database, StringComparison.Ordinal))
            return false;

        if (_poolIdleTimeoutSeconds > 0 && DateTime.UtcNow - snapshot.IdleSince > TimeSpan.FromSeconds(_poolIdleTimeoutSeconds))
            return false;

        if (_poolLifetimeSeconds > 0 && DateTime.UtcNow - snapshot.CreatedAt > TimeSpan.FromSeconds(_poolLifetimeSeconds))
            return false;

        return true;
    }

    private void PruneExpiredLocked(PooledSessionState state)
    {
        // Caller holds the lock; disposal happens inline because expiry is
        // rare and socket disposal is quick. Unusable snapshots (idle too
        // long) are closed and the total adjusted here.
        while (state.Idle.Count > 0)
        {
            var peek = state.Idle.Peek();
            bool idleExpired = _poolIdleTimeoutSeconds > 0
                && DateTime.UtcNow - peek.IdleSince > TimeSpan.FromSeconds(_poolIdleTimeoutSeconds);
            bool lifetimeExpired = _poolLifetimeSeconds > 0
                && DateTime.UtcNow - peek.CreatedAt > TimeSpan.FromSeconds(_poolLifetimeSeconds);
            if (!idleExpired && !lifetimeExpired)
                break;

            state.Idle.Pop();
            state.Total = Math.Max(0, state.Total - 1);
            ClosePooledSessionPhysical(peek);
        }
    }

    private void RestorePooledSession(PooledSession snapshot, string poolKey)
    {
        ReleaseTransientBuffers();

        _socket = snapshot.Socket;
        _stream = snapshot.Stream;
        _readBuffer = snapshot.ReadBuffer;
        Volatile.Write(ref _backendKeyData, snapshot.BackendKey);
        _serverVersion = snapshot.ServerVersion;
        _commandNumber = snapshot.CommandNumber;
        _protocolRowNumber = snapshot.ProtocolRowNumber;
        _currentProtocolRowNumber = snapshot.CurrentProtocolRowNumber;
        _protocolSyncPushback = snapshot.ProtocolSyncPushback;
        Interlocked.Increment(ref _sessionGeneration);
        _shouldReadByte = snapshot.ShouldReadByte;
        _lastResponse = snapshot.LastResponse;
        _tupdesc = snapshot.Tupdesc;
        _row = snapshot.Row;
        _variableFieldOffsets = snapshot.VariableFieldOffsets;
        _variableFieldOffsetCount = snapshot.VariableFieldOffsetCount;

        _error = null;
        _backendException = null;
        _commandInFlight = false;
        _messageInProgress = false;
        _protocolFaulted = false;
        Volatile.Write(ref _protocolReadUnavailable, 0);

        InTransaction = false;
        AutoCommit = true;
        _announcedClientType = snapshot.AnnouncedClientType;
        _lastKerberosAuthCode = snapshot.LastKerberosAuthCode;
        _nzCommand = (NzCommand)CreateDbCommand();
        ResetSessionStateTracking();
        CreatedAt = snapshot.CreatedAt;
        _state = ConnectionState.Open;

        if (_tmp_buffer.Length == 0)
            _tmp_buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(4096);

        _holdsPoolSession = true;
        _activePoolKey = poolKey;
    }

    private void DiscardCurrentSessionPhysical(string poolKey)
    {
        _holdsPoolSession = false;
        _activePoolKey = null;
        Interlocked.Exchange(ref _protocolReadUnavailable, 1);
        _commandInFlight = false;
        _messageInProgress = false;
        Volatile.Write(ref _backendKeyData, null);
        ClearActiveOperation();
        _readBuffer?.Dispose();
        _readBuffer = null;
        _stream?.Dispose();
        _stream = null!;
        _socket?.Dispose();
        _socket = null!;
        _nzCommand = null!;
        _state = ConnectionState.Closed;
        DecrementPoolTotal(poolKey);
    }

    private static void ClosePooledSessionPhysical(PooledSession session)
    {
        try { session.ReadBuffer?.Dispose(); } catch { /* best effort */ }
        try { session.Stream.Dispose(); } catch { /* best effort */ }
        try { session.Socket.Dispose(); } catch { /* best effort */ }
    }

    // ----- capture / return -----

    private bool TryCapturePooledSessionSync(out PooledSession? snapshot)
    {
        snapshot = null;
        if (!CanCapturePooledSession())
            return false;

        if (InTransaction)
        {
            try
            {
                Rollback();
            }
            catch
            {
                return false;
            }
        }

        return TrySnapshotAfterRollback(out snapshot);
    }

    private async Task<PooledSession?> TryCapturePooledSessionAsync()
    {
        if (!CanCapturePooledSession())
            return null;

        if (InTransaction)
        {
            try
            {
                await RollbackAsync().ConfigureAwait(false);
            }
            catch
            {
                return null;
            }
        }

        return TrySnapshotAfterRollback(out var snapshot) ? snapshot : null;
    }

    private bool CanCapturePooledSession()
    {
        return _holdsPoolSession
            && _state == ConnectionState.Open
            && _socket is not null
            && _stream is not null
            && !_protocolFaulted
            && !_cancelInProgress
            && _activeOperation is null
            && _pendingBulkData is null;
    }

    private bool TrySnapshotAfterRollback(out PooledSession? snapshot)
    {
        snapshot = null;
        if (_protocolFaulted || _sessionDirty || _txAborted || _cancelInProgress || _activeOperation is not null)
            return false;

        // Drop per-result memory first; the snapshot keeps only reusable
        // protocol buffers.
        ReleaseTransientBuffers();
        if (_row is not null)
            Array.Clear(_row);
        _nzCommand?.ReleaseResultStateForPooling();

        snapshot = new PooledSession
        {
            Socket = _socket,
            Stream = _stream,
            ReadBuffer = _readBuffer,
            BackendKey = Volatile.Read(ref _backendKeyData),
            ServerVersion = _serverVersion,
            CommandNumber = _commandNumber,
            ProtocolRowNumber = _protocolRowNumber,
            CurrentProtocolRowNumber = _currentProtocolRowNumber,
            ProtocolSyncPushback = _protocolSyncPushback,
            SessionGeneration = _sessionGeneration,
            ShouldReadByte = _shouldReadByte,
            LastResponse = _lastResponse,
            Tupdesc = _tupdesc,
            Row = _row,
            VariableFieldOffsets = _variableFieldOffsets,
            VariableFieldOffsetCount = _variableFieldOffsetCount,
            Database = _database,
            CreatedAt = CreatedAt,
            AnnouncedClientType = _announcedClientType,
            LastKerberosAuthCode = _lastKerberosAuthCode,
            IdleSince = DateTime.UtcNow,
        };
        return true;
    }

    private bool CaptureAndPushPooledSessionSync()
    {
        if (!TryCapturePooledSessionSync(out var snapshot) || snapshot is null)
            return false;

        PushCapturedSession(snapshot);
        return true;
    }

    private async Task<bool> CaptureAndPushPooledSessionAsync()
    {
        var snapshot = await TryCapturePooledSessionAsync().ConfigureAwait(false);
        if (snapshot is null)
            return false;

        PushCapturedSession(snapshot);
        return true;
    }

    private void PushCapturedSession(PooledSession snapshot)
    {
        string poolKey = _activePoolKey!;
        ClearActiveOperation();
        Volatile.Write(ref _backendKeyData, null);
        _socket = null!;
        _stream = null!;
        _readBuffer = null;
        _nzCommand = null!;
        _state = ConnectionState.Closed;
        _holdsPoolSession = false;
        _activePoolKey = null;
        _commandInFlight = false;
        _messageInProgress = false;
        Interlocked.Exchange(ref _protocolReadUnavailable, 1);

        if (_tmp_buffer.Length > 0)
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(_tmp_buffer);
            _tmp_buffer = [];
        }

        var state = GetPoolState(poolKey);
        lock (state)
        {
            snapshot.IdleSince = DateTime.UtcNow;
            state.Idle.Push(snapshot);
            state.SignalHead();
        }
    }
}
