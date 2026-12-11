// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text;
using System.Text.Json.Nodes;

namespace KeysetSpike;

/// <summary>
/// One row of <c>pg_prepared_statements</c> as the replay window records it: the full prepared
/// text, its parameter types as <c>parameter_types::text[]</c> prints them, the plan counts, and the
/// backend that reported it.
/// </summary>
public sealed record PreparedEntry(
    string Statement,
    IReadOnlyList<string> ParameterTypes,
    long GenericPlans,
    long CustomPlans,
    int BackendPid
);

/// <summary>A statement rewritten the way Npgsql prepares it, with its names in <c>$k</c> order.</summary>
public sealed record PreparedText(string Text, IReadOnlyList<string> ParameterNames);

/// <summary>
/// One distinct keyset reader the window must have prepared: the first batch statement that
/// produced it, its expected prepared text, and the expected type of each <c>$k</c>.
/// </summary>
public sealed record ExpectedReader(
    int Statement,
    string Text,
    IReadOnlyList<string> ParameterNames,
    IReadOnlyList<string> ParameterTypes
);

public sealed record PreparedCoverageVerdict(
    bool Counts,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<ExpectedReader> ExpectedReaders,
    int ObservedEntries,
    int InspectingBackendPid,
    int Executions,
    IReadOnlyList<int> ReplayBackendPids
)
{
    public JsonObject ToJson() =>
        new()
        {
            ["rule"] = "DMS-1694 spec §7.3 generic-plan window rule",
            ["counts"] = Counts,
            ["reasons"] = new JsonArray([.. Reasons.Select(reason => (JsonNode)reason)]),
            ["inspectingBackendPid"] = InspectingBackendPid,
            ["executions"] = Executions,
            ["replayBackendPids"] = new JsonArray([.. ReplayBackendPids.Select(pid => (JsonNode)pid)]),
            ["observedEntries"] = ObservedEntries,
            ["expectedReaders"] = new JsonArray([
                .. ExpectedReaders.Select(reader =>
                    (JsonNode)
                        new JsonObject
                        {
                            ["statement"] = reader.Statement,
                            ["sha256"] = KeysetSpikeRunner.Sha256(reader.Text),
                            ["parameterNames"] = new JsonArray([
                                .. reader.ParameterNames.Select(name => (JsonNode)name),
                            ]),
                            ["parameterTypes"] = new JsonArray([
                                .. reader.ParameterTypes.Select(type => (JsonNode)type),
                            ]),
                        }
                ),
            ]),
        };
}

/// <summary>
/// Evaluates the DMS-1694 generic-plan window rule (spec §7.3) for one story-branch replay window:
/// every keyset reader of the replayed batch must have been prepared exactly once, under the expected
/// parameter types, on the inspecting connection, with at least one generic plan, and every execution
/// of the window must have run on that connection. Pure: it reads the batch text, its recorded binding,
/// the backend pid each execution's connection reported, and the recorded <c>pg_prepared_statements</c>
/// rows.
/// </summary>
/// <remarks>
/// Expected and observed statements are matched on text, never on counts, so a substituted reader
/// fails even when the counts agree. The converter mirrors Npgsql 8's named-parameter rewrite; if it
/// diverged, the expected texts would match nothing and the window would fail, never pass.
/// Texts are compared raw and ordinally, whitespace included, because the server identifies a
/// prepared statement by the exact text Npgsql sends: an expected reader matches exactly one entry,
/// and readers that differ only in whitespace are distinct readers, each needing its own entry.
/// </remarks>
public static class PreparedStatementCoverage
{
    /// <summary>The text every keyset reader contains, and the selecting statement does not.</summary>
    public const string CarrierMarker = "current_setting('dms.page_keyset', true)";

    public const string KeysetParameterName = "page_document_ids";

    public const string KeysetTypeName = "bigint[]";

    /// <summary>The expected type of a parameter production binds untyped: the server infers it.</summary>
    public const string InferredType = "*";

