using System.Data.Common;

namespace JustyBase.NetezzaDriver;

/// <summary>
/// Fills a <see cref="System.Data.DataTable"/> from an
/// <see cref="NzCommand"/> and applies insert/update/delete commands with
/// <c>SourceColumn</c> parameters. An UPDATE or DELETE that changes no row
/// raises <see cref="System.Data.DBConcurrencyException"/> from the base
/// <see cref="DbDataAdapter"/> machinery. There is deliberately no
/// command builder: the NPS row description names no base table or key to
/// derive commands from, so assign the three commands explicitly.
/// </summary>
public sealed class NzDataAdapter : DbDataAdapter
{
    /// <summary>Creates an empty adapter; assign the commands before use.</summary>
    public NzDataAdapter()
    {
    }

    /// <summary>Creates an adapter whose select command is <paramref name="selectCommand"/>.</summary>
    public NzDataAdapter(NzCommand selectCommand)
    {
        SelectCommand = selectCommand;
    }

    /// <summary>Gets or sets the select command as its concrete type.</summary>
    public new NzCommand? SelectCommand
    {
        get => (NzCommand?)base.SelectCommand;
        set => base.SelectCommand = value;
    }

    /// <summary>Gets or sets the insert command as its concrete type.</summary>
    public new NzCommand? InsertCommand
    {
        get => (NzCommand?)base.InsertCommand;
        set => base.InsertCommand = value;
    }

    /// <summary>Gets or sets the update command as its concrete type.</summary>
    public new NzCommand? UpdateCommand
    {
        get => (NzCommand?)base.UpdateCommand;
        set => base.UpdateCommand = value;
    }

    /// <summary>Gets or sets the delete command as its concrete type.</summary>
    public new NzCommand? DeleteCommand
    {
        get => (NzCommand?)base.DeleteCommand;
        set => base.DeleteCommand = value;
    }
}
