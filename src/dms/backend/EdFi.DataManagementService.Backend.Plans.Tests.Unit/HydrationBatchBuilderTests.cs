// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Text.Json;
using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Core.External.Model;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Npgsql;
using NpgsqlTypes;
using NUnit.Framework;
using static EdFi.DataManagementService.Backend.Plans.Tests.Unit.HydrationBatchBuilderTestHelper;

namespace EdFi.DataManagementService.Backend.Plans.Tests.Unit;

[TestFixture]
public class Given_HydrationBatchBuilder_With_Single_Keyset
{
    private string _pgsqlBatch = null!;
    private string _mssqlBatch = null!;

    [SetUp]
    public void Setup()
    {
        var keyset = new PageKeysetSpec.Single(42L);

        _pgsqlBatch = HydrationBatchBuilder.Build(
            BuildTestReadPlan(SqlDialect.Pgsql),
            keyset,
            SqlDialect.Pgsql
        );
        _mssqlBatch = HydrationBatchBuilder.Build(
            BuildTestReadPlan(SqlDialect.Mssql),
            keyset,
            SqlDialect.Mssql
        );
    }

    [Test]
    public void It_should_emit_no_pgsql_keyset_ddl_or_materialization()
    {
        _pgsqlBatch.Should().NotContain("CREATE");
        _pgsqlBatch.Should().NotContain("DROP");
        _pgsqlBatch.Should().NotContain("INSERT INTO");
        _pgsqlBatch.Should().NotContain("ON COMMIT");
        _pgsqlBatch.Should().NotContain("\"page\"");
    }

    [Test]
    public void It_should_read_the_pgsql_single_document_relation_instead_of_the_page_keyset()
    {
        var singleDocumentRelationSql = PgsqlSingleDocumentRelationSql();

        _pgsqlBatch.Should().NotContain(PgsqlPageKeysetRelationSql);
        _pgsqlBatch.Should().NotContain("page_document_ids");
        _pgsqlBatch.Should().NotContain("set_config");
        _pgsqlBatch
            .Split(singleDocumentRelationSql)
            .Should()
            .HaveCount(4, "metadata, root and child read it");
    }

    [Test]
    public void It_should_emit_mssql_temp_table_creation()
    {
        _mssqlBatch.Should().Contain("CREATE TABLE");
        _mssqlBatch.Should().Contain("[#page]");
        _mssqlBatch.Should().Contain("IF OBJECT_ID('tempdb..");
    }

    [Test]
    public void It_should_emit_single_document_keyset_materialization()
    {
        _pgsqlBatch
            .Should()
            .Contain(
                "(SELECT CAST(@DocumentId AS bigint) AS \"DocumentId\", CAST(NULL AS int) AS \"Ordinal\")"
            );
        _pgsqlBatch.Should().NotContain("VALUES (@DocumentId)");

        _mssqlBatch.Should().Contain("INSERT INTO");
        _mssqlBatch.Should().Contain("VALUES (@DocumentId)");
    }

    [Test]
    public void It_should_emit_single_document_keyset_batch_with_statement_boundaries()
    {
        var singleDocumentRelationSql = PgsqlSingleDocumentRelationSql();
        var rootSql = RootKeysetSql(SqlDialect.Pgsql, singleDocumentRelationSql);
        var childSql = ChildKeysetSql(SqlDialect.Pgsql, singleDocumentRelationSql);

        _pgsqlBatch
            .Should()
            .StartWith(
                """
                SELECT
                    d."DocumentId",
                """
            );
        _pgsqlBatch
            .Should()
            .Contain(
                $"FROM {singleDocumentRelationSql} k\nINNER JOIN \"dms\".\"Document\" d ON d.\"DocumentId\" = k.\"DocumentId\""
            );
        _pgsqlBatch
            .Should()
            .Contain(
                $"ORDER BY COALESCE(k.\"Ordinal\", d.\"DocumentId\"), d.\"DocumentId\"\n;\n\n{rootSql}\n\n"
            );
        _pgsqlBatch.Should().Contain($"{rootSql}\n\n{childSql}\n");

        _mssqlBatch
            .Should()
            .StartWith(
                """
                IF OBJECT_ID('tempdb..[#page]') IS NOT NULL
                    DROP TABLE [#page];
                CREATE TABLE [#page] ([DocumentId] bigint PRIMARY KEY, [Ordinal] int NULL);

                INSERT INTO [#page] ([DocumentId]) VALUES (@DocumentId);

                SELECT
                    d.[DocumentId],
                """
            );
        _mssqlBatch
            .Should()
            .Contain(
                "ORDER BY COALESCE(k.[Ordinal], d.[DocumentId]), d.[DocumentId]\nOPTION (FORCE ORDER, LOOP JOIN);\n\nSELECT root columns FROM root;\n\n"
            );
        _mssqlBatch.Should().Contain("SELECT root columns FROM root;\n\nSELECT child columns FROM child;\n");
    }

    [Test]
    public void It_should_emit_document_metadata_select()
    {
        _pgsqlBatch.Should().Contain("\"DocumentUuid\"");
        _pgsqlBatch.Should().Contain("\"ContentVersion\"");
        _pgsqlBatch.Should().Contain("\"ContentLastModifiedAt\"");
        _pgsqlBatch.Should().Contain("\"dms\".\"Document\"");
    }

    [Test]
    public void It_should_emit_document_metadata_columns_in_fixed_reader_ordinal_order()
    {
        AssertAppearsInOrder(
            _pgsqlBatch,
            "d.\"DocumentId\"",
            "d.\"DocumentUuid\"",
            "d.\"ContentVersion\"",
            "r.\"ContentLastModifiedAt\"",
            "d.\"ResourceKeyId\""
        );
        AssertAppearsInOrder(
            _mssqlBatch,
            "d.[DocumentId]",
            "d.[DocumentUuid]",
            "d.[ContentVersion]",
            "r.[ContentLastModifiedAt]",
            "d.[ResourceKeyId]"
        );
    }

    [Test]
    public void It_should_emit_deterministic_order_by_on_document_metadata()
    {
        _pgsqlBatch.Should().Contain("ORDER BY COALESCE(k.\"Ordinal\", d.\"DocumentId\"), d.\"DocumentId\"");
        _mssqlBatch.Should().Contain("ORDER BY COALESCE(k.[Ordinal], d.[DocumentId]), d.[DocumentId]");
    }

    [Test]
    public void It_should_emit_table_hydration_selects()
    {
        _pgsqlBatch.Should().Contain("SELECT root columns FROM root");
        _pgsqlBatch.Should().Contain("SELECT child columns FROM child");
    }

    [Test]
    public void It_should_not_emit_total_count()
    {
        _pgsqlBatch.Should().NotContain("TotalCount");
    }

    [Test]
    public void It_should_emit_result_sets_in_correct_order()
    {
        // The document metadata select must come before the table hydration selects
        var docMetadataIndex = _pgsqlBatch.IndexOf("\"dms\".\"Document\"", StringComparison.Ordinal);
        var rootSelectIndex = _pgsqlBatch.IndexOf("SELECT root columns FROM root", StringComparison.Ordinal);
        var childSelectIndex = _pgsqlBatch.IndexOf(
            "SELECT child columns FROM child",
            StringComparison.Ordinal
        );

        docMetadataIndex.Should().BePositive();
        rootSelectIndex.Should().BeGreaterThan(docMetadataIndex);
        childSelectIndex.Should().BeGreaterThan(rootSelectIndex);
    }
}

[TestFixture]
public class Given_HydrationBatchBuilder_With_Pgsql_Selected_Page_Keyset
{
    private readonly long[] _documentIds = [300L, 100L, 200L];
    private string _batch = null!;

    [SetUp]
    public void Setup()
    {
        _batch = HydrationBatchBuilder.Build(
            BuildTestReadPlan(SqlDialect.Pgsql),
            new PageKeysetSpec.SelectedPage(_documentIds),
            SqlDialect.Pgsql
        );
    }

    [Test]
    public void It_should_read_the_selected_page_from_the_bound_array_without_materializing_it()
    {
        _batch.Should().NotContain("CREATE");
        _batch.Should().NotContain("INSERT INTO");
        _batch.Should().NotContain("set_config");
        _batch.Should().NotContain("@selectedDocumentId_");
        _batch.Should().NotContain("@selectedOrdinal_");
        _batch
            .Should()
            .StartWith(
                $"""
                SELECT
                    d."DocumentId",
                    d."DocumentUuid",
                    d."ContentVersion",
                    r."ContentLastModifiedAt",
                    d."ResourceKeyId"
                FROM {PgsqlPageKeysetRelationSql} k
                INNER JOIN "dms"."Document" d ON d."DocumentId" = k."DocumentId"
                INNER JOIN "edfi"."School" r ON r."DocumentId" = d."DocumentId"
                """
            );
        _batch.Should().Contain("ORDER BY COALESCE(k.\"Ordinal\", d.\"DocumentId\"), d.\"DocumentId\"\n;");
    }

    [Test]
    public void It_should_bind_the_selected_page_as_one_typed_bigint_array_in_caller_order()
    {
        using var command = new NpgsqlCommand();

        HydrationBatchBuilder.AddParameters(command, new PageKeysetSpec.SelectedPage(_documentIds));

        command.Parameters.Should().ContainSingle();
        var parameter = command.Parameters["@page_document_ids"];
        parameter.NpgsqlDbType.Should().Be(PgsqlBigintArrayDbType);
        parameter
            .Value.Should()
            .BeEquivalentTo(new[] { 300L, 100L, 200L }, options => options.WithStrictOrdering());
    }
}

[TestFixture]
public class Given_HydrationBatchBuilder_With_Mssql_Selected_Page_Keyset
{
    private const int ValidPageSizeAboveScalarParameterLimit =
        MssqlCommandLimits.MaxUserParametersPerCommand + 1;

