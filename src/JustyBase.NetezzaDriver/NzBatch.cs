using System.Data;
using System.Data.Common;
using System.Text;

namespace JustyBase.NetezzaDriver;

/// <summary>
/// Executes several <see cref="NzBatchCommand"/> statements as one combined
/// SQL text in a single round trip. Outside an explicit transaction each
/// statement before the first error stays committed and no statement after
/// it runs, matching multi-statement text execution. Create via
/// <see cref="NzConnection.CreateBatch"/> or <see cref="NzFactory"/>.
/// </summary>
public sealed class NzBatch : DbBatch
{
    private readonly NzBatchCommandCollection _commands = new();
    private NzConnection? _connection;
    private DbTransaction? _transaction;
    private int _timeout = -1;

    /// <summary>Creates an unbound batch. Assign <see cref="DbBatch.Connection"/> before executing.</summary>
    public NzBatch()
    {
    }

    internal NzBatch(NzConnection connection)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
    }

    /// <inheritdoc/>
    protected override DbBatchCommandCollection DbBatchCommands => _commands;

    /// <summary>Gets the commands of this batch as their concrete collection type.</summary>
    public new NzBatchCommandCollection BatchCommands => _commands;

    /// <inheritdoc/>
    protected override DbConnection? DbConnection
    {
        get => _connection;
        set
        {
            if (value is not null and not NzConnection)
                throw new InvalidOperationException("The batch can only be bound to an NzConnection.");
            _connection = (NzConnection?)value;
        }
    }

    /// <summary>Gets the connection this batch runs on, as its concrete type.</summary>
    public new NzConnection? Connection => _connection;

    /// <inheritdoc/>
    protected override DbTransaction? DbTransaction
    {
        get => _transaction;
        set
        {
            if (value is not null)
            {
                if (value is not NzTransaction transaction)
                    throw new InvalidOperationException("Only NzTransaction instances are supported.");
                if (_connection is not null && !ReferenceEquals(transaction.OwningConnection, _connection))
                    throw new InvalidOperationException("The batch's transaction is associated with a different connection.");
            }

            _transaction = value;
        }
    }

    /// <summary>
    /// Batch timeout in seconds. The default (-1) inherits the connection
    /// default, like <see cref="NzCommand.CommandTimeout"/>; 0 disables it.
    /// </summary>
    public override int Timeout
    {
        get => _timeout;
        set => _timeout = value < -1 ? -1 : value;
    }

    /// <inheritdoc/>
    protected override DbBatchCommand CreateDbBatchCommand() => new NzBatchCommand();

    /// <inheritdoc/>
    public override void Cancel() => _connection?.CancelQuery();

    /// <inheritdoc/>
    public override void Prepare()
    {
        var connection = RequireOpenConnection();
        _ = connection;
        BuildSql();
    }

    /// <inheritdoc/>
    public override Task PrepareAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Prepare();
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public override int ExecuteNonQuery()
    {
        var command = CreateExecutionCommand();
        try
        {
            int result = command.ExecuteNonQuery();
            AssignRecordsAffected(command);
            return result;
        }
        catch
        {
            AssignRecordsAffected(command);
            throw;
        }
    }

    /// <inheritdoc/>
    public override async Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken = default)
    {
        var command = CreateExecutionCommand();
        try
        {
            int result = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            AssignRecordsAffected(command);
            return result;
        }
        catch
        {
            AssignRecordsAffected(command);
            throw;
        }
    }

    /// <inheritdoc/>
    public override object? ExecuteScalar()
    {
        var command = CreateExecutionCommand();
        try
        {
            object? result = command.ExecuteScalar();
            AssignRecordsAffected(command);
            return result;
        }
        catch
        {
            AssignRecordsAffected(command);
            throw;
        }
    }

    /// <inheritdoc/>
    public override async Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken = default)
    {
        var command = CreateExecutionCommand();
        try
        {
            object? result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            AssignRecordsAffected(command);
            return result;
        }
        catch
        {
            AssignRecordsAffected(command);
            throw;
        }
    }

    /// <inheritdoc/>
    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
    {
        ResetRecordsAffected();
        return CreateExecutionCommand().ExecuteReader(behavior);
    }

    /// <inheritdoc/>
    protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(
        CommandBehavior behavior, CancellationToken cancellationToken)
    {
        ResetRecordsAffected();
        return await CreateExecutionCommand().ExecuteReaderAsync(behavior, cancellationToken).ConfigureAwait(false);
    }

    private NzConnection RequireOpenConnection()
    {
        if (_connection is null)
            throw new InvalidOperationException("The batch is not associated with a connection.");
        if (_connection.State != ConnectionState.Open)
            throw new InvalidOperationException("The batch requires an open connection.");
        if (_transaction is NzTransaction transaction)
            transaction.EnsureActive();
        return _connection;
    }

    private NzCommand CreateExecutionCommand()
    {
        RequireOpenConnection();
        var command = new NzCommand(_connection!)
        {
            CommandText = BuildSql(),
        };
        if (_transaction is not null)
            command.Transaction = _transaction;
        if (_timeout >= 0)
            command.CommandTimeout = _timeout;
        return command;
    }

    private string BuildSql()
    {
        if (_commands.Count == 0)
            throw new InvalidOperationException("The batch contains no commands.");

        var sql = new StringBuilder();
        foreach (var command in _commands.Commands)
        {
            if (sql.Length > 0)
                sql.Append(";\n");
            sql.Append(((NzBatchCommand)command).RenderSql());
        }

        return sql.ToString();
    }

    private void ResetRecordsAffected()
    {
        foreach (var command in _commands.Commands)
            ((NzBatchCommand)command).SetRecordsAffected(-1);
    }

    // Attributes each command-complete tag to its batch command in order.
    // Normally there is exactly one tag per command; a command carrying
    // several statements sums its counted tags, trailing tags attribute to
    // the last command. Uncounted statements (SELECT/DDL) yield -1.
    private void AssignRecordsAffected(NzCommand executed)
    {
        var commands = _commands.Commands;
        var sums = new int[commands.Count];
        var hasCount = new bool[commands.Count];
        var tags = executed._executedTags;

        for (int i = 0; i < tags.Count && commands.Count > 0; i++)
        {
            int index = Math.Min(i, commands.Count - 1);
            if (tags[i].Count is int count)
            {
                sums[index] += count;
                hasCount[index] = true;
            }
        }

        for (int i = 0; i < commands.Count; i++)
            ((NzBatchCommand)commands[i]).SetRecordsAffected(hasCount[i] ? sums[i] : -1);
    }
}
