// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Globalization;
using System.Text.Json;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using FluentAssertions;
using Npgsql;
using NpgsqlTypes;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Postgresql.Tests.Integration;

/// <summary>
/// Outcome of evaluating captured <c>auto_explain</c> plans for the child access of one cascaded delete.
/// </summary>
internal sealed record PostgresqlCascadeAccessResult(bool IsValid, string Reason, string? IndexName);

/// <summary>
/// Reads <c>auto_explain</c> JSON plans (nested statements, VERBOSE for schema identity) and decides whether the
/// internal child <c>DELETE</c> of a foreign-key cascade reached its table through an index bound by every FK
/// column. Only the internal <c>DELETE FROM ONLY</c> statement for the exact schema-qualified child table counts;
/// the test's own verification queries run on the same instrumented connection and must not be mistaken for it.
/// </summary>
internal static class PostgresqlCascadePlanParser
{
    public static PostgresqlCascadeAccessResult Evaluate(
        IReadOnlyList<JsonElement> plans,
        DbTableName child,
        IReadOnlyList<string> foreignKeyColumns
    )
    {
        var needle = $"DELETE FROM ONLY \"{child.Schema.Value}\".\"{child.Name}\"";
        var candidates = plans
            .Where(plan =>
                plan.TryGetProperty("Query Text", out var text)
                && (text.GetString()?.Contains(needle, StringComparison.Ordinal) ?? false)
            )
            .ToList();

        if (candidates.Count == 0)
        {
            return new(false, $"no internal child delete plan captured for {child}", null);
        }

        string? firstIndexName = null;

        foreach (var candidate in candidates)
        {
            List<JsonElement> scans = [];
            Visit(candidate.GetProperty("Plan"), node =>
            {
                if (
                    node.TryGetProperty("Relation Name", out var relation)
                    && relation.GetString() == child.Name
                    && node.TryGetProperty("Schema", out var schema)
                    && schema.GetString() == child.Schema.Value
                    && node.GetProperty("Node Type").GetString() != "ModifyTable"
                )
                {
                    scans.Add(node);
                }
            });

            if (scans.Count == 0)
            {
                return new(false, $"the child delete plan for {child} has no scan of the child table", null);
            }

            foreach (var scan in scans)
            {
                var result = EvaluateScan(scan, child, foreignKeyColumns);

                if (!result.IsValid)
                {
                    return result;
                }

                firstIndexName ??= result.IndexName;
            }
        }

        return new(true, "ok", firstIndexName);
    }

    private static PostgresqlCascadeAccessResult EvaluateScan(
        JsonElement scan,
        DbTableName child,
        IReadOnlyList<string> foreignKeyColumns
    )
    {
        var nodeType = scan.GetProperty("Node Type").GetString();
        var indexNode = scan;

        if (nodeType == "Bitmap Heap Scan")
        {
            var bitmaps = scan.GetProperty("Plans")
                .EnumerateArray()
                .Where(child => child.GetProperty("Node Type").GetString() == "Bitmap Index Scan")
                .ToList();

            if (bitmaps.Count != 1)
            {
                return new(
                    false,
                    $"bitmap heap scan on {child} does not name exactly one bitmap index",
                    null
                );
            }

            indexNode = bitmaps[0];
        }
        else if (nodeType is not ("Index Scan" or "Index Only Scan"))
        {
            return new(false, $"child {child} was reached by '{nodeType}', not an index", null);
        }

        if (
            !indexNode.TryGetProperty("Index Name", out var indexName)
            || !indexNode.TryGetProperty("Index Cond", out var condition)
        )
        {
            return new(false, $"the index access on {child} names no index or condition", null);
        }

        // The access must be an index access bound by at least one FK column. Another index with the parent key
        // leading (for example the collection's semantic-identity unique key) may serve it, with the remaining FK
        // columns applied as a residual filter at the same node; every FK column must be constrained there.
        var text = condition.GetString() ?? string.Empty;
        var residual = string.Join(
            " ",
            new[] { scan, indexNode }
                .Distinct()
                .SelectMany(node =>
                    new[] { "Filter", "Recheck Cond" }.Select(name =>
                        node.TryGetProperty(name, out var value) ? value.GetString() : null
                    )
                )
        );
        var constrained = $"{text} {residual}";

        if (!foreignKeyColumns.Any(column => text.Contains($"\"{column}\"")))
        {
            return new(
                false,
                $"index condition on {child} binds no FK column: {text}",
                indexName.GetString()
            );
        }

        var missing = foreignKeyColumns.Where(column => !constrained.Contains($"\"{column}\"")).ToList();

        if (missing.Count > 0)
        {
            return new(
                false,
                $"access on {child} does not constrain FK column(s) [{string.Join(", ", missing)}]: {constrained}",
                indexName.GetString()
            );
        }

        return new(true, "ok", indexName.GetString());
    }