    private long[] _documentIds = null!;
    private string _batch = null!;

    [SetUp]
    public void Setup()
    {
        _documentIds =
        [
            .. Enumerable
                .Range(0, ValidPageSizeAboveScalarParameterLimit)
                .Select(static index => 10_000L + index),
        ];
        _batch = HydrationBatchBuilder.Build(
            BuildTestReadPlan(SqlDialect.Mssql),
            new PageKeysetSpec.SelectedPage(_documentIds),
            SqlDialect.Mssql
        );
    }

    [Test]
    public void It_should_materialize_the_selected_page_from_one_json_candidate_set_parameter()
    {
        _batch
            .Should()
            .Contain("CREATE TABLE [#page] ([DocumentId] bigint PRIMARY KEY, [Ordinal] int NULL);");
        _batch.Should().Contain("INSERT INTO [#page] ([DocumentId], [Ordinal])");
        _batch.Should().Contain("FROM OPENJSON(@selectedDocumentIdsJson)");
        _batch.Should().Contain("[DocumentId] bigint '$.DocumentId'");
        _batch.Should().Contain("[Ordinal] int '$.Ordinal'");
        _batch
            .Should()
            .Contain(
                "ORDER BY COALESCE(k.[Ordinal], d.[DocumentId]), d.[DocumentId]\nOPTION (FORCE ORDER, LOOP JOIN);"
            );
        _batch.Should().NotContain("@selectedDocumentId_");
    }

    [Test]
    public void It_should_bind_the_selected_page_as_one_nvarchar_max_json_parameter()
    {
        using var command = new SqlCommand();

        HydrationBatchBuilder.AddParameters(command, new PageKeysetSpec.SelectedPage(_documentIds));

        command.Parameters.Count.Should().Be(1);
        command.Parameters.Contains("@selectedDocumentIdsJson").Should().BeTrue();
        var parameter = command.Parameters["@selectedDocumentIdsJson"];
        parameter.SqlDbType.Should().Be(SqlDbType.NVarChar);
        parameter.Size.Should().Be(-1);

        using var jsonDocument = JsonDocument.Parse((string)parameter.Value);
        jsonDocument.RootElement.GetArrayLength().Should().Be(ValidPageSizeAboveScalarParameterLimit);
        jsonDocument.RootElement[0].GetProperty("DocumentId").GetInt64().Should().Be(10_000L);
        jsonDocument.RootElement[0].GetProperty("Ordinal").GetInt32().Should().Be(0);
        jsonDocument
            .RootElement[ValidPageSizeAboveScalarParameterLimit - 1]
            .GetProperty("DocumentId")
            .GetInt64()
            .Should()
            .Be(10_000L + ValidPageSizeAboveScalarParameterLimit - 1);
        jsonDocument
            .RootElement[ValidPageSizeAboveScalarParameterLimit - 1]
            .GetProperty("Ordinal")
            .GetInt32()
            .Should()
            .Be(ValidPageSizeAboveScalarParameterLimit - 1);
    }
}

[TestFixture]
public class Given_HydrationBatchBuilder_With_Pgsql_Single_Document_Fast_Path
{
    private const string RootDescriptorKeysetSql = "SELECT descriptor keyset rows FROM root_descriptor;";
    private const string RootDescriptorSingleDocumentSql =
        "SELECT descriptor single-document rows FROM root_descriptor;";
    private const string ChildDescriptorKeysetSql = "SELECT descriptor keyset rows FROM child_descriptor;";
    private const string ChildDescriptorSingleDocumentSql =
        "SELECT descriptor single-document rows FROM child_descriptor;";
    private static readonly string LookupKeysetSql =
        $"SELECT lookup keyset rows FROM document_reference_lookup l INNER JOIN {PgsqlPageKeysetRelationSql} k ON l.\"School_DocumentId\" = k.\"DocumentId\";";
    private const string LookupSingleDocumentSql =
        "SELECT lookup single-document rows FROM document_reference_lookup;";

    private string _batch = null!;

    [SetUp]
    public void Setup()
    {
        _batch = HydrationBatchBuilder.Build(
            BuildTestReadPlan(
                SqlDialect.Pgsql,
                BuildDescriptorPlans(),
                BuildLookupPlan(),
                includeSingleDocumentSql: true
            ),
            new PageKeysetSpec.Single(42L),
            SqlDialect.Pgsql,
            new HydrationExecutionOptions(
                IncludeDescriptorProjection: true,
                IncludeDocumentReferenceLookup: true,
                UseSingleDocumentFastPath: true
            )
        );
    }

    [Test]
    public void It_should_start_with_direct_document_metadata_select()
    {
        _batch
            .Should()
            .StartWith(
                """
                SELECT
                    d."DocumentId",
                    d."DocumentUuid",
                    d."ContentVersion",
                    r."ContentLastModifiedAt",
                    d."ResourceKeyId"
                FROM "dms"."Document" d
                INNER JOIN "edfi"."School" r ON r."DocumentId" = d."DocumentId"
                WHERE d."DocumentId" = @DocumentId
                ORDER BY d."DocumentId";
                """
            );
    }

    [Test]
    public void It_should_emit_single_document_result_sets_in_reader_order()
    {
        AssertAppearsInOrder(
            _batch,
            "FROM \"dms\".\"Document\" d",
            HydrationBatchBuilderTestHelper.RootSingleDocumentSql,
            HydrationBatchBuilderTestHelper.ChildSingleDocumentSql,
            RootDescriptorSingleDocumentSql,
            ChildDescriptorSingleDocumentSql,
            LookupSingleDocumentSql
        );

        _batch.Should().NotContain("SELECT root columns FROM root");
        _batch.Should().NotContain("SELECT child columns FROM child");
        _batch.Should().NotContain("page_document_ids");
        _batch.Should().NotContain(RootDescriptorKeysetSql);
        _batch.Should().NotContain(ChildDescriptorKeysetSql);
        _batch.Should().NotContain(LookupKeysetSql);
    }

    [Test]
    public void It_should_honor_descriptor_and_lookup_execution_options()
    {
        var batch = HydrationBatchBuilder.Build(
            BuildTestReadPlan(
                SqlDialect.Pgsql,
                BuildDescriptorPlans(),
                BuildLookupPlan(),
                includeSingleDocumentSql: true
            ),
            new PageKeysetSpec.Single(42L),
            SqlDialect.Pgsql,
            new HydrationExecutionOptions(
                IncludeDescriptorProjection: false,
                IncludeDocumentReferenceLookup: false,
                UseSingleDocumentFastPath: true
            )
        );

        batch.Should().Contain(HydrationBatchBuilderTestHelper.RootSingleDocumentSql);
        batch.Should().Contain(HydrationBatchBuilderTestHelper.ChildSingleDocumentSql);
        batch.Should().NotContain(RootDescriptorSingleDocumentSql);
        batch.Should().NotContain(ChildDescriptorSingleDocumentSql);
        batch.Should().NotContain(LookupSingleDocumentSql);
    }

    [Test]
    public void It_should_reuse_cached_single_document_batch_for_the_same_plan_and_options()
    {
        var readPlan = BuildTestReadPlan(
            SqlDialect.Pgsql,
            BuildDescriptorPlans(),
            BuildLookupPlan(),
            includeSingleDocumentSql: true
        );
        var keyset = new PageKeysetSpec.Single(42L);
        var options = new HydrationExecutionOptions(
            IncludeDescriptorProjection: true,
            IncludeDocumentReferenceLookup: true,
            UseSingleDocumentFastPath: true
        );

        var firstBatch = HydrationBatchBuilder.Build(readPlan, keyset, SqlDialect.Pgsql, options);
        var secondBatch = HydrationBatchBuilder.Build(readPlan, keyset, SqlDialect.Pgsql, options);

        ReferenceEquals(firstBatch, secondBatch).Should().BeTrue();
    }

    [Test]
    public void It_should_cache_distinct_single_document_batches_for_distinct_execution_options()
    {
        var readPlan = BuildTestReadPlan(
            SqlDialect.Pgsql,
            BuildDescriptorPlans(),
            BuildLookupPlan(),
            includeSingleDocumentSql: true
        );
        var keyset = new PageKeysetSpec.Single(42L);

        var fullBatch = HydrationBatchBuilder.Build(
            readPlan,
            keyset,
            SqlDialect.Pgsql,
            new HydrationExecutionOptions(
                IncludeDescriptorProjection: true,
                IncludeDocumentReferenceLookup: true,
                UseSingleDocumentFastPath: true
            )
        );
        var storageOnlyBatch = HydrationBatchBuilder.Build(
            readPlan,
            keyset,
            SqlDialect.Pgsql,
            new HydrationExecutionOptions(
                IncludeDescriptorProjection: false,
                IncludeDocumentReferenceLookup: false,
                UseSingleDocumentFastPath: true
            )
        );
        var repeatedStorageOnlyBatch = HydrationBatchBuilder.Build(
            readPlan,
            keyset,
            SqlDialect.Pgsql,
            new HydrationExecutionOptions(
                IncludeDescriptorProjection: false,
                IncludeDocumentReferenceLookup: false,
                UseSingleDocumentFastPath: true
            )
        );

        fullBatch.Should().Contain(RootDescriptorSingleDocumentSql);
        fullBatch.Should().Contain(LookupSingleDocumentSql);
        storageOnlyBatch.Should().NotContain(RootDescriptorSingleDocumentSql);
        storageOnlyBatch.Should().NotContain(LookupSingleDocumentSql);
        ReferenceEquals(fullBatch, storageOnlyBatch).Should().BeFalse();
        ReferenceEquals(storageOnlyBatch, repeatedStorageOnlyBatch).Should().BeTrue();
    }

