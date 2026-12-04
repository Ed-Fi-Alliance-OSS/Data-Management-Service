// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Core.External.Frontend;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Middleware;
using EdFi.DataManagementService.Core.Model;
using EdFi.DataManagementService.Core.Profile;
using EdFi.DataManagementService.Core.ResourceLoadOrder;
using EdFi.DataManagementService.Core.Security;
using EdFi.DataManagementService.Core.Validation;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Polly;

namespace EdFi.DataManagementService.Core.Tests.Unit.ApiSchema;

/// <summary>
/// Tests error handling for invalid resource schemas.
/// </summary>
[TestFixture]
[NonParallelizable]
public class InvalidResourceSchemasTests
{
    [TestFixture]
    public class Given_An_ApiSchema_File_With_Invalid_ResourceSchemas
    {
        internal static ApiService BuildCoreFacade(IApiSchemaProvider apiSchemaProvider)
        {
            var services = new ServiceCollection();

            // Create a fake JWT validation service that always returns success
            var fakeJwtValidationService = A.Fake<IJwtValidationService>();
            A.CallTo(() =>
                    fakeJwtValidationService.ValidateAndExtractClientAuthorizationsAsync(
                        A<string>._,
                        A<CancellationToken>._
                    )
                )
                .Returns(
                    Task.FromResult<(System.Security.Claims.ClaimsPrincipal?, ClientAuthorizations?)>(
                        (
                            new System.Security.Claims.ClaimsPrincipal(),
                            new ClientAuthorizations(
                                ClientId: "test-client",
                                TokenId: "test-token",
                                ClaimSetName: "test-claimset",
                                EducationOrganizationIds: new List<EducationOrganizationId>(),
                                NamespacePrefixes: new List<NamespacePrefix>(),
                                DataStoreIds: [new DataStoreId(1)]
                            )
                        )
                    )
                );
            A.CallTo(() =>
                    fakeJwtValidationService.ValidateAndExtractClientAuthorizationsAsync(
                        A<string>._,
                        A<int>._,
                        A<CancellationToken>._
                    )
                )
                .Returns(
                    Task.FromResult<(System.Security.Claims.ClaimsPrincipal?, ClientAuthorizations?)>(
                        (
                            new System.Security.Claims.ClaimsPrincipal(),
                            new ClientAuthorizations(
                                ClientId: "test-client",
                                TokenId: "test-token",
                                ClaimSetName: "test-claimset",
                                EducationOrganizationIds: [],
                                NamespacePrefixes: [],
                                DataStoreIds: [new DataStoreId(1)]
                            )
                        )
                    )
                );

            // Register the fake as singleton first, before any other registrations
            services.AddSingleton<IJwtValidationService>(fakeJwtValidationService);

            // Register JWT authentication services
            services.Configure<JwtAuthenticationOptions>(options => { });
            services.AddTransient<JwtAuthenticationMiddleware>();
            services.AddTransient<ILogger<JwtAuthenticationMiddleware>>(_ =>
                NullLogger<JwtAuthenticationMiddleware>.Instance
            );

            // Register DMS Instance Resolution services
            services.AddTransient<ResolveDataStoreMiddleware>();

            var fakeApplicationContextProvider = A.Fake<IApplicationContextProvider>();
            A.CallTo(() =>
                    fakeApplicationContextProvider.GetApplicationByClientIdAsync(A<string>._, tenant: null)
                )
                .Returns(
                    Task.FromResult<ApplicationContextResult>(
                        new ApplicationContextResult.Success(
                            new ApplicationContext(
                                Id: 1,
                                ApplicationId: 1,
                                ClientId: "test-client",
                                ClientUuid: Guid.NewGuid(),
                                DataStoreIds: [1],
                                CreatorOwnershipTokenId: null,
                                OwnershipTokenIds: []
                            )
                        )
                    )
                );
            services.AddSingleton<IApplicationContextProvider>(fakeApplicationContextProvider);

            var fakeDataStoreProvider = A.Fake<IDataStoreProvider>();
            A.CallTo(() => fakeDataStoreProvider.GetById(A<long>._, A<string?>.Ignored))
                .Returns(
                    new DataStore(
                        Id: 1,
                        DataStoreType: "Test",
                        Name: "Test Instance",
                        ConnectionString: "test-connection-string",
                        RouteContext: []
                    )
                );
            services.AddSingleton<IDataStoreProvider>(fakeDataStoreProvider);

            var fakeDataStoreSelection = A.Fake<IDataStoreSelection>();
            A.CallTo(() => fakeDataStoreSelection.GetSelectedDataStore())
                .Returns(
                    new DataStore(
                        Id: 1,
                        DataStoreType: "Test",
                        Name: "Test Instance",
                        ConnectionString: "test-connection-string",
                        RouteContext: []
                    )
                );
            services.AddSingleton<IDataStoreSelection>(fakeDataStoreSelection);

            services.AddTransient<ILogger<ResolveDataStoreMiddleware>>(_ =>
                NullLogger<ResolveDataStoreMiddleware>.Instance
            );

            // Register Profile Resolution services
            services.AddTransient<ProfileResolutionMiddleware>();
            services.AddTransient<AssignedProfileGuardMiddleware>();
            services.AddTransient<ILogger<AssignedProfileGuardMiddleware>>(_ =>
                NullLogger<AssignedProfileGuardMiddleware>.Instance
            );
            var fakeProfileService = A.Fake<IProfileService>();
            A.CallTo(() =>
                    fakeProfileService.ResolveProfileAsync(
                        A<ParsedProfileHeader?>._,
                        A<RequestMethod>._,
                        A<string>._,
                        A<long>._,
                        A<string?>._
                    )
                )
                .Returns(Task.FromResult(ProfileResolutionResult.NoProfileApplies()));
            services.AddSingleton<IProfileService>(fakeProfileService);
            services.AddTransient<ILogger<ProfileResolutionMiddleware>>(_ =>
                NullLogger<ProfileResolutionMiddleware>.Instance
            );

            // Register ValidateDatabaseFingerprintMiddleware and its dependencies
            var appSettingsOptions = Options.Create(new AppSettings { AllowIdentityUpdateOverrides = "" });
            services.AddSingleton(appSettingsOptions);
            services.AddSingleton<IDatabaseFingerprintReader, NullDatabaseFingerprintReader>();
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton(new CacheSettings());
            services.AddSingleton<DatabaseFingerprintProvider>();
            services.AddTransient<ValidateDatabaseFingerprintMiddleware>();
            services.AddTransient<ILogger<ValidateDatabaseFingerprintMiddleware>>(_ =>
                NullLogger<ValidateDatabaseFingerprintMiddleware>.Instance
            );

            TestHelper.AddResourceKeyValidationServices(services);
            TestHelper.AddMappingSetResolutionServices(services);

            var serviceProvider = services.BuildServiceProvider();

            return new ApiService(
                apiSchemaProvider,
                A.Fake<IEffectiveApiSchemaProvider>(),
                new NoClaimsClaimSetProvider(NullLogger.Instance),
                new DocumentValidator(new CompiledSchemaCache()),
                new EqualityConstraintValidator(),
                new DecimalValidator(),
                NullLogger<ApiService>.Instance,
                NullLoggerFactory.Instance,
                appSettingsOptions,
                ResiliencePipeline.Empty,
                new ResourceLoadOrderCalculator([], A.Fake<IResourceDependencyGraphFactory>()),
                serviceProvider,
                A.Fake<IServiceScopeFactory>(),
                A.Fake<CachedClaimSetProvider>(),
                A.Fake<IResourceDependencyGraphMLFactory>(),
                A.Fake<IProfileService>(),
                new CircuitBreakerSettings(),
                TestHelper.CreateNoOpIdentityTenantSnapshot()
            );
        }

