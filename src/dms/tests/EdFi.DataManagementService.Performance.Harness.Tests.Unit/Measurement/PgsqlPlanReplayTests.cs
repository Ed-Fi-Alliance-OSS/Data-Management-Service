// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Text.RegularExpressions;
using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Backend.RelationalModel.Build;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.Harness.Results;
using FluentAssertions;
using Npgsql;

namespace EdFi.DataManagementService.Performance.Harness.Tests.Unit.Measurement;

/// <summary>
/// Real PostgreSQL SQL built in-process: the resource query batch (P1) and the selected-page batch
/// (P3) of the compiled DS 5.2 <c>StudentSchoolAssociation</c> read plan, and partition-boundary
/// statements from <see cref="PartitionWindowSqlCompiler" />.
/// </summary>
/// <remarks>
/// The batches come from the public <see cref="HydrationBatchBuilder.Build(ResourceReadPlan, PageKeysetSpec, SqlDialect, HydrationExecutionOptions)" />.
/// Production's standalone batch adds two document-version fences, which read the same keyset
/// relation and therefore bind by the same rule.
/// </remarks>
internal static class PgsqlReplaySamples
{
    public const string KeysetName = "page_document_ids";

    private const string Ds52FixtureDirectory = "src/dms/backend/Fixtures/authoritative/ds-5.2";

    private static readonly Lazy<ResourceReadPlan> _plan = new(CompilePlan);

    private static readonly Regex _keysetToken = new(
        "@page_document_ids(?![A-Za-z0-9_])",
        RegexOptions.CultureInvariant
    );

    private static readonly HydrationExecutionOptions _options = new(
        IncludeDescriptorProjection: true,
        IncludeDocumentReferenceLookup: true,
        UseSingleDocumentFastPath: false
    );

    public static ResourceReadPlan Plan => _plan.Value;

    /// <summary>
    /// A query keyset batch as the traditional baseline subject (<c>5656477957eb</c>) emits it, before the
    /// carrier existed. Statements 1 to 4 are verbatim from that commit's
    /// <c>Given_HydrationBatchBuilder_With_Query_Keyset.It_should_emit_query_keyset_batch_with_terminated_statement_boundaries</c>
    /// pin, and the reader is verbatim from its
    /// <c>PgsqlPlanDialectTests.It_should_emit_canonical_document_metadata_select</c> pin.
    /// </summary>
    public const string LegacyQueryKeysetBatch = """
        DROP TABLE IF EXISTS "page";
        CREATE TEMP TABLE "page" ("DocumentId" bigint PRIMARY KEY) ON COMMIT DROP;

        WITH page_ids AS (
        SELECT r."DocumentId" FROM "edfi"."School" r ORDER BY r."DocumentId" LIMIT @limit OFFSET @offset
        )
        INSERT INTO "page" ("DocumentId")
        SELECT "DocumentId" FROM page_ids;

        SELECT COUNT(*) AS TotalCount FROM "edfi"."School" r;

        SELECT
            d."DocumentId",
            d."DocumentUuid",
            d."ContentVersion",
            d."IdentityVersion",
            d."ContentLastModifiedAt",
            d."IdentityLastModifiedAt"
        FROM "dms"."Document" d
        INNER JOIN "page" k ON d."DocumentId" = k."DocumentId"
        ORDER BY d."DocumentId";

        """;

    public static IReadOnlyDictionary<string, object?> LegacyQueryKeysetValues =>
        new Dictionary<string, object?> { ["offset"] = 0L, ["limit"] = 25L };

    public static PageKeysetSpec.Query QueryKeyset(string? filterParameterName = null)
    {
        Dictionary<string, object?> values = new()
        {
            [PageCandidateParameterNames.Offset] = 50L,
            [PageCandidateParameterNames.Limit] = 25L,
        };
        List<QueryValuePredicate> predicates = [];
        if (filterParameterName is not null)
        {
            predicates.Add(
                new QueryValuePredicate(
                    new DbColumnName("DocumentId"),
                    QueryComparisonOperator.Equal,
                    filterParameterName
                )
            );
            values[filterParameterName] = 42L;
        }

        return new PageKeysetSpec.Query(
            new PageDocumentIdSqlCompiler(SqlDialect.Pgsql).Compile(
                new PageDocumentIdQuerySpec(
                    RootTable: Plan.Model.Root.Table,
                    Predicates: predicates,
                    UnifiedAliasMappingsByColumn: new Dictionary<DbColumnName, ColumnStorage.UnifiedAlias>(),
                    Mode: new PageCandidateMode.Traditional(
                        IncludeTotalCountSql: false,
                        OrderingMode: PageOrderingMode.DocumentId
                    )
                )
            ),
            values,
            PageOrderingMode.DocumentId
        );
    }

    public static string ResourceQueryBatch(PageKeysetSpec.Query keyset) =>
        HydrationBatchBuilder.Build(Plan, keyset, SqlDialect.Pgsql, _options);

