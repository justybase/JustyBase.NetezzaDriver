using System.Data;
using System.Data.Common;

namespace JustyBase.NetezzaDriver;

public sealed partial class NzCommand
{
    private void ValidateExecution()
    {
        if (_connection is null)
            throw new InvalidOperationException("The command is not associated with a connection.");
        ValidateTransaction();
    }

    private void CheckConnectionFailure(Exception error)
    {
        if (_connection is null)
            throw new InterfaceException("Command closed", error);
        if (_connection.IsBaseStreamNull)
            throw new InterfaceException("Connection closed in Command Execute", error);
    }

    private string PrepareReader(CommandBehavior behavior, out OperationLease lease)
    {
        Clear();
        RequestedBehavior = behavior;
        var sql = ResolveCommandText(CommandText);
        lease = _connection.BeginOperation(DescribeOperation(CommandText));
        return sql;
    }

    private NzDataReader CompleteReader(NzDataReader reader, OperationLease lease)
    {
        _connection.SetState(ConnectionState.Open);
        reader.AttachLease(lease);
        _prevReader = reader;
        return reader;
    }

    private NzCommand Execute(string operation)
        => Execute(operation, null);

    private NzCommand Execute(string operation, BulkInsertData? bulkData)
    {
        ValidateExecution();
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
            CheckConnectionFailure(ex);
            throw;
        }
        return this;
    }

    internal int ExecuteBulkCopy(string operation, BulkInsertData data)
    {
        Execute(operation, data);
        return _recordsAffected;
    }

    private Task<NzCommand> ExecuteAsync(string operation, CancellationToken cancellationToken = default)
        => ExecuteAsync(operation, null, cancellationToken);

    private async Task<NzCommand> ExecuteAsync(
        string operation,
        BulkInsertData? bulkData,
        CancellationToken cancellationToken = default)
    {
        ValidateExecution();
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
            CheckConnectionFailure(ex);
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

    /// <inheritdoc/>
    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
    {
        ValidateExecution();
        OperationLease? lease = null;
        try
        {
            var resolvedSql = PrepareReader(behavior, out lease);
            if (!_connection.InTransaction && !_connection.AutoCommit)
            {
                _connection.Execute(this, "begin");
                _connection.InTransaction = true;
            }
            var reader = _connection.ExecuteReader(this, resolvedSql);
            return CompleteReader(reader, lease);
        }
        catch (Exception ex)
        {
            lease?.Dispose();
            CheckConnectionFailure(ex);
            throw;
        }
    }

    /// <inheritdoc/>
    protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateExecution();
        OperationLease? lease = null;
        try
        {
            var resolvedSql = PrepareReader(behavior, out lease);
            if (!_connection.InTransaction && !_connection.AutoCommit)
            {
                await _connection.ExecuteAsync(this, "begin", cancellationToken).ConfigureAwait(false);
                _connection.InTransaction = true;
            }
            var reader = await _connection.ExecuteReaderAsync(this, resolvedSql, cancellationToken).ConfigureAwait(false);
            return CompleteReader(reader, lease);
        }
        catch (Exception ex)
        {
            lease?.Dispose();
            CheckConnectionFailure(ex);
            throw;
        }
    }
}