        internal IApiSchemaProvider? apiSchemaProvider;

        private static Dictionary<string, string> AuthHeaders =>
            new() { ["Authorization"] = "Bearer test-token" };

        [SetUp]
        public void Setup()
        {
            var schemaContent = JsonNode.Parse(File.ReadAllText("ApiSchema/InvalidResourceSchemas.json"));
            apiSchemaProvider = A.Fake<IApiSchemaProvider>();
            A.CallTo(() => apiSchemaProvider.GetApiSchemaNodes())
                .Returns(new ApiSchemaDocumentNodes(schemaContent!, []));
        }

        [TestFixture]
        public class Should_Respond_With_Internal_Server_Error_For_A_Get_Request
            : Given_An_ApiSchema_File_With_Invalid_ResourceSchemas
        {
            // "resourceName" element does not exist on resource schema.
            [Test]
            public async Task When_no_resourcename_element()
            {
                // Arrange
                ApiService apiService = BuildCoreFacade(apiSchemaProvider!);
                FrontendRequest request = new(
                    Path: new("/ed-fi/noresourcenames/123"),
                    Body: null,
                    Form: null,
                    Headers: AuthHeaders,
                    QueryParameters: [],
                    TraceId: new TraceId(""),
                    RouteQualifiers: []
                );

                // Act
                IFrontendResponse response = await apiService.Get(request);

                // Assert
                response.StatusCode.Should().Be(500);
            }

            // "isDescriptor" element does not exist on resource schema.
            [Test]
            public async Task When_no_isdescriptor_element()
            {
                // Arrange
                ApiService apiService = BuildCoreFacade(apiSchemaProvider!);
                FrontendRequest request = new(
                    Path: new("/ed-fi/noIsDescriptors/123"),
                    Body: null,
                    Form: null,
                    Headers: AuthHeaders,
                    QueryParameters: [],
                    TraceId: new TraceId(""),
                    RouteQualifiers: []
                );

                // Act
                IFrontendResponse response = await apiService.Get(request);

                // Assert
                response.StatusCode.Should().Be(500);
            }

            // "allowIdentityUpdates" element does not exist on resource schema.
            [Test]
            public async Task When_no_allowidentityupdates_element()
            {
                // Arrange
                ApiService apiService = BuildCoreFacade(apiSchemaProvider!);
                FrontendRequest request = new(
                    Path: new("/ed-fi/noallowidentityupdates/123"),
                    Body: null,
                    Form: null,
                    Headers: AuthHeaders,
                    QueryParameters: [],
                    TraceId: new TraceId(""),
                    RouteQualifiers: []
                );

                // Act
                IFrontendResponse response = await apiService.Get(request);

                // Assert
                response.StatusCode.Should().Be(500);
            }
        }

