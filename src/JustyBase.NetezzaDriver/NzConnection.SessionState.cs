using System.Data;
using System.Text;

namespace JustyBase.NetezzaDriver;

/// <summary>
/// Transaction-state and session-hygiene tracking for <see cref="NzConnection"/>.
/// NPS sends no transaction-status byte, so the driver follows command tags
/// and error frames itself:
/// <list type="bullet">
/// <item>after a failed statement inside a transaction the transaction is
/// aborted; every following statement except ROLLBACK is refused locally
/// with SQLSTATE <c>25P02</c> and never sent;</item>
/// <item>COMMIT of an aborted transaction (API or SQL text) sends ROLLBACK
/// instead and fails with SQLSTATE <c>40000</c> (rolled back, not
/// committed), as do a COMMIT answered with the ROLLBACK tag or the
/// "COMMIT ignored" notice;</item>
/// <item>every statement is also classified for pool hygiene: a session a
/// statement may have changed (SET, temp objects, unknown verbs, …) is
/// marked dirty and is closed rather than returned to a pool.</item>
/// </list>
/// </summary>
public sealed partial class NzConnection
{
    private bool _txAborted;
    private bool _commitIgnoredNotice;
    private bool _sessionDirty;
    private volatile bool _cancelInProgress;
    private bool _answerComplete = true;
    private string? _sessionDatabase;

    /// <summary>Gets whether the current transaction (if any) is in the aborted
    /// state after a failed statement: only ROLLBACK (or COMMIT, which rolls
    /// back and fails with SQLSTATE 40000) can be sent next.</summary>
    public bool TransactionAborted => _txAborted;

    internal bool SessionDirty => _sessionDirty;

    internal bool CancelInProgress => _cancelInProgress;

    internal bool AnswerComplete => _answerComplete;

    /// <summary>
    /// Marks the current session as changed in a way the driver cannot see
    /// (for example a stored procedure called from a query that ran
    /// session-level SETs). A pooled session marked dirty is closed at
    /// <see cref="Close"/> instead of being returned to the pool.
    /// </summary>
    public void MarkSessionDirty() => _sessionDirty = true;

    internal bool IsSessionCleanForPool
        => !_sessionDirty
           && !_txAborted
           && !_protocolFaulted
           && !_cancelInProgress
           && _activeOperation is null
           && _pendingBulkData is null
           && string.Equals(_database, _sessionDatabase, StringComparison.Ordinal);

    // Gate applied before a statement is written (sync and async share it).
    // Returns the SQL to send: the original text, or "rollback" when a
    // COMMIT/END of an aborted transaction is rewritten. Throws 25P02
    // locally for any other statement while the transaction is aborted.
    private string? ApplyTransactionGate(string? query)
    {
        if (query is null)
            return null;
        _commitIgnoredNotice = false;
        _commitStatementInFlight = false;
        _answerComplete = false;
        NoteStatementForSessionHygiene(query);

        string? keyword = FirstKeyword(query);
        if (keyword is "COMMIT" or "END")
            _commitStatementInFlight = true;

        if (!InTransaction || !_txAborted)
            return query;

        if (keyword is null)
            return query;

        if (keyword.Equals("ROLLBACK", StringComparison.Ordinal))
            return query;

        if (keyword is "COMMIT" or "END")
        {
            // Send ROLLBACK instead; the 40000 failure is surfaced by the
            // execution loop from _error/_backendException set here (the
            // ROLLBACK tag then clears the transaction state).
            _error = "Transaction aborted; COMMIT was rolled back instead of committed.";
            _backendException = new NetezzaException(_error, "40000");
            return "rollback";
        }

        throw new NetezzaException(
            "Current transaction is aborted, commands ignored until end of transaction block.",
            "25P02");
    }

    private void NoteStatementForSessionHygiene(string? query)
    {
        // Session setup statements while Connecting (encoding, DATESTYLE,
        // CLIENT_VERSION, Session.* settings) are driver-chosen and clean.
        if (_state == ConnectionState.Connecting || string.IsNullOrWhiteSpace(query))
            return;

        if (!StatementKeepsSessionClean(query))
            _sessionDirty = true;
    }

    // Called from HandleCommandComplete for every completed statement tag.
    private void OnCommandCompleteTag(string tag)
    {
        switch (tag)
        {
            case "BEGIN":
            case "START":
                InTransaction = true;
                _txAborted = false;
                break;
            case "ROLLBACK":
                if (_commitStatementInFlight && _error is null)
                {
                    // COMMIT answered with the ROLLBACK tag: rolled back,
                    // not committed.
                    _error = "Transaction was rolled back, not committed.";
                    _backendException = new NetezzaException(_error, "40000");
                }

                _commitStatementInFlight = false;
                InTransaction = false;
                _txAborted = false;
                break;
            case "COMMIT":
            case "END":
                if (_txAborted || _commitIgnoredNotice)
                {
                    // The server committed nothing: either it answered the
                    // COMMIT of an aborted transaction with the ROLLBACK tag
                    // (handled above on the next tag) or with COMMIT plus a
                    // "COMMIT ignored" notice. When the gate rewrote the
                    // statement to ROLLBACK we never reach this branch.
                    if (_error is null)
                    {
                        _error = "Transaction was rolled back, not committed.";
                        _backendException = new NetezzaException(_error, "40000");
                    }
                }

                _commitStatementInFlight = false;
                InTransaction = false;
                _txAborted = false;
                break;
        }
    }

