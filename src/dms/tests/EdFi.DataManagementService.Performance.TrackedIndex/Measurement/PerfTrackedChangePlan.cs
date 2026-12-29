// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Measurement;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Measurement;

/// <summary>
/// One operator that reads a resource tracked-change table in an actual plan.
/// </summary>
/// <param name="Table">The table's name in <c>tracked_changes_edfi</c>.</param>
/// <param name="Reference">
/// The plan's name for this use of the table: its alias, and on SQL Server the reference number that
/// tells two uses under one alias apart. A key lookup carries the reference it completes.
/// </param>
/// <param name="Index">The index read, or null for a heap read.</param>
/// <param name="Operator">The provider's own operator name.</param>
/// <param name="SeekColumns">
/// The table's own columns that bound a direct index read, in plan order. A column that only filters
/// rows after they are read is not among them, and a full, bitmap or heap read has none.
/// </param>
/// <param name="IsLookup">Whether SQL Server returns to the clustered index for missing columns.</param>
/// <param name="Executions">How often the operator ran; zero means it is in the plan but never ran.</param>
/// <param name="Rows">The rows it returned over all executions.</param>
internal sealed record PerfTrackedTableAccess(
    string Table,
    string Reference,
    string? Index,
    string Operator,
    IReadOnlyList<string> SeekColumns,
    bool IsLookup,
    long Executions,
    double Rows
);

internal enum PerfAntiJoinForm
{
    Hash,
    Merge,

    /// <summary>
    /// A nested loop whose inner side is an index probe bounded by a value of the outer row. A join
    /// filter may still remove some of the few rows each probe returns.
    /// </summary>
    IndexProbe,

    /// <summary>
    /// A nested loop that reads its whole inner side for every outer row and compares in a join filter:
    /// the form the evidence protocol prohibits a candidate from acquiring.
    /// </summary>
    PerRowJoinFilter,
}

/// <summary>
/// One PostgreSQL anti join, written as such or as an outer join that keeps only unmatched rows.
/// </summary>
/// <param name="Form">How the join finds matches.</param>
/// <param name="JoinType">PostgreSQL's own join type, which tells the two spellings apart.</param>
/// <param name="ProbedTables">The tables on the side that must not match, with their schemas.</param>
/// <param name="JoinFilter">The condition compared row by row, if there is one.</param>
/// <param name="OuterRows">The rows the join looked for matches of, over all executions.</param>
/// <param name="RowsRemovedByJoinFilter">Row pairs the filter rejected, over all executions.</param>
internal sealed record PerfAntiJoin(
    PerfAntiJoinForm Form,
    string JoinType,
    IReadOnlyList<string> ProbedTables,
    string? JoinFilter,
    double OuterRows,
    double RowsRemovedByJoinFilter
);

