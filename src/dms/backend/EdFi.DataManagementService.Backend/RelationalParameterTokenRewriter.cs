// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text;
using EdFi.DataManagementService.Backend.External;

namespace EdFi.DataManagementService.Backend;

/// <summary>
/// Replaces executable <c>@name</c> bind markers in a statement with caller-supplied text, which is
/// either another parameter name or a raw SQL expression that takes the parameter's place.
/// </summary>
/// <remarks>
/// <para>
/// This is deliberately a small SQL lexer rather than a regular expression. Every lexical region in
/// which <c>@name</c> is data rather than a bind marker is preserved verbatim: string literals, quoted
/// identifiers, SQL Server bracketed identifiers and system variables, PostgreSQL dollar-quoted strings,
/// PostgreSQL escape strings, and line and block comments. Treating a payload or a comment as executable
/// SQL would either corrupt the statement or fabricate an undeclared parameter.
/// </para>
/// <para>
/// The caller names the statement's dialect because one construct lexes differently by engine. On
/// PostgreSQL an <c>E</c> or <c>e</c> that starts a token directly before a quote opens an escape string,
/// in which <c>\'</c> is a quote inside the literal. SQL Server has no escape strings: there the same text
/// is a name followed by an ordinary literal that a backslash does not escape. Read with only doubled-quote
/// escapes, a PostgreSQL escape string holding one escaped quote would leave the lexer inside a literal
/// until the next quote, hiding every bind marker in between. A PostgreSQL escape string also continues
/// into a quoted segment that follows it after whitespace holding a newline, with no second <c>E</c>, so
/// that segment reads backslash escapes too.
/// </para>
/// <para>
/// Rewriting is strict: a parameter token the caller's map does not explain fails loudly, because an
/// unexplained token means the statement and the caller's binding list have drifted apart.
/// </para>
/// </remarks>
internal static class RelationalParameterTokenRewriter
{
    /// <summary>
    /// Rewrites every bind marker in <paramref name="sql"/> using <paramref name="replacementsByBareName"/>,
    /// keyed by parameter name without its leading <c>@</c>. Bare names of the markers actually
    /// encountered are added to <paramref name="referencedBareNames"/> when it is supplied, so a caller
    /// can detect a declared parameter the SQL never references.
    /// </summary>
    public static string Rewrite(
        string sql,
        SqlDialect dialect,
        IReadOnlyDictionary<string, string> replacementsByBareName,
        ISet<string>? referencedBareNames = null
    )
    {
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(replacementsByBareName);

        var readsEscapeStrings = dialect switch
        {
            SqlDialect.Pgsql => true,
            SqlDialect.Mssql => false,
            _ => throw new ArgumentOutOfRangeException(nameof(dialect), dialect, "Unsupported SQL dialect."),
        };

        StringBuilder rewritten = new(sql.Length);

        var index = 0;

        while (index < sql.Length)
        {
            var current = sql[index];

            if (current == '\'' && readsEscapeStrings && IsEscapeStringPrefix(sql, index))
            {
                index = AppendEscapeString(sql, index, rewritten);
                continue;
            }

            if (current is '\'' or '"')
            {
                index = AppendDelimited(sql, index, current, rewritten);
                continue;
            }

            // Only SQL Server brackets identifiers; on PostgreSQL "[" opens an array subscript or an ARRAY
            // constructor, whose contents are executable.
            if (current == '[' && dialect is SqlDialect.Mssql)
            {
                index = AppendBracketedIdentifier(sql, index, rewritten);
                continue;
            }

            if (current == '-' && index + 1 < sql.Length && sql[index + 1] == '-')
            {
                index = AppendLineComment(sql, index, rewritten);
                continue;
            }

            if (current == '/' && index + 1 < sql.Length && sql[index + 1] == '*')
            {
                index = AppendBlockComment(sql, index, rewritten);
                continue;
            }

            // Only PostgreSQL dollar-quotes strings; on SQL Server "$" is an identifier character, as in
            // "#$ids$". A "$" that continues an unquoted identifier, as in "a$t$", is part of that
            // identifier and opens no dollar-quoted string.
            if (
                current == '$'
                && dialect is SqlDialect.Pgsql
                && (index == 0 || !IsUnquotedIdentifierPart(sql[index - 1]))
                && TryGetDollarQuoteDelimiter(sql, index, out var delimiter)
            )
            {
                index = AppendDollarQuotedString(sql, index, delimiter, rewritten);
                continue;
            }

            if (
                current == '@'
                && index + 1 < sql.Length
                && IsParameterNameStart(sql[index + 1])
                && (index == 0 || (sql[index - 1] != '@' && !IsParameterNamePart(sql[index - 1])))
            )
            {
                var end = index + 2;

                while (end < sql.Length && IsParameterNamePart(sql[end]))
                {
                    end++;
                }

                var bareName = sql[(index + 1)..end];

                if (!replacementsByBareName.TryGetValue(bareName, out var replacement))
                {
                    throw new InvalidOperationException(
                        $"Statement SQL references parameter '@{bareName}', which is neither declared "
                            + "by the command nor substituted. The statement and this rewrite have drifted "
                            + "apart."
                    );
                }

                referencedBareNames?.Add(bareName);
                rewritten.Append(replacement);
                index = end;
                continue;
            }

            rewritten.Append(current);
            index++;
        }

        return rewritten.ToString();
    }