    public static PreparedCoverageVerdict Evaluate(
        string batchSql,
        IReadOnlyList<SpikeParameterSpec> parameters,
        IReadOnlyList<PreparedEntry> entries,
        int inspectingBackendPid,
        IReadOnlyList<int> replayBackendPids,
        int executions
    )
    {
        List<string> reasons = [];
        IReadOnlyList<ExpectedReader> expected = ExpectedReaders(batchSql, parameters, reasons);
        if (expected.Count == 0)
        {
            reasons.Add("The batch has no keyset readers, so the rule cannot be evaluated.");
        }

        // pg_prepared_statements is session-local, so an execution on another backend left plans the
        // inspection never reads.
        if (replayBackendPids.Count != executions)
        {
            reasons.Add(
                $"Expected one replay backend observation per execution ({executions}); "
                    + $"recorded {replayBackendPids.Count}."
            );
        }

        foreach (
            IGrouping<int, int> other in replayBackendPids
                .Select((pid, index) => (Pid: pid, Execution: index + 1))
                .Where(observation => observation.Pid != inspectingBackendPid)
                .GroupBy(observation => observation.Pid, observation => observation.Execution)
        )
        {
            reasons.Add(
                $"Replay execution{(other.Count() > 1 ? "s" : "")} {string.Join(", ", other)} ran on backend "
                    + $"{other.Key}, not the inspecting backend {inspectingBackendPid}."
            );
        }

        int[] pids = [.. entries.Select(entry => entry.BackendPid).Distinct().Order()];
        if (pids.Length > 1)
        {
            reasons.Add(
                $"Ambiguous: the entries come from backends {string.Join(", ", pids)}, not one connection."
            );
        }
        else if (pids.Length == 1 && pids[0] != inspectingBackendPid)
        {
            reasons.Add(
                $"The entries come from backend {pids[0]}, not the inspecting backend {inspectingBackendPid}."
            );
        }

        List<(PreparedEntry Entry, string Text)> observed =
        [
            .. entries.Select(entry => (entry, entry.Statement)),
        ];

        foreach (ExpectedReader reader in expected)
        {
            List<PreparedEntry> matches =
            [
                .. observed
                    .Where(item => string.Equals(item.Text, reader.Text, StringComparison.Ordinal))
                    .Select(item => item.Entry),
            ];
            string name = $"reader (statement {reader.Statement}, {Preview(reader.Text)})";
            if (matches.Count == 0)
            {
                reasons.Add($"Missing {name}: no prepared statement has its text.");
                continue;
            }

            if (matches.Count > 1)
            {
                reasons.Add(SplitReason(name, matches));
                continue;
            }

            PreparedEntry found = matches[0];
            if (!TypesMatch(reader.ParameterTypes, found.ParameterTypes))
            {
                reasons.Add(
                    $"Type mismatch for {name}: expected {Types(reader.ParameterTypes)}, "
                        + $"prepared {Types(found.ParameterTypes)}."
                );
            }

            if (found.GenericPlans <= 0)
            {
                reasons.Add($"No generic plan for {name}.");
            }
        }

        HashSet<string> expectedTexts = [.. expected.Select(reader => reader.Text)];
        foreach (
            (PreparedEntry entry, string text) in observed.Where(item =>
                item.Text.Contains(CarrierMarker, StringComparison.Ordinal)
                && !expectedTexts.Contains(item.Text)
            )
        )
        {
            reasons.Add(
                $"Unexpected keyset reader prepared under {Types(entry.ParameterTypes)}: {Preview(text)}."
            );
        }

        return new PreparedCoverageVerdict(
            reasons.Count == 0,
            reasons,
            expected,
            entries.Count,
            inspectingBackendPid,
            executions,
            replayBackendPids
        );
    }

    /// <summary>
    /// The distinct keyset readers of a batch, in batch order: each statement containing
    /// <see cref="CarrierMarker" />, converted, and deduplicated only when its converted text is
    /// byte-identical to an earlier one's, so version fences count once only when Npgsql sends them
    /// alike. A referenced name the binding does not carry is a reason.
    /// </summary>
    public static IReadOnlyList<ExpectedReader> ExpectedReaders(
        string batchSql,
        IReadOnlyList<SpikeParameterSpec> parameters,
        ICollection<string>? reasons = null
    )
    {
        List<ExpectedReader> readers = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (SpikePgsqlStatement statement in SpikePgsqlPlanCapture.Split(batchSql))
        {
            if (!statement.Sql.Contains(CarrierMarker, StringComparison.Ordinal))
            {
                continue;
            }

            PreparedText converted = Convert(statement.Sql);
            if (!seen.Add(converted.Text))
            {
                continue;
            }

            List<string> types = [];
            foreach (string parameterName in converted.ParameterNames)
            {
                types.Add(ExpectedType(statement.Number, parameterName, parameters, reasons));
            }

            readers.Add(
                new ExpectedReader(statement.Number, converted.Text, converted.ParameterNames, types)
            );
        }

        return readers;
    }