    [Test]
    public void It_should_keep_the_keyset_path_when_the_feature_flag_is_disabled()
    {
        var batch = HydrationBatchBuilder.Build(
            BuildTestReadPlan(
                SqlDialect.Pgsql,
                BuildDescriptorPlans(),
                BuildLookupPlan(),
                includeSingleDocumentSql: true
            ),
            new PageKeysetSpec.Single(42L),
            SqlDialect.Pgsql,
            new HydrationExecutionOptions(
                IncludeDescriptorProjection: true,
                IncludeDocumentReferenceLookup: true,
                UseSingleDocumentFastPath: false
            )
        );

        var singleDocumentRelationSql = PgsqlSingleDocumentRelationSql();

        batch.Should().NotContain("DROP TABLE");
        batch.Should().NotContain("INSERT INTO");
        batch.Should().NotContain(PgsqlPageKeysetRelationSql);
        batch.Should().Contain(RootKeysetSql(SqlDialect.Pgsql, singleDocumentRelationSql));
        batch.Should().Contain(ChildKeysetSql(SqlDialect.Pgsql, singleDocumentRelationSql));
        batch.Should().Contain(RootDescriptorKeysetSql);
        batch
            .Should()
            .Contain(LookupKeysetSql.Replace(PgsqlPageKeysetRelationSql, singleDocumentRelationSql));
        batch.Should().NotContain(HydrationBatchBuilderTestHelper.RootSingleDocumentSql);
        batch.Should().NotContain(RootDescriptorSingleDocumentSql);
        batch.Should().NotContain(LookupSingleDocumentSql);
    }

    [Test]
    public void It_should_match_the_existing_single_document_keyset_batch_when_the_feature_flag_is_disabled()
    {
        var keyset = new PageKeysetSpec.Single(42L);
        var expectedKeysetBatch = HydrationBatchBuilder.Build(
            BuildTestReadPlan(SqlDialect.Pgsql, BuildDescriptorPlans(), BuildLookupPlan()),
            keyset,
            SqlDialect.Pgsql,
            new HydrationExecutionOptions(
                IncludeDescriptorProjection: true,
                IncludeDocumentReferenceLookup: true
            )
        );

        var disabledFastPathBatch = HydrationBatchBuilder.Build(
            BuildTestReadPlan(
                SqlDialect.Pgsql,
                BuildDescriptorPlans(),
                BuildLookupPlan(),
                includeSingleDocumentSql: true
            ),
            keyset,
            SqlDialect.Pgsql,
            new HydrationExecutionOptions(
                IncludeDescriptorProjection: true,
                IncludeDocumentReferenceLookup: true,
                UseSingleDocumentFastPath: false
            )
        );

        disabledFastPathBatch.Should().Be(expectedKeysetBatch);
    }

    [Test]
    public void It_should_keep_the_keyset_path_for_query_keysets_even_when_the_feature_flag_is_enabled()
    {
        var queryPlan = new PageDocumentIdSqlPlan(
            PageDocumentIdSql: "SELECT r.\"DocumentId\" FROM \"edfi\".\"School\" r ORDER BY r.\"DocumentId\" LIMIT @limit OFFSET @offset",
            TotalCountSql: null,
            PageParametersInOrder:
            [
                new QuerySqlParameter(QuerySqlParameterRole.Offset, "offset"),
                new QuerySqlParameter(QuerySqlParameterRole.Limit, "limit"),
            ],
            TotalCountParametersInOrder: null
        );
        var keyset = new PageKeysetSpec.Query(
            queryPlan,
            new Dictionary<string, object?> { ["offset"] = 0L, ["limit"] = 25L },
            PageOrderingMode.DocumentId
        );

        var batch = HydrationBatchBuilder.Build(
            BuildTestReadPlan(SqlDialect.Pgsql, includeSingleDocumentSql: true),
            keyset,
            SqlDialect.Pgsql,
            new HydrationExecutionOptions(UseSingleDocumentFastPath: true)
        );

        batch.Should().NotContain("DROP TABLE");
        batch.Should().StartWith("WITH page_ids AS (");
        batch.Should().Contain("set_config('dms.page_keyset'");
        batch.Should().Contain(RootKeysetSql(SqlDialect.Pgsql));
        batch.Should().NotContain(HydrationBatchBuilderTestHelper.RootSingleDocumentSql);
    }

    [Test]
    public void It_should_match_the_existing_query_keyset_batch_when_the_feature_flag_is_enabled()
    {
        var queryPlan = new PageDocumentIdSqlPlan(
            PageDocumentIdSql: "SELECT r.\"DocumentId\" FROM \"edfi\".\"School\" r ORDER BY r.\"DocumentId\" LIMIT @limit OFFSET @offset",
            TotalCountSql: null,
            PageParametersInOrder:
            [
                new QuerySqlParameter(QuerySqlParameterRole.Offset, "offset"),
                new QuerySqlParameter(QuerySqlParameterRole.Limit, "limit"),
            ],
            TotalCountParametersInOrder: null
        );
        var keyset = new PageKeysetSpec.Query(
            queryPlan,
            new Dictionary<string, object?> { ["offset"] = 0L, ["limit"] = 25L },
            PageOrderingMode.DocumentId
        );
        var readPlan = BuildTestReadPlan(SqlDialect.Pgsql, includeSingleDocumentSql: true);

        var expectedKeysetBatch = HydrationBatchBuilder.Build(
            readPlan,
            keyset,
            SqlDialect.Pgsql,
            new HydrationExecutionOptions(UseSingleDocumentFastPath: false)
        );
        var fastPathFlaggedBatch = HydrationBatchBuilder.Build(
            readPlan,
            keyset,
            SqlDialect.Pgsql,
            new HydrationExecutionOptions(UseSingleDocumentFastPath: true)
        );

        fastPathFlaggedBatch.Should().Be(expectedKeysetBatch);
    }

    private static DescriptorProjectionPlan[] BuildDescriptorPlans() =>
        [
            new DescriptorProjectionPlan(
                SelectByKeysetSql: RootDescriptorKeysetSql,
                ResultShape: new DescriptorProjectionResultShape(DescriptorIdOrdinal: 0, UriOrdinal: 1),
                SourcesInOrder: [],
                SelectBySingleDocumentSql: RootDescriptorSingleDocumentSql
            ),
            new DescriptorProjectionPlan(
                SelectByKeysetSql: ChildDescriptorKeysetSql,
                ResultShape: new DescriptorProjectionResultShape(DescriptorIdOrdinal: 0, UriOrdinal: 1),
                SourcesInOrder: [],
                SelectBySingleDocumentSql: ChildDescriptorSingleDocumentSql
            ),
        ];

    private static DocumentReferenceLookupPlan BuildLookupPlan() =>
        new(
            SelectByKeysetSql: LookupKeysetSql,
            ResultShape: new DocumentReferenceLookupResultShape(
                DocumentIdOrdinal: 0,
                DocumentUuidOrdinal: 1,
                ResourceKeyIdOrdinal: 2
            ),
            SourcesInOrder:
            [
                new DocumentReferenceLookupSource(
                    Table: new DbTableName(new DbSchemaName("edfi"), "School"),
                    FkColumn: new DbColumnName("School_DocumentId")
                ),
            ],
            SelectBySingleDocumentSql: LookupSingleDocumentSql
        );
}

[TestFixture]
public class Given_HydrationBatchBuilder_With_Mssql_Single_Document_Fast_Path
{
    /// <summary>
    /// Stands in for the composite carrier's captured-target-present predicate. The read path never
    /// supplies one; only the guarded write-path builder does.
    /// </summary>
    private const string GuardPredicateSql = "@dms_composite_target_documentid IS NOT NULL";

    [Test]
    public void It_should_emit_the_sql_server_keyset_batch_when_the_feature_flag_is_disabled()
    {
        var batch = HydrationBatchBuilder.Build(
            BuildTestReadPlan(SqlDialect.Mssql, includeSingleDocumentSql: true),
            new PageKeysetSpec.Single(42L),
            SqlDialect.Mssql,
            new HydrationExecutionOptions(UseSingleDocumentFastPath: false)
        );

        batch.Should().Contain("CREATE TABLE [#page]");
        batch.Should().Contain("INSERT INTO [#page] ([DocumentId]) VALUES (@DocumentId);");
        batch.Should().Contain("SELECT root columns FROM root;");
        batch.Should().NotContain(HydrationBatchBuilderTestHelper.RootSingleDocumentSql);
    }

    [Test]
    public void It_should_not_emit_sql_server_page_temp_table_work_when_the_single_document_fast_path_is_enabled()
    {
        var batch = HydrationBatchBuilder.Build(
            BuildTestReadPlan(SqlDialect.Mssql, includeSingleDocumentSql: true),
            new PageKeysetSpec.Single(42L),
            SqlDialect.Mssql,
            new HydrationExecutionOptions(UseSingleDocumentFastPath: true)
        );

        batch.Should().NotContain("CREATE TABLE [#page]");
        batch.Should().NotContain("DROP TABLE [#page]");
        batch.Should().NotContain("INSERT INTO [#page]");
        batch
            .Should()
            .Contain(
                """
                SELECT
                    d.[DocumentId],
                    d.[DocumentUuid],
                    d.[ContentVersion],
                    r.[ContentLastModifiedAt],
                    d.[ResourceKeyId]
                FROM [dms].[Document] d
                INNER JOIN [edfi].[School] r ON r.[DocumentId] = d.[DocumentId]
                WHERE d.[DocumentId] = @DocumentId
                ORDER BY d.[DocumentId];
                """
            );
    }

