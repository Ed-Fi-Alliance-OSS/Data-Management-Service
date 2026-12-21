// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Mssql;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using EdFi.DataManagementService.Core.Backend;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Core.External.Model;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Mssql.Tests.Integration;

internal sealed class DescriptorCommandRecorder
{
    private readonly List<string> _commandTexts = [];

    public IReadOnlyList<string> CommandTexts => _commandTexts;

    public void Reset() => _commandTexts.Clear();

    public void Record(RelationalCommand command) => _commandTexts.Add(command.CommandText);
}

/// <summary>
/// Records the descriptor page commands the real provider executor ran, so a test can prove a cursor
/// page cost exactly one command and asked for no count rather than inferring it from a null TotalCount.
/// </summary>
internal sealed class RecordingDescriptorCommandExecutor(
    MssqlRelationalCommandExecutor inner,
    DescriptorCommandRecorder recorder
) : IRelationalCommandExecutor
{
    public SqlDialect Dialect => inner.Dialect;

    public Task<TResult> ExecuteReaderAsync<TResult>(
        RelationalCommand command,
        Func<IRelationalCommandReader, CancellationToken, Task<TResult>> readAsync,
        CancellationToken cancellationToken = default
    )
    {
        recorder.Record(command);
        return inner.ExecuteReaderAsync(command, readAsync, cancellationToken);
    }
}

[TestFixture]
[NonParallelizable]
[Category("DatabaseIntegration")]
[Category("MssqlIntegration")]
[Category(MssqlCiShards.Shard4)]
public class Given_A_Mssql_DescriptorRead_Query_Request
{
    private const string FixtureRelativePath = "src/dms/backend/Fixtures/authoritative/sample";
    private const int MaximumPageSize = 500;
    private const string SharedPagingDescription = "Shared paging count";

    // Custom view-based strategy names follow the {BasisResource}With... convention, so these resolve
    // SchoolTypeDescriptor as the basis resource and bind auth.[{StrategyName}].
    private const string CustomViewStrategyName = "SchoolTypeDescriptorWithCustomViewProviderTest";
    private const string MissingCustomViewStrategyName =
        "SchoolTypeDescriptorWithMissingCustomViewProviderTest";

    private static readonly QualifiedResourceName SchoolTypeDescriptorResource = new(
        "Ed-Fi",
        "SchoolTypeDescriptor"
    );

    private static readonly DescriptorReadSeed AlternativeSeed = new(
        DocumentUuid: new DocumentUuid(Guid.Parse("40000000-0000-0000-0000-000000000201")),
        Namespace: "uri://ed-fi.org/SchoolTypeDescriptor/Alternative",
        CodeValue: "Alternative",
        ShortDescription: "Alternative",
        Description: "Alternative school type",
        EffectiveBeginDate: new DateOnly(2025, 1, 2),
        EffectiveEndDate: new DateOnly(2025, 12, 31)
    );

    private static readonly DescriptorReadSeed MixedCaseSeed = new(
        DocumentUuid: new DocumentUuid(Guid.Parse("40000000-0000-0000-0000-000000000202")),
        Namespace: "uri://ed-fi.org/SchoolTypeDescriptor/MiXeDNamespace",
        CodeValue: "MiXeDCase",
        ShortDescription: "MiXeD Short",
        Description: "MiXeD Description",
        EffectiveBeginDate: new DateOnly(2026, 2, 3),
        EffectiveEndDate: new DateOnly(2026, 8, 4)
    );

    private static readonly DescriptorReadSeed StoredInNamespaceSeed = new(
        DocumentUuid: new DocumentUuid(Guid.Parse("40000000-0000-0000-0000-000000000203")),
        Namespace: "uri://ed-fi.org/SchoolTypeDescriptor#StoredInNamespace",
        CodeValue: "NamespaceCode",
        ShortDescription: "Namespace Stored",
        Description: "Namespace stored in Namespace",
        EffectiveBeginDate: new DateOnly(2027, 3, 4),
        EffectiveEndDate: new DateOnly(2027, 9, 5)
    );

    private static readonly DescriptorReadSeed[] DescriptorSeeds =
    [
        AlternativeSeed,
        MixedCaseSeed,
        StoredInNamespaceSeed,
    ];

    private static readonly DescriptorReadSeed PagingFirstSeed = new(
        DocumentUuid: new DocumentUuid(Guid.Parse("40000000-0000-0000-0000-000000000204")),
        Namespace: "uri://ed-fi.org/SchoolTypeDescriptor/PagingZulu",
        CodeValue: "Zulu",
        ShortDescription: "Zulu",
        Description: SharedPagingDescription,
        EffectiveBeginDate: new DateOnly(2028, 1, 2),
        EffectiveEndDate: new DateOnly(2028, 6, 3)
    );

    private static readonly DescriptorReadSeed PagingSecondSeed = new(
        DocumentUuid: new DocumentUuid(Guid.Parse("40000000-0000-0000-0000-000000000205")),
        Namespace: "uri://ed-fi.org/SchoolTypeDescriptor/PagingAlpha",
        CodeValue: "Alpha",
        ShortDescription: "Alpha",
        Description: SharedPagingDescription,
        EffectiveBeginDate: new DateOnly(2028, 2, 3),
        EffectiveEndDate: new DateOnly(2028, 7, 4)
    );

