// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Mssql.Tests.Integration;

/// <summary>
/// SQL Server evidence (DMS-1722) that single-document hydration of every nested / collection-aligned table
/// whose FK support index became root-leading seeks a root-leading index by the root locator alone, at two
/// unrelated-document volumes. That index is the table's clustered index where it starts with the columns
/// of the support index, which is then not created. The actual execution plan of the production-compiled
/// <c>SelectBySingleDocumentSql</c> is read structurally, and the real <see cref="HydrationExecutor"/> is run
/// as well so the plan is not the only evidence.
/// </summary>
[TestFixture("ds-5.2")]
[TestFixture("ds-5.2-tpdm")]
[TestFixture("sample")]
[NonParallelizable]
[Category("DatabaseIntegration")]
[Category("MssqlIntegration")]
[Category("NestedCollectionIndexPlan")]
[Category(MssqlCiShards.Shard1)]
public class Given_A_Mssql_Nested_Collection_Index_Query_Plan(string fixtureName)
{
    private static readonly XNamespace _showplan = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    private MssqlGeneratedDdlFixture _fixture = null!;
    private IMssqlGeneratedDdlBaselineDatabase _baseline = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        MssqlConnectionStringGuard.RequireConfiguredForCiOrSkipLocally(
            "SQL Server integration tests require a MssqlAdmin connection string in appsettings.Test.json"
        );

        _fixture = MssqlGeneratedDdlFixtureLoader.LoadFromRepositoryRelativePath(
            $"src/dms/backend/Fixtures/authoritative/{fixtureName}",
            strict: true
        );