    [Test]
    public void It_should_emit_the_sql_server_single_document_fast_path_when_the_feature_flag_is_enabled()
    {
        var readPlan = BuildTestReadPlan(SqlDialect.Mssql, includeSingleDocumentSql: true);
        var keyset = new PageKeysetSpec.Single(42L);

        var keysetBatch = HydrationBatchBuilder.Build(
            readPlan,
            keyset,
            SqlDialect.Mssql,
            new HydrationExecutionOptions(UseSingleDocumentFastPath: false)
        );
        var fastPathBatch = HydrationBatchBuilder.Build(
            readPlan,
            keyset,
            SqlDialect.Mssql,
            new HydrationExecutionOptions(UseSingleDocumentFastPath: true)
        );

        fastPathBatch.Should().NotBe(keysetBatch);
        fastPathBatch.Should().NotContain("CREATE TABLE [#page]");
        fastPathBatch.Should().Contain(HydrationBatchBuilderTestHelper.RootSingleDocumentSql);
        fastPathBatch.Should().Contain(HydrationBatchBuilderTestHelper.ChildSingleDocumentSql);
    }

    /// <summary>
    /// Negative control for the guarded write-path builder: with the flag off it still materializes
    /// <c>[#page]</c> behind the caller's guard predicate. Without this the enabled case below could
    /// pass against a builder that never emitted the preamble in the first place.
    /// </summary>
    [Test]
    public void It_should_emit_the_sql_server_guarded_keyset_batch_when_the_feature_flag_is_disabled()
    {
        var batch = HydrationBatchBuilder.BuildGuardedSingleDocumentBatch(
            BuildTestReadPlan(SqlDialect.Mssql, includeSingleDocumentSql: true),
            SqlDialect.Mssql,
            new HydrationExecutionOptions(UseSingleDocumentFastPath: false),
            GuardPredicateSql
        );

        batch.Should().Contain("CREATE TABLE [#page]");
        batch.Should().Contain("INSERT INTO [#page]");
        batch.Should().Contain(GuardPredicateSql);
    }

    /// <summary>
    /// A composite write hydrates current state through the guarded builder, so the preamble has to be
    /// gone on that path and not only on the read path covered above.
    /// </summary>
    [Test]
    public void It_should_not_emit_sql_server_page_temp_table_work_on_the_guarded_write_path_when_the_fast_path_is_enabled()
    {
        var batch = HydrationBatchBuilder.BuildGuardedSingleDocumentBatch(
            BuildTestReadPlan(SqlDialect.Mssql, includeSingleDocumentSql: true),
            SqlDialect.Mssql,
            new HydrationExecutionOptions(UseSingleDocumentFastPath: true),
            GuardPredicateSql
        );

        batch.Should().NotContain("CREATE TABLE [#page]");
        batch.Should().NotContain("DROP TABLE [#page]");
        batch.Should().NotContain("INSERT INTO [#page]");
        batch.Should().Contain(HydrationBatchBuilderTestHelper.RootSingleDocumentSql);
    }

    /// <summary>
    /// The fast path is pure selects, so an absent captured id yields zero-row result sets on its own
    /// and the caller's guard predicate is dropped rather than carried into the batch.
    /// </summary>
    [Test]
    public void It_should_drop_the_guard_predicate_on_the_sql_server_fast_path()
    {
        var batch = HydrationBatchBuilder.BuildGuardedSingleDocumentBatch(
            BuildTestReadPlan(SqlDialect.Mssql, includeSingleDocumentSql: true),
            SqlDialect.Mssql,
            new HydrationExecutionOptions(UseSingleDocumentFastPath: true),
            GuardPredicateSql
        );

        batch.Should().NotContain(GuardPredicateSql);
    }
}

[TestFixture]
public class Given_HydrationBatchBuilder_With_Pgsql_Single_Document_Fast_Path_Missing_Sql
{
    [Test]
    public void It_should_throw_when_a_table_plan_is_missing_single_document_sql()
    {
        var act = () =>
            HydrationBatchBuilder.Build(
                BuildTestReadPlan(SqlDialect.Pgsql),
                new PageKeysetSpec.Single(42L),
                SqlDialect.Pgsql,
                new HydrationExecutionOptions(UseSingleDocumentFastPath: true)
            );

        var exception = act.Should().Throw<InvalidOperationException>().Which;
        exception
            .Message.Should()
            .Be(
                "PostgreSQL single-document hydration requires table read plan at index '0' for table 'edfi.School' to provide SelectBySingleDocumentSql."
            );
    }

    [Test]
    public void It_should_throw_when_a_table_plan_has_empty_single_document_sql()
    {
        var act = () =>
            HydrationBatchBuilder.Build(
                BuildTestReadPlan(
                    SqlDialect.Pgsql,
                    rootSelectBySingleDocumentSql: "   ",
                    childSelectBySingleDocumentSql: HydrationBatchBuilderTestHelper.ChildSingleDocumentSql
                ),
                new PageKeysetSpec.Single(42L),
                SqlDialect.Pgsql,
                new HydrationExecutionOptions(UseSingleDocumentFastPath: true)
            );

        var exception = act.Should().Throw<InvalidOperationException>().Which;
        exception.Message.Should().Contain("table read plan at index '0'");
        exception.Message.Should().Contain("SelectBySingleDocumentSql");
    }

    [Test]
    public void It_should_throw_when_an_enabled_descriptor_plan_is_missing_single_document_sql()
    {
        var descriptorPlan = new DescriptorProjectionPlan(
            SelectByKeysetSql: "SELECT descriptor keyset rows FROM root_descriptor;",
            ResultShape: new DescriptorProjectionResultShape(DescriptorIdOrdinal: 0, UriOrdinal: 1),
            SourcesInOrder: []
        );

        var act = () =>
            HydrationBatchBuilder.Build(
                BuildTestReadPlan(
                    SqlDialect.Pgsql,
                    descriptorProjectionPlans: [descriptorPlan],
                    includeSingleDocumentSql: true
                ),
                new PageKeysetSpec.Single(42L),
                SqlDialect.Pgsql,
                new HydrationExecutionOptions(
                    IncludeDescriptorProjection: true,
                    UseSingleDocumentFastPath: true
                )
            );

        var exception = act.Should().Throw<InvalidOperationException>().Which;
        exception
            .Message.Should()
            .Be(
                "PostgreSQL single-document hydration requires descriptor projection plan at index '0' to provide SelectBySingleDocumentSql."
            );
    }

    [Test]
    public void It_should_not_require_descriptor_single_document_sql_when_descriptor_projection_is_disabled()
    {
        var descriptorPlan = new DescriptorProjectionPlan(
            SelectByKeysetSql: "SELECT descriptor keyset rows FROM root_descriptor;",
            ResultShape: new DescriptorProjectionResultShape(DescriptorIdOrdinal: 0, UriOrdinal: 1),
            SourcesInOrder: []
        );

        var act = () =>
            HydrationBatchBuilder.Build(
                BuildTestReadPlan(
                    SqlDialect.Pgsql,
                    descriptorProjectionPlans: [descriptorPlan],
                    includeSingleDocumentSql: true
                ),
                new PageKeysetSpec.Single(42L),
                SqlDialect.Pgsql,
                new HydrationExecutionOptions(
                    IncludeDescriptorProjection: false,
                    UseSingleDocumentFastPath: true
                )
            );

        act.Should().NotThrow();
    }

    [Test]
    public void It_should_throw_when_an_enabled_lookup_plan_is_missing_single_document_sql()
    {
        var lookupPlan = new DocumentReferenceLookupPlan(
            SelectByKeysetSql: "SELECT lookup keyset rows FROM lookup;",
            ResultShape: new DocumentReferenceLookupResultShape(0, 1, 2),
            SourcesInOrder:
            [
                new DocumentReferenceLookupSource(
                    Table: new DbTableName(new DbSchemaName("edfi"), "School"),
                    FkColumn: new DbColumnName("School_DocumentId")
                ),
            ]
        );

        var act = () =>
            HydrationBatchBuilder.Build(
                BuildTestReadPlan(
                    SqlDialect.Pgsql,
                    documentReferenceLookup: lookupPlan,
                    includeSingleDocumentSql: true
                ),
                new PageKeysetSpec.Single(42L),
                SqlDialect.Pgsql,
                new HydrationExecutionOptions(
                    IncludeDescriptorProjection: false,
                    IncludeDocumentReferenceLookup: true,
                    UseSingleDocumentFastPath: true
                )
            );

        var exception = act.Should().Throw<InvalidOperationException>().Which;
        exception
            .Message.Should()
            .Be(
                "PostgreSQL single-document hydration requires document-reference lookup plan to provide SelectBySingleDocumentSql."
            );
    }

    [Test]
    public void It_should_not_require_lookup_single_document_sql_when_lookup_is_disabled()
    {
        var lookupPlan = new DocumentReferenceLookupPlan(
            SelectByKeysetSql: "SELECT lookup keyset rows FROM lookup;",
            ResultShape: new DocumentReferenceLookupResultShape(0, 1, 2),
            SourcesInOrder:
            [
                new DocumentReferenceLookupSource(
                    Table: new DbTableName(new DbSchemaName("edfi"), "School"),
                    FkColumn: new DbColumnName("School_DocumentId")
                ),
            ]
        );

        var act = () =>
            HydrationBatchBuilder.Build(
                BuildTestReadPlan(
                    SqlDialect.Pgsql,
                    documentReferenceLookup: lookupPlan,
                    includeSingleDocumentSql: true
                ),
                new PageKeysetSpec.Single(42L),
                SqlDialect.Pgsql,
                new HydrationExecutionOptions(
                    IncludeDescriptorProjection: false,
                    IncludeDocumentReferenceLookup: false,
                    UseSingleDocumentFastPath: true
                )
            );

        act.Should().NotThrow();
    }
}

/// <summary>
/// The guard is dialect-parameterized on <c>DisplayName</c>, and its SQL Server wording became
/// reachable only once SQL Server started supporting single-document hydration.
/// </summary>
[TestFixture]
public class Given_HydrationBatchBuilder_With_Mssql_Single_Document_Fast_Path_Missing_Sql
{
    [Test]
    public void It_should_throw_when_a_table_plan_is_missing_single_document_sql()
    {
        var act = () =>
            HydrationBatchBuilder.Build(
                BuildTestReadPlan(SqlDialect.Mssql),
                new PageKeysetSpec.Single(42L),
                SqlDialect.Mssql,
                new HydrationExecutionOptions(UseSingleDocumentFastPath: true)
            );

        var exception = act.Should().Throw<InvalidOperationException>().Which;
        exception
            .Message.Should()
            .Be(
                "SQL Server single-document hydration requires table read plan at index '0' for table 'edfi.School' to provide SelectBySingleDocumentSql."
            );
    }
}

