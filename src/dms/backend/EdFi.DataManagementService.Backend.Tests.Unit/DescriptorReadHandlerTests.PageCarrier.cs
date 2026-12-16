// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Core.External.Model;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Npgsql;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

// A descriptor page is selected once per attempt into a carrier, a transaction-local setting on
// PostgreSQL and a JSON batch variable on SQL Server. The boundary and the three acquisition
// statements read that carrier; no page table is created or filled.
public partial class Given_DescriptorReadHandler
{
    private const string CarrierBoundaryMarker = "-- Descriptor page selection boundary";
    private const string CarrierLeadingMarker = "-- Descriptor acquisition: leading document versions";
    private const string CarrierOwnerMarker = "-- Descriptor acquisition: owner rows";
    private const string CarrierTrailingMarker = "-- Descriptor acquisition: trailing document versions";

    [Test]
    public async Task It_selects_the_descriptor_page_once_into_a_carrier_that_the_boundary_and_acquisitions_read(
        [Values(SqlDialect.Pgsql, SqlDialect.Mssql)] SqlDialect dialect,
        [Values("page", "page-candidate")] string path,
        [Values("non-empty", "empty", "zero-limit", "content-version")] string shape
    )
    {
        IReadOnlyDictionary<string, object?>[] rows = shape is "non-empty" or "content-version"
            ?
            [
                CreateDescriptorRow(Guid.NewGuid(), documentId: 101L, contentVersion: 50L),
                CreateDescriptorRow(Guid.NewGuid(), documentId: 102L, contentVersion: 40L),
            ]
            : [];
        var request = CreateQueryRequest(
            dialect,
            totalCount: true,
            limit: shape == "zero-limit" ? 0 : 25,
            pageOrderingMode: shape == "content-version"
                ? PageOrderingMode.ContentVersion
                : PageOrderingMode.DocumentId
        );

        var (executor, _, _) = await ReadDescriptorPageThroughCarrierAsync(
            dialect,
            path,
            request,
            totalCount: true,
            rows
        );

        executor.Commands.Should().HaveCount(path == "page" ? 1 : 2);
        if (path == "page-candidate")
        {
            OwnerRowsSql(executor.Commands[0].CommandText).Should().NotContain("ShortDescription");
        }
        OwnerRowsSql(executor.Commands[^1].CommandText).Should().Contain("ShortDescription");
        foreach (var command in executor.Commands)
        {
            AssertSelectedOnceIntoTheCarrier(command.CommandText, dialect, zeroLimit: shape == "zero-limit");
        }
    }

    // The highest selected ContentVersion is not on the highest selected DocumentId, so a boundary
    // computed over the wrong column answers 102 instead of 50.
    [Test]
    public async Task It_reports_the_highest_selected_content_version_as_the_anchor_of_an_anchored_descriptor_page(
        [Values(SqlDialect.Pgsql, SqlDialect.Mssql)] SqlDialect dialect,
        [Values("page", "page-candidate")] string path
    )
    {
        IReadOnlyDictionary<string, object?>[] rows =
        [
            CreateDescriptorRow(Guid.NewGuid(), documentId: 101L, contentVersion: 50L),
            CreateDescriptorRow(Guid.NewGuid(), documentId: 102L, contentVersion: 40L),
        ];
        var request = CreateQueryRequest(dialect, pageOrderingMode: PageOrderingMode.ContentVersion);

        var (_, result, candidatePage) = await ReadDescriptorPageThroughCarrierAsync(
            dialect,
            path,
            request,
            totalCount: false,
            rows
        );

        result.Should().BeOfType<QueryResult.QuerySuccess>().Which.HighestSelectedAnchor.Should().Be(50L);
        if (path == "page-candidate")
        {
            candidatePage.Should().NotBeNull();
            candidatePage!.HighestSelectedAnchor.Should().Be(50L);
        }
    }