    public static string SelectedPageBatch() =>
        HydrationBatchBuilder.Build(
            Plan,
            new PageKeysetSpec.SelectedPage([30L, 10L, 20L]),
            SqlDialect.Pgsql,
            _options
        );

    /// <summary>
    /// A partition-boundary statement over a candidate relation filtered on one query field, and the
    /// values the relational channel captures for it (bare names, as
    /// <c>RelationalCommandCapture.ParameterValues</c> records them).
    /// </summary>
    public static (string Sql, IReadOnlyDictionary<string, object?> Values) PartitionBoundary(
        string filterParameterName
    )
    {
        PageCandidateMode.UnpagedCandidates mode = new();
        PageDocumentIdSqlPlan candidatePlan = new PageDocumentIdSqlCompiler(SqlDialect.Pgsql).Compile(
            new PageDocumentIdQuerySpec(
                RootTable: new DbTableName(new DbSchemaName("edfi"), "School"),
                Predicates:
                [
                    new QueryValuePredicate(
                        new DbColumnName("SchoolYear"),
                        QueryComparisonOperator.Equal,
                        filterParameterName
                    ),
                ],
                UnifiedAliasMappingsByColumn: new Dictionary<DbColumnName, ColumnStorage.UnifiedAlias>(),
                Mode: mode
            )
        );
        PageDocumentIdSqlPlan boundaryPlan = new PartitionWindowSqlCompiler(SqlDialect.Pgsql).Compile(
            candidatePlan,
            mode
        );

        Dictionary<string, object?> values = [];
        long nextValue = 2025L;
        foreach (QuerySqlParameter parameter in boundaryPlan.PageParametersInOrder)
        {
            values[parameter.ParameterName] = nextValue++;
        }

        return (boundaryPlan.PageDocumentIdSql, values);
    }

    /// <summary>
    /// The binding the replay performed before replay modes existed: for each split statement, every
    /// captured value whose name the bounded regex finds in the statement text, in capture order.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<(string Name, object? Value)>> PreModeBinding(
        string sql,
        IReadOnlyDictionary<string, object?> values
    ) =>
        [
            .. PgsqlPlanCapture
                .SplitHydrationBatch(sql)
                .Select(statement =>
                    (IReadOnlyList<(string, object?)>)
                        [
                            .. values
                                .Where(pair =>
                                    Regex.IsMatch(
                                        statement.Sql,
                                        "@" + Regex.Escape(pair.Key) + "(?![A-Za-z0-9_])"
                                    )
                                )
                                .Select(pair => (pair.Key, pair.Value)),
                        ]
                ),
        ];

    public static bool ReadsKeyset(string statementSql) => _keysetToken.IsMatch(statementSql);

    public static bool IsKeyset(PgsqlReplayParameter parameter) =>
        string.Equals(parameter.Name.TrimStart('@'), KeysetName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The parameter production binds for the keyset, typed by production's own configuration.
    /// </summary>
    public static NpgsqlParameter ProductionKeysetParameter(PageKeysetSpec keyset)
    {
        using NpgsqlCommand command = new();
        HydrationBatchBuilder.AddParameters(command, keyset);
        return command.Parameters.Single(parameter => parameter.ParameterName == "@" + KeysetName);
    }

    /// <summary>
    /// Materializes a planned parameter the way the replay's command builder does.
    /// </summary>
    public static NpgsqlParameter Materialize(PgsqlReplayParameter parameter)
    {
        NpgsqlParameter npgsqlParameter = new()
        {
            ParameterName = parameter.Name,
            Value = parameter.Value ?? DBNull.Value,
        };
        parameter.ConfigureParameter?.Invoke(npgsqlParameter);
        return npgsqlParameter;
    }

    private static ResourceReadPlan CompilePlan()
    {
        string fixtureDirectory = FixturePathResolver.ResolveRepositoryRelativePath(
            TestContext.CurrentContext.TestDirectory,
            Ds52FixtureDirectory
        );
        // The loader caches its schema set and model building attaches its nodes, so build from a
        // clone, as the DDL pipeline does.
        EffectiveSchemaSet schema = DdlPipelineHelpers.CloneEffectiveSchemaSet(
            EffectiveSchemaFixtureLoader.LoadFromFixtureDirectory(fixtureDirectory)
        );
        DerivedRelationalModelSet modelSet = new DerivedRelationalModelSetBuilder(
            RelationalModelSetPasses.CreateDefault()
        ).Build(schema, SqlDialect.Pgsql, new PgsqlDialectRules());

        return new MappingSetCompiler().Compile(modelSet).ReadPlansByResource[
            new QualifiedResourceName("Ed-Fi", "StudentSchoolAssociation")
        ];
    }
}

