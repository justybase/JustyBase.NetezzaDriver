using JustyBase.NetezzaDriver.StringPool;
using System.Collections.ObjectModel;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace JustyBase.NetezzaDriver;

/// <summary>ADO.NET command bound to an <see cref="NzConnection"/>. Executes SQL text with named or positional parameters rendered as escaped literals.</summary>
public sealed class NzCommand : DbCommand
{
    internal PreparedStatement? NewPreparedStatement { get; set; }

    internal Sylvan? GetColumnStringPool(int colnum)
    {
        return NewPreparedStatement?.Description?[colnum].StringPool;
    }

    private RowValue[] _row = null!;
    private bool _lazyRow;
    private readonly List<string> _notices = [];
    private readonly ReadOnlyCollection<string> _noticesView;

    /// <summary>
    /// Notices returned during the most recent execution of this command.
    /// </summary>
    public IReadOnlyList<string> Notices => _noticesView;

    internal void AddNotice(string notice) => _notices.Add(notice);

    /// <summary>Installs a decoded row as the current row of this command (used by the result pipeline).</summary>
    public void AddRow(RowValue[] row)
    {
        _row = row;
        _lazyRow = false;
    }

    internal void AddLazyRow(RowValue[] row)
    {
        _row = row;
        _lazyRow = true;
    }

    internal bool IsLazyRow => _lazyRow;

    /// <summary>
    /// Clears per-result references (row values, lazy flag, statement
    /// metadata) before the physical connection goes idle in the pool.
    /// The <c>RowValue[]</c> instance is retained for reuse.
    /// </summary>
    internal void ReleaseResultStateForPooling()
    {
        var row = _row;
        if (row is not null)
            Array.Clear(row);
        _lazyRow = false;
        NewPreparedStatement = null;
    }

    /// <summary>Returns a reference to the decoded value of column <paramref name="ordinal"/> in the current row without boxing.</summary>
    public ref RowValue GetValue(int ordinal)
    {
        if (_lazyRow)
        {
            _connection.EnsureFieldDecoded(ordinal);
        }
        return ref _row[ordinal];
    }

    /// <summary>
    /// Null test that, under lazy decoding, consults the row null bitmap without
    /// materialising the column value.
    /// </summary>
    internal bool IsDBNullFast(int ordinal)
    {
        if (_lazyRow && _row[ordinal].typeCode == RowValue.NotDecoded)
        {
            return _connection.IsFieldNull(ordinal);
        }
        var typeCode = _row[ordinal].typeCode;
        return typeCode == TypeCodeEx.DBNull || typeCode == TypeCodeEx.Empty;
    }

    /// <summary>
    /// Creates a command that is not yet bound to a connection. Intended for
    /// <see cref="DbProviderFactory.CreateCommand"/>; assign
    /// <see cref="DbCommand.Connection"/> before execution.
    /// </summary>
    public NzCommand()
    {
        _noticesView = _notices.AsReadOnly();
        _connection = null!;
    }

    /// <summary>Initializes a command bound to <paramref name="connection"/>.</summary>
    public NzCommand(NzConnection connection)
    {
        _noticesView = _notices.AsReadOnly();
        _connection = connection;
        connection.SetNzCommand(this);
    }
    /// <summary>Initializes a command with the given SQL text, bound to <paramref name="connection"/>.</summary>
    public NzCommand(string sql, NzConnection connection)
    {
        _noticesView = _notices.AsReadOnly();
        _connection = connection;
        connection.SetNzCommand(this);
        CommandText = sql;
    }

    private NzConnection _connection;

    private OperationLease? _readerLease;

    internal void ReleaseReaderLease()
        => Interlocked.Exchange(ref _readerLease, null)?.Dispose();

    private static string DescribeOperation(string operation)
    {
        var text = operation.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length <= 80 ? text : text[..80] + "...";
    }

