// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using FluentAssertions;
using Npgsql;
using NpgsqlTypes;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Postgresql.Tests.Integration;

/// <summary>
/// PostgreSQL evidence (DMS-1722) that single-document hydration of every nested / collection-aligned table
/// whose FK support index became root-leading reaches its rows through that index, bound by the root locator
/// alone, at two unrelated-document volumes. The SQL under measurement is the production-compiled
/// <c>SelectBySingleDocumentSql</c>; the real <see cref="HydrationExecutor"/> is run as well so the plan is
/// not the only evidence.
/// </summary>
[TestFixture("ds-5.2")]
[TestFixture("ds-5.2-tpdm")]
[TestFixture("sample")]
[NonParallelizable]
[Category("DatabaseIntegration")]
[Category("PostgresqlIntegration")]
[Category("NestedCollectionIndexPlan")]
public class Given_A_Postgresql_Nested_Collection_Index_Query_Plan(string fixtureName)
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

    [Test]
    public async Task It_uses_root_bound_index_access_for_every_affected_table_at_both_volumes()
    {
        var cases = NestedCollectionIndexScenarioCatalog.LoadCases(
            TestContext.CurrentContext.TestDirectory,
            fixtureName,
            SqlDialect.Pgsql,
            _fixture.ModelSet
        );
        var tiers = new[]
        {
            NestedCollectionIndexScenarioCatalog.LowDocumentCount,
            NestedCollectionIndexScenarioCatalog.HighDocumentCount,
        };
        var verifiedTables = 0;
        var planCaptures = 0;

        foreach (var group in cases.GroupBy(candidate => candidate.Resource))
        {
            foreach (var totalDocuments in tiers)
            {
                await _database.ResetAsync();

                var seed = NestedCollectionIndexScenarioCatalog.BuildSeed(
                    TestContext.CurrentContext.TestDirectory,
                    fixtureName,
                    group.Key,
                    _fixture.ModelSet,
                    totalDocuments
                );

                await using var dataSource = NpgsqlDataSource.Create(_database.ConnectionString);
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

                var readPlan = _fixture.MappingSet.GetReadPlanOrThrow(group.Key);

                foreach (var scenario in group)
                {
                    var context =
                        $"{fixtureName} {group.Key.ResourceName} {scenario.Table} @ {totalDocuments} documents";
                    await AssertSeededCountsAsync(scenario, totalDocuments, context);

                    var tablePlan = readPlan.TablePlansInDependencyOrder.Single(candidate =>
                        candidate.TableModel.Table == scenario.Table
                    );
                    tablePlan.SelectBySingleDocumentSql.Should().NotBeNullOrWhiteSpace(context);

                    var plan = await ExplainHydrationAsync(tablePlan, scenario.TargetDocumentId, context);
                    planCaptures++;

                    var usedIndex = AssertRootIndexAccess(plan, scenario, context);

                    // The behavioral access checks above come first; the derived-helper identity and the physical
                    // catalog key order are then asserted against the index the plan actually used.
                    var helper = RequireExpectedHelper(scenario);
                    usedIndex.Should().Be(helper.Name.Value, context);
                    await AssertCatalogKeyOrderAsync(scenario, helper, context);
                    verifiedTables++;
                }

                await AssertHydrationAsync(readPlan, group, seed, dataSource);
            }
        }

        verifiedTables
            .Should()
            .Be(cases.Count * tiers.Length, "every affected table is verified at both volumes");
        planCaptures.Should().Be(verifiedTables, "every verification captured a plan");
    }

    private DbIndexInfo RequireExpectedHelper(NestedCollectionIndexCase scenario)
    {
        DbColumnName[] expected =
        [
            .. scenario.RootLocatorColumns,
            .. scenario.OriginalForeignKeyColumns.Where(column =>
                !scenario.RootLocatorColumns.Contains(column)
            ),
        ];

        return _fixture
            .ModelSet.IndexesInCreateOrder.Where(index =>
                index.Table == scenario.Table
                && index.Kind == DbIndexKind.ForeignKeySupport
                && index.KeyColumns.SequenceEqual(expected)
            )
            .Should()
            .ContainSingle($"{scenario.Table} must derive one root-leading helper")
            .Subject;
    }

    private async Task AssertCatalogKeyOrderAsync(
        NestedCollectionIndexCase scenario,
        DbIndexInfo helper,
        string context
    )
    {
        var rows = await _database.QueryRowsAsync(
            """
            SELECT string_agg(a.attname, ',' ORDER BY k.ord) AS "Columns"
            FROM pg_catalog.pg_index ix
            JOIN pg_catalog.pg_class i ON i.oid = ix.indexrelid
            JOIN pg_catalog.pg_class t ON t.oid = ix.indrelid
            JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace
            CROSS JOIN LATERAL unnest(ix.indkey) WITH ORDINALITY AS k(attnum, ord)
            JOIN pg_catalog.pg_attribute a ON a.attrelid = t.oid AND a.attnum = k.attnum
            WHERE n.nspname = @schema AND t.relname = @table AND i.relname = @index
            GROUP BY i.oid;
            """,
            new NpgsqlParameter("schema", NpgsqlDbType.Text) { Value = scenario.Table.Schema.Value },
            new NpgsqlParameter("table", NpgsqlDbType.Text) { Value = scenario.Table.Name },
            new NpgsqlParameter("index", NpgsqlDbType.Text) { Value = helper.Name.Value }
        );

        rows.Should().ContainSingle($"{context}: helper index must exist in the catalog");
        rows[0]
            ["Columns"]
            .Should()
            .Be(string.Join(",", helper.KeyColumns.Select(column => column.Value)), context);
    }

    private async Task AssertSeededCountsAsync(
        NestedCollectionIndexCase scenario,
        int totalDocuments,
        string context
    )
    {
        var locator = scenario.RootLocatorColumns[0].Value;
        var rows = await _database.QueryRowsAsync(
            $"""
            SELECT COUNT(*) AS "Total", COUNT(*) FILTER (WHERE "{locator}" = @target) AS "Target"
            FROM "{scenario.Table.Schema.Value}"."{scenario.Table.Name}";
            """,
            new NpgsqlParameter("target", NpgsqlDbType.Bigint) { Value = scenario.TargetDocumentId }
        );

        Convert
            .ToInt64(rows[0]["Total"], CultureInfo.InvariantCulture)
            .Should()
            .Be(
                (long)totalDocuments * NestedCollectionIndexScenarioCatalog.TargetRowsPerAffectedTable,
                $"{context}: live total rows"
            );
        Convert
            .ToInt64(rows[0]["Target"], CultureInfo.InvariantCulture)
            .Should()
            .Be(
                NestedCollectionIndexScenarioCatalog.TargetRowsPerAffectedTable,
                $"{context}: live target rows"
            );
    }

    private async Task<JsonElement> ExplainHydrationAsync(
        TableReadPlan tablePlan,
        long documentId,
        string context
    )
    {
        var rows = await _database.QueryRowsAsync(
            $"EXPLAIN (ANALYZE, BUFFERS, VERBOSE, FORMAT JSON) {tablePlan.SelectBySingleDocumentSql}",
            new NpgsqlParameter(HydrationSqlConventions.SingleDocumentIdParameterName, NpgsqlDbType.Bigint)
            {
                Value = documentId,
            }
        );
        rows.Should().ContainSingle(context);

        var explainJson = rows[0]["QUERY PLAN"]?.ToString();
        explainJson.Should().NotBeNullOrEmpty(context);

        await TestContext.Out.WriteLineAsync($"## {context} (DocumentId={documentId})");
        await TestContext.Out.WriteLineAsync(tablePlan.SelectBySingleDocumentSql);
        await TestContext.Out.WriteLineAsync(explainJson);

        using var document = JsonDocument.Parse(explainJson!);

        return document.RootElement[0].GetProperty("Plan").Clone();
    }

    internal static string AssertRootIndexAccess(
        JsonElement plan,
        NestedCollectionIndexCase scenario,
        string context
    )
    {
        List<JsonElement> scans = [];
        Visit(plan, node =>
        {
            if (
                node.TryGetProperty("Relation Name", out var relation)
                && relation.GetString() == scenario.Table.Name
                && node.TryGetProperty("Schema", out var schema)
                && schema.GetString() == scenario.Table.Schema.Value
            )
            {
                scans.Add(node);
            }
        });

        scans.Should().ContainSingle($"{context}: exactly one access to the affected table must be captured");

        var scan = scans[0];
        var nodeType = scan.GetProperty("Node Type").GetString();

        nodeType
            .Should()
            .BeOneOf(["Index Scan", "Index Only Scan", "Bitmap Heap Scan"], $"{context}: never a Seq Scan");

        // A bitmap heap scan names its index on the single Bitmap Index Scan beneath it, which is the node whose
        // index name and condition are evidence. It is accepted only on the expected root-leading helper.
        var indexNode = scan;

        if (nodeType == "Bitmap Heap Scan")
        {
            var bitmapScans = scan.GetProperty("Plans")
                .EnumerateArray()
                .Where(child => child.GetProperty("Node Type").GetString() == "Bitmap Index Scan")
                .ToList();

            bitmapScans
                .Should()
                .ContainSingle($"{context}: one bitmap names the index that served the access");
            indexNode = bitmapScans[0];
        }

        var usedIndex = indexNode.GetProperty("Index Name").GetString();
        usedIndex.Should().NotBeNullOrEmpty(context);

        if (indexNode.TryGetProperty("Index Searches", out var searches))
        {
            searches
                .GetInt64()
                .Should()
                .Be(1, $"{context}: a root-leading key needs one search, not a skip scan");
        }

        var condition = indexNode.GetProperty("Index Cond").GetString()!;
        var target = scenario.TargetDocumentId.ToString(CultureInfo.InvariantCulture);
        const string qualifier = """(?:(?:"(?:[^"]|"")*"|[A-Za-z_][A-Za-z0-9_]*)\.)?""";

        foreach (var locator in scenario.RootLocatorColumns)
        {
            var column = Regex.Escape($"\"{locator.Value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"");
            condition
                .Should()
                .MatchRegex(
                    $"""^\(\s*{qualifier}{column}\s*=\s*(?:{target}|'{target}'::bigint)\s*\)$""",
                    $"{context}: a standalone equality must bind the root locator to the target document"
                );
        }

        foreach (
            var other in scenario.OriginalForeignKeyColumns.Where(column =>
                !scenario.RootLocatorColumns.Contains(column)
            )
        )
        {
            condition
                .Should()
                .NotContain(
                    $"\"{other.Value}\"",
                    $"{context}: the access must be bound by the root locator alone"
                );
        }

        return usedIndex!;
    }

    private static async Task AssertHydrationAsync(
        ResourceReadPlan readPlan,
        IGrouping<QualifiedResourceName, NestedCollectionIndexCase> group,
        NestedCollectionIndexSeed seed,
        NpgsqlDataSource dataSource
    )
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        var page = await HydrationExecutor.ExecuteAsync(
            connection,
            readPlan,
            new PageKeysetSpec.Single(seed.TargetDocumentId),
            SqlDialect.Pgsql,
            new HydrationExecutionOptions(
                IncludeDescriptorProjection: false,
                IncludeDocumentReferenceLookup: false,
                UseSingleDocumentFastPath: true
            ),
            CancellationToken.None
        );

        page.DocumentMetadata.Should().ContainSingle($"{group.Key.ResourceName}: one target document");

        foreach (var scenario in group)
        {
            var rows = page.TableRowsInDependencyOrder.Single(table =>
                table.TableModel.Table == scenario.Table
            );

            rows.Rows.Should()
                .HaveCount(
                    NestedCollectionIndexScenarioCatalog.TargetRowsPerAffectedTable,
                    $"{scenario.Table}: hydrated target rows"
                );
        }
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

[TestFixture]
public class Given_A_Postgresql_Nested_Collection_Index_Plan_Parser
{
    [TestCase("(\"Root\" = 1)", true)]
    [TestCase("(t.\"Root\" = '1'::bigint)", true)]
    [TestCase("(\"Root\" <= 1)", false)]
    [TestCase("(\"Root\" >= 1)", false)]
    [TestCase("(\"Root\" < 1)", false)]
    [TestCase("(\"Root\" > 1)", false)]
    [TestCase("(\"Root\" <> 1)", false)]
    [TestCase("((\"Root\" = 1) OR (\"Root\" = 2))", false)]
    [TestCase("((\"Root\" = 1) AND (\"Parent\" = 2))", false)]
    public void It_requires_a_standalone_root_equality(string condition, bool valid)
    {
        using var document = JsonDocument.Parse(
            $$"""
            {"Node Type":"Index Scan","Relation Name":"Child","Schema":"edfi",
             "Index Name":"IX_Child_Root_Parent","Index Searches":1,
             "Index Cond":{{JsonSerializer.Serialize(condition)}}}
            """
        );
        var scenario = new NestedCollectionIndexCase(
            "synthetic",
            new QualifiedResourceName("Ed-Fi", "School"),
            "$.children[*]",
            new DbTableName(new DbSchemaName("edfi"), "Child"),
            [new DbColumnName("Root")],
            [new DbColumnName("Parent"), new DbColumnName("Root")],
            new DbTableName(new DbSchemaName("edfi"), "Parent"),
            false,
            1
        );
        Action act = () =>
            Given_A_Postgresql_Nested_Collection_Index_Query_Plan.AssertRootIndexAccess(
                document.RootElement,
                scenario,
                "synthetic hydration plan"
            );

        if (valid)
        {
            act.Should().NotThrow();
        }
        else
        {
            act.Should().Throw<AssertionException>();
        }
    }
}
