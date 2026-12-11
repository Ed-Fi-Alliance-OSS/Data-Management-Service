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
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Plans.Tests.Unit;

/// <summary>
/// The SQL Server candidate-metadata batch selects its page into the JSON batch variable
/// <c>@page_keyset</c> instead of a <c>#page</c> temp table. Across non-empty, zero-size (cursor page size
/// 0) and zero-limit (traditional limit 0) pages, both anchors, and with and without total count, the
/// batch declares the carrier, fills it once before any read, returns the selected keys read back from it,
/// then the optional count, then the metadata joined to it, and creates no temp table or table variable.
/// </summary>
[TestFixture]
public class Given_A_Sql_Server_Candidate_Metadata_Batch_On_A_Json_Carrier
{
    private const string Ds52FixturePath =
        "../Fixtures/authoritative/ds-5.2/inputs/ds-5.2-api-schema-authoritative.json";

    private const string Declare = "DECLARE @page_keyset nvarchar(max)";
    private const string ReadCarrier = "OPENJSON(@page_keyset)";

    private static readonly QualifiedResourceName _resource = new("Ed-Fi", "StudentSchoolAssociation");

    private static readonly Regex _stringLiteral = new("'(?:[^']|'')*'", RegexOptions.CultureInvariant);

    private static readonly Regex _tempTableOrTableVariable = new(
        @"#|\bDECLARE\s+@\w+\s+(AS\s+)?TABLE\b|\bCREATE\b|\bDROP\b|\bINSERT\b|\bOUTPUT\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

    private static ResourceReadPlan _plan = null!;
    private static ResourceReadPlan _pgsqlPlan = null!;
    private static string _jsonRelation = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var compiler = new MappingSetCompiler();
        _plan = compiler
            .Compile(RuntimePlanFixtureModelSetBuilder.Build(Ds52FixturePath, SqlDialect.Mssql))
            .ReadPlansByResource[_resource];
        _pgsqlPlan = compiler
            .Compile(RuntimePlanFixtureModelSetBuilder.Build(Ds52FixturePath, SqlDialect.Pgsql))
            .ReadPlansByResource[_resource];
        _jsonRelation = new SqlWriter(SqlDialectFactory.Create(SqlDialect.Mssql))
            .AppendRelation(
                new SqlRelationRef.MssqlJsonPageKeyset(KeysetTableConventions.MssqlCarrierVariableName)
            )
            .ToString();
    }

    [Test]
    public void It_covers_every_shape()
    {
        KeysetShapes().Should().HaveCount(12);
        KeysetShapes()
            .Count(static shape => shape.Keyset(_plan).Plan.TotalCountSql is not null)
            .Should()
            .Be(4);
    }

    [TestCaseSource(nameof(KeysetShapes))]
    public void It_places_the_selected_keys_count_and_metadata_at_their_positions(KeysetShape shape)
    {
        var keyset = shape.Keyset(_plan);
        var statements = Statements(Build(keyset));
        var anchored = shape.Ordering is PageOrderingMode.ContentVersion;
        var columns = anchored ? "[DocumentId], [ContentVersion]" : "[DocumentId]";
        var position = 0;

        HydrationBatchBuilder.CarriesSelectedAnchor(keyset).Should().Be(anchored);

        statements[position++].Should().Be(Declare);

        var fill = statements[position++];
        fill.Should().StartWith("WITH page_ids AS (\n");
        fill.Should().EndWith($"\n)\nSELECT @page_keyset = (SELECT {columns} FROM page_ids FOR JSON PATH)");

        if (shape.ZeroSize)
        {
            var nulls = anchored
                ? "CAST(NULL AS bigint) AS [DocumentId], CAST(NULL AS bigint) AS [ContentVersion]"
                : "CAST(NULL AS bigint) AS [DocumentId]";
            fill.Should()
                .StartWith($"WITH page_ids AS (\nSELECT {nulls} WHERE 1 = 0\n)\nSELECT @page_keyset = (");
        }
        else
        {
            fill.Should()
                .StartWith(
                    $"WITH page_ids AS (\n{PlanSqlStatementText.AsEmbeddableBody(keyset.Plan.PageDocumentIdSql)}\n)"
                );
        }

        statements[position++]
            .Should()
            .Be(
                anchored
                    ? "SELECT k.[DocumentId], k.[ContentVersion] FROM OPENJSON(@page_keyset) WITH ([DocumentId] bigint '$.DocumentId', [ContentVersion] bigint '$.ContentVersion') k"
                    : "SELECT k.[DocumentId] FROM OPENJSON(@page_keyset) WITH ([DocumentId] bigint '$.DocumentId') k",
                "the selected keys are read back from the carrier, not from the metadata rows"
            );

        if (keyset.Plan.TotalCountSql is { } totalCountSql)
        {
            statements[position++].Should().Be(totalCountSql.Trim().TrimEnd(';').TrimEnd());
        }

        var metadata = statements[position++];
        ReadPlanSqlShape
            .ExtractSelectedColumnNames(metadata)
            .Should()
            .Equal("DocumentId", "DocumentUuid", "ContentVersion", "ContentLastModifiedAt", "ResourceKeyId");
        metadata
            .Should()
            .EndWith(
                $"\nINNER JOIN {_jsonRelation} k ON d.[DocumentId] = k.[DocumentId]\n"
                    + "ORDER BY COALESCE(k.[Ordinal], d.[DocumentId]), d.[DocumentId]"
            );

        statements.Should().HaveCount(position);
    }

