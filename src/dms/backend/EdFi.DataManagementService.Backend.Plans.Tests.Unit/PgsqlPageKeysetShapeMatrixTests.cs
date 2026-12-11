// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.RegularExpressions;
using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Core.External.Model;
using FluentAssertions;
using Npgsql;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Plans.Tests.Unit;

/// <summary>
/// Widens the PostgreSQL carrier proof over the whole shape space of the query-keyset batches: standalone
/// hydration (<c>Build</c>), consistent hydration (<c>BuildConsistent</c>) and the candidate metadata
/// batch, for traditional and cursor selection, both anchors, with and without total count, non-empty
/// and zero-size pages, and every hydration option. Each case pins the statement at every result-set
/// position against an expectation derived from the plan, so a reverted keyset temp table, a moved
/// result set, or a changed selected-key shape fails here.
/// </summary>
[TestFixture]
public class Given_Postgresql_Query_Keyset_Batches_Across_Every_Shape_Option
{
    private const string Ds52FixturePath =
        "../Fixtures/authoritative/ds-5.2/inputs/ds-5.2-api-schema-authoritative.json";

    private const string SetCarrier = "set_config('dms.page_keyset'";
    private const string ArrayParameterName = "@page_document_ids";

    private static readonly QualifiedResourceName _resource = new("Ed-Fi", "StudentSchoolAssociation");

    private static readonly Regex _arrayToken = new(
        "@page_document_ids(?![A-Za-z0-9_])",
        RegexOptions.CultureInvariant
    );