[TestFixture]
public class Given_A_Compiled_Pgsql_Resource_Query_Batch
{
    private PageKeysetSpec.Query _keyset = null!;
    private string _batch = null!;
    private IReadOnlyList<PgsqlReplayStatement> _plan = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _keyset = PgsqlReplaySamples.QueryKeyset();
        _batch = PgsqlReplaySamples.ResourceQueryBatch(_keyset);
        _plan = PgsqlPlanCapture.PlanReplay(
            _batch,
            _keyset.ParameterValues,
            new PgsqlReplayMode.ResourceQuery()
        );
    }

    [Test]
    public void It_splits_the_real_batch_with_its_literals_intact()
    {
        IReadOnlyList<PgsqlBatchStatement> statements = PgsqlPlanCapture.SplitHydrationBatch(_batch);

        // No literal in the generated batch contains ";\n", so a plain split counts its statements.
        statements
            .Should()
            .HaveCount(
                _batch.Split(";\n", StringSplitOptions.RemoveEmptyEntries).Count(s => s.Trim().Length > 0)
            );
        statements.Should().OnlyContain(statement => statement.Kind == PgsqlStatementKind.Explained);
        statements[0].Sql.Should().StartWith("WITH page_ids AS (");
        statements[0].Sql.Should().Contain("set_config('dms.page_keyset', ");
        statements[0].Sql.Should().Contain("','");
        statements[0].Sql.Should().Contain("'')");
        statements
            .Skip(1)
            .Should()
            .Contain(statement => statement.Sql.Contains("current_setting('dms.page_keyset', true)"));
    }

    [Test]
    public void It_binds_the_typed_null_keyset_on_each_referencing_statement_and_nowhere_else()
    {
        _plan.Count(replay => PgsqlReplaySamples.ReadsKeyset(replay.Statement.Sql)).Should().BeGreaterThan(1);

        foreach (PgsqlReplayStatement replay in _plan)
        {
            List<PgsqlReplayParameter> keysetParameters =
            [
                .. replay.Parameters.Where(PgsqlReplaySamples.IsKeyset),
            ];
            if (PgsqlReplaySamples.ReadsKeyset(replay.Statement.Sql))
            {
                keysetParameters
                    .Should()
                    .ContainSingle($"statement {replay.Statement.StatementNumber} reads the keyset");
                keysetParameters[0].Value.Should().Be(DBNull.Value);
            }
            else
            {
                keysetParameters
                    .Should()
                    .BeEmpty($"statement {replay.Statement.StatementNumber} reads no keyset");
            }
        }
    }

    [Test]
    public void It_types_the_keyset_parameter_exactly_as_production_does()
    {
        NpgsqlParameter production = PgsqlReplaySamples.ProductionKeysetParameter(_keyset);
        NpgsqlParameter replayed = PgsqlReplaySamples.Materialize(
            _plan.SelectMany(replay => replay.Parameters).First(PgsqlReplaySamples.IsKeyset)
        );

        replayed.ParameterName.Should().Be(production.ParameterName);
        replayed.NpgsqlDbType.Should().Be(production.NpgsqlDbType);
        replayed.Value.Should().Be(production.Value);
    }

    [Test]
    public void It_binds_the_captured_paging_values_on_the_selecting_statement_only()
    {
        _plan[0]
            .Parameters.Select(parameter => (parameter.Name, parameter.Value, parameter.ConfigureParameter))
            .Should()
            .Equal(("offset", (object?)50L, (Action<DbParameter>?)null), ("limit", 25L, null));
        _plan
            .Skip(1)
            .SelectMany(replay => replay.Parameters)
            .Should()
            .OnlyContain(parameter => PgsqlReplaySamples.IsKeyset(parameter));
    }

    [Test]
    public void It_binds_a_renamed_query_field_from_the_captured_values_and_the_keyset_separately()
    {
        PageKeysetSpec.Query keyset = PgsqlReplaySamples.QueryKeyset("page_document_ids_2");
        string batch = PgsqlReplaySamples.ResourceQueryBatch(keyset);
        batch.Should().Contain("@page_document_ids_2");

        IReadOnlyList<PgsqlReplayStatement> plan = PgsqlPlanCapture.PlanReplay(
            batch,
            keyset.ParameterValues,
            new PgsqlReplayMode.ResourceQuery()
        );

        List<PgsqlReplayParameter> parameters = [.. plan.SelectMany(replay => replay.Parameters)];
        parameters
            .Where(parameter => parameter.Name == "page_document_ids_2")
            .Should()
            .ContainSingle()
            .Which.Should()
            .Be(new PgsqlReplayParameter("page_document_ids_2", 42L, null));
        parameters.Where(PgsqlReplaySamples.IsKeyset).Should().NotBeEmpty();
        parameters
            .Where(PgsqlReplaySamples.IsKeyset)
            .Select(parameter => (parameter.Value, IsTyped: parameter.ConfigureParameter is not null))
            .Should()
            .OnlyContain(binding => binding.Value == DBNull.Value && binding.IsTyped);
    }

    [Test]
    public void It_treats_the_name_as_no_evidence_of_a_hydration_batch_in_no_keyset_mode()
    {
        // The same SQL, mislabeled NoKeyset but with a captured page_document_ids value, is replayed as
        // ordinary SQL: the mode comes from the capture source, never from the name.
        Dictionary<string, object?> values = new(_keyset.ParameterValues) { ["page_document_ids"] = 7L };

        IReadOnlyList<PgsqlReplayStatement> plan = PgsqlPlanCapture.PlanReplay(
            _batch,
            values,
            new PgsqlReplayMode.NoKeyset()
        );

        plan.SelectMany(replay => replay.Parameters)
            .Where(PgsqlReplaySamples.IsKeyset)
            .Select(parameter =>
                (parameter.Name, parameter.Value, IsTyped: parameter.ConfigureParameter is not null)
            )
            .Should()
            .NotBeEmpty()
            .And.OnlyContain(binding =>
                binding.Name == "page_document_ids" && Equals(binding.Value, 7L) && !binding.IsTyped
            );
    }
}