    private static void Visit(JsonElement node, Action<JsonElement> action)
    {
        action(node);

        if (node.TryGetProperty("Plans", out var children))
        {
            foreach (var child in children.EnumerateArray())
            {
                Visit(child, action);
            }
        }
    }
}

/// <summary>
/// Parser-negative checks: each of these must fail the assertion even when the surrounding delete succeeds and
/// returns correct rows.
/// </summary>
[TestFixture]
public class Given_A_Postgresql_Cascade_Plan_Parser
{
    private static readonly DbTableName _child = new(new DbSchemaName("edfi"), "ChildTable");
    private static readonly string[] _columns = ["Parent", "Root"];

    private static JsonElement Plan(string queryTable, string scan) =>
        JsonDocument
            .Parse(
                $$$"""
                {"Query Text": "DELETE FROM ONLY \"edfi\".\"{{{queryTable}}}\" WHERE $1 OPERATOR(pg_catalog.=) \"Parent\"",
                 "Plan": {"Node Type": "ModifyTable", "Relation Name": "{{{queryTable}}}", "Schema": "edfi",
                          "Plans": [ {{{scan}}} ]}}
                """
            )
            .RootElement.Clone();

    private const string GoodScan =
        """{"Node Type":"Index Scan","Relation Name":"ChildTable","Schema":"edfi","Index Name":"IX_Child","Index Cond":"((\"Root\" = $1) AND (\"Parent\" = $2))"}""";

    private const string SequentialScan =
        """{"Node Type":"Seq Scan","Relation Name":"ChildTable","Schema":"edfi","Filter":"((\"Root\" = $1) AND (\"Parent\" = $2))"}""";

    private const string UnboundScan =
        """{"Node Type":"Index Scan","Relation Name":"ChildTable","Schema":"edfi","Index Name":"IX_Other","Index Cond":"(\"Other\" = $1)","Filter":"((\"Root\" = $2) AND (\"Parent\" = $3))"}""";

    [TestCase(false, SequentialScan)]
    [TestCase(true, SequentialScan)]
    [TestCase(false, UnboundScan)]
    [TestCase(true, UnboundScan)]
    public void It_rejects_any_invalid_capture_regardless_of_order(bool invalidFirst, string invalidScan)
    {
        var valid = Plan("ChildTable", GoodScan);
        var invalid = Plan("ChildTable", invalidScan);
        JsonElement[] plans = invalidFirst ? [invalid, valid] : [valid, invalid];

        PostgresqlCascadePlanParser.Evaluate(plans, _child, _columns).IsValid.Should().BeFalse();
    }

    [TestCase(false, SequentialScan)]
    [TestCase(true, SequentialScan)]
    [TestCase(false, UnboundScan)]
    [TestCase(true, UnboundScan)]
    public void It_rejects_any_invalid_access_within_a_capture_regardless_of_order(
        bool invalidFirst,
        string invalidScan
    )
    {
        var scans = invalidFirst ? $"{invalidScan}, {GoodScan}" : $"{GoodScan}, {invalidScan}";

        PostgresqlCascadePlanParser
            .Evaluate([Plan("ChildTable", scans)], _child, _columns)
            .IsValid.Should()
            .BeFalse();
    }

    [Test]
    public void It_accepts_multiple_valid_captures_and_accesses()
    {
        PostgresqlCascadePlanParser
            .Evaluate(
                [Plan("ChildTable", GoodScan), Plan("ChildTable", $"{GoodScan}, {GoodScan}")],
                _child,
                _columns
            )
            .IsValid.Should()
            .BeTrue();
    }

