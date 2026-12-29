// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using EdFi.DataManagementService.Backend;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.Harness.Results;
using EdFi.DataManagementService.Tests.Integration;
using Microsoft.Data.SqlClient;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Measurement;

/// <summary>
/// The evidence of one measured sample. <paramref name="ElapsedMs"/> and <paramref name="Result"/> come
/// from an execution without instrumentation. <paramref name="Reads"/> and <paramref name="ActualPlan"/>
/// come from an untimed replay of the same bound command right after it, because collecting them slows
/// the statement down.
/// </summary>
/// <param name="ShapeId">The matrix shape the statement was compiled from.</param>
/// <param name="ElapsedMs">Client-side time to the last row, comparable only within one provider.</param>
/// <param name="Result">What the timed execution returned.</param>
/// <param name="Reads">
/// PostgreSQL shared buffers hit plus read at the plan root, or SQL Server logical reads over all tables.
/// </param>
/// <param name="ActualPlan">The raw EXPLAIN JSON or showplan XML of the replay.</param>
/// <param name="StatisticsText">
/// The raw SQL Server STATISTICS IO text <paramref name="Reads"/> was summed from, which can exceed the
/// sum of the plan's own counters. Null on PostgreSQL, whose plan carries the counters.
/// </param>
internal sealed record PerfTrackedChangeReadEvidence(
    string ShapeId,
    double ElapsedMs,
    PerfTrackedChangeStatementResult Result,
    long Reads,
    string ActualPlan,
    string? StatisticsText
)
{
    internal const string FreshPlanning = "0 prepared statements, force_custom_plan";

    private const int CommandTimeoutSeconds = 600;

    private static readonly XNamespace _showplan = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    /// <summary>
    /// Makes the next execution compile its own plan. Shapes that differ only in their window or claim
    /// share one SQL text, so without this SQL Server would run each with the plan of whichever came
    /// first. Production does reuse plans that way; this benchmark measures each shape on its own plan and
    /// says nothing about reused ones. Call it before the warm-ups of a shape, never between its samples.
    /// PostgreSQL needs nothing here because the benchmark connection keeps no plan.
    /// </summary>
    public static async Task DiscardCachedPlansAsync(DbConnection connection)
    {
        if (connection is not SqlConnection)
        {
            return;
        }

        await using DbCommand command = connection.CreateCommand();
        command.CommandText = "ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;";
        await command.ExecuteNonQueryAsync();
    }

    public static async Task<PerfTrackedChangeReadEvidence> CaptureAsync(
        DbConnection connection,
        PerfTrackedChangeStatementInput input,
        long expectedValue
    )
    {
        await using DbTransaction transaction = await connection.BeginTransactionAsync();
        (TimeSpan elapsed, IReadOnlyList<object[]> rows) =
            await PerfTrackedChangeStatementExecutor.ExecuteAsync(connection, transaction, input);
        PerfTrackedChangeStatementResult result = PerfTrackedChangeStatementResult.FromRows(input, rows);

        if (connection is SqlConnection sqlConnection)
        {
            await using DbCommand command = ProductionCommandBinding.CreateCommand(
                connection,
                transaction,
                input.Command
            );
            List<object[]> replayedRows = [];
            MssqlPlanCaptureResult replay = await MssqlPlanCapture.CaptureAsync(
                sqlConnection,
                command,
                replayedRows.Add
            );
            IReadOnlyList<long> planExecutions = await ReadPlanExecutionsAsync(
                connection,
                transaction,
                OneActualStatement(input, replay.ShowplanXmlDocuments)
            );
            return FromMssql(input, expectedValue, elapsed, result, replayedRows, replay, planExecutions);
        }

        // VERBOSE names each table's schema, without which a live and a tracked table look the same.
        RelationalCommand explain = new(
            $"EXPLAIN (ANALYZE, BUFFERS, VERBOSE, FORMAT JSON)\n{input.Command.CommandText}",
            input.Command.Parameters
        );
        await using DbCommand explainCommand = ProductionCommandBinding.CreateCommand(
            connection,
            transaction,
            explain
        );
        explainCommand.CommandTimeout = CommandTimeoutSeconds;
        string explainJson =
            await explainCommand.ExecuteScalarAsync() as string
            ?? throw new PerfObservationException($"'{input.ShapeId}' was explained without a plan.");
        await using DbCommand planningCommand = connection.CreateCommand();
        planningCommand.Transaction = transaction;
        planningCommand.CommandText = """
            SELECT COUNT(*) || ' prepared statements, ' || current_setting('plan_cache_mode')
            FROM pg_prepared_statements;
            """;
        string? planning = await planningCommand.ExecuteScalarAsync() as string;
        return FromPostgresql(input, expectedValue, elapsed, result, explainJson, planning);
    }

    /// <summary>
    /// Holds the stored plan to what it was held to when it was captured, for a sample that is read back.
    /// What the session said about reused plans is not stored, so only the capture can check it.
    /// </summary>
    public void RequirePlan(PerfProvider provider, PerfTrackedChangeStatementInput input)
    {
        if (provider == PerfProvider.Postgresql)
        {
            RequirePostgresqlPlan(input, Result, ActualPlan);
        }
        else
        {
            RequireMssqlPlan(input, [ActualPlan]);
        }
    }

    /// <param name="planning">
    /// What the session reports about reusing plans. Only without any reuse were the timed execution and
    /// the replay both planned for the same values.
    /// </param>
    internal static PerfTrackedChangeReadEvidence FromPostgresql(
        PerfTrackedChangeStatementInput input,
        long expectedValue,
        TimeSpan elapsed,
        PerfTrackedChangeStatementResult result,
        string explainJson,
        string? planning
    )
    {
        if (planning != FreshPlanning)
        {
            throw Refused(input, $"it may have run a reused plan: the session had {planning}");
        }

        RequirePostgresqlPlan(input, result, explainJson);
        // ParseMetrics refuses a root without buffer counters.
        PerfDatabaseMetrics metrics = PgsqlPlanCapture.ParseMetrics(explainJson);
        return Create(
            input,
            expectedValue,
            elapsed,
            result,
            metrics.BuffersHit!.Value + metrics.BuffersRead!.Value,
            explainJson,
            statisticsText: null
        );
    }

    /// <summary>
    /// EXPLAIN discards the statement's rows, so the replay is tied to the timed execution by how many
    /// rows its root produced. A count or view probe produces one whatever its value is, and that value
    /// is checked on the timed execution alone.
    /// </summary>
    private static void RequirePostgresqlPlan(
        PerfTrackedChangeStatementInput input,
        PerfTrackedChangeStatementResult result,
        string explainJson
    )
    {
        if (JsonNode.Parse(explainJson) is not JsonArray { Count: 1 } plans)
        {
            throw Refused(input, "EXPLAIN did not describe exactly one statement");
        }

        JsonNode? root = plans[0]?["Plan"];
        decimal? rows = root?["Actual Rows"]?.GetValue<decimal>();
        decimal? loops = root?["Actual Loops"]?.GetValue<decimal>();
        long expectedRows = input.ReturnsPage ? result.Value : 1;
        if (loops != 1 || rows != expectedRows)
        {
            throw Refused(
                input,
                $"the replayed plan produced {rows} rows in {loops} loops, not {expectedRows} in one"
            );
        }
    }

    /// <summary>
    /// The replay returns its rows, which must be the timed ones. Its plan must be the timed execution's
    /// and must have been compiled for this shape's own parameter values.
    /// </summary>
    /// <param name="planExecutions">
    /// For each cache entry holding the replayed plan, its executions since it was compiled. One entry
    /// with two or more means nothing was compiled between the timed execution and the replay, provided
    /// that nothing else ran the statement in this database. That holds for a run in a database of its
    /// own; elsewhere this is no proof.
    /// </param>
    internal static PerfTrackedChangeReadEvidence FromMssql(
        PerfTrackedChangeStatementInput input,
        long expectedValue,
        TimeSpan elapsed,
        PerfTrackedChangeStatementResult result,
        IReadOnlyList<object[]> replayedRows,
        MssqlPlanCaptureResult replay,
        IReadOnlyList<long> planExecutions
    )
    {
        if (PerfTrackedChangeStatementResult.FromRows(input, replayedRows) != result)
        {
            throw Refused(input, "the replay returned other rows than the timed execution");
        }

        RequireMssqlPlan(input, replay.ShowplanXmlDocuments);
        if (planExecutions is not [>= 2])
        {
            throw Refused(
                input,
                "the replayed plan cannot be matched to the timed one: executions per cache entry were "
                    + $"[{string.Join(", ", planExecutions)}]"
            );
        }

        return Create(
            input,
            expectedValue,
            elapsed,
            result,
            replay.Metrics.LogicalReads!.Value,
            replay.ShowplanXmlDocuments[0],
            replay.StatisticsText
        );
    }

    private static void RequireMssqlPlan(
        PerfTrackedChangeStatementInput input,
        IReadOnlyList<string> showplans
    )
    {
        XElement[] parameters =
        [
            .. OneActualStatement(input, showplans)
                .Descendants(_showplan + "ParameterList")
                .SelectMany(list => list.Elements()),
        ];
        if (
            parameters.Length == 0
            || Array.Exists(parameters, parameter =>
                parameter.Attribute("ParameterRuntimeValue") is not { } runtimeValue
                || runtimeValue.Value != (string?)parameter.Attribute("ParameterCompiledValue")
            )
        )
        {
            throw Refused(input, "its plan was not compiled for its own parameter values");
        }
    }

    private static XElement OneActualStatement(
        PerfTrackedChangeStatementInput input,
        IReadOnlyList<string> showplans
    )
    {
        XElement[] statements =
        [
            .. showplans
                .SelectMany(showplan => XDocument.Parse(showplan).Descendants(_showplan + "Statements"))
                .SelectMany(list => list.Elements()),
        ];
        return
            statements.Length == 1 && statements[0].Descendants(_showplan + "RunTimeCountersPerThread").Any()
            ? statements[0]
            : throw Refused(input, "the replay did not return the actual plan of exactly one statement");
    }

    private static async Task<IReadOnlyList<long>> ReadPlanExecutionsAsync(
        DbConnection connection,
        DbTransaction transaction,
        XElement statement
    )
    {
        await using DbCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT stats.execution_count
            FROM sys.dm_exec_query_stats stats
            CROSS APPLY sys.dm_exec_plan_attributes(stats.plan_handle) attribute
            WHERE attribute.attribute = 'dbid' AND CAST(attribute.value AS int) = DB_ID()
                AND stats.query_hash = CONVERT(binary(8), @QueryHash, 1)
                AND stats.query_plan_hash = CONVERT(binary(8), @QueryPlanHash, 1);
            """;
        foreach (string name in new[] { "QueryHash", "QueryPlanHash" })
        {
            command.Parameters.Add(
                new SqlParameter($"@{name}", (object?)(string?)statement.Attribute(name) ?? DBNull.Value)
            );
        }

        List<long> executions = [];
        await using DbDataReader reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            executions.Add(reader.GetInt64(0));
        }

        return executions;
    }

    private static PerfTrackedChangeReadEvidence Create(
        PerfTrackedChangeStatementInput input,
        long expectedValue,
        TimeSpan elapsed,
        PerfTrackedChangeStatementResult result,
        long reads,
        string actualPlan,
        string? statisticsText
    )
    {
        if (result.Value != expectedValue)
        {
            throw Refused(input, $"it returned {result.Value}, not {expectedValue}");
        }

        if (elapsed <= TimeSpan.Zero)
        {
            throw Refused(input, "the clock did not advance while it ran");
        }

        // Every statement in the matrix reads at least one table.
        return reads > 0
            ? new PerfTrackedChangeReadEvidence(
                input.ShapeId,
                elapsed.TotalMilliseconds,
                result,
                reads,
                actualPlan,
                statisticsText
            )
            : throw Refused(input, "it reported no reads");
    }

    private static PerfObservationException Refused(PerfTrackedChangeStatementInput input, string reason) =>
        new($"No evidence for '{input.ShapeId}': {reason}.");
}
