using System.Text;

namespace JustyBase.NetezzaDriver;

/// <summary>
/// Classifies one statement for external-table transfers and extracts the
/// literal local paths it names. A server-provided transfer message is only
/// honoured when the statement the driver just sent names an EXTERNAL table
/// with REMOTESOURCE and the path the server names equals a literal from that
/// statement, in the direction the statement declares: a load source
/// (<c>FROM EXTERNAL 'file'</c>) may only be sent to the server, an unload
/// target (<c>CREATE EXTERNAL TABLE 'file'</c>) may only be written locally.
/// Without that gate a compromised server could name any file the client's
/// user can read or write, in the answer to any statement.
/// </summary>
/// <remarks>
/// The scanner skips string literals, quoted identifiers, dollar-quoted
/// strings, line comments and (nested) block comments, mirroring
/// <see cref="NzParameterHelper"/>: a word such as EXTERNAL inside a literal
/// or a comment must not activate transfers. Only syntactically positioned
/// constructs count: an EXTERNAL column in a WHERE clause or a
/// DATAOBJECT(...) call elsewhere in the statement does not name a file.
/// Unterminated constructs make the statement unparseable, and an unparseable
/// statement never permits a transfer (fail closed).
/// </remarks>
internal static class ExternalTableSql
{
    private enum TokenKind : byte
    {
        Word,
        String,
        Other,
    }

    private readonly struct Token
    {
        public Token(TokenKind kind, string value, int start, int end)
        {
            Kind = kind;
            Value = value;
            Start = start;
            End = end;
        }

        public TokenKind Kind { get; }
        public string Value { get; }
        public int Start { get; }
        public int End { get; }
    }

    internal sealed class Analysis
    {
        internal static readonly Analysis None = new(false, [], [], [], unparseable: false);

        private readonly bool _hasActiveTransfer;
        private readonly bool _unparseable;
        private readonly string[] _loadPaths;
        private readonly string[] _unloadPaths;
        private readonly string[] _logDirectories;

        internal Analysis(
            bool hasActiveTransfer,
            string[] loadPaths,
            string[] unloadPaths,
            string[] logDirectories,
            bool unparseable)
        {
            _hasActiveTransfer = hasActiveTransfer;
            _loadPaths = loadPaths;
            _unloadPaths = unloadPaths;
            _logDirectories = logDirectories;
            _unparseable = unparseable;
        }

        /// <summary>
        /// Whether the active construct named a LOGDIR at all. A server log
        /// transfer without a declared LOGDIR is drained and ignored rather
        /// than treated as a protocol fault; nothing is written locally.
        /// </summary>
        internal bool HasDeclaredLogDirectory => _logDirectories.Length > 0;

        /// <summary>
        /// True when a fully parseable construct names an EXTERNAL table with
        /// REMOTESOURCE, so the server may answer with a transfer for a path
        /// declared in that construct.
        /// </summary>
        internal bool AllowsTransfer => !_unparseable && _hasActiveTransfer;

        /// <summary>Whether <paramref name="serverPath"/> is a declared load source.</summary>
        internal bool MatchesLoadPath(string? serverPath)
            => !_unparseable && MatchPathIndex(serverPath, _loadPaths) >= 0;

        /// <summary>Whether <paramref name="serverPath"/> is a declared unload target.</summary>
        internal bool MatchesUnloadPath(string? serverPath)
            => !_unparseable && MatchPathIndex(serverPath, _unloadPaths) >= 0;

        /// <summary>Whether <paramref name="serverPath"/> is any declared path (load or unload).</summary>
        internal bool MatchesPath(string? serverPath)
            => !_unparseable && (MatchPathIndex(serverPath, _loadPaths) >= 0
                || MatchPathIndex(serverPath, _unloadPaths) >= 0);

        internal int MatchLoadPathIndex(string? serverPath)
            => _unparseable ? -1 : MatchPathIndex(serverPath, _loadPaths);

        internal int MatchUnloadPathIndex(string? serverPath)
            => _unparseable ? -1 : MatchPathIndex(serverPath, _unloadPaths);