    private static readonly DescriptorReadSeed PagingThirdSeed = new(
        DocumentUuid: new DocumentUuid(Guid.Parse("40000000-0000-0000-0000-000000000206")),
        Namespace: "uri://ed-fi.org/SchoolTypeDescriptor/PagingBeta",
        CodeValue: "Beta",
        ShortDescription: "Beta",
        Description: "Distinct paging count",
        EffectiveBeginDate: new DateOnly(2028, 3, 4),
        EffectiveEndDate: new DateOnly(2028, 8, 5)
    );

    private static readonly DescriptorReadSeed[] PagingDescriptorSeeds =
    [
        PagingFirstSeed,
        PagingSecondSeed,
        PagingThirdSeed,
    ];

    private MssqlGeneratedDdlFixture _fixture = null!;
    private MappingSet _mappingSet = null!;
    private IMssqlGeneratedDdlBaselineLease _databaseLease = null!;
    private MssqlGeneratedDdlTestDatabase _database = null!;
    private ServiceProvider _serviceProvider = null!;
    private ResourceInfo _resourceInfo = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        if (!MssqlTestDatabaseHelper.IsConfigured())
        {
            Assert.Ignore(
                "SQL Server integration tests require a MssqlAdmin connection string in appsettings.Test.json"
            );
        }

