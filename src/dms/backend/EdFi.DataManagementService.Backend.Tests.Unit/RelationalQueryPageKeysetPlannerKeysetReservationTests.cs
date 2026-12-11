// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.RegularExpressions;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Core.External.Model;
using FluentAssertions;
using Npgsql;
using NpgsqlTypes;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

/// <summary>
/// PostgreSQL hydration binds the page keyset array as <c>@page_document_ids</c> beside a paged plan's own
/// parameters, so the paged planning modes reserve that name and move a colliding query field off it.
/// Partition-boundary planning embeds in no hydration batch and keeps the field's own name, and SQL Server,
/// which binds no such array, is unaffected.
/// </summary>
[TestFixture]
[Parallelizable]
public class Given_RelationalQueryPageKeysetPlanner_With_The_Pgsql_Page_Keyset_Array_Name
{
    private const string ReservedName = "page_document_ids";

    private static readonly NpgsqlDbType _bigintArray = (NpgsqlDbType)(
        (int)NpgsqlDbType.Array | (int)NpgsqlDbType.Bigint
    );

    private static readonly Regex _reservedToken = new(
        "@page_document_ids(?![A-Za-z0-9_])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

    private static readonly CollectionPaging _traditional = new CollectionPaging.Traditional(
        new PaginationParameters(Limit: 25, Offset: 0, TotalCount: true, MaximumPageSize: 500)
    );

    [Test]
    public void It_moves_a_colliding_query_field_to_the_next_free_name()
    {
        var keyset = PlanPgsql([ReservedName]);

        FilterParameterNames(keyset.Plan).Should().Equal($"{ReservedName}_2");
        keyset.ParameterValues.Should().ContainKey($"{ReservedName}_2");
        keyset.ParameterValues.Should().NotContainKey(ReservedName);
        _reservedToken.IsMatch(keyset.Plan.PageDocumentIdSql).Should().BeFalse();
        _reservedToken.IsMatch(keyset.Plan.TotalCountSql!).Should().BeFalse();
    }

    [Test]
    public void It_moves_a_collision_chain_past_every_taken_name()
    {
        var keyset = PlanPgsql([ReservedName, $"{ReservedName}_2"]);

        // The shared allocator suffixes in base-name order: the reserved name moves the first field to
        // _2, which the second field's own name then collides with.
        FilterParameterNames(keyset.Plan)
            .Should()
            .BeEquivalentTo($"{ReservedName}_2", $"{ReservedName}_2_2");
        _reservedToken.IsMatch(keyset.Plan.PageDocumentIdSql).Should().BeFalse();
    }

    [Test]
    public void It_treats_a_case_variant_as_a_collision()
    {
        var keyset = PlanPgsql(["Page_Document_Ids"]);

        var name = FilterParameterNames(keyset.Plan).Should().ContainSingle().Subject;
        name.Should().NotBeEquivalentTo(ReservedName);
        _reservedToken.IsMatch(keyset.Plan.PageDocumentIdSql).Should().BeFalse();
    }

    [Test]
    public void It_binds_the_page_keyset_array_exactly_once_on_the_hydration_and_candidate_commands()
    {
        var keyset = PlanPgsql([ReservedName]);
        using var hydrationCommand = new NpgsqlCommand();

        HydrationBatchBuilder.AddParameters(hydrationCommand, keyset);

        var hydrationNames = hydrationCommand
            .Parameters.Select(static parameter => parameter.ParameterName)
            .ToArray();
        var candidateNames = RelationalDocumentStoreRepository
            .BuildQueryCandidateSelectionParameters(keyset, SqlDialect.Pgsql)
            .Select(static parameter => parameter.Name)
            .ToArray();

        foreach (var names in new[] { hydrationNames, candidateNames })
        {
            names.Should().OnlyHaveUniqueItems(name => name.ToUpperInvariant());
            names
                .Count(static name =>
                    string.Equals(name, "@page_document_ids", StringComparison.OrdinalIgnoreCase)
                )
                .Should()
                .Be(1);
            names.Should().Contain($"@{ReservedName}_2");
        }

        // The planned parameters keep their order, and the one keyset array follows them as a typed NULL.
        var hydrationKeyset = hydrationCommand.Parameters[^1];
        hydrationKeyset.ParameterName.Should().Be("@page_document_ids");
        hydrationKeyset.NpgsqlDbType.Should().Be(_bigintArray);
        hydrationKeyset.Value.Should().Be(DBNull.Value);

        var candidateKeyset = RelationalDocumentStoreRepository.BuildQueryCandidateSelectionParameters(
            keyset,
            SqlDialect.Pgsql
        )[^1];
        var candidateParameter = new NpgsqlParameter();
        candidateKeyset.ConfigureParameter!(candidateParameter);
        candidateKeyset.Name.Should().Be("@page_document_ids");
        candidateKeyset.Value.Should().Be(DBNull.Value);
        candidateParameter.NpgsqlDbType.Should().Be(_bigintArray);

        hydrationNames[..^1].Should().Equal(candidateNames[..^1]);
    }

    [Test]
    public void It_keeps_the_field_name_for_partition_boundary_planning()
    {
        new RelationalQueryPageKeysetPlanner(SqlDialect.Pgsql)
            .TryPlanCandidates(
                CreateRootTable(),
                CreatePreprocessingResult([ReservedName]),
                out var unpaged,
                out _
            )
            .Should()
            .BeTrue();

        FilterParameterNames(unpaged!.Plan).Should().Equal(ReservedName);
        unpaged.ParameterValues.Should().ContainKey(ReservedName);
    }

    [Test]
    public void It_does_not_reserve_the_name_on_sql_server()
    {
        var keyset = new RelationalQueryPageKeysetPlanner(SqlDialect.Mssql).Plan(
            CreateRootTable(),
            CreatePreprocessingResult([ReservedName]),
            _traditional
        );

        FilterParameterNames(keyset.Plan).Should().Equal(ReservedName);

        // The field binds its own name, once; SQL Server adds no page keyset array.
        RelationalDocumentStoreRepository
            .BuildQueryCandidateSelectionParameters(keyset, SqlDialect.Mssql)
            .Select(static parameter => parameter.Name)
            .Where(static name => name.StartsWith("@page_document_ids", StringComparison.OrdinalIgnoreCase))
            .Should()
            .Equal($"@{ReservedName}");
    }

    private static PageKeysetSpec.Query PlanPgsql(IReadOnlyList<string> queryFieldNames) =>
        new RelationalQueryPageKeysetPlanner(SqlDialect.Pgsql).Plan(
            CreateRootTable(),
            CreatePreprocessingResult(queryFieldNames),
            _traditional
        );

    private static RelationalQueryPreprocessingResult CreatePreprocessingResult(
        IReadOnlyList<string> queryFieldNames
    ) =>
        new(
            new RelationalQueryPreprocessingOutcome.Continue(),
            [
                .. queryFieldNames.Select(
                    (queryFieldName, index) =>
                        new PreprocessedRelationalQueryElement(
                            new QueryElement(
                                queryFieldName,
                                [new JsonPath($"$.field{index}")],
                                $"{456 + index}",
                                "number"
                            ),
                            new SupportedRelationalQueryField(
                                queryFieldName,
                                new RelationalQueryFieldPath(
                                    new JsonPathExpression($"$.field{index}", []),
                                    "number"
                                ),
                                new RelationalQueryFieldTarget.RootColumn(new DbColumnName($"Field{index}"))
                            ),
                            new PreprocessedRelationalQueryValue.Raw($"{456 + index}")
                        )
                ),
            ]
        );

    private static IReadOnlyList<string> FilterParameterNames(PageDocumentIdSqlPlan plan) =>
        [
            .. plan
                .PageParametersInOrder.Where(static parameter =>
                    parameter.Role is QuerySqlParameterRole.Filter
                )
                .Select(static parameter => parameter.ParameterName),
        ];

    private static DbTableModel CreateRootTable() =>
        new(
            new DbTableName(new DbSchemaName("edfi"), "AcademicWeek"),
            new JsonPathExpression("$", []),
            new TableKey(
                "PK_AcademicWeek",
                [new DbKeyColumn(new DbColumnName("DocumentId"), ColumnKind.ParentKeyPart)]
            ),
            [
                new DbColumnModel(
                    new DbColumnName("DocumentId"),
                    ColumnKind.ParentKeyPart,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null,
                    new ColumnStorage.Stored()
                ),
                .. Enumerable
                    .Range(0, 2)
                    .Select(static index => new DbColumnModel(
                        new DbColumnName($"Field{index}"),
                        ColumnKind.Scalar,
                        new RelationalScalarType(ScalarKind.Int32),
                        IsNullable: false,
                        SourceJsonPath: null,
                        TargetResource: null,
                        new ColumnStorage.Stored()
                    )),
            ],
            []
        );
}

/// <summary>
/// A query plan built without the paged planner can still bind a parameter named like the PostgreSQL page
/// keyset array, in its page or its total-count inventory. Both PostgreSQL binders refuse such a plan
/// before they bind any planned parameter, rather than bind two parameters under one name.
/// </summary>
[TestFixture]
[Parallelizable]
public class Given_A_Directly_Supplied_Pgsql_Query_Plan_That_Binds_The_Page_Keyset_Array_Name
{
    private static readonly object[] _collidingPlans =
    [
        new TestCaseData(PageCollision(), "page_document_ids").SetName("{m}(page)"),
        new TestCaseData(MixedCaseCountOnlyCollision(), "Page_Document_IDS").SetName("{m}(count only)"),
    ];

