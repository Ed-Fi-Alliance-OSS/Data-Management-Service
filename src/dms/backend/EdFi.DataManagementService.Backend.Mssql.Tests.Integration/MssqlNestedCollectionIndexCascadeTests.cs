// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Mssql.Tests.Integration;

/// <summary>
/// Outcome of evaluating actual showplan XML for the child access of one cascaded delete.
/// </summary>
internal sealed record MssqlCascadeAccessResult(bool IsValid, string Reason, string? IndexName);

/// <summary>
/// Reads actual execution plans of a cascading <c>DELETE</c>. Only read operators on the exact schema-qualified
/// child table count as accesses: physical delete / index-maintenance operators on the same table are not
/// accesses, and key lookups are companions of a seek. The child must be sought by at least one FK column,
/// with every FK column constrained at the same operator (in seek keys or residual predicates); any scan of
/// the child is a failure.
/// </summary>
internal static class MssqlCascadePlanParser
{
    private static readonly XNamespace _showplan = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    private static readonly string[] _readOperators =
    [
        "Index Seek",
        "Index Scan",
        "Clustered Index Seek",
        "Clustered Index Scan",
        "Table Scan",
    ];

    public static MssqlCascadeAccessResult Evaluate(
        IReadOnlyList<XDocument> plans,
        DbTableName child,
        IReadOnlyList<string> foreignKeyColumns
    )
    {
        var reads = plans
            .SelectMany(plan => plan.Descendants(_showplan + "Object"))
            .Where(o =>
                (string?)o.Attribute("Schema") == $"[{child.Schema.Value}]"
                && (string?)o.Attribute("Table") == $"[{child.Name}]"
            )
            .Where(o => (string?)o.Parent?.Attribute("Lookup") is not ("1" or "true"))
            .Select(o => new { Object = o, Operator = o.Ancestors(_showplan + "RelOp").FirstOrDefault() })
            .Where(access =>
                access.Operator is not null
                && _readOperators.Contains((string?)access.Operator.Attribute("PhysicalOp") ?? string.Empty)
            )
            .ToList();

        if (reads.Count == 0)
        {
            return new(false, $"no read access to child {child} captured (maintenance-only or absent)", null);
        }

        var scans = reads
            .Where(read =>
                !((string?)read.Operator!.Attribute("PhysicalOp") ?? "").EndsWith(
                    "Seek",
                    StringComparison.Ordinal
                )
            )
            .ToList();

        if (scans.Count > 0)
        {
            return new(
                false,
                $"child {child} was read by '{(string?)scans[0].Operator!.Attribute("PhysicalOp")}', not a seek",
                null
            );
        }

        foreach (var read in reads)
        {
            bool IsChildReference(XElement column) =>
                (string?)column.Attribute("Schema") == (string?)read.Object.Attribute("Schema")
                && (string?)column.Attribute("Table") == (string?)read.Object.Attribute("Table")
                && (
                    read.Object.Attribute("Database") is null
                    || (string?)column.Attribute("Database") == (string?)read.Object.Attribute("Database")
                )
                && (
                    read.Object.Attribute("Alias") is null
                    || (string?)column.Attribute("Alias") == (string?)read.Object.Attribute("Alias")
                );

            var seekColumns = read.Operator!.Descendants(_showplan + "SeekPredicateNew")
                .Descendants(_showplan + "RangeColumns")
                .Descendants(_showplan + "ColumnReference")
                .Where(IsChildReference)
                .Select(column => ((string?)column.Attribute("Column"))?.Trim('[', ']'))
                .ToHashSet();

            var residualColumns = read
                .Operator.Descendants(_showplan + "Predicate")
                .Descendants(_showplan + "ColumnReference")
                .Where(IsChildReference)
                .Select(column => ((string?)column.Attribute("Column"))?.Trim('[', ']'))
                .ToHashSet();

            // Seek keys must bind at least one FK column (another index with the parent key leading, such as the
            // collection's unique key, may serve the access); every FK column must be constrained at this operator.
            if (
                !foreignKeyColumns.Any(seekColumns.Contains)
                || foreignKeyColumns.Any(column =>
                    !seekColumns.Contains(column) && !residualColumns.Contains(column)
                )
            )
            {
                return new(
                    false,
                    $"seek on {child} must bind an FK column and constrain all of [{string.Join(", ", foreignKeyColumns)}]",
                    (string?)read.Object.Attribute("Index")
                );
            }
        }

        return new(true, "ok", (string?)reads[0].Object.Attribute("Index"));
    }
}

