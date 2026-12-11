// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Core.External.Model;
using FakeItEasy;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

public partial class Given_RelationalDocumentStoreRepositoryTests
{
    /// <summary>
    /// On SQL Server a query field planned as <c>@page_keyset</c> moves to <c>@page_keyset_2</c> in the
    /// candidate command only. When the selected candidate page then fails validation, the no-cache rerun
    /// hydrates the planned query with the field's own name, never the candidate command's copy.
    /// </summary>
    [Test]
    public async Task It_reruns_the_no_cache_query_with_the_planned_parameter_name_after_the_candidate_command_moved_it()
    {
        const string CollidingField = "page_keyset";
        var selectedDocumentUuid = new DocumentUuid(Guid.Parse("dddddddd-1111-2222-3333-eeeeeeeeeeee"));
        var rerunDocumentUuid = new DocumentUuid(Guid.Parse("ffffffff-1111-2222-3333-eeeeeeeeeeee"));
        var selectedContentLastModifiedAt = new DateTimeOffset(2026, 6, 2, 9, 0, 0, TimeSpan.Zero);
        var mappingSet = CreateQuerySupportedMappingSet(
            CreateSupportedMappingSet(_schoolResourceInfo, SqlDialect.Mssql),
            _schoolResourceInfo,
            CreateSupportedQueryField(
                CollidingField,
                "$.name",
                "string",
                new RelationalQueryFieldTarget.RootColumn(new DbColumnName("Name"))
            )
        );
        var resource = new QualifiedResourceName("Ed-Fi", "School");
        var readPlan = mappingSet.ReadPlansByResource[resource];
        var resourceKeyId = mappingSet.ResourceKeyIdByResource[resource];
        var queryRequest = CreateQueryRequest(
            mappingSet,
            [CreateQueryElement(CollidingField, "$.name", "Lincoln High", "string")],
            totalCount: true
        );
        var selectedFallbackHydratedPage = new HydratedPage(
            null,
            [
                CreateDocumentMetadataRow(
                    selectedDocumentUuid,
                    345L,
                    92L,
                    selectedContentLastModifiedAt,
                    resourceKeyId
                ),
            ],
            [
                new HydratedTableRows(
                    readPlan.Model.Root,
                    [
                        [345L, "Drifted selected row"],
                    ]
                ),
            ],
            []
        );
        var rerunHydratedPage = new HydratedPage(
            9,
            [CreateDocumentMetadataRow(rerunDocumentUuid, 999L, 105L, resourceKeyId: resourceKeyId)],
            [
                new HydratedTableRows(
                    readPlan.Model.Root,
                    [
                        [999L, "No-cache rerun row"],
                    ]
                ),
            ],
            []
        );
        List<RelationalCommand> candidateCommands = [];
        List<PageKeysetSpec> hydratedKeysets = [];

        UseReadAccelerationCoordinator(new RecordingReadAccelerationCoordinator());

        A.CallTo(() =>
                _commandExecutor.ExecuteReaderAsync(
                    A<RelationalCommand>._,
                    A<
                        Func<
                            IRelationalCommandReader,
                            CancellationToken,
                            Task<DocumentCacheReadAccelerationCandidatePage>
                        >
                    >._,
                    A<CancellationToken>._
                )
            )
            .ReturnsLazily(
                (
                    RelationalCommand command,
                    Func<
                        IRelationalCommandReader,
                        CancellationToken,
                        Task<DocumentCacheReadAccelerationCandidatePage>
                    > readAsync,
                    CancellationToken cancellationToken
                ) =>
                {
                    candidateCommands.Add(command);

                    return readAsync(
                        new InMemoryRelationalCommandReader([
                            InMemoryRelationalResultSet.Create(
                                RelationalAccessTestData.CreateRow(("DocumentId", 345L))
                            ),
                            InMemoryRelationalResultSet.Create(
                                RelationalAccessTestData.CreateRow(("TotalCount", 7L))
                            ),
                            InMemoryRelationalResultSet.Create(
                                RelationalAccessTestData.CreateRow(
                                    ("DocumentId", 345L),
                                    ("DocumentUuid", selectedDocumentUuid.Value),
                                    ("ContentVersion", 91L),
                                    ("ContentLastModifiedAt", selectedContentLastModifiedAt)
                                )
                            ),
                        ]),
                        cancellationToken
                    );
                }
            );
        A.CallTo(() =>
                _documentHydrator.HydrateAsync(
                    readPlan,
                    A<PageKeysetSpec>._,
                    A<HydrationExecutionOptions>._,
                    A<CancellationToken>._
                )
            )
            .Invokes(call => hydratedKeysets.Add(call.GetArgument<PageKeysetSpec>(1)!))
            .ReturnsLazily(
                (
                    ResourceReadPlan _,
                    PageKeysetSpec keyset,
                    HydrationExecutionOptions _,
                    CancellationToken _
                ) => keyset is PageKeysetSpec.SelectedPage ? selectedFallbackHydratedPage : rerunHydratedPage
            );
        A.CallTo(() => _readMaterializer.MaterializePage(A<RelationalReadPageMaterializationRequest>._))
            .Returns([
                new MaterializedDocument(
                    rerunHydratedPage.DocumentMetadata[0],
                    JsonNode.Parse($$"""{"id":"{{rerunDocumentUuid.Value}}"}""")!
                ),
            ]);

        var result = await _sut.QueryDocuments(queryRequest);

        result.Should().BeOfType<QueryResult.QuerySuccess>();

        var candidateCommand = candidateCommands.Should().ContainSingle().Subject;
        candidateCommand
            .Parameters.Select(static parameter => parameter.Name)
            .Should()
            .Contain("@page_keyset_2")
            .And.NotContain("@page_keyset");
        candidateCommand.CommandText.Should().Contain("DECLARE @page_keyset nvarchar(max);");

        hydratedKeysets.Should().HaveCount(2);
        hydratedKeysets[0].Should().BeOfType<PageKeysetSpec.SelectedPage>();
        var rerunKeyset = hydratedKeysets[1].Should().BeOfType<PageKeysetSpec.Query>().Subject;
        rerunKeyset
            .Plan.PageParametersInOrder.Where(static parameter =>
                parameter.Role is QuerySqlParameterRole.Filter
            )
            .Select(static parameter => parameter.ParameterName)
            .Should()
            .Equal(CollidingField);
        rerunKeyset.ParameterValues.Should().ContainKey(CollidingField).And.NotContainKey("page_keyset_2");
        rerunKeyset.Plan.PageDocumentIdSql.Should().Contain("@page_keyset").And.NotContain("@page_keyset_2");
    }
}