[TestFixture]
public class Given_HydrationBatchBuilder_With_Query_Keyset
{
    private string _pgsqlBatch = null!;

    [SetUp]
    public void Setup()
    {
        var plan = BuildTestReadPlan(SqlDialect.Pgsql);
        var queryPlan = new PageDocumentIdSqlPlan(
            PageDocumentIdSql: "SELECT r.\"DocumentId\" FROM \"edfi\".\"School\" r ORDER BY r.\"DocumentId\" LIMIT @limit OFFSET @offset",
            TotalCountSql: "SELECT COUNT(*) AS TotalCount FROM \"edfi\".\"School\" r",
            PageParametersInOrder:
            [
                new QuerySqlParameter(QuerySqlParameterRole.Offset, "offset"),
                new QuerySqlParameter(QuerySqlParameterRole.Limit, "limit"),
            ],
            TotalCountParametersInOrder: []
        );
        var keyset = new PageKeysetSpec.Query(
            queryPlan,
            new Dictionary<string, object?> { ["offset"] = 0L, ["limit"] = 25L },
            PageOrderingMode.DocumentId
        );

        _pgsqlBatch = HydrationBatchBuilder.Build(plan, keyset, SqlDialect.Pgsql);
    }

    [Test]
    public void It_should_emit_a_cte_based_selecting_statement_that_sets_the_carrier()
    {
        _pgsqlBatch.Should().Contain("WITH page_ids AS (");
        _pgsqlBatch.Should().Contain("set_config('dms.page_keyset'");
        _pgsqlBatch.Should().Contain("FROM page_ids p) c");
        _pgsqlBatch.Should().NotContain("INSERT INTO");
    }

    [Test]
    public void It_should_emit_total_count_sql()
    {
        _pgsqlBatch.Should().Contain("SELECT COUNT(*) AS TotalCount");
    }

    [Test]
    public void It_should_emit_total_count_before_document_metadata()
    {
        var totalCountIndex = _pgsqlBatch.IndexOf("SELECT COUNT(*)", StringComparison.Ordinal);
        var docMetadataIndex = _pgsqlBatch.IndexOf("\"dms\".\"Document\"", StringComparison.Ordinal);

        totalCountIndex.Should().BePositive();
        docMetadataIndex.Should().BeGreaterThan(totalCountIndex);
    }

    [Test]
    public void It_should_emit_query_keyset_batch_with_terminated_statement_boundaries()
    {
        _pgsqlBatch
            .Should()
            .StartWith(
                """
                WITH page_ids AS (
                SELECT r."DocumentId" FROM "edfi"."School" r ORDER BY r."DocumentId" LIMIT @limit OFFSET @offset
                )
                SELECT u."DocumentId"
                FROM (SELECT set_config('dms.page_keyset', COALESCE(string_agg(CAST(p."DocumentId" AS text), ',' ORDER BY p."DocumentId"), ''), true) AS keyset FROM page_ids p) c
                CROSS JOIN LATERAL unnest(CAST(string_to_array(c.keyset, ',') AS bigint[])) AS u("DocumentId");

                SELECT COUNT(*) AS TotalCount FROM "edfi"."School" r;

                SELECT
                """
            );
    }
}

[TestFixture]
public class Given_HydrationBatchBuilder_With_Compiled_Query_Keyset
{
    private string _pgsqlBatch = null!;
    private string _mssqlBatch = null!;

    [SetUp]
    public void Setup()
    {
        foreach (var dialect in new[] { SqlDialect.Pgsql, SqlDialect.Mssql })
        {
            var plan = BuildTestReadPlan(dialect);
            var compiler = new PageDocumentIdSqlCompiler(dialect);
            var compiledQueryPlan = compiler.Compile(
                new PageDocumentIdQuerySpec(
                    RootTable: new DbTableName(new DbSchemaName("edfi"), "School"),
                    Predicates: [],
                    UnifiedAliasMappingsByColumn: new Dictionary<DbColumnName, ColumnStorage.UnifiedAlias>(),
                    Mode: new PageCandidateMode.Traditional(IncludeTotalCountSql: true)
                )
            );
            var keyset = new PageKeysetSpec.Query(
                compiledQueryPlan,
                new Dictionary<string, object?> { ["offset"] = 0L, ["limit"] = 25L },
                PageOrderingMode.DocumentId
            );

            var batch = HydrationBatchBuilder.Build(plan, keyset, dialect);

            if (dialect == SqlDialect.Pgsql)
            {
                _pgsqlBatch = batch;
            }
            else
            {
                _mssqlBatch = batch;
            }
        }
    }

    [Test]
    public void It_should_not_embed_semicolon_inside_cte_body()
    {
        // PageDocumentIdSqlCompiler emits a trailing semicolon on its SQL.
        // HydrationBatchBuilder must strip it before embedding in the CTE.
        var pgsqlCteStart = _pgsqlBatch.IndexOf("WITH page_ids AS (", StringComparison.Ordinal);
        var pgsqlCteEnd = _pgsqlBatch.IndexOf(")\nSELECT u.", StringComparison.Ordinal);
        pgsqlCteStart.Should().Be(0, "the selecting statement is the PostgreSQL batch's first statement");
        pgsqlCteEnd.Should().BeGreaterThan(pgsqlCteStart);
        var pgsqlCteBody = _pgsqlBatch[(pgsqlCteStart + "WITH page_ids AS (".Length)..pgsqlCteEnd];
        pgsqlCteBody.Should().NotContain(";", "semicolons inside a CTE body produce invalid SQL");

        var mssqlCteStart = _mssqlBatch.IndexOf("WITH page_ids AS (", StringComparison.Ordinal);
        var mssqlCteEnd = _mssqlBatch.IndexOf(")\nINSERT INTO", StringComparison.Ordinal);
        mssqlCteStart.Should().BePositive();
        mssqlCteEnd.Should().BeGreaterThan(mssqlCteStart);
        var mssqlCteBody = _mssqlBatch[(mssqlCteStart + "WITH page_ids AS (".Length)..mssqlCteEnd];
        mssqlCteBody.Should().NotContain(";", "semicolons inside a CTE body produce invalid SQL");
    }

    [Test]
    public void It_should_emit_valid_cte_structure()
    {
        _pgsqlBatch.Should().Contain("WITH page_ids AS (");
        _pgsqlBatch.Should().Contain("FROM page_ids p) c");
        _mssqlBatch.Should().Contain("WITH page_ids AS (");
        _mssqlBatch.Should().Contain("FROM page_ids\nOPTION (OPTIMIZE FOR (@offset = 0));");
    }

    [TestCase(SqlDialect.Pgsql)]
    [TestCase(SqlDialect.Mssql)]
    public void It_should_use_one_root_joined_metadata_select_for_empty_single_and_multi_row_pages(
        SqlDialect dialect
    )
    {
        var plan = BuildTestReadPlan(dialect);
        var queryPlan = new PageDocumentIdSqlCompiler(dialect).Compile(
            new PageDocumentIdQuerySpec(
                RootTable: plan.Model.Root.Table,
                Predicates: [],
                UnifiedAliasMappingsByColumn: new Dictionary<DbColumnName, ColumnStorage.UnifiedAlias>(),
                Mode: new PageCandidateMode.Traditional(IncludeTotalCountSql: false)
            )
        );
        var timestampColumn =
            dialect == SqlDialect.Pgsql ? "r.\"ContentLastModifiedAt\"" : "r.[ContentLastModifiedAt]";
        var documentTimestampColumn =
            dialect == SqlDialect.Pgsql ? "d.\"ContentLastModifiedAt\"" : "d.[ContentLastModifiedAt]";
        var rootJoin =
            dialect == SqlDialect.Pgsql
                ? "INNER JOIN \"edfi\".\"School\" r ON r.\"DocumentId\" = d.\"DocumentId\""
                : "INNER JOIN [edfi].[School] r WITH (FORCESEEK) ON r.[DocumentId] = d.[DocumentId]";

        foreach (var pageSize in new long[] { 0, 1, 25 })
        {
            var keyset = new PageKeysetSpec.Query(
                queryPlan,
                new Dictionary<string, object?> { ["offset"] = 0L, ["limit"] = pageSize },
                PageOrderingMode.DocumentId
            );

            foreach (
                var batch in new[]
                {
                    HydrationBatchBuilder.Build(plan, keyset, dialect),
                    HydrationBatchBuilder.BuildCandidateMetadataBatch(plan, keyset, dialect),
                }
            )
            {
                batch.Split(timestampColumn, StringSplitOptions.None).Should().HaveCount(2);
                batch.Split(rootJoin, StringSplitOptions.None).Should().HaveCount(2);
                batch.Should().NotContain(documentTimestampColumn);
            }
        }
    }
}

[TestFixture]
public class Given_HydrationBatchBuilder_With_Zero_Limit_Query_Keyset
{
    private string _mssqlBatchWithTotalCount = null!;
    private string _mssqlBatchWithoutTotalCount = null!;

    [SetUp]
    public void Setup()
    {
        var plan = BuildTestReadPlan(SqlDialect.Mssql);
        var compiler = new PageDocumentIdSqlCompiler(SqlDialect.Mssql);

        _mssqlBatchWithTotalCount = HydrationBatchBuilder.Build(
            plan,
            CreateZeroLimitKeyset(compiler, includeTotalCountSql: true),
            SqlDialect.Mssql
        );
        _mssqlBatchWithoutTotalCount = HydrationBatchBuilder.Build(
            plan,
            CreateZeroLimitKeyset(compiler, includeTotalCountSql: false),
            SqlDialect.Mssql
        );
    }