        internal int MatchLogDirectoryIndex(string? serverLogDirectory)
            => _unparseable ? -1 : MatchPathIndex(serverLogDirectory, _logDirectories);

        /// <summary>
        /// Whether the active construct declared a matching LOGDIR (for either
        /// an import or an export). A statement without LOGDIR accepts no
        /// server log directory: the server cannot pick log locations (or
        /// write logs at all) on its own.
        /// </summary>
        internal bool MatchesLogDirectory(string? serverLogDirectory)
            => MatchLogDirectoryIndex(serverLogDirectory) >= 0;

        /// <summary>
        /// Resolves the declared LOGDIR entry matching the server-named log
        /// directory. The returned value is the literal declared by the
        /// statement, never the server-supplied string, so it can safely be
        /// used as a local destination in the opt-in compatibility mode.
        /// </summary>
        internal bool TryGetDeclaredLogDirectory(string? serverLogDirectory, out string declaredLogDirectory)
        {
            int index = MatchLogDirectoryIndex(serverLogDirectory);
            if (index < 0)
            {
                declaredLogDirectory = string.Empty;
                return false;
            }

            declaredLogDirectory = _logDirectories[index];
            return true;
        }

        private static int MatchPathIndex(string? serverValue, string[] declared)
        {
            if (serverValue is null || declared.Length == 0)
                return -1;

            StringComparison comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            for (int index = 0; index < declared.Length; index++)
            {
                string candidate = declared[index];
                if (string.Equals(candidate, serverValue, comparison))
                    return index;

                if (TryNormalize(candidate, out string declaredFull)
                    && TryNormalize(serverValue, out string serverFull)
                    && string.Equals(declaredFull, serverFull, comparison))
                {
                    return index;
                }
            }

            return -1;
        }

        private static bool TryNormalize(string path, out string normalized)
        {
            try
            {
                normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                return true;
            }
            catch (Exception)
            {
                // Invalid path text: only the raw comparison can match.
                normalized = string.Empty;
                return false;
            }
        }
    }

    private sealed class OptionValues
    {
        internal bool HasRemoteSource;
        internal List<string> DataObjects = [];
        internal List<string> LogDirectories = [];
    }

    internal static Analysis Analyze(string? sql)
    {
        if (string.IsNullOrEmpty(sql))
            return Analysis.None;

        // Cheap prefilter: the vast majority of statements (and every internal
        // statement the driver sends while opening) cannot start a transfer.
        if (sql.IndexOf("external", StringComparison.OrdinalIgnoreCase) < 0
            && sql.IndexOf("remotesource", StringComparison.OrdinalIgnoreCase) < 0)
        {
            return Analysis.None;
        }

        List<Token>? tokens = Tokenize(sql, out bool unparseable);
        if (tokens is null || unparseable)
            return new Analysis(false, [], [], [], unparseable: true);

        bool hasActiveTransfer = false;
        var loadPaths = new List<string>(4);
        var unloadPaths = new List<string>(4);
        var logDirectories = new List<string>(2);

        for (int index = 0; index < tokens.Count; index++)
        {
            Token token = tokens[index];
            if (token.Kind != TokenKind.Word || HasQualifier(tokens, index))
                continue;

            if (token.Value.Equals("CREATE", StringComparison.OrdinalIgnoreCase)
                && index + 2 < tokens.Count
                && IsWord(tokens[index + 1], "EXTERNAL")
                && IsWord(tokens[index + 2], "TABLE"))
            {
                ParseConstruct(
                    sql, tokens, index + 3, isCreate: true,
                    ref hasActiveTransfer, loadPaths, unloadPaths, logDirectories);
            }
            else if (token.Value.Equals("FROM", StringComparison.OrdinalIgnoreCase)
                && index + 1 < tokens.Count
                && IsWord(tokens[index + 1], "EXTERNAL"))
            {
                ParseConstruct(
                    sql, tokens, index + 2, isCreate: false,
                    ref hasActiveTransfer, loadPaths, unloadPaths, logDirectories);
            }
        }

        if (!hasActiveTransfer)
            return new Analysis(false, [], [], [], unparseable: false);

        return new Analysis(
            hasActiveTransfer,
            loadPaths.ToArray(),
            unloadPaths.ToArray(),
            logDirectories.ToArray(),
            unparseable: false);
    }