    private static ResourceReadPlan _plan = null!;
    private static string _pageRelation = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _plan = new MappingSetCompiler()
            .Compile(RuntimePlanFixtureModelSetBuilder.Build(Ds52FixturePath, SqlDialect.Pgsql))
            .ReadPlansByResource[_resource];
        _pageRelation = new SqlWriter(SqlDialectFactory.Create(SqlDialect.Pgsql))
            .AppendRelation(_plan.KeysetTable.Table)
            .ToString();
    }

    [Test]
    public void It_exercises_a_plan_with_every_optional_result_set()
    {
        _plan.KeysetTable.Table.Should().BeOfType<SqlRelationRef.PgsqlPageKeyset>();
        _plan.TablePlansInDependencyOrder.Length.Should().BeGreaterThan(1);
        _plan.DescriptorProjectionPlansInOrder.Should().NotBeEmpty();
        _plan.DocumentReferenceLookup.Should().NotBeNull();
        KeysetShapes().Should().HaveCount(12);
        KeysetShapes()
            .Count(static shape => shape.Keyset(_plan).Plan.TotalCountSql is not null)
            .Should()
            .Be(4);
    }

    [TestCaseSource(nameof(HydrationCases))]
    public void It_places_every_hydration_result_set_at_its_position(
        KeysetShape shape,
        bool consistent,
        HydrationExecutionOptions options
    )
    {
        var keyset = shape.Keyset(_plan);
        var statements = Statements(
            consistent
                ? HydrationBatchBuilder.BuildConsistent(_plan, keyset, SqlDialect.Pgsql, options)
                : HydrationBatchBuilder.Build(_plan, keyset, SqlDialect.Pgsql, options)
        );
        var position = 0;

        AssertSelectingStatement(statements[position++], shape, keyset);

        if (keyset.Plan.TotalCountSql is { } totalCountSql)
        {
            statements[position++].Should().Be(Normalize(totalCountSql), "the total count follows selection");
        }

        if (consistent)
        {
            statements[position++].Should().Be(VersionFence(), "the leading version fence precedes metadata");
        }

        AssertMetadataStatement(statements[position++]);

        foreach (var tablePlan in _plan.TablePlansInDependencyOrder)
        {
            statements[position++].Should().Be(Normalize(tablePlan.SelectByKeysetSql));
        }

        if (options.IncludeDescriptorProjection)
        {
            foreach (var descriptorPlan in _plan.DescriptorProjectionPlansInOrder)
            {
                statements[position++].Should().Be(Normalize(descriptorPlan.SelectByKeysetSql));
            }
        }

        if (options.IncludeDocumentReferenceLookup)
        {
            statements[position++].Should().Be(Normalize(_plan.DocumentReferenceLookup!.SelectByKeysetSql));
        }

        if (consistent)
        {
            statements[position++].Should().Be(VersionFence(), "the trailing version fence ends the batch");
        }

        statements.Should().HaveCount(position);
        statements
            .Count(static statement => statement != VersionFence())
            .Should()
            .Be(HydrationExecutor.GetResultSetCount(_plan, keyset, options));
        AssertCarrierReadsFollowSelection(statements, keyset);
    }

    [TestCaseSource(nameof(KeysetShapes))]
    public void It_places_every_candidate_metadata_result_set_at_its_position(KeysetShape shape)
    {
        var keyset = shape.Keyset(_plan);
        var statements = Statements(
            HydrationBatchBuilder.BuildCandidateMetadataBatch(_plan, keyset, SqlDialect.Pgsql)
        );
        var hydrationSelection = Statements(
            HydrationBatchBuilder.Build(_plan, keyset, SqlDialect.Pgsql, new HydrationExecutionOptions())
        )[0];
        var position = 0;

        AssertSelectingStatement(statements[position], shape, keyset);
        statements[position++]
            .Should()
            .Be(hydrationSelection, "both batches report the page's selected keys from one statement");

        if (keyset.Plan.TotalCountSql is { } totalCountSql)
        {
            statements[position++].Should().Be(Normalize(totalCountSql));
        }

        AssertMetadataStatement(statements[position++]);

        statements.Should().HaveCount(position);
        AssertCarrierReadsFollowSelection(statements, keyset);
    }

    [TestCaseSource(nameof(KeysetShapes))]
    public void It_binds_the_planned_parameters_and_one_typed_null_array_for_every_shape(KeysetShape shape)
    {
        var keyset = shape.Keyset(_plan);
        using var command = new NpgsqlCommand();

        HydrationBatchBuilder.AddParameters(command, keyset);

        string[] expectedNames =
        [
            .. PlannedQueryParameterBinder
                .BindParameters(keyset.Plan, keyset.ParameterValues, "test", "test", "test")
                .Select(static binding => binding.Name),
            ArrayParameterName,
        ];
        command.Parameters.Select(static parameter => parameter.ParameterName).Should().Equal(expectedNames);
        command
            .Parameters[^1]
            .NpgsqlDbType.Should()
            .Be(HydrationBatchBuilderTestHelper.PgsqlBigintArrayDbType);
        command.Parameters[^1].Value.Should().Be(DBNull.Value);

        foreach (
            var batch in new[]
            {
                HydrationBatchBuilder.Build(_plan, keyset, SqlDialect.Pgsql, new HydrationExecutionOptions()),
                HydrationBatchBuilder.BuildConsistent(
                    _plan,
                    keyset,
                    SqlDialect.Pgsql,
                    new HydrationExecutionOptions()
                ),
                HydrationBatchBuilder.BuildCandidateMetadataBatch(_plan, keyset, SqlDialect.Pgsql),
            }
        )
        {
            _arrayToken.IsMatch(batch).Should().BeTrue("every query-keyset batch reads the bound array");
        }
    }

    // ---------- assertions ----------

    private static void AssertSelectingStatement(
        string statement,
        KeysetShape shape,
        PageKeysetSpec.Query keyset
    )
    {
        var carriesAnchor = HydrationBatchBuilder.CarriesSelectedAnchor(keyset);
        var columns = carriesAnchor ? "\"DocumentId\", \"ContentVersion\"" : "\"DocumentId\"";
        var projection = carriesAnchor ? "u.\"DocumentId\", u.\"ContentVersion\"" : "u.\"DocumentId\"";

        carriesAnchor.Should().Be(shape.Ordering is PageOrderingMode.ContentVersion);
        statement.Should().StartWith("WITH page_ids AS (\n");
        statement.Should().Contain($"\n)\nSELECT {projection}\nFROM (SELECT {SetCarrier}, ");
        statement.Should().EndWith($") AS u({columns})");
        CountOf(statement, SetCarrier).Should().Be(1);
        statement.Should().NotContain(_pageRelation);
        statement.Should().NotContain(ArrayParameterName);
        statement.Should().NotContain("current_setting(");

        if (shape.ZeroSize)
        {
            var nulls = carriesAnchor
                ? "CAST(NULL AS bigint) AS \"DocumentId\", CAST(NULL AS bigint) AS \"ContentVersion\""
                : "CAST(NULL AS bigint) AS \"DocumentId\"";
            statement.Should().StartWith($"WITH page_ids AS (\nSELECT {nulls} WHERE 1 = 0\n)\n");
        }
        else
        {
            statement
                .Should()
                .StartWith(
                    $"WITH page_ids AS (\n{PlanSqlStatementText.AsEmbeddableBody(keyset.Plan.PageDocumentIdSql)}"
                );
        }
    }

    private static void AssertMetadataStatement(string statement)
    {
        ReadPlanSqlShape
            .ExtractSelectedColumnNames(statement)
            .Should()
            .Equal("DocumentId", "DocumentUuid", "ContentVersion", "ContentLastModifiedAt", "ResourceKeyId");
        statement.Should().Contain("\nFROM \"dms\".\"Document\" d\nINNER JOIN ");
        statement
            .Should()
            .EndWith(
                $"\nINNER JOIN {_pageRelation} k ON d.\"DocumentId\" = k.\"DocumentId\"\n"
                    + "ORDER BY COALESCE(k.\"Ordinal\", d.\"DocumentId\"), d.\"DocumentId\""
            );
        CountOf(statement, _pageRelation).Should().Be(1);
    }

    private static void AssertCarrierReadsFollowSelection(
        List<string> statements,
        PageKeysetSpec.Query keyset
    )
    {
        var totalCount = keyset.Plan.TotalCountSql is null ? 0 : 1;

        statements.Skip(1).Should().OnlyContain(statement => !statement.Contains(SetCarrier));
        statements
            .Skip(1 + totalCount)
            .Should()
            .OnlyContain(
                statement => statement.Contains(_pageRelation),
                "every later statement reads the page"
            );
        statements
            .Skip(1)
            .Take(totalCount)
            .Any(statement => statement.Contains(_pageRelation))
            .Should()
            .BeFalse("the count reads no keyset");
    }

    private static string VersionFence() =>
        $"SELECT d.\"DocumentId\", d.\"ContentVersion\" FROM \"dms\".\"Document\" d INNER JOIN {_pageRelation} k ON d.\"DocumentId\" = k.\"DocumentId\"";

    // ---------- cases ----------

    public sealed record KeysetShape(
        string Name,
        bool Cursor,
        PageOrderingMode Ordering,
        bool IncludeTotalCount,
        bool ZeroSize
    )
    {
        public PageKeysetSpec.Query Keyset(ResourceReadPlan plan)
        {
            PageCandidateMode mode = Cursor
                ? new PageCandidateMode.Cursor(OrderingMode: Ordering)
                : new PageCandidateMode.Traditional(
                    IncludeTotalCountSql: IncludeTotalCount,
                    OrderingMode: Ordering
                );
            var size = ZeroSize ? 0L : 25L;
            Dictionary<string, object?> parameterValues = Cursor
                ? new()
                {
                    [PageCandidateParameterNames.CursorInclusiveMinimum] = 100L,
                    [PageCandidateParameterNames.CursorInclusiveMaximum] = 900L,
                    [PageCandidateParameterNames.PageSize] = size,
                }
                : new()
                {
                    [PageCandidateParameterNames.Offset] = 50L,
                    [PageCandidateParameterNames.Limit] = size,
                };

            return new(
                new PageDocumentIdSqlCompiler(SqlDialect.Pgsql).Compile(
                    new PageDocumentIdQuerySpec(
                        RootTable: plan.Model.Root.Table,
                        Predicates: [],
                        UnifiedAliasMappingsByColumn: new Dictionary<
                            DbColumnName,
                            ColumnStorage.UnifiedAlias
                        >(),
                        Mode: mode
                    )
                ),
                parameterValues,
                Ordering
            );
        }

        public override string ToString() => Name;
    }

    private static IEnumerable<KeysetShape> KeysetShapes()
    {
        foreach (var ordering in new[] { PageOrderingMode.DocumentId, PageOrderingMode.ContentVersion })
        {
            foreach (var zeroSize in new[] { false, true })
            {
                var size = zeroSize ? "size0" : "size25";

                foreach (var includeTotalCount in new[] { false, true })
                {
                    var count = includeTotalCount ? "count" : "nocount";
                    yield return new KeysetShape(
                        $"traditional.{ordering}.{count}.{size}",
                        Cursor: false,
                        ordering,
                        includeTotalCount,
                        zeroSize
                    );
                }

                yield return new KeysetShape(
                    $"cursor.{ordering}.{size}",
                    Cursor: true,
                    ordering,
                    IncludeTotalCount: false,
                    zeroSize
                );
            }
        }
    }

    private static IEnumerable<TestCaseData> HydrationCases()
    {
        foreach (var shape in KeysetShapes())
        {
            foreach (var consistent in new[] { false, true })
            {
                foreach (var descriptors in new[] { false, true })
                {
                    foreach (var references in new[] { false, true })
                    {
                        foreach (var fastPath in new[] { false, true })
                        {
                            yield return new TestCaseData(
                                shape,
                                consistent,
                                new HydrationExecutionOptions(descriptors, references, fastPath)
                            ).SetArgDisplayNames(
                                shape.Name,
                                consistent ? "consistent" : "build",
                                $"descriptors-{descriptors}.references-{references}.fastpath-{fastPath}"
                            );
                        }
                    }
                }
            }
        }
    }

    // ---------- helpers ----------

    private static List<string> Statements(string batch) =>
        [
            .. batch
                .Split(";\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(static statement => statement.Length > 0),
        ];

    private static string Normalize(string statement) => statement.Trim().TrimEnd(';').TrimEnd();

    private static int CountOf(string text, string value) =>
        (text.Length - text.Replace(value, string.Empty, StringComparison.Ordinal).Length) / value.Length;
}