    [Test]
    public void It_should_materialize_an_empty_keyset_without_embedding_page_sql()
    {
        _mssqlBatchWithTotalCount.Should().Contain("INSERT INTO [#page] ([DocumentId])");
        _mssqlBatchWithTotalCount
            .Should()
            .Contain("SELECT CAST(NULL AS bigint) AS [DocumentId] WHERE 1 = 0;");
        _mssqlBatchWithTotalCount.Should().NotContain("WITH page_ids AS (");
        _mssqlBatchWithTotalCount.Should().NotContain("FETCH NEXT @limit ROWS ONLY");
    }

    [Test]
    public void It_should_still_emit_total_count_sql_before_document_metadata()
    {
        var totalCountIndex = _mssqlBatchWithTotalCount.IndexOf("SELECT COUNT(1)", StringComparison.Ordinal);
        var docMetadataIndex = _mssqlBatchWithTotalCount.IndexOf(
            "[dms].[Document]",
            StringComparison.Ordinal
        );

        totalCountIndex.Should().BePositive();
        docMetadataIndex.Should().BeGreaterThan(totalCountIndex);
    }

    [Test]
    public void It_should_not_emit_total_count_sql_when_not_requested()
    {
        _mssqlBatchWithoutTotalCount.Should().NotContain("SELECT COUNT(1)");
        _mssqlBatchWithoutTotalCount
            .Should()
            .Contain("SELECT CAST(NULL AS bigint) AS [DocumentId] WHERE 1 = 0;");
    }

    [TestCaseSource(nameof(ZeroLimitValues))]
    public void It_should_materialize_an_empty_keyset_for_all_integral_zero_limit_values(
        object zeroLimitValue
    )
    {
        var plan = BuildTestReadPlan(SqlDialect.Mssql);
        var compiler = new PageDocumentIdSqlCompiler(SqlDialect.Mssql);

        var batch = HydrationBatchBuilder.Build(
            plan,
            CreateLimitKeyset(compiler, includeTotalCountSql: true, zeroLimitValue),
            SqlDialect.Mssql
        );

        batch.Should().Contain("SELECT CAST(NULL AS bigint) AS [DocumentId] WHERE 1 = 0;");
        batch.Should().NotContain("WITH page_ids AS (");
        batch.Should().NotContain("FETCH NEXT @limit ROWS ONLY");
    }

    [TestCaseSource(nameof(NonZeroOrUnsupportedLimitValues))]
    public void It_should_materialize_the_query_keyset_for_non_zero_or_unsupported_limit_values(
        object limitValue
    )
    {
        var plan = BuildTestReadPlan(SqlDialect.Mssql);
        var compiler = new PageDocumentIdSqlCompiler(SqlDialect.Mssql);

        var batch = HydrationBatchBuilder.Build(
            plan,
            CreateLimitKeyset(compiler, includeTotalCountSql: true, limitValue),
            SqlDialect.Mssql
        );

        batch.Should().Contain("WITH page_ids AS (");
        batch.Should().Contain("FETCH NEXT @limit ROWS ONLY");
        batch.Should().NotContain("SELECT CAST(NULL AS bigint) AS [DocumentId] WHERE 1 = 0;");
    }

    [Test]
    public void It_should_materialize_the_query_keyset_when_the_query_plan_has_no_limit_parameter()
    {
        var plan = BuildTestReadPlan(SqlDialect.Mssql);
        var keyset = new PageKeysetSpec.Query(
            new PageDocumentIdSqlPlan(
                PageDocumentIdSql: "SELECT r.[DocumentId] FROM [edfi].[School] r ORDER BY r.[DocumentId]",
                TotalCountSql: null,
                PageParametersInOrder: [new QuerySqlParameter(QuerySqlParameterRole.Offset, "offset")],
                TotalCountParametersInOrder: null
            ),
            new Dictionary<string, object?> { ["offset"] = 0L },
            PageOrderingMode.DocumentId
        );

        var batch = HydrationBatchBuilder.Build(plan, keyset, SqlDialect.Mssql);

        batch.Should().Contain("WITH page_ids AS (");
        batch.Should().Contain("SELECT r.[DocumentId] FROM [edfi].[School] r ORDER BY r.[DocumentId]");
        batch.Should().NotContain("SELECT CAST(NULL AS bigint) AS [DocumentId] WHERE 1 = 0;");
    }

    private static PageKeysetSpec.Query CreateZeroLimitKeyset(
        PageDocumentIdSqlCompiler compiler,
        bool includeTotalCountSql
    ) => CreateLimitKeyset(compiler, includeTotalCountSql, 0L);

    private static PageKeysetSpec.Query CreateLimitKeyset(
        PageDocumentIdSqlCompiler compiler,
        bool includeTotalCountSql,
        object limitValue
    )
    {
        var compiledQueryPlan = compiler.Compile(
            new PageDocumentIdQuerySpec(
                RootTable: new DbTableName(new DbSchemaName("edfi"), "School"),
                Predicates: [],
                UnifiedAliasMappingsByColumn: new Dictionary<DbColumnName, ColumnStorage.UnifiedAlias>(),
                Mode: new PageCandidateMode.Traditional(IncludeTotalCountSql: includeTotalCountSql)
            )
        );

        return new PageKeysetSpec.Query(
            compiledQueryPlan,
            new Dictionary<string, object?> { ["offset"] = 0L, ["limit"] = limitValue },
            PageOrderingMode.DocumentId
        );
    }

    private static IEnumerable<object> ZeroLimitValues() =>
        [(byte)0, (sbyte)0, (short)0, (ushort)0, 0, 0U, 0L, 0UL];

    private static IEnumerable<object> NonZeroOrUnsupportedLimitValues() =>
        [(byte)1, (sbyte)1, (short)1, (ushort)1, 1, 1U, 1L, 1UL, "0"];
}

[TestFixture]
public class Given_HydrationBatchBuilder_With_Query_Keyset_Without_TotalCount
{
    private string _pgsqlBatch = null!;

    [SetUp]
    public void Setup()
    {
        var plan = BuildTestReadPlan(SqlDialect.Pgsql);
        var queryPlan = new PageDocumentIdSqlPlan(
            PageDocumentIdSql: "SELECT r.\"DocumentId\" FROM \"edfi\".\"School\" r ORDER BY r.\"DocumentId\" LIMIT @limit OFFSET @offset",
            TotalCountSql: null,
            PageParametersInOrder:
            [
                new QuerySqlParameter(QuerySqlParameterRole.Offset, "offset"),
                new QuerySqlParameter(QuerySqlParameterRole.Limit, "limit"),
            ],
            TotalCountParametersInOrder: null
        );
        var keyset = new PageKeysetSpec.Query(
            queryPlan,
            new Dictionary<string, object?> { ["offset"] = 0L, ["limit"] = 25L },
            PageOrderingMode.DocumentId
        );

        _pgsqlBatch = HydrationBatchBuilder.Build(plan, keyset, SqlDialect.Pgsql);
    }

    [Test]
    public void It_should_not_emit_total_count_sql()
    {
        _pgsqlBatch.Should().NotContain("TotalCount");
    }
}

[TestFixture]
public class Given_HydrationBatchBuilder_AddParameters_With_Query_Keyset
{
    [Test]
    public void It_should_throw_when_a_required_page_parameter_value_is_missing()
    {
        var command = new RecordingDbCommand(new DataTable().CreateDataReader());
        var keyset = new PageKeysetSpec.Query(
            CreateQueryPlan(totalCountParameterNames: null),
            new Dictionary<string, object?> { ["offset"] = 0L },
            PageOrderingMode.DocumentId
        );

        var act = () => HydrationBatchBuilder.AddParameters(command, keyset);

        var exception = act.Should().Throw<InvalidOperationException>().Which;
        exception.Message.Should().Contain("'limit'");
        command.Parameters.Count.Should().Be(0);
    }

    [Test]
    public void It_should_throw_when_a_required_total_count_parameter_value_is_missing()
    {
        var command = new RecordingDbCommand(new DataTable().CreateDataReader());
        var keyset = new PageKeysetSpec.Query(
            CreateQueryPlan(totalCountParameterNames: ["schoolYear"]),
            new Dictionary<string, object?> { ["offset"] = 0L, ["limit"] = 25L },
            PageOrderingMode.DocumentId
        );

        var act = () => HydrationBatchBuilder.AddParameters(command, keyset);

        var exception = act.Should().Throw<InvalidOperationException>().Which;
        exception.Message.Should().Contain("'schoolYear'");
        command.Parameters.Count.Should().Be(0);
    }

    [Test]
    public void It_should_treat_present_null_values_as_bound_parameters()
    {
        var command = new RecordingDbCommand(new DataTable().CreateDataReader());
        var keyset = new PageKeysetSpec.Query(
            CreateQueryPlan(
                pageParameterNames: ["schoolYear", "offset", "limit"],
                totalCountParameterNames: null
            ),
            new Dictionary<string, object?>
            {
                ["schoolYear"] = null,
                ["offset"] = 0L,
                ["limit"] = 25L,
            },
            PageOrderingMode.DocumentId
        );

        HydrationBatchBuilder.AddParameters(command, keyset);

        // The three planned parameters plus the PostgreSQL page keyset array.
        command.Parameters.Count.Should().Be(4);
        command.Parameters.Contains("@schoolYear").Should().BeTrue();
    }