[TestFixture]
public class Given_A_Compiled_Pgsql_Selected_Page_Batch
{
    private string _batch = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _batch = PgsqlReplaySamples.SelectedPageBatch();
    }

    [TestCase(new long[] { 30L, 10L, 20L })]
    [TestCase(new long[0])]
    public void It_binds_the_typed_ids_in_order_on_each_referencing_statement(long[] ids)
    {
        IReadOnlyList<PgsqlReplayStatement> plan = PgsqlPlanCapture.PlanReplay(
            _batch,
            new Dictionary<string, object?>(),
            new PgsqlReplayMode.SelectedPage(ids)
        );
        NpgsqlParameter production = PgsqlReplaySamples.ProductionKeysetParameter(
            new PageKeysetSpec.SelectedPage(ids)
        );

        plan.Should().Contain(replay => PgsqlReplaySamples.ReadsKeyset(replay.Statement.Sql));
        foreach (PgsqlReplayStatement replay in plan)
        {
            if (!PgsqlReplaySamples.ReadsKeyset(replay.Statement.Sql))
            {
                replay.Parameters.Should().BeEmpty();
                continue;
            }

            NpgsqlParameter replayed = PgsqlReplaySamples.Materialize(replay.Parameters.Single());
            replayed.ParameterName.Should().Be(production.ParameterName);
            replayed.NpgsqlDbType.Should().Be(production.NpgsqlDbType);
            replayed.Value.Should().BeOfType<long[]>().Which.Should().Equal(ids);
        }
    }

    [TestCase(1)]
    [TestCase(25)]
    [TestCase(500)]
    public void It_binds_a_selected_page_of_each_tested_size_exactly_as_production_does(int size)
    {
        long[] ids = [.. Enumerable.Range(1, size).Select(index => (long)(size - index + 1) * 10L)];
        IReadOnlyList<PgsqlReplayStatement> plan = PgsqlPlanCapture.PlanReplay(
            _batch,
            new Dictionary<string, object?>(),
            new PgsqlReplayMode.SelectedPage(ids)
        );
        NpgsqlParameter production = PgsqlReplaySamples.ProductionKeysetParameter(
            new PageKeysetSpec.SelectedPage(ids)
        );

        NpgsqlParameter replayed = PgsqlReplaySamples.Materialize(
            plan.SelectMany(replay => replay.Parameters).First(PgsqlReplaySamples.IsKeyset)
        );

        replayed.ParameterName.Should().Be(production.ParameterName);
        replayed.NpgsqlDbType.Should().Be(production.NpgsqlDbType);
        replayed.Value.Should().BeOfType<long[]>().Which.Should().Equal((long[])production.Value!);
    }
}

[TestFixture]
public class Given_The_Replay_Keyset_Names
{
    [Test]
    public void It_uses_the_production_keyset_parameter_and_carrier_names()
    {
        PgsqlPlanCapture
            .KeysetParameterName.Should()
            .Be(KeysetTableConventions.PgsqlDocumentIdsParameterName);
        PgsqlPlanCapture.CarrierSettingName.Should().Be(KeysetTableConventions.PgsqlCarrierSettingName);
    }
}