/// <summary>
/// Runs <see cref="ReadPlanSqlShape"/> over every compiled PostgreSQL keyset reader of the authoritative
/// fixtures. Each table reader projects its model's columns, joins the page keyset relation once on its
/// root-scope locator, and orders by its hydration ordering; descriptor projection and document-reference
/// lookup readers join the relation only on one-line <c>INNER JOIN … k ON … = k."DocumentId"</c> lines
/// whose left side is a source table's root-scope locator; and no reader creates or names a temp table.
/// </summary>
[TestFixture("ds-5.2")]
[TestFixture("ds-5.2-tpdm")]
[TestFixture("sample")]
public class Given_Every_Compiled_Postgresql_Keyset_Reader_Of_An_Authoritative_Fixture(string fixtureName)
{
    private const string Ds52InputPath =
        "../Fixtures/authoritative/ds-5.2/inputs/ds-5.2-api-schema-authoritative.json";
    private const string TpdmInputPath =
        "../Fixtures/authoritative/ds-5.2-tpdm/inputs/tpdm-api-schema-authoritative.json";
    private const string SampleInputPath =
        "../Fixtures/authoritative/sample/inputs/sample-api-schema-authoritative.json";

    private static readonly Regex _tempTable = new(
        @"\bCREATE\b|\bTEMP(ORARY)?\b|#",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

    // Descriptor URIs are built as Namespace || '#' || CodeValue, so a '#' inside a literal is no table.
    private static readonly Regex _stringLiteral = new("'(?:[^']|'')*'", RegexOptions.CultureInvariant);

    private ResourceReadPlan[] _plans = [];

    // The carrier relation the readers must join, built from the conventions rather than read from the
    // plan, so a plan compiled over any other keyset relation fails every reader check.
    private static readonly string _relation = Render(
        new SqlRelationRef.PgsqlPageKeyset(
            KeysetTableConventions.PgsqlDocumentIdsParameterName,
            KeysetTableConventions.PgsqlCarrierSettingName
        )
    );

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        (string, bool)[] inputs = fixtureName switch
        {
            "ds-5.2" => [(Ds52InputPath, false)],
            "ds-5.2-tpdm" => [(Ds52InputPath, false), (TpdmInputPath, true)],
            "sample" => [(Ds52InputPath, false), (SampleInputPath, true)],
            _ => throw new ArgumentOutOfRangeException(nameof(fixtureName), fixtureName, null),
        };

        _plans =
        [
            .. new MappingSetCompiler()
                .Compile(RuntimePlanFixtureModelSetBuilder.Build(inputs, SqlDialect.Pgsql))
                .ReadPlansByResource.OrderBy(static entry => entry.Key.ProjectName, StringComparer.Ordinal)
                .ThenBy(static entry => entry.Key.ResourceName, StringComparer.Ordinal)
                .Select(static entry => entry.Value),
        ];
    }