/// <summary>
/// Parser-negative checks: each must fail even when the delete succeeded and returned correct rows.
/// </summary>
[TestFixture]
[Category(MssqlCiShards.Shard4)]
public class Given_A_Mssql_Cascade_Plan_Parser
{
    private static readonly DbTableName _child = new(new DbSchemaName("edfi"), "ChildTable");
    private static readonly string[] _columns = ["Parent", "Root"];

    private static XDocument Plan(
        string physicalOp,
        string table = "ChildTable",
        string schema = "edfi",
        string columns = "Parent,Root",
        bool lookup = false,
        string? residual = null,
        string residualTable = "ChildTable",
        string residualSchema = "edfi"
    )
    {
        var range = string.Join(
            string.Empty,
            columns
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(c =>
                    $"<ColumnReference Schema=\"[{schema}]\" Table=\"[{table}]\" Column=\"[{c}]\" />"
                )
        );

        return XDocument.Parse(
            $"""
            <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan"><BatchSequence><Batch><Statements><StmtSimple><QueryPlan>
            <RelOp PhysicalOp="{physicalOp}"><IndexScan{(lookup ? " Lookup=\"1\"" : string.Empty)}>
            <SeekPredicates><SeekPredicateNew><SeekKeys><Prefix ScanType="EQ"><RangeColumns>{range}</RangeColumns></Prefix></SeekKeys></SeekPredicateNew></SeekPredicates>
            {(
                residual is null
                    ? string.Empty
                    : $"<Predicate><ScalarOperator><Compare><ScalarOperator><Identifier><ColumnReference Schema=\"[{residualSchema}]\" Table=\"[{residualTable}]\" Column=\"[{residual}]\" /></Identifier></ScalarOperator></Compare></ScalarOperator></Predicate>"
            )}
            <Object Schema="[{schema}]" Table="[{table}]" Index="[IX_Child]" /></IndexScan></RelOp>
            </QueryPlan></StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>
            """
        );
    }

    [Test]
    public void It_accepts_a_seek_binding_every_foreign_key_column()
    {
        MssqlCascadePlanParser.Evaluate([Plan("Index Seek")], _child, _columns).IsValid.Should().BeTrue();
    }

    [TestCase(false, "Other")]
    [TestCase(true, "Other")]
    [TestCase(false, "Root")]
    [TestCase(true, "Root")]
    public void It_rejects_any_unbound_or_incomplete_seek_regardless_of_capture_order(
        bool invalidFirst,
        string columns
    )
    {
        var valid = Plan("Index Seek");
        var invalid = Plan("Index Seek", columns: columns);
        XDocument[] plans = invalidFirst ? [invalid, valid] : [valid, invalid];

        MssqlCascadePlanParser.Evaluate(plans, _child, _columns).IsValid.Should().BeFalse();
    }

    [Test]
    public void It_accepts_multiple_valid_seeks_including_a_residual_predicate()
    {
        MssqlCascadePlanParser
            .Evaluate(
                [Plan("Index Seek"), Plan("Index Seek", columns: "Parent", residual: "Root")],
                _child,
                _columns
            )
            .IsValid.Should()
            .BeTrue();
    }

    [Test]
    public void It_rejects_an_absent_capture()
    {
        MssqlCascadePlanParser.Evaluate([], _child, _columns).IsValid.Should().BeFalse();
    }

    [Test]
    public void It_rejects_maintenance_only_xml()
    {
        MssqlCascadePlanParser
            .Evaluate([Plan("Clustered Index Delete"), Plan("Index Delete")], _child, _columns)
            .IsValid.Should()
            .BeFalse();
    }

