using System.Text;

namespace JustyBase.NetezzaDriver;

/// <summary>
/// Classifies one statement for external-table transfers and extracts the
/// literal local paths it names. A server-provided transfer message is only
/// honoured when the statement the driver just sent names an EXTERNAL table
/// with REMOTESOURCE and the path the server names equals a literal from that
/// statement. Without that gate a compromised server could name any file the
/// client's user can read or write, in the answer to any statement.
/// </summary>
/// <remarks>
/// The scanner skips string literals, quoted identifiers, dollar-quoted
/// strings, line comments and block comments, mirroring
/// <see cref="NzParameterHelper"/>: a word such as EXTERNAL inside a literal
/// or a comment must not activate transfers. Unterminated constructs make the
/// statement unparseable, and an unparseable statement never permits a
/// transfer (fail closed).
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
        internal static readonly Analysis None = new(false, false, [], [], unparseable: false);

        private readonly bool _hasExternal;
        private readonly bool _hasRemoteSource;
        private readonly bool _unparseable;
        private readonly string[] _paths;
        private readonly string[] _logDirectories;

        internal Analysis(
            bool hasExternal,
            bool hasRemoteSource,
            string[] paths,
            string[] logDirectories,
            bool unparseable)
        {
            _hasExternal = hasExternal;
            _hasRemoteSource = hasRemoteSource;
            _paths = paths;
            _logDirectories = logDirectories;
            _unparseable = unparseable;
        }

        /// <summary>
        /// True when the statement names an EXTERNAL table with REMOTESOURCE
        /// and was fully parseable, so the server may answer with a transfer.
        /// </summary>
        internal bool AllowsTransfer => !_unparseable && _hasExternal && _hasRemoteSource;

        /// <summary>
        /// Whether <paramref name="serverPath"/> is one of the literal paths
        /// the statement named (raw or normalised comparison).
        /// </summary>
        internal bool MatchesPath(string serverPath) => Matches(serverPath, _paths);

        /// <summary>
        /// Whether <paramref name="serverLogDirectory"/> matches a LOGDIR the
        /// statement declared. A statement without LOGDIR accepts any server
        /// log directory: the log file is written inside LocalDataDir, never
        /// at the server's directory.
        /// </summary>
        internal bool MatchesLogDirectory(string serverLogDirectory)
            => _logDirectories.Length == 0 || Matches(serverLogDirectory, _logDirectories);

        private static bool Matches(string serverValue, string[] declared)
        {
            if (declared.Length == 0)
                return false;

            StringComparison comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            foreach (string candidate in declared)
            {
                if (string.Equals(candidate, serverValue, comparison))
                    return true;

                if (TryNormalize(candidate, out string declaredFull)
                    && TryNormalize(serverValue, out string serverFull)
                    && string.Equals(declaredFull, serverFull, comparison))
                {
                    return true;
                }
            }

            return false;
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
            return new Analysis(false, false, [], [], unparseable: true);

        bool hasExternal = false;
        bool hasRemoteSource = false;
        var paths = new List<string>(4);
        var logDirectories = new List<string>(2);

        for (int index = 0; index < tokens.Count; index++)
        {
            Token token = tokens[index];
            if (token.Kind != TokenKind.Word)
                continue;

            switch (token.Value.ToUpperInvariant())
            {
                case "EXTERNAL":
                    hasExternal = true;
                    if (index + 1 < tokens.Count
                        && tokens[index + 1].Kind == TokenKind.Word
                        && tokens[index + 1].Value.Equals("TABLE", StringComparison.OrdinalIgnoreCase))
                    {
                        // CREATE EXTERNAL TABLE 'file' ... (unload target).
                        if (StringAfter(tokens, index + 2) is { } tablePath)
                            paths.Add(tablePath);
                    }
                    else if (StringAfter(tokens, index + 1) is { } loadPath)
                    {
                        // ... FROM EXTERNAL 'file' ... (load source).
                        paths.Add(loadPath);
                    }
                    break;

                case "REMOTESOURCE":
                    hasRemoteSource = true;
                    break;

                case "DATAOBJECT":
                    // DATAOBJECT('file') names the same client-side file in the
                    // newer external-table syntax; only relevant with
                    // REMOTESOURCE, which AllowsTransfer already requires.
                    if (StringAfter(tokens, index + 1) is { } dataObjectPath)
                        paths.Add(dataObjectPath);
                    break;

                case "LOGDIR":
                    if (StringAfter(tokens, index + 1) is { } logDirectory)
                        logDirectories.Add(logDirectory);
                    else if (BareValueAfter(sql, tokens, index + 1) is { } bareLogDirectory)
                        logDirectories.Add(bareLogDirectory);
                    break;
            }
        }

        if (!hasExternal && !hasRemoteSource)
            return Analysis.None;

        return new Analysis(hasExternal, hasRemoteSource, paths.ToArray(), logDirectories.ToArray(), unparseable: false);
    }

    private static string? StringAfter(List<Token> tokens, int index)
    {
        if (index >= tokens.Count)
            return null;

        Token token = tokens[index];
        if (token.Kind == TokenKind.String)
            return token.Value;

        // One optional '=' or '(' before the literal: LOGDIR = 'x',
        // DATAOBJECT('x').
        if (token.Kind == TokenKind.Other && (token.Value == "=" || token.Value == "("))
        {
            if (index + 1 < tokens.Count && tokens[index + 1].Kind == TokenKind.String)
                return tokens[index + 1].Value;
        }

        return null;
    }

    private static string? BareValueAfter(string sql, List<Token> tokens, int index)
    {
        if (index >= tokens.Count)
            return null;

        int start = tokens[index].Start;
        int end = start;
        while (end < sql.Length && !char.IsWhiteSpace(sql[end]) && sql[end] is not (')' or ',' or ';'))
            end++;

        return end > start ? sql[start..end] : null;
    }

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

                // A quoted identifier is never a file path literal.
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
                int close = sql.IndexOf("*/", index + 2, StringComparison.Ordinal);
                if (close < 0)
                {
                    unparseable = true;
                    return null;
                }

                index = close + 2;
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