    private static void ParseConstruct(
        string sql,
        List<Token> tokens,
        int targetIndex,
        bool isCreate,
        ref bool hasActiveTransfer,
        List<string> loadPaths,
        List<string> unloadPaths,
        List<string> logDirectories)
    {
        if (targetIndex >= tokens.Count)
            return;

        // Grammar supported here:
        //   CREATE EXTERNAL TABLE [name] 'file' [(cols)] USING (...) AS ...
        //   CREATE EXTERNAL TABLE name [(cols) | SAMEAS table] USING (...)
        //   ... FROM EXTERNAL [name] 'file' [(cols)] USING (...)
        // The target and its optional shape must appear immediately (aside
        // from whitespace/comments) before USING; arbitrary SQL text between
        // them must not turn a malformed statement into a transfer.
        string? targetPath = null;
        int cursor = targetIndex;
        if (isCreate)
        {
            if (tokens[cursor].Kind == TokenKind.String)
            {
                targetPath = tokens[cursor].Value;
                cursor++;
                if (!TrySkipOptionalColumnList(tokens, ref cursor))
                    return;
            }
            else
            {
                if (!TryReadQualifiedIdentifier(tokens, ref cursor))
                    return;

                if (cursor < tokens.Count && tokens[cursor].Kind == TokenKind.String)
                {
                    // Optional [name] before the literal path (unload form).
                    targetPath = tokens[cursor].Value;
                    cursor++;
                    if (!TrySkipOptionalColumnList(tokens, ref cursor))
                        return;
                }
                else if (cursor < tokens.Count && IsWord(tokens[cursor], "SAMEAS"))
                {
                    cursor++;
                    if (!TryReadQualifiedIdentifier(tokens, ref cursor))
                        return;
                }
                else if (!TrySkipOptionalColumnList(tokens, ref cursor))
                {
                    return;
                }
            }
        }
        else
        {
            if (tokens[cursor].Kind == TokenKind.String)
            {
                targetPath = tokens[cursor].Value;
                cursor++;
            }
            else if (TryReadQualifiedIdentifier(tokens, ref cursor))
            {
                if (cursor < tokens.Count && tokens[cursor].Kind == TokenKind.String)
                {
                    // Optional name before the literal path (load form).
                    targetPath = tokens[cursor].Value;
                    cursor++;
                }
                // A bare name is not a path literal and authorizes no path;
                // it is kept for compatibility with existing statements.
            }
            else
            {
                return;
            }

            if (!TrySkipOptionalColumnList(tokens, ref cursor))
                return;
        }

        if (cursor >= tokens.Count || !IsWord(tokens[cursor], "USING"))
            return;
        if (cursor + 1 >= tokens.Count || !IsOther(tokens[cursor + 1], "("))
            return;

        int openIndex = cursor + 1;
        int closeIndex = FindMatchingParen(tokens, openIndex);
        if (closeIndex < 0)
            return;

        var options = ParseOptions(sql, tokens, openIndex + 1, closeIndex);
        if (!options.HasRemoteSource)
            return;

        hasActiveTransfer = true;
        List<string> paths = isCreate ? unloadPaths : loadPaths;
        if (targetPath is not null)
            paths.Add(targetPath);
        paths.AddRange(options.DataObjects);
        logDirectories.AddRange(options.LogDirectories);
    }

    // Reads one identifier or a dotted identifier path (schema.table,
    // database.schema.table, quoted identifiers). Returns false without
    // consuming anything when the tokens are not a valid identifier path.
    private static bool TryReadQualifiedIdentifier(List<Token> tokens, ref int cursor)
    {
        if (!IsIdentifierPart(tokens, cursor))
            return false;

        int next = cursor + 1;
        while (next < tokens.Count && IsOther(tokens[next], "."))
        {
            if (!IsIdentifierPart(tokens, next + 1))
                return false;
            next += 2;
        }

        cursor = next;
        return true;
    }

