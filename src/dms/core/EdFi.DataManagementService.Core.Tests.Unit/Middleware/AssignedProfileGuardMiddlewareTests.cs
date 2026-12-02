// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.External.Frontend;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Middleware;
using EdFi.DataManagementService.Core.Model;
using EdFi.DataManagementService.Core.Pipeline;
using EdFi.DataManagementService.Core.Profile;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Middleware;

[TestFixture]
public class Given_AssignedProfileGuardMiddleware
{
    private const long ApplicationId = 42;

    private static readonly ProfileResolutionError _assignedInvalid = new(
        StatusCode: 406,
        ErrorType: "urn:ed-fi:api:profile:invalid-profile-usage",
        Title: "Invalid Profile Usage",
        Detail: "The request construction was invalid with respect to usage of a data policy.",
        Errors: ["A profile assigned to the API client is configured but invalid."]
    );

    private const string ReadableHeader = "application/vnd.ed-fi.school.some-profile.readable+json";

    private static RequestInfo CreateRequestInfo(
        ApplicationContextResult applicationContextResult,
        RequestMethod method,
        Dictionary<string, string> headers
    )
    {
        var applicationContextProvider = A.Fake<IApplicationContextProvider>();
        A.CallTo(() =>
                applicationContextProvider.GetApplicationByClientIdAsync(
                    A<string>._,
                    A<string?>._,
                    A<CancellationToken>._
                )
            )
            .Returns(Task.FromResult(applicationContextResult));

        IServiceProvider scopedServiceProvider = new ServiceCollection()
            .AddScoped(_ => applicationContextProvider)
            .BuildServiceProvider()
            .CreateScope()
            .ServiceProvider;

        return new RequestInfo(
            new FrontendRequest(
                Path: "/ed-fi/students/03655d05-8dc5-40cc-8b81-eb60d3b46626",
                Body: null,
                Form: null,
                Headers: headers,
                QueryParameters: [],
                TraceId: new TraceId("guard-trace-id"),
                RouteQualifiers: []
            ),
            method,
            scopedServiceProvider,
            CancellationToken.None
        )
        {
            ClientAuthorizations = new ClientAuthorizations(
                TokenId: "token123",
                ClientId: "client123",
                ClaimSetName: "TestClaimSet",
                EducationOrganizationIds: [],
                NamespacePrefixes: [],
                DataStoreIds: []
            ),
        };
    }

    private static ApplicationContextResult.Success ApplicationFound() =>
        new(
            new ApplicationContext(
                Id: 1,
                ApplicationId: ApplicationId,
                ClientId: "client123",
                ClientUuid: Guid.NewGuid(),
                DataStoreIds: [],
                CreatorOwnershipTokenId: null,
                OwnershipTokenIds: []
            )
        );

    private static async Task<(RequestInfo RequestInfo, bool NextCalled)> Run(
        IProfileService profileService,
        ApplicationContextResult applicationContextResult,
        RequestMethod method = RequestMethod.DELETE,
        Dictionary<string, string>? headers = null
    )
    {
        RequestInfo requestInfo = CreateRequestInfo(applicationContextResult, method, headers ?? []);
        bool nextCalled = false;

        await new AssignedProfileGuardMiddleware(
            profileService,
            NullLogger<AssignedProfileGuardMiddleware>.Instance
        ).Execute(
            requestInfo,
            () =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            }
        );

