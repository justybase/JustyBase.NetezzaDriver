using System.Collections;
using System.Collections.ObjectModel;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace JustyBase.NetezzaDriver;

// CA2201: DbDataReader's contract specifies IndexOutOfRangeException for a bad
// ordinal / unknown column name (see DbDataReader.GetOrdinal), so throwing it
// here is deliberate even though the runtime reserves the type for itself.
/// <summary>Streaming ADO.NET reader over the Netezza wire protocol. Supports synchronous and asynchronous row advancement, typed getters and lazy column decoding.</summary>
[SuppressMessage("Reliability", "CA2201", Justification = "ADO.NET contract requires IndexOutOfRangeException for invalid ordinals and unknown column names.")]
public sealed class NzDataReader : DbDataReader, IDbColumnSchemaGenerator
{
    private readonly NzCommand _nzCommand;
    private readonly NzConnection _nzConnection;

    internal NzConnection OwningConnection => _nzConnection;

    private bool _opened = true;
    private bool _needsToBeNextResultCalled;
    private bool _hasRows;
    private bool _disposed;
    private readonly bool _singleRow;
    private bool _singleRowFirstRowReturned;
    private readonly int _sessionGeneration;
    private readonly long _executionId;
    private bool _closeConnection;
    private OperationLease? _lease;

    internal void AttachLease(OperationLease lease)
    {
        // Transfer connection ownership only after ExecuteReader succeeded.
        _closeConnection = (_nzCommand.RequestedBehavior & CommandBehavior.CloseConnection) != 0;
        _lease = lease;
        if (!_opened)
            FinishReading();
    }

    private void FinishReading()
    {
        StopTimeoutScope();
        // Keep exclusive access until Close when the reader owns the connection.
        if (!_closeConnection)
            Interlocked.Exchange(ref _lease, null)?.Dispose();
    }

    private bool FinishClose()
    {
        _opened = false;
        DisposeTimeoutScope();
        Interlocked.Exchange(ref _lease, null)?.Dispose();
        bool close = _closeConnection;
        _closeConnection = false;
        return close && _sessionGeneration == _nzConnection.SessionGeneration;
    }

    private DataTable? _schemaTable;
    private ReadOnlyCollection<DbColumn>? _columnSchema;

    private CommandTimeoutScope? _timeoutScope;

    internal bool TimedOut => _timeoutScope?.TimedOut == true;

    internal void AttachTimeoutScope(CommandTimeoutScope timeoutScope)
    {
        _timeoutScope?.Dispose();
        _timeoutScope = timeoutScope;
    }

    private void StopTimeoutScope()
    {
        _timeoutScope?.Stop();
    }

    private void DisposeTimeoutScope()
    {
        Interlocked.Exchange(ref _timeoutScope, null)?.Dispose();
    }

    // Encoded-byte cache for repeated chunked GetBytes on the same string value.
    private string? _getBytesCacheSource;
    private byte[]? _getBytesCache;
    private int _getBytesCacheLength;

    private void ReleaseGetBytesCache()
    {
        var cache = _getBytesCache;
        if (cache is not null)
        {
            _getBytesCache = null;
            _getBytesCacheSource = null;
            _getBytesCacheLength = 0;
            System.Buffers.ArrayPool<byte>.Shared.Return(cache);
        }
    }

    /// <summary>Wraps an executed command and exposes its result set.</summary>
    public NzDataReader(NzCommand nzCommand) : this(nzCommand, initializeReader: true)
    {
    }

    private NzDataReader(NzCommand nzCommand, bool initializeReader)
    {
        _nzCommand = nzCommand ?? throw new ArgumentNullException(nameof(nzCommand));
        _nzConnection = nzCommand.Connection as NzConnection ?? throw new ArgumentNullException(nameof(nzCommand), "The command is not associated with an NzConnection.");
        _sessionGeneration = _nzConnection.SessionGeneration;
        _executionId = _nzConnection.ExecutionId;
        _singleRow = (nzCommand.RequestedBehavior & CommandBehavior.SingleRow) != 0;

        if (initializeReader)
        {
            InitializeReader();
        }
    }

    internal static NzDataReader CreateForTests(NzCommand nzCommand, int fieldCount = 1)
    {
        if (fieldCount > 0 && nzCommand.NewPreparedStatement?.Description is null)
        {
            var description = new RowDescriptionMessage(fieldCount);
            for (int i = 0; i < fieldCount; i++)
            {
                description[i] = new FieldDescription
                {
                    Name = $"column{i + 1}",
                    TypeOID = 25,
                    TypeSize = -1,
                    TypeModifier = -1,
                };
            }
            nzCommand.NewPreparedStatement = new PreparedStatement { Description = description };
        }

        return new(nzCommand, initializeReader: false);
    }

    internal static async Task<NzDataReader> CreateAsync(NzCommand nzCommand, CancellationToken cancellationToken = default)
    {
        var reader = new NzDataReader(nzCommand, initializeReader: false);
        await reader.InitializeReaderAsync(cancellationToken).ConfigureAwait(false);
        return reader;
    }

    private void InitializeReader()
    {
        while (_opened = _nzConnection.DoNextStep(_nzCommand))
        {
            if (_nzConnection.NewRowDescriptionReceived())
            {
                CheckIfRowsAreAvailable();
                break;
            }
        }

        if (!_opened)
        {
            StopTimeoutScope();
        }
    }


    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override bool Read()
    {
        // Fast path for common case
        if (IsClosed || _needsToBeNextResultCalled)
        {
            return false;
        }

        // SingleRow: the caller only wants the first row. The backend still
        // sends the rest, so drain them via the discard path (no decode)
        // before reporting no more rows. This keeps protocol sync for reuse.
        if (_singleRow && _singleRowFirstRowReturned)
        {
            DrainRemainingDiscardingRows();
            FinishReading();
            return false;
        }

        try
        {
            while (_opened = _nzConnection.DoNextStep(_nzCommand))
            {
                if (_nzConnection.NewRowReceived())
                {
                    if (_singleRow)
                        _singleRowFirstRowReturned = true;
                    return true;
                }
                if (_nzConnection.NewRowDescriptionReceived())
                {
                    CheckIfRowsAreAvailable();
                    _needsToBeNextResultCalled = true;
                    return false;
                }
            }
            return false;//final stop!
        }
        catch (NetezzaException ex) when (ex.SqlState == "22021")
        {
            // Strict-decode failure: the rest of the answer was drained by
            // the connection, so this reader is finished (errored).
            _opened = false;
            throw;
        }
        catch (NetezzaException) when (TimedOut)
        {
            throw new NetezzaException("Command timeout");
        }
        finally
        {
            if (!_opened)
            {
                FinishReading();
            }
        }
    }