[TestFixture]
public class Given_A_Legacy_Temp_Table_Query_Batch
{
    private IReadOnlyList<PgsqlReplayStatement> _plan = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _plan = PgsqlPlanCapture.PlanReplay(
            PgsqlReplaySamples.LegacyQueryKeysetBatch,
            PgsqlReplaySamples.LegacyQueryKeysetValues,
            new PgsqlReplayMode.LegacyTempTableQuery()
        );
    }

    [Test]
    public void It_executes_the_drop_and_create_as_setup_and_explains_the_rest()
    {
        _plan
            .Select(replay => replay.Statement.Kind)
            .Should()
            .Equal(
                PgsqlStatementKind.Setup,
                PgsqlStatementKind.Setup,
                PgsqlStatementKind.Explained,
                PgsqlStatementKind.Explained,
                PgsqlStatementKind.Explained
            );
    }

    [Test]
    public void It_binds_the_captured_paging_values_on_the_filling_statement_and_injects_no_keyset()
    {
        _plan[2]
            .Parameters.Should()
            .Equal(
                new PgsqlReplayParameter("offset", 0L, null),
                new PgsqlReplayParameter("limit", 25L, null)
            );
        _plan.Where((_, index) => index != 2).SelectMany(replay => replay.Parameters).Should().BeEmpty();
    }

    [Test]
    public void It_binds_exactly_what_the_pre_mode_replay_bound()
    {
        _plan
            .Select(replay =>
                replay.Parameters.Select(parameter => (parameter.Name, parameter.Value)).ToList()
            )
            .Should()
            .BeEquivalentTo(
                PgsqlReplaySamples.PreModeBinding(
                    PgsqlReplaySamples.LegacyQueryKeysetBatch,
                    PgsqlReplaySamples.LegacyQueryKeysetValues
                ),
                options => options.WithStrictOrdering()
            );
    }

    [Test]
    public void It_rejects_the_carrier_resource_query_batch()
    {
        PageKeysetSpec.Query keyset = PgsqlReplaySamples.QueryKeyset();

        FluentActions
            .Invoking(() =>
                PgsqlPlanCapture.PlanReplay(
                    PgsqlReplaySamples.ResourceQueryBatch(keyset),
                    keyset.ParameterValues,
                    new PgsqlReplayMode.LegacyTempTableQuery()
                )
            )
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage(
                "The LegacyTempTableQuery replay requires a batch that never touches the 'dms.page_keyset' "
                    + "carrier; statement 1 does."
            );
    }

    [Test]
    public void It_rejects_the_carrier_selected_page_batch()
    {
        FluentActions
            .Invoking(() =>
                PgsqlPlanCapture.PlanReplay(
                    PgsqlReplaySamples.SelectedPageBatch(),
                    new Dictionary<string, object?>(),
                    new PgsqlReplayMode.LegacyTempTableQuery()
                )
            )
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage("The LegacyTempTableQuery replay requires *");
    }

    [Test]
    public void It_rejects_a_batch_whose_setup_creates_another_table()
    {
        string otherTable = PgsqlReplaySamples.LegacyQueryKeysetBatch.Replace(
            "CREATE TEMP TABLE \"page\"",
            "CREATE TEMP TABLE \"other\"",
            StringComparison.Ordinal
        );

        FluentActions
            .Invoking(() =>
                PgsqlPlanCapture.PlanReplay(
                    otherTable,
                    PgsqlReplaySamples.LegacyQueryKeysetValues,
                    new PgsqlReplayMode.LegacyTempTableQuery()
                )
            )
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage(
                "The LegacyTempTableQuery replay requires statements 1 and 2 to drop and create the \"page\" "
                    + "keyset temp table; statement 1 is 'DROP TABLE IF EXISTS \"page\"'."
            );
    }

    [Test]
    public void It_rejects_a_batch_that_never_fills_the_table()
    {
        string unfilled = string.Join(
            ";\n",
            PgsqlPlanCapture
                .SplitHydrationBatch(PgsqlReplaySamples.LegacyQueryKeysetBatch)
                .Where(statement => statement.StatementNumber != 3)
                .Select(statement => statement.Sql)
        );

        FluentActions
            .Invoking(() =>
                PgsqlPlanCapture.PlanReplay(
                    unfilled,
                    PgsqlReplaySamples.LegacyQueryKeysetValues,
                    new PgsqlReplayMode.LegacyTempTableQuery()
                )
            )
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage(
                "The LegacyTempTableQuery replay requires a statement that fills the \"page\" keyset temp "
                    + "table; no statement does."
            );
    }

    [Test]
    public void It_is_rejected_by_resource_query()
    {
        FluentActions
            .Invoking(() =>
                PgsqlPlanCapture.PlanReplay(
                    PgsqlReplaySamples.LegacyQueryKeysetBatch,
                    PgsqlReplaySamples.LegacyQueryKeysetValues,
                    new PgsqlReplayMode.ResourceQuery()
                )
            )
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage(
                "The ResourceQuery replay requires a batch that creates no table; statement 1 is "
                    + "'DROP TABLE IF EXISTS \"page\"'."
            );
    }

    [Test]
    public void It_is_rejected_by_selected_page()
    {
        FluentActions
            .Invoking(() =>
                PgsqlPlanCapture.PlanReplay(
                    PgsqlReplaySamples.LegacyQueryKeysetBatch,
                    new Dictionary<string, object?>(),
                    new PgsqlReplayMode.SelectedPage([1L])
                )
            )
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage(
                "The SelectedPage replay requires a batch that creates no table; statement 1 is "
                    + "'DROP TABLE IF EXISTS \"page\"'."
            );
    }
}