    [TestCase(false)]
    [TestCase(true)]
    public void It_rejects_a_capture_without_child_access_even_when_another_capture_is_valid(bool emptyFirst)
    {
        var valid = Plan("ChildTable", GoodScan);
        var empty = Plan("ChildTable", string.Empty);
        JsonElement[] plans = emptyFirst ? [empty, valid] : [valid, empty];

        PostgresqlCascadePlanParser.Evaluate(plans, _child, _columns).IsValid.Should().BeFalse();
    }

    [Test]
    public void It_accepts_an_index_scan_bound_by_every_foreign_key_column()
    {
        PostgresqlCascadePlanParser
            .Evaluate([Plan("ChildTable", GoodScan)], _child, _columns)
            .IsValid.Should()
            .BeTrue();
    }

    [Test]
    public void It_rejects_an_absent_child_capture()
    {
        PostgresqlCascadePlanParser
            .Evaluate([], _child, _columns)
            .Should()
            .Match<PostgresqlCascadeAccessResult>(result =>
                !result.IsValid && result.Reason.Contains("no internal")
            );
    }

    [Test]
    public void It_rejects_a_plan_for_the_wrong_table()
    {
        PostgresqlCascadePlanParser
            .Evaluate([Plan("OtherTable", GoodScan.Replace("ChildTable", "OtherTable"))], _child, _columns)
            .IsValid.Should()
            .BeFalse();
    }

    [Test]
    public void It_rejects_the_right_table_name_in_the_wrong_schema()
    {
        PostgresqlCascadePlanParser
            .Evaluate(
                [Plan("ChildTable", GoodScan.Replace("\"Schema\":\"edfi\"", "\"Schema\":\"other\""))],
                _child,
                _columns
            )
            .IsValid.Should()
            .BeFalse();
    }

    [Test]
    public void It_rejects_a_sequential_scan()
    {
        var scan =
            """{"Node Type":"Seq Scan","Relation Name":"ChildTable","Schema":"edfi","Filter":"(\"Root\" = $1)"}""";

        PostgresqlCascadePlanParser
            .Evaluate([Plan("ChildTable", scan)], _child, _columns)
            .IsValid.Should()
            .BeFalse();
    }

    [Test]
    public void It_accepts_a_foreign_key_column_applied_as_a_residual_filter_on_another_index()
    {
        var scan =
            """{"Node Type":"Index Scan","Relation Name":"ChildTable","Schema":"edfi","Index Name":"UX_Child","Index Cond":"(\"Parent\" = $1)","Filter":"(\"Root\" = $2)"}""";

        PostgresqlCascadePlanParser
            .Evaluate([Plan("ChildTable", scan)], _child, _columns)
            .IsValid.Should()
            .BeTrue();
    }

    [Test]
    public void It_rejects_an_index_condition_that_binds_no_foreign_key_column()
    {
        var scan =
            """{"Node Type":"Index Scan","Relation Name":"ChildTable","Schema":"edfi","Index Name":"IX_Other","Index Cond":"(\"Other\" = $1)","Filter":"((\"Parent\" = $2) AND (\"Root\" = $3))"}""";

        PostgresqlCascadePlanParser
            .Evaluate([Plan("ChildTable", scan)], _child, _columns)
            .IsValid.Should()
            .BeFalse();
    }

    [Test]
    public void It_rejects_an_index_condition_missing_a_foreign_key_column()
    {
        var scan = GoodScan.Replace(" AND (\\\"Parent\\\" = $2)", string.Empty);

        PostgresqlCascadePlanParser
            .Evaluate([Plan("ChildTable", scan)], _child, _columns)
            .IsValid.Should()
            .BeFalse();
    }
}

