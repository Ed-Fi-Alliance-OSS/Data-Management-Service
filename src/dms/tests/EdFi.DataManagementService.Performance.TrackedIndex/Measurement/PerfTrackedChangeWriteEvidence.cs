// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Fixtures;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.Harness.Results;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;
using Microsoft.Data.SqlClient;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Measurement;

/// <summary>
/// The evidence of one bulk insert, all of it from a single execution. A second one would run against a
/// changed table, so unlike a read the timed execution is itself the instrumented one.
/// </summary>
/// <param name="ShapeId">The write shape.</param>
/// <param name="Variant">The variant whose indexes the tracked table was seen to have.</param>
/// <param name="Sql">The statement that ran, without the instrumentation around it.</param>
/// <param name="ElapsedMs">
/// Client-side time to the end of the command, comparable only within one provider. It includes
/// planning, reading the input in order, the commit, instrumentation and returning the plan.
/// </param>
/// <param name="InsertedRows">The rows found in the tracked table afterwards, equal to the input.</param>
/// <param name="Reads">
/// PostgreSQL shared buffers hit plus read at the plan root, or SQL Server logical reads over all tables.
/// Both include reading the input.
/// </param>
/// <param name="ActualPlan">The raw EXPLAIN JSON or showplan XML.</param>
/// <param name="StatisticsText">The raw SQL Server STATISTICS IO and TIME text, null on PostgreSQL.</param>
internal sealed record PerfTrackedChangeWriteEvidence(
    string ShapeId,
    PerfVariant Variant,
    string Sql,
    double ElapsedMs,
    long InsertedRows,
    long Reads,
    string ActualPlan,
    string? StatisticsText
)
{
    private const int CommandTimeoutSeconds = 600;

    private static readonly XNamespace _showplan = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    /// <summary>
    /// Inserts one input and commits. Whatever the outcome, the database is no longer what it was, so
    /// evidence that is refused cannot be captured again without restoring it.
    /// </summary>
    public static async Task<PerfTrackedChangeWriteEvidence> CaptureAsync(
        DbConnection connection,
        PerfTrackedChangeWriteInput input,
        PerfVariant variant
    )
    {
        PerfProvider provider = connection is SqlConnection ? PerfProvider.Mssql : PerfProvider.Postgresql;
        string[] deployed =
        [
            .. (await PerfTrackedIndexDefinition.ReadDeployedAsync(connection, provider))
                .Where(index => index.Table == input.Shape.ResourceName)
                .Select(index => index.Name),
        ];
        string[] expected = IndexesOf(provider, input, variant);
        if (!deployed.ToHashSet().SetEquals(expected))
        {
            throw Refused(
                input,
                $"the {variant} has indexes [{string.Join(", ", deployed)}], not [{string.Join(", ", expected)}]"
            );
        }

        if (connection is SqlConnection sqlConnection)
        {
            await using DbCommand insert = PerfSeederDatabase.CreateCommand(connection, input.InsertSql);
            MssqlPlanCaptureResult captured = await MssqlPlanCapture.CaptureAsync(
                sqlConnection,
                insert,
                onRow: null
            );
            return FromMssql(input, variant, captured, await CountInsertedAsync());
        }

        // Without TIMING OFF every node would read the clock for every row.
        await using DbCommand explain = PerfSeederDatabase.CreateCommand(
            connection,
            $"EXPLAIN (ANALYZE, BUFFERS, VERBOSE, TIMING OFF, FORMAT JSON)\n{input.InsertSql}"
        );
        explain.CommandTimeout = CommandTimeoutSeconds;
        long started = Stopwatch.GetTimestamp();
        object? plan = await explain.ExecuteScalarAsync();
        TimeSpan elapsed = Stopwatch.GetElapsedTime(started);
        return FromPostgresql(
            input,
            variant,
            elapsed,
            plan as string ?? throw Refused(input, "it was explained without a plan"),
            await CountInsertedAsync()
        );

        Task<long> CountInsertedAsync() =>
            PerfSeederDatabase.ExecuteScalarAsync(connection, input.CountInsertedSql);
    }

    /// <summary>
    /// Holds the stored plan to what it was held to when it was captured, for a sample that is read back.
    /// </summary>
    public void RequirePlan(PerfProvider provider, PerfTrackedChangeWriteInput input)
    {
        if (provider == PerfProvider.Postgresql)
        {
            RequirePostgresqlPlan(input, ActualPlan);
        }
        else
        {
            RequireMssqlPlan(input, Variant, [ActualPlan]);
        }
    }

    internal static PerfTrackedChangeWriteEvidence FromPostgresql(
        PerfTrackedChangeWriteInput input,
        PerfVariant variant,
        TimeSpan elapsed,
        string explainJson,
        long insertedRows
    )
    {
        // ParseMetrics refuses a root without buffer counters.
        PerfDatabaseMetrics metrics = PgsqlPlanCapture.ParseMetrics(explainJson);
        RequirePostgresqlPlan(input, explainJson);
        return Create(
            input,
            variant,
            elapsed,
            insertedRows,
            metrics.BuffersHit!.Value + metrics.BuffersRead!.Value,
            explainJson,
            statisticsText: null
        );
    }

    /// <summary>
    /// PostgreSQL's plan does not show which indexes an insert maintains. The catalog does, and
    /// <see cref="CaptureAsync"/> reads it first. Only the input the plan scans tells the two kinds of
    /// insert into one table apart.
    /// </summary>
    private static void RequirePostgresqlPlan(PerfTrackedChangeWriteInput input, string explainJson)
    {
        JsonArray plans = JsonNode.Parse(explainJson)!.AsArray();
        JsonNode root = plans[0]!["Plan"]!;
        decimal? sourceRows = root["Plans"]?[0]?["Actual Rows"]?.GetValue<decimal>();
        if (
            plans.Count != 1
            || (string?)root["Operation"] != "Insert"
            || (string?)root["Schema"] != "tracked_changes_edfi"
            || (string?)root["Relation Name"] != input.Shape.ResourceName
            || sourceRows != input.Rows
        )
        {
            throw Refused(
                input,
                $"its plan is a {root["Operation"]} of {sourceRows} rows on {root["Schema"]}.{root["Relation Name"]}"
            );
        }

        RequireSource(
            input,
            [
                .. Subtree(root)
                    .Where(node => node["Relation Name"] is not null && node != root)
                    .Select(node => $"{node["Schema"]}.{node["Relation Name"]}"),
            ]
        );
    }

    internal static PerfTrackedChangeWriteEvidence FromMssql(
        PerfTrackedChangeWriteInput input,
        PerfVariant variant,
        MssqlPlanCaptureResult captured,
        long insertedRows
    )
    {
        RequireMssqlPlan(input, variant, captured.ShowplanXmlDocuments);
        return Create(
            input,
            variant,
            captured.Elapsed,
            insertedRows,
            captured.Metrics.LogicalReads!.Value,
            captured.ShowplanXmlDocuments[0],
            captured.StatisticsText
        );
    }

    /// <summary>
    /// SQL Server's plan names every index the insert maintains, which must be those of the variant, and
    /// the input it scans, which must be that of the shape.
    /// </summary>
    private static void RequireMssqlPlan(
        PerfTrackedChangeWriteInput input,
        PerfVariant variant,
        IReadOnlyList<string> showplans
    )
    {
        XElement[] statements =
        [
            .. showplans
                .SelectMany(showplan => XDocument.Parse(showplan).Descendants(_showplan + "Statements"))
                .SelectMany(list => list.Elements()),
        ];
        if (statements is not [{ } statement] || (string?)statement.Attribute("StatementType") != "INSERT")
        {
            throw Refused(input, $"its plan has {statements.Length} statements or is not one insert");
        }

        XElement[] written =
        [
            .. statement
                .Descendants(_showplan + "Object")
                .Where(target => (string?)target.Attribute("Schema") == "[tracked_changes_edfi]"),
        ];
        string[] secondary =
        [
            .. written
                .Where(target => (string?)target.Attribute("IndexKind") == "NonClustered")
                .Select(target => ((string?)target.Attribute("Index") ?? "").Trim('[', ']'))
                .Distinct(),
        ];
        if (
            written.Length == 0
            || Array.Exists(written, target =>
                (string?)target.Attribute("Table") != $"[{input.Shape.ResourceName}]"
            )
            || !secondary.ToHashSet().SetEquals(IndexesOf(PerfProvider.Mssql, input, variant))
        )
        {
            throw Refused(
                input,
                $"its plan writes {written.Length} objects and maintains [{string.Join(", ", secondary)}]"
            );
        }

        RequireSource(
            input,
            [
                .. statement
                    .Descendants(_showplan + "Object")
                    .Where(scanned =>
                        scanned.Parent!.Name == _showplan + "IndexScan"
                        || scanned.Parent.Name == _showplan + "TableScan"
                    )
                    .Select(scanned =>
                        $"{(string?)scanned.Attribute("Schema")}.{(string?)scanned.Attribute("Table")}"
                            .Replace("[", "", StringComparison.Ordinal)
                            .Replace("]", "", StringComparison.Ordinal)
                    ),
            ]
        );
    }

    /// <param name="input">The input that must have been read.</param>
    /// <param name="scanned">The schema and table of every scan in the plan, at any depth.</param>
    private static void RequireSource(PerfTrackedChangeWriteInput input, string[] scanned)
    {
        if (scanned is not [{ } source] || source != input.Table.Table.ToString())
        {
            throw Refused(input, $"its plan reads [{string.Join(", ", scanned)}], not {input.Table.Table}");
        }
    }

    private static IEnumerable<JsonNode> Subtree(JsonNode node) =>
        (node["Plans"]?.AsArray() ?? []).SelectMany(child => Subtree(child!)).Prepend(node);

    private static PerfTrackedChangeWriteEvidence Create(
        PerfTrackedChangeWriteInput input,
        PerfVariant variant,
        TimeSpan elapsed,
        long insertedRows,
        long reads,
        string actualPlan,
        string? statisticsText
    )
    {
        if (insertedRows != input.Rows)
        {
            throw Refused(input, $"{insertedRows} of its {input.Rows} rows are in the table as given");
        }

        if (elapsed <= TimeSpan.Zero || reads <= 0)
        {
            throw Refused(input, $"it took {elapsed} and {reads} reads");
        }

        return new PerfTrackedChangeWriteEvidence(
            input.Shape.Id,
            variant,
            input.InsertSql,
            elapsed.TotalMilliseconds,
            insertedRows,
            reads,
            actualPlan,
            statisticsText
        );
    }

    private static string[] IndexesOf(
        PerfProvider provider,
        PerfTrackedChangeWriteInput input,
        PerfVariant variant
    ) =>
        variant == PerfVariant.Baseline
            ? []
            :
            [
                .. PerfTrackedIndexDefinition
                    .FromOverlay(provider)
                    .Where(index => index.Table == input.Shape.ResourceName)
                    .Select(index => index.Name),
            ];

    private static PerfObservationException Refused(PerfTrackedChangeWriteInput input, string reason) =>
        new($"The evidence of '{input.Shape.Id}' is refused: {reason}.");
}