    [TestCaseSource(nameof(_collidingPlans))]
    public void It_rejects_hydration_binding_and_leaves_the_command_parameters_intact(
        PageKeysetSpec.Query plan,
        string collidingName
    )
    {
        using var command = new NpgsqlCommand();
        var sentinel = command.Parameters.AddWithValue("@sentinel", 1);

        var act = () => HydrationBatchBuilder.AddParameters(command, plan);

        act.Should().Throw<InvalidOperationException>().WithMessage($"*'{collidingName}'*");
        command.Parameters.Should().ContainSingle().Which.Should().BeSameAs(sentinel);
    }

    [TestCaseSource(nameof(_collidingPlans))]
    public void It_rejects_candidate_binding_before_returning_bindings(
        PageKeysetSpec.Query plan,
        string collidingName
    )
    {
        var act = () =>
            RelationalDocumentStoreRepository.BuildQueryCandidateSelectionParameters(plan, SqlDialect.Pgsql);

        act.Should().Throw<InvalidOperationException>().WithMessage($"*'{collidingName}'*");
    }

    /// <summary>
    /// A page filter named exactly like the array, with no total count.
    /// </summary>
    private static PageKeysetSpec.Query PageCollision() =>
        new(
            new PageDocumentIdSqlPlan(
                PageDocumentIdSql: "SELECT r.\"DocumentId\" FROM \"edfi\".\"AcademicWeek\" r "
                    + "WHERE r.\"Field0\" = @page_document_ids "
                    + "ORDER BY r.\"DocumentId\" LIMIT @limit OFFSET @offset",
                TotalCountSql: null,
                PageParametersInOrder:
                [
                    new QuerySqlParameter(QuerySqlParameterRole.Filter, "page_document_ids"),
                    new QuerySqlParameter(QuerySqlParameterRole.Offset, "offset"),
                    new QuerySqlParameter(QuerySqlParameterRole.Limit, "limit"),
                ],
                TotalCountParametersInOrder: null
            ),
            new Dictionary<string, object?>
            {
                ["page_document_ids"] = 456L,
                ["offset"] = 0L,
                ["limit"] = 25L,
            },
            PageOrderingMode.DocumentId
        );