    /// <summary>
    /// The bare names of every bind marker <paramref name="sql"/> executes, using the same lexer
    /// <see cref="Rewrite"/> does, so a caller can drop a binding the statement never references.
    /// </summary>
    public static ISet<string> CollectParameterNames(string sql, SqlDialect dialect)
    {
        ArgumentNullException.ThrowIfNull(sql);

        HashSet<string> referencedBareNames = new(StringComparer.OrdinalIgnoreCase);

        // Every token explains itself, so the rewrite cannot fail and its output is discarded.
        Rewrite(sql, dialect, new CollectingReplacements(), referencedBareNames);

        return referencedBareNames;
    }

    /// <summary>
    /// A replacement map that explains every token as itself, so <see cref="Rewrite"/> can be used purely to
    /// enumerate the markers a statement executes.
    /// </summary>
    private sealed class CollectingReplacements : IReadOnlyDictionary<string, string>
    {
        public string this[string key] => "@" + key;

        public IEnumerable<string> Keys => [];

        public IEnumerable<string> Values => [];

        public int Count => 0;

        public bool ContainsKey(string key) => true;

        public bool TryGetValue(string key, out string value)
        {
            value = "@" + key;
            return true;
        }

        public IEnumerator<KeyValuePair<string, string>> GetEnumerator() =>
            Enumerable.Empty<KeyValuePair<string, string>>().GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>Strips a leading <c>@</c> so callers can key replacements consistently.</summary>
    public static string BareName(string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parameterName);
        return parameterName.TrimStart('@');
    }

    private static int AppendDelimited(string sql, int start, char delimiter, StringBuilder rewritten)
    {
        rewritten.Append(delimiter);

        var index = start + 1;

        while (index < sql.Length)
        {
            rewritten.Append(sql[index]);

            if (sql[index] != delimiter)
            {
                index++;
                continue;
            }

            if (index + 1 < sql.Length && sql[index + 1] == delimiter)
            {
                rewritten.Append(sql[index + 1]);
                index += 2;
                continue;
            }

            return index + 1;
        }

        return sql.Length;
    }

    // A PostgreSQL "E" or "e" that starts a token, directly before the quote, makes the literal an escape
    // string. One that ends a longer name, as in "LIKE'x'", does not.
    private static bool IsEscapeStringPrefix(string sql, int quote) =>
        quote > 0
        && sql[quote - 1] is 'E' or 'e'
        && (quote == 1 || !IsUnquotedIdentifierPart(sql[quote - 2]));

    /// <summary>
    /// Copies a PostgreSQL escape string, whose opening quote is at <paramref name="start"/>, verbatim. A
    /// backslash escapes the next character, so <c>\'</c> stays inside the literal; a doubled quote does too.
    /// The literal includes every segment that continues it on a later line.
    /// </summary>
    private static int AppendEscapeString(string sql, int start, StringBuilder rewritten)
    {
        var index = start + 1;

        while (index < sql.Length)
        {
            if (sql[index] == '\\')
            {
                index += 2;
            }
            else if (sql[index] != '\'')
            {
                index++;
            }
            else if (index + 1 < sql.Length && sql[index + 1] == '\'')
            {
                index += 2;
            }
            else if (TryFindStringContinuation(sql, index + 1, out var continuation))
            {
                index = continuation + 1;
            }
            else
            {
                index++;
                break;
            }
        }

        var end = Math.Min(index, sql.Length);
        rewritten.Append(sql.AsSpan(start, end - start));
        return end;
    }