    [Test]
    public void It_compiles_every_read_plan_over_the_postgresql_page_keyset_relation()
    {
        _plans.Length.Should().BeGreaterThan(50);
        _plans
            .Select(static plan => plan.KeysetTable.Table)
            .Should()
            .AllBeOfType<SqlRelationRef.PgsqlPageKeyset>();
        _plans
            .Select(static plan => plan.KeysetTable.DocumentIdColumnName.Value)
            .Should()
            .OnlyContain(static name => name == "DocumentId");
        _plans.Count(static plan => plan.DescriptorProjectionPlansInOrder.Length > 0).Should().BePositive();
        _plans.Count(static plan => plan.DocumentReferenceLookup is not null).Should().BePositive();
    }

    [Test]
    public void It_shapes_every_table_reader_from_its_model()
    {
        List<string> violations = [];
        var checkedReaders = 0;

        foreach (var plan in _plans)
        {
            var relation = _relation;

            foreach (var tablePlan in plan.TablePlansInDependencyOrder)
            {
                var description = $"{plan.Model.Resource} {tablePlan.TableModel.Table}";
                var sql = tablePlan.SelectByKeysetSql;
                var locator = RelationalResourceModelCompileValidator
                    .ResolveRootScopeLocatorColumnOrThrow(tablePlan.TableModel, "read plan")
                    .Value;

                Check(
                    violations,
                    description,
                    "select list",
                    ReadPlanSqlShape
                        .ExtractSelectedColumnNames(sql)
                        .SequenceEqual(
                            tablePlan.TableModel.Columns.Select(static column => column.ColumnName.Value)
                        )
                );
                Check(
                    violations,
                    description,
                    "order by",
                    ReadPlanSqlShape
                        .ExtractOrderByColumnNames(sql)
                        .SequenceEqual(
                            RelationalResourceModelCompileValidator
                                .ResolveHydrationOrderingColumnsOrThrow(tablePlan.TableModel, "read plan")
                                .Select(static column => column.Value)
                        )
                );
                Check(
                    violations,
                    description,
                    "join left",
                    ReadPlanSqlShape.ExtractJoinLeftColumnName(sql) == locator
                );
                Check(
                    violations,
                    description,
                    "join right",
                    ReadPlanSqlShape.ExtractJoinRightColumnName(sql) == "DocumentId"
                );
                Check(violations, description, "join alias", ReadPlanSqlShape.ExtractJoinAlias(sql) == "k");
                Check(violations, description, "one relation", CountOf(sql, relation) == 1);
                Check(
                    violations,
                    description,
                    "relation on the join line",
                    KeysetJoinLines(sql, relation).Length == 1
                );
                CheckNoTempTable(violations, description, sql);

                var singleDocumentSql = tablePlan.SelectBySingleDocumentSql;

                if (singleDocumentSql is not null)
                {
                    Check(
                        violations,
                        description,
                        "single-document select list",
                        ReadPlanSqlShape
                            .ExtractSelectedColumnNames(singleDocumentSql)
                            .SequenceEqual(ReadPlanSqlShape.ExtractSelectedColumnNames(sql))
                    );
                    Check(
                        violations,
                        description,
                        "single-document where",
                        ReadPlanSqlShape.ExtractWhereLeftColumnName(singleDocumentSql) == locator
                            && ReadPlanSqlShape.ExtractWhereRightParameterName(singleDocumentSql)
                                == HydrationSqlConventions.SingleDocumentIdParameterName
                    );
                    Check(
                        violations,
                        description,
                        "single-document reads no keyset",
                        !singleDocumentSql.Contains(relation, StringComparison.Ordinal)
                            && !singleDocumentSql.Contains("page_document_ids", StringComparison.Ordinal)
                    );
                }

                checkedReaders++;
            }
        }

        TestContext.Out.WriteLine($"{fixtureName}: {checkedReaders} PostgreSQL table readers checked.");
        violations.Should().BeEmpty();
        checkedReaders.Should().BeGreaterThan(_plans.Length);
    }