    private static PageDocumentIdSqlPlan CreateQueryPlan(
        string[]? pageParameterNames = null,
        string[]? totalCountParameterNames = null
    )
    {
        pageParameterNames ??= ["offset", "limit"];

        return new PageDocumentIdSqlPlan(
            PageDocumentIdSql: "SELECT r.\"DocumentId\" FROM \"edfi\".\"School\" r ORDER BY r.\"DocumentId\" LIMIT @limit OFFSET @offset",
            TotalCountSql: totalCountParameterNames is null
                ? null
                : "SELECT COUNT(*) AS TotalCount FROM \"edfi\".\"School\" r WHERE r.\"SchoolYear\" = @schoolYear",
            PageParametersInOrder: [.. pageParameterNames.Select(CreatePageParameter)],
            TotalCountParametersInOrder: totalCountParameterNames is null
                ? null
                : [.. totalCountParameterNames.Select(CreateTotalCountParameter)]
        );
    }

    private static QuerySqlParameter CreatePageParameter(string parameterName) =>
        parameterName switch
        {
            "offset" => new QuerySqlParameter(QuerySqlParameterRole.Offset, parameterName),
            "limit" => new QuerySqlParameter(QuerySqlParameterRole.Limit, parameterName),
            _ => new QuerySqlParameter(QuerySqlParameterRole.Filter, parameterName),
        };

    private static QuerySqlParameter CreateTotalCountParameter(string parameterName) =>
        new(QuerySqlParameterRole.Filter, parameterName);
}

[TestFixture]
public class Given_HydrationBatchBuilder_With_Descriptor_Projection_Plans
{
    private string _pgsqlBatch = null!;
    private string _pgsqlBatchWithoutDescriptorProjection = null!;

    [SetUp]
    public void Setup()
    {
        var descriptorPlans = new[]
        {
            new DescriptorProjectionPlan(
                SelectByKeysetSql: "SELECT descriptor rows FROM root_descriptor;",
                ResultShape: new DescriptorProjectionResultShape(DescriptorIdOrdinal: 0, UriOrdinal: 1),
                SourcesInOrder: []
            ),
            new DescriptorProjectionPlan(
                SelectByKeysetSql: "SELECT descriptor rows FROM child_descriptor;",
                ResultShape: new DescriptorProjectionResultShape(DescriptorIdOrdinal: 0, UriOrdinal: 1),
                SourcesInOrder: []
            ),
        };

        _pgsqlBatch = HydrationBatchBuilder.Build(
            BuildTestReadPlan(SqlDialect.Pgsql, descriptorPlans),
            new PageKeysetSpec.Single(42L),
            SqlDialect.Pgsql
        );
        _pgsqlBatchWithoutDescriptorProjection = HydrationBatchBuilder.Build(
            BuildTestReadPlan(SqlDialect.Pgsql, descriptorPlans),
            new PageKeysetSpec.Single(42L),
            SqlDialect.Pgsql,
            new HydrationExecutionOptions(IncludeDescriptorProjection: false)
        );
    }

    [Test]
    public void It_should_emit_descriptor_projection_result_sets_after_table_hydration()
    {
        var childSelectIndex = _pgsqlBatch.IndexOf(PgsqlSingleDocumentChildSql, StringComparison.Ordinal);
        var firstDescriptorIndex = _pgsqlBatch.IndexOf(
            "SELECT descriptor rows FROM root_descriptor;",
            StringComparison.Ordinal
        );
        var secondDescriptorIndex = _pgsqlBatch.IndexOf(
            "SELECT descriptor rows FROM child_descriptor;",
            StringComparison.Ordinal
        );

        childSelectIndex.Should().BePositive();
        firstDescriptorIndex.Should().BeGreaterThan(childSelectIndex);
        secondDescriptorIndex.Should().BeGreaterThan(firstDescriptorIndex);
        _pgsqlBatch
            .Should()
            .Contain(
                $"{PgsqlSingleDocumentChildSql}\n\nSELECT descriptor rows FROM root_descriptor;\n\nSELECT descriptor rows FROM child_descriptor;\n\n"
            );
        _pgsqlBatch.Should().NotContain(";;");
    }

    [Test]
    public void It_should_allow_descriptor_projection_to_be_omitted()
    {
        _pgsqlBatchWithoutDescriptorProjection
            .Should()
            .NotContain("SELECT descriptor rows FROM root_descriptor;");
        _pgsqlBatchWithoutDescriptorProjection
            .Should()
            .NotContain("SELECT descriptor rows FROM child_descriptor;");
        _pgsqlBatchWithoutDescriptorProjection.Should().Contain(PgsqlSingleDocumentChildSql);
    }
}

[TestFixture]
public class Given_HydrationBatchBuilder_With_Document_Reference_Lookup_Plan
{
    private const string LookupSqlMarker = "SELECT lookup rows FROM document_reference_lookup";
    private const string FirstDescriptorSqlMarker = "SELECT descriptor rows FROM root_descriptor;";
    private const string SecondDescriptorSqlMarker = "SELECT descriptor rows FROM child_descriptor;";

    /// <summary>
    /// The lookup reads one source table, so on PostgreSQL its stub joins the page keyset relation once.
    /// </summary>
    private static DocumentReferenceLookupPlan BuildLookupPlan(SqlDialect dialect = SqlDialect.Pgsql) =>
        new(
            SelectByKeysetSql: dialect is SqlDialect.Pgsql
                ? $"{LookupSqlMarker} l INNER JOIN {PgsqlPageKeysetRelationSql} k ON l.\"School_DocumentId\" = k.\"DocumentId\";"
                : $"{LookupSqlMarker};",
            ResultShape: new DocumentReferenceLookupResultShape(
                DocumentIdOrdinal: 0,
                DocumentUuidOrdinal: 1,
                ResourceKeyIdOrdinal: 2
            ),
            SourcesInOrder:
            [
                new DocumentReferenceLookupSource(
                    Table: new DbTableName(new DbSchemaName("edfi"), "School"),
                    FkColumn: new DbColumnName("School_DocumentId")
                ),
            ]
        );

    private static DescriptorProjectionPlan[] BuildDescriptorPlans() =>
        [
            new DescriptorProjectionPlan(
                SelectByKeysetSql: FirstDescriptorSqlMarker,
                ResultShape: new DescriptorProjectionResultShape(DescriptorIdOrdinal: 0, UriOrdinal: 1),
                SourcesInOrder: []
            ),
            new DescriptorProjectionPlan(
                SelectByKeysetSql: SecondDescriptorSqlMarker,
                ResultShape: new DescriptorProjectionResultShape(DescriptorIdOrdinal: 0, UriOrdinal: 1),
                SourcesInOrder: []
            ),
        ];

    [TestCase(SqlDialect.Pgsql, false)]
    [TestCase(SqlDialect.Pgsql, true)]
    [TestCase(SqlDialect.Mssql, false)]
    [TestCase(SqlDialect.Mssql, true)]
    public void It_should_bracket_all_representation_queries_with_document_versions(
        SqlDialect dialect,
        bool fastPath
    )
    {
        var plan = BuildTestReadPlan(
            dialect,
            BuildDescriptorPlans()
                .Select(projection =>
                    projection with
                    {
                        SelectBySingleDocumentSql = projection.SelectByKeysetSql,
                    }
                )
                .ToArray(),
            BuildLookupPlan(dialect) with
            {
                SelectBySingleDocumentSql = LookupSqlMarker,
            },
            includeSingleDocumentSql: true
        );
        string batch = HydrationBatchBuilder.BuildConsistent(
            plan,
            new PageKeysetSpec.Single(42),
            dialect,
            new HydrationExecutionOptions(UseSingleDocumentFastPath: fastPath)
        );
        int leading = batch.IndexOf("SELECT d.", StringComparison.Ordinal);
        int trailing = batch.LastIndexOf("SELECT d.", StringComparison.Ordinal);
        leading.Should().BeLessThan(batch.IndexOf("ContentLastModifiedAt", StringComparison.Ordinal));
        AssertAppearsInOrder(batch, FirstDescriptorSqlMarker, SecondDescriptorSqlMarker, LookupSqlMarker);
        trailing.Should().BeGreaterThan(batch.IndexOf(LookupSqlMarker, StringComparison.Ordinal));
        batch[leading..(batch.IndexOf(';', leading) + 1)].Should().Be(batch[trailing..].Trim());
    }

    [Test]
    public void It_should_emit_lookup_sql_after_descriptor_projections_when_plan_carries_lookup()
    {
        var batch = HydrationBatchBuilder.Build(
            BuildTestReadPlan(SqlDialect.Pgsql, BuildDescriptorPlans(), BuildLookupPlan()),
            new PageKeysetSpec.Single(42L),
            SqlDialect.Pgsql
        );

        AssertAppearsInOrder(
            batch,
            PgsqlSingleDocumentChildSql,
            FirstDescriptorSqlMarker,
            SecondDescriptorSqlMarker,
            LookupSqlMarker
        );
        batch
            .Should()
            .Contain(
                $"{PgsqlSingleDocumentChildSql}\n\n{FirstDescriptorSqlMarker}\n\n{SecondDescriptorSqlMarker}\n\n{LookupSqlMarker} l INNER JOIN {PgsqlSingleDocumentRelationSql()} k"
            );
        batch.Should().NotContain(";;");
    }

    [Test]
    public void It_should_emit_lookup_sql_after_table_hydration_when_descriptor_projection_is_omitted()
    {
        // The plan has no descriptor projections (empty list), so the lookup must immediately
        // follow the last table-hydration statement.
        var batch = HydrationBatchBuilder.Build(
            BuildTestReadPlan(SqlDialect.Pgsql, descriptorProjectionPlans: [], BuildLookupPlan()),
            new PageKeysetSpec.Single(42L),
            SqlDialect.Pgsql
        );

        AssertAppearsInOrder(batch, PgsqlSingleDocumentChildSql, LookupSqlMarker);
        batch.Should().NotContain("SELECT descriptor rows FROM");
    }

