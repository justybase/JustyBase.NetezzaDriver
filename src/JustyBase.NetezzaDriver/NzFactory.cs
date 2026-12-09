using System.Data.Common;

namespace JustyBase.NetezzaDriver;

/// <summary>
/// ADO.NET provider factory for <see cref="NzConnection"/>. Register the
/// singleton with <see cref="DbProviderFactories"/> when an application
/// resolves providers by invariant name.
/// </summary>
public sealed class NzFactory : DbProviderFactory
{
    /// <summary>Gets the singleton factory instance.</summary>
    public static readonly NzFactory Instance = new();

    private NzFactory()
    {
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
    public override bool CanCreateDataSourceEnumerator => false;
}