    private void ValidateTransaction()
    {
        if (_transaction is null)
        {
            return;
        }

        if (_transaction is not NzTransaction transaction)
        {
            throw new InvalidOperationException("Only NzTransaction instances are supported.");
        }

        if (_connection is null || !ReferenceEquals(transaction.OwningConnection, _connection))
        {
            throw new InvalidOperationException(
                "The command's transaction is associated with a different connection.");
        }

        transaction.EnsureActive();

        if (!_connection.InTransaction)
        {
            throw new InvalidOperationException(
                "The command's transaction is no longer active on the connection.");
        }
    }

    private const int DefaultCommandTimeoutSeconds = 60;
    private int _commandTimeout = -1;

    /// <summary>
    /// The effective timeout for this command: the per-command value when set,
    /// otherwise the connection default captured at execution time.
    /// </summary>
    internal TimeSpan EffectiveCommandTimeout
        => _commandTimeout >= 0
            ? TimeSpan.FromSeconds(_commandTimeout)
            : _connection is null
                ? TimeSpan.FromSeconds(DefaultCommandTimeoutSeconds)
                : _connection.CommandTimeout;
    private readonly NzParameterCollection _parameters = [];
    private string? _cachedParamSql;
    private NzParameterHelper.SqlTemplatePlan? _cachedParamPlan;

    /// <summary>
    /// Behavior requested by the last ExecuteReader call. Used to honor
    /// <see cref="CommandBehavior.SingleRow"/> without changing the public API.
    /// </summary>
    internal CommandBehavior RequestedBehavior { get; private set; } = CommandBehavior.Default;

    internal int _recordsAffected = -1;

    // Command-complete tags in arrival order for the current execution
    // (null count for tags that carry no affected-row count, such as
    // SELECT or DDL). DbBatch uses this to attribute per-command
    // RecordsAffected values after a combined multi-statement execution.
    internal readonly List<(string Tag, int? Count)> _executedTags = [];