    private static bool IsIdentifierPart(List<Token> tokens, int index)
    {
        if (index >= tokens.Count)
            return false;

        Token token = tokens[index];
        if (token.Kind == TokenKind.Word)
            return !IsWord(token, "USING") && !IsWord(token, "SAMEAS");

        // Quoted identifier (the tokenizer stores it as Other with no value).
        return token.Kind == TokenKind.Other && token.Value.Length == 0 && token.Start < token.End;
    }

    // Skips one optional parenthesized column-definition list. Returns false
    // when the list is unterminated.
    private static bool TrySkipOptionalColumnList(List<Token> tokens, ref int cursor)
    {
        if (cursor < tokens.Count && IsOther(tokens[cursor], "("))
        {
            int close = FindMatchingParen(tokens, cursor);
            if (close < 0)
                return false;
            cursor = close + 1;
        }

        return true;
    }

    private static OptionValues ParseOptions(string sql, List<Token> tokens, int start, int end)
    {
        var options = new OptionValues();
        int depth = 0;
        for (int index = start; index < end; index++)
        {
            Token token = tokens[index];
            if (token.Kind == TokenKind.Other)
            {
                if (token.Value == "(")
                    depth++;
                else if (token.Value == ")" && depth > 0)
                    depth--;
                continue;
            }

            if (depth != 0 || token.Kind != TokenKind.Word)
                continue;

            if (token.Value.Equals("REMOTESOURCE", StringComparison.OrdinalIgnoreCase))
            {
                options.HasRemoteSource = true;
            }
            else if (token.Value.Equals("LOGDIR", StringComparison.OrdinalIgnoreCase))
            {
                if (TryReadOptionValue(sql, tokens, index + 1, end, out string? value, out int next))
                {
                    options.LogDirectories.Add(value!);
                    index = next - 1;
                }
            }
            else if (token.Value.Equals("DATAOBJECT", StringComparison.OrdinalIgnoreCase))
            {
                if (TryReadStringValue(tokens, index + 1, end, out string? value, out int next))
                {
                    options.DataObjects.Add(value!);
                    index = next - 1;
                }
            }
        }

        return options;
    }

    private static bool TryReadOptionValue(
        string sql,
        List<Token> tokens,
        int index,
        int end,
        out string? value,
        out int next)
    {
        value = null;
        next = index;
        if (index >= end)
            return false;

        if (IsOther(tokens[index], "="))
            index++;
        if (index >= end)
            return false;

        if (tokens[index].Kind == TokenKind.String)
        {
            value = tokens[index].Value;
            next = index + 1;
            return true;
        }

        // Bare value: scan the source text up to a delimiter, staying inside
        // the option list.
        int start = tokens[index].Start;
        int limit = tokens[end].Start;
        int position = start;
        while (position < limit
            && !char.IsWhiteSpace(sql[position])
            && sql[position] is not (')' or ',' or ';'))
        {
            position++;
        }

        if (position <= start)
            return false;

        value = sql[start..position];
        next = index + 1;
        while (next < end && tokens[next].Start < position)
            next++;
        return true;
    }

    private static bool TryReadStringValue(
        List<Token> tokens,
        int index,
        int end,
        out string? value,
        out int next)
    {
        value = null;
        next = index;
        if (index >= end)
            return false;

        if (IsOther(tokens[index], "=") || IsOther(tokens[index], "("))
            index++;
        if (index >= end || tokens[index].Kind != TokenKind.String)
            return false;

        value = tokens[index].Value;
        next = index + 1;
        return true;
    }

    private static int FindMatchingParen(List<Token> tokens, int openIndex)
    {
        int depth = 0;
        for (int index = openIndex; index < tokens.Count; index++)
        {
            Token token = tokens[index];
            if (token.Kind != TokenKind.Other)
                continue;

            if (token.Value == "(")
                depth++;
            else if (token.Value == ")")
            {
                depth--;
                if (depth == 0)
                    return index;
            }
            else if (token.Value == ";" && depth == 1)
            {
                return -1;
            }
        }

        return -1;
    }

