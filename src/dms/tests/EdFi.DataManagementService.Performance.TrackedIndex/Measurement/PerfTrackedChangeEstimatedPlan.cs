// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Xml.Linq;
using EdFi.DataManagementService.Backend;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Tests.Integration;
using Microsoft.Data.SqlClient;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Measurement;

/// <summary>
/// Gets the plan a statement would run with for its own parameter values, without executing it.
/// </summary>
internal static class PerfTrackedChangeEstimatedPlan
{
    private const int CommandTimeoutSeconds = 600;

    private static readonly XNamespace _showplan = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    /// <returns>The raw EXPLAIN JSON or showplan XML.</returns>
    public static async Task<string> CaptureAsync(
        DbConnection connection,
        PerfTrackedChangeStatementInput input
    )
    {
        await PerfTrackedChangeReadEvidence.DiscardCachedPlansAsync(connection);
        await using DbTransaction transaction = await connection.BeginTransactionAsync();
        if (connection is SqlConnection)
        {
            await CompileAsync(connection, transaction, input);
            return RequireMssqlPlan(input, await ReadCachedPlansAsync(connection, transaction, input));
        }

        // SETTINGS lists the planner settings that are not at their defaults, which the plan depends on.
        RelationalCommand explain = new(
            $"EXPLAIN (VERBOSE, SETTINGS, FORMAT JSON)\n{input.Command.CommandText}",
            input.Command.Parameters
        );
        await using DbCommand command = ProductionCommandBinding.CreateCommand(
            connection,
            transaction,
            explain
        );
        command.CommandTimeout = CommandTimeoutSeconds;
        return await command.ExecuteScalarAsync() as string
            ?? throw Refused(input, "it was explained without a plan");
    }

    /// <summary>
    /// SHOWPLAN_XML returns nothing for a command with parameters, because SqlClient sends it as a remote
    /// procedure call. NOEXEC does compile such a command for its parameter values and leaves the plan in
    /// the cache.
    /// </summary>
    private static async Task CompileAsync(
        DbConnection connection,
        DbTransaction transaction,
        PerfTrackedChangeStatementInput input
    )
    {
        await SetNoExecAsync("ON");
        try
        {
            await using DbCommand command = ProductionCommandBinding.CreateCommand(
                connection,
                transaction,
                input.Command
            );
            command.CommandTimeout = CommandTimeoutSeconds;
            await command.ExecuteNonQueryAsync();
        }
        finally
        {
            await SetNoExecAsync("OFF");
        }

        async Task SetNoExecAsync(string value)
        {
            await using DbCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"SET NOEXEC {value};";
            await command.ExecuteNonQueryAsync();
        }
    }

    /// <summary>
    /// The plans this database has cached for the statement, whose text follows its parameter list there.
    /// They are read as text, because the XML type refuses deeply nested plans.
    /// </summary>
    private static async Task<IReadOnlyList<(string Showplan, int ExecutedStatements)>> ReadCachedPlansAsync(
        DbConnection connection,
        DbTransaction transaction,
        PerfTrackedChangeStatementInput input
    )
    {
        await using DbCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = CommandTimeoutSeconds;
        command.CommandText = """
            SELECT showplan.query_plan,
                (SELECT COUNT(*) FROM sys.dm_exec_query_stats stats WHERE stats.plan_handle = cached.plan_handle)
            FROM sys.dm_exec_cached_plans cached
            CROSS APPLY sys.dm_exec_plan_attributes(cached.plan_handle) attribute
            CROSS APPLY sys.dm_exec_sql_text(cached.plan_handle) source
            CROSS APPLY sys.dm_exec_text_query_plan(cached.plan_handle, 0, -1) showplan
            WHERE attribute.attribute = 'dbid' AND CAST(attribute.value AS int) = DB_ID()
                AND RIGHT(source.text, DATALENGTH(@Sql) / 2) = @Sql COLLATE Latin1_General_100_BIN2;
            """;
        command.Parameters.Add(new SqlParameter("@Sql", input.Command.CommandText));

        List<(string, int)> plans = [];
        await using DbDataReader reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            plans.Add((reader.GetString(0), reader.GetInt32(1)));
        }

        return plans;
    }

    /// <summary>
    /// Refuses a plan that may be another one than the statement's own, or that was executed after all.
    /// </summary>
    internal static string RequireMssqlPlan(
        PerfTrackedChangeStatementInput input,
        IReadOnlyList<(string Showplan, int ExecutedStatements)> plans
    )
    {
        if (plans is not [var (showplan, executedStatements)])
        {
            throw Refused(input, $"the cache holds {plans.Count} plans for it instead of one");
        }

        if (executedStatements != 0)
        {
            throw Refused(input, "it was executed");
        }

        XElement[] parameters =
        [
            .. XDocument
                .Parse(showplan)
                .Descendants(_showplan + "ParameterList")
                .SelectMany(list => list.Elements()),
        ];
        return
            parameters.Length > 0
            && Array.TrueForAll(parameters, p => p.Attribute("ParameterCompiledValue") is not null)
            ? showplan
            : throw Refused(input, "its plan was not compiled for its parameter values");
    }

    private static PerfObservationException Refused(PerfTrackedChangeStatementInput input, string reason) =>
        new($"No estimated plan for '{input.ShapeId}': {reason}.");
}