    [Test]
    public void It_joins_every_descriptor_and_reference_reader_on_a_source_root_scope_locator()
    {
        List<string> violations = [];
        var checkedReaders = 0;

        foreach (var plan in _plans)
        {
            var relation = _relation;
            var tableModels = plan.TablePlansInDependencyOrder.ToDictionary(
                static tablePlan => tablePlan.TableModel.Table,
                static tablePlan => tablePlan.TableModel
            );
            List<(string Description, string Sql, DbTableName[] SourceTables, int? ExpectedJoins)> readers =
            [];

            for (var index = 0; index < plan.DescriptorProjectionPlansInOrder.Length; index++)
            {
                var descriptorPlan = plan.DescriptorProjectionPlansInOrder[index];
                readers.Add(
                    (
                        $"{plan.Model.Resource} descriptor projection {index}",
                        descriptorPlan.SelectByKeysetSql,
                        [.. descriptorPlan.SourcesInOrder.Select(static source => source.Table).Distinct()],
                        null
                    )
                );
            }

            if (plan.DocumentReferenceLookup is { } lookup)
            {
                DbTableName[] lookupTables =
                [
                    .. lookup.SourcesInOrder.Select(static source => source.Table).Distinct(),
                ];
                readers.Add(
                    (
                        $"{plan.Model.Resource} document-reference lookup",
                        lookup.SelectByKeysetSql,
                        lookupTables,
                        lookupTables.Length
                    )
                );
            }

            foreach (var (description, sql, sourceTables, expectedJoins) in readers)
            {
                var joinLines = KeysetJoinLines(sql, relation);
                var locators = sourceTables
                    .Select(table =>
                        RelationalResourceModelCompileValidator
                            .ResolveRootScopeLocatorColumnOrThrow(tableModels[table], "read plan")
                            .Value
                    )
                    .ToHashSet(StringComparer.Ordinal);

                Check(violations, description, "joins the page", joinLines.Length > 0);
                Check(
                    violations,
                    description,
                    "relation only on join lines",
                    joinLines.Length == CountOf(sql, relation)
                );
                Check(
                    violations,
                    description,
                    "join count",
                    expectedJoins is null
                        ? joinLines.Length >= sourceTables.Length
                        : joinLines.Length == expectedJoins
                );
                CheckNoTempTable(violations, description, sql);

                foreach (var joinLine in joinLines)
                {
                    Check(
                        violations,
                        description,
                        $"join alias in '{joinLine}'",
                        ReadPlanSqlShape.ExtractJoinAlias(joinLine) == "k"
                    );
                    Check(
                        violations,
                        description,
                        $"join right in '{joinLine}'",
                        ReadPlanSqlShape.ExtractJoinRightColumnName(joinLine) == "DocumentId"
                    );
                    Check(
                        violations,
                        description,
                        $"join left in '{joinLine}'",
                        locators.Contains(ReadPlanSqlShape.ExtractJoinLeftColumnName(joinLine))
                    );
                }

                checkedReaders++;
            }
        }

        TestContext.Out.WriteLine(
            $"{fixtureName}: {checkedReaders} PostgreSQL descriptor and reference readers checked."
        );
        violations.Should().BeEmpty();
        checkedReaders.Should().BeGreaterThan(_plans.Length / 2);
    }

    private static string[] KeysetJoinLines(string sql, string relation) =>
        [
            .. sql.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(static line => line.Trim())
                .Where(line =>
                    line.StartsWith($"INNER JOIN {relation} k ON ", StringComparison.Ordinal)
                    && !line[$"INNER JOIN {relation} k ON ".Length..]
                        .Contains(relation, StringComparison.Ordinal)
                ),
        ];

    private static void Check(List<string> violations, string description, string rule, bool holds)
    {
        if (!holds)
        {
            violations.Add($"{description}: {rule}");
        }
    }

    private static void CheckNoTempTable(List<string> violations, string description, string sql)
    {
        var match = _tempTable.Match(_stringLiteral.Replace(sql, "''"));
        Check(violations, description, $"no temp table, found '{match.Value}'", !match.Success);
    }

    private static int CountOf(string text, string value) =>
        (text.Length - text.Replace(value, string.Empty, StringComparison.Ordinal).Length) / value.Length;

    private static string Render(SqlRelationRef relation) =>
        new SqlWriter(SqlDialectFactory.Create(SqlDialect.Pgsql)).AppendRelation(relation).ToString();
}