    // The carrier is the batch's own state, not a bound value: the command binds exactly what the
    // planned query's binder returns, in its order and with its provider configuration. Cursor pages
    // never take the candidate path, so the candidate projection's anchored request is an anchored
    // offset page; the full-row projection's is an anchored cursor page.
    [Test]
    public async Task It_binds_exactly_the_planned_descriptor_query_parameters(
        [Values(SqlDialect.Pgsql, SqlDialect.Mssql)] SqlDialect dialect,
        [Values("page", "page-candidate")] string path,
        [Values("filtered-offset-with-count", "anchored")] string requestShape
    )
    {
        bool anchored = requestShape == "anchored";
        CollectionPaging? anchoredPaging =
            path == "page" ? new CollectionPaging.Cursor(new CursorRange(10, 2509), new PageSize(100)) : null;
        var request = anchored
            ? CreateQueryRequest(
                dialect,
                paging: anchoredPaging,
                pageOrderingMode: PageOrderingMode.ContentVersion
            )
            : CreateQueryRequest(
                dialect,
                queryElements:
                [
                    CreateQueryElement(
                        "namespace",
                        "$.namespace",
                        "uri://ed-fi.org/SchoolTypeDescriptor",
                        "string"
                    ),
                ],
                totalCount: true,
                limit: 2,
                offset: 1
            );
        var plannedQuery = new DescriptorQueryPageKeysetPlanner(dialect).Plan(
            request.MappingSet,
            request.Resource,
            DescriptorQueryRequestPreprocessor.Preprocess(
                request.MappingSet,
                request.Resource,
                request.QueryElements
            ),
            request.Paging,
            changeVersionRange: request.ChangeVersionRange,
            orderingMode: request.PageOrderingMode
        );
        var expected = PlannedQueryParameterBinder.BindParameters(
            plannedQuery.Plan,
            plannedQuery.ParameterValues,
            "Descriptor query keyset",
            "Descriptor query keyset parameter",
            "Unsupported descriptor query parameter binding kind."
        );

        var (executor, _, _) = await ReadDescriptorPageThroughCarrierAsync(
            dialect,
            path,
            request,
            totalCount: !anchored,
            [CreateDescriptorRow(Guid.NewGuid(), documentId: 101L, contentVersion: 50L)]
        );

        expected.Should().NotBeEmpty();
        executor.Commands.Should().HaveCount(path == "page" ? 1 : 2);
        foreach (var command in executor.Commands)
        {
            var actual = command.Parameters;
            actual
                .Select(parameter => parameter.Name)
                .Should()
                .Equal(expected.Select(binding => binding.Name));
            actual
                .Select(parameter => parameter.Value)
                .Should()
                .Equal(expected.Select(binding => binding.Value));
            for (int index = 0; index < actual.Count; index++)
            {
                DescribeProviderParameter(dialect, actual[index].Value, actual[index].ConfigureParameter)
                    .Should()
                    .Be(
                        DescribeProviderParameter(
                            dialect,
                            expected[index].Value,
                            expected[index].ConfigureParameter
                        ),
                        $"parameter {actual[index].Name} keeps the binder's provider configuration"
                    );
            }
            actual
                .Should()
                .NotContain(parameter =>
                    parameter.Name.Contains(
                        KeysetTableConventions.MssqlCarrierVariableName,
                        StringComparison.OrdinalIgnoreCase
                    )
                    || parameter.Name.Contains(
                        KeysetTableConventions.PgsqlDocumentIdsParameterName,
                        StringComparison.OrdinalIgnoreCase
                    )
                );
        }
    }

    private static async Task<(
        DescriptorReadCommandExecutor Executor,
        QueryResult Result,
        DocumentCacheReadAccelerationCandidatePage? CandidatePage
    )> ReadDescriptorPageThroughCarrierAsync(
        SqlDialect dialect,
        string path,
        DescriptorQueryRequest request,
        bool totalCount,
        IReadOnlyDictionary<string, object?>[] rows
    )
    {
        InMemoryRelationalCommandExecution Execution() =>
            new(
                totalCount
                    ?
                    [
                        InMemoryRelationalResultSet.Create(
                            RelationalAccessTestData.CreateRow(("TotalCount", (long)rows.Length))
                        ),
                        InMemoryRelationalResultSet.Create(rows),
                    ]
                    : [InMemoryRelationalResultSet.Create(rows)]
            );

        var executor = new DescriptorReadCommandExecutor(
            path == "page" ? [Execution()] : [Execution(), Execution()],
            dialect
        );
        // The candidate path selects with the candidate projection, then reads the same request through
        // the full-row page, so one request runs both projections. The selection outcome is captured and
        // asserted after the request, so a failed selection cannot hide behind the full-row result.
        DocumentCacheReadAccelerationQuerySelectionResult? selection = null;
        var coordinator = A.Fake<IDocumentCacheReadAccelerationCoordinator>();
        A.CallTo(() =>
                coordinator.QueryAsync(A<DocumentCacheReadAccelerationQueryRequest>._, A<CancellationToken>._)
            )
            .ReturnsLazily(
                async (DocumentCacheReadAccelerationQueryRequest query, CancellationToken ct) =>
                {
                    if (path == "page-candidate")
                    {
                        selection = await query.SelectAuthorizedCandidatePage(ct);
                    }
                    return await query.RelationalFallback(ct);
                }
            );

        var result = await CreateHandler(executor, coordinator).HandleQueryAsync(request);

        long? expectedTotalCount = totalCount ? rows.Length : null;
        DocumentCacheReadAccelerationCandidatePage? candidatePage = null;
        if (path == "page-candidate")
        {
            selection.Should().NotBeNull("the candidate path selects before it falls back");
            if (rows.Length == 0)
            {
                // An empty selection is answered by the candidate path itself, with no page to hydrate.
                var empty = selection
                    .Should()
                    .BeOfType<DocumentCacheReadAccelerationQuerySelectionResult.Complete>()
                    .Which.Result.Should()
                    .BeOfType<QueryResult.QuerySuccess>()
                    .Subject;
                empty.EdfiDocs.Should().BeEmpty();
                empty.TotalCount.Should().Be((int?)expectedTotalCount);
            }
            else
            {
                candidatePage = selection
                    .Should()
                    .BeOfType<DocumentCacheReadAccelerationQuerySelectionResult.CandidatePage>()
                    .Subject.AuthorizedCandidatePage;
                candidatePage.Candidates.Should().HaveCount(rows.Length);
                candidatePage.TotalCount.Should().Be(expectedTotalCount);
            }
        }

        var success = result.Should().BeOfType<QueryResult.QuerySuccess>().Subject;
        success.EdfiDocs.Should().HaveCount(rows.Length);
        success.TotalCount.Should().Be((int?)expectedTotalCount);
        return (executor, result, candidatePage);
    }