    [Test]
    public void It_rejects_the_wrong_table_or_schema()
    {
        MssqlCascadePlanParser
            .Evaluate([Plan("Index Seek", table: "Other")], _child, _columns)
            .IsValid.Should()
            .BeFalse();
        MssqlCascadePlanParser
            .Evaluate([Plan("Index Seek", schema: "other")], _child, _columns)
            .IsValid.Should()
            .BeFalse();
    }

    [Test]
    public void It_rejects_scan_operators()
    {
        MssqlCascadePlanParser
            .Evaluate([Plan("Clustered Index Scan")], _child, _columns)
            .IsValid.Should()
            .BeFalse();
        MssqlCascadePlanParser.Evaluate([Plan("Table Scan")], _child, _columns).IsValid.Should().BeFalse();
    }

    [Test]
    public void It_accepts_a_foreign_key_column_applied_as_a_residual_predicate()
    {
        MssqlCascadePlanParser
            .Evaluate([Plan("Index Seek", columns: "Parent", residual: "Root")], _child, _columns)
            .IsValid.Should()
            .BeTrue();
    }

    [TestCase("ParentTable", "edfi")]
    [TestCase("ChildTable", "other")]
    public void It_rejects_a_residual_foreign_key_name_from_another_table_or_schema(
        string residualTable,
        string residualSchema
    )
    {
        MssqlCascadePlanParser
            .Evaluate(
                [
                    Plan(
                        "Index Seek",
                        columns: "Parent",
                        residual: "Root",
                        residualTable: residualTable,
                        residualSchema: residualSchema
                    ),
                ],
                _child,
                _columns
            )
            .IsValid.Should()
            .BeFalse();
    }

    [TestCase("Database")]
    [TestCase("Alias")]
    public void It_rejects_a_residual_foreign_key_from_a_different_database_or_alias(string attribute)
    {
        var plan = Plan("Index Seek", columns: "Parent", residual: "Root");
        XNamespace showplan = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        plan.Descendants(showplan + "Object").Single().SetAttributeValue(attribute, "[expected]");
        foreach (var column in plan.Descendants(showplan + "ColumnReference"))
        {
            column.SetAttributeValue(attribute, "[expected]");
        }
        plan.Descendants(showplan + "Predicate")
            .Descendants(showplan + "ColumnReference")
            .Single()
            .SetAttributeValue(attribute, "[other]");

        MssqlCascadePlanParser.Evaluate([plan], _child, _columns).IsValid.Should().BeFalse();
    }

    [Test]
    public void It_rejects_a_seek_that_binds_no_foreign_key_column()
    {
        MssqlCascadePlanParser
            .Evaluate([Plan("Index Seek", columns: "Other", residual: "Root")], _child, _columns)
            .IsValid.Should()
            .BeFalse();
    }

    [Test]
    public void It_rejects_a_seek_missing_a_foreign_key_column()
    {
        MssqlCascadePlanParser
            .Evaluate([Plan("Index Seek", columns: "Root")], _child, _columns)
            .IsValid.Should()
            .BeFalse();
    }

    [Test]
    public void It_ignores_key_lookups_as_accesses()
    {
        MssqlCascadePlanParser
            .Evaluate([Plan("Clustered Index Seek", lookup: true)], _child, _columns)
            .IsValid.Should()
            .BeFalse();
    }
}

/// <summary>
/// SQL Server guard (DMS-1722) that every affected child table is still sought with full foreign-key equality
/// when its parent row is deleted (D1) and when the root delete cascades (D2). The actual plan of the real
/// cascading DELETE is read under <c>SET STATISTICS XML ON</c> and the operation is rolled back.
/// </summary>
[TestFixture("ds-5.2")]
[TestFixture("ds-5.2-tpdm")]
[TestFixture("sample")]
[NonParallelizable]
[Category("DatabaseIntegration")]
[Category("MssqlIntegration")]
[Category("NestedCollectionIndexPlan")]
[Category(MssqlCiShards.Shard2)]
public class Given_A_Mssql_Nested_Collection_Index_Cascade(string fixtureName)
{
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