    // A COMMIT answered with the ROLLBACK tag is handled by the ROLLBACK
    // branch above; if the statement that just ran was a COMMIT (tracked by
    // _commitStatementInFlight), that rollback tag means "rolled back, not
    // committed" and must surface as 40000, not silent success.
    private bool _commitStatementInFlight;

    private void MarkTransactionAbortedIfNeeded()
    {
        if (InTransaction && _error is not null
            && !string.Equals(_backendException?.SqlState, "40000", StringComparison.Ordinal))
        {
            _txAborted = true;
        }
    }

    internal void ResetSessionStateTracking()
    {
        ResetExternalTransferStateForSession();
        _currentExternalSql = ExternalTableSql.Analysis.None;
        _txAborted = false;
        _commitIgnoredNotice = false;
        _sessionDirty = false;
        _sessionDatabase = _database;
        _answerComplete = true;
        _commitStatementInFlight = false;
    }

    // ----- statement classification (pool hygiene) -----

    private static readonly HashSet<string> CleanFirstKeywords = new(StringComparer.Ordinal)
    {
        "SELECT", "WITH", "INSERT", "UPDATE", "DELETE", "TRUNCATE",
        "BEGIN", "START", "COMMIT", "END", "ROLLBACK", "ABORT",
        "SHOW", "EXPLAIN", "DROP", "GRANT", "REVOKE", "COMMENT",
        "GROOM", "GENERATE",
    };

    internal static bool StatementKeepsSessionClean(string sql)
    {
        bool sawStatement = false;
        foreach (var (first, second, tail) in SplitStatementKeywords(sql))
        {
            sawStatement = true;
            if (first is null)
                return false;

            if (first is "SELECT" or "WITH")
            {
                // SELECT ... INTO TEMP creates a session-local object. The
                // tail starts after the second keyword (often INTO itself
                // for "SELECT * INTO ..."), so check second + tail with
                // whitespace collapsed.
                string normalized = string.Join(" ",
                    ((second ?? string.Empty) + " " + tail).ToUpperInvariant()
                        .Split(' ', StringSplitOptions.RemoveEmptyEntries));
                if (normalized.Contains("INTO TEMP", StringComparison.Ordinal)
                    || normalized.Contains("INTO TEMPORARY", StringComparison.Ordinal)
                    || normalized.Contains("INTO GLOBAL", StringComparison.Ordinal)
                    || normalized.Contains("INTO LOCAL", StringComparison.Ordinal))
                {
                    return false;
                }

                continue;
            }

            if (first == "CREATE")
            {
                if (second is "TEMP" or "TEMPORARY" or "GLOBAL" or "LOCAL")
                    return false;
                continue;
            }

            if (first == "ALTER")
            {
                if (second == "SESSION")
                    return false;
                continue;
            }

            if (!CleanFirstKeywords.Contains(first))
                return false;
        }

        return sawStatement;
    }

    internal static string? FirstKeyword(string? sql)
    {
        foreach (var (first, _, _) in SplitStatementKeywords(sql ?? string.Empty))
            return first;
        return null;
    }

    // Splits SQL into top-level statements (';' outside literals, quoted
    // identifiers and comments) and extracts the first two keywords of
    // each plus the remaining tail (for INTO TEMP detection). Fail-closed:
    // anything unparseable yields a null first keyword.
    private static IEnumerable<(string? First, string? Second, string Tail)> SplitStatementKeywords(string sql)
    {
        var segments = new List<string>();
        var current = new StringBuilder();
        int i = 0;
        int n = sql.Length;

        while (i < n)
        {
            char c = sql[i];
            if (c == '\'')
            {
                int start = i;
                i++;
                while (i < n)
                {
                    if (sql[i] == '\'')
                    {
                        if (i + 1 < n && sql[i + 1] == '\'')
                        {
                            i += 2;
                            continue;
                        }

                        i++;
                        break;
                    }

                    i++;
                }

                current.Append(sql, start, i - start);
            }
            else if (c == '"')
            {
                int start = i;
                i++;
                while (i < n && sql[i] != '"')
                    i++;
                if (i < n)
                    i++;
                current.Append(sql, start, i - start);
            }
            else if (c == '-' && i + 1 < n && sql[i + 1] == '-')
            {
                while (i < n && sql[i] != '\n')
                    i++;
            }
            else if (c == '/' && i + 1 < n && sql[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < n && !(sql[i] == '*' && sql[i + 1] == '/'))
                    i++;
                i = Math.Min(i + 2, n);
            }
            else if (c == ';')
            {
                segments.Add(current.ToString());
                current.Clear();
                i++;
            }
            else
            {
                current.Append(c);
                i++;
            }
        }

        if (current.Length > 0)
            segments.Add(current.ToString());

        foreach (string segment in segments)
        {
            if (string.IsNullOrWhiteSpace(segment))
                continue;

            var words = new List<string>();
            int pos = 0;
            string tail = string.Empty;
            while (pos < segment.Length && words.Count < 2)
            {
                while (pos < segment.Length && !char.IsLetter(segment[pos]))
                    pos++;
                int start = pos;
                while (pos < segment.Length && char.IsLetter(segment[pos]))
                    pos++;
                if (start < pos)
                    words.Add(segment[start..pos].ToUpperInvariant());
                else
                    break;
            }

            if (words.Count >= 2)
                tail = segment[pos..];
            else if (words.Count == 1)
                tail = segment[pos..];

            yield return (words.Count > 0 ? words[0] : null, words.Count > 1 ? words[1] : null, tail);
        }
    }
}