    private static void AssertSelectedOnceIntoTheCarrier(string sql, SqlDialect dialect, bool zeroLimit)
    {
        string selectingFragment = SelectingStatementFragment(dialect);
        string carrierRead =
            dialect is SqlDialect.Pgsql
                ? $"current_setting('{KeysetTableConventions.PgsqlCarrierSettingName}', true)"
                : $"OPENJSON(@{KeysetTableConventions.MssqlCarrierVariableName})";

        int selecting = RequiredIndex(sql, selectingFragment);
        int count = RequiredIndex(sql, "COUNT(");
        int boundary = RequiredIndex(sql, CarrierBoundaryMarker);
        int leading = RequiredIndex(sql, CarrierLeadingMarker);
        int owner = RequiredIndex(sql, CarrierOwnerMarker);
        int trailing = RequiredIndex(sql, CarrierTrailingMarker);

        // PostgreSQL counts first, then selects in the boundary statement; SQL Server fills its
        // variable first. Either way the carrier is set before the leading fence reads it.
        int[] order =
            dialect is SqlDialect.Pgsql
                ? [count, boundary, selecting, leading, owner, trailing]
                : [selecting, count, boundary, leading, owner, trailing];
        order.Should().BeInAscendingOrder();
        order.Should().OnlyHaveUniqueItems();
        if (dialect is SqlDialect.Mssql)
        {
            string declare = $"DECLARE @{KeysetTableConventions.MssqlCarrierVariableName} nvarchar(max);";
            Occurrences(sql, declare).Should().Be(1);
            RequiredIndex(sql, declare).Should().BeLessThan(selecting);
        }

        Occurrences(sql, "WITH page_ids AS (").Should().Be(1);
        Occurrences(sql, selectingFragment).Should().Be(1);
        if (zeroLimit)
        {
            Occurrences(sql, "WHERE 1 = 0").Should().Be(1);
            sql.Should().NotContain(PageSelectionPagingFragment(dialect));
        }
        else
        {
            Occurrences(sql, PageSelectionPagingFragment(dialect)).Should().Be(1);
        }

        Occurrences(sql, carrierRead).Should().Be(dialect is SqlDialect.Pgsql ? 3 : 4);
        Occurrences(sql[leading..owner], carrierRead).Should().Be(1);
        Occurrences(sql[owner..trailing], carrierRead).Should().Be(1);
        Occurrences(sql[trailing..], carrierRead).Should().Be(1);
        if (dialect is SqlDialect.Mssql)
        {
            Occurrences(sql[boundary..leading], carrierRead).Should().Be(1);
        }

        sql.Should().NotContainAny("descriptor_page", "CREATE", "DROP", "INSERT", "ANALYZE");
    }

    private static string OwnerRowsSql(string sql) =>
        sql[RequiredIndex(sql, CarrierOwnerMarker)..RequiredIndex(sql, CarrierTrailingMarker)];

    private static int RequiredIndex(string sql, string fragment)
    {
        int index = sql.IndexOf(fragment, StringComparison.Ordinal);
        index.Should().BeGreaterThanOrEqualTo(0, $"the batch contains '{fragment}'");
        return index;
    }

    private static int Occurrences(string text, string fragment)
    {
        int count = 0;
        for (
            int index = text.IndexOf(fragment, StringComparison.Ordinal);
            index >= 0;
            index = text.IndexOf(fragment, index + fragment.Length, StringComparison.Ordinal)
        )
        {
            count++;
        }
        return count;
    }

    private static (string DbType, string ProviderType, int Size) DescribeProviderParameter(
        SqlDialect dialect,
        object? value,
        Action<DbParameter>? configure
    )
    {
        if (dialect is SqlDialect.Pgsql)
        {
            var parameter = new NpgsqlParameter { Value = value ?? DBNull.Value };
            configure?.Invoke(parameter);
            return (parameter.DbType.ToString(), parameter.NpgsqlDbType.ToString(), parameter.Size);
        }

        var sqlParameter = new SqlParameter { Value = value ?? DBNull.Value };
        configure?.Invoke(sqlParameter);
        return (sqlParameter.DbType.ToString(), sqlParameter.SqlDbType.ToString(), sqlParameter.Size);
    }
}