        return (requestInfo, nextCalled);
    }

    [TestFixture]
    public class Given_A_Client_With_A_Rejected_Profile_Assigned : Given_AssignedProfileGuardMiddleware
    {
        private RequestInfo _requestInfo = null!;
        private bool _nextCalled;

        [SetUp]
        public async Task Setup()
        {
            var profileService = A.Fake<IProfileService>();
            A.CallTo(() =>
                    profileService.CheckProfileUsageAsync(
                        null,
                        RequestMethod.DELETE,
                        ApplicationId,
                        A<string?>._
                    )
                )
                .Returns(ProfileResolutionResult.Failure(_assignedInvalid));

            (_requestInfo, _nextCalled) = await Run(profileService, ApplicationFound());
        }

        [Test]
        public void It_does_not_continue_the_pipeline()
        {
            _nextCalled.Should().BeFalse();
        }

        [Test]
        public void It_answers_406_invalid_profile_usage()
        {
            _requestInfo.FrontendResponse.StatusCode.Should().Be(406);
            _requestInfo.FrontendResponse.ContentType.Should().Be("application/problem+json");
            JsonObject body = _requestInfo.FrontendResponse.Body!.AsObject();
            body["type"]!.GetValue<string>().Should().Be("urn:ed-fi:api:profile:invalid-profile-usage");
            body["correlationId"]!.GetValue<string>().Should().Be("guard-trace-id");
            body["errors"]!
                .AsArray()
                .Select(error => error!.GetValue<string>())
                .Should()
                .Equal("A profile assigned to the API client is configured but invalid.");
        }
    }

    [TestFixture]
    public class Given_A_Client_Without_A_Rejected_Profile : Given_AssignedProfileGuardMiddleware
    {
        private RequestInfo _requestInfo = null!;
        private bool _nextCalled;

        [SetUp]
        public async Task Setup()
        {
            var profileService = A.Fake<IProfileService>();
            A.CallTo(() =>
                    profileService.CheckProfileUsageAsync(
                        null,
                        RequestMethod.DELETE,
                        ApplicationId,
                        A<string?>._
                    )
                )
                .Returns(ProfileResolutionResult.NoProfileApplies());

            (_requestInfo, _nextCalled) = await Run(profileService, ApplicationFound());
        }

        [Test]
        public void It_continues_the_pipeline_without_a_profile()
        {
            _nextCalled.Should().BeTrue();
            _requestInfo.ProfileContext.Should().BeNull();
            _requestInfo.ApplicationContext!.ApplicationId.Should().Be(ApplicationId);
        }
    }

    [TestFixture]
    public class Given_An_Unresolvable_Application_Context : Given_AssignedProfileGuardMiddleware
    {
        private RequestInfo _requestInfo = null!;
        private bool _nextCalled;
        private IProfileService _profileService = null!;

        [SetUp]
        public async Task Setup()
        {
            _profileService = A.Fake<IProfileService>();
            (_requestInfo, _nextCalled) = await Run(_profileService, new ApplicationContextResult.NotFound());
        }

        [Test]
        public void It_fails_closed_without_checking_profiles()
        {
            _nextCalled.Should().BeFalse();
            _requestInfo.FrontendResponse.StatusCode.Should().NotBe(200);
            A.CallTo(() =>
                    _profileService.CheckProfileUsageAsync(
                        A<ParsedProfileHeader?>._,
                        A<RequestMethod>._,
                        A<long>._,
                        A<string?>._
                    )
                )
                .MustNotHaveHappened();
        }
    }

    [TestFixture]
    public class Given_Profile_Data_That_Is_Unavailable : Given_AssignedProfileGuardMiddleware
    {
        [Test]
        public async Task It_lets_the_unavailability_reach_the_exception_middleware()
        {
            var profileService = A.Fake<IProfileService>();
            A.CallTo(() =>
                    profileService.CheckProfileUsageAsync(
                        A<ParsedProfileHeader?>._,
                        A<RequestMethod>._,
                        A<long>._,
                        A<string?>._
                    )
                )
                .ThrowsAsync(new ProfileDataUnavailableException("CMS down"));

            Func<Task> act = () => Run(profileService, ApplicationFound());

            await act.Should().ThrowAsync<ProfileDataUnavailableException>();
        }
    }

    [TestFixture]
    public class Given_A_Change_Query_Whose_Accept_Header_Names_A_Profile
        : Given_AssignedProfileGuardMiddleware
    {
        private static readonly ProfileResolutionError _namedInvalid = new(
            StatusCode: 406,
            ErrorType: "urn:ed-fi:api:profile:invalid-profile-usage",
            Title: "Invalid Profile Usage",
            Detail: "The request construction was invalid with respect to usage of a data policy.",
            Errors:
            [
                "The profile specified by the content type in the 'Accept' header is configured but invalid.",
            ]
        );

        [Test]
        public async Task It_passes_the_named_profile_to_the_check_and_answers_its_refusal()
        {
            var profileService = A.Fake<IProfileService>();
            A.CallTo(() =>
                    profileService.CheckProfileUsageAsync(
                        new ParsedProfileHeader("school", "some-profile", ProfileUsageType.Readable),
                        RequestMethod.GET,
                        ApplicationId,
                        A<string?>._
                    )
                )
                .Returns(ProfileResolutionResult.Failure(_namedInvalid));

            (RequestInfo requestInfo, bool nextCalled) = await Run(
                profileService,
                ApplicationFound(),
                RequestMethod.GET,
                new() { ["Accept"] = ReadableHeader }
            );

            nextCalled.Should().BeFalse();
            requestInfo.FrontendResponse.StatusCode.Should().Be(406);
            requestInfo.FrontendResponse.Body!["errors"]!
                .AsArray()
                .Select(error => error!.GetValue<string>())
                .Should()
                .Equal(_namedInvalid.Errors);
        }

        [Test]
        public async Task It_answers_a_malformed_header_with_400_before_checking_profiles()
        {
            var profileService = A.Fake<IProfileService>();

            (RequestInfo requestInfo, bool nextCalled) = await Run(
                profileService,
                ApplicationFound(),
                RequestMethod.GET,
                new() { ["Accept"] = "application/vnd.ed-fi.school.readable+json" }
            );

            nextCalled.Should().BeFalse();
            requestInfo.FrontendResponse.StatusCode.Should().Be(400);
            requestInfo.FrontendResponse.Body!["type"]!
                .GetValue<string>()
                .Should()
                .Be("urn:ed-fi:api:profile:invalid-profile-usage");
            A.CallTo(profileService).MustNotHaveHappened();
        }

        [Test]
        public async Task It_ignores_a_profile_header_on_a_delete()
        {
            var profileService = A.Fake<IProfileService>();
            A.CallTo(() =>
                    profileService.CheckProfileUsageAsync(
                        A<ParsedProfileHeader?>._,
                        A<RequestMethod>._,
                        A<long>._,
                        A<string?>._
                    )
                )
                .Returns(ProfileResolutionResult.NoProfileApplies());

            (_, bool nextCalled) = await Run(
                profileService,
                ApplicationFound(),
                RequestMethod.DELETE,
                new() { ["Accept"] = ReadableHeader, ["Content-Type"] = ReadableHeader }
            );

            nextCalled.Should().BeTrue();
            A.CallTo(() =>
                    profileService.CheckProfileUsageAsync(
                        null,
                        RequestMethod.DELETE,
                        ApplicationId,
                        A<string?>._
                    )
                )
                .MustHaveHappenedOnceExactly();
        }
    }
}