[TestFixture]
public class Given_A_Replay_Mode_That_Does_Not_Match_The_Batch
{
    private PageKeysetSpec.Query _keyset = null!;
    private string _resourceQueryBatch = null!;
    private string _selectedPageBatch = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _keyset = PgsqlReplaySamples.QueryKeyset();
        _resourceQueryBatch = PgsqlReplaySamples.ResourceQueryBatch(_keyset);
        _selectedPageBatch = PgsqlReplaySamples.SelectedPageBatch();
    }

    [Test]
    public void It_rejects_resource_query_over_the_selected_page_batch()
    {
        FluentActions
            .Invoking(() =>
                PgsqlPlanCapture.PlanReplay(
                    _selectedPageBatch,
                    new Dictionary<string, object?>(),
                    new PgsqlReplayMode.ResourceQuery()
                )
            )
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage("The ResourceQuery replay requires statement 1 to select the page*");
    }

    [Test]
    public void It_rejects_resource_query_over_a_batch_with_no_selecting_statement()
    {
        string readersOnly = string.Join(
            ";\n",
            PgsqlPlanCapture
                .SplitHydrationBatch(_resourceQueryBatch)
                .Skip(1)
                .Select(statement => statement.Sql)
        );

        FluentActions
            .Invoking(() =>
                PgsqlPlanCapture.PlanReplay(
                    readersOnly,
                    _keyset.ParameterValues,
                    new PgsqlReplayMode.ResourceQuery()
                )
            )
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage("The ResourceQuery replay requires statement 1 to select the page*");
    }

    [Test]
    public void It_rejects_selected_page_over_the_resource_query_batch()
    {
        FluentActions
            .Invoking(() =>
                PgsqlPlanCapture.PlanReplay(
                    _resourceQueryBatch,
                    _keyset.ParameterValues,
                    new PgsqlReplayMode.SelectedPage([1L])
                )
            )
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage(
                "The SelectedPage replay requires a batch that sets no 'dms.page_keyset' carrier; statement 1 sets it."
            );
    }

    [Test]
    public void It_rejects_resource_query_over_a_carrier_batch_that_also_creates_the_legacy_table()
    {
        string withSetup =
            "DROP TABLE IF EXISTS \"page\";\n"
            + "CREATE TEMP TABLE \"page\" (\"DocumentId\" bigint PRIMARY KEY) ON COMMIT DROP;\n"
            + _resourceQueryBatch;

        FluentActions
            .Invoking(() =>
                PgsqlPlanCapture.PlanReplay(
                    withSetup,
                    _keyset.ParameterValues,
                    new PgsqlReplayMode.ResourceQuery()
                )
            )
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage(
                "The ResourceQuery replay requires a batch that creates no table; statement 1 is "
                    + "'DROP TABLE IF EXISTS \"page\"'."
            );
    }

    [Test]
    public void It_rejects_resource_query_when_statement_1_sets_the_carrier_from_another_selection()
    {
        // Statement 1 still sets the carrier, but it is not the page_ids selection the replay knows.
        string renamed = _resourceQueryBatch
            .Replace("WITH page_ids AS (", "WITH other_ids AS (", StringComparison.Ordinal)
            .Replace("FROM page_ids p", "FROM other_ids p", StringComparison.Ordinal);
        PgsqlPlanCapture
            .SplitHydrationBatch(renamed)[0]
            .Sql.Should()
            .Contain("set_config('dms.page_keyset', ");

        FluentActions
            .Invoking(() =>
                PgsqlPlanCapture.PlanReplay(
                    renamed,
                    _keyset.ParameterValues,
                    new PgsqlReplayMode.ResourceQuery()
                )
            )
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage("The ResourceQuery replay requires statement 1 to select the page*");
    }

    [Test]
    public void It_rejects_resource_query_when_a_page_ids_statement_1_sets_no_carrier()
    {
        // A selected-page batch behind a stray page_ids statement: the prefix matches, the carrier is
        // never set, and the readers would read a NULL keyset.
        string strayPrefix =
            "WITH page_ids AS (SELECT 1 AS \"DocumentId\") SELECT \"DocumentId\" FROM page_ids;\n";

        FluentActions
            .Invoking(() =>
                PgsqlPlanCapture.PlanReplay(
                    strayPrefix + _selectedPageBatch,
                    new Dictionary<string, object?>(),
                    new PgsqlReplayMode.ResourceQuery()
                )
            )
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage("The ResourceQuery replay requires statement 1 to select the page*");
    }

    [Test]
    public void It_rejects_resource_query_over_a_selecting_statement_no_reader_follows()
    {
        string selectingOnly = PgsqlPlanCapture.SplitHydrationBatch(_resourceQueryBatch)[0].Sql;

        FluentActions
            .Invoking(() =>
                PgsqlPlanCapture.PlanReplay(
                    selectingOnly,
                    _keyset.ParameterValues,
                    new PgsqlReplayMode.ResourceQuery()
                )
            )
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage(
                "The ResourceQuery replay requires a batch that reads @page_document_ids; no statement references it."
            );
    }

    [Test]
    public void It_rejects_selected_page_over_a_batch_that_reads_no_keyset()
    {
        (string sql, IReadOnlyDictionary<string, object?> values) = PgsqlReplaySamples.PartitionBoundary(
            "schoolYear"
        );

        FluentActions
            .Invoking(() => PgsqlPlanCapture.PlanReplay(sql, values, new PgsqlReplayMode.SelectedPage([1L])))
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage(
                "The SelectedPage replay requires a batch that reads @page_document_ids; no statement references it."
            );
    }

    [TestCase(true)]
    [TestCase(false)]
    public void It_rejects_no_keyset_over_a_hydration_batch_by_its_missing_binding(bool resourceQueryBatch)
    {
        string batch = resourceQueryBatch ? _resourceQueryBatch : _selectedPageBatch;
        IReadOnlyDictionary<string, object?> values = resourceQueryBatch
            ? _keyset.ParameterValues
            : new Dictionary<string, object?>();
        int firstReader = PgsqlPlanCapture
            .SplitHydrationBatch(batch)
            .First(statement => PgsqlReplaySamples.ReadsKeyset(statement.Sql))
            .StatementNumber;

        FluentActions
            .Invoking(() => PgsqlPlanCapture.PlanReplay(batch, values, new PgsqlReplayMode.NoKeyset()))
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage(
                $"Hydration batch statement {firstReader} references @page_document_ids, which has no "
                    + "captured value; replaying it would fail or run different SQL."
            );
    }
}