        var ddlDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_fixture.GeneratedDdl)));

        _baseline = await MssqlGeneratedDdlBaselineDatabaseFactory.CreateAsync(
            $"{nameof(Given_A_Mssql_Nested_Collection_Index_Cascade)}:{fixtureName}:{ddlDigest}",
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
            SqlDialect.Mssql,
            _fixture.ModelSet
        );
        var verified = 0;

        foreach (var group in cases.GroupBy(candidate => candidate.Resource))
        {
            await using var lease = await _baseline.AcquireRestoredDatabaseAsync();
            var database = lease.Database;

            var seed = NestedCollectionIndexScenarioCatalog.BuildSeed(
                TestContext.CurrentContext.TestDirectory,
                fixtureName,
                group.Key,
                _fixture.ModelSet,
                NestedCollectionIndexScenarioCatalog.HighDocumentCount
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

            foreach (
                var table in group.Select(c => c.Table).Concat(group.Select(c => c.ParentTable)).Distinct()
            )
            {
                await database.ExecuteNonQueryAsync(
                    $"UPDATE STATISTICS [{table.Schema.Value}].[{table.Name}];"
                );
            }

            if (parentDelete)
            {
                foreach (var scenario in group)
                {
                    await VerifyParentDeleteAsync(database, scenario);
                    verified++;
                }
            }
            else
            {
                await VerifyRootDeleteAsync(database, group.Key, group.ToList(), seed);
                verified += group.Count();
            }
        }

        verified.Should().Be(cases.Count, "every affected table is verified");
    }

    private async Task VerifyParentDeleteAsync(
        MssqlGeneratedDdlTestDatabase database,
        NestedCollectionIndexCase scenario
    )
    {
        var context = $"{fixtureName} {scenario.Table} (parent delete)";
        var foreignKey = RequireForeignKey(scenario);
        var parentModel = RequireTableModel(scenario.ParentTable);
        var parentLocator = parentModel.IdentityMetadata.RootScopeLocatorColumns[0].Value;
        var targetColumns = foreignKey.TargetColumns.Select(column => column.Value).ToArray();

        var parentRows = await database.QueryRowsAsync(
            $"""
            SELECT TOP (1) {string.Join(", ", targetColumns.Select(column => $"[{column}]"))}
            FROM {Quote(scenario.ParentTable)}
            WHERE [{parentLocator}] = @target
            ORDER BY {string.Join(", ", targetColumns.Select(column => $"[{column}]"))};
            """,
            new SqlParameter("target", scenario.TargetDocumentId)
        );
        parentRows.Should().ContainSingle($"{context}: a seeded target parent row");

        SqlParameter[] parameters =
        [
            .. targetColumns.Select((column, index) => new SqlParameter($"k{index}", parentRows[0][column])),
        ];
        var deleteSql =
            $"DELETE FROM {Quote(scenario.ParentTable)} WHERE "
            + string.Join(" AND ", targetColumns.Select((column, index) => $"[{column}] = @k{index}"));
        var childPredicate = string.Join(
            " AND ",
            foreignKey.Columns.Select(
                (column, index) =>
                    $"[{column.Value}] = @k{Array.IndexOf(targetColumns, foreignKey.TargetColumns[index].Value)}"
            )
        );

        var plans = await CaptureCascadePlansAsync(
            database,
            deleteSql,
            parameters,
            async (connection, transaction) =>
            {
                var remaining = await CountAsync(
                    connection,
                    transaction,
                    scenario.Table,
                    childPredicate,
                    parameters
                );
                remaining
                    .Should()
                    .Be(0, $"{context}: the cascaded child rows are gone inside the transaction");
            }
        );

        AssertChildAccess(plans, scenario, context);
        await AssertRestoredAsync(database, scenario, context);
    }

    private async Task VerifyRootDeleteAsync(
        MssqlGeneratedDdlTestDatabase database,
        QualifiedResourceName resource,
        IReadOnlyList<NestedCollectionIndexCase> cases,
        NestedCollectionIndexSeed seed
    )
    {
        var root = _fixture
            .ModelSet.ConcreteResourcesInNameOrder.Single(candidate =>
                candidate.ResourceKey.Resource == resource
            )
            .RelationalModel.Root;
        var rootKey = root.Key.Columns[0].ColumnName.Value;
        var deleteSql = $"DELETE FROM {Quote(root.Table)} WHERE [{rootKey}] = @target";
        SqlParameter[] parameters = [new("target", seed.TargetDocumentId)];

        var plans = await CaptureCascadePlansAsync(
            database,
            deleteSql,
            parameters,
            async (connection, transaction) =>
            {
                foreach (var scenario in cases)
                {
                    var remaining = await CountAsync(
                        connection,
                        transaction,
                        scenario.Table,
                        $"[{scenario.RootLocatorColumns[0].Value}] = @target",
                        parameters
                    );
                    remaining.Should().Be(0, $"{scenario.Table}: cascaded away with the root");
                }
            }
        );

        foreach (var scenario in cases)
        {
            var context = $"{fixtureName} {scenario.Table} (root delete cascade)";
            AssertChildAccess(plans, scenario, context);
            await AssertRestoredAsync(database, scenario, context);
        }
    }

    private static void AssertChildAccess(
        IReadOnlyList<XDocument> plans,
        NestedCollectionIndexCase scenario,
        string context
    )
    {
        var result = MssqlCascadePlanParser.Evaluate(
            plans,
            scenario.Table,
            [.. scenario.OriginalForeignKeyColumns.Select(column => column.Value)]
        );

        result
            .IsValid.Should()
            .BeTrue($"{context}: {result.Reason}; index: {result.IndexName ?? "<unknown>"}");
    }

    private static async Task AssertRestoredAsync(
        MssqlGeneratedDdlTestDatabase database,
        NestedCollectionIndexCase scenario,
        string context
    )
    {
        var rows = await database.QueryRowsAsync(
            $"""
            SELECT COUNT_BIG(CASE WHEN [{scenario.RootLocatorColumns[
                0
            ].Value}] = @target THEN 1 END) AS [Target],
                   COUNT_BIG(*) AS [Total]
            FROM {Quote(scenario.Table)};
            """,
            new SqlParameter("target", scenario.TargetDocumentId)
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

    private static async Task<IReadOnlyList<XDocument>> CaptureCascadePlansAsync(
        MssqlGeneratedDdlTestDatabase database,
        string deleteSql,
        SqlParameter[] parameters,
        Func<SqlConnection, SqlTransaction, Task> duringTransaction
    )
    {
        await using SqlConnection connection = new(database.ConnectionString);
        await connection.OpenAsync();

        List<XDocument> plans = [];
        var transaction = (SqlTransaction)await connection.BeginTransactionAsync();

        try
        {
            await ExecuteAsync(connection, transaction, "SET STATISTICS XML ON;");

            try
            {
                await using SqlCommand command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = deleteSql;
                command.CommandTimeout = 600;

                foreach (var parameter in parameters)
                {
                    command.Parameters.Add(new SqlParameter(parameter.ParameterName, parameter.Value));
                }

                await using SqlDataReader reader = await command.ExecuteReaderAsync();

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
                            plans.Add(XDocument.Parse(reader.GetString(0)));
                        }
                    }
                } while (await reader.NextResultAsync());
            }
            finally
            {
                await ExecuteAsync(connection, transaction, "SET STATISTICS XML OFF;");
            }

            await duringTransaction(connection, transaction);
        }
        finally
        {
            await transaction.RollbackAsync();
            await transaction.DisposeAsync();
        }

        await TestContext.Out.WriteLineAsync($"## {deleteSql}: {plans.Count} plans");

        foreach (var plan in plans)
        {
            await TestContext.Out.WriteLineAsync(plan.ToString(SaveOptions.DisableFormatting));
        }

        plans.Should().NotBeEmpty("the actual plan of the cascading delete must be captured");

        return plans;
    }

    private static async Task ExecuteAsync(SqlConnection connection, SqlTransaction transaction, string sql)
    {
        await using SqlCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> CountAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        DbTableName table,
        string predicate,
        SqlParameter[] parameters
    )
    {
        await using SqlCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT COUNT_BIG(*) FROM {Quote(table)} WHERE {predicate}";

        foreach (var parameter in parameters)
        {
            command.Parameters.Add(new SqlParameter(parameter.ParameterName, parameter.Value));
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

    private static string Quote(DbTableName table) => $"[{table.Schema.Value}].[{table.Name}]";
}
