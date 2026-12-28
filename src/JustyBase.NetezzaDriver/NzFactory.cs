using System.Data.Common;

namespace JustyBase.NetezzaDriver;

/// <summary>
/// ADO.NET provider factory for <see cref="NzConnection"/>. Register the
/// singleton with <see cref="DbProviderFactories"/> when an application
/// resolves providers by invariant name, or call <c>NzFactory.Register()</c>.
/// </summary>
public sealed class NzFactory : DbProviderFactory
{
    /// <summary>The invariant provider name this factory registers under.</summary>
    public const string InvariantName = "JustyBase.NetezzaDriver";

    /// <summary>Gets the singleton factory instance.</summary>
    public static readonly NzFactory Instance = new();

    private NzFactory()
    {
    }

    /// <summary>
    /// Registers <see cref="Instance"/> with <see cref="DbProviderFactories"/>
    /// under <see cref="InvariantName"/> so
    /// <c>DbProviderFactories.GetFactory("JustyBase.NetezzaDriver")</c> works.
    /// Calling it more than once is a no-op. (.NET has no machine.config
    /// provider registration, so applications must opt in explicitly;
    /// <c>DbProviderFactories.GetFactory(connection)</c> works without it.)
    /// </summary>
    public static void Register() => Register(InvariantName);

    /// <summary>Registers <see cref="Instance"/> under the given invariant name.</summary>
    public static void Register(string invariantName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(invariantName);

        try
        {
            if (DbProviderFactories.GetFactory(invariantName) is NzFactory)
                return;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // Not registered yet (or the registry lookup failed); register below.
        }

        DbProviderFactories.RegisterFactory(invariantName, Instance);
    }

    /// <inheritdoc/>
    public override DbConnection? CreateConnection() => new NzConnection();

    /// <inheritdoc/>
    public override DbCommand? CreateCommand() => new NzCommand();

    /// <inheritdoc/>
    public override DbParameter? CreateParameter() => new NzParameter();

    /// <inheritdoc/>
    public override DbConnectionStringBuilder? CreateConnectionStringBuilder()
        => new NzConnectionStringBuilder();

    /// <inheritdoc/>
    public override DbDataSource CreateDataSource(string connectionString)
        => new NzDataSource(connectionString);

    /// <inheritdoc/>
    public override bool CanCreateBatch => true;

    /// <inheritdoc/>
    public override DbBatch CreateBatch() => new NzBatch();

    /// <inheritdoc/>
    public override DbBatchCommand CreateBatchCommand() => new NzBatchCommand();

    /// <inheritdoc/>
    public override bool CanCreateDataAdapter => true;

    /// <inheritdoc/>
    public override DbDataAdapter? CreateDataAdapter() => new NzDataAdapter();

    /// <inheritdoc/>
    public override bool CanCreateDataSourceEnumerator => false;
}