[TestFixture]
public class Given_A_Replay_With_A_Missing_Or_Reserved_Value
{
    private PageKeysetSpec.Query _keyset = null!;
    private string _resourceQueryBatch = null!;
    private string _selectedPageBatch = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _keyset = PgsqlReplaySamples.QueryKeyset();
        _resourceQueryBatch = PgsqlReplaySamples.ResourceQueryBatch(_keyset);
        _selectedPageBatch = PgsqlReplaySamples.SelectedPageBatch();
    }

    [Test]
    public void It_rejects_a_selected_page_mode_without_ids()
    {
        FluentActions
            .Invoking(() => new PgsqlReplayMode.SelectedPage(null!))
            .Should()
            .Throw<ArgumentNullException>()
            .WithParameterName("DocumentIds");
    }

    [TestCase(true, "page_document_ids")]
    [TestCase(true, "Page_Document_Ids")]
    [TestCase(false, "page_document_ids")]
    [TestCase(false, "Page_Document_Ids")]
    public void It_rejects_a_captured_keyset_value_in_a_hydration_mode(
        bool resourceQuery,
        string capturedName
    )
    {
        string batch = resourceQuery ? _resourceQueryBatch : _selectedPageBatch;
        Dictionary<string, object?> values = resourceQuery ? new(_keyset.ParameterValues) : [];
        values[capturedName] = 7L;
        PgsqlReplayMode mode = resourceQuery
            ? new PgsqlReplayMode.ResourceQuery()
            : new PgsqlReplayMode.SelectedPage([1L]);
        int firstReader = PgsqlPlanCapture
            .SplitHydrationBatch(batch)
            .First(statement => PgsqlReplaySamples.ReadsKeyset(statement.Sql))
            .StatementNumber;

        FluentActions
            .Invoking(() => PgsqlPlanCapture.PlanReplay(batch, values, mode))
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage(
                $"The {mode.GetType().Name} replay received a captured value for '{capturedName}', "
                    + $"referenced by statement {firstReader}, *reserve that name for the page keyset array*"
            );
    }

    [Test]
    public void It_rejects_a_resource_query_reference_without_a_captured_value()
    {
        Dictionary<string, object?> values = new(_keyset.ParameterValues);
        values.Remove(PageCandidateParameterNames.Limit);

        FluentActions
            .Invoking(() =>
                PgsqlPlanCapture.PlanReplay(_resourceQueryBatch, values, new PgsqlReplayMode.ResourceQuery())
            )
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage(
                "Hydration batch statement 1 references @limit, which has no captured value and is not the "
                    + "page keyset; replaying it would fail or run different SQL."
            );
    }

    [Test]
    public void It_rejects_a_no_keyset_reference_without_a_captured_value()
    {
        (string sql, IReadOnlyDictionary<string, object?> captured) = PgsqlReplaySamples.PartitionBoundary(
            "schoolYear"
        );
        Dictionary<string, object?> values = new(captured);
        values.Remove("schoolYear");

        FluentActions
            .Invoking(() => PgsqlPlanCapture.PlanReplay(sql, values, new PgsqlReplayMode.NoKeyset()))
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage(
                "Hydration batch statement 1 references @schoolYear, which has no captured value; replaying "
                    + "it would fail or run different SQL."
            );
    }
}