    /// <summary>
    /// A case variant of the array's name that only the total-count inventory binds.
    /// </summary>
    private static PageKeysetSpec.Query MixedCaseCountOnlyCollision() =>
        new(
            new PageDocumentIdSqlPlan(
                PageDocumentIdSql: "SELECT r.\"DocumentId\" FROM \"edfi\".\"AcademicWeek\" r "
                    + "WHERE r.\"Field0\" = @field0 "
                    + "ORDER BY r.\"DocumentId\" LIMIT @limit OFFSET @offset",
                TotalCountSql: "SELECT COUNT(1) FROM \"edfi\".\"AcademicWeek\" r "
                    + "WHERE r.\"Field0\" = @field0 AND r.\"Field1\" = @Page_Document_IDS",
                PageParametersInOrder:
                [
                    new QuerySqlParameter(QuerySqlParameterRole.Filter, "field0"),
                    new QuerySqlParameter(QuerySqlParameterRole.Offset, "offset"),
                    new QuerySqlParameter(QuerySqlParameterRole.Limit, "limit"),
                ],
                TotalCountParametersInOrder:
                [
                    new QuerySqlParameter(QuerySqlParameterRole.Filter, "field0"),
                    new QuerySqlParameter(QuerySqlParameterRole.Filter, "Page_Document_IDS"),
                ]
            ),
            new Dictionary<string, object?>
            {
                ["field0"] = 456L,
                ["Page_Document_IDS"] = 457L,
                ["offset"] = 0L,
                ["limit"] = 25L,
            },
            PageOrderingMode.DocumentId
        );
}