    private void DrainRemainingDiscardingRows()
    {
        try
        {
            while (_opened = _nzConnection.DoNextStepDiscardingRows(_nzCommand))
            {
            }
        }
        catch (NetezzaException)
        {
            _opened = false;
        }
    }

    private async ValueTask DrainRemainingDiscardingRowsAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (_opened = await _nzConnection.DoNextStepDiscardingRowsAsync(_nzCommand, cancellationToken).ConfigureAwait(false))
            {
            }
        }
        catch (NetezzaException)
        {
            _opened = false;
        }
    }

    /// <inheritdoc/>
    public override Task<bool> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsClosed || _needsToBeNextResultCalled)
        {
            return Task.FromResult(false);
        }

        // While a large result set is arriving, most row messages are already
        // in the application read buffer. Parse those synchronously instead of
        // running the async state machine chain (DoNextStepAsync ->
        // ReadNextResponseByteAsync -> ReadByteAsync -> EnsureAsync) per row.
        // Only row messages take this path; control messages and result-set
        // boundaries stay on the asynchronous path.
        if ((!_singleRow || !_singleRowFirstRowReturned) &&
            _nzConnection.TryPeekBufferedMessage(out byte messageType, out bool complete) &&
            complete &&
            (messageType == (byte)BackendMessageCode.RowStandard ||
             messageType == (byte)BackendMessageCode.DataRow))
        {
            try
            {
                bool? result = TryReadBuffered();
                if (result.HasValue)
                {
                    if (!_opened)
                    {
                        FinishReading();
                    }
                    return Task.FromResult(result.Value);
                }
            }
            catch (NetezzaException ex) when (ex.SqlState == "22021")
            {
                _opened = false;
                FinishReading();
                return Task.FromException<bool>(ex);
            }
            catch (NetezzaException) when (TimedOut)
            {
                return Task.FromException<bool>(new NetezzaException("Command timeout"));
            }
            catch (Exception ex)
            {
                return Task.FromException<bool>(ex);
            }
        }

        // ReadAsyncCore is a plain (non-async) method returning a ValueTask;
        // awaiting its AsTask() already completes synchronously when the
        // underlying work finished synchronously, so no special case is needed.
        return ReadAsyncCoreWithCancellationAsync(cancellationToken);
    }

    private async Task<bool> ReadAsyncCoreWithCancellationAsync(CancellationToken cancellationToken)
    {
        var timeoutToken = _timeoutScope?.Token ?? default;
        CancellationTokenSource? linkedSource = null;
        var readToken = cancellationToken;
        if (timeoutToken.CanBeCanceled)
        {
            if (cancellationToken.CanBeCanceled)
            {
                linkedSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutToken);
                readToken = linkedSource.Token;
            }
            else
            {
                readToken = timeoutToken;
            }
        }

        try
        {
            return await ReadAsyncCore(readToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_executionId != _nzConnection.ExecutionId)
        {
            _opened = false;
            throw;
        }
        catch (OperationCanceledException) when (TimedOut && !cancellationToken.IsCancellationRequested)
        {
            _opened = false;
            await _nzConnection.HandleReaderTimeoutAsync(_nzCommand).ConfigureAwait(false);
            throw new NetezzaException("Command timeout");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _opened = false;
            await _nzConnection.HandleUserCancellationAsync(_nzCommand).ConfigureAwait(false);
            throw;
        }
        catch (NetezzaException ex) when (ex.SqlState == "22021")
        {
            _opened = false;
            throw;
        }
        catch (NetezzaException) when (TimedOut)
        {
            throw new NetezzaException("Command timeout");
        }
        finally
        {
            linkedSource?.Dispose();
            if (!_opened)
            {
                FinishReading();
            }
        }
    }

    /// <summary>
    /// Synchronous continuation for <see cref="ReadAsync"/> when the complete
    /// next message is already buffered. Returns <c>null</c> when the buffer
    /// runs out or a result-set boundary is reached, in which case the caller
    /// resumes with the asynchronous path.
    /// </summary>
    private bool? TryReadBuffered()
    {
        _opened = _nzConnection.DoNextStep(_nzCommand);
        if (!_opened)
        {
            return false;
        }

        if (_nzConnection.NewRowReceived())
        {
            if (_singleRow)
            {
                _singleRowFirstRowReturned = true;
            }
            return true;
        }

        // The caller only enters for a complete RowStandard/DataRow message;
        // fall back to the async path if the parser disagrees.
        return null;
    }

    private async ValueTask<bool> ReadAsyncCore(CancellationToken cancellationToken)
    {
        if (_singleRow && _singleRowFirstRowReturned)
        {
            await DrainRemainingDiscardingRowsAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }

        while (_opened = await _nzConnection.DoNextStepAsync(_nzCommand, cancellationToken).ConfigureAwait(false))
        {
            if (_nzConnection.NewRowReceived())
            {
                if (_singleRow)
                    _singleRowFirstRowReturned = true;
                return true;
            }
            if (_nzConnection.NewRowDescriptionReceived())
            {
                await CheckIfRowsAreAvailableAsync(cancellationToken).ConfigureAwait(false);
                _needsToBeNextResultCalled = true;
                return false;
            }
        }
        return false;
    }

    /// <inheritdoc/>
    public override void Close()
    {
        try
        {
            if (!IsClosed && !_nzConnection.AnswerComplete)
            {
                base.Close();
                // Fast drain: skip undecodable row payloads, still process
                // CommandComplete/ReadyForQuery so the connection stays reusable.
                DrainRemainingDiscardingRows();
            }
        }
        finally
        {
            if (FinishClose())
                _nzConnection.Close();
        }
    }

    private async Task InitializeReaderAsync(CancellationToken cancellationToken = default)
    {
        while (_opened = await _nzConnection.DoNextStepAsync(_nzCommand, cancellationToken).ConfigureAwait(false))
        {
            if (_nzConnection.NewRowDescriptionReceived())
            {
                await CheckIfRowsAreAvailableAsync(cancellationToken).ConfigureAwait(false);
                break;
            }
        }

        if (!_opened)
        {
            StopTimeoutScope();
        }
    }

    private async Task CloseAsyncCore(CancellationToken cancellationToken)
    {
        try
        {
            if (!IsClosed && !_nzConnection.AnswerComplete)
            {
                base.Close();
                await DrainRemainingDiscardingRowsAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            if (FinishClose())
                await _nzConnection.CloseAsync().ConfigureAwait(false);
        }
    }

    internal Task CloseAsync(CancellationToken cancellationToken)
        => CloseAsyncCore(cancellationToken);

    /// <inheritdoc/>
    public override Task CloseAsync()
        => CloseAsyncCore(CancellationToken.None);

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (!_disposed && disposing)
        {
            Close();
            ReleaseGetBytesCache();
            _disposed = true;
        }
        base.Dispose(disposing);
    }

    /// <inheritdoc/>
    public override async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            await CloseAsyncCore(CancellationToken.None).ConfigureAwait(false);
            ReleaseGetBytesCache();
            _disposed = true;
        }
        await base.DisposeAsync().ConfigureAwait(false);
    }


    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfDisposed()
    {
        if (_disposed) ThrowObjectDisposedException();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowObjectDisposedException() =>
        throw new ObjectDisposedException(nameof(NzDataReader));


    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ValidateOrdinal(int ordinal)
    {
        if (_executionId != _nzConnection.ExecutionId) ThrowCannotRead();
        if ((uint)ordinal >= (uint)FieldCount)
        {
            ThrowOrdinalOutOfRange(ordinal);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowOrdinalOutOfRange(int ordinal) =>
    throw new IndexOutOfRangeException($"Ordinal {ordinal} is out of range. Valid range is 0 to {FieldCount - 1}");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ValidateCanRead()
    {
        if (IsClosed) ThrowCannotRead();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowCannotRead() =>
     throw new InvalidOperationException("Reader is closed or disposed");


    /// <inheritdoc/>
    public override object this[int ordinal]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            ValidateOrdinal(ordinal);
            return GetValue(ordinal);
        }
    }

    /// <inheritdoc/>
    public override object this[string name]
    {
        get
        {
            ThrowIfDisposed();
            if (string.IsNullOrEmpty(name))
                throw new ArgumentException("Column name cannot be null or empty", nameof(name));

            var idx = _nzCommand?.NewPreparedStatement?.Description?.FieldIndex(name);
            if (idx is int index)
            {
                return GetValue(index);
            }
            throw new IndexOutOfRangeException($"Column '{name}' not found");
        }
    }


    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowColumnNotFound(string name) =>
    throw new IndexOutOfRangeException($"Column '{name}' not found");



    /// <inheritdoc/>
    public override int Depth => 0; // Netezza doesn't support nested results

    /// <inheritdoc/>
    public override int FieldCount => _nzCommand.FieldCount;

    /// <inheritdoc/>
    public override bool HasRows => _hasRows;

    /// <inheritdoc/>
    public override bool IsClosed => !_opened || _disposed || _executionId != _nzConnection.ExecutionId;

    /// <inheritdoc/>
    public override int RecordsAffected => _nzCommand._recordsAffected;


    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override bool GetBoolean(int ordinal)
    {
        ValidateOrdinal(ordinal);
        ref readonly var rw = ref _nzCommand.GetValue(ordinal);
        if (rw.typeCode == TypeCodeEx.DBNull || rw.typeCode == TypeCodeEx.Empty)
            throw new InvalidCastException($"Cannot cast DBNull to bool for column {ordinal}");
        if (rw.typeCode != TypeCodeEx.Boolean)
            throw new InvalidCastException($"Cannot cast column {ordinal} of type {rw.typeCode} to bool");
        return rw.boolValue;
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override byte GetByte(int ordinal)
    {
        ValidateOrdinal(ordinal);
        ref readonly var rw = ref _nzCommand.GetValue(ordinal);
        if (rw.typeCode == TypeCodeEx.DBNull || rw.typeCode == TypeCodeEx.Empty)
            throw new InvalidCastException($"Cannot cast DBNull to by for column {ordinal}");
        if (rw.typeCode != TypeCodeEx.Byte)
            throw new InvalidCastException($"Cannot cast column {ordinal} of type {rw.typeCode} to byte");
        return rw.byteValue;
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override char GetChar(int ordinal)
    {
        ValidateOrdinal(ordinal);
        ref readonly var rw = ref _nzCommand.GetValue(ordinal);
        if (rw.typeCode == TypeCodeEx.DBNull || rw.typeCode == TypeCodeEx.Empty)
            throw new InvalidCastException($"Cannot cast DBNull to char for column {ordinal}");
        if (rw.typeCode != TypeCodeEx.Char)
            throw new InvalidCastException($"Cannot cast column {ordinal} of type {rw.typeCode} to char");
        return rw.charValue;
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override DateTime GetDateTime(int ordinal)
    {
        ValidateOrdinal(ordinal);
        ref readonly var rw = ref _nzCommand.GetValue(ordinal);
        if (rw.typeCode == TypeCodeEx.DBNull || rw.typeCode == TypeCodeEx.Empty)
            throw new InvalidCastException($"Cannot cast DBNull to DateTime for column {ordinal}");
        if (rw.typeCode != TypeCodeEx.DateTime)
            throw new InvalidCastException($"Cannot cast column {ordinal} of type {rw.typeCode} to datetime");
        return rw.dateTimeValue;
    }


    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override decimal GetDecimal(int ordinal)
    {
        ValidateOrdinal(ordinal);
        ref readonly var rw = ref _nzCommand.GetValue(ordinal);
        if (rw.typeCode == TypeCodeEx.DBNull || rw.typeCode == TypeCodeEx.Empty)
            throw new InvalidCastException($"Cannot cast DBNull to decimal for column {ordinal}");
        // Wide NUMERIC (precision 29-38) values are decoded as exact text so
        // nothing is ever silently rounded. Reading one as decimal must fail
        // loudly with the range SQLSTATE instead of returning a rounded
        // value; use GetSqlDecimal, GetBigInteger or GetString for the exact
        // value.
        if (rw.typeCode == TypeCodeEx.String && IsNumericColumn(ordinal))
        {
            throw new NetezzaException(
                $"Column {ordinal} holds a NUMERIC value that exceeds System.Decimal precision and cannot be read exactly as decimal; use GetSqlDecimal, GetBigInteger or GetString.",
                "22003");
        }
        if (rw.typeCode != TypeCodeEx.Decimal)
            throw new InvalidCastException($"Cannot cast column {ordinal} of type {rw.typeCode} to decimal");
        return rw.decimalValue;
    }

    /// <summary>
    /// Reads a NUMERIC column exactly as <see cref="SqlDecimal"/>, including
    /// precision 29–38 values that <see cref="decimal"/> cannot hold. A SQL
    /// NULL yields <see cref="SqlDecimal.Null"/>, as in SqlClient.
    /// </summary>
    public SqlDecimal GetSqlDecimal(int ordinal)
    {
        ValidateOrdinal(ordinal);
        ref readonly var rw = ref _nzCommand.GetValue(ordinal);
        if (rw.typeCode == TypeCodeEx.DBNull || rw.typeCode == TypeCodeEx.Empty)
            return SqlDecimal.Null;
        return ToSqlDecimal(rw, ordinal);
    }

    /// <summary>
    /// Reads an integral column exactly as <see cref="BigInteger"/>, for
    /// NUMERIC values with no fraction that exceed <see cref="long"/> range.
    /// </summary>
    public BigInteger GetBigInteger(int ordinal)
    {
        ValidateOrdinal(ordinal);
        ref readonly var rw = ref _nzCommand.GetValue(ordinal);
        if (rw.typeCode == TypeCodeEx.DBNull || rw.typeCode == TypeCodeEx.Empty)
            throw new InvalidCastException($"Cannot cast DBNull to BigInteger for column {ordinal}");
        return ToBigInteger(rw, ordinal);
    }

    private bool IsNumericColumn(int ordinal)
    {
        uint oid = _nzCommand.NewPreparedStatement?.Description?[ordinal].TypeOID ?? 0;
        // 1700 is the PostgreSQL NUMERIC OID used by RowDescriptionMessage;
        // NzTypeNumeric (7) is the DBOS tuple type code for completeness.
        return oid == 1700 || oid == NzConnection.NzTypeNumeric;
    }

    private static SqlDecimal ToSqlDecimal(in RowValue rw, int ordinal)
    {
        switch (rw.typeCode)
        {
            case TypeCodeEx.Decimal:
                return new SqlDecimal(rw.decimalValue);
            case TypeCodeEx.Int16:
                return new SqlDecimal(rw.int16Value);
            case TypeCodeEx.Int32:
                return new SqlDecimal(rw.int32Value);
            case TypeCodeEx.Int64:
                return new SqlDecimal(rw.int64Value);
            case TypeCodeEx.Single:
                return new SqlDecimal(rw.singleValue);
            case TypeCodeEx.Double:
                return new SqlDecimal(rw.doubleValue);
            case TypeCodeEx.String:
                return ParseSqlDecimal(rw.stringValue, ordinal);
            default:
                throw new InvalidCastException($"Cannot cast column {ordinal} of type {rw.typeCode} to SqlDecimal");
        }
    }

    private static SqlDecimal ParseSqlDecimal(string? text, int ordinal)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new NetezzaException($"Column {ordinal} does not contain a valid number.", "22P02");

        // SqlDecimal holds at most 38 significant digits; NPS NUMERIC(38)
        // already guarantees that bound, but a computed text value might not.
        int significantDigits = CountSignificantDigits(text);
        if (significantDigits > 38)
        {
            throw new NetezzaException(
                $"Column {ordinal} holds a number with more than 38 significant digits, outside NUMERIC(38) range.",
                "22003");
        }

        try
        {
            return SqlDecimal.Parse(text.Trim());
        }
        catch (OverflowException ex)
        {
            throw new NetezzaException($"Column {ordinal} holds a number outside SqlDecimal range.", "22003", ex);
        }
        catch (FormatException ex)
        {
            throw new NetezzaException($"Column {ordinal} does not contain a valid number.", "22P02", ex);
        }
    }

    private static BigInteger ToBigInteger(in RowValue rw, int ordinal)
    {
        switch (rw.typeCode)
        {
            case TypeCodeEx.Int16:
                return new BigInteger(rw.int16Value);
            case TypeCodeEx.Int32:
                return new BigInteger(rw.int32Value);
            case TypeCodeEx.Int64:
                return new BigInteger(rw.int64Value);
            case TypeCodeEx.UInt16:
                return new BigInteger(rw.uint16Value);
            case TypeCodeEx.UInt32:
                return new BigInteger(rw.uint32Value);
            case TypeCodeEx.UInt64:
                return new BigInteger(rw.uint64Value);
            case TypeCodeEx.Byte:
                return new BigInteger(rw.byteValue);
            case TypeCodeEx.SByte:
                return new BigInteger(rw.sbyteValue);
            case TypeCodeEx.Decimal:
                return DemandIntegral(rw.decimalValue, ordinal);
            case TypeCodeEx.String:
                if (BigInteger.TryParse((rw.stringValue ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                    return parsed;
                throw new NetezzaException(
                    $"Column {ordinal} does not contain an integer value that BigInteger can read exactly (a fraction cannot be read as BigInteger; use GetSqlDecimal or GetString).",
                    "22P02");
            default:
                throw new InvalidCastException($"Cannot cast column {ordinal} of type {rw.typeCode} to BigInteger");
        }
    }

    private static BigInteger DemandIntegral(decimal value, int ordinal)
    {
        try
        {
            return (BigInteger)value;
        }
        catch (OverflowException ex)
        {
            throw new NetezzaException($"Column {ordinal} holds a fractional value that cannot be read as BigInteger; use GetSqlDecimal or GetDecimal.", "22P02", ex);
        }
    }

    private static int CountSignificantDigits(string text)
    {
        int count = 0;
        bool significant = false;
        foreach (char c in text)
        {
            if (c is >= '1' and <= '9')
            {
                significant = true;
                count++;
            }
            else if (c == '0' && significant)
            {
                count++;
            }
        }

        return count;
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override double GetDouble(int ordinal)
    {
        ValidateOrdinal(ordinal);
        ref readonly var rw = ref _nzCommand.GetValue(ordinal);
        if (rw.typeCode == TypeCodeEx.DBNull || rw.typeCode == TypeCodeEx.Empty)
            throw new InvalidCastException($"Cannot cast DBNull to double for column {ordinal}");
        if (rw.typeCode != TypeCodeEx.Double)
            throw new InvalidCastException($"Cannot cast column {ordinal} of type {rw.typeCode} to double");
        return rw.doubleValue;
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override float GetFloat(int ordinal)
    {
        ValidateOrdinal(ordinal);
        ref readonly var rw = ref _nzCommand.GetValue(ordinal);
        if (rw.typeCode == TypeCodeEx.DBNull || rw.typeCode == TypeCodeEx.Empty)
            throw new InvalidCastException($"Cannot cast DBNull to float for column {ordinal}");
        if (rw.typeCode != TypeCodeEx.Single)
            throw new InvalidCastException($"Cannot cast column {ordinal} of type {rw.typeCode} to float");
        return rw.singleValue;
    }


    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override short GetInt16(int ordinal)
    {
        ValidateOrdinal(ordinal);
        ref readonly var rw = ref _nzCommand.GetValue(ordinal);
        if (rw.typeCode == TypeCodeEx.DBNull || rw.typeCode == TypeCodeEx.Empty)
            throw new InvalidCastException($"Cannot cast DBNull to Int16 for column {ordinal}");
        if (rw.typeCode != TypeCodeEx.Int16)
            throw new InvalidCastException($"Cannot cast column {ordinal} of type {rw.typeCode} to Int16");
        return rw.int16Value;
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override int GetInt32(int ordinal)
    {
        ValidateOrdinal(ordinal);
        ref readonly var rw = ref _nzCommand.GetValue(ordinal);
        if (rw.typeCode == TypeCodeEx.DBNull || rw.typeCode == TypeCodeEx.Empty)
            throw new InvalidCastException($"Cannot cast DBNull to Int32 for column {ordinal}");
        if (rw.typeCode != TypeCodeEx.Int32)
            throw new InvalidCastException($"Cannot cast column {ordinal} of type {rw.typeCode} to Int32");
        return rw.int32Value;
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override long GetInt64(int ordinal)
    {
        ValidateOrdinal(ordinal);
        ref readonly var rw = ref _nzCommand.GetValue(ordinal);
        if (rw.typeCode == TypeCodeEx.DBNull || rw.typeCode == TypeCodeEx.Empty)
            throw new InvalidCastException($"Cannot cast DBNull to Int64 for column {ordinal}");
        if (rw.typeCode != TypeCodeEx.Int64)
            throw new InvalidCastException($"Cannot cast column {ordinal} of type {rw.typeCode} to Int64");
        return rw.int64Value;
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override string GetString(int ordinal)
    {
        ValidateOrdinal(ordinal);
        ref readonly var rw = ref _nzCommand.GetValue(ordinal);
        if (rw.typeCode == TypeCodeEx.DBNull || rw.typeCode == TypeCodeEx.Empty)
            throw new InvalidCastException($"Cannot cast DBNull to string for column {ordinal}");
        if (rw.typeCode != TypeCodeEx.String)
            throw new InvalidCastException($"Cannot cast column {ordinal} of type {rw.typeCode} to string");
        return rw.stringValue ?? string.Empty;
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override object GetValue(int ordinal)
    {
        if (_disposed || !_opened) ThrowCannotRead();
        ValidateOrdinal(ordinal);
        return _nzCommand.GetValue(ordinal).GetValue();
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override bool IsDBNull(int ordinal)
    {
        if (_disposed || !_opened) ThrowCannotRead();
        ValidateOrdinal(ordinal);
        return _nzCommand.IsDBNullFast(ordinal);
    }

    /// <inheritdoc/>
    public override int GetValues(object[] values)
    {
        ArgumentNullException.ThrowIfNull(values);

        ValidateCanRead();

        int copyCount = Math.Min(FieldCount, values.Length);
        ref object valuesRef = ref MemoryMarshal.GetArrayDataReference(values);

        for (int i = 0; i < copyCount; i++)
        {
            // State and ordinal range were checked once above. Keep lazy decoding.
            Unsafe.Add(ref valuesRef, i) = _nzCommand.GetValue(i).GetValue();
        }

        return copyCount;
    }

    /// <inheritdoc/>
    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length)
    {
        if (_disposed || !_opened) ThrowCannotRead();
        ValidateOrdinal(ordinal);

        ArgumentOutOfRangeException.ThrowIfNegative(dataOffset, nameof(dataOffset));
        if (buffer != null) ArgumentOutOfRangeException.ThrowIfNegative(bufferOffset, nameof(bufferOffset));
        ArgumentOutOfRangeException.ThrowIfNegative(length, nameof(length));

        ref readonly var rw = ref _nzCommand.GetValue(ordinal);
        if (rw.typeCode == TypeCodeEx.DBNull || rw.typeCode == TypeCodeEx.Empty)
            return 0;

        // Fast path for the overwhelmingly common string representation.
        // Avoids boxing via GetValue(). Zero temp allocation when the whole
        // value fits in the caller's buffer; pooled temp otherwise with
        // byte-exact slicing semantics preserved.
        if (rw.typeCode == TypeCodeEx.String)
        {
            string text = rw.stringValue ?? string.Empty;
            var encoding = NzConnectionHelpers.ClientEncoding;

            if (buffer is null)
                return encoding.GetByteCount(text);

            ArgumentOutOfRangeException.ThrowIfGreaterThan(bufferOffset, buffer.Length, nameof(bufferOffset));
            if (length > buffer.Length - bufferOffset)
                throw new ArgumentException("The sum of bufferOffset and length is larger than the buffer size.");

            // On a cache hit, reuse the byte count too; this keeps repeated
            // chunked reads from rescanning the whole string per chunk.
            bool cacheHit = ReferenceEquals(_getBytesCacheSource, text) && _getBytesCache is not null;
            int totalBytes = cacheHit ? _getBytesCacheLength : encoding.GetByteCount(text);
            if (dataOffset >= totalBytes)
                return 0;

            // Zero-alloc direct encode only when dataOffset==0 and the whole
            // value fits. This is the common full-read case and is byte-exact.
            if (dataOffset == 0 && length >= totalBytes)
            {
                return encoding.GetBytes(text.AsSpan(), buffer.AsSpan(bufferOffset, totalBytes));
            }

            // Chunked / offset reads: encode once into a pooled buffer and
            // slice bytes exactly (preserves legacy mid-char split semantics).
            // The encoded bytes are cached for the same string value so a value
            // read in many chunks is encoded once instead of once per chunk.
            if (!cacheHit)
            {
                if (_getBytesCache is null || _getBytesCache.Length < totalBytes)
                {
                    if (_getBytesCache is not null)
                        System.Buffers.ArrayPool<byte>.Shared.Return(_getBytesCache);
                    _getBytesCache = System.Buffers.ArrayPool<byte>.Shared.Rent(totalBytes);
                }
                _getBytesCacheLength = encoding.GetBytes(text.AsSpan(), _getBytesCache.AsSpan(0, totalBytes));
                _getBytesCacheSource = text;
            }

            int availInner = _getBytesCacheLength - (int)dataOffset;
            if (availInner <= 0)
                return 0;
            int copyInner = Math.Min(length, availInner);
            _getBytesCache.AsSpan((int)dataOffset, copyInner).CopyTo(buffer.AsSpan(bufferOffset, copyInner));
            return copyInner;
        }

        // Non-string: preserve legacy semantics (byte[] branch is currently dead
        // because RowValue never stores byte[], but keep it for compat).
        var value = rw.GetValue();
        if (value is DBNull)
            return 0;

        byte[] source = value switch
        {
            byte[] data => data,
            string text => NzConnectionHelpers.ClientEncoding.GetBytes(text),
            _ => throw new InvalidCastException($"Cannot cast column {ordinal} value of type '{value.GetType().Name}' to bytes")
        };

        if (buffer is null)
        {
            return source.Length;
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(bufferOffset, buffer.Length, nameof(bufferOffset));

        if (length > buffer.Length - bufferOffset)
        {
            throw new ArgumentException("The sum of bufferOffset and length is larger than the buffer size.");
        }

        if (dataOffset >= source.Length)
        {
            return 0;
        }

        int available = source.Length - (int)dataOffset;
        int toCopy = Math.Min(length, available);
        source.AsSpan((int)dataOffset, toCopy).CopyTo(buffer.AsSpan(bufferOffset, toCopy));
        return toCopy;
    }

    /// <inheritdoc/>
    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length)
    {
        if (_disposed || !_opened) ThrowCannotRead();
        ValidateOrdinal(ordinal);

        ArgumentOutOfRangeException.ThrowIfNegative(dataOffset, nameof(dataOffset));
        if (buffer != null) ArgumentOutOfRangeException.ThrowIfNegative(bufferOffset, nameof(bufferOffset));
        ArgumentOutOfRangeException.ThrowIfNegative(length, nameof(length));

        ref readonly var rw = ref _nzCommand.GetValue(ordinal);
        if (rw.typeCode == TypeCodeEx.DBNull || rw.typeCode == TypeCodeEx.Empty)
            return 0;

        // Fast path: string stored inline, no boxing, no intermediate.
        if (rw.typeCode == TypeCodeEx.String)
        {
            string text = rw.stringValue ?? string.Empty;
            if (buffer is null)
                return text.Length;
            ArgumentOutOfRangeException.ThrowIfGreaterThan(bufferOffset, buffer.Length, nameof(bufferOffset));
            if (length > buffer.Length - bufferOffset)
                throw new ArgumentException("The sum of bufferOffset and length is larger than the buffer size.");
            if (dataOffset >= text.Length)
                return 0;
            int availStr = text.Length - (int)dataOffset;
            int copyStr = Math.Min(length, availStr);
            text.AsSpan((int)dataOffset, copyStr).CopyTo(buffer.AsSpan(bufferOffset, copyStr));
            return copyStr;
        }

        // Typed ToString without boxing the value first (one string alloc,
        // unavoidable to represent numerics/dates as chars).
        string source = rw.typeCode switch
        {
            TypeCodeEx.Boolean => rw.boolValue.ToString(),
            TypeCodeEx.Char => rw.charValue.ToString(),
            TypeCodeEx.SByte => rw.sbyteValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
            TypeCodeEx.Byte => rw.byteValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
            TypeCodeEx.Int16 => rw.int16Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            TypeCodeEx.UInt16 => rw.uint16Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            TypeCodeEx.Int32 => rw.int32Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            TypeCodeEx.UInt32 => rw.uint32Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            TypeCodeEx.Int64 => rw.int64Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            TypeCodeEx.UInt64 => rw.uint64Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            TypeCodeEx.Single => rw.singleValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
            TypeCodeEx.Double => rw.doubleValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
            TypeCodeEx.Decimal => rw.decimalValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
            TypeCodeEx.DateTime => rw.dateTimeValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
            TypeCodeEx.TimeSpan => rw.timeSpanValue.ToString(),
            TypeCodeEx.Object => rw.objectValue is char[] chars
                ? new string(chars)
                : Convert.ToString(rw.objectValue, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
            _ => Convert.ToString(rw.GetValue(), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty
        };

        if (buffer is null)
        {
            return source.Length;
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(bufferOffset, buffer.Length, nameof(bufferOffset));

        if (length > buffer.Length - bufferOffset)
        {
            throw new ArgumentException("The sum of bufferOffset and length is larger than the buffer size.");
        }

        if (dataOffset >= source.Length)
        {
            return 0;
        }

        int available = source.Length - (int)dataOffset;
        int toCopy = Math.Min(length, available);
        source.AsSpan((int)dataOffset, toCopy).CopyTo(buffer.AsSpan(bufferOffset, toCopy));
        return toCopy;
    }

    /// <summary>
    /// Returns an enumerator that iterates the rows of the reader, as required
    /// by <see cref="DbDataReader"/>. Each item is the reader positioned on the
    /// current row (an <see cref="System.Data.IDataRecord"/>).
    /// </summary>
    public override IEnumerator GetEnumerator() => new DbEnumerator(this, closeReader: false);

    /// <inheritdoc/>
    public override string GetDataTypeName(int ordinal)
    {
        ValidateOrdinal(ordinal);
        return GetFieldType(ordinal).Name;
    }



    /// <inheritdoc/>
    [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)]
    public override Type GetFieldType(int ordinal)
    {
        ValidateOrdinal(ordinal);
        return _nzCommand.GetFieldType(ordinal);
    }

    /// <inheritdoc/>
    public override Guid GetGuid(int ordinal)
    {
        ValidateOrdinal(ordinal);
        var value = GetValue(ordinal);
        return value is Guid guid ? guid : throw new InvalidCastException($"Cannot cast column {ordinal} to Guid");
    }


    /// <inheritdoc/>
    public override string GetName(int ordinal)
    {
        ValidateOrdinal(ordinal);
        return _nzCommand.GetName(ordinal);
    }

    /// <inheritdoc/>
    public override int GetOrdinal(string name)
    {
        ValidateCanRead();
        if (string.IsNullOrEmpty(name))
            throw new ArgumentException("Column name cannot be null or empty", nameof(name));

        var index = _nzCommand?.NewPreparedStatement?.Description?.FieldIndex(name);
        if (index.HasValue)
        {
            return index.Value;
        }
        throw new IndexOutOfRangeException($"Column '{name}' not found");
    }

    // Extension methods for better performance (if RowValue supports them)
    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override T GetFieldValue<T>(int ordinal)
    {
        ValidateOrdinal(ordinal);
        ref readonly var rw = ref _nzCommand.GetValue(ordinal);

        // Fast path: DBNull/Empty always goes through GetValue() to preserve
        // exact ADO.NET cast semantics ((T)DBNull.Value).
        if (rw.typeCode == TypeCodeEx.DBNull || rw.typeCode == TypeCodeEx.Empty)
            return (T)rw.GetValue();

        // Value-type fast paths use Unsafe.As to avoid boxing to object.
        // Each branch checks the stored TypeCodeEx so mismatched casts fall
        // through to the slow path which throws the same InvalidCastException
        // as before.
        if (typeof(T) == typeof(bool))
        {
            if (rw.typeCode == TypeCodeEx.Boolean)
                return Unsafe.As<bool, T>(ref Unsafe.AsRef(in rw.boolValue));
        }
        else if (typeof(T) == typeof(byte))
        {
            if (rw.typeCode == TypeCodeEx.Byte)
                return Unsafe.As<byte, T>(ref Unsafe.AsRef(in rw.byteValue));
        }
        else if (typeof(T) == typeof(sbyte))
        {
            if (rw.typeCode == TypeCodeEx.SByte)
                return Unsafe.As<sbyte, T>(ref Unsafe.AsRef(in rw.sbyteValue));
        }
        else if (typeof(T) == typeof(char))
        {
            if (rw.typeCode == TypeCodeEx.Char)
                return Unsafe.As<char, T>(ref Unsafe.AsRef(in rw.charValue));
        }
        else if (typeof(T) == typeof(short))
        {
            if (rw.typeCode == TypeCodeEx.Int16)
                return Unsafe.As<short, T>(ref Unsafe.AsRef(in rw.int16Value));
        }
        else if (typeof(T) == typeof(ushort))
        {
            if (rw.typeCode == TypeCodeEx.UInt16)
                return Unsafe.As<ushort, T>(ref Unsafe.AsRef(in rw.uint16Value));
        }
        else if (typeof(T) == typeof(int))
        {
            if (rw.typeCode == TypeCodeEx.Int32)
                return Unsafe.As<int, T>(ref Unsafe.AsRef(in rw.int32Value));
        }
        else if (typeof(T) == typeof(uint))
        {
            if (rw.typeCode == TypeCodeEx.UInt32)
                return Unsafe.As<uint, T>(ref Unsafe.AsRef(in rw.uint32Value));
        }
        else if (typeof(T) == typeof(long))
        {
            if (rw.typeCode == TypeCodeEx.Int64)
                return Unsafe.As<long, T>(ref Unsafe.AsRef(in rw.int64Value));
        }
        else if (typeof(T) == typeof(ulong))
        {
            if (rw.typeCode == TypeCodeEx.UInt64)
                return Unsafe.As<ulong, T>(ref Unsafe.AsRef(in rw.uint64Value));
        }
        else if (typeof(T) == typeof(float))
        {
            if (rw.typeCode == TypeCodeEx.Single)
                return Unsafe.As<float, T>(ref Unsafe.AsRef(in rw.singleValue));
        }
        else if (typeof(T) == typeof(double))
        {
            if (rw.typeCode == TypeCodeEx.Double)
                return Unsafe.As<double, T>(ref Unsafe.AsRef(in rw.doubleValue));
        }
        else if (typeof(T) == typeof(decimal))
        {
            if (rw.typeCode == TypeCodeEx.Decimal)
                return Unsafe.As<decimal, T>(ref Unsafe.AsRef(in rw.decimalValue));
            if (rw.typeCode == TypeCodeEx.String && IsNumericColumn(ordinal))
                return (T)(object)GetDecimal(ordinal);
        }
        else if (typeof(T) == typeof(DateTime))
        {
            if (rw.typeCode == TypeCodeEx.DateTime)
                return Unsafe.As<DateTime, T>(ref Unsafe.AsRef(in rw.dateTimeValue));
        }
        else if (typeof(T) == typeof(TimeSpan))
        {
            if (rw.typeCode == TypeCodeEx.TimeSpan)
                return Unsafe.As<TimeSpan, T>(ref Unsafe.AsRef(in rw.timeSpanValue));
        }
        else if (typeof(T) == typeof(string))
        {
            if (rw.typeCode == TypeCodeEx.String)
                return Unsafe.As<string, T>(ref Unsafe.AsRef(in rw.stringValue!));
        }
        else if (typeof(T) == typeof(SqlDecimal) || typeof(T) == typeof(SqlDecimal?))
        {
            // Exact NUMERIC(38) reading: wide values arrive as text, so the
            // boxed-value fallback below could never produce SqlDecimal.
            return (T)(object)ToSqlDecimal(rw, ordinal);
        }
        else if (typeof(T) == typeof(BigInteger) || typeof(T) == typeof(BigInteger?))
        {
            return (T)(object)ToBigInteger(rw, ordinal);
        }

        return (T)rw.GetValue();
    }

    /// <inheritdoc/>
    public override bool NextResult()
    {
        ThrowIfDisposed();
        if (IsClosed) return false;
        _needsToBeNextResultCalled = false;
        InvalidateSchemaCache();
        return _opened;
    }

    /// <inheritdoc/>
    public override Task<bool> NextResultAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (IsClosed) return Task.FromResult(false);
        _needsToBeNextResultCalled = false;
        InvalidateSchemaCache();
        return Task.FromResult(_opened);
    }

    /// <summary>
    /// A reader can expose multiple result sets; the schema caches belong to
    /// the current one and must not leak into the next.
    /// </summary>
    private void InvalidateSchemaCache()
    {
        _schemaTable = null;
        _columnSchema = null;
    }

    /// <summary>Gets whether the reader is still open and able to advance to the next row.</summary>
    public bool ShouldContinue => !IsClosed;


    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CheckIfRowsAreAvailable()
    {
        _nzConnection.ReadNextResponseByte();
        _hasRows = !_nzConnection.IsCommandComplete();

        if (_hasRows && _nzConnection.NewRowDescriptionStandardReceived())
        {
            _opened = _nzConnection.DoNextStep(_nzCommand);
        }
    }

    private async Task CheckIfRowsAreAvailableAsync(CancellationToken cancellationToken = default)
    {
        await _nzConnection.ReadNextResponseByteAsync(cancellationToken).ConfigureAwait(false);
        _hasRows = !_nzConnection.IsCommandComplete();

        if (_hasRows && _nzConnection.NewRowDescriptionStandardReceived())
        {
            _opened = await _nzConnection.DoNextStepAsync(_nzCommand, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public override DataTable? GetSchemaTable()
    {
        ValidateCanRead();

        // Cache schema table for performance
        if (_schemaTable != null)
        {
            return _schemaTable;
        }

        var description = _nzCommand.NewPreparedStatement?.Description
            ?? throw new InvalidOperationException("No result schema is available for this reader.");

        _schemaTable = new DataTable("Schema Table");
        _schemaTable.Columns.Add("ColumnName", typeof(string));
        _schemaTable.Columns.Add("ColumnOrdinal", typeof(int));
        _schemaTable.Columns.Add("ColumnSize", typeof(int));
        _schemaTable.Columns.Add("NumericPrecision", typeof(int));
        _schemaTable.Columns.Add("NumericScale", typeof(int));
#pragma warning disable IL2111 // Method with parameters or return value with `DynamicallyAccessedMembersAttribute` is accessed via reflection. Trimmer can't guarantee availability of the requirements of the method.
        _schemaTable.Columns.Add("DataType", typeof(Type));
#pragma warning restore IL2111 // Method with parameters or return value with `DynamicallyAccessedMembersAttribute` is accessed via reflection. Trimmer can't guarantee availability of the requirements of the method.
        _schemaTable.Columns.Add("ProviderType", typeof(int));
        _schemaTable.Columns.Add("AllowDBNull", typeof(bool));
        _schemaTable.Columns.Add(new DataColumn("IsAutoIncrement", typeof(bool)) { DefaultValue = false });
        _schemaTable.Columns.Add(new DataColumn("IsLong", typeof(bool)) { DefaultValue = false });
        _schemaTable.Columns.Add(new DataColumn("IsReadOnly", typeof(bool)) { DefaultValue = false });
        _schemaTable.Columns.Add(new DataColumn("IsKey", typeof(bool)) { DefaultValue = false });
        _schemaTable.Columns.Add(new DataColumn("IsUnique", typeof(bool)) { DefaultValue = false });
        _schemaTable.Columns.Add(new DataColumn("IsAliased", typeof(bool)) { DefaultValue = false });
        _schemaTable.Columns.Add(new DataColumn("IsExpression", typeof(bool)) { DefaultValue = false });
        _schemaTable.Columns.Add(new DataColumn("IsHidden", typeof(bool)) { DefaultValue = false });
        _schemaTable.Columns.Add(new DataColumn("BaseCatalogName", typeof(string)) { DefaultValue = DBNull.Value });
        _schemaTable.Columns.Add(new DataColumn("BaseSchemaName", typeof(string)) { DefaultValue = DBNull.Value });
        _schemaTable.Columns.Add(new DataColumn("BaseTableName", typeof(string)) { DefaultValue = DBNull.Value });
        _schemaTable.Columns.Add(new DataColumn("BaseColumnName", typeof(string)) { DefaultValue = DBNull.Value });

        for (int ordinal = 0; ordinal < FieldCount; ordinal++)
        {
            var field = description[ordinal];
            var currentType = field.Type;
            var isNumeric = field.TypeOID == 1700;

            var row = _schemaTable.NewRow();
            row["ColumnName"] = field.Name;
            // ADO.NET uses zero-based ordinals.
            row["ColumnOrdinal"] = ordinal;
            row["ColumnSize"] = _nzConnection.CTableIFieldSizeAlternative(ordinal);
            row["NumericPrecision"] = isNumeric ? (GetNumericPrecision(ordinal, field) ?? -1) : -1;
            row["NumericScale"] = isNumeric ? (GetNumericScale(ordinal, field) ?? -1) : -1;
            row["DataType"] = currentType;
            row["ProviderType"] = (int)field.TypeOID;
            row["AllowDBNull"] = _nzConnection.IsColumnNullable(ordinal);
            row["BaseColumnName"] = field.Name;
            _schemaTable.Rows.Add(row);
        }

        return _schemaTable;
    }

    /// <summary>
    /// Async counterpart required by <see cref="DbDataReaderExtensions.GetColumnSchema(DbDataReader)"/>.
    /// </summary>
    public override Task<ReadOnlyCollection<DbColumn>> GetColumnSchemaAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(GetColumnSchema());
    }

    /// <summary>
    /// Returns the column schema. Also reachable through the standard
    /// <see cref="DbDataReaderExtensions.GetColumnSchema(DbDataReader)"/> extension.
    /// </summary>
    public ReadOnlyCollection<DbColumn> GetColumnSchema()
    {
        ThrowIfDisposed();

        var cached = _columnSchema;
        if (cached is not null)
        {
            return cached;
        }

        var columns = new List<DbColumn>(FieldCount);
        for (int i = 0; i < FieldCount; i++)
        {
            var fd = _nzCommand.NewPreparedStatement!.Description![i];
            var declaredTypeName = BuildDeclaredTypeName(i, fd);
            var col = new NzDbColumn(
                columnName: fd.Name,
                columnOrdinal: i,
                providerType: (int)fd.TypeOID,
                typeModifier: fd.TypeModifier,
                dataType: fd.Type,
                dataTypeName: fd.Type.Name,
                columnSize: GetColumnSize(i, fd),
                numericPrecision: GetNumericPrecision(i, fd),
                numericScale: GetNumericScale(i, fd),
                allowDBNull: _nzConnection.IsColumnNullable(i),
                baseColumnName: fd.Name,
                baseServerName: _nzConnection.DataSource,
                declaredTypeName: declaredTypeName
            );
            columns.Add(col);
        }

        _columnSchema = columns.AsReadOnly();
        return _columnSchema;
    }

    /// <summary>Gets the Netezza provider type oid of column <paramref name="ordinal"/> (see the NzType* constants on <see cref="NzConnection"/>).</summary>
    public int GetProviderType(int ordinal)
    {
        ValidateOrdinal(ordinal);
        var fd = _nzCommand.NewPreparedStatement!.Description![ordinal];
        return (int)fd.TypeOID;
    }

    /// <summary>Gets the declared type name (e.g. VARCHAR(32)) of column <paramref name="ordinal"/>.</summary>
    public string GetDeclaredTypeName(int ordinal)
    {
        ValidateOrdinal(ordinal);
        var fd = _nzCommand.NewPreparedStatement!.Description![ordinal];
        return BuildDeclaredTypeName(ordinal, fd);
    }

    private static int GetColumnSize(int ordinal, FieldDescription fd)
    {
        if (fd.TypeSize != -1)
            return fd.TypeSize;
        if (fd.TypeModifier > 16)
            return fd.TypeModifier - 16;
        return 0;
    }

    private static int? GetNumericPrecision(int ordinal, FieldDescription fd)
    {
        if (fd.TypeOID == 1700 && fd.TypeModifier > 16)
        {
            var normalized = fd.TypeModifier - 16;
            return normalized >> 16;
        }
        return null;
    }

    private static int? GetNumericScale(int ordinal, FieldDescription fd)
    {
        if (fd.TypeOID == 1700 && fd.TypeModifier > 16)
        {
            var normalized = fd.TypeModifier - 16;
            return normalized & 0xFFFF;
        }
        return null;
    }

    private static string BuildDeclaredTypeName(int ordinal, FieldDescription fd)
    {
        var typeName = fd.TypeOID switch
        {
            16 => "BOOLEAN",
            20 => "BIGINT",
            21 => "SMALLINT",
            23 => "INTEGER",
            25 => "TEXT",
            700 => "REAL",
            701 => "DOUBLE",
            702 => "ABSTIME",
            1042 => "CHAR",
            1043 => "VARCHAR",
            1082 => "DATE",
            1083 => "TIME",
            1114 => "TIMESTAMP",
            1184 => "TIMESTAMPTZ",
            1186 => "INTERVAL",
            1700 => "NUMERIC",
            2500 => "BYTEINT",
            2522 => "NCHAR",
            2530 => "NVARCHAR",
            _ => fd.Type.Name.ToUpperInvariant()
        };

        if (fd.TypeOID == 1700 && fd.TypeModifier > 16)
        {
            var normalized = fd.TypeModifier - 16;
            var prec = normalized >> 16;
            var scale = normalized & 0xFFFF;
            if (prec > 0)
                return $"NUMERIC({prec},{scale})";
        }

        if (fd.TypeOID is 1042 or 1043 or 2522 or 2530 && fd.TypeModifier > 16)
        {
            var len = fd.TypeModifier - 16;
            return $"{typeName}({len})";
        }

        return typeName;
    }
}


//CREATE TABLE TEST_NOT_NULL
//(
//ID INT NOT NULL
//)
//DISTRIBUTE ON RANDOM;

//INSERT INTO TEST_NOT_NULL
//SELECT 15