        // The baseline identity includes the generated DDL digest: the effective-schema hash is unchanged by
        // DMS-1722, so a hash-only identity could reuse a schema built before the index change.
        var ddlDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_fixture.GeneratedDdl)));

        _baseline = await MssqlGeneratedDdlBaselineDatabaseFactory.CreateAsync(
            $"{nameof(Given_A_Mssql_Nested_Collection_Index_Query_Plan)}:{fixtureName}:{ddlDigest}",
            _fixture.GeneratedDdl
        );
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_baseline is not null)
        {
            await _baseline.DisposeAsync();
        }
    }

    [Test]
    public async Task It_seeks_by_root_for_every_affected_table_at_both_volumes()
    {
        var cases = NestedCollectionIndexScenarioCatalog.LoadCases(
            TestContext.CurrentContext.TestDirectory,
            fixtureName,
            SqlDialect.Mssql,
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
                await using var lease = await _baseline.AcquireRestoredDatabaseAsync();
                var database = lease.Database;

                var seed = NestedCollectionIndexScenarioCatalog.BuildSeed(
                    TestContext.CurrentContext.TestDirectory,
                    fixtureName,
                    group.Key,
                    _fixture.ModelSet,
                    totalDocuments
                );

                await using (SqlConnection seedConnection = new(database.ConnectionString))
                {
                    await seedConnection.OpenAsync();
                    await NestedCollectionIndexGeneratedSchemaSeeder.SeedAsync(
                        seedConnection,
                        seed,
                        _fixture.ModelSet,
                        SqlDialect.Mssql
                    );
                }

                await UpdateStatisticsAsync(database, group);

                var readPlan = _fixture.MappingSet.GetReadPlanOrThrow(group.Key);

                foreach (var scenario in group)
                {
                    var context =
                        $"{fixtureName} {group.Key.ResourceName} {scenario.Table} @ {totalDocuments} documents";

                    await AssertSeededCountsAsync(database, scenario, totalDocuments, context);

                    var tablePlan = readPlan.TablePlansInDependencyOrder.Single(candidate =>
                        candidate.TableModel.Table == scenario.Table
                    );
                    tablePlan.SelectBySingleDocumentSql.Should().NotBeNullOrWhiteSpace(context);

                    var plan = await CaptureHydrationPlanAsync(
                        database,
                        tablePlan,
                        scenario.TargetDocumentId,
                        context
                    );
                    planCaptures++;

                    var usedIndex = AssertRootSeek(plan, scenario, context);

                    // Behavioral seek checks come first; the physical key order of the index the plan actually
                    // sought is then asserted against the derived helper.
                    var helper = RequireExpectedHelper(scenario);
                    await AssertCatalogKeyOrderAsync(database, scenario, usedIndex, helper, context);
                    verifiedTables++;
                }

                await AssertHydrationAsync(database, readPlan, group, seed);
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

    private static async Task UpdateStatisticsAsync(
        MssqlGeneratedDdlTestDatabase database,
        IGrouping<QualifiedResourceName, NestedCollectionIndexCase> group
    )
    {
        foreach (var table in group.Select(c => c.Table).Concat(group.Select(c => c.ParentTable)).Distinct())
        {
            await database.ExecuteNonQueryAsync($"UPDATE STATISTICS [{table.Schema.Value}].[{table.Name}];");
        }
    }

    private static async Task AssertCatalogKeyOrderAsync(
        MssqlGeneratedDdlTestDatabase database,
        NestedCollectionIndexCase scenario,
        string usedIndex,
        DbIndexInfo helper,
        string context
    )
    {
        var rows = await database.QueryRowsAsync(
            """
            SELECT STRING_AGG(c.[name], ',') WITHIN GROUP (ORDER BY ic.[key_ordinal]) AS [Columns]
            FROM sys.indexes i
            JOIN sys.tables t ON t.[object_id] = i.[object_id]
            JOIN sys.schemas s ON s.[schema_id] = t.[schema_id]
            JOIN sys.index_columns ic
                ON ic.[object_id] = i.[object_id] AND ic.[index_id] = i.[index_id] AND ic.[is_included_column] = 0
            JOIN sys.columns c ON c.[object_id] = ic.[object_id] AND c.[column_id] = ic.[column_id]
            WHERE s.[name] = @schema AND t.[name] = @table AND i.[name] = @index;
            """,
            new SqlParameter("schema", scenario.Table.Schema.Value),
            new SqlParameter("table", scenario.Table.Name),
            new SqlParameter("index", usedIndex.Trim('[', ']'))
        );

        rows.Should().ContainSingle($"{context}: the sought index must exist in the catalog");
        ((string)rows[0]["Columns"]!)
            .Split(',')
            .Take(helper.KeyColumns.Count)
            .Should()
            .Equal(helper.KeyColumns.Select(column => column.Value), context);
    }

    private static async Task AssertSeededCountsAsync(
        MssqlGeneratedDdlTestDatabase database,
        NestedCollectionIndexCase scenario,
        int totalDocuments,
        string context
    )
    {
        var locator = scenario.RootLocatorColumns[0].Value;
        var rows = await database.QueryRowsAsync(
            $"""
            SELECT COUNT_BIG(*) AS [Total], COUNT_BIG(CASE WHEN [{locator}] = @target THEN 1 END) AS [Target]
            FROM [{scenario.Table.Schema.Value}].[{scenario.Table.Name}];
            """,
            new SqlParameter("target", scenario.TargetDocumentId)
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

    private static async Task<XDocument> CaptureHydrationPlanAsync(
        MssqlGeneratedDdlTestDatabase database,
        TableReadPlan tablePlan,
        long documentId,
        string context
    )
    {
        await using SqlConnection connection = new(database.ConnectionString);
        await connection.OpenAsync();

        await SetStatisticsXmlAsync(connection, enabled: true);

        try
        {
            await using SqlCommand command = connection.CreateCommand();
            command.CommandText = tablePlan.SelectBySingleDocumentSql!;
            command.CommandTimeout = 300;
            command.Parameters.Add(
                new SqlParameter(HydrationSqlConventions.SingleDocumentIdParameterName, documentId)
            );

            await using SqlDataReader reader = await command.ExecuteReaderAsync();
            StringBuilder plans = new();
            var returnedRows = 0;

            do
            {
                while (await reader.ReadAsync())
                {
                    if (
                        reader.FieldCount == 1
                        && reader.GetFieldType(0) == typeof(string)
                        && !await reader.IsDBNullAsync(0)
                        && reader.GetString(0).StartsWith("<ShowPlanXML", StringComparison.Ordinal)
                    )
                    {
                        plans.Append(reader.GetString(0));
                    }
                    else
                    {
                        returnedRows++;
                    }
                }
            } while (await reader.NextResultAsync());

            plans.Length.Should().BeGreaterThan(0, $"{context}: an actual plan must be captured");
            returnedRows
                .Should()
                .Be(
                    NestedCollectionIndexScenarioCatalog.TargetRowsPerAffectedTable,
                    $"{context}: target rows"
                );

            await TestContext.Out.WriteLineAsync($"## {context} (DocumentId={documentId})");
            await TestContext.Out.WriteLineAsync(tablePlan.SelectBySingleDocumentSql);
            await TestContext.Out.WriteLineAsync(plans.ToString());

            return XDocument.Parse(plans.ToString());
        }
        finally
        {
            await SetStatisticsXmlAsync(connection, enabled: false);
        }
    }

    private static async Task SetStatisticsXmlAsync(SqlConnection connection, bool enabled)
    {
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = enabled ? "SET STATISTICS XML ON;" : "SET STATISTICS XML OFF;";
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// The one non-lookup access to the affected table must be an index seek whose seek keys are exactly the
    /// root locator columns (an equality prefix), not a residual predicate over a scan or a seek elsewhere.
    /// Returns the sought index name as showplan renders it.
    /// </summary>
    internal static string AssertRootSeek(XDocument plan, NestedCollectionIndexCase scenario, string context)
    {
        var accesses = plan.Descendants(_showplan + "Object")
            .Where(o =>
                (string?)o.Attribute("Schema") == $"[{scenario.Table.Schema.Value}]"
                && (string?)o.Attribute("Table") == $"[{scenario.Table.Name}]"
            )
            .Where(o => (string?)o.Parent?.Attribute("Lookup") is not ("1" or "true"))
            .Select(o => new { Object = o, Operator = o.Ancestors(_showplan + "RelOp").FirstOrDefault() })
            .Where(access => access.Operator is not null)
            .ToList();

        accesses
            .Should()
            .ContainSingle(
                $"{context}: exactly one non-lookup access to the affected table must be captured"
            );

        var access = accesses[0];

        ((string?)access.Operator!.Attribute("PhysicalOp"))
            .Should()
            .BeOneOf(
                ["Index Seek", "Clustered Index Seek"],
                $"{context}: the affected table must be sought, not scanned"
            );

        var seekKeys = access
            .Operator.Descendants(_showplan + "SeekPredicateNew")
            .Elements(_showplan + "SeekKeys")
            .Should()
            .ContainSingle($"{context}: one root-bound seek predicate")
            .Subject;
        var prefix = seekKeys
            .Elements()
            .Should()
            .ContainSingle($"{context}: an equality prefix without a range")
            .Subject;
        prefix.Name.Should().Be(_showplan + "Prefix", context);
        ((string?)prefix.Attribute("ScanType")).Should().Be("EQ", context);

        var seekColumns = prefix
            .Elements(_showplan + "RangeColumns")
            .Descendants(_showplan + "ColumnReference")
            .Select(column => (string?)column.Attribute("Column"))
            .Select(name => name?.Trim('[', ']'))
            .Distinct()
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        seekColumns
            .Should()
            .Equal(
                scenario
                    .RootLocatorColumns.Select(column => column.Value)
                    .OrderBy(name => name, StringComparer.Ordinal),
                $"{context}: the seek must be bound by the root locator alone"
            );

        return (string?)access.Object.Attribute("Index")
            ?? throw new InvalidOperationException($"{context}: the seek names no index.");
    }

    private static async Task AssertHydrationAsync(
        MssqlGeneratedDdlTestDatabase database,
        ResourceReadPlan readPlan,
        IGrouping<QualifiedResourceName, NestedCollectionIndexCase> group,
        NestedCollectionIndexSeed seed
    )
    {
        await using SqlConnection connection = new(database.ConnectionString);
        await connection.OpenAsync();

        var page = await HydrationExecutor.ExecuteAsync(
            connection,
            readPlan,
            new PageKeysetSpec.Single(seed.TargetDocumentId),
            SqlDialect.Mssql,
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
}

[TestFixture]
[Category(MssqlCiShards.Shard1)]
public class Given_A_Mssql_Nested_Collection_Index_Plan_Parser
{
    [TestCase("Prefix", "EQ", true, false)]
    [TestCase("Prefix", "LE", false, false)]
    [TestCase("StartRange", "GE", false, false)]
    [TestCase("EndRange", "LE", false, false)]
    [TestCase("Prefix", "EQ", false, true)]
    public void It_requires_an_equality_seek_prefix(
        string rangeKind,
        string scanType,
        bool valid,
        bool extraRange
    )
    {
        var plan = XDocument.Parse(
            $$"""
            <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan">
              <RelOp PhysicalOp="Index Seek"><IndexScan>
                <Object Schema="[edfi]" Table="[Child]" Index="[IX_Child_Root_Parent]" />
                <SeekPredicates><SeekPredicateNew><SeekKeys><{{rangeKind}} ScanType="{{scanType}}">
                  <RangeColumns><ColumnReference Schema="[edfi]" Table="[Child]" Column="Root" /></RangeColumns>
                </{{rangeKind}}>
                {{(
                extraRange
                    ? "<EndRange ScanType=\"LE\"><RangeColumns><ColumnReference Schema=\"[edfi]\" Table=\"[Child]\" Column=\"Root\" /></RangeColumns></EndRange>"
                    : string.Empty
            )}}
                </SeekKeys></SeekPredicateNew></SeekPredicates>
              </IndexScan></RelOp>
            </ShowPlanXML>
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
            Given_A_Mssql_Nested_Collection_Index_Query_Plan.AssertRootSeek(
                plan,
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