    private static bool HasQualifier(List<Token> tokens, int index)
        => index > 0 && tokens[index - 1].Kind == TokenKind.Other && tokens[index - 1].Value == ".";

    private static bool IsWord(Token token, string word)
        => token.Kind == TokenKind.Word && token.Value.Equals(word, StringComparison.OrdinalIgnoreCase);

    private static bool IsOther(Token token, string value)
        => token.Kind == TokenKind.Other && token.Value == value;

    private static List<Token>? Tokenize(string sql, out bool unparseable)
    {
        unparseable = false;
        var tokens = new List<Token>(16);
        int index = 0;
        int length = sql.Length;

        while (index < length)
        {
            char current = sql[index];

            if (char.IsWhiteSpace(current))
            {
                index++;
                continue;
            }

            if (current == '\'')
            {
                int start = index;
                index++;
                var value = new StringBuilder();
                bool closed = false;
                while (index < length)
                {
                    char ch = sql[index];
                    if (ch == '\'')
                    {
                        if (index + 1 < length && sql[index + 1] == '\'')
                        {
                            value.Append('\'');
                            index += 2;
                            continue;
                        }

                        index++;
                        closed = true;
                        break;
                    }

                    value.Append(ch);
                    index++;
                }

                if (!closed)
                {
                    unparseable = true;
                    return null;
                }

                tokens.Add(new Token(TokenKind.String, value.ToString(), start, index));
                continue;
            }

            if (current == '"')
            {
                int start = index;
                index++;
                bool closed = false;
                while (index < length)
                {
                    if (sql[index] == '"')
                    {
                        if (index + 1 < length && sql[index + 1] == '"')
                        {
                            index += 2;
                            continue;
                        }

                        index++;
                        closed = true;
                        break;
                    }

                    index++;
                }

                if (!closed)
                {
                    unparseable = true;
                    return null;
                }

                // A quoted identifier is never a keyword or a path literal.
                tokens.Add(new Token(TokenKind.Other, string.Empty, start, index));
                continue;
            }

            if (current == '-' && index + 1 < length && sql[index + 1] == '-')
            {
                index += 2;
                while (index < length && sql[index] != '\n')
                    index++;
                continue;
            }

            if (current == '/' && index + 1 < length && sql[index + 1] == '*')
            {
                // Netezza/PostgreSQL block comments nest.
                index += 2;
                int depth = 1;
                while (index < length && depth > 0)
                {
                    if (index + 1 < length && sql[index] == '/' && sql[index + 1] == '*')
                    {
                        depth++;
                        index += 2;
                    }
                    else if (index + 1 < length && sql[index] == '*' && sql[index + 1] == '/')
                    {
                        depth--;
                        index += 2;
                    }
                    else
                    {
                        index++;
                    }
                }

                if (depth != 0)
                {
                    unparseable = true;
                    return null;
                }

                continue;
            }

            if (current == '$')
            {
                int start = index;
                int tagEnd = index + 1;
                while (tagEnd < length && (char.IsLetterOrDigit(sql[tagEnd]) || sql[tagEnd] == '_'))
                    tagEnd++;

                if (tagEnd < length && sql[tagEnd] == '$')
                {
                    string tag = sql[(index + 1)..tagEnd];
                    string terminator = "$" + tag + "$";
                    int contentStart = tagEnd + 1;
                    int close = sql.IndexOf(terminator, contentStart, StringComparison.Ordinal);
                    if (close < 0)
                    {
                        unparseable = true;
                        return null;
                    }

                    tokens.Add(new Token(TokenKind.String, sql[contentStart..close], start, close + terminator.Length));
                    index = close + terminator.Length;
                    continue;
                }

                index++;
                continue;
            }

            if (char.IsLetter(current) || current == '_')
            {
                int start = index;
                index++;
                while (index < length && (char.IsLetterOrDigit(sql[index]) || sql[index] == '_' || sql[index] == '$'))
                    index++;

                tokens.Add(new Token(TokenKind.Word, sql[start..index], start, index));
                continue;
            }

            tokens.Add(new Token(TokenKind.Other, sql[index].ToString(), index, index + 1));
            index++;
        }

        return tokens;
    }
}