    [Test]
    public void It_should_omit_lookup_sql_when_plan_has_null_DocumentReferenceLookup()
    {
        var batch = HydrationBatchBuilder.Build(
            BuildTestReadPlan(SqlDialect.Pgsql, BuildDescriptorPlans(), documentReferenceLookup: null),
            new PageKeysetSpec.Single(42L),
            SqlDialect.Pgsql
        );

        batch.Should().NotContain(LookupSqlMarker);
        batch.Should().Contain(FirstDescriptorSqlMarker);
        batch.Should().Contain(SecondDescriptorSqlMarker);
    }

    [Test]
    public void It_should_emit_lookup_sql_for_mssql_after_descriptor_projections()
    {
        var batch = HydrationBatchBuilder.Build(
            BuildTestReadPlan(SqlDialect.Mssql, BuildDescriptorPlans(), BuildLookupPlan(SqlDialect.Mssql)),
            new PageKeysetSpec.Single(42L),
            SqlDialect.Mssql
        );

        AssertAppearsInOrder(batch, FirstDescriptorSqlMarker, SecondDescriptorSqlMarker, LookupSqlMarker);
    }

    [Test]
    public void It_should_omit_lookup_sql_when_execution_option_opts_out_even_if_plan_has_lookup()
    {
        // Write-path callers (current-state load, committed readback) pass
        // IncludeDocumentReferenceLookup: false because they never consume the lookup result.
        var batch = HydrationBatchBuilder.Build(
            BuildTestReadPlan(SqlDialect.Pgsql, BuildDescriptorPlans(), BuildLookupPlan()),
            new PageKeysetSpec.Single(42L),
            SqlDialect.Pgsql,
            new HydrationExecutionOptions(
                IncludeDescriptorProjection: true,
                IncludeDocumentReferenceLookup: false
            )
        );

        batch.Should().NotContain(LookupSqlMarker);
        batch.Should().Contain(FirstDescriptorSqlMarker);
        batch.Should().Contain(SecondDescriptorSqlMarker);
    }

    [Test]
    public void It_should_omit_both_descriptor_and_lookup_when_execution_options_opt_out_of_both()
    {
        var batch = HydrationBatchBuilder.Build(
            BuildTestReadPlan(SqlDialect.Pgsql, BuildDescriptorPlans(), BuildLookupPlan()),
            new PageKeysetSpec.Single(42L),
            SqlDialect.Pgsql,
            new HydrationExecutionOptions(
                IncludeDescriptorProjection: false,
                IncludeDocumentReferenceLookup: false
            )
        );

        batch.Should().NotContain(LookupSqlMarker);
        batch.Should().NotContain(FirstDescriptorSqlMarker);
        batch.Should().NotContain(SecondDescriptorSqlMarker);
        batch.Should().Contain(PgsqlSingleDocumentChildSql);
    }
}

internal static class HydrationBatchBuilderTestHelper
{
    internal const string RootSingleDocumentSql = "SELECT root single-document columns FROM root;";
    internal const string ChildSingleDocumentSql = "SELECT child single-document columns FROM child;";

    /// <summary>
    /// The <c>bigint[]</c> parameter type the PostgreSQL page keyset array is bound with.
    /// </summary>
    internal static readonly NpgsqlDbType PgsqlBigintArrayDbType = (NpgsqlDbType)(
        (int)NpgsqlDbType.Array | (int)NpgsqlDbType.Bigint
    );

    /// <summary>
    /// The PostgreSQL page keyset relation exactly as the plan compiler renders it into every keyset reader.
    /// </summary>
    internal static readonly string PgsqlPageKeysetRelationSql = RenderPgsqlRelation(
        KeysetTableConventions.GetKeysetTableContract(SqlDialect.Pgsql).Table
    );

    /// <summary>
    /// The PostgreSQL single-document keyset relation the builder substitutes for the page keyset relation.
    /// </summary>
    internal static string PgsqlSingleDocumentRelationSql(string? guardPredicateSql = null) =>
        RenderPgsqlRelation(new SqlRelationRef.PgsqlSingleDocumentKeyset("DocumentId", guardPredicateSql));

    /// <summary>
    /// The root stub reader. On PostgreSQL it joins the page keyset relation once, as every compiled
    /// table reader does, so the single-document batch has an occurrence to substitute.
    /// </summary>
    internal static string RootKeysetSql(SqlDialect dialect, string? pgsqlRelationSql = null) =>
        dialect is SqlDialect.Pgsql
            ? $"SELECT root columns FROM root INNER JOIN {pgsqlRelationSql ?? PgsqlPageKeysetRelationSql} k ON root.\"DocumentId\" = k.\"DocumentId\";"
            : "SELECT root columns FROM root;";

    /// <summary>
    /// The child stub reader, joining the page keyset relation once on PostgreSQL.
    /// </summary>
    internal static string ChildKeysetSql(SqlDialect dialect, string? pgsqlRelationSql = null) =>
        dialect is SqlDialect.Pgsql
            ? $"SELECT child columns FROM child INNER JOIN {pgsqlRelationSql ?? PgsqlPageKeysetRelationSql} k ON child.\"School_DocumentId\" = k.\"DocumentId\";"
            : "SELECT child columns FROM child;";

    /// <summary>
    /// The PostgreSQL child stub reader after the single-document relation replaced the page keyset.
    /// </summary>
    internal static string PgsqlSingleDocumentChildSql =>
        ChildKeysetSql(SqlDialect.Pgsql, PgsqlSingleDocumentRelationSql());

    private static string RenderPgsqlRelation(SqlRelationRef relation) =>
        new SqlWriter(SqlDialectFactory.Create(SqlDialect.Pgsql)).AppendRelation(relation).ToString();

    public static ResourceReadPlan BuildTestReadPlan(
        SqlDialect dialect = SqlDialect.Pgsql,
        IReadOnlyList<DescriptorProjectionPlan>? descriptorProjectionPlans = null,
        DocumentReferenceLookupPlan? documentReferenceLookup = null,
        bool includeSingleDocumentSql = false,
        string? rootSelectBySingleDocumentSql = null,
        string? childSelectBySingleDocumentSql = null
    )
    {
        var rootTable = new DbTableModel(
            Table: new DbTableName(new DbSchemaName("edfi"), "School"),
            JsonScope: new JsonPathExpression("$", []),
            Key: new TableKey(
                ConstraintName: "PK_School",
                Columns: [new DbKeyColumn(new DbColumnName("DocumentId"), ColumnKind.ParentKeyPart)]
            ),
            Columns:
            [
                new DbColumnModel(
                    ColumnName: new DbColumnName("DocumentId"),
                    Kind: ColumnKind.ParentKeyPart,
                    ScalarType: new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("SchoolId"),
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: false,
                    SourceJsonPath: new JsonPathExpression(
                        "$.schoolId",
                        [new JsonPathSegment.Property("schoolId")]
                    ),
                    TargetResource: null
                ),
            ],
            Constraints: []
        );

        var childTable = new DbTableModel(
            Table: new DbTableName(new DbSchemaName("edfi"), "SchoolAddress"),
            JsonScope: new JsonPathExpression(
                "$.addresses[*]",
                [new JsonPathSegment.Property("addresses"), new JsonPathSegment.AnyArrayElement()]
            ),
            Key: new TableKey(
                ConstraintName: "PK_SchoolAddress",
                Columns:
                [
                    new DbKeyColumn(new DbColumnName("School_DocumentId"), ColumnKind.ParentKeyPart),
                    new DbKeyColumn(new DbColumnName("Ordinal"), ColumnKind.Ordinal),
                ]
            ),
            Columns:
            [
                new DbColumnModel(
                    ColumnName: new DbColumnName("CollectionItemId"),
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("School_DocumentId"),
                    Kind: ColumnKind.DocumentFk,
                    ScalarType: new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("Ordinal"),
                    Kind: ColumnKind.Ordinal,
                    ScalarType: new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("City"),
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.String, MaxLength: 100),
                    IsNullable: false,
                    SourceJsonPath: new JsonPathExpression(
                        "$.addresses[*].city",
                        [
                            new JsonPathSegment.Property("addresses"),
                            new JsonPathSegment.AnyArrayElement(),
                            new JsonPathSegment.Property("city"),
                        ]
                    ),
                    TargetResource: null
                ),
            ],
            Constraints: []
        );

        var model = new RelationalResourceModel(
            Resource: new QualifiedResourceName("Ed-Fi", "School"),
            PhysicalSchema: new DbSchemaName("edfi"),
            StorageKind: ResourceStorageKind.RelationalTables,
            Root: rootTable,
            TablesInDependencyOrder: [rootTable, childTable],
            DocumentReferenceBindings: [],
            DescriptorEdgeSources: []
        );

        // Use stub SelectByKeysetSql values for batch builder testing (SQL shape validation)
        var rootTablePlan = new TableReadPlan(
            rootTable,
            RootKeysetSql(dialect),
            rootSelectBySingleDocumentSql ?? (includeSingleDocumentSql ? RootSingleDocumentSql : null)
        );
        var childTablePlan = new TableReadPlan(
            childTable,
            ChildKeysetSql(dialect),
            childSelectBySingleDocumentSql ?? (includeSingleDocumentSql ? ChildSingleDocumentSql : null)
        );

        return new ResourceReadPlan(
            Model: model,
            KeysetTable: KeysetTableConventions.GetKeysetTableContract(dialect),
            TablePlansInDependencyOrder: [rootTablePlan, childTablePlan],
            ReferenceIdentityProjectionPlansInDependencyOrder: [],
            DescriptorProjectionPlansInOrder: descriptorProjectionPlans ?? [],
            DocumentReferenceLookup: documentReferenceLookup
        );
    }

    internal static void AssertAppearsInOrder(string text, params string[] values)
    {
        var previousIndex = -1;

        foreach (var value in values)
        {
            var currentIndex = text.IndexOf(value, StringComparison.Ordinal);
            currentIndex.Should().BeGreaterThan(previousIndex, $"expected '{value}' in ordinal order");
            previousIndex = currentIndex;
        }
    }
}