    [TestCaseSource(nameof(KeysetShapes))]
    public void It_creates_no_temp_table_and_no_table_variable(KeysetShape shape)
    {
        var batch = Build(shape.Keyset(_plan));

        var match = _tempTableOrTableVariable.Match(_stringLiteral.Replace(batch, "''"));

        match.Success.Should().BeFalse($"found '{match.Value}' outside a string literal");
        batch.Should().NotContain("[#page]");
    }

    [TestCaseSource(nameof(KeysetShapes))]
    public void It_fills_the_carrier_once_before_every_read(KeysetShape shape)
    {
        var batch = Build(shape.Keyset(_plan));
        var declare = batch.IndexOf(Declare, StringComparison.Ordinal);
        var fill = batch.IndexOf("SELECT @page_keyset = (", StringComparison.Ordinal);
        var reads = AllIndexesOf(batch, "@page_keyset")
            .Where(index => index != declare + "DECLARE ".Length)
            .ToArray();

        CountOf(batch, "DECLARE ").Should().Be(1);
        CountOf(batch, "SELECT @page_keyset = (").Should().Be(1);
        declare.Should().Be(0);
        fill.Should().BeGreaterThan(declare);
        CountOf(batch, ReadCarrier).Should().Be(2, "the selected keys and the metadata read the carrier");
        AllIndexesOf(batch, ReadCarrier).Should().OnlyContain(index => index > fill);
        reads.Should().HaveCount(3, "one fill and two reads");
        reads[0].Should().Be(fill + "SELECT ".Length);
    }

    [TestCaseSource(nameof(KeysetShapes))]
    public void It_keeps_the_postgresql_candidate_batch_off_the_sql_server_carrier(KeysetShape shape)
    {
        var batch = HydrationBatchBuilder.BuildCandidateMetadataBatch(
            _pgsqlPlan,
            shape.Keyset(_pgsqlPlan, SqlDialect.Pgsql),
            SqlDialect.Pgsql
        );

        batch.Should().NotContain("@page_keyset").And.NotContain("OPENJSON").And.NotContain("DECLARE");
    }