    /// <summary>
    /// Rewrites one statement the way Npgsql 8 rewrites named parameters: each <c>@name</c> outside a
    /// string literal, quoted identifier, or comment becomes <c>$k</c>, where <c>k</c> is the order in
    /// which that name (case-insensitively) first appears in the statement. Nothing else changes, so
    /// the statement's whitespace, as <see cref="SpikePgsqlPlanCapture.Split" /> keeps it, is kept.
    /// </summary>
    public static PreparedText Convert(string statementSql)
    {
        StringBuilder text = new(statementSql.Length);
        List<string> names = [];
        Dictionary<string, int> numbers = new(StringComparer.OrdinalIgnoreCase);
        int index = 0;
        while (index < statementSql.Length)
        {
            char character = statementSql[index];
            switch (character)
            {
                case '\'':
                case '"':
                {
                    int end = QuotedEnd(statementSql, index, character);
                    text.Append(statementSql, index, end - index);
                    index = end;
                    break;
                }
                case '-' when Peek(statementSql, index + 1) == '-':
                {
                    int end = statementSql.IndexOf('\n', index);
                    end = end < 0 ? statementSql.Length : end;
                    text.Append(statementSql, index, end - index);
                    index = end;
                    break;
                }
                case '/' when Peek(statementSql, index + 1) == '*':
                {
                    int end = statementSql.IndexOf("*/", index + 2, StringComparison.Ordinal);
                    if (end < 0)
                    {
                        throw Unsupported("an unterminated block comment");
                    }

                    text.Append(statementSql, index, end + 2 - index);
                    index = end + 2;
                    break;
                }
                case '$'
                    when Peek(statementSql, index + 1) is char next && (next == '$' || char.IsLetter(next)):
                    throw Unsupported("dollar quoting");
                case '@' when Peek(statementSql, index + 1) is char first && IsNameStart(first):
                {
                    int end = index + 2;
                    while (end < statementSql.Length && IsNamePart(statementSql[end]))
                    {
                        end++;
                    }

                    string name = statementSql[(index + 1)..end];
                    if (!numbers.TryGetValue(name, out int number))
                    {
                        names.Add(name);
                        number = names.Count;
                        numbers[name] = number;
                    }

                    text.Append('$').Append(number);
                    index = end;
                    break;
                }
                default:
                    text.Append(character);
                    index++;
                    break;
            }
        }

        return new PreparedText(text.ToString(), names);
    }

    /// <summary>
    /// Why several prepared entries matching one reader's raw text reject it: distinct parameter-type
    /// lists, or repeated identical entries. Each names every entry it rejects.
    /// </summary>
    private static string SplitReason(string name, IReadOnlyList<PreparedEntry> matches)
    {
        int typeLists = matches
            .Select(match => string.Join('\u001f', match.ParameterTypes))
            .Distinct(StringComparer.Ordinal)
            .Count();

        if (typeLists > 1)
        {
            return $"Prepared-statement split for {name}: prepared under {matches.Count} parameter-type lists "
                + string.Join(" and ", matches.Select(match => Types(match.ParameterTypes)))
                + ".";
        }

        return $"Prepared-statement split for {name}: {matches.Count} entries share its raw text and "
            + $"parameter types {Types(matches[0].ParameterTypes)}; their plan counts are not combined.";
    }

    private static string ExpectedType(
        int statement,
        string parameterName,
        IReadOnlyList<SpikeParameterSpec> parameters,
        ICollection<string>? reasons
    )
    {
        if (string.Equals(parameterName, KeysetParameterName, StringComparison.OrdinalIgnoreCase))
        {
            return KeysetTypeName;
        }

        SpikeParameterSpec? bound = parameters.FirstOrDefault(parameter =>
            string.Equals(parameter.BareName, parameterName, StringComparison.OrdinalIgnoreCase)
        );
        if (bound is null)
        {
            reasons?.Add(
                $"Reader statement {statement} references @{parameterName}, which the window's binding does not carry."
            );
            return "<unbound>";
        }

        return ParityCheck.ExpectedType(bound);
    }

    private static bool TypesMatch(IReadOnlyList<string> expected, IReadOnlyList<string> observed) =>
        expected.Count == observed.Count
        && expected
            .Zip(observed)
            .All(pair =>
                pair.First == InferredType || string.Equals(pair.First, pair.Second, StringComparison.Ordinal)
            );

    private static int QuotedEnd(string sql, int start, char quote)
    {
        int index = start + 1;
        while (index < sql.Length)
        {
            if (sql[index] == quote)
            {
                if (Peek(sql, index + 1) == quote)
                {
                    index += 2;
                    continue;
                }

                return index + 1;
            }

            index++;
        }

        throw Unsupported(
            quote == '\'' ? "an unterminated string literal" : "an unterminated quoted identifier"
        );
    }

    private static bool IsNameStart(char character) => char.IsAsciiLetter(character) || character == '_';

    private static bool IsNamePart(char character) =>
        char.IsAsciiLetterOrDigit(character) || character == '_';

    private static char? Peek(string text, int index) => index < text.Length ? text[index] : null;

    private static string Types(IReadOnlyList<string> types) => "(" + string.Join(", ", types) + ")";

    private static string Preview(string text) =>
        KeysetSpikeRunner.Sha256(text)[..12] + " " + (text.Length > 120 ? text[..120] + "..." : text);

    private static InvalidOperationException Unsupported(string construct) =>
        new(
            $"The statement contains {construct}, which the prepared-text converter refuses rather than misconvert."
        );
}
