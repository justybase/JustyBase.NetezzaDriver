using System.Data.Common;

namespace JustyBase.NetezzaDriver;

/// <summary>Exception raised for errors reported by the Netezza server or by the driver protocol layer. Carries structured diagnostics (SQLSTATE, severity, detail, hint) when the server provides them.</summary>
public sealed class NetezzaException : DbException
{
    private static readonly IReadOnlyDictionary<char, string> EmptyDiagnostics =
        new System.Collections.ObjectModel.ReadOnlyDictionary<char, string>(new Dictionary<char, string>());

    /// <summary>Initializes a new instance with an empty message.</summary>
    public NetezzaException() : this(string.Empty) { }

    /// <summary>Initializes a new instance with the specified message. When the
    /// message matches a known NPS error text, <see cref="SqlState"/> carries
    /// the synthesised code (see the driver's error rules); otherwise null.</summary>
    public NetezzaException(string msg) : base(msg)
    {
        RawResponse = msg;
        Diagnostics = EmptyDiagnostics;
        SqlState = ErrorRules.Resolve(msg);
    }

    /// <summary>Initializes a new instance with the specified message and inner exception.</summary>
    public NetezzaException(string msg, Exception exception) : base(msg, exception)
    {
        RawResponse = msg;
        Diagnostics = EmptyDiagnostics;
        SqlState = ErrorRules.Resolve(msg);
    }

    /// <summary>Wraps an existing exception with an empty message.</summary>
    public NetezzaException(Exception exception) : this(string.Empty, exception) { }

    internal NetezzaException(string msg, string? sqlState) : base(msg)
    {
        RawResponse = msg;
        Diagnostics = EmptyDiagnostics;
        SqlState = sqlState ?? ErrorRules.Resolve(msg);
    }

    internal NetezzaException(string msg, string? sqlState, Exception exception) : base(msg, exception)
    {
        RawResponse = msg;
        Diagnostics = EmptyDiagnostics;
        SqlState = sqlState ?? ErrorRules.Resolve(msg);
    }

    internal NetezzaException(BackendDiagnosticResponse response) : base(response.Message)
    {
        RawResponse = response.RawResponse;
        Severity = response.Severity;
        // A backend-supplied code wins; NPS usually sends none, in which
        // case the code is synthesised from the message text.
        SqlState = response.SqlState ?? ErrorRules.Resolve(response.Message);
        Detail = response.Detail;
        Hint = response.Hint;
        Diagnostics = response.Diagnostics;
    }

    /// <summary>The severity reported by Netezza, when included in the response.</summary>
    public string? Severity { get; }

    /// <summary>The five-character SQLSTATE reported by Netezza, when included.</summary>
    public override string? SqlState { get; }

    /// <summary>Additional server detail, when included in the response.</summary>
    public string? Detail { get; }

    /// <summary>A server-provided hint, when included in the response.</summary>
    public string? Hint { get; }

    /// <summary>The complete decoded backend response, including its diagnostic fields.</summary>
    public string? RawResponse { get; }

    /// <summary>All diagnostic fields supplied by the backend, keyed by protocol field code.</summary>
    public IReadOnlyDictionary<char, string> Diagnostics { get; }

    /// <summary>Bad-record warnings parsed from the server load log of a failed bulk copy.
    /// Empty for every error that is not a bulk-copy load failure.</summary>
    public IReadOnlyList<NzBulkCopyWarning> Warnings { get; private set; } = [];

    /// <summary>The number of rows sent by a failed bulk copy, or null when this error is not one.</summary>
    public long? RowsSent { get; private set; }

    internal void SetBulkDiagnostics(IReadOnlyList<NzBulkCopyWarning> warnings, long rowsSent)
    {
        Warnings = warnings;
        RowsSent = rowsSent;
    }
}
/// <summary>Exception raised when the driver detects a misuse of its public interface.</summary>
public sealed class InterfaceException : DbException
{
    /// <summary>Initializes a new instance with an empty message.</summary>
    public InterfaceException() : base() { }
    /// <summary>Initializes a new instance with the specified message.</summary>
    public InterfaceException(string msg) : base(msg) { }
    /// <summary>Initializes a new instance with the specified message and inner exception.</summary>
    public InterfaceException(string msg, Exception exception) : base(msg, exception) { }
}


/// <summary>Exception reserved for invalid attribute/unit usage in typed value handling.</summary>
public sealed class AttributeException : DbException { }
//public class NotSupportedException : DbException { }
//public class ConnectionClosedException : DbException { }
//public class DatabaseException : DbException { }
//public class OperationalException : DbException { }
//public class IntegrityException : DbException { }
//public class InternalException : DbException { }
