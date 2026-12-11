// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.ObjectModel;
using System.Data;
using System.Text.RegularExpressions;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Core.External.Model;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

/// <summary>
/// The SQL Server candidate-metadata batch declares its JSON page carrier <c>@page_keyset</c>, so a query
/// field whose planned parameter has that name (in any case) moves to the first free
/// <c>page_keyset_&lt;n&gt;</c> in the candidate command only. The planned query, which the hydration batch
/// and every fallback keep using, is untouched.
/// </summary>
[TestFixture]
[Parallelizable]
public class Given_A_Sql_Server_Candidate_Command_With_A_Query_Field_Named_Like_The_Json_Carrier
{
    private const string Carrier = KeysetTableConventions.MssqlCarrierVariableName;
    private const string StructuredTypeName = "dms.BigIntTable";

    private static readonly Regex _carrierToken = new(
        "@page_keyset(?![A-Za-z0-9_])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

    private static readonly ResourceReadPlan _mssqlReadPlan = HydrationTestHelper.BuildSchoolReadPlan(
        "edfi",
        SqlDialect.Mssql
    );

    private static readonly CollectionPaging _traditional = new CollectionPaging.Traditional(
        new PaginationParameters(Limit: 25, Offset: 0, TotalCount: true, MaximumPageSize: 500)
    );

    [Test]
    public void It_binds_the_colliding_field_as_page_keyset_2_in_the_candidate_command()
    {
        var plannedQuery = Plan(SqlDialect.Mssql, [Carrier]);

        var command = RelationalDocumentStoreRepository.BuildQueryCandidateSelectionCommand(
            SqlDialect.Mssql,
            _mssqlReadPlan,
            plannedQuery
        );

        string[] names = [.. command.Parameters.Select(static parameter => parameter.Name)];
        names.Should().OnlyHaveUniqueItems(static name => name.ToUpperInvariant());
        names.Should().ContainSingle(static name => name == "@page_keyset_2");
        names.Should().NotContain(static name => _carrierToken.IsMatch(name));
        command
            .Parameters.Single(static parameter => parameter.Name == "@page_keyset_2")
            .Value.Should()
            .Be(plannedQuery.ParameterValues[Carrier]);

        // Every executed token is either a bound parameter or the carrier, which is declared exactly once.
        RelationalParameterTokenRewriter
            .CollectParameterNames(command.CommandText, SqlDialect.Mssql)
            .Should()
            .BeEquivalentTo([Carrier, .. names.Select(RelationalParameterTokenRewriter.BareName)]);
        CountOf(command.CommandText, "DECLARE @page_keyset nvarchar(max);").Should().Be(1);
        CountOf(command.CommandText, "@page_keyset_2")
            .Should()
            .Be(2, "the page and count SQL each filter once");
    }

    [Test]
    public void It_moves_a_collision_chain_past_every_taken_name()
    {
        var plannedQuery = Plan(SqlDialect.Mssql, [Carrier, $"{Carrier}_2"]);
        var plannedNames = FilterNames(plannedQuery.Plan);

        var moved = QueryCandidateCarrierParameterRemap.MoveOffCarrier(plannedQuery, Carrier);

        plannedNames.Should().BeEquivalentTo(Carrier, $"{Carrier}_2");
        FilterNames(moved.Plan)
            .Should()
            .Equal(plannedNames.Select(static name => name == Carrier ? $"{Carrier}_3" : name));
        _carrierToken.IsMatch(moved.Plan.PageDocumentIdSql).Should().BeFalse();
        moved.ParameterValues.Should().ContainKeys($"{Carrier}_2", $"{Carrier}_3");
        moved.ParameterValues.Should().NotContainKey(Carrier);
    }

    [TestCase("Page_Keyset")]
    [TestCase("PAGE_KEYSET")]
    public void It_treats_a_case_variant_as_a_collision(string fieldName)
    {
        var plannedQuery = Plan(SqlDialect.Mssql, [fieldName]);

        var moved = QueryCandidateCarrierParameterRemap.MoveOffCarrier(plannedQuery, Carrier);

        // The planner camel-cases a field name, so the planned name differs from the carrier only in case.
        var plannedName = FilterNames(plannedQuery.Plan).Should().ContainSingle().Subject;
        plannedName.Should().BeEquivalentTo(Carrier).And.NotBe(Carrier);
        FilterNames(moved.Plan).Should().Equal($"{Carrier}_2");
        _carrierToken.IsMatch(moved.Plan.PageDocumentIdSql).Should().BeFalse();
        _carrierToken.IsMatch(moved.Plan.TotalCountSql!).Should().BeFalse();
        moved.ParameterValues.Should().ContainKey($"{Carrier}_2");
        moved.ParameterValues.Keys.Should().NotContain(plannedName);
    }

    [Test]
    public void It_rewrites_the_collider_inside_the_total_count_sql()
    {
        var plannedQuery = Plan(SqlDialect.Mssql, [Carrier]);

        var moved = QueryCandidateCarrierParameterRemap.MoveOffCarrier(plannedQuery, Carrier);

        _carrierToken.IsMatch(plannedQuery.Plan.TotalCountSql!).Should().BeTrue();
        moved.Plan.TotalCountSql.Should().Contain("@page_keyset_2");
        _carrierToken.IsMatch(moved.Plan.TotalCountSql!).Should().BeFalse();
        moved
            .Plan.TotalCountParametersInOrder!.Value.Select(static parameter => parameter.ParameterName)
            .Should()
            .Equal($"{Carrier}_2");
    }

    [Test]
    public void It_remaps_a_structured_authorization_parameter_consistently_and_keeps_its_binding()
    {
        var plannedQuery = StructuredAuthorizationQuery(
            "SELECT r.[DocumentId] FROM [edfi].[School] r WHERE r.[SchoolId] IN (SELECT [Id] FROM @page_keyset)"
        );

        var moved = QueryCandidateCarrierParameterRemap.MoveOffCarrier(plannedQuery, Carrier);

        moved
            .Plan.PageDocumentIdSql.Should()
            .Be(
                "SELECT r.[DocumentId] FROM [edfi].[School] r WHERE r.[SchoolId] IN (SELECT [Id] FROM @page_keyset_2) "
                    + "AND r.[Note] <> '@page_keyset' AND [@page_keyset] = @@ROWCOUNT "
                    + "ORDER BY r.[DocumentId] OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY"
            );
        moved
            .Plan.TotalCountSql.Should()
            .Be(
                "SELECT COUNT(1) FROM [edfi].[School] r WHERE r.[SchoolId] IN (SELECT [Id] FROM @page_keyset_2)"
            );

        moved
            .Plan.PageParametersInOrder.Select(static parameter => (parameter.Role, parameter.ParameterName))
            .Should()
            .Equal(
                (QuerySqlParameterRole.Filter, $"{Carrier}_2"),
                (QuerySqlParameterRole.Offset, "offset"),
                (QuerySqlParameterRole.Limit, "limit")
            );
        moved
            .Plan.PageParametersInOrder[0]
            .Binding.Should()
            .BeSameAs(plannedQuery.Plan.PageParametersInOrder[0].Binding);
        moved
            .Plan.TotalCountParametersInOrder!.Value.Should()
            .ContainSingle()
            .Which.Binding.Should()
            .BeSameAs(plannedQuery.Plan.TotalCountParametersInOrder!.Value[0].Binding);
        moved.ParameterValues[$"{Carrier}_2"].Should().BeSameAs(plannedQuery.ParameterValues[Carrier]);
        moved.OrderingMode.Should().Be(plannedQuery.OrderingMode);

        var structured = BindSqlParameter(moved, $"@{Carrier}_2");
        structured.SqlDbType.Should().Be(SqlDbType.Structured);
        structured.TypeName.Should().Be(StructuredTypeName);

        // The planned query keeps its own names.
        FilterNames(plannedQuery.Plan).Should().Equal(Carrier);
        plannedQuery.ParameterValues.Should().ContainKey(Carrier);
    }

    [Test]
    public void It_throws_when_the_sql_references_a_parameter_the_plan_does_not_declare()
    {
        var plannedQuery = StructuredAuthorizationQuery(
            "SELECT r.[DocumentId] FROM [edfi].[School] r WHERE r.[SchoolId] IN (SELECT [Id] FROM @page_keyset) "
                + "AND r.[SchoolId] <> @undeclared"
        );

        var act = () => QueryCandidateCarrierParameterRemap.MoveOffCarrier(plannedQuery, Carrier);

        act.Should().Throw<InvalidOperationException>().WithMessage("*'@undeclared'*");
    }

    [Test]
    public void It_uses_the_planned_query_unchanged_when_no_name_collides()
    {
        var plannedQuery = Plan(SqlDialect.Mssql, ["schoolId"]);

        var command = RelationalDocumentStoreRepository.BuildQueryCandidateSelectionCommand(
            SqlDialect.Mssql,
            _mssqlReadPlan,
            plannedQuery
        );

        QueryCandidateCarrierParameterRemap
            .MoveOffCarrier(plannedQuery, Carrier)
            .Should()
            .BeSameAs(plannedQuery);
        command
            .Parameters.Select(static parameter => (parameter.Name, parameter.Value))
            .Should()
            .Equal(
                RelationalDocumentStoreRepository
                    .BuildQueryCandidateSelectionParameters(plannedQuery, SqlDialect.Mssql)
                    .Select(static parameter => (parameter.Name, parameter.Value))
            );
        command
            .CommandText.Should()
            .Be(
                HydrationBatchBuilder.BuildCandidateMetadataBatch(
                    _mssqlReadPlan,
                    plannedQuery,
                    SqlDialect.Mssql
                )
            );
    }

    [Test]
    public void It_leaves_the_planned_query_for_hydration_unchanged_after_building_the_candidate_command()
    {
        var plannedQuery = Plan(SqlDialect.Mssql, [Carrier]);
        var hydrationBefore = HydrationBatchBuilder.Build(_mssqlReadPlan, plannedQuery, SqlDialect.Mssql);

        _ = RelationalDocumentStoreRepository.BuildQueryCandidateSelectionCommand(
            SqlDialect.Mssql,
            _mssqlReadPlan,
            plannedQuery
        );

        var hydration = HydrationBatchBuilder.Build(_mssqlReadPlan, plannedQuery, SqlDialect.Mssql);
        using var hydrationCommand = new SqlCommand();
        HydrationBatchBuilder.AddParameters(hydrationCommand, plannedQuery);

        hydration.Should().Be(hydrationBefore);
        hydration.Should().NotContain("DECLARE @page_keyset");
        _carrierToken.Matches(hydration).Count.Should().Be(2, "the field filters the page and the count");
        hydration.Should().NotContain("@page_keyset_2");
        hydrationCommand
            .Parameters.Cast<SqlParameter>()
            .Select(static parameter => parameter.ParameterName)
            .Should()
            .ContainSingle(static name => _carrierToken.IsMatch(name))
            .Which.Should()
            .Be("@page_keyset");
        FilterNames(plannedQuery.Plan).Should().Equal(Carrier);
    }

    [Test]
    public void It_does_not_move_the_field_on_postgresql()
    {
        var pgsqlReadPlan = HydrationTestHelper.BuildSchoolReadPlan("edfi", SqlDialect.Pgsql);
        var plannedQuery = Plan(SqlDialect.Pgsql, [Carrier]);

        var command = RelationalDocumentStoreRepository.BuildQueryCandidateSelectionCommand(
            SqlDialect.Pgsql,
            pgsqlReadPlan,
            plannedQuery
        );

        command
            .Parameters.Select(static parameter => parameter.Name)
            .Should()
            .Contain("@page_keyset")
            .And.NotContain("@page_keyset_2");
        command.CommandText.Should().NotContain("DECLARE");
    }

    /// <summary>
    /// Called directly, without the repository's remap, the builder declares its carrier under the first
    /// name no planned parameter takes, compared case-insensitively, and leaves the caller's field token
    /// and binding as planned.
    /// </summary>
    [TestCase("page_keyset")]
    [TestCase("Page_Keyset")]
    public void It_declares_the_carrier_under_a_free_name_when_the_builder_is_called_directly(
        string fieldName
    )
    {
        var plannedQuery = Plan(SqlDialect.Mssql, [fieldName]);
        var plannedName = FilterNames(plannedQuery.Plan).Should().ContainSingle().Subject;

        var batch = HydrationBatchBuilder.BuildCandidateMetadataBatch(
            _mssqlReadPlan,
            plannedQuery,
            SqlDialect.Mssql
        );

        AssertCarrierReferences(batch, $"{Carrier}_2");
        Regex
            .Count(batch, $"@{plannedName}(?![A-Za-z0-9_])")
            .Should()
            .Be(2, "the field keeps its planned token in the page and the count SQL");
        RelationalParameterTokenRewriter
            .CollectParameterNames(batch, SqlDialect.Mssql)
            .Should()
            .BeEquivalentTo([
                $"{Carrier}_2",
                .. RelationalDocumentStoreRepository
                    .BuildQueryCandidateSelectionParameters(plannedQuery, SqlDialect.Mssql)
                    .Select(static parameter => RelationalParameterTokenRewriter.BareName(parameter.Name)),
            ]);
    }

    [Test]
    public void It_skips_a_carrier_name_that_only_the_total_count_inventory_takes()
    {
        var plannedQuery = new PageKeysetSpec.Query(
            new PageDocumentIdSqlPlan(
                PageDocumentIdSql: "SELECT r.[DocumentId] FROM [edfi].[School] r WHERE r.[SchoolId] = @page_keyset "
                    + "ORDER BY r.[DocumentId] OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY",
                TotalCountSql: "SELECT COUNT(1) FROM [edfi].[School] r WHERE r.[SchoolId] = @page_keyset "
                    + "AND r.[DocumentId] <> @Page_Keyset_2",
                PageParametersInOrder:
                [
                    new QuerySqlParameter(QuerySqlParameterRole.Filter, Carrier),
                    new QuerySqlParameter(QuerySqlParameterRole.Offset, "offset"),
                    new QuerySqlParameter(QuerySqlParameterRole.Limit, "limit"),
                ],
                TotalCountParametersInOrder:
                [
                    new QuerySqlParameter(QuerySqlParameterRole.Filter, Carrier),
                    new QuerySqlParameter(QuerySqlParameterRole.Filter, "Page_Keyset_2"),
                ]
            ),
            new Dictionary<string, object?>
            {
                [Carrier] = 910001L,
                ["Page_Keyset_2"] = 0L,
                ["offset"] = 0L,
                ["limit"] = 25L,
            },
            PageOrderingMode.DocumentId
        );

        var batch = HydrationBatchBuilder.BuildCandidateMetadataBatch(
            _mssqlReadPlan,
            plannedQuery,
            SqlDialect.Mssql
        );

        AssertCarrierReferences(batch, $"{Carrier}_3");
        CountOf(batch, "@Page_Keyset_2").Should().Be(1, "the count SQL keeps its own parameter");
    }

    /// <summary>
    /// A directly supplied plan declares the field once as <c>page_keyset</c> but spells its token
    /// differently in the page and the count SQL. SQL Server resolves both spellings to that one parameter,
    /// so both references move to the same suffixed name.
    /// </summary>
    [Test]
    public void It_moves_every_case_spelling_of_the_colliding_token_to_one_parameter()
    {
        var plannedQuery = new PageKeysetSpec.Query(
            new PageDocumentIdSqlPlan(
                PageDocumentIdSql: "SELECT r.[DocumentId] FROM [edfi].[School] r WHERE r.[SchoolId] = @PAGE_KEYSET "
                    + "ORDER BY r.[DocumentId] OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY",
                TotalCountSql: "SELECT COUNT(1) FROM [edfi].[School] r WHERE r.[SchoolId] = @Page_Keyset",
                PageParametersInOrder:
                [
                    new QuerySqlParameter(QuerySqlParameterRole.Filter, Carrier),
                    new QuerySqlParameter(QuerySqlParameterRole.Offset, "offset"),
                    new QuerySqlParameter(QuerySqlParameterRole.Limit, "limit"),
                ],
                TotalCountParametersInOrder: [new QuerySqlParameter(QuerySqlParameterRole.Filter, Carrier)]
            ),
            new Dictionary<string, object?>
            {
                [Carrier] = 910001L,
                ["offset"] = 0L,
                ["limit"] = 25L,
            },
            PageOrderingMode.DocumentId
        );

        var command = RelationalDocumentStoreRepository.BuildQueryCandidateSelectionCommand(
            SqlDialect.Mssql,
            _mssqlReadPlan,
            plannedQuery
        );

        AssertCarrierReferences(command.CommandText, Carrier);
        Regex
            .Count(command.CommandText, "@page_keyset_2(?![A-Za-z0-9_])", RegexOptions.IgnoreCase)
            .Should()
            .Be(2, "the page and the count SQL each reference the field once");
        CountOf(command.CommandText, "@page_keyset_2").Should().Be(2);
        command
            .Parameters.Select(static parameter => (parameter.Name, parameter.Value))
            .Should()
            .Equal(("@page_keyset_2", 910001L), ("@offset", 0L), ("@limit", 25L));
    }

    /// <summary>
    /// A value key that no inventory declares still occupies its name, so the collider skips it and the
    /// unused value keeps its own key.
    /// </summary>
    [Test]
    public void It_skips_a_suffixed_name_that_only_an_unused_parameter_value_takes()
    {
        var plannedQuery = new PageKeysetSpec.Query(
            new PageDocumentIdSqlPlan(
                PageDocumentIdSql: "SELECT r.[DocumentId] FROM [edfi].[School] r WHERE r.[SchoolId] = @page_keyset "
                    + "ORDER BY r.[DocumentId] OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY",
                TotalCountSql: "SELECT COUNT(1) FROM [edfi].[School] r WHERE r.[SchoolId] = @page_keyset",
                PageParametersInOrder:
                [
                    new QuerySqlParameter(QuerySqlParameterRole.Filter, Carrier),
                    new QuerySqlParameter(QuerySqlParameterRole.Offset, "offset"),
                    new QuerySqlParameter(QuerySqlParameterRole.Limit, "limit"),
                ],
                TotalCountParametersInOrder: [new QuerySqlParameter(QuerySqlParameterRole.Filter, Carrier)]
            ),
            new Dictionary<string, object?>
            {
                [Carrier] = 910001L,
                [$"{Carrier}_2"] = 910002L,
                ["offset"] = 0L,
                ["limit"] = 25L,
            },
            PageOrderingMode.DocumentId
        );
        var plannedPageSql = plannedQuery.Plan.PageDocumentIdSql;
        var plannedTotalCountSql = plannedQuery.Plan.TotalCountSql;

        var moved = QueryCandidateCarrierParameterRemap.MoveOffCarrier(plannedQuery, Carrier);

        moved
            .Plan.PageParametersInOrder.Select(static parameter => (parameter.Role, parameter.ParameterName))
            .Should()
            .Equal(
                (QuerySqlParameterRole.Filter, $"{Carrier}_3"),
                (QuerySqlParameterRole.Offset, "offset"),
                (QuerySqlParameterRole.Limit, "limit")
            );
        moved
            .Plan.TotalCountParametersInOrder!.Value.Select(static parameter => parameter.ParameterName)
            .Should()
            .Equal($"{Carrier}_3");
        moved.Plan.PageDocumentIdSql.Should().Contain("@page_keyset_3 ").And.NotContain("@page_keyset_2");
        moved.Plan.TotalCountSql.Should().EndWith("@page_keyset_3");
        moved.ParameterValues.Should().NotContainKey(Carrier);
        moved.ParameterValues[$"{Carrier}_2"].Should().Be(910002L);
        moved.ParameterValues[$"{Carrier}_3"].Should().Be(910001L);

        // The planned query keeps its own names, SQL and values.
        plannedQuery.Plan.PageDocumentIdSql.Should().Be(plannedPageSql);
        plannedQuery.Plan.TotalCountSql.Should().Be(plannedTotalCountSql);
        FilterNames(plannedQuery.Plan).Should().Equal(Carrier);
        plannedQuery.ParameterValues[Carrier].Should().Be(910001L);
        plannedQuery.ParameterValues[$"{Carrier}_2"].Should().Be(910002L);
    }

    /// <summary>
    /// An ordinal value map holds the required <c>page_keyset</c> beside an unused <c>PAGE_KEYSET</c>. Only
    /// the value the caller's lookup supplies for the collider moves; the unused one keeps its own key.
    /// </summary>
    [Test]
    public void It_moves_only_the_value_that_supplies_the_colliding_filter()
    {
        var plannedQuery = CarrierFilterQuery(
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [Carrier] = 910001L,
                ["PAGE_KEYSET"] = 910777L,
                ["offset"] = 0L,
                ["limit"] = 25L,
            }
        );

        var command = RelationalDocumentStoreRepository.BuildQueryCandidateSelectionCommand(
            SqlDialect.Mssql,
            _mssqlReadPlan,
            plannedQuery
        );
        var moved = QueryCandidateCarrierParameterRemap.MoveOffCarrier(plannedQuery, Carrier);

        command
            .Parameters.Select(static parameter => (parameter.Name, parameter.Value))
            .Should()
            .Equal(("@page_keyset_2", 910001L), ("@offset", 0L), ("@limit", 25L));
        AssertCarrierReferences(command.CommandText, Carrier);
        CountOf(command.CommandText, "@page_keyset_2").Should().Be(2);
        moved.ParameterValues[$"{Carrier}_2"].Should().Be(910001L);
        moved.ParameterValues["PAGE_KEYSET"].Should().Be(910777L, "the unused value keeps its own key");
        moved.ParameterValues.Keys.Should().NotContain(Carrier);
        plannedQuery.ParameterValues[Carrier].Should().Be(910001L);
        plannedQuery.ParameterValues["PAGE_KEYSET"].Should().Be(910777L);
    }