/// <summary>
/// PostgreSQL guard (DMS-1722) that every affected child table is still reached through an index with full
/// foreign-key equality when its parent row is deleted (D1) and when the root delete cascades (D2). The
/// internal RI statements are captured from <c>auto_explain</c> on a dedicated non-pooled connection and rolled
/// back, so no other session or shared server log is read.
/// </summary>
[TestFixture("ds-5.2")]
[TestFixture("ds-5.2-tpdm")]
[TestFixture("sample")]
[NonParallelizable]
[Category("DatabaseIntegration")]
[Category("PostgresqlIntegration")]
[Category("NestedCollectionIndexPlan")]
public class Given_A_Postgresql_Nested_Collection_Index_Cascade(string fixtureName)
{
    private PostgresqlGeneratedDdlFixture _fixture = null!;
    private PostgresqlGeneratedDdlTestDatabase _database = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _fixture = PostgresqlGeneratedDdlFixtureLoader.LoadFromRepositoryRelativePath(
            $"src/dms/backend/Fixtures/authoritative/{fixtureName}",
            strict: true
        );
        _database = await PostgresqlGeneratedDdlTestDatabase.CreateProvisionedAsync(_fixture.GeneratedDdl);
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_database is not null)
        {
            await _database.DisposeAsync();
        }
    }

    private NpgsqlConnectionStringBuilder InstrumentationConnectionString() =>
        new(_database.ConnectionString) { Pooling = false };

    [Test]
    public async Task It_uses_a_nonpooled_instrumentation_connection()
    {
        var builder = InstrumentationConnectionString();

        builder
            .Pooling.Should()
            .BeFalse("auto_explain session settings must not leak into a pooled connector");

        var pids = new List<int>();

        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var connection = new NpgsqlConnection(builder.ConnectionString);
            await connection.OpenAsync();
            pids.Add(connection.ProcessID);
        }

        pids.Distinct().Should().HaveCount(2, "a non-pooled connection is a new physical backend every time");
    }

    [Test]
    public async Task It_indexes_child_access_when_a_parent_collection_row_is_deleted()
    {
        await VerifyAsync(parentDelete: true);
    }

    [Test]
    public async Task It_indexes_child_access_when_the_root_delete_cascades()
    {
        await VerifyAsync(parentDelete: false);
    }

    private async Task VerifyAsync(bool parentDelete)
    {
        var cases = NestedCollectionIndexScenarioCatalog.LoadCases(
            TestContext.CurrentContext.TestDirectory,
            fixtureName,
            SqlDialect.Pgsql,
            _fixture.ModelSet
        );
        var verified = 0;

        foreach (var group in cases.GroupBy(candidate => candidate.Resource))
        {
            await _database.ResetAsync();

            var seed = NestedCollectionIndexScenarioCatalog.BuildSeed(
                TestContext.CurrentContext.TestDirectory,
                fixtureName,
                group.Key,
                _fixture.ModelSet,
                NestedCollectionIndexScenarioCatalog.HighDocumentCount
            );

            await using (var dataSource = NpgsqlDataSource.Create(_database.ConnectionString))
            await using (var seedConnection = await dataSource.OpenConnectionAsync())
            {
                await NestedCollectionIndexGeneratedSchemaSeeder.SeedAsync(
                    seedConnection,
                    seed,
                    _fixture.ModelSet,
                    SqlDialect.Pgsql
                );
            }

            await _database.ExecuteNonQueryAsync("ANALYZE;");

            var resourceModel = _fixture.ModelSet.ConcreteResourcesInNameOrder.Single(resource =>
                resource.ResourceKey.Resource == group.Key
            );

            if (parentDelete)
            {
                foreach (var scenario in group)
                {
                    await VerifyParentDeleteAsync(scenario);
                    verified++;
                }
            }
            else
            {
                await VerifyRootDeleteAsync(resourceModel, group.ToList(), seed);
                verified += group.Count();
            }
        }

        verified.Should().Be(cases.Count, "every affected table is verified");
    }

    private async Task VerifyParentDeleteAsync(NestedCollectionIndexCase scenario)
    {
        var context = $"{fixtureName} {scenario.Table} (parent delete)";
        var foreignKey = RequireForeignKey(scenario);
        var parentModel = RequireTableModel(scenario.ParentTable);
        var parentLocator = parentModel.IdentityMetadata.RootScopeLocatorColumns[0].Value;

        // The actual target parent key, selected from seeded rows rather than assumed equal to DocumentId.
        var targetColumns = foreignKey.TargetColumns.Select(column => column.Value).ToArray();
        var parentRows = await _database.QueryRowsAsync(
            $"""
            SELECT {string.Join(", ", targetColumns.Select(column => $"\"{column}\""))}
            FROM {Quote(scenario.ParentTable)}
            WHERE "{parentLocator}" = @target
            ORDER BY {string.Join(", ", targetColumns.Select(column => $"\"{column}\""))}
            LIMIT 1;
            """,
            new NpgsqlParameter("target", NpgsqlDbType.Bigint) { Value = scenario.TargetDocumentId }
        );
        parentRows.Should().ContainSingle($"{context}: a seeded target parent row");

        NpgsqlParameter[] parameters =
        [
            .. targetColumns.Select(
                (column, index) => new NpgsqlParameter($"k{index}", parentRows[0][column] ?? DBNull.Value)
            ),
        ];
        var deleteSql =
            $"DELETE FROM {Quote(scenario.ParentTable)} WHERE "
            + string.Join(" AND ", targetColumns.Select((column, index) => $"\"{column}\" = @k{index}"));
        var childPredicate = string.Join(
            " AND ",
            foreignKey.Columns.Select(
                (column, index) =>
                    $"\"{column.Value}\" = @k{Array.IndexOf(targetColumns, foreignKey.TargetColumns[index].Value)}"
            )
        );

        var plans = await CaptureCascadePlansAsync(deleteSql, parameters, async connection =>
        {
            var deleted = await CountAsync(connection, scenario.Table, childPredicate, parameters);
            deleted.Should().Be(0, $"{context}: the cascaded child rows are gone inside the transaction");
        });

        AssertChildAccess(plans, scenario, context);
        await AssertRestoredAsync(scenario, context);
    }

    private async Task VerifyRootDeleteAsync(
        ConcreteResourceModel resourceModel,
        IReadOnlyList<NestedCollectionIndexCase> cases,
        NestedCollectionIndexSeed seed
    )
    {
        var root = resourceModel.RelationalModel.Root;
        var rootKey = root.Key.Columns[0].ColumnName.Value;
        var deleteSql = $"DELETE FROM {Quote(root.Table)} WHERE \"{rootKey}\" = @target";
        NpgsqlParameter[] parameters = [new("target", NpgsqlDbType.Bigint) { Value = seed.TargetDocumentId }];

        var plans = await CaptureCascadePlansAsync(deleteSql, parameters, async connection =>
        {
            foreach (var scenario in cases)
            {
                var locator = scenario.RootLocatorColumns[0].Value;
                var remaining = await CountAsync(
                    connection,
                    scenario.Table,
                    $"\"{locator}\" = @target",
                    parameters
                );
                remaining.Should().Be(0, $"{scenario.Table}: cascaded away with the root");
            }
        });

        foreach (var scenario in cases)
        {
            var context = $"{fixtureName} {scenario.Table} (root delete cascade)";
            AssertChildAccess(plans, scenario, context);
            await AssertRestoredAsync(scenario, context);
        }
    }

    private static void AssertChildAccess(
        IReadOnlyList<JsonElement> plans,
        NestedCollectionIndexCase scenario,
        string context
    )
    {
        var result = PostgresqlCascadePlanParser.Evaluate(
            plans,
            scenario.Table,
            [.. scenario.OriginalForeignKeyColumns.Select(column => column.Value)]
        );

        result
            .IsValid.Should()
            .BeTrue($"{context}: {result.Reason}; index: {result.IndexName ?? "<unknown>"}");
    }

    private async Task AssertRestoredAsync(NestedCollectionIndexCase scenario, string context)
    {
        var locator = scenario.RootLocatorColumns[0].Value;
        var rows = await _database.QueryRowsAsync(
            $"""
            SELECT COUNT(*) FILTER (WHERE "{locator}" = @target) AS "Target", COUNT(*) AS "Total"
            FROM {Quote(scenario.Table)};
            """,
            new NpgsqlParameter("target", NpgsqlDbType.Bigint) { Value = scenario.TargetDocumentId }
        );

        Convert
            .ToInt64(rows[0]["Target"], CultureInfo.InvariantCulture)
            .Should()
            .Be(
                NestedCollectionIndexScenarioCatalog.TargetRowsPerAffectedTable,
                $"{context}: target rows restored"
            );
        Convert
            .ToInt64(rows[0]["Total"], CultureInfo.InvariantCulture)
            .Should()
            .Be(
                (long)NestedCollectionIndexScenarioCatalog.HighDocumentCount
                    * NestedCollectionIndexScenarioCatalog.TargetRowsPerAffectedTable,
                $"{context}: unrelated documents unchanged"
            );
    }

    private async Task<IReadOnlyList<JsonElement>> CaptureCascadePlansAsync(
        string deleteSql,
        NpgsqlParameter[] parameters,
        Func<NpgsqlConnection, Task> duringTransaction
    )
    {
        List<string> notices = [];
        NoticeEventHandler handler = (_, args) => notices.Add(args.Notice.MessageText);

        await using var connection = new NpgsqlConnection(InstrumentationConnectionString().ConnectionString);
        await connection.OpenAsync();
        connection.Notice += handler;

        try
        {
            foreach (
                var setting in new[]
                {
                    "LOAD 'auto_explain'",
                    "SET auto_explain.log_min_duration = 0",
                    "SET auto_explain.log_nested_statements = on",
                    "SET auto_explain.log_analyze = on",
                    "SET auto_explain.log_timing = off",
                    "SET auto_explain.log_buffers = on",
                    "SET auto_explain.log_verbose = on",
                    "SET auto_explain.log_format = json",
                    "SET auto_explain.log_level = notice",
                }
            )
            {
                await using var command = connection.CreateCommand();
                command.CommandText = setting;
                await command.ExecuteNonQueryAsync();
            }

            await using var transaction = await connection.BeginTransactionAsync();

            try
            {
                await using (var command = connection.CreateCommand())
                {
                    command.CommandText = deleteSql;
                    command.CommandTimeout = 600;
                    foreach (var parameter in parameters)
                    {
                        command.Parameters.Add(Clone(parameter));
                    }
                    await command.ExecuteNonQueryAsync();
                }

                // Stop capturing before the verification queries run on this connection.
                await using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SET auto_explain.log_min_duration = -1";
                    await command.ExecuteNonQueryAsync();
                }

                await duringTransaction(connection);
            }
            finally
            {
                await transaction.RollbackAsync();
            }
        }
        finally
        {
            connection.Notice -= handler;
        }

        List<JsonElement> plans = [];

        foreach (var notice in notices)
        {
            var start = notice.IndexOf('{', StringComparison.Ordinal);

            if (start < 0)
            {
                continue;
            }

            using var document = JsonDocument.Parse(notice[start..]);
            plans.Add(document.RootElement.Clone());
        }

        await TestContext.Out.WriteLineAsync($"## {deleteSql}: {plans.Count} captured plans");

        foreach (var notice in notices)
        {
            await TestContext.Out.WriteLineAsync(notice);
        }

        return plans;
    }

    private static NpgsqlParameter Clone(NpgsqlParameter parameter) =>
        new(parameter.ParameterName, parameter.Value ?? DBNull.Value);

    private static async Task<long> CountAsync(
        NpgsqlConnection connection,
        DbTableName table,
        string predicate,
        NpgsqlParameter[] parameters
    )
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {Quote(table)} WHERE {predicate}";
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(Clone(parameter));
        }

        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private TableConstraint.ForeignKey RequireForeignKey(NestedCollectionIndexCase scenario) =>
        RequireTableModel(scenario.Table)
            .Constraints.OfType<TableConstraint.ForeignKey>()
            .Single(fk =>
                fk.Columns.SequenceEqual(scenario.OriginalForeignKeyColumns)
                && fk.TargetTable == scenario.ParentTable
            );

    private DbTableModel RequireTableModel(DbTableName table) =>
        _fixture
            .ModelSet.ConcreteResourcesInNameOrder.SelectMany(resource =>
                resource.RelationalModel.TablesInDependencyOrder
            )
            .First(candidate => candidate.Table == table);

    private static string Quote(DbTableName table) => $"\"{table.Schema.Value}\".\"{table.Name}\"";
}