    /// <summary>
    /// A directly supplied plan whose keyset declares its id column <c>SelectedId</c> and whose page SQL
    /// projects <c>DocumentId AS SelectedId</c>. The first result set keeps the caller's alias, the carrier
    /// is written and read under one name, and the metadata joins the column its carrier relation exposes.
    /// </summary>
    [TestCase(SqlDialect.Pgsql, PageOrderingMode.DocumentId)]
    [TestCase(SqlDialect.Pgsql, PageOrderingMode.ContentVersion)]
    [TestCase(SqlDialect.Mssql, PageOrderingMode.DocumentId)]
    [TestCase(SqlDialect.Mssql, PageOrderingMode.ContentVersion)]
    public void It_joins_the_metadata_to_the_carrier_when_the_keyset_declares_an_id_alias(
        SqlDialect dialect,
        PageOrderingMode ordering
    )
    {
        var sqlDialect = SqlDialectFactory.Create(dialect);
        string Q(string name) => sqlDialect.QuoteIdentifier(name);
        var anchored = ordering is PageOrderingMode.ContentVersion;
        var selectedId = Q("SelectedId");
        var documentId = Q("DocumentId");
        var anchor = Q(HydrationSqlConventions.SelectedAnchorColumnName);
        var compiledPlan = dialect is SqlDialect.Mssql ? _plan : _pgsqlPlan;
        var plan = compiledPlan with
        {
            KeysetTable = compiledPlan.KeysetTable with
            {
                DocumentIdColumnName = new DbColumnName("SelectedId"),
            },
        };
        var paging =
            dialect is SqlDialect.Mssql
                ? "OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY"
                : "LIMIT @limit OFFSET @offset";
        var keyset = new PageKeysetSpec.Query(
            new PageDocumentIdSqlPlan(
                PageDocumentIdSql: $"SELECT d.{documentId} AS {selectedId}{(anchored ? $", d.{anchor}" : "")} "
                    + $"FROM {Q("dms")}.{Q("Document")} d ORDER BY d.{documentId} {paging}",
                TotalCountSql: null,
                PageParametersInOrder:
                [
                    new QuerySqlParameter(QuerySqlParameterRole.Offset, "offset"),
                    new QuerySqlParameter(QuerySqlParameterRole.Limit, "limit"),
                ],
                TotalCountParametersInOrder: null
            ),
            new Dictionary<string, object?> { ["offset"] = 0L, ["limit"] = 25L },
            ordering
        );
        var relation = new SqlWriter(sqlDialect)
            .AppendRelation(
                dialect is SqlDialect.Mssql
                    ? new SqlRelationRef.MssqlJsonPageKeyset(KeysetTableConventions.MssqlCarrierVariableName)
                    : plan.KeysetTable.Table
            )
            .ToString();

        var batch = HydrationBatchBuilder.BuildCandidateMetadataBatch(plan, keyset, dialect);
        var statements = Statements(batch);

        // The metadata joins the column the carrier relation exposes, which is the canonical one.
        relation.Should().Contain($"{documentId}");
        statements[^1]
            .Should()
            .EndWith(
                $"\nINNER JOIN {relation} k ON d.{documentId} = k.{documentId}\n"
                    + $"ORDER BY COALESCE(k.{Q(HydrationSqlConventions.SelectedPageOrdinalColumnName)}, d.{documentId}), d.{documentId}"
            );

        if (dialect is SqlDialect.Mssql)
        {
            statements.Should().HaveCount(4);
            statements[0].Should().Be(Declare);
            statements[1]
                .Should()
                .EndWith(
                    $"\n)\nSELECT @page_keyset = (SELECT [SelectedId] AS [DocumentId]{(anchored ? ", [ContentVersion]" : "")} FROM page_ids FOR JSON PATH)",
                    "the carrier is written under the JSON property the reads use"
                );
            statements[2]
                .Should()
                .Be(
                    anchored
                        ? "SELECT k.[SelectedId], k.[ContentVersion] FROM OPENJSON(@page_keyset) WITH ([SelectedId] bigint '$.DocumentId', [ContentVersion] bigint '$.ContentVersion') k"
                        : "SELECT k.[SelectedId] FROM OPENJSON(@page_keyset) WITH ([SelectedId] bigint '$.DocumentId') k",
                    "the selected keys keep the caller's alias"
                );
            CountOf(batch, "'$.DocumentId'").Should().Be(2, "both reads use the written property");
            CountOf(batch, "'$.SelectedId'").Should().Be(0);
        }
        else
        {
            statements.Should().HaveCount(2);
            statements[0].Should().Contain("string_agg(CAST(p.\"SelectedId\" AS text)");
            statements[0]
                .Should()
                .Contain(
                    anchored
                        ? "\nSELECT u.\"SelectedId\", u.\"ContentVersion\"\n"
                        : "\nSELECT u.\"SelectedId\"\n"
                )
                .And.EndWith(anchored ? "AS u(\"SelectedId\", \"ContentVersion\")" : "AS u(\"SelectedId\")");
        }
    }

    private static string Build(PageKeysetSpec.Query keyset) =>
        HydrationBatchBuilder.BuildCandidateMetadataBatch(_plan, keyset, SqlDialect.Mssql);

    public sealed record KeysetShape(
        string Name,
        bool Cursor,
        PageOrderingMode Ordering,
        bool IncludeTotalCount,
        bool ZeroSize
    )
    {
        public PageKeysetSpec.Query Keyset(ResourceReadPlan plan, SqlDialect dialect = SqlDialect.Mssql)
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
                new PageDocumentIdSqlCompiler(dialect).Compile(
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
                foreach (var includeTotalCount in new[] { false, true })
                {
                    var name =
                        $"traditional.{ordering}.{(includeTotalCount ? "count" : "nocount")}.{(zeroSize ? "limit0" : "limit25")}";
                    yield return new KeysetShape(name, Cursor: false, ordering, includeTotalCount, zeroSize);
                }

                yield return new KeysetShape(
                    $"cursor.{ordering}.{(zeroSize ? "pagesize0" : "pagesize25")}",
                    Cursor: true,
                    ordering,
                    IncludeTotalCount: false,
                    zeroSize
                );
            }
        }
    }

    private static List<string> Statements(string batch) =>
        [
            .. batch
                .Split(";\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(static statement => statement.Length > 0),
        ];

    private static IEnumerable<int> AllIndexesOf(string text, string value)
    {
        for (
            var index = text.IndexOf(value, StringComparison.Ordinal);
            index >= 0;
            index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal)
        )
        {
            yield return index;
        }
    }

    private static int CountOf(string text, string value) =>
        (text.Length - text.Replace(value, string.Empty, StringComparison.Ordinal).Length) / value.Length;
}
