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