        _fixture = MssqlGeneratedDdlFixtureLoader.LoadFromRepositoryRelativePath(FixtureRelativePath);
        _mappingSet = _fixture.MappingSet;
        _databaseLease = await MssqlBackendBaselineCache.AcquireLeaseAsync(
            FixtureRelativePath,
            strict: true,
            _fixture.GeneratedDdl
        );
        _database = _databaseLease.Database;
        _serviceProvider = CreateServiceProvider();
        _resourceInfo = DescriptorReadIntegrationTestSupport.CreateResourceInfo(
            _fixture.EffectiveSchemaSet,
            "ed-fi",
            "SchoolTypeDescriptor"
        );
    }

    [SetUp]
    public async Task Setup()
    {
        await _database.ResetAsync();
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_serviceProvider is not null)
        {
            await _serviceProvider.DisposeAsync();
            _serviceProvider = null!;
        }

        if (_databaseLease is not null)
        {
            await _databaseLease.DisposeAsync();
            _database = null!;
        }
    }

    [TestCaseSource(nameof(SupportedFilterCases))]
    public async Task It_filters_descriptor_queries_by_supported_fields(
        string queryFieldName,
        string path,
        string value,
        string type,
        DocumentUuid expectedDocumentUuid
    )
    {
        await SeedDescriptorsAsync();

        var result = await ExecuteQueryAsync(
            [CreateQueryElement(queryFieldName, path, value, type)],
            $"mssql-descriptor-query-{queryFieldName}"
        );

        AssertSingleDescriptorMatch(result, FindSeedOrThrow(expectedDocumentUuid));
    }

    [Test]
    public async Task It_filters_descriptor_queries_by_a_custom_view_against_the_real_database()
    {
        // Descriptor GET-many has its own authorization preflight and page SQL (rooted on dms.Document
        // with the descriptor row joined), so its custom-view path is not covered by the regular-resource
        // custom-view fixtures. This proves the emitted descriptor SQL and the validation probe both
        // execute against a real database rather than only matching a unit-generated string.
        await SeedDescriptorsAsync();
        await CreateDescriptorCustomAuthViewAsync(
            CustomViewStrategyName,
            authorizedDocumentUuid: AlternativeSeed.DocumentUuid
        );

        var result = await ExecuteQueryAsync(
            [],
            "mssql-descriptor-query-custom-view",
            totalCount: true,
            authorizationStrategyEvaluators: [CreateCustomViewStrategyEvaluator(CustomViewStrategyName)]
        );

        AssertDescriptorPage(result, [AlternativeSeed], expectedTotalCount: 1);
    }

    [Test]
    public async Task It_fails_the_descriptor_query_with_a_system_error_when_the_custom_view_is_missing()
    {
        // The companion negative case: descriptor GET-many must surface a missing auth view as a
        // controlled custom-view validation failure instead of silently returning an empty page.
        await SeedDescriptorsAsync();
        await DropDescriptorCustomAuthViewAsync(MissingCustomViewStrategyName);

        Func<Task> act = () =>
            ExecuteQueryAsync(
                [],
                "mssql-descriptor-query-missing-custom-view",
                authorizationStrategyEvaluators:
                [
                    CreateCustomViewStrategyEvaluator(MissingCustomViewStrategyName),
                ]
            );

        var assertion = await act.Should().ThrowAsync<CustomViewAuthorizationValidationException>();
        assertion
            .Which.InnerException.Should()
            .BeOfType<SqlException>()
            .Which.Message.Should()
            .Contain("Invalid custom authorization view DocumentId contract.");
    }

    [Test]
    public async Task It_returns_an_empty_page_for_an_invalid_descriptor_query_id()
    {
        await SeedDescriptorsAsync();

        var result = await ExecuteQueryAsync(
            [CreateQueryElement("id", "$.id", "not-a-guid")],
            "mssql-descriptor-query-invalid-id",
            totalCount: true
        );

        AssertEmptyPage(result, expectedTotalCount: 0);
    }

    [Test]
    public async Task It_treats_namespace_as_an_exact_column_match_instead_of_uri_plus_code_value()
    {
        await SeedDescriptorsAsync();

        var result = await ExecuteQueryAsync(
            [
                CreateQueryElement(
                    "namespace",
                    "$.namespace",
                    $"{AlternativeSeed.Namespace}#{AlternativeSeed.CodeValue}"
                ),
            ],
            "mssql-descriptor-query-namespace-strict"
        );

        AssertEmptyPage(result);
    }

    /// <summary>
    /// SQL Server descriptor string filters carry no query-side collation (DMS-1443), so each follows its
    /// column's collation: identity columns are pinned case-insensitive regardless of the database default,
    /// while payload columns follow the database default, which is case-insensitive on the test server.
    /// </summary>
    [TestCaseSource(nameof(IdentityCollationStringFilterCases))]
    [TestCaseSource(nameof(DatabaseDefaultCollationStringFilterCases))]
    public async Task It_matches_case_variant_descriptor_string_filter_values(
        string queryFieldName,
        string path,
        string value
    )
    {
        await SeedDescriptorsAsync();

        var result = await ExecuteQueryAsync(
            [CreateQueryElement(queryFieldName, path, value)],
            $"mssql-descriptor-query-case-{queryFieldName}"
        );

        AssertSingleDescriptorMatch(result, MixedCaseSeed);
    }

    [Test]
    public async Task It_pages_descriptor_queries_in_document_id_order_across_multiple_pages_and_reports_total_count()
    {
        await SeedDescriptorsAsync(PagingDescriptorSeeds);

        var firstPage = await ExecuteQueryAsync(
            [],
            "mssql-descriptor-query-page-1",
            totalCount: true,
            limit: 2,
            offset: 0
        );
        var secondPage = await ExecuteQueryAsync(
            [],
            "mssql-descriptor-query-page-2",
            totalCount: true,
            limit: 2,
            offset: 2
        );

        AssertDescriptorPage(firstPage, [PagingFirstSeed, PagingSecondSeed], expectedTotalCount: 3);
        AssertDescriptorPage(secondPage, [PagingThirdSeed], expectedTotalCount: 3);
    }

    [Test]
    public async Task It_reports_filtered_total_count_as_the_unpaged_filtered_row_count()
    {
        await SeedDescriptorsAsync(PagingDescriptorSeeds);

        var result = await ExecuteQueryAsync(
            [CreateQueryElement("description", "$.description", SharedPagingDescription)],
            "mssql-descriptor-query-filtered-total-count",
            totalCount: true,
            limit: 1,
            offset: 1
        );

        AssertDescriptorPage(result, [PagingSecondSeed], expectedTotalCount: 2);
    }

    // A client's continuation is derived from HighestSelectedAnchor alone, so each traditional page shape
    // pins the anchor it reports: the highest DocumentId an offset page returned, none when it returned none.
    [Test]
    public async Task It_reports_the_highest_returned_document_id_as_the_anchor_of_an_offset_page()
    {
        await SeedDescriptorsAsync(PagingDescriptorSeeds);
        var documentIds = await ReadDocumentIdsByDocumentUuidAsync();

        var result = await ExecuteQueryAsync(
            [],
            "mssql-descriptor-query-offset-anchor",
            totalCount: true,
            limit: 2,
            offset: 1
        );

        AssertDescriptorPage(result, [PagingSecondSeed, PagingThirdSeed], expectedTotalCount: 3);
        ((QueryResult.QuerySuccess)result)
            .HighestSelectedAnchor.Should()
            .Be(
                Math.Max(
                    documentIds[PagingSecondSeed.DocumentUuid.Value],
                    documentIds[PagingThirdSeed.DocumentUuid.Value]
                )
            );
    }

    [Test]
    public async Task It_reports_no_anchor_for_an_offset_page_past_the_end_of_the_descriptor_collection(
        [Values(false, true)] bool totalCount
    )
    {
        await SeedDescriptorsAsync(PagingDescriptorSeeds);

        var result = await ExecuteQueryAsync(
            [],
            "mssql-descriptor-query-past-end",
            totalCount: totalCount,
            limit: 2,
            offset: PagingDescriptorSeeds.Length
        );

        AssertEmptyPage(result, totalCount ? PagingDescriptorSeeds.Length : null);
        ((QueryResult.QuerySuccess)result).HighestSelectedAnchor.Should().BeNull();
    }

    [Test]
    public async Task It_reports_no_anchor_for_a_zero_limit_descriptor_page(
        [Values(false, true)] bool totalCount
    )
    {
        await SeedDescriptorsAsync(PagingDescriptorSeeds);

        var result = await ExecuteQueryAsync(
            [],
            "mssql-descriptor-query-limit-0",
            totalCount: totalCount,
            limit: 0,
            offset: 0
        );

        AssertEmptyPage(result, totalCount ? PagingDescriptorSeeds.Length : null);
        ((QueryResult.QuerySuccess)result).HighestSelectedAnchor.Should().BeNull();
    }

    [Test]
    public async Task It_excludes_a_corrupt_descriptor_document_from_the_page_and_total_count()
    {
        await SeedDescriptorsAsync([PagingFirstSeed]);

        var resourceKeyId = DescriptorReadIntegrationTestSupport.GetDescriptorResourceKeyIdOrThrow(
            _mappingSet,
            SchoolTypeDescriptorResource
        );
        // A dms.Document row with no dms.Descriptor row (hand-corrupted state). The page keyset
        // and total count root on dms.Descriptor, so the corrupt document is invisible to both.
        await MssqlDescriptorReadTestSupport.InsertDocumentAsync(
            _database,
            new DocumentUuid(Guid.Parse("40000000-0000-0000-0000-000000000207")),
            resourceKeyId
        );

        var result = await ExecuteQueryAsync(
            [],
            "mssql-descriptor-query-corrupt-outside-page",
            totalCount: true,
            limit: 1,
            offset: 0
        );

        AssertDescriptorPage(result, [PagingFirstSeed], expectedTotalCount: 1);
    }

    [Test]
    public async Task It_excludes_a_corrupt_descriptor_document_from_selection_instead_of_failing_hydration()
    {
        await SeedDescriptorsAsync([PagingFirstSeed]);

        var resourceKeyId = DescriptorReadIntegrationTestSupport.GetDescriptorResourceKeyIdOrThrow(
            _mappingSet,
            SchoolTypeDescriptorResource
        );
        // Before the dms.Descriptor re-root this corrupt document was selectable at offset 1 and
        // failed mid-hydration; now the keyset can only yield documents with a descriptor row.
        await MssqlDescriptorReadTestSupport.InsertDocumentAsync(
            _database,
            new DocumentUuid(Guid.Parse("40000000-0000-0000-0000-000000000208")),
            resourceKeyId
        );

        var result = await ExecuteQueryAsync(
            [],
            "mssql-descriptor-query-corrupt-selected",
            totalCount: true,
            limit: 1,
            offset: 1
        );

        AssertEmptyPage(result, expectedTotalCount: 1);
    }

    [Test]
    public async Task It_returns_only_descriptors_inside_the_change_version_window()
    {
        await SeedDescriptorsAsync(PagingDescriptorSeeds);
        var contentVersions = await ReadDescriptorContentVersionsByDocumentUuidAsync();
        var middleContentVersion = contentVersions[PagingSecondSeed.DocumentUuid.Value];

        var result = await ExecuteQueryAsync(
            [],
            "mssql-descriptor-query-change-version-window",
            totalCount: true,
            changeVersionRange: new ChangeVersionRange(middleContentVersion - 1, middleContentVersion)
        );

        AssertDescriptorPage(result, [PagingFirstSeed, PagingSecondSeed], expectedTotalCount: 2);
    }

    [Test]
    public async Task It_returns_an_empty_page_when_the_change_version_window_excludes_all_descriptors()
    {
        await SeedDescriptorsAsync(PagingDescriptorSeeds);
        var contentVersions = await ReadDescriptorContentVersionsByDocumentUuidAsync();

        var result = await ExecuteQueryAsync(
            [],
            "mssql-descriptor-query-change-version-exclusion",
            totalCount: true,
            changeVersionRange: new ChangeVersionRange(contentVersions.Values.Max() + 1, null)
        );

        AssertEmptyPage(result, expectedTotalCount: 0);
    }

    [Test]
    public async Task It_scopes_the_change_version_window_to_the_requested_descriptor_type()
    {
        await SeedDescriptorsAsync([PagingFirstSeed]);
        await MssqlDescriptorReadTestSupport.SeedDescriptorAsync(
            _database,
            _mappingSet,
            new QualifiedResourceName("Ed-Fi", "GradeLevelDescriptor"),
            new DescriptorReadSeed(
                DocumentUuid: new DocumentUuid(Guid.Parse("40000000-0000-0000-0000-000000000209")),
                Namespace: "uri://ed-fi.org/GradeLevelDescriptor",
                CodeValue: "Ninth grade",
                ShortDescription: "Ninth grade"
            )
        );
        var contentVersions = await ReadDescriptorContentVersionsByDocumentUuidAsync();

        // The window spans every seeded descriptor of every type; the project-qualified ResourceKeyId
        // predicate keeps the other descriptor type out of the SchoolTypeDescriptor page and its
        // total count.
        var result = await ExecuteQueryAsync(
            [],
            "mssql-descriptor-query-change-version-resource-key-scope",
            totalCount: true,
            changeVersionRange: new ChangeVersionRange(
                contentVersions.Values.Min() - 1,
                contentVersions.Values.Max()
            )
        );

        AssertDescriptorPage(result, [PagingFirstSeed], expectedTotalCount: 1);
    }

    private static IEnumerable<TestCaseData> SupportedFilterCases()
    {
        yield return new TestCaseData(
            "id",
            "$.id",
            MixedCaseSeed.DocumentUuid.Value.ToString(),
            "string",
            MixedCaseSeed.DocumentUuid
        ).SetName("It_filters_by_id");
        yield return new TestCaseData(
            "namespace",
            "$.namespace",
            StoredInNamespaceSeed.Namespace,
            "string",
            StoredInNamespaceSeed.DocumentUuid
        ).SetName("It_filters_by_namespace");
        yield return new TestCaseData(
            "codeValue",
            "$.codeValue",
            MixedCaseSeed.CodeValue,
            "string",
            MixedCaseSeed.DocumentUuid
        ).SetName("It_filters_by_code_value");
        yield return new TestCaseData(
            "shortDescription",
            "$.shortDescription",
            MixedCaseSeed.ShortDescription,
            "string",
            MixedCaseSeed.DocumentUuid
        ).SetName("It_filters_by_short_description");
        yield return new TestCaseData(
            "description",
            "$.description",
            MixedCaseSeed.Description!,
            "string",
            MixedCaseSeed.DocumentUuid
        ).SetName("It_filters_by_description");
        yield return new TestCaseData(
            "effectiveBeginDate",
            "$.effectiveBeginDate",
            FormatDate(AlternativeSeed.EffectiveBeginDate),
            "date",
            AlternativeSeed.DocumentUuid
        ).SetName("It_filters_by_effective_begin_date");
        yield return new TestCaseData(
            "effectiveEndDate",
            "$.effectiveEndDate",
            FormatDate(StoredInNamespaceSeed.EffectiveEndDate),
            "date",
            StoredInNamespaceSeed.DocumentUuid
        ).SetName("It_filters_by_effective_end_date");
    }

    /// <summary>
    /// Descriptor identity columns carry the SQL Server identity collation, so case variants match on any
    /// database default.
    /// </summary>
    private static IEnumerable<TestCaseData> IdentityCollationStringFilterCases()
    {
        yield return new TestCaseData(
            "namespace",
            "$.namespace",
            MixedCaseSeed.Namespace.ToLowerInvariant()
        ).SetName("It_matches_namespace_case_variants_under_the_identity_collation");
        yield return new TestCaseData(
            "codeValue",
            "$.codeValue",
            MixedCaseSeed.CodeValue.ToLowerInvariant()
        ).SetName("It_matches_code_value_case_variants_under_the_identity_collation");
    }

    /// <summary>
    /// Descriptor payload columns have no explicit collation and follow the database default, which is
    /// case-insensitive on the integration test server (CI uses the SQL Server default collation).
    /// </summary>
    private static IEnumerable<TestCaseData> DatabaseDefaultCollationStringFilterCases()
    {
        yield return new TestCaseData(
            "shortDescription",
            "$.shortDescription",
            MixedCaseSeed.ShortDescription.ToLowerInvariant()
        ).SetName("It_matches_short_description_case_variants_under_the_database_default");
        yield return new TestCaseData(
            "description",
            "$.description",
            MixedCaseSeed.Description!.ToLowerInvariant()
        ).SetName("It_matches_description_case_variants_under_the_database_default");
    }

    private ServiceProvider CreateServiceProvider()
    {
        ServiceCollection services = [];

        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddScoped<IDataStoreSelection, DataStoreSelection>();
        services.Configure<DatabaseOptions>(options => options.IsolationLevel = IsolationLevel.ReadCommitted);
        services.AddTestReadableProfileProjector();
        services.AddScoped<RelationalDocumentStoreRepository>();
        services.AddSingleton<DescriptorCommandRecorder>();
        services.AddScoped<MssqlRelationalCommandExecutor>();
        services.AddScoped<IRelationalCommandExecutor>(
            serviceProvider => new RecordingDescriptorCommandExecutor(
                serviceProvider.GetRequiredService<MssqlRelationalCommandExecutor>(),
                serviceProvider.GetRequiredService<DescriptorCommandRecorder>()
            )
        );
        services.AddMssqlBackendIntegrationTestServices();

        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }
        );
    }

    private async Task SeedDescriptorsAsync(IEnumerable<DescriptorReadSeed>? seeds = null)
    {
        foreach (var seed in seeds ?? DescriptorSeeds)
        {
            await MssqlDescriptorReadTestSupport.SeedDescriptorAsync(
                _database,
                _mappingSet,
                SchoolTypeDescriptorResource,
                seed
            );
        }
    }

    private static AuthorizationStrategyEvaluator CreateCustomViewStrategyEvaluator(string strategyName) =>
        new(strategyName, [], FilterOperator.And);

    /// <summary>
    /// Creates <c>auth.[{strategyName}]</c> exposing the bigint <c>DocumentId</c> of exactly one seeded
    /// descriptor, so the descriptor page query has something real to intersect with.
    /// </summary>
    private async Task CreateDescriptorCustomAuthViewAsync(
        string strategyName,
        DocumentUuid authorizedDocumentUuid
    )
    {
        await DropDescriptorCustomAuthViewAsync(strategyName);

        // CREATE VIEW cannot carry parameters, so the uuid is inlined; it is a Guid, so its formatted
        // form cannot introduce anything but hex digits and hyphens.
        await _database.ExecuteNonQueryAsync(
            $"""
            CREATE VIEW [auth].[{strategyName}] AS
            SELECT [DocumentId]
            FROM [dms].[Document]
            WHERE [DocumentUuid] = CAST(N'{authorizedDocumentUuid.Value:D}' AS uniqueidentifier);
            """
        );
    }

    private async Task DropDescriptorCustomAuthViewAsync(string strategyName)
    {
        await _database.ExecuteNonQueryAsync("IF SCHEMA_ID(N'auth') IS NULL EXEC(N'CREATE SCHEMA [auth];');");
        await _database.ExecuteNonQueryAsync(
            $"""
            IF OBJECT_ID(N'[auth].[{strategyName}]', N'V') IS NOT NULL
                DROP VIEW [auth].[{strategyName}];
            """
        );
    }

    private async Task<QueryResult> ExecuteQueryAsync(
        QueryElement[] queryElements,
        string traceId,
        bool totalCount = false,
        int limit = 25,
        int offset = 0,
        ChangeVersionRange? changeVersionRange = null,
        AuthorizationStrategyEvaluator[]? authorizationStrategyEvaluators = null,
        CollectionPaging? paging = null,
        PageOrderingMode pageOrderingMode = PageOrderingMode.DocumentId
    )
    {
        await using var scope = _serviceProvider.CreateAsyncScope();
        SetSelectedInstance(scope.ServiceProvider);

        var request = new RelationalQueryRequest(
            ResourceInfo: _resourceInfo,
            AuthorizationContext: new RelationalAuthorizationContext([]),
            MappingSet: _mappingSet,
            QueryElements: queryElements,
            AuthorizationStrategyEvaluators: authorizationStrategyEvaluators ?? [],
            Paging: paging
                ?? new CollectionPaging.Traditional(
                    new PaginationParameters(
                        Limit: limit,
                        Offset: offset,
                        TotalCount: totalCount,
                        MaximumPageSize: MaximumPageSize
                    )
                ),
            TraceId: new TraceId(traceId),
            ChangeVersionRange: changeVersionRange,
            PageOrderingMode: pageOrderingMode
        );

        return await scope
            .ServiceProvider.GetRequiredService<RelationalDocumentStoreRepository>()
            .QueryDocuments(request);
    }

    private async Task<IReadOnlyDictionary<Guid, long>> ReadDescriptorContentVersionsByDocumentUuidAsync()
    {
        var rows = await _database.QueryRowsAsync(
            """
            SELECT doc.[DocumentUuid], descriptor.[ContentVersion]
            FROM [dms].[Descriptor] descriptor
            INNER JOIN [dms].[Document] doc ON doc.[DocumentId] = descriptor.[DocumentId];
            """
        );

        return rows.ToDictionary(
            row => (Guid)row["DocumentUuid"]!,
            row => Convert.ToInt64(row["ContentVersion"], System.Globalization.CultureInfo.InvariantCulture)
        );
    }

    private async Task<IReadOnlyDictionary<Guid, long>> ReadDocumentIdsByDocumentUuidAsync()
    {
        var rows = await _database.QueryRowsAsync(
            """
            SELECT [DocumentUuid], [DocumentId]
            FROM [dms].[Document];
            """
        );

        return rows.ToDictionary(
            row => (Guid)row["DocumentUuid"]!,
            row => Convert.ToInt64(row["DocumentId"], System.Globalization.CultureInfo.InvariantCulture)
        );
    }

    private void SetSelectedInstance(IServiceProvider serviceProvider)
    {
        serviceProvider
            .GetRequiredService<IDataStoreSelection>()
            .SetSelectedDataStore(
                new DataStore(
                    Id: 1,
                    DataStoreType: "test",
                    Name: "MssqlDescriptorReadQuery",
                    ConnectionString: _database.ConnectionString,
                    RouteContext: []
                )
            );
    }

    private static DescriptorReadSeed FindSeedOrThrow(DocumentUuid documentUuid)
    {
        return DescriptorSeeds.SingleOrDefault(seed => seed.DocumentUuid == documentUuid)
            ?? throw new InvalidOperationException(
                $"Expected test seed with DocumentUuid '{documentUuid.Value}' was not found."
            );
    }

    private static QueryElement CreateQueryElement(
        string queryFieldName,
        string path,
        string value,
        string type = "string"
    )
    {
        return new QueryElement(queryFieldName, [new JsonPath(path)], value, type);
    }

    private static void AssertSingleDescriptorMatch(QueryResult result, DescriptorReadSeed expectedSeed)
    {
        AssertDescriptorPage(result, [expectedSeed]);
    }

    // A descriptor cursor walk against a real database. Descriptor selection and row retrieval are one
    // statement, so the boundary each page reports is the maximum of the keys that statement selected,
    // and following it must deliver every seeded descriptor exactly once before the walk ends empty.
    [Test]
    public async Task It_walks_descriptor_pages_by_cursor()
    {
        await SeedDescriptorsAsync(PagingDescriptorSeeds);

        List<string> walkedDocumentUuids = [];
        var range = CursorRange.From(1);
        var pages = 0;

        while (pages++ < PagingDescriptorSeeds.Length + 1)
        {
            var success = (QueryResult.QuerySuccess)
                await ExecuteQueryAsync(
                    [],
                    "mssql-descriptor-cursor-walk",
                    paging: new CollectionPaging.Cursor(range, new PageSize(2))
                );

            // Cursor mode asks for no count on any page of the walk.
            success.TotalCount.Should().BeNull();

            walkedDocumentUuids.AddRange(
                success.EdfiDocs.Select(document => document!["id"]!.GetValue<string>())
            );

            if (success.HighestSelectedAnchor is not { } highestSelectedDocumentId)
            {
                success.EdfiDocs.Should().BeEmpty("the page that ends a walk selects nothing");
                break;
            }

            range = new CursorRange(highestSelectedDocumentId + 1, range.InclusiveMaximum);
        }

        string[] expectedDocumentUuids =
        [
            .. PagingDescriptorSeeds.Select(seed => seed.DocumentUuid.Value.ToString()),
        ];

        walkedDocumentUuids.Should().Equal(expectedDocumentUuids.AsEnumerable());
    }

    [Test]
    public async Task It_selects_no_descriptor_page_at_a_zero_cursor_page_size()
    {
        await SeedDescriptorsAsync(PagingDescriptorSeeds);

        var success = (QueryResult.QuerySuccess)
            await ExecuteQueryAsync(
                [],
                "mssql-descriptor-cursor-size-0",
                paging: new CollectionPaging.Cursor(CursorRange.From(1), new PageSize(0))
            );

        success.HighestSelectedAnchor.Should().BeNull();
        success.EdfiDocs.Should().BeEmpty();
    }

    // The story requires real-provider descriptor evidence for the predicates a cursor page composes
    // with, not only for the unfiltered walk. A filter reaching the descriptor candidate relation
    // alongside the range is what keeps a filtered walk from returning documents the filter excludes.
    [Test]
    public async Task It_composes_a_descriptor_query_filter_with_the_cursor_range()
    {
        await SeedDescriptorsAsync(PagingDescriptorSeeds);

        var success = (QueryResult.QuerySuccess)
            await ExecuteQueryAsync(
                [CreateQueryElement("codeValue", "$.codeValue", PagingSecondSeed.CodeValue)],
                "mssql-descriptor-cursor-filter",
                paging: new CollectionPaging.Cursor(CursorRange.From(1), new PageSize(25))
            );

        success.EdfiDocs.Should().ContainSingle();
        AssertDescriptorDocument(success.EdfiDocs[0]!.AsObject(), PagingSecondSeed);
        success.HighestSelectedAnchor.Should().NotBeNull();
    }

    // Against current data a min-only window keeps DocumentId ordering, so a cursor page inside it
    // continues normally. A frozen snapshot orders every windowed shape by ContentVersion.
    [Test]
    public async Task It_composes_a_min_only_change_version_window_with_the_descriptor_cursor_range()
    {
        await SeedDescriptorsAsync(PagingDescriptorSeeds);
        var contentVersions = await ReadDescriptorContentVersionsByDocumentUuidAsync();
        var lowestContentVersion = contentVersions.Values.Min();

        var success = (QueryResult.QuerySuccess)
            await ExecuteQueryAsync(
                [],
                "mssql-descriptor-cursor-min-window",
                changeVersionRange: new ChangeVersionRange(lowestContentVersion - 1, null),
                paging: new CollectionPaging.Cursor(CursorRange.From(1), new PageSize(25))
            );

        success.EdfiDocs.Should().HaveCount(PagingDescriptorSeeds.Length);
        success.HighestSelectedAnchor.Should().NotBeNull();
    }

    // A window that excludes every descriptor selects nothing, so the page carries no boundary: the
    // change-version predicate really reaches the cursor candidate relation rather than being dropped.
    [Test]
    public async Task It_composes_an_excluding_change_version_window_with_the_descriptor_cursor_range()
    {
        await SeedDescriptorsAsync(PagingDescriptorSeeds);
        var contentVersions = await ReadDescriptorContentVersionsByDocumentUuidAsync();
        var highestContentVersion = contentVersions.Values.Max();

        var success = (QueryResult.QuerySuccess)
            await ExecuteQueryAsync(
                [],
                "mssql-descriptor-cursor-excluding-window",
                changeVersionRange: new ChangeVersionRange(highestContentVersion + 1, null),
                paging: new CollectionPaging.Cursor(CursorRange.From(1), new PageSize(25))
            );

        success.EdfiDocs.Should().BeEmpty();
        success.HighestSelectedAnchor.Should().BeNull();
    }

    // The two page shapes are observed in different anchor units on one real descriptor query: the
    // cursor call leaves PageOrderingMode at its DocumentId default and reports a DocumentId, while
    // the traditional call passes ContentVersion explicitly and reports the window's highest one. The
    // window no longer decides that on its own - a max-bearing window resolves ContentVersion for
    // either page shape - so the contrast here comes from what each call requests, not from the
    // window they share.
    [Test]
    public async Task It_composes_a_max_bearing_change_version_window_with_the_descriptor_cursor_range()
    {
        await SeedDescriptorsAsync(PagingDescriptorSeeds);
        var contentVersions = await ReadDescriptorContentVersionsByDocumentUuidAsync();
        var highestContentVersion = contentVersions.Values.Max();

        var cursorSuccess = (QueryResult.QuerySuccess)
            await ExecuteQueryAsync(
                [],
                "mssql-descriptor-cursor-max-window",
                changeVersionRange: new ChangeVersionRange(null, highestContentVersion),
                paging: new CollectionPaging.Cursor(CursorRange.From(1), new PageSize(25))
            );

        cursorSuccess.EdfiDocs.Should().HaveCount(PagingDescriptorSeeds.Length);
        cursorSuccess.HighestSelectedAnchor.Should().NotBeNull();

        var traditionalSuccess = (QueryResult.QuerySuccess)
            await ExecuteQueryAsync(
                [],
                "mssql-descriptor-traditional-max-window",
                changeVersionRange: new ChangeVersionRange(null, highestContentVersion),
                pageOrderingMode: PageOrderingMode.ContentVersion
            );

        // The traditional page over the same window is ordered by ContentVersion, so its boundary is the
        // highest ContentVersion this resource's descriptors carry rather than any DocumentId. Scoped to
        // the documents the query can reach: the window above is bounded by the highest version in the
        // whole Descriptor table, which spans descriptor types this request never selects from.
        var inScopeHighestContentVersion = cursorSuccess
            .EdfiDocs.Select(document => contentVersions[Guid.Parse(document!["id"]!.GetValue<string>())])
            .Max();

        traditionalSuccess.HighestSelectedAnchor.Should().Be(inScopeHighestContentVersion);
    }

    [Test]
    public async Task It_selects_the_whole_descriptor_collection_at_the_configured_maximum_page_size()
    {
        await SeedDescriptorsAsync(PagingDescriptorSeeds);

        var success = (QueryResult.QuerySuccess)
            await ExecuteQueryAsync(
                [],
                "mssql-descriptor-cursor-size-max",
                paging: new CollectionPaging.Cursor(CursorRange.From(1), new PageSize(MaximumPageSize))
            );

        success.EdfiDocs.Should().HaveCount(PagingDescriptorSeeds.Length);
        success.HighestSelectedAnchor.Should().NotBeNull();
    }

    // Observed at the provider command seam rather than inferred from a null TotalCount: a descriptor
    // cursor page runs exactly one command, and that command asks for no count. A second roundtrip or a
    // count would break the single-command invariant without changing any response value.
    [Test]
    public async Task It_runs_one_descriptor_command_with_no_count_for_a_cursor_page()
    {
        await SeedDescriptorsAsync(PagingDescriptorSeeds);

        var recorder = _serviceProvider.GetRequiredService<DescriptorCommandRecorder>();
        recorder.Reset();

        var success = (QueryResult.QuerySuccess)
            await ExecuteQueryAsync(
                [],
                "mssql-descriptor-cursor-command-shape",
                paging: new CollectionPaging.Cursor(CursorRange.From(1), new PageSize(2))
            );

        success.EdfiDocs.Should().HaveCount(2);
        recorder.CommandTexts.Should().ContainSingle("a cursor page must not add a command or a roundtrip");
        recorder.CommandTexts[0].Should().NotContain("COUNT");
        recorder.CommandTexts[0].Should().Contain("@cursorMin");
        recorder.CommandTexts[0].Should().Contain("@cursorMax");
        recorder.CommandTexts[0].Should().Contain("@pageSize");
        recorder.CommandTexts[0].Should().NotContain("@offset");
    }

    // The traditional counterpart does compile count SQL when asked, so the assertion above is a property
    // of cursor mode rather than of this fixture never counting at all.
    [Test]
    public async Task It_still_counts_for_a_traditional_descriptor_page_when_requested()
    {
        await SeedDescriptorsAsync(PagingDescriptorSeeds);

        var recorder = _serviceProvider.GetRequiredService<DescriptorCommandRecorder>();
        recorder.Reset();

        await ExecuteQueryAsync([], "mssql-descriptor-traditional-command-shape", totalCount: true);

        recorder.CommandTexts.Should().ContainSingle();
        recorder.CommandTexts[0].Should().Contain("COUNT");
    }

    private static void AssertDescriptorPage(
        QueryResult result,
        IReadOnlyList<DescriptorReadSeed> expectedSeeds,
        int? expectedTotalCount = null
    )
    {
        var success = result.Should().BeOfType<QueryResult.QuerySuccess>().Subject;
        success.TotalCount.Should().Be(expectedTotalCount);
        success.EdfiDocs.Should().HaveCount(expectedSeeds.Count);

        for (var i = 0; i < expectedSeeds.Count; i++)
        {
            AssertDescriptorDocument(success.EdfiDocs[i]!.AsObject(), expectedSeeds[i]);
        }
    }

    private static void AssertDescriptorDocument(JsonObject document, DescriptorReadSeed expectedSeed)
    {
        document["id"]!.GetValue<string>().Should().Be(expectedSeed.DocumentUuid.Value.ToString());
        document["namespace"]!.GetValue<string>().Should().Be(expectedSeed.Namespace);
        document["codeValue"]!.GetValue<string>().Should().Be(expectedSeed.CodeValue);
        document["shortDescription"]!.GetValue<string>().Should().Be(expectedSeed.ShortDescription);
        document["description"]!.GetValue<string>().Should().Be(expectedSeed.Description!);
        document["effectiveBeginDate"]!
            .GetValue<string>()
            .Should()
            .Be(FormatDate(expectedSeed.EffectiveBeginDate));
        document["effectiveEndDate"]!
            .GetValue<string>()
            .Should()
            .Be(FormatDate(expectedSeed.EffectiveEndDate));
    }

    private static void AssertEmptyPage(QueryResult result, int? expectedTotalCount = null)
    {
        var success = result.Should().BeOfType<QueryResult.QuerySuccess>().Subject;
        success.EdfiDocs.Should().BeEmpty();
        success.TotalCount.Should().Be(expectedTotalCount);
    }

    private static string FormatDate(DateOnly? value)
    {
        return value?.ToString("yyyy-MM-dd")
            ?? throw new InvalidOperationException(
                "Expected non-null DateOnly value for descriptor query test data."
            );
    }
}
