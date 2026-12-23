// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.External.Security;
using EdFi.DataManagementService.Core.Response;
using EdFi.DataManagementService.Core.Security;
using EdFi.DataManagementService.Core.Security.Model;
using EdFi.DataManagementService.Identity;
using FakeItEasy;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Frontend.AspNetCore.Tests.Unit.Modules;

/// <summary>
/// Drives the identity create/get-by-id and async find/results round trips through the real
/// IApiService and Core identity pipelines, with only the plugin boundary (IIdentityService) and the
/// CMS providers faked. Proves the emitted Location is fetchable end to end, that a provider-supplied
/// token DMS cannot safely compose into a poll path is refused before the 202 rather than surfacing a
/// transport 414 on the follow-up request, and that a created identity whose UniqueId cannot form a
/// get-by-id URL still answers 201 with its UniqueId.
/// </summary>
[TestFixture]
[NonParallelizable]
public class IdentityLocationRoundTripTests
{
    private const string ClaimSetName = "IdentityRoundTrip-ClaimSet";
    private const string ClientId = "identity-round-trip-client";
    private const string Tenant = "tenant-a";

    private static WebApplicationFactory<Program> CreateFactory(
        IIdentityService identityService,
        int? maxRequestLineSize = null,
        bool multiTenancy = true,
        string routeQualifierSegments = "districtId,schoolYear",
        string? pathBase = null
    )
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration(
                (context, configuration) =>
                {
                    Dictionary<string, string?> inMemorySettings = new()
                    {
                        ["DataManagement:IdentityManagement:Enabled"] = "true",
                        ["AppSettings:MultiTenancy"] = multiTenancy ? "true" : "false",
                        ["AppSettings:RouteQualifierSegments"] = routeQualifierSegments,
                    };
                    if (pathBase is not null)
                    {
                        inMemorySettings["AppSettings:PathBase"] = pathBase;
                    }
                    configuration.AddInMemoryCollection(inMemorySettings);
                }
            );
            builder.ConfigureServices(services =>
            {
                TestMockHelper.AddEssentialMocks(services);

                var dataStoreProvider = A.Fake<IDataStoreProvider>();
                A.CallTo(() => dataStoreProvider.LoadTenants(A<CancellationToken>._))
                    .Returns(new List<string> { Tenant });
                // Startup loads data stores for single-tenancy through this same overload with a
                // null tenant (Program.cs InitializeDataStoresForSingleTenancy); an empty result is
                // fatal (Program.cs throws, and the real IStartupProcessExit this host never
                // replaces then calls Environment.Exit, taking the whole test process down with it).
                A.CallTo(() => dataStoreProvider.LoadDataStores(A<string?>.Ignored, A<CancellationToken>._))
                    .Returns(
                        new List<DataStore> { new(1, "Test", "TestInstance", "test-connection-string", []) }
                    );
                services.AddTransient(_ => dataStoreProvider);

                var jwtValidationService = A.Fake<IJwtValidationService>();
                var principal = new ClaimsPrincipal(
                    new ClaimsIdentity([new Claim("client_id", ClientId)], "test")
                );
                var clientAuthorizations = new ClientAuthorizations(
                    TokenId: "round-trip-token",
                    ClientId: ClientId,
                    ClaimSetName: ClaimSetName,
                    EducationOrganizationIds: [],
                    NamespacePrefixes: [],
                    DataStoreIds: []
                );
                A.CallTo(() =>
                        jwtValidationService.ValidateAndExtractClientAuthorizationsAsync(
                            A<string>._,
                            A<CancellationToken>._
                        )
                    )
                    .Returns(
                        Task.FromResult(
                            ((ClaimsPrincipal?)principal, (ClientAuthorizations?)clientAuthorizations)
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
                        Task.FromResult(
                            ((ClaimsPrincipal?)principal, (ClientAuthorizations?)clientAuthorizations)
                        )
                    );

                var applicationContextProvider = A.Fake<IApplicationContextProvider>();
                var applicationContextResult = new ApplicationContextResult.Success(
                    new ApplicationContext(
                        Id: 1,
                        ApplicationId: 1,
                        ClientId: ClientId,
                        ClientUuid: Guid.Parse("22222222-2222-2222-2222-222222222222"),
                        DataStoreIds: [],
                        CreatorOwnershipTokenId: null,
                        OwnershipTokenIds: []
                    )
                );
                A.CallTo(() =>
                        applicationContextProvider.GetApplicationByClientIdAsync(
                            A<string>._,
                            A<string?>._,
                            A<CancellationToken>._
                        )
                    )
                    .Returns(applicationContextResult);

                services.RemoveAll<IJwtValidationService>();
                services.RemoveAll<IApplicationContextProvider>();
                services.RemoveAll<IClaimSetProvider>();

                services.AddSingleton(jwtValidationService);
                services.AddSingleton(applicationContextProvider);
                services.AddSingleton<IClaimSetProvider>(new IdentityGrantingClaimSetProvider());

                // IIdentityService is registered scoped (not singleton), with the real
                // IApiService and identity pipelines resolving it once per request from the
                // request's own scope, exactly as production does.
                services.Replace(ServiceDescriptor.Scoped<IIdentityService>(_ => identityService));

                if (maxRequestLineSize is int limit)
                {
                    services.Configure<KestrelServerOptions>(options =>
                        options.Limits.MaxRequestLineSize = limit
                    );
                }
            });
        });
    }

    [TestFixture]
    public class Given_A_Find_Request_Followed_By_Its_Emitted_Location
    {
        private WebApplicationFactory<Program> _factory = null!;
        private HttpClient _client = null!;
        private HttpResponseMessage _findResponse = null!;
        private HttpResponseMessage _resultsResponse = null!;
        private RecordingIdentityService _identityService = null!;

        [OneTimeSetUp]
        public async Task Setup()
        {
            _identityService = new RecordingIdentityService("round-trip-token-abc123");
            _factory = CreateFactory(_identityService);
            _client = _factory.CreateClient(
                new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }
            );
            _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                "round-trip-token"
            );

            using var findRequest = new HttpRequestMessage(
                HttpMethod.Post,
                "/tenant-a/255901/2026/identity/v2/identities/find"
            )
            {
                Content = new StringContent("""["605943412"]""", Encoding.UTF8, "application/json"),
            };
            _findResponse = await _client.SendAsync(findRequest);

            _resultsResponse = await _client.GetAsync(_findResponse.Headers.Location);
        }

        [OneTimeTearDown]
        public async Task TearDown()
        {
            _findResponse.Dispose();
            _resultsResponse.Dispose();
            _client.Dispose();
            await _factory.DisposeAsync();
        }

        [Test]
        public void It_returns_202_accepted_for_the_find_request()
        {
            _findResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        [Test]
        public void It_emits_the_expected_results_location()
        {
            _findResponse.Headers.Location.Should().NotBeNull();
            _findResponse
                .Headers.Location!.ToString()
                .Should()
                .Be(
                    "http://localhost/tenant-a/255901/2026/identity/v2/identities/results/round-trip-token-abc123"
                );
        }

        [Test]
        public void It_returns_200_when_the_emitted_location_is_followed()
        {
            _resultsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Test]
        public void It_redeems_the_same_token_the_location_carried()
        {
            _identityService
                .ResultsTokensReceived.Should()
                .ContainSingle()
                .Which.Should()
                .Be("round-trip-token-abc123");
        }
    }

    [TestFixture]
    public class Given_An_Oversized_Token_That_Overflows_The_Request_Line_Budget
    {
        private WebApplicationFactory<Program> _factory = null!;
        private HttpClient _client = null!;
        private HttpResponseMessage _findResponse = null!;
        private RecordingIdentityService _identityService = null!;

        [OneTimeSetUp]
        public async Task Setup()
        {
            // Legal on its own (well under the 1024-character escaped ceiling and free of reserved
            // characters), but overflows the small request-line budget this host is configured with -
            // proving the composed-path check, not the character-ceiling check, is what fires here.
            string oversizedToken = new('a', 200);
            _identityService = new RecordingIdentityService(oversizedToken);
            _factory = CreateFactory(_identityService, maxRequestLineSize: 80);
            _client = _factory.CreateClient(
                new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }
            );
            _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                "round-trip-token"
            );

            using var findRequest = new HttpRequestMessage(
                HttpMethod.Post,
                "/tenant-a/255901/2026/identity/v2/identities/find"
            )
            {
                Content = new StringContent("""["605943412"]""", Encoding.UTF8, "application/json"),
            };
            _findResponse = await _client.SendAsync(findRequest);
        }

        [OneTimeTearDown]
        public async Task TearDown()
        {
            _findResponse.Dispose();
            _client.Dispose();
            await _factory.DisposeAsync();
        }

        [Test]
        public void It_is_refused_with_502_bad_gateway()
        {
            _findResponse.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        }

        [Test]
        public void It_returns_no_location()
        {
            _findResponse.Headers.Location.Should().BeNull();
        }

        [Test]
        public void It_never_reaches_the_identity_service_results_call()
        {
            _identityService.ResultsTokensReceived.Should().BeEmpty();
        }
    }

    /// <summary>
    /// ComputeIdentityPollPathPrefix (Core ApiService) must locate the "/identity/v2/identities" route
    /// segment case-insensitively, since ASP.NET Core routing itself matches case-insensitively. An
    /// Ordinal search for the lowercase literal against mixed-case request text fails, silently
    /// dropping the "/tenant-a/255901/2026" prefix from the emitted Location.
    /// </summary>
    [TestFixture]
    public class Given_A_Mixed_Case_Find_Route_Segment
    {
        private WebApplicationFactory<Program> _factory = null!;
        private HttpClient _client = null!;
        private HttpResponseMessage _findResponse = null!;

        [OneTimeSetUp]
        public async Task Setup()
        {
            var identityService = new RecordingIdentityService("mixed-case-find-token");
            _factory = CreateFactory(identityService);
            _client = _factory.CreateClient(
                new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }
            );
            _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                "round-trip-token"
            );

            using var findRequest = new HttpRequestMessage(
                HttpMethod.Post,
                "/tenant-a/255901/2026/Identity/V2/Identities/find"
            )
            {
                Content = new StringContent("""["605943412"]""", Encoding.UTF8, "application/json"),
            };
            _findResponse = await _client.SendAsync(findRequest);
        }

        [OneTimeTearDown]
        public async Task TearDown()
        {
            _findResponse.Dispose();
            _client.Dispose();
            await _factory.DisposeAsync();
        }

        [Test]
        public void It_returns_202_accepted()
        {
            _findResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        [Test]
        public void It_keeps_the_tenant_prefix_in_the_location()
        {
            _findResponse.Headers.Location.Should().NotBeNull();
            _findResponse
                .Headers.Location!.ToString()
                .Should()
                .Be(
                    "http://localhost/tenant-a/255901/2026/identity/v2/identities/results/mixed-case-find-token"
                );
        }
    }

    /// <summary>
    /// The search counterpart to the find scenario above.
    /// </summary>
    [TestFixture]
    public class Given_A_Mixed_Case_Search_Route_Segment
    {
        private WebApplicationFactory<Program> _factory = null!;
        private HttpClient _client = null!;
        private HttpResponseMessage _searchResponse = null!;

        [OneTimeSetUp]
        public async Task Setup()
        {
            var identityService = new RecordingIdentityService("mixed-case-search-token");
            _factory = CreateFactory(identityService);
            _client = _factory.CreateClient(
                new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }
            );
            _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                "round-trip-token"
            );

            using var searchRequest = new HttpRequestMessage(
                HttpMethod.Post,
                "/tenant-a/255901/2026/IDENTITY/v2/IDENTITIES/search"
            )
            {
                Content = new StringContent("""[{"firstName":"A"}]""", Encoding.UTF8, "application/json"),
            };
            _searchResponse = await _client.SendAsync(searchRequest);
        }

        [OneTimeTearDown]
        public async Task TearDown()
        {
            _searchResponse.Dispose();
            _client.Dispose();
            await _factory.DisposeAsync();
        }

        [Test]
        public void It_returns_202_accepted()
        {
            _searchResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        [Test]
        public void It_keeps_the_tenant_prefix_in_the_location()
        {
            _searchResponse.Headers.Location.Should().NotBeNull();
            _searchResponse
                .Headers.Location!.ToString()
                .Should()
                .Be(
                    "http://localhost/tenant-a/255901/2026/identity/v2/identities/results/mixed-case-search-token"
                );
        }
    }

    /// <summary>
    /// The same casing defect on the results-poll route: an Incomplete answer's 200 also carries a
    /// Location (the current poll path), which must keep the tenant prefix.
    /// </summary>
    [TestFixture]
    public class Given_A_Mixed_Case_Results_Poll_Route_Segment
    {
        private WebApplicationFactory<Program> _factory = null!;
        private HttpClient _client = null!;
        private HttpResponseMessage _resultsResponse = null!;

        [OneTimeSetUp]
        public async Task Setup()
        {
            var identityService = new IncompleteResultsIdentityService();
            _factory = CreateFactory(identityService);
            _client = _factory.CreateClient(
                new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }
            );
            _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                "round-trip-token"
            );

            _resultsResponse = await _client.GetAsync(
                "/tenant-a/255901/2026/Identity/V2/Identities/results/job-token-9"
            );
        }

        [OneTimeTearDown]
        public async Task TearDown()
        {
            _resultsResponse.Dispose();
            _client.Dispose();
            await _factory.DisposeAsync();
        }

        [Test]
        public void It_returns_200()
        {
            _resultsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Test]
        public void It_keeps_the_tenant_prefix_in_the_location()
        {
            _resultsResponse.Headers.Location.Should().NotBeNull();
            _resultsResponse
                .Headers.Location!.ToString()
                .Should()
                .Be("http://localhost/tenant-a/255901/2026/identity/v2/identities/results/job-token-9");
        }
    }

    /// <summary>
    /// ToResult (AspNetCoreFrontend) slices HttpRequest.UrlWithPathSegment() - built from
    /// PathString.ToString(), the escaped form - by the decoded dmsPath's length. A token carrying a
    /// character that needed escaping (a space and a non-ASCII letter here) makes the escaped and
    /// decoded forms different lengths, so before the fix the slice cuts the wrong number of
    /// characters and truncates the Location's host/base. Single-tenant, no route qualifiers, so the
    /// escaping defect is isolated from the casing defect covered above.
    /// </summary>
    [TestFixture]
    public class Given_A_Results_Token_With_A_Space_And_Unicode
    {
        private WebApplicationFactory<Program> _factory = null!;
        private HttpClient _client = null!;
        private HttpResponseMessage _resultsResponse = null!;

        [OneTimeSetUp]
        public async Task Setup()
        {
            var identityService = new IncompleteResultsIdentityService();
            _factory = CreateFactory(identityService, multiTenancy: false, routeQualifierSegments: "");
            _client = _factory.CreateClient(
                new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }
            );
            _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                "round-trip-token"
            );

            _resultsResponse = await _client.GetAsync("/identity/v2/identities/results/job%20%C3%A91");
        }

        [OneTimeTearDown]
        public async Task TearDown()
        {
            _resultsResponse.Dispose();
            _client.Dispose();
            await _factory.DisposeAsync();
        }

        [Test]
        public void It_returns_200()
        {
            _resultsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Test]
        public void It_preserves_the_escaped_token_in_the_location()
        {
            _resultsResponse.Headers.Location.Should().NotBeNull();
            // Uri.ToString() unescapes reserved characters for display (the space and the accented
            // letter would both come back decoded); AbsoluteUri is the canonical escaped form, matching
            // what the server actually wrote onto the wire.
            _resultsResponse
                .Headers.Location!.AbsoluteUri.Should()
                .Be("http://localhost/identity/v2/identities/results/job%20%C3%A91");
        }
    }

    /// <summary>
    /// BuildIdentityTemplatePath must escape each bound route-qualifier value as its own path segment,
    /// or a qualifier value carrying a reserved character (a space here) reaches the Location
    /// unescaped - an invalid path segment.
    /// Proves both that the emitted Location carries the escaped value and that the escaped Location
    /// is itself a working URL by following it back to the results endpoint.
    /// </summary>
    [TestFixture]
    public class Given_A_Route_Qualifier_Value_With_A_Space
    {
        private WebApplicationFactory<Program> _factory = null!;
        private HttpClient _client = null!;
        private HttpResponseMessage _findResponse = null!;
        private HttpResponseMessage _resultsResponse = null!;
        private RecordingIdentityService _identityService = null!;

        [OneTimeSetUp]
        public async Task Setup()
        {
            _identityService = new RecordingIdentityService("qualifier-space-token");
            _factory = CreateFactory(_identityService);
            _client = _factory.CreateClient(
                new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }
            );
            _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                "round-trip-token"
            );

            using var findRequest = new HttpRequestMessage(
                HttpMethod.Post,
                "/tenant-a/district%201/2026/identity/v2/identities/find"
            )
            {
                Content = new StringContent("""["605943412"]""", Encoding.UTF8, "application/json"),
            };
            _findResponse = await _client.SendAsync(findRequest);

            _resultsResponse = await _client.GetAsync(_findResponse.Headers.Location);
        }

        [OneTimeTearDown]
        public async Task TearDown()
        {
            _findResponse.Dispose();
            _resultsResponse.Dispose();
            _client.Dispose();
            await _factory.DisposeAsync();
        }

        [Test]
        public void It_returns_202_accepted()
        {
            _findResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        [Test]
        public void It_escapes_the_qualifier_value_in_the_location()
        {
            _findResponse.Headers.Location.Should().NotBeNull();
            // Uri.ToString() unescapes reserved characters for display; AbsoluteUri is the canonical
            // escaped form, matching what the server actually wrote onto the wire.
            _findResponse.Headers.Location!.AbsoluteUri.Should().Contain("district%201");
        }

        [Test]
        public void It_does_not_leave_the_qualifier_value_unescaped_in_the_location()
        {
            _findResponse.Headers.Location!.AbsoluteUri.Should().NotContain("district 1");
        }

        [Test]
        public void It_routes_back_to_the_results_endpoint()
        {
            _resultsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Test]
        public void It_redeems_the_same_token_the_location_carried()
        {
            _identityService
                .ResultsTokensReceived.Should()
                .ContainSingle()
                .Which.Should()
                .Be("qualifier-space-token");
        }
    }

    /// <summary>
    /// Route-qualifier values that are literally "identity", "v2", and "identities" spell the identity
    /// route segment ahead of the real one. ComputeIdentityPollPathPrefix (Core ApiService) must
    /// anchor on the last occurrence of that segment, or the look-alike qualifier prefix is mistaken
    /// for the route and dropped from the emitted Location. Following the Location back proves it
    /// still routes to the results endpoint.
    /// </summary>
    [TestFixture]
    public class Given_Route_Qualifier_Values_That_Spell_The_Identity_Segment
    {
        private WebApplicationFactory<Program> _factory = null!;
        private HttpClient _client = null!;
        private HttpResponseMessage _findResponse = null!;
        private HttpResponseMessage _resultsResponse = null!;
        private RecordingIdentityService _identityService = null!;

        [OneTimeSetUp]
        public async Task Setup()
        {
            _identityService = new RecordingIdentityService("look-alike-prefix-token");
            _factory = CreateFactory(
                _identityService,
                multiTenancy: false,
                routeQualifierSegments: "first,second,third"
            );
            _client = _factory.CreateClient(
                new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }
            );
            _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                "round-trip-token"
            );

            using var findRequest = new HttpRequestMessage(
                HttpMethod.Post,
                "/identity/v2/identities/identity/v2/identities/find"
            )
            {
                Content = new StringContent("""["605943412"]""", Encoding.UTF8, "application/json"),
            };
            _findResponse = await _client.SendAsync(findRequest);

            _resultsResponse = await _client.GetAsync(_findResponse.Headers.Location);
        }

        [OneTimeTearDown]
        public async Task TearDown()
        {
            _findResponse.Dispose();
            _resultsResponse.Dispose();
            _client.Dispose();
            await _factory.DisposeAsync();
        }

        [Test]
        public void It_returns_202_accepted()
        {
            _findResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        [Test]
        public void It_keeps_the_look_alike_qualifier_prefix_in_the_location()
        {
            _findResponse
                .Headers.Location!.ToString()
                .Should()
                .Be(
                    "http://localhost/identity/v2/identities/identity/v2/identities/results/look-alike-prefix-token"
                );
        }

        [Test]
        public void It_redeems_the_same_token_the_location_carried()
        {
            _identityService
                .ResultsTokensReceived.Should()
                .ContainSingle()
                .Which.Should()
                .Be("look-alike-prefix-token");
        }
    }

    /// <summary>
    /// <c>FromIdentityRequest</c>/<c>ResolveMaxRequestLineSize</c> (AspNetCoreFrontend) must
    /// reduce the request-line budget passed to Core by PathBase's length. Core's composed-path check
    /// (<see cref="Identity.IdentityRequestTokenRule"/>) measures the prefix from
    /// <see cref="HttpRequest.Path"/>, which excludes PathBase, but the real request line the client
    /// sends on the follow-up poll - and the one Kestrel enforces <c>MaxRequestLineSize</c> against -
    /// includes it (<c>RootUrl()</c>; <c>UsePathBase</c> in Program.cs). Without the fix, a token sized
    /// to just fit the unqualified budget passes here but overflows the real request line by exactly
    /// PathBase's length once the poll path is fetched under the PathBase.
    ///
    /// All four fixtures below share single-tenant, no-route-qualifier routing, so
    /// <c>composedPathPrefix</c> is the fixed <c>"/identity/v2/identities/results"</c> (31 characters),
    /// making <c>IdentityRequestTokenRule.Evaluate</c>'s arithmetic exact:
    /// <c>composedRequestLineLength = 31 + 1 + escaped.Length + "GET ".Length + " HTTP/1.1".Length
    /// + "\r\n".Length = 47 + escaped.Length</c>, because Kestrel counts the terminating CRLF against
    /// <c>MaxRequestLineSize</c>. With <see cref="RequestLineLimit"/> (100) configured as the raw
    /// Kestrel <c>MaxRequestLineSize</c>: an <see cref="ExactFitTokenLength"/> (53) token exactly fills
    /// the budget with no PathBase (47 + 53 = 100), a token one character longer (54) overflows it
    /// (47 + 54 = 101), and only a <see cref="PathBaseFitTokenLength"/> (49, four characters shorter)
    /// token exactly fills the budget once <see cref="PathBaseSegment"/> ("/api", 4 characters) is
    /// subtracted (100 - 4 = 96; 47 + 49 = 96).
    /// </summary>
    private const int RequestLineLimit = 100;
    private const string PathBaseSegment = "/api";
    private const int ExactFitTokenLength = 53;
    private const int PathBaseFitTokenLength = ExactFitTokenLength - 4;

    [TestFixture]
    public class Given_a_token_that_exactly_fits_the_budget_with_no_PathBase
    {
        private HttpResponseMessage _findResponse = null!;

        [OneTimeSetUp]
        public async Task Setup()
        {
            string token = new('a', ExactFitTokenLength);
            var identityService = new RecordingIdentityService(token);
            await using var factory = CreateFactory(
                identityService,
                maxRequestLineSize: RequestLineLimit,
                multiTenancy: false,
                routeQualifierSegments: ""
            );
            using var client = factory.CreateClient(
                new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }
            );
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                "round-trip-token"
            );

            using var findRequest = new HttpRequestMessage(HttpMethod.Post, "/identity/v2/identities/find")
            {
                Content = new StringContent("""["605943412"]""", Encoding.UTF8, "application/json"),
            };
            _findResponse = await client.SendAsync(findRequest);
        }

        [OneTimeTearDown]
        public void TearDown()
        {
            _findResponse.Dispose();
        }

        /// <summary>
        /// Control proving the token size math itself: with no PathBase to account for, the exact-fit
        /// token is accepted and produces a poll Location.
        /// </summary>
        [Test]
        public void It_returns_202_accepted_with_a_location()
        {
            _findResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);
            _findResponse.Headers.Location.Should().NotBeNull();
            _findResponse
                .Headers.Location!.ToString()
                .Should()
                .Be(
                    $"http://localhost/identity/v2/identities/results/{new string('a', ExactFitTokenLength)}"
                );
        }
    }

    [TestFixture]
    public class Given_a_token_one_character_longer_than_the_exact_fit_with_no_PathBase
    {
        private HttpResponseMessage _findResponse = null!;

        [OneTimeSetUp]
        public async Task Setup()
        {
            string token = new('a', ExactFitTokenLength + 1);
            var identityService = new RecordingIdentityService(token);
            await using var factory = CreateFactory(
                identityService,
                maxRequestLineSize: RequestLineLimit,
                multiTenancy: false,
                routeQualifierSegments: ""
            );
            using var client = factory.CreateClient(
                new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }
            );
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                "round-trip-token"
            );

            using var findRequest = new HttpRequestMessage(HttpMethod.Post, "/identity/v2/identities/find")
            {
                Content = new StringContent("""["605943412"]""", Encoding.UTF8, "application/json"),
            };
            _findResponse = await client.SendAsync(findRequest);
        }

        [OneTimeTearDown]
        public void TearDown()
        {
            _findResponse.Dispose();
        }

        /// <summary>
        /// One character past the exact fit, the follow-up poll's request line plus its terminating
        /// CRLF would exceed the Kestrel limit by one byte, so the token must be refused before the 202.
        /// </summary>
        [Test]
        public void It_returns_502_bad_gateway()
        {
            _findResponse.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        }

        [Test]
        public void It_returns_no_location()
        {
            _findResponse.Headers.Location.Should().BeNull();
        }
    }

    [TestFixture]
    public class Given_that_same_exact_fit_token_under_a_configured_PathBase
    {
        private HttpResponseMessage _findResponse = null!;

        [OneTimeSetUp]
        public async Task Setup()
        {
            string token = new('a', ExactFitTokenLength);
            var identityService = new RecordingIdentityService(token);
            await using var factory = CreateFactory(
                identityService,
                maxRequestLineSize: RequestLineLimit,
                multiTenancy: false,
                routeQualifierSegments: "",
                pathBase: PathBaseSegment
            );
            using var client = factory.CreateClient(
                new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }
            );
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                "round-trip-token"
            );

            using var findRequest = new HttpRequestMessage(
                HttpMethod.Post,
                $"{PathBaseSegment}/identity/v2/identities/find"
            )
            {
                Content = new StringContent("""["605943412"]""", Encoding.UTF8, "application/json"),
            };
            _findResponse = await client.SendAsync(findRequest);
        }

        [OneTimeTearDown]
        public void TearDown()
        {
            _findResponse.Dispose();
        }

        /// <summary>
        /// The token that fit at the root now overflows the real request line by exactly PathBase's
        /// four characters once the follow-up poll is composed under "/api", so it must be refused
        /// before the 202 rather than accepted and later fail as a transport-level 414.
        /// </summary>
        [Test]
        public void It_returns_502_bad_gateway()
        {
            _findResponse.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        }

        [Test]
        public void It_returns_no_location()
        {
            _findResponse.Headers.Location.Should().BeNull();
        }

        [Test]
        public async Task It_reports_the_token_unusable_problem_type()
        {
            JsonNode body = JsonNode.Parse(await _findResponse.Content.ReadAsStringAsync())!;
            body["type"]!
                .GetValue<string>()
                .Should()
                .Be(IdentityFailureResponse.ProviderContractViolationType);
            body["detail"]!
                .GetValue<string>()
                .Should()
                .Be(
                    "The identity provider returned a request token that cannot be safely composed into a poll path."
                );
        }
    }

    [TestFixture]
    public class Given_a_token_four_characters_shorter_under_the_same_PathBase
    {
        private HttpResponseMessage _findResponse = null!;

        [OneTimeSetUp]
        public async Task Setup()
        {
            string token = new('a', PathBaseFitTokenLength);
            var identityService = new RecordingIdentityService(token);
            await using var factory = CreateFactory(
                identityService,
                maxRequestLineSize: RequestLineLimit,
                multiTenancy: false,
                routeQualifierSegments: "",
                pathBase: PathBaseSegment
            );
            using var client = factory.CreateClient(
                new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }
            );
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                "round-trip-token"
            );

            using var findRequest = new HttpRequestMessage(
                HttpMethod.Post,
                $"{PathBaseSegment}/identity/v2/identities/find"
            )
            {
                Content = new StringContent("""["605943412"]""", Encoding.UTF8, "application/json"),
            };
            _findResponse = await client.SendAsync(findRequest);
        }

        [OneTimeTearDown]
        public void TearDown()
        {
            _findResponse.Dispose();
        }

        /// <summary>
        /// Four characters shorter is exactly enough to fit the PathBase-reduced budget, proving the
        /// fix accounts for precisely PathBase's length and nothing more.
        /// </summary>
        [Test]
        public void It_returns_202_accepted_with_a_location_under_the_PathBase()
        {
            _findResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);
            _findResponse.Headers.Location.Should().NotBeNull();
            _findResponse
                .Headers.Location!.ToString()
                .Should()
                .Be(
                    $"http://localhost{PathBaseSegment}/identity/v2/identities/results/{new string('a', PathBaseFitTokenLength)}"
                );
        }
    }

    /// <summary>
    /// TestServer does not enforce <c>MaxRequestLineSize</c>, so the fixtures above prove only the
    /// budget arithmetic. This one runs the same host on a real loopback Kestrel with the same
    /// <see cref="RequestLineLimit"/>, pinning the budget's model of what Kestrel counts: the
    /// exact-fit Location that find emits is served when followed, and a poll path one character
    /// longer is refused by Kestrel itself with 414. The "A+B" qualifier is as long as
    /// <see cref="PathBaseSegment"/>, so it leaves room for the same token only while its legal "+"
    /// is emitted unescaped.
    /// </summary>
    [TestFixture("", "", ExactFitTokenLength)]
    [TestFixture("districtId", "/A+B", PathBaseFitTokenLength)]
    public class Given_Real_Kestrel_Enforcing_The_Request_Line_Limit(
        string routeQualifierSegments,
        string routePrefix,
        int tokenLength
    )
    {
        private WebApplicationFactory<Program> _factory = null!;
        private HttpClient _client = null!;
        private HttpResponseMessage _findResponse = null!;
        private HttpResponseMessage _exactFitPollResponse = null!;
        private HttpResponseMessage _oneOverPollResponse = null!;

        [OneTimeSetUp]
        public async Task Setup()
        {
            string token = new('a', tokenLength);
            _factory = CreateFactory(
                new RecordingIdentityService(token),
                maxRequestLineSize: RequestLineLimit,
                multiTenancy: false,
                routeQualifierSegments: routeQualifierSegments
            );
            _factory.UseKestrel(0);
            _factory.StartServer();
            string serverAddress = _factory
                .Services.GetRequiredService<IServer>()
                .Features.GetRequiredFeature<IServerAddressesFeature>()
                .Addresses.First();
            _client = _factory.CreateClient(
                new WebApplicationFactoryClientOptions
                {
                    AllowAutoRedirect = false,
                    BaseAddress = new Uri(serverAddress),
                }
            );
            _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                "round-trip-token"
            );

            using var findRequest = new HttpRequestMessage(
                HttpMethod.Post,
                $"{routePrefix}/identity/v2/identities/find"
            )
            {
                Content = new StringContent("""["605943412"]""", Encoding.UTF8, "application/json"),
            };
            _findResponse = await _client.SendAsync(findRequest);

            string pollPath = _findResponse.Headers.Location!.AbsolutePath;
            _exactFitPollResponse = await _client.GetAsync(pollPath);
            _oneOverPollResponse = await _client.GetAsync(pollPath + "a");
        }

        [OneTimeTearDown]
        public async Task TearDown()
        {
            _findResponse.Dispose();
            _exactFitPollResponse.Dispose();
            _oneOverPollResponse.Dispose();
            _client.Dispose();
            await _factory.DisposeAsync();
        }

        [Test]
        public void It_accepts_the_exact_fit_find_request()
        {
            _findResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        [Test]
        public void It_serves_the_exact_fit_location_when_followed()
        {
            _exactFitPollResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Test]
        public void It_refuses_a_poll_path_one_character_longer_with_414()
        {
            _oneOverPollResponse.StatusCode.Should().Be(HttpStatusCode.RequestUriTooLong);
        }
    }

    /// <summary>
    /// The qualifier value "district%20A" contains a literal percent sign, so the client sends it as
    /// "district%2520A". The Location must carry the bound value escaped once as its own segment
    /// ("district%2520A"), not the request text re-read as already escaped ("district%20A"), which
    /// a client following it would send as the different qualifier "district A". The same holds for a
    /// PathBase configured as "api%2520v2", whose decoded value "/api%20v2" contains a literal percent
    /// sign.
    /// </summary>
    [TestFixture("api")]
    [TestFixture("api%2520v2")]
    public class Given_A_Create_Under_A_PathBase_Tenant_And_Route_Qualifiers_Followed_By_Its_Location(
        string pathBase
    )
    {
        // Not from the guaranteed repertoire, so the Location must percent-encode it as one segment.
        private const string IssuedId = "a b+c";
        private const string BoundDistrictId = "district%20A";

        private WebApplicationFactory<Program> _factory = null!;
        private HttpClient _client = null!;
        private HttpResponseMessage _createResponse = null!;
        private HttpResponseMessage _getResponse = null!;
        private CreatingIdentityService _identityService = null!;

        [OneTimeSetUp]
        public async Task Setup()
        {
            _identityService = new CreatingIdentityService(IssuedId);
            _factory = CreateFactory(_identityService, pathBase: pathBase);
            _client = _factory.CreateClient(
                new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }
            );
            _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                "round-trip-token"
            );

            using var createRequest = new HttpRequestMessage(
                HttpMethod.Post,
                $"/{pathBase}/tenant-a/district%2520A/2026/identity/v2/identities"
            )
            {
                Content = new StringContent(
                    """{"LastSurname":"Rivera"}""",
                    Encoding.UTF8,
                    "application/json"
                ),
            };
            _createResponse = await _client.SendAsync(createRequest);

            _getResponse = await _client.GetAsync(_createResponse.Headers.Location);
        }

        [OneTimeTearDown]
        public async Task TearDown()
        {
            _createResponse.Dispose();
            _getResponse.Dispose();
            _client.Dispose();
            await _factory.DisposeAsync();
        }

        [Test]
        public void It_returns_201_created()
        {
            _createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        [Test]
        public async Task It_returns_the_issued_unique_id_as_a_bare_json_string()
        {
            JsonNode body = JsonNode.Parse(await _createResponse.Content.ReadAsStringAsync())!;
            body.GetValueKind().Should().Be(System.Text.Json.JsonValueKind.String);
            body.GetValue<string>().Should().Be(IssuedId);
        }

        [Test]
        public void It_locates_the_identity_at_its_get_by_id_route_under_the_same_prefix()
        {
            _createResponse
                .Headers.Location!.OriginalString.Should()
                .Be(
                    $"http://localhost/{pathBase}/tenant-a/district%2520A/2026/identity/v2/identities/a%20b%2Bc"
                );
        }

        [Test]
        public void It_returns_200_when_the_location_is_followed()
        {
            _getResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Test]
        public void It_reaches_get_by_id_with_the_issued_unique_id_unchanged()
        {
            _identityService.GetByIdValuesReceived.Should().ContainSingle().Which.Should().Be(IssuedId);
        }

        [Test]
        public void It_gives_the_provider_the_same_tenant_qualifiers_and_client_for_create_and_get_by_id()
        {
            IdentityRequestContext create = _identityService
                .CreateContextsReceived.Should()
                .ContainSingle()
                .Subject;
            IdentityRequestContext getById = _identityService
                .GetByIdContextsReceived.Should()
                .ContainSingle()
                .Subject;

            create.Tenant.Should().Be(Tenant);
            create
                .RouteQualifiers.Should()
                .BeEquivalentTo(
                    new Dictionary<string, string>
                    {
                        ["districtId"] = BoundDistrictId,
                        ["schoolYear"] = "2026",
                    }
                );
            create.ClientId.Should().Be(ClientId);

            getById.Tenant.Should().Be(create.Tenant);
            getById.RouteQualifiers.Should().BeEquivalentTo(create.RouteQualifiers);
            getById.ClientId.Should().Be(create.ClientId);
        }
    }

    /// <summary>
    /// The get-by-id request-line budget is measured against the same escaped route-context prefix
    /// the Location is built from. Under PathBase "/api" (subtracted from <see cref="RequestLineLimit"/>
    /// by the frontend, leaving 96) the escaped prefix "/tenant-a/district%2520A/2026/identity/v2/identities"
    /// is 52 characters, so following the Location costs "GET " (4) + 52 + "/" (1) + the UniqueId
    /// + " HTTP/1.1" (9) + CRLF (2) = 68 + the UniqueId's length. A 28-character UniqueId fits exactly;
    /// one more character is one byte over, and only the Location is withheld. Measuring the unescaped
    /// "district%20A" text instead would undercount by two and still emit a Location that overflows.
    /// PathBase "/api%2520v2" is seven characters longer as emitted, so exactly seven fewer fit.
    /// Over HTTP/2 and HTTP/3 Kestrel instead totals the :method, :scheme, :authority and :path values:
    /// "GET" (3) + "https" (5) + "api.example.org" (15) + "/api" (4) + 52 + "/" (1) = 80 + the
    /// UniqueId's length, so 20 characters fit and 21 do not.
    /// Behind a trusted proxy Kestrel counts the scheme and authority the proxy sent, while the
    /// Location carries the public ones. "https" + "api.internal.example.org" (24) costs 89 + 20 = 109
    /// although the public URL would fit; "http" + "api.example.org" costs 79 + 21 = 100 although the
    /// public URL, or the public scheme alone, would not fit.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class Given_A_Create_Whose_Get_By_Id_Url_Is_At_The_Request_Line_Limit_Under_A_PathBase
    {
        private const string TrustedProxyIp = "10.0.0.5";
        private const string UseForwardedHeadersEnv = "AppSettings__ReverseProxy__UseForwardedHeaders";
        private const string KnownProxiesEnv = "AppSettings__ReverseProxy__KnownProxies";

        [TestCase("1.1", "http://localhost", "/api", 28, true)]
        [TestCase("1.1", "http://localhost", "/api", 29, false)]
        [TestCase("1.1", "http://localhost", "/api%2520v2", 21, true)]
        [TestCase("1.1", "http://localhost", "/api%2520v2", 22, false)]
        [TestCase("2.0", "https://api.example.org", "/api", 20, true)]
        [TestCase("2.0", "https://api.example.org", "/api", 21, false)]
        [TestCase("2.0", "https://api.internal.example.org", "/api", 20, false, "https://api.example.org")]
        [TestCase("2.0", "http://api.example.org", "/api", 21, true, "https://api.internal.example.org")]
        [TestCase("3.0", "https://api.example.org", "/api", 20, true)]
        [TestCase("3.0", "https://api.example.org", "/api", 21, false)]
        [TestCase("3.0", "https://api.internal.example.org", "/api", 20, false, "https://api.example.org")]
        public async Task It_returns_201_and_the_issued_id_with_a_location_only_when_the_url_fits(
            string httpVersion,
            string origin,
            string pathBase,
            int issuedIdLength,
            bool expectsLocation,
            string? forwardedOrigin = null
        )
        {
            // Program.cs reads the reverse-proxy settings before the test host's configuration applies.
            using var reverseProxyEnvironment = new EnvironmentVariableScope(
                UseForwardedHeadersEnv,
                KnownProxiesEnv
            );
            if (forwardedOrigin is not null)
            {
                Environment.SetEnvironmentVariable(UseForwardedHeadersEnv, "true");
                Environment.SetEnvironmentVariable(KnownProxiesEnv, TrustedProxyIp);
            }

            string issuedId = new('a', issuedIdLength);
            await using var baseFactory = CreateFactory(
                new CreatingIdentityService(issuedId),
                maxRequestLineSize: RequestLineLimit,
                pathBase: pathBase
            );
            await using var factory = baseFactory.WithWebHostBuilder(builder =>
                builder.ConfigureServices(services =>
                    services.AddSingleton<IStartupFilter>(
                        new RemoteIpStartupFilter(IPAddress.Parse(TrustedProxyIp))
                    )
                )
            );
            using var client = factory.CreateClient(
                new WebApplicationFactoryClientOptions
                {
                    AllowAutoRedirect = false,
                    BaseAddress = new Uri(origin),
                }
            );
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                "round-trip-token"
            );
            using var createRequest = new HttpRequestMessage(
                HttpMethod.Post,
                $"{pathBase}/tenant-a/district%2520A/2026/identity/v2/identities"
            )
            {
                Version = Version.Parse(httpVersion),
                Content = new StringContent(
                    """{"LastSurname":"Rivera"}""",
                    Encoding.UTF8,
                    "application/json"
                ),
            };
            if (forwardedOrigin is not null)
            {
                var publicUri = new Uri(forwardedOrigin);
                createRequest.Headers.Add("X-Forwarded-Proto", publicUri.Scheme);
                createRequest.Headers.Add("X-Forwarded-Host", publicUri.Host);
            }

            using HttpResponseMessage createResponse = await client.SendAsync(createRequest);

            createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
            JsonNode body = JsonNode.Parse(await createResponse.Content.ReadAsStringAsync())!;
            body.GetValue<string>().Should().Be(issuedId);
            if (expectsLocation)
            {
                createResponse
                    .Headers.Location!.OriginalString.Should()
                    .Be(
                        $"{forwardedOrigin ?? origin}{pathBase}/tenant-a/district%2520A/2026/identity/v2/identities/{issuedId}"
                    );
            }
            else
            {
                createResponse.Headers.Location.Should().BeNull();
            }
        }

        /// <summary>
        /// Sets the connection's remote address, which TestServer leaves null, ahead of the
        /// application's forwarded-headers middleware.
        /// </summary>
        private sealed class RemoteIpStartupFilter(IPAddress remoteIp) : IStartupFilter
        {
            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
                app =>
                {
                    app.Use(
                        (context, nextMiddleware) =>
                        {
                            context.Connection.RemoteIpAddress = remoteIp;
                            return nextMiddleware(context);
                        }
                    );
                    next(app);
                };
        }
    }

    [TestFixture]
    public class Given_A_Create_Over_Http_1_0_Without_A_Host
    {
        [Test]
        public async Task It_returns_201_and_the_issued_id_uncached_without_a_location()
        {
            await using var factory = CreateFactory(new CreatingIdentityService("issued-id-1"));
            byte[] requestBody = Encoding.UTF8.GetBytes("""{"LastSurname":"Rivera"}""");

            // HttpClient would infer a host from its URI.
            HttpContext context = await factory.Server.SendAsync(http =>
            {
                http.Request.Protocol = HttpProtocol.Http10;
                http.Request.Method = HttpMethods.Post;
                http.Request.Headers.Remove("Host");
                http.Request.Path = "/tenant-a/255901/2026/identity/v2/identities";
                http.Request.Headers.Authorization = "Bearer round-trip-token";
                http.Request.ContentType = "application/json";
                http.Request.ContentLength = requestBody.Length;
                http.Request.Body = new MemoryStream(requestBody);
            });

            context.Response.StatusCode.Should().Be(StatusCodes.Status201Created);
            using var reader = new StreamReader(context.Response.Body);
            (await reader.ReadToEndAsync()).Should().Be("\"issued-id-1\"");
            context.Response.Headers.CacheControl.ToString().Should().Be("no-store");
            context.Response.Headers.ContainsKey("Location").Should().BeFalse();
        }
    }

    [TestFixture]
    public class Given_A_Create_Whose_Issued_Unique_Id_Cannot_Form_A_Get_By_Id_Url
    {
        // A dot segment: escaping leaves it unchanged, so a Location ending in it would not address
        // the identity.
        private const string IssuedId = "..";

        private HttpResponseMessage _createResponse = null!;

        [OneTimeSetUp]
        public async Task Setup()
        {
            await using var factory = CreateFactory(new CreatingIdentityService(IssuedId));
            using var client = factory.CreateClient(
                new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }
            );
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                "round-trip-token"
            );

            using var createRequest = new HttpRequestMessage(
                HttpMethod.Post,
                "/tenant-a/255901/2026/identity/v2/identities"
            )
            {
                Content = new StringContent(
                    """{"LastSurname":"Rivera"}""",
                    Encoding.UTF8,
                    "application/json"
                ),
            };
            _createResponse = await client.SendAsync(createRequest);
        }

        [OneTimeTearDown]
        public void TearDown()
        {
            _createResponse.Dispose();
        }

        [Test]
        public void It_still_returns_201_created()
        {
            _createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        [Test]
        public async Task It_still_returns_the_issued_unique_id()
        {
            JsonNode body = JsonNode.Parse(await _createResponse.Content.ReadAsStringAsync())!;
            body.GetValue<string>().Should().Be(IssuedId);
        }

        [Test]
        public void It_returns_no_location()
        {
            _createResponse.Headers.Location.Should().BeNull();
        }
    }

    private sealed class IdentityGrantingClaimSetProvider : IClaimSetProvider
    {
        public Task<IList<ClaimSet>> GetAllClaimSets(
            string? tenant = null,
            CancellationToken cancellationToken = default
        )
        {
            return Task.FromResult<IList<ClaimSet>>([
                new ClaimSet(
                    Name: ClaimSetName,
                    ResourceClaims:
                    [
                        new ResourceClaim(
                            Name: $"{Conventions.EdFiOdsServiceClaimBaseUri}/identity",
                            Action: "Read",
                            AuthorizationStrategies:
                            [
                                new AuthorizationStrategy(
                                    AuthorizationStrategyNameConstants.NoFurtherAuthorizationRequired
                                ),
                            ]
                        ),
                        new ResourceClaim(
                            Name: $"{Conventions.EdFiOdsServiceClaimBaseUri}/identity",
                            Action: "Create",
                            AuthorizationStrategies:
                            [
                                new AuthorizationStrategy(
                                    AuthorizationStrategyNameConstants.NoFurtherAuthorizationRequired
                                ),
                            ]
                        ),
                    ]
                ),
            ]);
        }
    }

    /// <summary>
    /// The plugin boundary double: hands back a fixed request token from FindAsync/SearchAsync and
    /// records every token ResultsAsync is called with, so a test can assert the exact token that
    /// reached the Location header is the one redeemed on the follow-up poll.
    /// </summary>
    private sealed class RecordingIdentityService(string token) : IIdentityService
    {
        public List<string> ResultsTokensReceived { get; } = [];

        public IdentityCapabilities Capabilities =>
            IdentityCapabilities.Find | IdentityCapabilities.Search | IdentityCapabilities.Results;

        public Task<IdentityResult> CreateAsync(
            JsonObject request,
            IdentityRequestContext context,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException("Not exercised by this round trip.");

        public Task<IdentityResult> GetByIdAsync(
            string uniqueId,
            IdentityRequestContext context,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException("Not exercised by this round trip.");

        public Task<IdentityAsyncResult> FindAsync(
            IReadOnlyList<string> uniqueIds,
            IdentityRequestContext context,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(
                new IdentityAsyncResult { Status = IdentityResultStatus.Success, RequestToken = token }
            );

        public Task<IdentityAsyncResult> SearchAsync(
            IReadOnlyList<JsonObject> requests,
            IdentityRequestContext context,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(
                new IdentityAsyncResult { Status = IdentityResultStatus.Success, RequestToken = token }
            );

        public Task<IdentityResult> ResultsAsync(
            string requestToken,
            IdentityRequestContext context,
            CancellationToken cancellationToken
        )
        {
            ResultsTokensReceived.Add(requestToken);
            return Task.FromResult(
                new IdentityResult
                {
                    Status = IdentityResultStatus.Success,
                    Payload = new JsonObject
                    {
                        ["Status"] = "Complete",
                        ["SearchResponses"] = new JsonArray(),
                    },
                }
            );
        }
    }

    /// <summary>
    /// The plugin boundary double for the results-polling casing/escaping tests: always answers
    /// Incomplete regardless of the token in the URL, so a test can hit the results endpoint directly
    /// (no prior find/search call) and assert on the 200's Location.
    /// </summary>
    private sealed class IncompleteResultsIdentityService : IIdentityService
    {
        public IdentityCapabilities Capabilities => IdentityCapabilities.Results;

        public Task<IdentityResult> CreateAsync(
            JsonObject request,
            IdentityRequestContext context,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException("Not exercised by this test.");

        public Task<IdentityResult> GetByIdAsync(
            string uniqueId,
            IdentityRequestContext context,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException("Not exercised by this test.");

        public Task<IdentityAsyncResult> FindAsync(
            IReadOnlyList<string> uniqueIds,
            IdentityRequestContext context,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException("Not exercised by this test.");

        public Task<IdentityAsyncResult> SearchAsync(
            IReadOnlyList<JsonObject> requests,
            IdentityRequestContext context,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException("Not exercised by this test.");

        public Task<IdentityResult> ResultsAsync(
            string requestToken,
            IdentityRequestContext context,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(
                new IdentityResult
                {
                    Status = IdentityResultStatus.Incomplete,
                    Payload = new JsonObject { ["Status"] = "InProgress" },
                }
            );
    }

    /// <summary>
    /// The plugin boundary double for the create round trips: issues a fixed UniqueId from
    /// CreateAsync and records every value GetByIdAsync is called with, so a test can assert the
    /// UniqueId the Location carried is the one get-by-id received.
    /// </summary>
    private sealed class CreatingIdentityService(string issuedId) : IIdentityService
    {
        public List<string> GetByIdValuesReceived { get; } = [];

        public List<IdentityRequestContext> CreateContextsReceived { get; } = [];

        public List<IdentityRequestContext> GetByIdContextsReceived { get; } = [];

        public IdentityCapabilities Capabilities =>
            IdentityCapabilities.Create | IdentityCapabilities.GetById;

        public Task<IdentityResult> CreateAsync(
            JsonObject request,
            IdentityRequestContext context,
            CancellationToken cancellationToken
        )
        {
            CreateContextsReceived.Add(context);
            return Task.FromResult(
                new IdentityResult { Status = IdentityResultStatus.Success, Payload = issuedId }
            );
        }

        public Task<IdentityResult> GetByIdAsync(
            string uniqueId,
            IdentityRequestContext context,
            CancellationToken cancellationToken
        )
        {
            GetByIdValuesReceived.Add(uniqueId);
            GetByIdContextsReceived.Add(context);
            return Task.FromResult(
                new IdentityResult
                {
                    Status = IdentityResultStatus.Success,
                    Payload = new JsonObject { ["UniqueId"] = uniqueId },
                }
            );
        }

        public Task<IdentityAsyncResult> FindAsync(
            IReadOnlyList<string> uniqueIds,
            IdentityRequestContext context,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException("Not exercised by this round trip.");

        public Task<IdentityAsyncResult> SearchAsync(
            IReadOnlyList<JsonObject> requests,
            IdentityRequestContext context,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException("Not exercised by this round trip.");

        public Task<IdentityResult> ResultsAsync(
            string requestToken,
            IdentityRequestContext context,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException("Not exercised by this round trip.");
    }
}