        [TestFixture]
        public class Should_Respond_With_Internal_Server_Error_For_A_Post_Request
            : Given_An_ApiSchema_File_With_Invalid_ResourceSchemas
        {
            // "isShoolyearEnumeration" element does not exist on resource schema.
            [Test]
            public async Task When_no_isshoolyearenumeration_element()
            {
                // Arrange
                ApiService apiService = BuildCoreFacade(apiSchemaProvider!);
                FrontendRequest request = new(
                    Path: new("/ed-fi/noIsSchoolYearEnumerations/123"),
                    Body: null,
                    Form: null,
                    Headers: AuthHeaders,
                    QueryParameters: [],
                    TraceId: new TraceId(""),
                    RouteQualifiers: []
                );

                // Act
                IFrontendResponse response = await apiService.Get(request);

                // Assert
                response.StatusCode.Should().Be(500);
            }

            // "jsonSchemaForInsert" element does not exist on resource schema.
            [Test]
            public async Task When_no_jsonschemaforinsert_element()
            {
                // Arrange
                ApiService apiService = BuildCoreFacade(apiSchemaProvider!);
                FrontendRequest request = new(
                    Path: new("/ed-fi/noJsonSchemaForInserts/123"),
                    Body: null,
                    Form: null,
                    Headers: AuthHeaders,
                    QueryParameters: [],
                    TraceId: new TraceId(""),
                    RouteQualifiers: []
                );

                // Act
                IFrontendResponse response = await apiService.Get(request);

                // Assert
                response.StatusCode.Should().Be(500);
            }

            // "identityjsonpaths" element does not exist on resource schema.
            [Test]
            public async Task When_no_identityjsonpaths_element()
            {
                // Arrange
                ApiService apiService = BuildCoreFacade(apiSchemaProvider!);
                FrontendRequest request = new(
                    Path: new("/ed-fi/noidentityjsonpaths/123"),
                    Body: null,
                    Form: null,
                    Headers: AuthHeaders,
                    QueryParameters: [],
                    TraceId: new TraceId(""),
                    RouteQualifiers: []
                );

                // Act
                IFrontendResponse response = await apiService.Get(request);

                // Assert
                response.StatusCode.Should().Be(500);
            }

            // "equalityconstraints" element does not exist on resource schema.
            [Test]
            public async Task When_no_equalityconstraints_element()
            {
                // Arrange
                ApiService apiService = BuildCoreFacade(apiSchemaProvider!);
                FrontendRequest request = new(
                    Path: new("/ed-fi/noequalityconstraints/123"),
                    Body: null,
                    Form: null,
                    Headers: AuthHeaders,
                    QueryParameters: [],
                    TraceId: new TraceId(""),
                    RouteQualifiers: []
                );

                // Act
                IFrontendResponse response = await apiService.Get(request);

                // Assert
                response.StatusCode.Should().Be(500);
            }

            // "isSubclass" element does not exist on resource schema.
            [Test]
            public async Task When_no_issubclass_element()
            {
                // Arrange
                ApiService apiService = BuildCoreFacade(apiSchemaProvider!);
                FrontendRequest request = new(
                    Path: new("/ed-fi/noIsSubclasses/123"),
                    Body: null,
                    Form: null,
                    Headers: AuthHeaders,
                    QueryParameters: [],
                    TraceId: new TraceId(""),
                    RouteQualifiers: []
                );

                // Act
                IFrontendResponse response = await apiService.Get(request);

                // Assert
                response.StatusCode.Should().Be(500);
            }

            // "subclassType" element does not exist on resource schema.
            [Test]
            public async Task When_no_subclasstype_element()
            {
                // Arrange
                ApiService apiService = BuildCoreFacade(apiSchemaProvider!);
                FrontendRequest request = new(
                    Path: new("/ed-fi/noSubClassTypes/123"),
                    Body: null,
                    Form: null,
                    Headers: AuthHeaders,
                    QueryParameters: [],
                    TraceId: new TraceId(""),
                    RouteQualifiers: []
                );

                // Act
                IFrontendResponse response = await apiService.Get(request);

                // Assert
                response.StatusCode.Should().Be(500);
            }

            // "superClassResourceName" element does not exist on resource schema.
            [Test]
            public async Task When_no_superclassresourcename_element()
            {
                // Arrange
                ApiService apiService = BuildCoreFacade(apiSchemaProvider!);
                FrontendRequest request = new(
                    Path: new("/ed-fi/nosuperclassresourcenames/123"),
                    Body: null,
                    Form: null,
                    Headers: AuthHeaders,
                    QueryParameters: [],
                    TraceId: new TraceId(""),
                    RouteQualifiers: []
                );

                // Act
                IFrontendResponse response = await apiService.Get(request);

                // Assert
                response.StatusCode.Should().Be(500);
            }

            // "superclassProjectName" element does not exist on resource schema.
            [Test]
            public async Task When_no_superclassprojectname_element()
            {
                // Arrange
                ApiService apiService = BuildCoreFacade(apiSchemaProvider!);
                FrontendRequest request = new(
                    Path: new("/ed-fi/nosuperclassprojectnames/123"),
                    Body: null,
                    Form: null,
                    Headers: AuthHeaders,
                    QueryParameters: [],
                    TraceId: new TraceId(""),
                    RouteQualifiers: []
                );

                // Act
                IFrontendResponse response = await apiService.Get(request);

                // Assert
                response.StatusCode.Should().Be(500);
            }

            // "superclassIdentityDocumentKey" element does not exist on resource schema.
            [Test]
            public async Task When_no_superclassidentitydocumentkey_element()
            {
                // Arrange
                ApiService apiService = BuildCoreFacade(apiSchemaProvider!);
                FrontendRequest request = new(
                    Path: new("/ed-fi/nosuperclassidentitydocumentkeys/123"),
                    Body: null,
                    Form: null,
                    Headers: AuthHeaders,
                    QueryParameters: [],
                    TraceId: new TraceId(""),
                    RouteQualifiers: []
                );

                // Act
                IFrontendResponse response = await apiService.Get(request);

                // Assert
                response.StatusCode.Should().Be(500);
            }

            // "subclassIdentityDocumentKey" element does not exist on resource schema.
            [Test]
            public async Task When_no_subclassidentitydocumentkey_element()
            {
                // Arrange
                ApiService apiService = BuildCoreFacade(apiSchemaProvider!);
                FrontendRequest request = new(
                    Path: new("/ed-fi/noSubclassIdentityDocumentKeys/123"),
                    Body: null,
                    Form: null,
                    Headers: AuthHeaders,
                    QueryParameters: [],
                    TraceId: new TraceId(""),
                    RouteQualifiers: []
                );

                // Act
                IFrontendResponse response = await apiService.Get(request);

                // Assert
                response.StatusCode.Should().Be(500);
            }
        }
    }
}