    internal string GetName(int fieldNum)
    {
        if (NewPreparedStatement is null)
        {
            return string.Empty;
        }
        return NewPreparedStatement.Description![fieldNum].Name;
    }
    [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)]

    internal Type GetFieldType(int fieldNum)
    {
        if (NewPreparedStatement is null)
        {
            return typeof(object);
        }
        return NewPreparedStatement.Description![fieldNum].Type;
    }

    //internal uint GetFieldOid(int fieldNum)
    //{
    //    if (NewPreparedStatement is null)
    //    {
    //        return 0;
    //    }
    //    return NewPreparedStatement.Description![fieldNum].TypeOID;
    //}

    /// <summary>Gets the number of columns in the current result set, or 0 when there is none.</summary>
    public int FieldCount => NewPreparedStatement?.FieldCount ?? 0;

    /// <summary>
    /// do not use this method, it is for internal use only
    /// </summary>
    /// <param name="operation"></param>
    /// <returns></returns>
    /// <exception cref="InterfaceException"></exception>
    private string ResolveCommandText(string operation)
    {
        if (_parameters is not null && _parameters.Count > 0)
        {
            // Cache the parsed template per CommandText value: avoids rescanning
            // quotes/comments/dollar-quotes on every Execute with the same text.
            // The plan depends only on SQL (offsets), not parameter values.
            var cachedPlan = _cachedParamPlan;
            var cachedSql = _cachedParamSql;
            if (cachedPlan is null || cachedSql is null || !string.Equals(cachedSql, operation, StringComparison.Ordinal))
            {
                cachedPlan = NzParameterHelper.ParseTemplate(operation);
                _cachedParamSql = operation;
                _cachedParamPlan = cachedPlan;
            }
            return NzParameterHelper.RenderWithPlan(operation, cachedPlan, _parameters);
        }

        // No parameters: still need to detect stray placeholders, but avoid
        // parsing when the text is unchanged and known to be placeholder-free.
        // Fast path: if same SQL as cached and cached plan is empty, return directly.
        if (_cachedParamSql is not null && string.Equals(_cachedParamSql, operation, StringComparison.Ordinal)
            && _cachedParamPlan is not null && _cachedParamPlan.Placeholders.Length == 0)
            return operation;

        var plan0 = NzParameterHelper.ParseTemplate(operation);
        if (plan0.Placeholders.Length > 0)
        {
            var first = plan0.Placeholders[0];
            string name = first.IsNamed ? operation.Substring(first.Start, first.Length) : "?";
            throw new InvalidOperationException($"Missing value for SQL parameter '{name}'.");
        }
        _cachedParamSql = operation;
        _cachedParamPlan = plan0;
        return operation;
    }

    private NzCommand Execute(string operation)
        => Execute(operation, null);

    private NzCommand Execute(string operation, BulkInsertData? bulkData)
    {
        if (_connection is null)
        {
            throw new InvalidOperationException("The command is not associated with a connection.");
        }

        ValidateTransaction();
        using var lease = _connection.BeginOperation(DescribeOperation(operation));
        try
        {
            Clear();
            var resolvedSql = ResolveCommandText(operation);
            if (!_connection.InTransaction && !_connection.AutoCommit)
            {
                _connection.Execute(this, "begin");
                _connection.InTransaction = true;
            }
            if (bulkData is null)
                _connection.Execute(this, resolvedSql);
            else
                _connection.ExecuteBulkCopy(this, resolvedSql, bulkData);
            _connection.SetState(ConnectionState.Open);
        }
        catch (AttributeException ex)
        {
            if (_connection is null)
            {
                throw new InterfaceException("Command closed", ex);
            }
            else if (_connection.IsBaseStreamNull)
            {
                throw new InterfaceException("Connection closed in Command Execute", ex);
            }

            throw;
        }
        return this;
    }

    internal int ExecuteBulkCopy(string operation, BulkInsertData data)
    {
        Execute(operation, data);
        return _recordsAffected;
    }

    private async Task<NzCommand> ExecuteAsync(string operation, CancellationToken cancellationToken = default)
        => await ExecuteAsync(operation, null, cancellationToken).ConfigureAwait(false);

    private async Task<NzCommand> ExecuteAsync(
        string operation,
        BulkInsertData? bulkData,
        CancellationToken cancellationToken = default)
    {
        if (_connection is null)
        {
            throw new InvalidOperationException("The command is not associated with a connection.");
        }

        ValidateTransaction();
        using var lease = _connection.BeginOperation(DescribeOperation(operation));
        try
        {
            Clear();
            var resolvedSql = ResolveCommandText(operation);
            if (!_connection.InTransaction && !_connection.AutoCommit)
            {
                await _connection.ExecuteAsync(this, "begin", cancellationToken).ConfigureAwait(false);
                _connection.InTransaction = true;
            }
            if (bulkData is null)
                await _connection.ExecuteAsync(this, resolvedSql, cancellationToken).ConfigureAwait(false);
            else
                await _connection.ExecuteBulkCopyAsync(this, resolvedSql, bulkData, cancellationToken).ConfigureAwait(false);
            _connection.SetState(ConnectionState.Open);
        }
        catch (AttributeException ex)
        {
            if (_connection is null)
            {
                throw new InterfaceException("Command closed", ex);
            }
            else if (_connection.IsBaseStreamNull)
            {
                throw new InterfaceException("Connection closed in Command Execute", ex);
            }

            throw;
        }
        return this;
    }

    internal async Task<int> ExecuteBulkCopyAsync(
        string operation,
        BulkInsertData data,
        CancellationToken cancellationToken = default)
    {
        await ExecuteAsync(operation, data, cancellationToken).ConfigureAwait(false);
        return _recordsAffected;
    }

    private NzDataReader? _prevReader;
    private CommandType _commandType = CommandType.Text;
    private bool _designTimeVisible;
    private UpdateRowSource _updatedRowSource = UpdateRowSource.Both;
    private DbTransaction? _transaction;

    /// <inheritdoc/>
    [AllowNull]
    public override string CommandText { get; set; } = string.Empty;
    /// <inheritdoc/>
    public override int CommandTimeout
    {
        get => _commandTimeout >= 0
            ? _commandTimeout
            : _connection is null
                ? DefaultCommandTimeoutSeconds
                : (int)_connection.CommandTimeout.TotalSeconds;
        set
        {
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "CommandTimeout cannot be negative.");
            }

            _commandTimeout = value;
        }
    }
    /// <inheritdoc/>
    public override CommandType CommandType
    {
        get => _commandType;
        set
        {
            if (value != CommandType.Text)
            {
                throw new NotSupportedException("Only CommandType.Text is supported.");
            }
            _commandType = value;
        }
    }
    /// <inheritdoc/>
    protected override DbConnection? DbConnection
    {
        get => _connection;
        set
        {
            if (value is not null and not NzConnection)
            {
                throw new InvalidOperationException("The command can only be bound to an NzConnection.");
            }

            if (_transaction is not null && !ReferenceEquals(_transaction.Connection, value))
            {
                throw new InvalidOperationException(
                    "The command's transaction belongs to a different connection.");
            }

            _connection = (NzConnection)value!;
            _connection?.SetNzCommand(this);
        }
    }

    /// <inheritdoc/>
    protected override DbParameterCollection DbParameterCollection => _parameters;
    /// <summary>Gets the parameter collection of this command as its concrete type.</summary>
    public new NzParameterCollection Parameters => _parameters;

    /// <inheritdoc/>
    protected override DbTransaction? DbTransaction
    {
        get => _transaction;
        set
        {
            if (value is not null)
            {
                if (value is not NzTransaction transaction)
                {
                    throw new InvalidOperationException("Only NzTransaction instances are supported.");
                }

                if (_connection is not null && !ReferenceEquals(transaction.OwningConnection, _connection))
                {
                    throw new InvalidOperationException(
                        "The transaction is associated with a different connection.");
                }
            }

            _transaction = value;
        }
    }
    /// <inheritdoc/>
    public override bool DesignTimeVisible
    {
        get => _designTimeVisible;
        set => _designTimeVisible = value;
    }
    /// <inheritdoc/>
    public override UpdateRowSource UpdatedRowSource
    {
        get => _updatedRowSource;
        set => _updatedRowSource = value;
    }

    private void Clear()
    {
        _prevReader?.Close();
        _prevReader = null!;
        NewPreparedStatement = null;
        _recordsAffected = -1;
        _executedTags.Clear();
        _notices.Clear();
    }

    /// <inheritdoc/>
    public override void Cancel()
    {
        _connection?.CancelQuery();
    }

    /// <inheritdoc/>
    protected override DbParameter CreateDbParameter()
    {
        return new NzParameter();
    }
    /// <inheritdoc/>
    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
    {
        if (_connection is null)
        {
            throw new InvalidOperationException("The command is not associated with a connection.");
        }

        RequestedBehavior = behavior;
        ValidateTransaction();
        Clear();

        OperationLease? lease = null;
        try
        {
            var resolvedSql = ResolveCommandText(CommandText);
            lease = _connection.BeginOperation(DescribeOperation(CommandText));
            if (!_connection.InTransaction && !_connection.AutoCommit)
            {
                _connection.Execute(this, "begin");
                _connection.InTransaction = true;
            }
            _prevReader = _connection.ExecuteReader(this, resolvedSql);
            _readerLease = lease;
            lease = null;
            if (!_prevReader.ShouldContinue)
            {
                ReleaseReaderLease();
            }
            _connection.SetState(ConnectionState.Open);
            return _prevReader;
        }
        catch (Exception ex)
        {
            lease?.Dispose();
            if (Connection is null)
            {
                throw new InterfaceException("Command closed", ex);
            }
            else if (_connection.IsBaseStreamNull)
            {
                throw new InterfaceException("Connection closed in Command Execute", ex);
            }
            throw;
        }
    }

    /// <inheritdoc/>
    protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_connection is null)
        {
            throw new InvalidOperationException("The command is not associated with a connection.");
        }

        RequestedBehavior = behavior;
        ValidateTransaction();
        Clear();

        OperationLease? lease = null;
        try
        {
            var resolvedSql = ResolveCommandText(CommandText);
            lease = _connection.BeginOperation(DescribeOperation(CommandText));
            if (!_connection.InTransaction && !_connection.AutoCommit)
            {
                await _connection.ExecuteAsync(this, "begin", cancellationToken).ConfigureAwait(false);
                _connection.InTransaction = true;
            }
            _prevReader = await _connection.ExecuteReaderAsync(this, resolvedSql, cancellationToken).ConfigureAwait(false);
            _readerLease = lease;
            lease = null;
            if (!_prevReader.ShouldContinue)
            {
                ReleaseReaderLease();
            }
            _connection.SetState(ConnectionState.Open);
            return _prevReader;
        }
        catch (Exception ex)
        {
            lease?.Dispose();
            if (Connection is null)
            {
                throw new InterfaceException("Command closed", ex);
            }
            else if (_connection.IsBaseStreamNull)
            {
                throw new InterfaceException("Connection closed in Command Execute", ex);
            }
            throw;
        }
    }

    /// <inheritdoc/>
    public override int ExecuteNonQuery()
    {
        Execute(CommandText);
        return _recordsAffected;
    }

    /// <inheritdoc/>
    public override async Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await ExecuteAsync(CommandText, cancellationToken).ConfigureAwait(false);
        return _recordsAffected;
    }

    /// <inheritdoc/>
    public override object? ExecuteScalar()
    {
        using var rdr = ExecuteDbDataReader(CommandBehavior.SingleRow);
        if (rdr.Read())
        {
            return rdr.GetValue(0);
        }
        return null;
    }

    /// <inheritdoc/>
    public override async Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var rdr = await ExecuteDbDataReaderAsync(CommandBehavior.SingleRow, cancellationToken).ConfigureAwait(false);
        if (await rdr.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return rdr.GetValue(0);
        }
        return null;
    }

    /// <summary>
    /// Executes the command and maps each row as it is read, without buffering
    /// the full result set in memory.
    /// </summary>
    public async IAsyncEnumerable<T> ExecuteRowsAsync<T>(
        Func<DbDataReader, T> map,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(map);

        await using var reader = await ExecuteDbDataReaderAsync(
            CommandBehavior.Default,
            cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return map(reader);
        }
    }

    /// <summary>
    /// Validates the command text and parameters on the client and caches the
    /// parsed parameter template for later executions. Netezza has no
    /// server-side prepare on this protocol (parameters bind as SQL literals),
    /// so this performs all client-side work up front: it refuses an empty
    /// text, an unterminated string literal / quoted identifier /
    /// dollar-quoted string / block comment, a parameter value that has no
    /// SQL literal, and a missing or closed connection.
    /// </summary>
    public override void Prepare()
    {
        var sql = CommandText;
        if (string.IsNullOrWhiteSpace(sql))
            throw new InvalidOperationException("Cannot prepare a command with an empty CommandText.");

        var plan = NzParameterHelper.ParseTemplate(sql);
        if (plan.UnterminatedConstruct is not null)
            throw new InvalidOperationException(
                $"Cannot prepare the command: the SQL text contains an unterminated {plan.UnterminatedConstruct}.");

        // Fail early for parameter values that have no SQL literal instead
        // of failing at execution time.
        foreach (NzParameter parameter in _parameters)
        {
            var scratch = new ValueStringBuilder();
            try
            {
                parameter.AppendSqlLiteral(ref scratch);
            }
            catch (NotSupportedException ex)
            {
                throw new InvalidOperationException(
                    $"Cannot prepare the command: parameter '{parameter.ParameterName}' has no SQL literal. {ex.Message}", ex);
            }
            finally
            {
                scratch.Dispose();
            }
        }

        if (_connection is null)
            throw new InvalidOperationException("Cannot prepare a command that is not associated with a connection.");

        if (_connection.State != ConnectionState.Open)
            throw new InvalidOperationException("Cannot prepare a command on a closed connection.");

        _cachedParamSql = sql;
        _cachedParamPlan = plan;
    }
}
