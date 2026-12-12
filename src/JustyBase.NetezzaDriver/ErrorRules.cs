namespace JustyBase.NetezzaDriver;

/// <summary>
/// Maps NPS error text to a SQLSTATE. NPS sends no SQLSTATE on the wire —
/// the error frame carries only the message text — so any code a caller
/// sees is synthesised here (a code supplied by the backend itself always
/// wins; see <see cref="NetezzaException"/>). The ordered substring rules
/// mirror the shared SmartWire drivers' <c>error-rules.json</c> (MIT,
/// Smart Associates), whose rows were live-proven on NPS 7.2 and 11.2;
/// the message text itself is preserved verbatim on the exception.
/// </summary>
internal static class ErrorRules
{
    private static readonly (string Match, string SqlState)[] Rules =
    [
        ("field cannot contain null values", "23502"),
        ("cannot insert a duplicate key", "23505"),
        ("divide by 0", "22012"),
        ("too large for column", "22001"),
        ("out of range", "22003"),
        ("numeric overflow", "22003"),
        ("bit arithmetic", "22003"),
        ("precision range error", "22003"),
        ("pg_atoi: error in", "22P02"),
        ("input format", "22P02"),
        ("external representation", "22007"),
        ("invalid date.", "22007"),
        ("can't take sqrt of a negative number", "2201F"),
        ("can't take log of zero", "2201E"),
        ("can't take log of a negative number", "2201E"),
        ("result is a nan", "22000"),
        ("password authentication failed", "28P01"),
        ("relation does not exist", "42P01"),
        ("already exists", "42P07"),
        ("expecting a keyword", "42601"),
        ("query was cancelled", "57014"),
        ("query canceled", "57014"),
        ("transaction rolled back by client", "57014"),
        ("command timeout", "57014"),
    ];

    internal static string? Resolve(string? message)
    {
        if (string.IsNullOrEmpty(message))
            return null;

        foreach (var (match, sqlState) in Rules)
        {
            if (message.Contains(match, StringComparison.OrdinalIgnoreCase))
                return sqlState;
        }

        return null;
    }
}