[TestFixture]
public class Given_A_Pgsql_Partition_Boundary_Replay
{
    [TestCase("schoolYear")]
    [TestCase("page_document_ids")]
    public void It_binds_exactly_what_the_pre_mode_replay_bound(string filterParameterName)
    {
        (string sql, IReadOnlyDictionary<string, object?> values) = PgsqlReplaySamples.PartitionBoundary(
            filterParameterName
        );
        values.Should().ContainKey(filterParameterName);

        IReadOnlyList<PgsqlReplayStatement> plan = PgsqlPlanCapture.PlanReplay(
            sql,
            values,
            new PgsqlReplayMode.NoKeyset()
        );

        plan.Select(replay =>
                replay.Parameters.Select(parameter => (parameter.Name, parameter.Value)).ToList()
            )
            .Should()
            .BeEquivalentTo(PgsqlReplaySamples.PreModeBinding(sql, values), options =>
                options.WithStrictOrdering()
            );
        plan.SelectMany(replay => replay.Parameters)
            .Select(parameter => parameter.ConfigureParameter is null)
            .Should()
            .OnlyContain(isUntyped => isUntyped, "no typed keyset is injected");
    }

    [Test]
    public void It_binds_a_field_named_exactly_page_document_ids_once_from_its_captured_value()
    {
        (string sql, IReadOnlyDictionary<string, object?> values) = PgsqlReplaySamples.PartitionBoundary(
            "page_document_ids"
        );

        IReadOnlyList<PgsqlReplayStatement> plan = PgsqlPlanCapture.PlanReplay(
            sql,
            values,
            new PgsqlReplayMode.NoKeyset()
        );

        plan.SelectMany(replay => replay.Parameters)
            .Where(PgsqlReplaySamples.IsKeyset)
            .Should()
            .ContainSingle()
            .Which.Should()
            .Be(new PgsqlReplayParameter("page_document_ids", values["page_document_ids"], null));
    }
}

[TestFixture]
public class Given_Parameter_References_Inside_Literals
{
    [Test]
    public void It_ignores_string_literals_and_quoted_identifiers()
    {
        IReadOnlyList<PgsqlReplayStatement> plan = PgsqlPlanCapture.PlanReplay(
            "SELECT '@page_document_ids' AS \"@x\", '' || '@y' FROM \"t\" WHERE \"t\".\"a\" = @a;",
            new Dictionary<string, object?> { ["a"] = 1L },
            new PgsqlReplayMode.NoKeyset()
        );

        plan.Should().ContainSingle();
        plan[0].Parameters.Should().Equal(new PgsqlReplayParameter("a", 1L, null));
    }
}

[TestFixture]
public class Given_The_Pgsql_Replay_Mode_Sources
{
    [Test]
    public void It_replays_hydration_keyset_captures_as_a_resource_query()
    {
        PgsqlReplayMode
            .ForReplaySource(PerfFinalGateReplaySources.HydrationKeyset)
            .Should()
            .BeOfType<PgsqlReplayMode.ResourceQuery>();
    }

    [Test]
    public void It_replays_relational_command_captures_without_a_keyset()
    {
        PgsqlReplayMode
            .ForReplaySource(PerfFinalGateReplaySources.RelationalCommand)
            .Should()
            .BeOfType<PgsqlReplayMode.NoKeyset>();
    }

    [Test]
    public void It_replays_hydration_keyset_captures_from_a_legacy_page_table_subject_as_legacy()
    {
        PgsqlReplayMode
            .ForReplaySource(PerfFinalGateReplaySources.HydrationKeyset, LegacyContract("page"))
            .Should()
            .BeOfType<PgsqlReplayMode.LegacyTempTableQuery>();
    }

    [Test]
    public void It_replays_relational_command_captures_from_a_legacy_subject_without_a_keyset()
    {
        PgsqlReplayMode
            .ForReplaySource(PerfFinalGateReplaySources.RelationalCommand, LegacyContract("page"))
            .Should()
            .BeOfType<PgsqlReplayMode.NoKeyset>();
    }

    [Test]
    public void It_rejects_a_subject_keyset_temp_table_it_does_not_know()
    {
        FluentActions
            .Invoking(() =>
                PgsqlReplayMode.ForReplaySource(
                    PerfFinalGateReplaySources.HydrationKeyset,
                    LegacyContract("#page")
                )
            )
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage("*keyset is the temp table '#page', which no replay mode replays*");
    }

    [Test]
    public void It_rejects_an_unknown_source()
    {
        FluentActions
            .Invoking(() => PgsqlReplayMode.ForReplaySource("selected-page"))
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage("*'selected-page' establishes no PostgreSQL replay mode*");
    }

    private static KeysetTableContract LegacyContract(string tableName) =>
        new(new SqlRelationRef.TempTable(tableName), new DbColumnName("DocumentId"));
}