    /// <summary>
    /// A read-only value map over a case-insensitive dictionary supplies <c>OFFSET</c> and <c>LIMIT</c> for
    /// the lowercase names the inventories declare. The remapped command still selects the page, rather
    /// than taking the zero-size path, and binds the caller's values.
    /// </summary>
    [Test]
    public void It_resolves_declared_parameters_through_the_callers_own_lookup()
    {
        var plannedQuery = CarrierFilterQuery(
            new ReadOnlyDictionary<string, object?>(
                new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    [Carrier] = 910001L,
                    ["OFFSET"] = 50L,
                    ["LIMIT"] = 25L,
                }
            )
        );

        var command = RelationalDocumentStoreRepository.BuildQueryCandidateSelectionCommand(
            SqlDialect.Mssql,
            _mssqlReadPlan,
            plannedQuery
        );

        command
            .Parameters.Select(static parameter => (parameter.Name, parameter.Value))
            .Should()
            .Equal(("@page_keyset_2", 910001L), ("@offset", 50L), ("@limit", 25L));
        AssertCarrierReferences(command.CommandText, Carrier);
        command
            .CommandText.Should()
            .Contain("OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY")
            .And.NotContain("WHERE 1 = 0", "a 25-row limit selects the page");
        CountOf(command.CommandText, "@page_keyset_2").Should().Be(2);
    }

    /// <summary>
    /// SQL Server has no dollar-quoted strings, so <c>#$ids$</c> is a temp-table identifier and the filter
    /// after it is executable: it moves off the carrier like any other.
    /// </summary>
    [Test]
    public void It_moves_a_filter_that_follows_a_dollar_identifier()
    {
        var plannedQuery = new PageKeysetSpec.Query(
            new PageDocumentIdSqlPlan(
                PageDocumentIdSql: "SELECT [DocumentId] FROM #$ids$ WHERE Id = @page_keyset "
                    + "ORDER BY [DocumentId] OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY",
                TotalCountSql: null,
                PageParametersInOrder:
                [
                    new QuerySqlParameter(QuerySqlParameterRole.Filter, Carrier),
                    new QuerySqlParameter(QuerySqlParameterRole.Offset, "offset"),
                    new QuerySqlParameter(QuerySqlParameterRole.Limit, "limit"),
                ],
                TotalCountParametersInOrder: null
            ),
            new Dictionary<string, object?>
            {
                [Carrier] = 910001L,
                ["offset"] = 0L,
                ["limit"] = 25L,
            },
            PageOrderingMode.DocumentId
        );

        var command = RelationalDocumentStoreRepository.BuildQueryCandidateSelectionCommand(
            SqlDialect.Mssql,
            _mssqlReadPlan,
            plannedQuery
        );

        command.CommandText.Should().Contain("FROM #$ids$ WHERE Id = @page_keyset_2 ");
        CountOf(command.CommandText, "@page_keyset_2").Should().Be(1);
        command
            .Parameters.Select(static parameter => (parameter.Name, parameter.Value))
            .Should()
            .Equal(("@page_keyset_2", 910001L), ("@offset", 0L), ("@limit", 25L));
        AssertCarrierReferences(command.CommandText, Carrier);
    }

    /// <summary>
    /// The carrier is declared once and referenced exactly by the fill, the selected-key read and the
    /// metadata relation, all under one name.
    /// </summary>
    [Test]
    public void It_refuses_two_conflicting_declarations_named_like_the_carrier()
    {
        // Two declarations, not two spellings of one: the page declares page_keyset and the count declares
        // PAGE_KEYSET, each with its own value. Merging them would filter the count by the page's value.
        var plannedQuery = new PageKeysetSpec.Query(
            new PageDocumentIdSqlPlan(
                PageDocumentIdSql: "SELECT r.[DocumentId] FROM [edfi].[School] r WHERE r.[SchoolId] = @page_keyset "
                    + "ORDER BY r.[DocumentId] OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY",
                TotalCountSql: "SELECT COUNT(1) FROM [edfi].[School] r WHERE r.[SchoolId] = @PAGE_KEYSET",
                PageParametersInOrder:
                [
                    new QuerySqlParameter(QuerySqlParameterRole.Filter, Carrier),
                    new QuerySqlParameter(QuerySqlParameterRole.Offset, "offset"),
                    new QuerySqlParameter(QuerySqlParameterRole.Limit, "limit"),
                ],
                TotalCountParametersInOrder:
                [
                    new QuerySqlParameter(QuerySqlParameterRole.Filter, "PAGE_KEYSET"),
                ]
            ),
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [Carrier] = 910001L,
                ["PAGE_KEYSET"] = 910002L,
                ["offset"] = 0L,
                ["limit"] = 25L,
            },
            PageOrderingMode.DocumentId
        );

        var buildCandidateCommand = () =>
            RelationalDocumentStoreRepository.BuildQueryCandidateSelectionCommand(
                SqlDialect.Mssql,
                _mssqlReadPlan,
                plannedQuery
            );
        var bindPlannedQuery = () =>
            RelationalDocumentStoreRepository.BuildQueryCandidateSelectionParameters(
                plannedQuery,
                SqlDialect.Mssql
            );

        buildCandidateCommand
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*'page_keyset'*'PAGE_KEYSET'*conflict*");
        bindPlannedQuery
            .Should()
            .Throw<InvalidOperationException>("the ordinary binder refuses the same declarations")
            .WithMessage("*'PAGE_KEYSET'*conflicting*");
    }

    /// <summary>
    /// The carrier is declared once and referenced exactly by the fill, the selected-key read and the
    /// metadata relation, all under one name.
    /// </summary>
    private static void AssertCarrierReferences(string batch, string carrierName)
    {
        var carrierToken = new Regex(
            $"@{carrierName}(?![A-Za-z0-9_])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
        );

        batch.Should().StartWith($"DECLARE @{carrierName} nvarchar(max);");
        CountOf(batch, "DECLARE ").Should().Be(1);
        CountOf(batch, $"SELECT @{carrierName} = (SELECT ").Should().Be(1, "the carrier is filled once");
        CountOf(batch, $"OPENJSON(@{carrierName})")
            .Should()
            .Be(2, "the selected keys and the metadata relation read the carrier");
        carrierToken.Count(batch).Should().Be(4, "declare, fill, and two reads");
    }

    /// <summary>
    /// A hand-built plan whose filter is named like the carrier in both the page and the count SQL, over
    /// the caller's own value map.
    /// </summary>
    private static PageKeysetSpec.Query CarrierFilterQuery(
        IReadOnlyDictionary<string, object?> parameterValues
    ) =>
        new(
            new PageDocumentIdSqlPlan(
                PageDocumentIdSql: "SELECT r.[DocumentId] FROM [edfi].[School] r WHERE r.[SchoolId] = @page_keyset "
                    + "ORDER BY r.[DocumentId] OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY",
                TotalCountSql: "SELECT COUNT(1) FROM [edfi].[School] r WHERE r.[SchoolId] = @page_keyset",
                PageParametersInOrder:
                [
                    new QuerySqlParameter(QuerySqlParameterRole.Filter, Carrier),
                    new QuerySqlParameter(QuerySqlParameterRole.Offset, "offset"),
                    new QuerySqlParameter(QuerySqlParameterRole.Limit, "limit"),
                ],
                TotalCountParametersInOrder: [new QuerySqlParameter(QuerySqlParameterRole.Filter, Carrier)]
            ),
            parameterValues,
            PageOrderingMode.DocumentId
        );

    private static PageKeysetSpec.Query Plan(SqlDialect dialect, IReadOnlyList<string> queryFieldNames) =>
        new RelationalQueryPageKeysetPlanner(dialect).Plan(
            (
                dialect is SqlDialect.Mssql
                    ? _mssqlReadPlan
                    : HydrationTestHelper.BuildSchoolReadPlan("edfi", dialect)
            )
                .Model
                .Root,
            CreatePreprocessingResult(queryFieldNames),
            _traditional
        );

    /// <summary>
    /// A hand-built plan whose authorization filter binds a structured parameter named like the carrier in
    /// both the page and the count SQL. The page SQL also names the carrier inside a string literal and a
    /// bracketed identifier, beside a system variable, none of which is a bind marker.
    /// </summary>
    private static PageKeysetSpec.Query StructuredAuthorizationQuery(string pageFilterSql)
    {
        var binding = QuerySqlParameterBinding.CreateMssqlStructured(StructuredTypeName, "Id");

        return new PageKeysetSpec.Query(
            new PageDocumentIdSqlPlan(
                PageDocumentIdSql: pageFilterSql
                    + " AND r.[Note] <> '@page_keyset' AND [@page_keyset] = @@ROWCOUNT "
                    + "ORDER BY r.[DocumentId] OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY",
                TotalCountSql: "SELECT COUNT(1) FROM [edfi].[School] r WHERE r.[SchoolId] IN (SELECT [Id] FROM @page_keyset)",
                PageParametersInOrder:
                [
                    new QuerySqlParameter(QuerySqlParameterRole.Filter, Carrier, binding),
                    new QuerySqlParameter(QuerySqlParameterRole.Offset, "offset"),
                    new QuerySqlParameter(QuerySqlParameterRole.Limit, "limit"),
                ],
                TotalCountParametersInOrder:
                [
                    new QuerySqlParameter(QuerySqlParameterRole.Filter, Carrier, binding),
                ]
            ),
            new Dictionary<string, object?>
            {
                [Carrier] = new List<long> { 255901L, 255902L },
                ["offset"] = 0L,
                ["limit"] = 25L,
            },
            PageOrderingMode.DocumentId
        );
    }

    private static SqlParameter BindSqlParameter(PageKeysetSpec.Query query, string parameterName)
    {
        var relationalParameter = RelationalDocumentStoreRepository
            .BuildQueryCandidateSelectionParameters(query, SqlDialect.Mssql)
            .Single(parameter => parameter.Name == parameterName);
        var parameter = new SqlParameter
        {
            ParameterName = relationalParameter.Name,
            Value = relationalParameter.Value ?? DBNull.Value,
        };
        relationalParameter.ConfigureParameter?.Invoke(parameter);

        return parameter;
    }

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
                                $"{910001 + index}",
                                "number"
                            ),
                            new SupportedRelationalQueryField(
                                queryFieldName,
                                new RelationalQueryFieldPath(
                                    new JsonPathExpression($"$.field{index}", []),
                                    "number"
                                ),
                                // Distinct columns, because the planner rejects two equal predicates.
                                new RelationalQueryFieldTarget.RootColumn(
                                    new DbColumnName(index == 0 ? "SchoolId" : "DocumentId")
                                )
                            ),
                            new PreprocessedRelationalQueryValue.Raw($"{910001 + index}")
                        )
                ),
            ]
        );

    private static IReadOnlyList<string> FilterNames(PageDocumentIdSqlPlan plan) =>
        [
            .. plan
                .PageParametersInOrder.Where(static parameter =>
                    parameter.Role is QuerySqlParameterRole.Filter
                )
                .Select(static parameter => parameter.ParameterName),
        ];

    private static int CountOf(string text, string value) =>
        (text.Length - text.Replace(value, string.Empty, StringComparison.Ordinal).Length) / value.Length;
}
