namespace JustyBase.NetezzaDriver;

/// <summary>Event arguments carrying a server notice message.</summary>
public sealed partial class NzNoticeEventArgs : System.EventArgs
{
    /// <summary>Nz notice event args.</summary>
    public NzNoticeEventArgs(string message)
    {
        Message = message;
    }
    /// <summary>Gets the notice message text sent by the server.</summary>
    public string Message { get; init; }
    /// <inheritdoc/>
    public override string ToString() => Message;
}
