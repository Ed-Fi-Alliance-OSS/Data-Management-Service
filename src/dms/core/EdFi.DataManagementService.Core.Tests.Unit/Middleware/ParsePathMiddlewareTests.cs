// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Security.Claims;
using System.Text.Json;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Core.External.Frontend;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Middleware;
using EdFi.DataManagementService.Core.Model;
using EdFi.DataManagementService.Core.Pipeline;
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
using static EdFi.DataManagementService.Core.Tests.Unit.TestHelper;
using static EdFi.DataManagementService.Core.UtilityService;

namespace EdFi.DataManagementService.Core.Tests.Unit.Middleware;

[TestFixture]
[Parallelizable]
public class ParsePathMiddlewareTests
{
    private static readonly Dictionary<string, string> AuthorizationHeaders = new()
    {
        ["Authorization"] = "Bearer test-token",
    };

    internal static IPipelineStep Middleware()
    {
        return new ParsePathMiddleware(NullLogger.Instance);
    }

    private static FrontendRequest CreateFrontendRequest(string path)
    {
        return new FrontendRequest(
            Body: null,
            Form: null,
            Headers: AuthorizationHeaders,
            Path: path,
            QueryParameters: [],
            TraceId: new TraceId("test-trace-id"),
            RouteQualifiers: []
        );
    }