    /// <summary>
    /// Whether a quote at or after <paramref name="start"/>, which directly follows a closing quote,
    /// continues that string constant, and where. PostgreSQL continues a string when only whitespace that
    /// holds at least one CR or LF, and line comments, separate the two quotes. Space, tab, form feed and
    /// vertical tab count as whitespace on either side of the newline, but none of them is a newline. This
    /// follows <c>quotecontinue</c> in PostgreSQL's scan.l.
    /// </summary>
    private static bool TryFindStringContinuation(string sql, int start, out int quote)
    {
        var sawNewline = false;
        var index = start;

        while (index < sql.Length)
        {
            var current = sql[index];

            if (current is '\n' or '\r')
            {
                sawNewline = true;
                index++;
            }
            else if (current is ' ' or '\t' or '\f' or '\v')
            {
                index++;
            }
            else if (current == '-' && index + 1 < sql.Length && sql[index + 1] == '-')
            {
                var lineEnd = sql.IndexOfAny(['\r', '\n'], index);

                if (lineEnd < 0)
                {
                    break;
                }

                index = lineEnd;
            }
            else
            {
                quote = index;
                return sawNewline && current == '\'';
            }
        }

        quote = -1;
        return false;
    }

    private static int AppendBracketedIdentifier(string sql, int start, StringBuilder rewritten)
    {
        rewritten.Append('[');

        var index = start + 1;

        while (index < sql.Length)
        {
            rewritten.Append(sql[index]);

            if (sql[index] != ']')
            {
                index++;
                continue;
            }

            if (index + 1 < sql.Length && sql[index + 1] == ']')
            {
                rewritten.Append(sql[index + 1]);
                index += 2;
                continue;
            }

            return index + 1;
        }

        return sql.Length;
    }

    private static int AppendLineComment(string sql, int start, StringBuilder rewritten)
    {
        var index = start;

        while (index < sql.Length)
        {
            var current = sql[index++];
            rewritten.Append(current);

            if (current is '\r' or '\n')
            {
                break;
            }
        }

        return index;
    }

    private static int AppendBlockComment(string sql, int start, StringBuilder rewritten)
    {
        var index = start;
        var depth = 0;

        while (index < sql.Length)
        {
            if (index + 1 < sql.Length && sql[index] == '/' && sql[index + 1] == '*')
            {
                rewritten.Append("/*");
                index += 2;
                depth++;
                continue;
            }

            if (index + 1 < sql.Length && sql[index] == '*' && sql[index + 1] == '/')
            {
                rewritten.Append("*/");
                index += 2;
                depth--;

                if (depth == 0)
                {
                    break;
                }

                continue;
            }

            rewritten.Append(sql[index++]);
        }

        return index;
    }

    private static bool TryGetDollarQuoteDelimiter(string sql, int start, out string delimiter)
    {
        var end = start + 1;

        while (end < sql.Length && IsParameterNamePart(sql[end]))
        {
            end++;
        }

        if (end < sql.Length && sql[end] == '$')
        {
            delimiter = sql[start..(end + 1)];
            return true;
        }

        delimiter = string.Empty;
        return false;
    }

    private static int AppendDollarQuotedString(
        string sql,
        int start,
        string delimiter,
        StringBuilder rewritten
    )
    {
        var contentStart = start + delimiter.Length;
        var closing = sql.IndexOf(delimiter, contentStart, StringComparison.Ordinal);

        if (closing < 0)
        {
            rewritten.Append(sql.AsSpan(start));
            return sql.Length;
        }

        var end = closing + delimiter.Length;
        rewritten.Append(sql.AsSpan(start, end - start));
        return end;
    }

    private static bool IsParameterNameStart(char value) => char.IsLetter(value) || value == '_';

    private static bool IsParameterNamePart(char value) => char.IsLetterOrDigit(value) || value == '_';

    private static bool IsUnquotedIdentifierPart(char value) => IsParameterNamePart(value) || value == '$';
}