/// <summary>
/// What a raw actual plan says about tracked-change tables and anti joins. A plan it cannot interpret is
/// refused, because an operator it silently skipped would read as an absent scan or lookup.
/// </summary>
internal sealed partial record PerfTrackedChangePlan(
    IReadOnlyList<PerfTrackedTableAccess> Accesses,
    IReadOnlyList<PerfAntiJoin> AntiJoins
)
{
    private const string TrackedSchema = "tracked_changes_edfi";

    private static readonly XNamespace _showplan = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    /// <summary>
    /// Anti joins are read on PostgreSQL only: the hazard is specific to its planner.
    /// </summary>
    public static PerfTrackedChangePlan Read(PerfProvider provider, string actualPlan)
    {
        if (provider == PerfProvider.Mssql)
        {
            return new PerfTrackedChangePlan(ReadMssqlAccesses(XDocument.Parse(actualPlan)), []);
        }

        using JsonDocument document = JsonDocument.Parse(actualPlan);
        List<PerfTrackedTableAccess> accesses = [];
        List<PerfAntiJoin> antiJoins = [];
        foreach (JsonElement node in Subtree(document.RootElement[0].GetProperty("Plan")))
        {
            if (ReadPostgresqlAccess(node) is { } access)
            {
                accesses.Add(access);
            }

            if (ReadAntiJoin(node) is { } antiJoin)
            {
                antiJoins.Add(antiJoin);
            }
        }

        return new PerfTrackedChangePlan(accesses, antiJoins);
    }

    private static List<PerfTrackedTableAccess> ReadMssqlAccesses(XDocument plan)
    {
        List<PerfTrackedTableAccess> accesses = [];
        foreach (XElement table in plan.Descendants(_showplan + "Object"))
        {
            if (Name(table, "Schema") != TrackedSchema)
            {
                continue;
            }

            XElement scan = table.Parent!;
            XElement relOp = scan.Parent!;
            XElement[] counters =
            [
                .. relOp
                    .Elements(_showplan + "RunTimeInformation")
                    .Elements(_showplan + "RunTimeCountersPerThread"),
            ];
            if (scan.Name != _showplan + "IndexScan" || counters.Length == 0)
            {
                throw Uninterpretable(
                    $"{scan.Name.LocalName} on {Name(table, "Table")} is not an executed index operator"
                );
            }

            string? referenceId = (string?)table.Attribute("TableReferenceId");
            accesses.Add(
                new PerfTrackedTableAccess(
                    Name(table, "Table"),
                    Name(table, "Alias") + (referenceId is null ? "" : $"#{referenceId}"),
                    Name(table, "Index"),
                    (string)relOp.Attribute("PhysicalOp")!,
                    [
                        // RangeExpressions, the values compared with, also hold column references.
                        .. scan.Elements(_showplan + "SeekPredicates")
                            .Descendants(_showplan + "RangeColumns")
                            .Elements(_showplan + "ColumnReference")
                            .Select(column => (string)column.Attribute("Column")!),
                    ],
                    (string?)scan.Attribute("Lookup") is "1" or "true",
                    counters.Sum(thread => (long)thread.Attribute("ActualExecutions")!),
                    counters.Sum(thread => (long)thread.Attribute("ActualRows")!)
                )
            );
        }

        return accesses;
    }

    private static string Name(XElement element, string attribute) =>
        (string?)element.Attribute(attribute) is { } quoted
            ? quoted.Trim('[', ']')
            : throw Uninterpretable($"an {element.Name.LocalName} has no {attribute}");

    private static PerfTrackedTableAccess? ReadPostgresqlAccess(JsonElement node)
    {
        if (Text(node, "Relation Name") is not { } table)
        {
            return null;
        }

        // Live and tracked tables share their names, and only a VERBOSE plan names the schema.
        if (RequiredText(node, "Schema") != TrackedSchema)
        {
            return null;
        }

        string nodeType = RequiredText(node, "Node Type");
        string alias = RequiredText(node, "Alias");
        double loops = RequiredNumber(node, "Actual Loops");
        double rows = RequiredNumber(node, "Actual Rows") * loops;
        return nodeType switch
        {
            "Seq Scan" => new(table, alias, null, nodeType, [], false, (long)loops, rows),
            "Index Scan" or "Index Only Scan" => new(
                table,
                alias,
                RequiredText(node, "Index Name"),
                nodeType,
                [
                    .. ColumnReferences(Text(node, "Index Cond"))
                        .Where(column => column.Alias == alias)
                        .Select(column => column.Column),
                ],
                false,
                (long)loops,
                rows
            ),
            // Its index is named below it, on nodes that name no table. It is never a qualifying seek.
            "Bitmap Heap Scan" => new(
                table,
                alias,
                string.Join(
                    ", ",
                    Subtree(node).Select(child => Text(child, "Index Name")).Where(name => name is not null)
                ),
                nodeType,
                [],
                false,
                (long)loops,
                rows
            ),
            _ => throw Uninterpretable($"'{nodeType}' on tracked table {table} is unknown"),
        };
    }

    private static PerfAntiJoin? ReadAntiJoin(JsonElement node)
    {
        if (Text(node, "Join Type") is not { } joinType)
        {
            return null;
        }

        JsonElement outer = Child(node, "Outer");
        JsonElement inner = Child(node, "Inner");
        string nodeType = RequiredText(node, "Node Type");
        JsonElement probed;
        switch (joinType)
        {
            case "Anti":
            case "Left" when KeepsOnlyUnmatched(node, inner):
                probed = inner;
                break;
            case "Right Anti":
            case "Right" when KeepsOnlyUnmatched(node, outer):
                probed = outer;
                break;
            case "Inner" or "Left" or "Right" or "Full" or "Semi" or "Right Semi":
                return null;
            default:
                throw Uninterpretable($"join type '{joinType}' is unknown");
        }

        string? joinFilter = Text(node, "Join Filter");
        double loops = RequiredNumber(node, "Actual Loops");
        JsonElement kept = joinType.StartsWith("Right", StringComparison.Ordinal) ? inner : outer;
        return new PerfAntiJoin(
            nodeType switch
            {
                "Hash Join" => PerfAntiJoinForm.Hash,
                "Merge Join" => PerfAntiJoinForm.Merge,
                "Nested Loop" when IsProbedByIndex(outer, inner) => PerfAntiJoinForm.IndexProbe,
                "Nested Loop" when joinFilter is not null => PerfAntiJoinForm.PerRowJoinFilter,
                _ => throw Uninterpretable($"a '{nodeType}' anti join has no recognizable condition"),
            },
            joinType,
            [
                .. Subtree(probed)
                    .Where(child => Text(child, "Relation Name") is not null)
                    .Select(child => $"{RequiredText(child, "Schema")}.{Text(child, "Relation Name")}"),
            ],
            joinFilter,
            RequiredNumber(kept, "Actual Rows") * RequiredNumber(kept, "Actual Loops"),
            // PostgreSQL leaves the counter out when it is not kept, and reports it per loop.
            (
                node.TryGetProperty("Rows Removed by Join Filter", out JsonElement removed)
                    ? removed.GetDouble()
                    : 0
            ) * loops
        );
    }

    /// <summary>
    /// An outer join is an anti join when it then keeps only rows whose optional side is null.
    /// </summary>
    private static bool KeepsOnlyUnmatched(JsonElement join, JsonElement optionalSide)
    {
        HashSet<string> aliases = Aliases(optionalSide);
        return ColumnReferences(Text(join, "Filter"))
            .Any(column => column.IsNullTest && aliases.Contains(column.Alias));
    }

    /// <summary>
    /// Whether an index condition inside the inner side compares with a value of the outer row, so each
    /// outer row reads only its own part of the index.
    /// </summary>
    private static bool IsProbedByIndex(JsonElement outer, JsonElement inner)
    {
        HashSet<string> aliases = Aliases(outer);
        return Subtree(inner)
            .SelectMany(node => ColumnReferences(Text(node, "Index Cond")))
            .Any(column => aliases.Contains(column.Alias));
    }

    private static HashSet<string> Aliases(JsonElement node) =>
        [.. Subtree(node).Select(child => Text(child, "Alias")).OfType<string>()];

    private static IEnumerable<JsonElement> Subtree(JsonElement node) =>
        node.TryGetProperty("Plans", out JsonElement children)
            ? children.EnumerateArray().SelectMany(Subtree).Prepend(node)
            : [node];

    private static JsonElement Child(JsonElement join, string relationship)
    {
        JsonElement[] children =
        [
            .. join.GetProperty("Plans")
                .EnumerateArray()
                .Where(child => Text(child, "Parent Relationship") == relationship),
        ];
        return children.Length == 1
            ? children[0]
            : throw Uninterpretable($"a join has {children.Length} {relationship} sides");
    }

    private static string? Text(JsonElement node, string property) =>
        node.TryGetProperty(property, out JsonElement value) ? value.GetString() : null;

    private static string RequiredText(JsonElement node, string property) =>
        Text(node, property) ?? throw Uninterpretable($"a '{Text(node, "Node Type")}' has no '{property}'");

    private static double RequiredNumber(JsonElement node, string property) =>
        node.TryGetProperty(property, out JsonElement value)
            ? value.GetDouble()
            : throw Uninterpretable($"a '{Text(node, "Node Type")}' has no '{property}'");

    private static PerfObservationException Uninterpretable(string reason) =>
        new($"The actual plan cannot be interpreted: {reason}.");

    private readonly record struct ColumnReference(string Alias, string Column, bool IsNullTest);

    /// <summary>
    /// The <c>alias.column</c> references of an expression as EXPLAIN prints it. String literals and lone
    /// quoted names are matched too, so that nothing inside them is taken for a reference.
    /// </summary>
    private static IEnumerable<ColumnReference> ColumnReferences(string? expression) =>
        ExpressionToken()
            .Matches(expression ?? "")
            .Where(match => match.Groups["alias"].Success)
            .Select(match => new ColumnReference(
                Unquote(match.Groups["alias"].Value),
                Unquote(match.Groups["column"].Value),
                match.Groups["isNull"].Success
            ));

    private static string Unquote(string identifier) =>
        identifier.StartsWith('"')
            ? identifier[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal)
            : identifier;

    [GeneratedRegex(
        """
        '(?:[^']|'')*'
        |(?<alias>"(?:[^"]|"")+"|[a-z_][a-z0-9_$]*)\.(?<column>"(?:[^"]|"")+"|[a-z_][a-z0-9_$]*)(?<isNull>\ IS\ NULL)?
        |"(?:[^"]|"")+"
        """,
        RegexOptions.IgnorePatternWhitespace
    )]
    private static partial Regex ExpressionToken();
}