    private static ApiService CreateApiService(IDatabaseFingerprintReader fingerprintReader)
    {
        var services = new ServiceCollection();

        services.Configure<JwtAuthenticationOptions>(options => { });

        var jwtValidationService = A.Fake<IJwtValidationService>();
        A.CallTo(() =>
                jwtValidationService.ValidateAndExtractClientAuthorizationsAsync(
                    A<string>._,
                    A<CancellationToken>._
                )
            )
            .Returns(
                Task.FromResult<(ClaimsPrincipal?, ClientAuthorizations?)>(
                    (
                        new ClaimsPrincipal(),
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
        A.CallTo(() =>
                jwtValidationService.ValidateAndExtractClientAuthorizationsAsync(
                    A<string>._,
                    A<int>._,
                    A<CancellationToken>._
                )
            )
            .Returns(
                Task.FromResult<(ClaimsPrincipal?, ClientAuthorizations?)>(
                    (
                        new ClaimsPrincipal(),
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

        services.AddSingleton<IJwtValidationService>(jwtValidationService);
        services.AddTransient<JwtAuthenticationMiddleware>();
        services.AddTransient<ILogger<JwtAuthenticationMiddleware>>(_ =>
            NullLogger<JwtAuthenticationMiddleware>.Instance
        );

        services.AddTransient<ResolveDataStoreMiddleware>();

        var dataStoreProvider = A.Fake<IDataStoreProvider>();
        A.CallTo(() => dataStoreProvider.RefreshInstancesIfExpiredAsync(A<string?>._, A<CancellationToken>._))
            .Returns(Task.CompletedTask);
        A.CallTo(() => dataStoreProvider.GetById(1, A<string?>.Ignored))
            .Returns(
                new DataStore(
                    Id: 1,
                    DataStoreType: "Test",
                    Name: "Test Instance",
                    ConnectionString: "Server=test;Database=testdb",
                    RouteContext: []
                )
            );

        services.AddSingleton<IDataStoreProvider>(dataStoreProvider);
        services.AddScoped<IDataStoreSelection>(_ => A.Fake<IDataStoreSelection>());
        services.AddTransient<ILogger<ResolveDataStoreMiddleware>>(_ =>
            NullLogger<ResolveDataStoreMiddleware>.Instance
        );

        var appSettingsOptions = Options.Create(
            new AppSettings { AllowIdentityUpdateOverrides = "", MaskRequestBodyInLogs = false }
        );

        services.AddSingleton(appSettingsOptions);
        services.AddSingleton(fingerprintReader);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(new CacheSettings());
        services.AddSingleton<DatabaseFingerprintProvider>();
        services.AddTransient<ValidateDatabaseFingerprintMiddleware>();
        services.AddTransient<ILogger<ValidateDatabaseFingerprintMiddleware>>(_ =>
            NullLogger<ValidateDatabaseFingerprintMiddleware>.Instance
        );

        TestHelper.AddResourceKeyValidationServices(services);
        TestHelper.AddMappingSetResolutionServices(services);
        TestHelper.AddCollectionPagingTelemetry(services);

        services.AddSingleton<IProfileService>(A.Fake<IProfileService>());
        services.AddTransient<ProfileResolutionMiddleware>();
        services.AddTransient<AssignedProfileGuardMiddleware>();
        services.AddTransient<ILogger<AssignedProfileGuardMiddleware>>(_ =>
            NullLogger<AssignedProfileGuardMiddleware>.Instance
        );
        services.AddTransient<ILogger<ProfileResolutionMiddleware>>(_ =>
            NullLogger<ProfileResolutionMiddleware>.Instance
        );

        var serviceProvider = services.BuildServiceProvider();

        return new ApiService(
            A.Fake<IApiSchemaProvider>(),
            A.Fake<IEffectiveApiSchemaProvider>(),
            A.Fake<IClaimSetProvider>(),
            A.Fake<IDocumentValidator>(),
            A.Fake<IEqualityConstraintValidator>(),
            A.Fake<IDecimalValidator>(),
            NullLogger<ApiService>.Instance,
            NullLoggerFactory.Instance,
            appSettingsOptions,
            ResiliencePipeline.Empty,
            A.Fake<ResourceLoadOrderCalculator>(),
            serviceProvider,
            serviceProvider.GetRequiredService<IServiceScopeFactory>(),
            A.Fake<CachedClaimSetProvider>(),
            A.Fake<IResourceDependencyGraphMLFactory>(),
            A.Fake<IProfileService>(),
            new CircuitBreakerSettings(),
            TestHelper.CreateNoOpIdentityTenantSnapshot()
        );
    }

    [TestFixture]
    [Parallelizable]
    public class Given_An_Empty_Path : ParsePathMiddlewareTests
    {
        private RequestInfo _requestInfo = No.RequestInfo();

        [SetUp]
        public async Task Setup()
        {
            FrontendRequest frontendRequest = new(
                Body: "{}",
                Form: null,
                Headers: [],
                Path: "",
                QueryParameters: [],
                TraceId: new TraceId(""),
                RouteQualifiers: []
            );
            _requestInfo = new(frontendRequest, RequestMethod.POST, No.ServiceProvider);
            await Middleware().Execute(_requestInfo, NullNext);
        }

        [Test]
        public void It_has_a_response()
        {
            _requestInfo?.FrontendResponse.Should().NotBe(No.FrontendResponse);
        }

        [Test]
        public void It_returns_status_404()
        {
            _requestInfo?.FrontendResponse.StatusCode.Should().Be(404);
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_An_Invalid_Path : ParsePathMiddlewareTests
    {
        private RequestInfo _requestInfo = No.RequestInfo();

        [SetUp]
        public async Task Setup()
        {
            FrontendRequest frontendRequest = new(
                Body: "{}",
                Form: null,
                Headers: [],
                Path: "badpath",
                QueryParameters: [],
                TraceId: new TraceId(""),
                RouteQualifiers: []
            );
            _requestInfo = new(frontendRequest, RequestMethod.POST, No.ServiceProvider);
            await Middleware().Execute(_requestInfo, NullNext);
        }

        [Test]
        public void It_has_a_response()
        {
            _requestInfo?.FrontendResponse.Should().NotBe(No.FrontendResponse);
        }

        [Test]
        public void It_returns_status_404()
        {
            _requestInfo?.FrontendResponse.StatusCode.Should().Be(404);
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_A_Path_With_Unsupported_Extra_Segments : ParsePathMiddlewareTests
    {
        [TestCase("/ed-fi/endpointName/11111111-1111-1111-1111-111111111111/extra")]
        [TestCase("/changeQueries/v1/ed-fi/studentEducationOrganizationAssociations/deletes")]
        [TestCase("/changeQueries/v1/ed-fi/studentEducationOrganizationAssociations/keyChanges")]
        public async Task It_rejects_the_path_before_authorization_action_mapping(string path)
        {
            FrontendRequest frontendRequest = new(
                Body: "{}",
                Form: null,
                Headers: [],
                Path: path,
                QueryParameters: [],
                TraceId: new TraceId(""),
                RouteQualifiers: []
            );
            RequestInfo requestInfo = new(frontendRequest, RequestMethod.GET, No.ServiceProvider);

            await Middleware().Execute(requestInfo, NullNext);

            requestInfo.FrontendResponse.Should().NotBe(No.FrontendResponse);
            requestInfo.FrontendResponse.StatusCode.Should().Be(404);
            requestInfo.PathComponents.Should().Be(No.PathComponents);
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_A_Valid_Path_Without_ResourceId : ParsePathMiddlewareTests
    {
        private RequestInfo _requestInfo = No.RequestInfo();

        [SetUp]
        public async Task Setup()
        {
            FrontendRequest frontendRequest = new(
                Body: "{}",
                Form: null,
                Headers: [],
                Path: "/ed-fi/endpointName",
                QueryParameters: [],
                TraceId: new TraceId(""),
                RouteQualifiers: []
            );
            _requestInfo = new(frontendRequest, RequestMethod.POST, No.ServiceProvider);
            await Middleware().Execute(_requestInfo, NullNext);
        }

        [Test]
        public void It_provides_no_response()
        {
            _requestInfo?.FrontendResponse.Should().Be(No.FrontendResponse);
        }

        [Test]
        public void It_provides_correct_path_components()
        {
            _requestInfo?.PathComponents.Should().NotBe(No.PathComponents);

            _requestInfo?.PathComponents.ProjectEndpointName.Value.Should().Be("ed-fi");
            _requestInfo?.PathComponents.EndpointName.Value.Should().Be("endpointName");
            _requestInfo?.PathComponents.Operation.Should().BeOfType<ResourcePathOperation.Collection>();
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_A_Valid_Path_With_Valid_ResourceId : ParsePathMiddlewareTests
    {
        private RequestInfo _requestInfo = No.RequestInfo();
        private readonly string documentUuid = "7825fba8-0b3d-4fc9-ae72-5ad8194d3ce2";

        [SetUp]
        public async Task Setup()
        {
            FrontendRequest frontendRequest = new(
                Body: "{}",
                Form: null,
                Headers: [],
                Path: $"/ed-fi/endpointName/{documentUuid}",
                QueryParameters: [],
                TraceId: new TraceId(""),
                RouteQualifiers: []
            );
            _requestInfo = new(frontendRequest, RequestMethod.PUT, No.ServiceProvider);
            await Middleware().Execute(_requestInfo, NullNext);
        }

        [Test]
        public void It_provides_no_response()
        {
            _requestInfo?.FrontendResponse.Should().Be(No.FrontendResponse);
        }

        [Test]
        public void It_provides_correct_path_components()
        {
            _requestInfo?.PathComponents.Should().NotBe(No.PathComponents);

            _requestInfo?.PathComponents.ProjectEndpointName.Value.Should().Be("ed-fi");
            _requestInfo?.PathComponents.EndpointName.Value.Should().Be("endpointName");
            _requestInfo?.PathComponents.DocumentUuid.Value.Should().Be(documentUuid);
            _requestInfo?.PathComponents.Operation.Should().BeOfType<ResourcePathOperation.ById>();
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_A_Valid_Path_With_Invalid_ResourceId : ParsePathMiddlewareTests
    {
        private RequestInfo _requestInfo = No.RequestInfo();

        [SetUp]
        public async Task Setup()
        {
            FrontendRequest frontendRequest = new(
                Body: "{}",
                Form: null,
                Headers: [],
                Path: "/ed-fi/endpointName/invalidId",
                QueryParameters: [],
                TraceId: new TraceId(""),
                RouteQualifiers: []
            );
            _requestInfo = new(frontendRequest, RequestMethod.POST, No.ServiceProvider);
            await Middleware().Execute(_requestInfo, NullNext);
        }

        [Test]
        public void It_has_a_response()
        {
            _requestInfo?.FrontendResponse.Should().NotBe(No.FrontendResponse);
        }

        [Test]
        public void It_returns_status_400()
        {
            _requestInfo?.FrontendResponse.StatusCode.Should().Be(400);
        }

        [Test]
        public void It_returns_invalid_Id_message()
        {
            string response = JsonSerializer.Serialize(_requestInfo.FrontendResponse.Body, SerializerOptions);

            response
                .Should()
                .Contain("\"validationErrors\":{\"$.id\":[\"The value 'invalidId' is not valid.\"]}");
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_A_Path_Naming_The_Partitions_Operation : ParsePathMiddlewareTests
    {
        [TestCase("partitions")]
        [TestCase("PARTITIONS")]
        [TestCase("Partitions")]
        public async Task It_records_the_partitions_operation_and_continues(string segment)
        {
            FrontendRequest frontendRequest = new(
                Body: "{}",
                Form: null,
                Headers: [],
                Path: $"/ed-fi/endpointName/{segment}",
                QueryParameters: [],
                TraceId: new TraceId(""),
                RouteQualifiers: []
            );
            RequestInfo requestInfo = new(frontendRequest, RequestMethod.GET, No.ServiceProvider);
            var reachedNext = false;

            await Middleware()
                .Execute(
                    requestInfo,
                    () =>
                    {
                        reachedNext = true;
                        return Task.CompletedTask;
                    }
                );

            requestInfo.PathComponents.Operation.Should().BeOfType<ResourcePathOperation.Partitions>();
            requestInfo.PathComponents.EndpointName.Value.Should().Be("endpointName");
            reachedNext
                .Should()
                .BeTrue(
                    "a recognized partitions operation continues into the pipeline dispatch selected "
                        + "for it rather than being answered here"
                );
            requestInfo
                .FrontendResponse.Should()
                .Be(
                    No.FrontendResponse,
                    "the invalid-identifier response is reserved for an unrecognized third segment"
                );
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_A_Post_With_ResourceId : ParsePathMiddlewareTests
    {
        private RequestInfo _requestInfo = No.RequestInfo();

        [SetUp]
        public async Task Setup()
        {
            FrontendRequest frontendRequest = new(
                Body: "{}",
                Form: null,
                Headers: [],
                Path: $"/ed-fi/endpointName/{Guid.NewGuid()}",
                QueryParameters: [],
                TraceId: new TraceId(""),
                RouteQualifiers: []
            );
            _requestInfo = new(frontendRequest, RequestMethod.POST, No.ServiceProvider);
            await Middleware().Execute(_requestInfo, NullNext);
        }

        [Test]
        public void It_provides_no_response()
        {
            _requestInfo?.FrontendResponse.Should().Be(No.FrontendResponse);
        }

        [Test]
        public void It_marks_the_path_as_an_item_route()
        {
            _requestInfo.PathComponents.Operation.Should().BeOfType<ResourcePathOperation.ById>();
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_A_Put_With_Missing_ResourceId : ParsePathMiddlewareTests
    {
        private RequestInfo _requestInfo = No.RequestInfo();

        [SetUp]
        public async Task Setup()
        {
            FrontendRequest frontendRequest = new(
                Body: "{}",
                Form: null,
                Headers: [],
                Path: "/ed-fi/endpointName/",
                QueryParameters: [],
                TraceId: new TraceId(""),
                RouteQualifiers: []
            );
            _requestInfo = new(frontendRequest, RequestMethod.PUT, No.ServiceProvider);
            await Middleware().Execute(_requestInfo, NullNext);
        }

        [Test]
        public void It_provides_no_response()
        {
            _requestInfo?.FrontendResponse.Should().Be(No.FrontendResponse);
        }

        [Test]
        public void It_marks_the_path_as_a_collection_route()
        {
            _requestInfo.PathComponents.Operation.Should().BeOfType<ResourcePathOperation.Collection>();
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_A_Delete_With_Missing_ResourceId : ParsePathMiddlewareTests
    {
        private RequestInfo _requestInfo = No.RequestInfo();

        [SetUp]
        public async Task Setup()
        {
            FrontendRequest frontendRequest = new(
                Body: "{}",
                Form: null,
                Headers: [],
                Path: "/ed-fi/endpointName/",
                QueryParameters: [],
                TraceId: new TraceId(""),
                RouteQualifiers: []
            );
            _requestInfo = new(frontendRequest, RequestMethod.DELETE, No.ServiceProvider);
            await Middleware().Execute(_requestInfo, NullNext);
        }

        [Test]
        public void It_provides_no_response()
        {
            _requestInfo?.FrontendResponse.Should().Be(No.FrontendResponse);
        }

        [Test]
        public void It_marks_the_path_as_a_collection_route()
        {
            _requestInfo.PathComponents.Operation.Should().BeOfType<ResourcePathOperation.Collection>();
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_Fingerprint_Validation_Is_Enabled_And_The_Request_Path_Is_Invalid
        : ParsePathMiddlewareTests
    {
        private IFrontendResponse _response = null!;
        private IDatabaseFingerprintReader _fingerprintReader = null!;

        [SetUp]
        public async Task Setup()
        {
            _fingerprintReader = A.Fake<IDatabaseFingerprintReader>();

            var apiService = CreateApiService(_fingerprintReader);

            _response = await apiService.Get(CreateFrontendRequest("badpath"));
        }

        [Test]
        public void It_returns_status_404()
        {
            _response.StatusCode.Should().Be(404);
        }

        [Test]
        public void It_does_not_read_the_database_fingerprint()
        {
            A.CallTo(() => _fingerprintReader.ReadFingerprintAsync(A<EffectiveDataStoreTarget>._))
                .MustNotHaveHappened();
        }
    }

    [TestFixture]
    [Parallelizable]
    public class Given_Fingerprint_Validation_Is_Enabled_And_The_Request_Resource_Id_Is_Invalid
        : ParsePathMiddlewareTests
    {
        private IFrontendResponse _response = null!;
        private IDatabaseFingerprintReader _fingerprintReader = null!;

        [SetUp]
        public async Task Setup()
        {
            _fingerprintReader = A.Fake<IDatabaseFingerprintReader>();

            var apiService = CreateApiService(_fingerprintReader);

            _response = await apiService.Get(CreateFrontendRequest("/ed-fi/students/invalidId"));
        }

        [Test]
        public void It_returns_status_400()
        {
            _response.StatusCode.Should().Be(400);
        }

        [Test]
        public void It_does_not_read_the_database_fingerprint()
        {
            A.CallTo(() => _fingerprintReader.ReadFingerprintAsync(A<EffectiveDataStoreTarget>._))
                .MustNotHaveHappened();
        }
    }
}
