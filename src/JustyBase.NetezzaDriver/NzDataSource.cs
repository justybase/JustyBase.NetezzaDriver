using Microsoft.Extensions.Logging;
using System.Data.Common;

namespace JustyBase.NetezzaDriver;

/// <summary>
/// A data source for <see cref="NzConnection"/> instances created from one
/// connection string. Connections created through an <see cref="NzDataSource"/>
/// use the driver's transparent pool (<c>Pooling=true</c> is applied when the
/// connection string does not mention <c>Pooling</c>); the pool is shared
/// process-wide by connection string, so disposing a data source does not
/// close sessions that another data source or connection may still reuse.
/// Use <see cref="NzConnection.ClearPool"/> or
/// <see cref="NzConnection.ClearAllPools"/> to close idle pooled sessions.
/// </summary>
public sealed class NzDataSource : DbDataSource
{
    private readonly string _connectionString;
    private readonly ILoggerFactory? _loggerFactory;
    private int _disposed;

    /// <summary>
    /// Initializes a data source from a connection string. The string is
    /// validated immediately; <c>Pooling=true</c> is added when the string does
    /// not specify <c>Pooling</c>. An explicit <c>Pooling=false</c> is honored.
    /// </summary>
    public NzDataSource(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        NzConnectionStringBuilder builder;
        try
        {
            builder = new NzConnectionStringBuilder(connectionString);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            throw new NetezzaException($"Invalid connection string: {ex.Message}", ex);
        }

        _connectionString = NormalizeConnectionString(builder);
    }

    /// <summary>
    /// Initializes a data source from a builder. The builder's values,
    /// including <see cref="NzConnectionStringBuilder.LoggerFactory"/>, are
    /// snapshotted: later changes to the builder do not affect this data
    /// source. <c>Pooling=true</c> is added when the builder has no
    /// <c>Pooling</c> key.
    /// </summary>
    public NzDataSource(NzConnectionStringBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        _loggerFactory = builder.LoggerFactory;
        _connectionString = NormalizeConnectionString(builder);
    }

    /// <inheritdoc/>
    public override string ConnectionString => _connectionString;

    private static string NormalizeConnectionString(NzConnectionStringBuilder source)
    {
        var snapshot = new NzConnectionStringBuilder(source.ConnectionString);
        if (!snapshot.ContainsKey("Pooling"))
            snapshot.Pooling = true;

        string connectionString = snapshot.ConnectionString;
        _ = NzConnection.ParseConnectionString(connectionString);
        return connectionString;
    }

    /// <inheritdoc/>
    protected override DbConnection CreateDbConnection()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return new NzConnection(_connectionString, loggerFactory: _loggerFactory);
    }

    /// <inheritdoc/>
    protected override DbCommand CreateDbCommand(string? commandText)
    {
        var connection = (NzConnection)CreateDbConnection();
        return new NzCommand(commandText ?? string.Empty, connection);
    }

    /// <inheritdoc/>
    protected override DbBatch CreateDbBatch()
    {
        var connection = (NzConnection)CreateDbConnection();
        return new NzBatch(connection);
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        Interlocked.Exchange(ref _disposed, 1);
        base.Dispose(disposing);
    }

    /// <inheritdoc/>
    protected override ValueTask DisposeAsyncCore()
    {
        Interlocked.Exchange(ref _disposed, 1);
        return base.DisposeAsyncCore();
    }
}
