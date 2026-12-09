// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Model;
using EdFi.DataManagementService.Core.Profile;
using EdFi.DataManagementService.Core.Tests.Unit.ApiSchema;
using EdFi.DataManagementService.Core.Utilities;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Profile;

[TestFixture]
public class CachedProfileServiceTests
{
    private const string StudentProfileXml = """
        <Profile name="StudentProfile">
            <Resource name="Student">
                <ReadContentType memberSelection="IncludeOnly">
                    <Property name="firstName"/>
                    <Property name="lastName"/>
                </ReadContentType>
                <WriteContentType memberSelection="IncludeOnly">
                    <Property name="firstName"/>
                    <Property name="lastName"/>
                </WriteContentType>
            </Resource>
        </Profile>
        """;

    private const string SchoolProfileXml = """
        <Profile name="SchoolProfile">
            <Resource name="School">
                <ReadContentType memberSelection="IncludeAll"/>
            </Resource>
        </Profile>
        """;

    private const string ReadOnlyProfileXml = """
        <Profile name="ReadOnlyProfile">
            <Resource name="Student">
                <ReadContentType memberSelection="IncludeAll"/>
            </Resource>
        </Profile>
        """;

    private const string WriteOnlyProfileXml = """
        <Profile name="WriteOnlyProfile">
            <Resource name="Student">
                <WriteContentType memberSelection="IncludeAll"/>
            </Resource>
        </Profile>
        """;

    private const string InvalidProfileXml = "<Invalid>Not a valid profile</Invalid>";

    private const string WarningProfileXml = """
        <Profile name="WarningProfile">
            <Resource name="School">
                <ReadContentType memberSelection="ExcludeOnly">
                    <Property name="schoolId"/>
                </ReadContentType>
                <WriteContentType memberSelection="IncludeAll"/>
            </Resource>
        </Profile>
        """;

    private const string ErrorProfileXml = """
        <Profile name="ErrorProfile">
            <Resource name="School">
                <ReadContentType memberSelection="ExcludeOnly">
                    <Property name="schoolId"/>
                </ReadContentType>
                <WriteContentType memberSelection="IncludeAll"/>
            </Resource>
        </Profile>
        """;

    protected static HybridCache CreateHybridCache()
    {
        var services = new ServiceCollection();
        services.AddHybridCache();
        var serviceProvider = services.BuildServiceProvider();
        return serviceProvider.GetRequiredService<HybridCache>();
    }

    private static CachedProfileService CreateService(
        IProfileCmsProvider cmsProvider,
        HybridCache? cache = null,
        IProfileDataValidator? profileDataValidator = null,
        IEffectiveApiSchemaProvider? effectiveApiSchemaProvider = null,
        ILogger<CachedProfileService>? logger = null,
        IProfileCollectionItemKeyProvider? collectionItemKeyProvider = null
    )
    {
        // Default validator returns success for all profiles
        var validator = profileDataValidator ?? A.Fake<IProfileDataValidator>();
        if (profileDataValidator is null)
        {
            A.CallTo(() =>
                    validator.Validate(
                        A<ProfileDefinition>._,
                        A<IEffectiveApiSchemaProvider>._,
                        A<ProfileCollectionItemKeys>._
                    )
                )
                .Returns(ProfileValidationResult.Success);
        }

        // The service canonicalizes extension names against the schema after validation,
        // so the provider must expose a non-null ApiSchemaDocuments. These profiles have
        // no extensions, so canonicalization is a no-op.
        var schemaProvider = effectiveApiSchemaProvider ?? A.Fake<IEffectiveApiSchemaProvider>();
        if (effectiveApiSchemaProvider is null)
        {
            A.CallTo(() => schemaProvider.Documents).Returns(CreateMinimalApiSchemaDocuments());
        }

        // By default every resource in the schema is in the compiled model, with no collection keys.
        var keyProvider = collectionItemKeyProvider ?? A.Fake<IProfileCollectionItemKeyProvider>();
        if (collectionItemKeyProvider is null)
        {
            A.CallTo(() => keyProvider.GetAsync(A<CancellationToken>._))
                .ReturnsLazily(() => TestProfileCollectionItemKeys.For(schemaProvider));
        }

        return new CachedProfileService(
            cmsProvider,
            validator,
            schemaProvider,
            keyProvider,
            cache ?? CreateHybridCache(),
            new CacheSettings { ProfileCacheExpirationSeconds = 1800 },
            logger ?? NullLogger<CachedProfileService>.Instance
        );
    }

    /// <summary>The packaged Data Standard 5.2 schema with the staged TPDM extension.</summary>
    private static readonly Lazy<ApiSchemaDocuments> _authoritativeDs52TpdmDocuments = new(() =>
        new ApiSchemaDocuments(
            new ApiSchemaDocumentNodes(
                PackagedApiSchemaContract.LoadPackagedRootNode("DataStandard52ApiSchemaPackageRoot"),
                [PackagedApiSchemaContract.LoadStagedExtensionRootNode("EdFi.DataStandard52.TPDM.ApiSchema")]
            ),
            NullLogger.Instance
        )
    );

    private static IEffectiveApiSchemaProvider CreateAuthoritativeSchemaProvider()
    {
        var schemaProvider = A.Fake<IEffectiveApiSchemaProvider>();
        A.CallTo(() => schemaProvider.Documents).Returns(_authoritativeDs52TpdmDocuments.Value);
        return schemaProvider;
    }

    private static ApiSchemaDocuments CreateMinimalApiSchemaDocuments() =>
        new ApiSchemaBuilder()
            .WithStartProject()
            .WithStartResource("Student")
            .WithEndResource()
            .WithStartResource("School")
            .WithEndResource()
            .WithEndProject()
            .ToApiSchemaDocuments();

    /// <summary>A message the service logged, formatted, with its level.</summary>
    private sealed record LoggedMessage(LogLevel Level, string Message);

    /// <summary>Records each message the service logs, formatted, with its level.</summary>
    private sealed class CapturingLogger : ILogger<CachedProfileService>
    {
        public List<LoggedMessage> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => Messages.Add(new LoggedMessage(logLevel, formatter(state, exception)));
    }

    [TestFixture]
    public class Given_No_Profiles_Assigned : CachedProfileServiceTests
    {
        [Test]
        public async Task It_returns_no_profile_when_no_header_specified()
        {
            var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => fakeCmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(Task.FromResult<ApplicationProfileInfo?>(null));

            var service = CreateService(fakeCmsProvider);

            var result = await service.ResolveProfileAsync(
                parsedHeader: null,
                method: RequestMethod.GET,
                projectName: "Ed-Fi",
                resourceName: "Student",
                applicationId: 1,
                tenantId: null
            );

            result.IsSuccess.Should().BeTrue();
            result.ProfileContext.Should().BeNull();
        }

        [Test]
        public async Task It_returns_profile_context_when_profile_header_specified_for_GET()
        {
            var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => fakeCmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(Task.FromResult<ApplicationProfileInfo?>(null));
            A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(
                    Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml),
                    ])
                );
            A.CallTo(() => fakeCmsProvider.GetProfileAsync(100, A<string?>._))
                .Returns(
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml)
                    )
                );

            var service = CreateService(fakeCmsProvider);
            var parsedHeader = new ParsedProfileHeader(
                "student",
                "StudentProfile",
                ProfileUsageType.Readable
            );

            var result = await service.ResolveProfileAsync(
                parsedHeader: parsedHeader,
                method: RequestMethod.GET,
                projectName: "Ed-Fi",
                resourceName: "Student",
                applicationId: 1,
                tenantId: null
            );

            result.IsSuccess.Should().BeTrue();
            result.ProfileContext.Should().NotBeNull();
            result.ProfileContext!.ProfileName.Should().Be("StudentProfile");
            result.ProfileContext.ContentType.Should().Be(ProfileContentType.Read);
            result.ProfileContext.WasExplicitlySpecified.Should().BeTrue();
        }

        [Test]
        public async Task It_returns_profile_context_when_profile_header_specified_for_POST()
        {
            var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => fakeCmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(Task.FromResult<ApplicationProfileInfo?>(null));
            A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(
                    Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml),
                    ])
                );
            A.CallTo(() => fakeCmsProvider.GetProfileAsync(100, A<string?>._))
                .Returns(
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml)
                    )
                );

            var service = CreateService(fakeCmsProvider);
            var parsedHeader = new ParsedProfileHeader(
                "student",
                "StudentProfile",
                ProfileUsageType.Writable
            );

            var result = await service.ResolveProfileAsync(
                parsedHeader: parsedHeader,
                method: RequestMethod.POST,
                projectName: "Ed-Fi",
                resourceName: "Student",
                applicationId: 1,
                tenantId: null
            );

            result.IsSuccess.Should().BeTrue();
            result.ProfileContext.Should().NotBeNull();
            result.ProfileContext!.ProfileName.Should().Be("StudentProfile");
            result.ProfileContext.ContentType.Should().Be(ProfileContentType.Write);
            result.ProfileContext.WasExplicitlySpecified.Should().BeTrue();
        }

        [Test]
        public async Task It_returns_profile_context_when_profile_header_specified_for_PUT()
        {
            var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => fakeCmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(Task.FromResult<ApplicationProfileInfo?>(null));
            A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(
                    Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml),
                    ])
                );
            A.CallTo(() => fakeCmsProvider.GetProfileAsync(100, A<string?>._))
                .Returns(
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml)
                    )
                );

            var service = CreateService(fakeCmsProvider);
            var parsedHeader = new ParsedProfileHeader(
                "student",
                "StudentProfile",
                ProfileUsageType.Writable
            );

            var result = await service.ResolveProfileAsync(
                parsedHeader: parsedHeader,
                method: RequestMethod.PUT,
                projectName: "Ed-Fi",
                resourceName: "Student",
                applicationId: 1,
                tenantId: null
            );

            result.IsSuccess.Should().BeTrue();
            result.ProfileContext.Should().NotBeNull();
            result.ProfileContext!.ProfileName.Should().Be("StudentProfile");
            result.ProfileContext.ContentType.Should().Be(ProfileContentType.Write);
            result.ProfileContext.WasExplicitlySpecified.Should().BeTrue();
        }
    }

    [TestFixture]
    public class Given_Profile_Assigned : CachedProfileServiceTests
    {
        [Test]
        public async Task It_returns_profile_context_for_valid_readable_request()
        {
            var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => fakeCmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(new ApplicationProfileInfo(1, [100]));
            A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(
                    Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml),
                    ])
                );
            A.CallTo(() => fakeCmsProvider.GetProfileAsync(100, A<string?>._))
                .Returns(
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml)
                    )
                );

            var service = CreateService(fakeCmsProvider);
            var parsedHeader = new ParsedProfileHeader(
                "Student",
                "StudentProfile",
                ProfileUsageType.Readable
            );

            var result = await service.ResolveProfileAsync(
                parsedHeader: parsedHeader,
                method: RequestMethod.GET,
                projectName: "Ed-Fi",
                resourceName: "Student",
                applicationId: 1,
                tenantId: null
            );

            result.IsSuccess.Should().BeTrue();
            result.ProfileContext.Should().NotBeNull();
            result.ProfileContext!.ProfileName.Should().Be("StudentProfile");
            result.ProfileContext.ContentType.Should().Be(ProfileContentType.Read);
            result.ProfileContext.WasExplicitlySpecified.Should().BeTrue();
        }

        [Test]
        public async Task It_returns_profile_context_for_valid_writable_request()
        {
            var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => fakeCmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(new ApplicationProfileInfo(1, [100]));
            A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(
                    Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml),
                    ])
                );
            A.CallTo(() => fakeCmsProvider.GetProfileAsync(100, A<string?>._))
                .Returns(
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml)
                    )
                );

            var service = CreateService(fakeCmsProvider);
            var parsedHeader = new ParsedProfileHeader(
                "Student",
                "StudentProfile",
                ProfileUsageType.Writable
            );

            var result = await service.ResolveProfileAsync(
                parsedHeader: parsedHeader,
                method: RequestMethod.POST,
                projectName: "Ed-Fi",
                resourceName: "Student",
                applicationId: 1,
                tenantId: null
            );

            result.IsSuccess.Should().BeTrue();
            result.ProfileContext!.ContentType.Should().Be(ProfileContentType.Write);
        }

        [Test]
        public async Task It_fails_when_resource_name_mismatches()
        {
            var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => fakeCmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(new ApplicationProfileInfo(1, [100]));
            A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(
                    Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml),
                    ])
                );
            A.CallTo(() => fakeCmsProvider.GetProfileAsync(100, A<string?>._))
                .Returns(
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml)
                    )
                );

            var service = CreateService(fakeCmsProvider);
            var parsedHeader = new ParsedProfileHeader("School", "StudentProfile", ProfileUsageType.Readable);

            var result = await service.ResolveProfileAsync(
                parsedHeader: parsedHeader,
                method: RequestMethod.GET,
                projectName: "Ed-Fi",
                resourceName: "Student",
                applicationId: 1,
                tenantId: null
            );

            result.IsSuccess.Should().BeFalse();
            result.Error!.StatusCode.Should().Be(400);
            result.Error.Errors.Should().Contain(e => e.Contains("does not match"));
        }

        [Test]
        public async Task It_fails_when_readable_header_used_with_POST()
        {
            var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => fakeCmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(new ApplicationProfileInfo(1, [100]));
            A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(
                    Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml),
                    ])
                );
            A.CallTo(() => fakeCmsProvider.GetProfileAsync(100, A<string?>._))
                .Returns(
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml)
                    )
                );

            var service = CreateService(fakeCmsProvider);
            var parsedHeader = new ParsedProfileHeader(
                "Student",
                "StudentProfile",
                ProfileUsageType.Readable
            );

            var result = await service.ResolveProfileAsync(
                parsedHeader: parsedHeader,
                method: RequestMethod.POST,
                projectName: "Ed-Fi",
                resourceName: "Student",
                applicationId: 1,
                tenantId: null
            );

            result.IsSuccess.Should().BeFalse();
            result.Error!.StatusCode.Should().Be(400);
            result.Error.Errors.Should().Contain(e => e.Contains("readable cannot be used with POST"));
        }

        [Test]
        public async Task It_fails_when_writable_header_used_with_GET()
        {
            var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => fakeCmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(new ApplicationProfileInfo(1, [100]));
            A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(
                    Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml),
                    ])
                );
            A.CallTo(() => fakeCmsProvider.GetProfileAsync(100, A<string?>._))
                .Returns(
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml)
                    )
                );

            var service = CreateService(fakeCmsProvider);
            var parsedHeader = new ParsedProfileHeader(
                "Student",
                "StudentProfile",
                ProfileUsageType.Writable
            );

            var result = await service.ResolveProfileAsync(
                parsedHeader: parsedHeader,
                method: RequestMethod.GET,
                projectName: "Ed-Fi",
                resourceName: "Student",
                applicationId: 1,
                tenantId: null
            );

            result.IsSuccess.Should().BeFalse();
            result.Error!.StatusCode.Should().Be(400);
            result.Error.Errors.Should().Contain(e => e.Contains("writable cannot be used with GET"));
        }

        [Test]
        public async Task It_fails_when_profile_has_no_read_content_type_for_GET()
        {
            var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => fakeCmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(new ApplicationProfileInfo(1, [100]));
            A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(
                    Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                        new CmsProfileResponse(100, "WriteOnlyProfile", WriteOnlyProfileXml),
                    ])
                );
            A.CallTo(() => fakeCmsProvider.GetProfileAsync(100, A<string?>._))
                .Returns(
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(100, "WriteOnlyProfile", WriteOnlyProfileXml)
                    )
                );

            var service = CreateService(fakeCmsProvider);
            var parsedHeader = new ParsedProfileHeader(
                "Student",
                "WriteOnlyProfile",
                ProfileUsageType.Readable
            );

            var result = await service.ResolveProfileAsync(
                parsedHeader: parsedHeader,
                method: RequestMethod.GET,
                projectName: "Ed-Fi",
                resourceName: "Student",
                applicationId: 1,
                tenantId: null
            );

            result.IsSuccess.Should().BeFalse();
            result.Error!.StatusCode.Should().Be(405);
        }

        [Test]
        public async Task It_fails_when_profile_has_no_write_content_type_for_POST()
        {
            var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => fakeCmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(new ApplicationProfileInfo(1, [100]));
            A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(
                    Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                        new CmsProfileResponse(100, "ReadOnlyProfile", ReadOnlyProfileXml),
                    ])
                );
            A.CallTo(() => fakeCmsProvider.GetProfileAsync(100, A<string?>._))
                .Returns(
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(100, "ReadOnlyProfile", ReadOnlyProfileXml)
                    )
                );

            var service = CreateService(fakeCmsProvider);
            var parsedHeader = new ParsedProfileHeader(
                "Student",
                "ReadOnlyProfile",
                ProfileUsageType.Writable
            );

            var result = await service.ResolveProfileAsync(
                parsedHeader: parsedHeader,
                method: RequestMethod.POST,
                projectName: "Ed-Fi",
                resourceName: "Student",
                applicationId: 1,
                tenantId: null
            );

            result.IsSuccess.Should().BeFalse();
            result.Error!.StatusCode.Should().Be(405);
        }
    }

    [TestFixture]
    public class Given_Implicit_Profile_Selection : CachedProfileServiceTests
    {
        [Test]
        public async Task It_returns_implicit_profile_when_single_applicable_profile_is_not_explicitly_selected()
        {
            var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => fakeCmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(new ApplicationProfileInfo(1, [100]));
            A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(
                    Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml),
                    ])
                );
            A.CallTo(() => fakeCmsProvider.GetProfileAsync(100, A<string?>._))
                .Returns(
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml)
                    )
                );

            var service = CreateService(fakeCmsProvider);

            var result = await service.ResolveProfileAsync(
                parsedHeader: null,
                method: RequestMethod.GET,
                projectName: "Ed-Fi",
                resourceName: "Student",
                applicationId: 1,
                tenantId: null
            );

            result.IsSuccess.Should().BeTrue();
            result.ProfileContext.Should().NotBeNull();
            result.ProfileContext!.ProfileName.Should().Be("StudentProfile");
            result.ProfileContext.ContentType.Should().Be(ProfileContentType.Read);
            result.ProfileContext.WasExplicitlySpecified.Should().BeFalse();
        }

        [Test]
        public async Task It_returns_no_profile_when_resource_not_covered()
        {
            var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => fakeCmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(new ApplicationProfileInfo(1, [100]));
            A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(
                    Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml),
                    ])
                );
            A.CallTo(() => fakeCmsProvider.GetProfileAsync(100, A<string?>._))
                .Returns(
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml)
                    )
                );

            var service = CreateService(fakeCmsProvider);

            var result = await service.ResolveProfileAsync(
                parsedHeader: null,
                method: RequestMethod.GET,
                projectName: "Ed-Fi",
                resourceName: "School",
                applicationId: 1,
                tenantId: null
            );

            result.IsSuccess.Should().BeTrue();
            result.ProfileContext.Should().BeNull();
        }

        [Test]
        public async Task It_returns_error_when_multiple_profiles_apply()
        {
            var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => fakeCmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(new ApplicationProfileInfo(1, [100, 101]));
            A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(
                    Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml),
                        new CmsProfileResponse(101, "ReadOnlyProfile", ReadOnlyProfileXml),
                    ])
                );
            A.CallTo(() => fakeCmsProvider.GetProfileAsync(100, A<string?>._))
                .Returns(
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml)
                    )
                );
            A.CallTo(() => fakeCmsProvider.GetProfileAsync(101, A<string?>._))
                .Returns(
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(101, "ReadOnlyProfile", ReadOnlyProfileXml)
                    )
                );

            var service = CreateService(fakeCmsProvider);

            var result = await service.ResolveProfileAsync(
                parsedHeader: null,
                method: RequestMethod.GET,
                projectName: "Ed-Fi",
                resourceName: "Student",
                applicationId: 1,
                tenantId: null
            );

            result.IsSuccess.Should().BeFalse();
            result.Error!.StatusCode.Should().Be(403);
            result
                .Error.Errors.Should()
                .Contain(e => e.Contains("profile-specific content types is required"));
        }

        [Test]
        public async Task It_returns_implicit_profile_when_multiple_profiles_are_assigned_but_only_one_applies()
        {
            var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => fakeCmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(new ApplicationProfileInfo(1, [100, 101]));
            A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(
                    Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                        new CmsProfileResponse(100, "SchoolProfile", SchoolProfileXml),
                        new CmsProfileResponse(101, "StudentProfile", StudentProfileXml),
                    ])
                );
            A.CallTo(() => fakeCmsProvider.GetProfileAsync(100, A<string?>._))
                .Returns(
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(100, "SchoolProfile", SchoolProfileXml)
                    )
                );
            A.CallTo(() => fakeCmsProvider.GetProfileAsync(101, A<string?>._))
                .Returns(
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(101, "StudentProfile", StudentProfileXml)
                    )
                );

            var service = CreateService(fakeCmsProvider);

            var result = await service.ResolveProfileAsync(
                parsedHeader: null,
                method: RequestMethod.GET,
                projectName: "Ed-Fi",
                resourceName: "School",
                applicationId: 1,
                tenantId: null
            );

            result.IsSuccess.Should().BeTrue();
            result.ProfileContext.Should().NotBeNull();
            result.ProfileContext!.ProfileName.Should().Be("SchoolProfile");
            result.ProfileContext.ContentType.Should().Be(ProfileContentType.Read);
            result.ProfileContext.WasExplicitlySpecified.Should().BeFalse();
        }

        [Test]
        public async Task It_returns_no_profile_when_assigned_profiles_do_not_support_the_method()
        {
            var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => fakeCmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(new ApplicationProfileInfo(1, [100]));
            A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(
                    Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                        new CmsProfileResponse(100, "WriteOnlyProfile", WriteOnlyProfileXml),
                    ])
                );
            A.CallTo(() => fakeCmsProvider.GetProfileAsync(100, A<string?>._))
                .Returns(
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(100, "WriteOnlyProfile", WriteOnlyProfileXml)
                    )
                );

            var service = CreateService(fakeCmsProvider);

            var result = await service.ResolveProfileAsync(
                parsedHeader: null,
                method: RequestMethod.GET,
                projectName: "Ed-Fi",
                resourceName: "Student",
                applicationId: 1,
                tenantId: null
            );

            result.IsSuccess.Should().BeTrue();
            result.ProfileContext.Should().BeNull();
        }
    }

    [TestFixture]
    public class Given_Resource_Not_In_Profile : CachedProfileServiceTests
    {
        [Test]
        public async Task It_allows_explicit_profile_when_assigned_profiles_do_not_apply_to_the_resource()
        {
            var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => fakeCmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(new ApplicationProfileInfo(1, [101]));
            A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(
                    Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml),
                        new CmsProfileResponse(101, "SchoolProfile", SchoolProfileXml),
                    ])
                );
            A.CallTo(() => fakeCmsProvider.GetProfileAsync(100, A<string?>._))
                .Returns(
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml)
                    )
                );
            A.CallTo(() => fakeCmsProvider.GetProfileAsync(101, A<string?>._))
                .Returns(
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(101, "SchoolProfile", SchoolProfileXml)
                    )
                );

            var service = CreateService(fakeCmsProvider);
            var parsedHeader = new ParsedProfileHeader(
                "Student",
                "StudentProfile",
                ProfileUsageType.Readable
            );

            var result = await service.ResolveProfileAsync(
                parsedHeader: parsedHeader,
                method: RequestMethod.GET,
                projectName: "Ed-Fi",
                resourceName: "Student",
                applicationId: 1,
                tenantId: null
            );

            result.IsSuccess.Should().BeTrue();
            result.ProfileContext.Should().NotBeNull();
            result.ProfileContext!.ProfileName.Should().Be("StudentProfile");
            result.ProfileContext.ContentType.Should().Be(ProfileContentType.Read);
            result.ProfileContext.WasExplicitlySpecified.Should().BeTrue();
        }

        [Test]
        public async Task It_fails_when_requested_resource_not_in_profile()
        {
            var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => fakeCmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(new ApplicationProfileInfo(1, [100]));
            A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(
                    Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml),
                    ])
                );
            A.CallTo(() => fakeCmsProvider.GetProfileAsync(100, A<string?>._))
                .Returns(
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml)
                    )
                );

            var service = CreateService(fakeCmsProvider);
            var parsedHeader = new ParsedProfileHeader("School", "StudentProfile", ProfileUsageType.Readable);

            var result = await service.ResolveProfileAsync(
                parsedHeader: parsedHeader,
                method: RequestMethod.GET,
                projectName: "Ed-Fi",
                resourceName: "School",
                applicationId: 1,
                tenantId: null
            );

            result.IsSuccess.Should().BeFalse();
            result.Error!.StatusCode.Should().Be(400);
            result.Error.Errors.Should().Contain(e => e.Contains("not accessible"));
        }

        [Test]
        public async Task It_returns_invalid_profile_usage_when_assigned_profiles_do_not_apply()
        {
            var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => fakeCmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(new ApplicationProfileInfo(1, [100, 101]));
            A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(
                    Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml),
                        new CmsProfileResponse(101, "ReadOnlyProfile", ReadOnlyProfileXml),
                    ])
                );
            A.CallTo(() => fakeCmsProvider.GetProfileAsync(100, A<string?>._))
                .Returns(
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml)
                    )
                );
            A.CallTo(() => fakeCmsProvider.GetProfileAsync(101, A<string?>._))
                .Returns(
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(101, "ReadOnlyProfile", ReadOnlyProfileXml)
                    )
                );

            var service = CreateService(fakeCmsProvider);
            var parsedHeader = new ParsedProfileHeader("School", "StudentProfile", ProfileUsageType.Readable);

            var result = await service.ResolveProfileAsync(
                parsedHeader: parsedHeader,
                method: RequestMethod.GET,
                projectName: "Ed-Fi",
                resourceName: "School",
                applicationId: 1,
                tenantId: null
            );

            result.IsSuccess.Should().BeFalse();
            result.Error!.StatusCode.Should().Be(400);
            result.Error.ErrorType.Should().Be("urn:ed-fi:api:profile:invalid-profile-usage");
        }

        [Test]
        public async Task It_recommends_only_profiles_that_support_the_requested_resource_and_method()
        {
            var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => fakeCmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(new ApplicationProfileInfo(1, [100, 101, 102]));
            A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(
                    Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml),
                        new CmsProfileResponse(101, "SchoolProfile", SchoolProfileXml),
                        new CmsProfileResponse(102, "WriteOnlyProfile", WriteOnlyProfileXml),
                    ])
                );
            A.CallTo(() => fakeCmsProvider.GetProfileAsync(100, A<string?>._))
                .Returns(
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml)
                    )
                );
            A.CallTo(() => fakeCmsProvider.GetProfileAsync(101, A<string?>._))
                .Returns(
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(101, "SchoolProfile", SchoolProfileXml)
                    )
                );
            A.CallTo(() => fakeCmsProvider.GetProfileAsync(102, A<string?>._))
                .Returns(
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(102, "WriteOnlyProfile", WriteOnlyProfileXml)
                    )
                );

            var service = CreateService(fakeCmsProvider);
            var parsedHeader = new ParsedProfileHeader("School", "StudentProfile", ProfileUsageType.Readable);

            var result = await service.ResolveProfileAsync(
                parsedHeader: parsedHeader,
                method: RequestMethod.GET,
                projectName: "Ed-Fi",
                resourceName: "School",
                applicationId: 1,
                tenantId: null
            );

            result.IsSuccess.Should().BeFalse();
            result.Error!.StatusCode.Should().Be(403);
            result.Error.Errors.Should().ContainSingle();
            result
                .Error.Errors[0]
                .Should()
                .Contain("application/vnd.ed-fi.school.schoolprofile.readable+json");
            result
                .Error.Errors[0]
                .Should()
                .NotContain("application/vnd.ed-fi.school.studentprofile.readable+json");
            result
                .Error.Errors[0]
                .Should()
                .NotContain("application/vnd.ed-fi.school.writeonlyprofile.readable+json");
        }

        [Test]
        public async Task It_returns_profile_not_found_when_explicit_profile_does_not_exist()
        {
            var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => fakeCmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(new ApplicationProfileInfo(1, [101]));
            A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(
                    Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                        new CmsProfileResponse(101, "SchoolProfile", SchoolProfileXml),
                    ])
                );

            var service = CreateService(fakeCmsProvider);
            var parsedHeader = new ParsedProfileHeader(
                "Student",
                "MissingProfile",
                ProfileUsageType.Readable
            );

            var result = await service.ResolveProfileAsync(
                parsedHeader: parsedHeader,
                method: RequestMethod.GET,
                projectName: "Ed-Fi",
                resourceName: "Student",
                applicationId: 1,
                tenantId: null
            );

            result.IsSuccess.Should().BeFalse();
            result.Error!.StatusCode.Should().Be(406);
            result.Error.ErrorType.Should().Be("urn:ed-fi:api:profile:invalid-profile-usage");
        }
    }

    [TestFixture]
    public class Given_Profile_Catalog : CachedProfileServiceTests
    {
        [TestFixture]
        public class Given_No_Profiles_Exist : Given_Profile_Catalog
        {
            [Test]
            public async Task It_returns_empty_list_when_CMS_returns_no_profiles()
            {
                var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
                A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                    .Returns(Task.FromResult<IReadOnlyList<CmsProfileResponse>>([]));

                var service = CreateService(fakeCmsProvider);

                var result = await service.GetProfileNamesAsync(null);

                result.Should().NotBeNull();
                result.Should().BeEmpty();
            }

            [Test]
            public async Task It_returns_null_for_any_profile_definition_lookup()
            {
                var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
                A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                    .Returns(Task.FromResult<IReadOnlyList<CmsProfileResponse>>([]));

                var service = CreateService(fakeCmsProvider);

                var result = await service.GetProfileDefinitionAsync("NonExistent", null);

                result.Should().BeNull();
            }
        }

        [TestFixture]
        public class Given_Profiles_Exist : Given_Profile_Catalog
        {
            [Test]
            public async Task It_returns_list_of_profile_names()
            {
                var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
                A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                    .Returns(
                        Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                            new CmsProfileResponse(1, "StudentProfile", StudentProfileXml),
                            new CmsProfileResponse(2, "SchoolProfile", SchoolProfileXml),
                        ])
                    );
                A.CallTo(() => fakeCmsProvider.GetProfileAsync(1, A<string?>._))
                    .Returns(
                        Task.FromResult<CmsProfileResponse?>(
                            new CmsProfileResponse(1, "StudentProfile", StudentProfileXml)
                        )
                    );
                A.CallTo(() => fakeCmsProvider.GetProfileAsync(2, A<string?>._))
                    .Returns(
                        Task.FromResult<CmsProfileResponse?>(
                            new CmsProfileResponse(2, "SchoolProfile", SchoolProfileXml)
                        )
                    );

                var service = CreateService(fakeCmsProvider);

                var result = await service.GetProfileNamesAsync(null);

                result.Should().HaveCount(2);
                result.Should().Contain("StudentProfile");
                result.Should().Contain("SchoolProfile");
            }

            [Test]
            public async Task It_provides_case_insensitive_profile_definition_lookup()
            {
                var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
                A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                    .Returns(
                        Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                            new CmsProfileResponse(1, "StudentProfile", StudentProfileXml),
                        ])
                    );
                A.CallTo(() => fakeCmsProvider.GetProfileAsync(1, A<string?>._))
                    .Returns(
                        Task.FromResult<CmsProfileResponse?>(
                            new CmsProfileResponse(1, "StudentProfile", StudentProfileXml)
                        )
                    );

                var service = CreateService(fakeCmsProvider);

                var definition1 = await service.GetProfileDefinitionAsync("studentprofile", null);
                var definition2 = await service.GetProfileDefinitionAsync("STUDENTPROFILE", null);
                var definition3 = await service.GetProfileDefinitionAsync("StudentProfile", null);

                definition1.Should().NotBeNull();
                definition2.Should().NotBeNull();
                definition3.Should().NotBeNull();
                definition1!.ProfileName.Should().Be("StudentProfile");
            }

            [Test]
            public async Task It_skips_invalid_profile_definitions()
            {
                var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
                A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                    .Returns(
                        Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                            new CmsProfileResponse(1, "StudentProfile", StudentProfileXml),
                            new CmsProfileResponse(2, "InvalidProfile", InvalidProfileXml),
                            new CmsProfileResponse(3, "SchoolProfile", SchoolProfileXml),
                        ])
                    );
                A.CallTo(() => fakeCmsProvider.GetProfileAsync(1, A<string?>._))
                    .Returns(
                        Task.FromResult<CmsProfileResponse?>(
                            new CmsProfileResponse(1, "StudentProfile", StudentProfileXml)
                        )
                    );
                A.CallTo(() => fakeCmsProvider.GetProfileAsync(2, A<string?>._))
                    .Returns(
                        Task.FromResult<CmsProfileResponse?>(
                            new CmsProfileResponse(2, "InvalidProfile", InvalidProfileXml)
                        )
                    );
                A.CallTo(() => fakeCmsProvider.GetProfileAsync(3, A<string?>._))
                    .Returns(
                        Task.FromResult<CmsProfileResponse?>(
                            new CmsProfileResponse(3, "SchoolProfile", SchoolProfileXml)
                        )
                    );

                var service = CreateService(fakeCmsProvider);

                var result = await service.GetProfileNamesAsync(null);

                result.Should().HaveCount(2);
                result.Should().Contain("StudentProfile");
                result.Should().Contain("SchoolProfile");
                result.Should().NotContain("InvalidProfile");
            }

            [Test]
            public async Task It_includes_profiles_with_warnings_only()
            {
                // Arrange - Set up fake CMS provider
                var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
                A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                    .Returns(
                        Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                            new CmsProfileResponse(1, "StudentProfile", StudentProfileXml),
                            new CmsProfileResponse(2, "WarningProfile", WarningProfileXml),
                        ])
                    );
                A.CallTo(() => fakeCmsProvider.GetProfileAsync(1, A<string?>._))
                    .Returns(
                        Task.FromResult<CmsProfileResponse?>(
                            new CmsProfileResponse(1, "StudentProfile", StudentProfileXml)
                        )
                    );
                A.CallTo(() => fakeCmsProvider.GetProfileAsync(2, A<string?>._))
                    .Returns(
                        Task.FromResult<CmsProfileResponse?>(
                            new CmsProfileResponse(2, "WarningProfile", WarningProfileXml)
                        )
                    );

                // Arrange - Set up validator that returns warnings for WarningProfile
                var fakeValidator = A.Fake<IProfileDataValidator>();
                A.CallTo(() =>
                        fakeValidator.Validate(
                            A<ProfileDefinition>.That.Matches(p => p.ProfileName == "StudentProfile"),
                            A<IEffectiveApiSchemaProvider>._,
                            A<ProfileCollectionItemKeys>._
                        )
                    )
                    .Returns(ProfileValidationResult.Success);

                A.CallTo(() =>
                        fakeValidator.Validate(
                            A<ProfileDefinition>.That.Matches(p => p.ProfileName == "WarningProfile"),
                            A<IEffectiveApiSchemaProvider>._,
                            A<ProfileCollectionItemKeys>._
                        )
                    )
                    .Returns(
                        new ProfileValidationResult([
                            new ValidationFailure(
                                ValidationSeverity.Warning,
                                "WarningProfile",
                                "School",
                                "schoolId",
                                "ExcludeOnly excluding identity member"
                            ),
                        ])
                    );

                var service = CreateService(fakeCmsProvider, profileDataValidator: fakeValidator);

                // Act
                var profileNames = await service.GetProfileNamesAsync(null);
                var profileDefinition = await service.GetProfileDefinitionAsync("WarningProfile", null);

                // Assert - Profile with warnings should be included in catalog
                profileNames.Should().HaveCount(2);
                profileNames.Should().Contain("StudentProfile");
                profileNames.Should().Contain("WarningProfile");

                // Assert - Profile with warnings should be retrievable
                profileDefinition.Should().NotBeNull();
                profileDefinition!.ProfileName.Should().Be("WarningProfile");
                profileDefinition.Resources.Should().HaveCount(1);
                profileDefinition.Resources[0].ResourceName.Should().Be("School");
            }

            [Test]
            public async Task It_excludes_profiles_with_errors_even_if_warnings_present()
            {
                // Arrange - Set up fake CMS provider
                var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
                A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                    .Returns(
                        Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                            new CmsProfileResponse(1, "StudentProfile", StudentProfileXml),
                            new CmsProfileResponse(2, "ErrorProfile", ErrorProfileXml),
                        ])
                    );
                A.CallTo(() => fakeCmsProvider.GetProfileAsync(1, A<string?>._))
                    .Returns(
                        Task.FromResult<CmsProfileResponse?>(
                            new CmsProfileResponse(1, "StudentProfile", StudentProfileXml)
                        )
                    );
                A.CallTo(() => fakeCmsProvider.GetProfileAsync(2, A<string?>._))
                    .Returns(
                        Task.FromResult<CmsProfileResponse?>(
                            new CmsProfileResponse(2, "ErrorProfile", ErrorProfileXml)
                        )
                    );

                // Arrange - Set up validator that returns both errors and warnings
                var fakeValidator = A.Fake<IProfileDataValidator>();
                A.CallTo(() =>
                        fakeValidator.Validate(
                            A<ProfileDefinition>.That.Matches(p => p.ProfileName == "StudentProfile"),
                            A<IEffectiveApiSchemaProvider>._,
                            A<ProfileCollectionItemKeys>._
                        )
                    )
                    .Returns(ProfileValidationResult.Success);

                A.CallTo(() =>
                        fakeValidator.Validate(
                            A<ProfileDefinition>.That.Matches(p => p.ProfileName == "ErrorProfile"),
                            A<IEffectiveApiSchemaProvider>._,
                            A<ProfileCollectionItemKeys>._
                        )
                    )
                    .Returns(
                        new ProfileValidationResult([
                            new ValidationFailure(
                                ValidationSeverity.Error,
                                "ErrorProfile",
                                "School",
                                "invalidProperty",
                                "Property does not exist"
                            ),
                            new ValidationFailure(
                                ValidationSeverity.Warning,
                                "ErrorProfile",
                                "School",
                                "schoolId",
                                "ExcludeOnly excluding identity member"
                            ),
                        ])
                    );

                var service = CreateService(fakeCmsProvider, profileDataValidator: fakeValidator);

                // Act
                var profileNames = await service.GetProfileNamesAsync(null);
                var profileDefinition = await service.GetProfileDefinitionAsync("ErrorProfile", null);

                // Assert - Profile with errors should be excluded from catalog
                profileNames.Should().HaveCount(1);
                profileNames.Should().Contain("StudentProfile");
                profileNames.Should().NotContain("ErrorProfile");

                // Assert - Profile with errors should not be retrievable
                profileDefinition.Should().BeNull();
            }

            [Test]
            public async Task It_preserves_original_case_in_profile_names()
            {
                var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
                A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                    .Returns(
                        Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                            new CmsProfileResponse(1, "StudentProfile", StudentProfileXml),
                        ])
                    );
                A.CallTo(() => fakeCmsProvider.GetProfileAsync(1, A<string?>._))
                    .Returns(
                        Task.FromResult<CmsProfileResponse?>(
                            new CmsProfileResponse(1, "StudentProfile", StudentProfileXml)
                        )
                    );

                var service = CreateService(fakeCmsProvider);

                var result = await service.GetProfileNamesAsync(null);

                result.Should().Contain("StudentProfile");
                result.Should().NotContain("studentprofile");
            }

            [Test]
            public async Task It_returns_profile_definition_with_correct_resources()
            {
                var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
                A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                    .Returns(
                        Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                            new CmsProfileResponse(1, "StudentProfile", StudentProfileXml),
                        ])
                    );
                A.CallTo(() => fakeCmsProvider.GetProfileAsync(1, A<string?>._))
                    .Returns(
                        Task.FromResult<CmsProfileResponse?>(
                            new CmsProfileResponse(1, "StudentProfile", StudentProfileXml)
                        )
                    );

                var service = CreateService(fakeCmsProvider);

                var definition = await service.GetProfileDefinitionAsync("StudentProfile", null);

                definition.Should().NotBeNull();
                definition!.ProfileName.Should().Be("StudentProfile");
                definition.Resources.Should().HaveCount(1);
                definition.Resources[0].ResourceName.Should().Be("Student");
            }
        }

        [TestFixture]
        public class Given_Caching_Behavior : Given_Profile_Catalog
        {
            [Test]
            public async Task It_caches_catalog_and_returns_same_result()
            {
                var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
                A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._))
                    .Returns(
                        Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                            new CmsProfileResponse(1, "StudentProfile", StudentProfileXml),
                        ])
                    );
                A.CallTo(() => fakeCmsProvider.GetProfileAsync(1, A<string?>._))
                    .Returns(
                        Task.FromResult<CmsProfileResponse?>(
                            new CmsProfileResponse(1, "StudentProfile", StudentProfileXml)
                        )
                    );

                var sharedCache = CreateHybridCache();
                var service = CreateService(fakeCmsProvider, sharedCache);

                var result1 = await service.GetProfileNamesAsync(null);
                var result2 = await service.GetProfileNamesAsync(null);

                A.CallTo(() => fakeCmsProvider.GetProfilesAsync(A<string?>._)).MustHaveHappenedOnceExactly();

                result1.Should().BeEquivalentTo(result2);
            }

            [Test]
            public async Task It_uses_separate_cache_keys_per_tenant()
            {
                var fakeCmsProvider = A.Fake<IProfileCmsProvider>();
                A.CallTo(() => fakeCmsProvider.GetProfilesAsync("tenant1"))
                    .Returns(
                        Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                            new CmsProfileResponse(1, "StudentProfile", StudentProfileXml),
                        ])
                    );
                A.CallTo(() => fakeCmsProvider.GetProfilesAsync("tenant2"))
                    .Returns(
                        Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                            new CmsProfileResponse(1, "SchoolProfile", SchoolProfileXml),
                        ])
                    );
                A.CallTo(() => fakeCmsProvider.GetProfileAsync(1, "tenant1"))
                    .Returns(
                        Task.FromResult<CmsProfileResponse?>(
                            new CmsProfileResponse(1, "StudentProfile", StudentProfileXml)
                        )
                    );
                A.CallTo(() => fakeCmsProvider.GetProfileAsync(1, "tenant2"))
                    .Returns(
                        Task.FromResult<CmsProfileResponse?>(
                            new CmsProfileResponse(1, "SchoolProfile", SchoolProfileXml)
                        )
                    );

                var sharedCache = CreateHybridCache();
                var service = CreateService(fakeCmsProvider, sharedCache);

                var result1 = await service.GetProfileNamesAsync("tenant1");
                var result2 = await service.GetProfileNamesAsync("tenant2");

                result1.Should().Contain("StudentProfile");
                result1.Should().NotContain("SchoolProfile");
                result2.Should().Contain("SchoolProfile");
                result2.Should().NotContain("StudentProfile");
            }
        }

        [TestFixture]
        public class Given_CachedProfileStore_TryGetProfile : Given_Profile_Catalog
        {
            [Test]
            public void It_returns_false_when_profile_not_found()
            {
                var store = new CachedProfileStore(
                    new Dictionary<string, ProfileDefinition>(StringComparer.OrdinalIgnoreCase),
                    new Dictionary<long, string>()
                );

                var result = store.TryGetByName("NonExistent", out var definition);

                result.Should().BeFalse();
                definition.Should().BeNull();
            }

            [Test]
            public void It_returns_true_and_definition_when_profile_found()
            {
                var profileDef = ProfileDefinitionParser.Parse(StudentProfileXml).Definition!;
                var store = new CachedProfileStore(
                    new Dictionary<string, ProfileDefinition>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["StudentProfile"] = profileDef,
                    },
                    new Dictionary<long, string> { [1] = "StudentProfile" }
                );

                var result = store.TryGetByName("StudentProfile", out var definition);

                result.Should().BeTrue();
                definition.Should().NotBeNull();
                definition!.ProfileName.Should().Be("StudentProfile");
            }

            [Test]
            public void It_returns_true_for_id_lookup()
            {
                var profileDef = ProfileDefinitionParser.Parse(StudentProfileXml).Definition!;
                var store = new CachedProfileStore(
                    new Dictionary<string, ProfileDefinition>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["StudentProfile"] = profileDef,
                    },
                    new Dictionary<long, string> { [100] = "StudentProfile" }
                );

                var result = store.TryGetById(100, out var definition);

                result.Should().BeTrue();
                definition.Should().NotBeNull();
                definition!.ProfileName.Should().Be("StudentProfile");
            }
        }
    }

    /// <summary>
    /// Regression fixtures for CMS failures (DMS-1557). They run through the real provider and the
    /// production response handler over a scripted CMS, because a faked provider that throws would
    /// pass on the pre-fix code: the old service never swallowed exceptions, the old provider did.
    /// CMS serves StudentProfile (id 5, IncludeOnly on Student) and SchoolProfile (id 6), and
    /// application 7 is assigned StudentProfile.
    /// </summary>
    public abstract class Given_A_Cms_Backed_Profile_Service : CachedProfileServiceTests
    {
        protected const string CatalogPath = "/v3/profiles";
        protected const string StudentProfilePath = "/v3/profiles/5";
        protected const string SchoolProfilePath = "/v3/profiles/6";
        protected const string ApplicationPath = "/v3/applications/7";
        protected const long ApplicationId = 7;

        private protected CmsProfileHttpDouble Cms { get; private set; } = null!;

        protected HybridCache Cache { get; private set; } = null!;

        private protected CachedProfileService Service { get; private set; } = null!;

        private protected static CmsReply InternalServerError =>
            CmsReply.Status(HttpStatusCode.InternalServerError);

        [SetUp]
        public async Task CreateCmsBackedService()
        {
            Cms = new CmsProfileHttpDouble();
            Cms.Serve(
                CatalogPath,
                CmsReply.Json("""[{"id":5,"name":"StudentProfile"},{"id":6,"name":"SchoolProfile"}]""")
            );
            Cms.Serve(StudentProfilePath, CmsReply.Json(ProfileJson(5, "StudentProfile", StudentProfileXml)));
            Cms.Serve(SchoolProfilePath, CmsReply.Json(ProfileJson(6, "SchoolProfile", SchoolProfileXml)));
            Cms.Serve(
                ApplicationPath,
                CmsReply.Json(
                    """{"id":7,"applicationName":"App","vendorId":1,"claimSetName":"SIS","educationOrganizationIds":[],"dataStoreIds":[],"profileIds":[5]}"""
                )
            );

            Cache = CreateHybridCache();
            Service = CreateService(Cms.CreateProvider(), Cache);

            await Act();
        }

        [TearDown]
        public void DisposeCms() => Cms.Dispose();

        protected abstract Task Act();

        protected Task<ProfileResolutionResult> ImplicitGet(string? tenantId = null) =>
            Service.ResolveProfileAsync(null, RequestMethod.GET, "Ed-Fi", "Student", ApplicationId, tenantId);

        protected Task<ProfileResolutionResult> ExplicitGet(string? tenantId = null) =>
            Service.ResolveProfileAsync(
                new ParsedProfileHeader("Student", "StudentProfile", ProfileUsageType.Readable),
                RequestMethod.GET,
                "Ed-Fi",
                "Student",
                ApplicationId,
                tenantId
            );

        protected Task<ProfileResolutionResult> ExplicitPost(string? tenantId = null) =>
            Service.ResolveProfileAsync(
                new ParsedProfileHeader("Student", "StudentProfile", ProfileUsageType.Writable),
                RequestMethod.POST,
                "Ed-Fi",
                "Student",
                ApplicationId,
                tenantId
            );

        protected static async Task<Exception?> CaptureFailure(Func<Task> call)
        {
            try
            {
                await call();
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        protected static void AssertExplicitStudentProfile(ProfileResolutionResult result)
        {
            result.IsSuccess.Should().BeTrue();
            result.ProfileContext!.ProfileName.Should().Be("StudentProfile");
            result.ProfileContext.WasExplicitlySpecified.Should().BeTrue();
        }

        protected static void AssertImplicitStudentProfile(ProfileResolutionResult result)
        {
            result.IsSuccess.Should().BeTrue();
            result.ProfileContext!.ProfileName.Should().Be("StudentProfile");
            result.ProfileContext.WasExplicitlySpecified.Should().BeFalse();
            result
                .ProfileContext.ResourceProfile.ReadContentType!.MemberSelection.Should()
                .Be(MemberSelection.IncludeOnly);
        }

        private static string ProfileJson(long id, string name, string definition) =>
            JsonSerializer.Serialize(
                new
                {
                    id,
                    name,
                    definition,
                }
            );
    }

    /// <summary>
    /// The ticket's failure: one CMS call fails once. The failure must not be cached as "absent"
    /// or "no profiles"; the very next request recovers without waiting for expiry, and the
    /// successful result is cached.
    /// </summary>
    [TestFixture(CatalogPath, HttpStatusCode.InternalServerError)]
    [TestFixture(StudentProfilePath, HttpStatusCode.InternalServerError)]
    [TestFixture(ApplicationPath, HttpStatusCode.InternalServerError)]
    // The application id comes from a resolved client, so CMS not finding it is a failure too,
    // never a cached "no profiles assigned".
    [TestFixture(ApplicationPath, HttpStatusCode.NotFound)]
    public class Given_A_Cms_Endpoint_That_Fails_Once(string failingPath, HttpStatusCode failureStatus)
        : Given_A_Cms_Backed_Profile_Service
    {
        private Exception? _firstFailure;
        private ProfileResolutionResult _explicitResult = null!;
        private ProfileResolutionResult _implicitResult = null!;
        private int _failingPathRequestsBeforeFourthCall;
        private int _requestsBeforeFourthCall;
        private int _requestsAfterFourthCall;

        protected override async Task Act()
        {
            Cms.FailTimes(failingPath, CmsReply.Status(failureStatus), times: 1);

            _firstFailure = await CaptureFailure(() => ImplicitGet());
            _explicitResult = await ExplicitGet();
            _implicitResult = await ImplicitGet();

            _failingPathRequestsBeforeFourthCall = Cms.RequestCount(failingPath);
            _requestsBeforeFourthCall = Cms.Requests.Count;
            await ImplicitGet();
            _requestsAfterFourthCall = Cms.Requests.Count;
        }

        [Test]
        public void It_throws_profile_data_unavailable_for_the_first_request()
        {
            _firstFailure.Should().BeOfType<ProfileDataUnavailableException>();
        }

        [Test]
        public void It_resolves_the_explicit_profile_on_the_next_request()
        {
            AssertExplicitStudentProfile(_explicitResult);
        }

        [Test]
        public void It_applies_the_assigned_profile_implicitly_after_recovery()
        {
            AssertImplicitStudentProfile(_implicitResult);
        }

        [Test]
        public void It_does_not_cache_the_failure()
        {
            _failingPathRequestsBeforeFourthCall.Should().Be(2);
        }

        [Test]
        public void It_caches_the_successful_result()
        {
            _requestsAfterFourthCall.Should().Be(_requestsBeforeFourthCall);
        }
    }

    /// <summary>
    /// The catalog is all-or-nothing, so its per-profile fetches are bounded: a catalog larger than the
    /// bound never has more than the bound in flight against CMS, and still loads completely.
    /// </summary>
    [TestFixture]
    public class Given_A_Catalog_Larger_Than_The_Fetch_Bound : Given_A_Cms_Backed_Profile_Service
    {
        private const int ProfileCount = CachedProfileService.MaxConcurrentProfileFetches * 3;

        private int _inFlightWhileHeld;
        private IReadOnlyList<string> _profileNames = [];
        private readonly List<string> _detailPaths = [];

        protected override async Task Act()
        {
            List<object> listed = [];
            List<(CmsGate Gate, CmsReply Reply)> gates = [];
            for (int index = 0; index < ProfileCount; index++)
            {
                long id = 100 + index;
                string name = $"Profile{index}";
                string path = $"/v3/profiles/{id}";
                listed.Add(new { id, name });
                _detailPaths.Add(path);
                CmsReply reply = CmsReply.Json(
                    JsonSerializer.Serialize(
                        new
                        {
                            id,
                            name,
                            definition = SchoolProfileXml.Replace("SchoolProfile", name),
                        }
                    )
                );
                Cms.Serve(path, reply);
                gates.Add((Cms.GateNext(path), reply));
            }
            Cms.Serve(CatalogPath, CmsReply.Json(JsonSerializer.Serialize(listed)));

            Task<IReadOnlyList<string>> load = Service.GetProfileNamesAsync(null);

            // Wait for the bound to fill, then give an unbounded fan-out time to exceed it.
            await WaitUntil(() => Cms.InFlight >= CachedProfileService.MaxConcurrentProfileFetches);
            await Task.Delay(TimeSpan.FromMilliseconds(250));
            _inFlightWhileHeld = Cms.InFlight;

            foreach ((CmsGate gate, CmsReply reply) in gates)
            {
                gate.Release(reply);
            }
            _profileNames = await load;
        }

        private static async Task WaitUntil(Func<bool> condition)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(10);
            while (!condition())
            {
                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException("The catalog fetch never reached the fetch bound.");
                }
                await Task.Delay(10);
            }
        }

        [Test]
        public void It_holds_no_more_than_the_bound_in_flight()
        {
            _inFlightWhileHeld.Should().Be(CachedProfileService.MaxConcurrentProfileFetches);
            Cms.MaxInFlight.Should().Be(CachedProfileService.MaxConcurrentProfileFetches);
        }

        [Test]
        public void It_fetches_every_listed_profile()
        {
            _detailPaths.Should().OnlyContain(path => Cms.RequestCount(path) == 1);
        }

        [Test]
        public void It_loads_the_complete_catalog()
        {
            _profileNames.Should().HaveCount(ProfileCount);
        }
    }

    /// <summary>
    /// Once one definition fetch fails, the attempt starts no further fetches: only the requests
    /// already in flight finish, so a failing attempt never sends every listed profile's request to a
    /// struggling CMS. A bound that queued every fetch up front (a semaphore around Task.WhenAll)
    /// would still send all of them.
    /// </summary>
    [TestFixture]
    public class Given_A_Catalog_Larger_Than_The_Fetch_Bound_Whose_First_Fetch_Fails
        : Given_A_Cms_Backed_Profile_Service
    {
        private const int ProfileCount = CachedProfileService.MaxConcurrentProfileFetches * 3;

        private readonly List<string> _detailPaths = [];
        private Exception? _failure;

        protected override async Task Act()
        {
            // SetUp runs once per test on the same fixture instance.
            _detailPaths.Clear();
            List<object> listed = [];
            List<(CmsGate Gate, CmsReply Reply)> gates = [];
            for (int index = 0; index < ProfileCount; index++)
            {
                long id = 100 + index;
                string name = $"Profile{index}";
                string path = $"/v3/profiles/{id}";
                listed.Add(new { id, name });
                _detailPaths.Add(path);
                CmsReply reply = CmsReply.Json(
                    JsonSerializer.Serialize(
                        new
                        {
                            id,
                            name,
                            definition = SchoolProfileXml.Replace("SchoolProfile", name),
                        }
                    )
                );
                Cms.Serve(path, reply);

                if (index == 0)
                {
                    // The first listed profile fails at once; every other one is held.
                    Cms.FailTimes(path, InternalServerError, times: 1);
                }
                else
                {
                    gates.Add((Cms.GateNext(path), reply));
                }
            }
            Cms.Serve(CatalogPath, CmsReply.Json(JsonSerializer.Serialize(listed)));

            Task<Exception?> load = CaptureFailure(() => Service.GetProfileNamesAsync(null));

            // Let the failure be recorded while the other fetches are still held, so a released
            // fetch cannot race ahead of it and claim another profile.
            await WaitUntil(() => Cms.RequestCount(_detailPaths[0]) == 1);
            await Task.Delay(TimeSpan.FromMilliseconds(250));

            foreach ((CmsGate gate, CmsReply reply) in gates)
            {
                gate.Release(reply);
            }
            _failure = await load;
        }

        private static async Task WaitUntil(Func<bool> condition)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(10);
            while (!condition())
            {
                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException("The failing definition fetch was never requested.");
                }
                await Task.Delay(10);
            }
        }

        [Test]
        public void It_fails_the_catalog_load()
        {
            _failure.Should().BeOfType<ProfileDataUnavailableException>();
        }

        [Test]
        public void It_starts_no_fetch_after_the_failure()
        {
            _detailPaths
                .Sum(path => Cms.RequestCount(path))
                .Should()
                .BeLessThanOrEqualTo(CachedProfileService.MaxConcurrentProfileFetches);
        }
    }

    /// <summary>
    /// Callers joined to one failing fetch all receive the failure, the fetch is still shared
    /// (stampede protection), and the failure is not left behind for the next caller.
    /// </summary>
    [TestFixture]
    public class Given_Concurrent_Requests_Joined_To_A_Failing_Catalog_Fetch
        : Given_A_Cms_Backed_Profile_Service
    {
        private Exception? _implicitFailure;
        private Exception? _explicitFailure;
        private int _catalogRequestsDuringFailure;
        private int _applicationRequestsDuringFailure;
        private ProfileResolutionResult _recoveredResult = null!;

        protected override async Task Act()
        {
            CmsGate gate = Cms.GateNext(StudentProfilePath);

            Task<Exception?> implicitCall = CaptureFailure(() => ImplicitGet());
            await gate.Observed;
            // Joins the application-profile fetch that is waiting on the gated catalog fetch.
            Task<Exception?> explicitCall = CaptureFailure(() => ExplicitGet());
            gate.Release(InternalServerError);

            _implicitFailure = await implicitCall;
            _explicitFailure = await explicitCall;
            _catalogRequestsDuringFailure = Cms.RequestCount(CatalogPath);
            _applicationRequestsDuringFailure = Cms.RequestCount(ApplicationPath);

            _recoveredResult = await ImplicitGet();
        }

        [Test]
        public void It_fails_the_first_caller()
        {
            _implicitFailure.Should().BeOfType<ProfileDataUnavailableException>();
        }

        [Test]
        public void It_fails_the_joined_caller()
        {
            _explicitFailure.Should().BeOfType<ProfileDataUnavailableException>();
        }

        [Test]
        public void It_shares_one_fetch_between_the_callers()
        {
            _catalogRequestsDuringFailure.Should().Be(1);
            _applicationRequestsDuringFailure.Should().Be(1);
        }

        [Test]
        public void It_fetches_again_after_the_failure()
        {
            AssertImplicitStudentProfile(_recoveredResult);
            Cms.RequestCount(CatalogPath).Should().Be(2);
        }
    }

    /// <summary>
    /// No staleness policy: when the catalog expires while the assignments are still cached and
    /// the refresh fails, nothing stale and nothing partial is served. The request fails closed
    /// until CMS is healthy again.
    /// </summary>
    [TestFixture]
    public class Given_A_Catalog_Refresh_That_Fails_After_Expiry : Given_A_Cms_Backed_Profile_Service
    {
        private Exception? _explicitFailure;
        private Exception? _implicitFailure;
        private ProfileResolutionResult _explicitAfterRecovery = null!;
        private ProfileResolutionResult _implicitAfterRecovery = null!;

        protected override async Task Act()
        {
            await ImplicitGet();
            await ExplicitGet();

            // Expire only the catalog, the way its own expiration would.
            await Cache.RemoveAsync(CachedProfileService.GetCatalogCacheKey(null));
            Cms.FailUntilHealthy(StudentProfilePath, InternalServerError);

            _explicitFailure = await CaptureFailure(() => ExplicitGet());
            _implicitFailure = await CaptureFailure(() => ImplicitGet());

            Cms.MakeHealthy(StudentProfilePath);
            _explicitAfterRecovery = await ExplicitGet();
            _implicitAfterRecovery = await ImplicitGet();
        }

        [Test]
        public void It_fails_an_explicit_request_closed()
        {
            _explicitFailure.Should().BeOfType<ProfileDataUnavailableException>();
        }

        [Test]
        public void It_fails_an_implicit_request_closed()
        {
            _implicitFailure.Should().BeOfType<ProfileDataUnavailableException>();
        }

        [Test]
        public void It_resolves_the_explicit_profile_after_recovery()
        {
            AssertExplicitStudentProfile(_explicitAfterRecovery);
        }

        [Test]
        public void It_applies_the_assigned_profile_implicitly_after_recovery()
        {
            AssertImplicitStudentProfile(_implicitAfterRecovery);
        }
    }

    /// <summary>
    /// A failure for one tenant neither leaks into nor evicts another tenant's cache entries.
    /// </summary>
    [TestFixture]
    public class Given_A_Failing_Tenant_Beside_A_Healthy_Tenant : Given_A_Cms_Backed_Profile_Service
    {
        private const string FailingTenant = "tenant-a";
        private const string HealthyTenant = "tenant-b";

        private ProfileResolutionResult _healthyFirst = null!;
        private Exception? _failingFirst;
        private ProfileResolutionResult _failingRecovered = null!;
        private ProfileResolutionResult _healthySecond = null!;

        protected override async Task Act()
        {
            Cms.FailTimes(StudentProfilePath, InternalServerError, times: 1, tenant: FailingTenant);

            _healthyFirst = await ImplicitGet(HealthyTenant);
            _failingFirst = await CaptureFailure(() => ImplicitGet(FailingTenant));
            _failingRecovered = await ImplicitGet(FailingTenant);
            _healthySecond = await ImplicitGet(HealthyTenant);
        }

        [Test]
        public void It_resolves_the_healthy_tenant()
        {
            AssertImplicitStudentProfile(_healthyFirst);
            AssertImplicitStudentProfile(_healthySecond);
        }

        [Test]
        public void It_keeps_the_healthy_tenant_cached()
        {
            Cms.RequestCount(CatalogPath, HealthyTenant).Should().Be(1);
        }

        [Test]
        public void It_fails_the_failing_tenant_closed()
        {
            _failingFirst.Should().BeOfType<ProfileDataUnavailableException>();
        }

        [Test]
        public void It_recovers_the_failing_tenant_on_its_next_request()
        {
            AssertImplicitStudentProfile(_failingRecovered);
            Cms.RequestCount(CatalogPath, FailingTenant).Should().Be(2);
        }
    }

    /// <summary>
    /// A genuine CMS 404: an unassigned profile deleted between the list and the detail fetch. (CMS
    /// refuses to delete an assigned profile, and leaves XSD-invalid profiles out of the list, so this is
    /// the state a detail 404 actually represents.) That profile is absent from a successfully fetched,
    /// cached catalog, explicit requests naming it get 406/415, and the assigned profile is unaffected.
    /// </summary>
    [TestFixture]
    public class Given_An_Unassigned_Profile_That_Cms_Reports_Not_Found : Given_A_Cms_Backed_Profile_Service
    {
        private IReadOnlyList<string> _profileNames = [];
        private ProfileResolutionResult _explicitGet = null!;
        private ProfileResolutionResult _explicitPost = null!;
        private ProfileResolutionResult _implicitGet = null!;

        protected override async Task Act()
        {
            Cms.Serve(SchoolProfilePath, CmsReply.Status(HttpStatusCode.NotFound));

            _profileNames = await Service.GetProfileNamesAsync(null);
            _explicitGet = await ExplicitSchoolRequest(RequestMethod.GET, ProfileUsageType.Readable);
            _explicitPost = await ExplicitSchoolRequest(RequestMethod.POST, ProfileUsageType.Writable);
            _implicitGet = await ImplicitGet();
        }

        private Task<ProfileResolutionResult> ExplicitSchoolRequest(
            RequestMethod method,
            ProfileUsageType usageType
        ) =>
            Service.ResolveProfileAsync(
                new ParsedProfileHeader("School", "SchoolProfile", usageType),
                method,
                "Ed-Fi",
                "School",
                ApplicationId,
                null
            );

        [Test]
        public void It_caches_the_catalog_without_that_profile()
        {
            _profileNames.Should().Equal("StudentProfile");
            Cms.RequestCount(CatalogPath).Should().Be(1);
            Cms.RequestCount(SchoolProfilePath).Should().Be(1);
        }

        [Test]
        public void It_answers_an_explicit_get_naming_it_with_406()
        {
            _explicitGet.IsSuccess.Should().BeFalse();
            _explicitGet.Error!.StatusCode.Should().Be(406);
        }

        [Test]
        public void It_answers_an_explicit_post_naming_it_with_415()
        {
            _explicitPost.IsSuccess.Should().BeFalse();
            _explicitPost.Error!.StatusCode.Should().Be(415);
        }

        [Test]
        public void It_still_applies_the_assigned_profile_implicitly()
        {
            AssertImplicitStudentProfile(_implicitGet);
        }
    }

    /// <summary>
    /// Profiles the catalog rejects at load time: a request that names one, or comes from
    /// a client that has one assigned, is refused with 406 invalid-profile-usage, as the ODS/API does,
    /// rather than treated as an unknown profile or served without it.
    /// </summary>
    [TestFixture]
    public class Given_A_Profile_Rejected_At_Load : CachedProfileServiceTests
    {
        private const long ValidProfileId = 100;
        private const long RejectedProfileId = 200;
        private const long UnparsableProfileId = 300;

        // A write-only School profile, so a GET naming it would otherwise answer 405.
        private const string RejectedProfileXml = """
            <Profile name="RejectedProfile">
                <Resource name="School">
                    <WriteContentType memberSelection="ExcludeOnly">
                        <Collection name="NoSuchCollection" memberSelection="IncludeAll"/>
                    </WriteContentType>
                </Resource>
            </Profile>
            """;

        private const string HeaderInvalidAccept =
            "The profile specified by the content type in the 'Accept' header is configured but invalid.";
        private const string HeaderInvalidContentType =
            "The profile specified by the content type in the 'Content-Type' header is configured but invalid.";
        private const string AssignedInvalid =
            "A profile assigned to the API client is configured but invalid.";

        private static CachedProfileService CreateRejectingService(params long[] assignedProfileIds)
        {
            CmsProfileResponse[] catalog =
            [
                new(ValidProfileId, "StudentProfile", StudentProfileXml),
                new(RejectedProfileId, "RejectedProfile", RejectedProfileXml),
                new(UnparsableProfileId, "UnparsableProfile", InvalidProfileXml),
            ];

            var cmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => cmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(new ApplicationProfileInfo(1, assignedProfileIds));
            A.CallTo(() => cmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(Task.FromResult<IReadOnlyList<CmsProfileResponse>>(catalog));
            foreach (CmsProfileResponse profile in catalog)
            {
                A.CallTo(() => cmsProvider.GetProfileAsync(profile.Id, A<string?>._))
                    .Returns(Task.FromResult<CmsProfileResponse?>(profile));
            }

            var validator = A.Fake<IProfileDataValidator>();
            A.CallTo(() =>
                    validator.Validate(
                        A<ProfileDefinition>._,
                        A<IEffectiveApiSchemaProvider>._,
                        A<ProfileCollectionItemKeys>._
                    )
                )
                .ReturnsLazily(
                    (
                        ProfileDefinition definition,
                        IEffectiveApiSchemaProvider _,
                        ProfileCollectionItemKeys _
                    ) =>
                        definition.ProfileName == "RejectedProfile"
                            ? new ProfileValidationResult([
                                new ValidationFailure(
                                    ValidationSeverity.Error,
                                    "RejectedProfile",
                                    "School",
                                    "NoSuchCollection",
                                    "Collection 'NoSuchCollection' does not exist"
                                ),
                            ])
                            : ProfileValidationResult.Success
                );

            return CreateService(cmsProvider, profileDataValidator: validator);
        }

        private static Task<ProfileResolutionResult> Request(
            CachedProfileService service,
            RequestMethod method,
            string resourceName,
            string? profileName = null
        )
        {
            ProfileUsageType usageType =
                method == RequestMethod.GET ? ProfileUsageType.Readable : ProfileUsageType.Writable;
            ParsedProfileHeader? header = profileName is null
                ? null
                : new ParsedProfileHeader(resourceName, profileName, usageType);

            return service.ResolveProfileAsync(
                header,
                method,
                "Ed-Fi",
                resourceName,
                applicationId: 1,
                tenantId: null
            );
        }

        private static void ShouldRefuse(ProfileResolutionResult result, int status, string message)
        {
            result.IsSuccess.Should().BeFalse();
            result.Error!.StatusCode.Should().Be(status);
            result.Error.ErrorType.Should().Be("urn:ed-fi:api:profile:invalid-profile-usage");
            result.Error.Errors.Should().Equal(message);
        }

        [TestCase("GET", HeaderInvalidAccept)]
        [TestCase("PUT", HeaderInvalidContentType)]
        [TestCase("POST", HeaderInvalidContentType)]
        public async Task It_answers_a_header_naming_a_rejected_profile_with_406(
            string methodName,
            string message
        )
        {
            RequestMethod method = Enum.Parse<RequestMethod>(methodName);
            var service = CreateRejectingService();

            var result = await Request(service, method, "School", "RejectedProfile");

            ShouldRefuse(result, 406, message);
        }

        [TestCase("rejectedprofile")]
        [TestCase("UnparsableProfile")]
        public async Task It_treats_a_case_variant_and_an_unparsable_profile_as_rejected(string profileName)
        {
            var service = CreateRejectingService();

            var result = await Request(service, RequestMethod.GET, "School", profileName);

            ShouldRefuse(result, 406, HeaderInvalidAccept);
        }

        [TestCase("GET", 406, "Accept")]
        [TestCase("PUT", 415, "Content-Type")]
        [TestCase("POST", 415, "Content-Type")]
        public async Task It_still_answers_an_unknown_profile_as_not_supported(
            string methodName,
            int status,
            string header
        )
        {
            RequestMethod method = Enum.Parse<RequestMethod>(methodName);
            var service = CreateRejectingService();

            var result = await Request(service, method, "School", "NoSuchProfile");

            ShouldRefuse(
                result,
                status,
                $"The profile 'NoSuchProfile' specified by the content type in the '{header}' header is not supported by this host."
            );
        }

        [TestCase("GET", "School")]
        [TestCase("POST", "School")]
        [TestCase("PUT", "School")]
        [TestCase("GET", "Student")]
        [TestCase("POST", "Student")]
        public async Task It_refuses_every_request_from_a_client_assigned_a_rejected_profile(
            string methodName,
            string resourceName
        )
        {
            RequestMethod method = Enum.Parse<RequestMethod>(methodName);
            var service = CreateRejectingService(RejectedProfileId);

            var result = await Request(service, method, resourceName);

            ShouldRefuse(result, 406, AssignedInvalid);
        }

        [Test]
        public async Task It_refuses_the_assigned_rejection_even_with_a_valid_profile_selected()
        {
            var service = CreateRejectingService(ValidProfileId, RejectedProfileId);

            var result = await Request(service, RequestMethod.GET, "Student", "StudentProfile");

            ShouldRefuse(result, 406, AssignedInvalid);
        }

        [Test]
        public async Task It_refuses_the_assigned_rejection_before_a_header_naming_an_unknown_profile()
        {
            var service = CreateRejectingService(UnparsableProfileId);

            var result = await Request(service, RequestMethod.POST, "Student", "NoSuchProfile");

            ShouldRefuse(result, 406, AssignedInvalid);
        }

        private static Task<ProfileResolutionResult> CheckUsage(
            CachedProfileService service,
            RequestMethod method,
            string? profileName = null,
            ProfileUsageType usageType = ProfileUsageType.Readable
        ) =>
            service.CheckProfileUsageAsync(
                profileName is null ? null : new ParsedProfileHeader("School", profileName, usageType),
                method,
                applicationId: 1,
                tenantId: null
            );

        [Test]
        public async Task It_reports_an_assigned_rejection_to_the_guard_for_requests_without_profiles()
        {
            var rejecting = await CheckUsage(CreateRejectingService(RejectedProfileId), RequestMethod.DELETE);
            var valid = await CheckUsage(CreateRejectingService(ValidProfileId), RequestMethod.DELETE);
            var none = await CheckUsage(CreateRejectingService(), RequestMethod.DELETE);

            ShouldRefuse(rejecting, 406, AssignedInvalid);
            valid.Should().Be(ProfileResolutionResult.NoProfileApplies());
            none.Should().Be(ProfileResolutionResult.NoProfileApplies());
        }

        [TestCase("RejectedProfile", HeaderInvalidAccept)]
        [TestCase("rejectedprofile", HeaderInvalidAccept)]
        [TestCase(
            "NoSuchProfile",
            "The profile 'NoSuchProfile' specified by the content type in the 'Accept' header is not supported by this host."
        )]
        public async Task It_refuses_a_change_query_naming_a_profile_that_did_not_load(
            string profileName,
            string message
        )
        {
            var result = await CheckUsage(CreateRejectingService(), RequestMethod.GET, profileName);

            ShouldRefuse(result, 406, message);
        }

        [Test]
        public async Task It_lets_a_change_query_naming_a_loaded_profile_continue_without_it()
        {
            // StudentProfile has no School rules, so a request resolving it for School would fail.
            var result = await CheckUsage(CreateRejectingService(), RequestMethod.GET, "StudentProfile");

            result.Should().Be(ProfileResolutionResult.NoProfileApplies());
        }

        [Test]
        public async Task It_refuses_a_change_query_naming_a_loaded_profile_as_writable()
        {
            var result = await CheckUsage(
                CreateRejectingService(),
                RequestMethod.GET,
                "StudentProfile",
                ProfileUsageType.Writable
            );

            result.IsSuccess.Should().BeFalse();
            result.Error!.StatusCode.Should().Be(400);
            result.Error.ErrorType.Should().Be("urn:ed-fi:api:profile:invalid-profile-usage");
            result
                .Error.Errors.Should()
                .Equal("A profile-based content type that is writable cannot be used with GET requests.");
        }

        [Test]
        public async Task It_refuses_the_assigned_rejection_before_the_named_profile_of_a_change_query()
        {
            var result = await CheckUsage(
                CreateRejectingService(RejectedProfileId),
                RequestMethod.GET,
                "NoSuchProfile"
            );

            ShouldRefuse(result, 406, AssignedInvalid);
        }

        [Test]
        public async Task It_keeps_a_rejected_profile_out_of_the_usable_assigned_names()
        {
            var assigned = await CreateRejectingService(ValidProfileId, RejectedProfileId)
                .GetOrFetchApplicationProfilesAsync(1, null);

            assigned.AssignedProfileNames.Should().Equal("StudentProfile");
            assigned.RejectedProfileNames.Should().Equal("RejectedProfile");
        }

        [Test]
        public async Task It_keeps_a_rejected_profile_out_of_the_catalog()
        {
            var service = CreateRejectingService();

            (await service.GetProfileNamesAsync(null)).Should().Equal("StudentProfile");
            (await service.GetProfileDefinitionAsync("RejectedProfile", null)).Should().BeNull();
        }

        [Test]
        public async Task It_still_serves_a_client_assigned_only_valid_profiles()
        {
            var service = CreateRejectingService(ValidProfileId);

            var result = await Request(service, RequestMethod.GET, "Student");

            result.IsSuccess.Should().BeTrue();
            result.ProfileContext!.ProfileName.Should().Be("StudentProfile");
        }
    }

    /// <summary>
    /// One resolution reads the catalog once. With a cache that keeps nothing, every catalog read
    /// refetches, and the assigned profile here turns invalid on its second fetch: correlating the
    /// assignment with one snapshot and selecting against another would find it usable, then miss
    /// it, and serve the request without the profile.
    /// </summary>
    [TestFixture]
    public class Given_A_Catalog_That_Changes_Between_Reads : CachedProfileServiceTests
    {
        private ProfileResolutionResult _result = null!;
        private IProfileCmsProvider _cmsProvider = null!;

        [SetUp]
        public async Task Setup()
        {
            _cmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => _cmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(new ApplicationProfileInfo(1, [100]));
            A.CallTo(() => _cmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(
                    Task.FromResult<IReadOnlyList<CmsProfileResponse>>([
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml),
                    ])
                );
            A.CallTo(() => _cmsProvider.GetProfileAsync(100, A<string?>._))
                .ReturnsNextFromSequence(
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(100, "StudentProfile", StudentProfileXml)
                    ),
                    Task.FromResult<CmsProfileResponse?>(
                        new CmsProfileResponse(100, "StudentProfile", InvalidProfileXml)
                    )
                );

            _result = await CreateService(_cmsProvider, new NonCachingHybridCache())
                .ResolveProfileAsync(
                    null,
                    RequestMethod.GET,
                    "Ed-Fi",
                    "Student",
                    applicationId: 1,
                    tenantId: null
                );
        }

        [Test]
        public void It_applies_the_profile_from_the_one_snapshot_it_read()
        {
            _result.IsSuccess.Should().BeTrue();
            _result.ProfileContext!.ProfileName.Should().Be("StudentProfile");
        }

        [Test]
        public void It_reads_the_catalog_once()
        {
            A.CallTo(() => _cmsProvider.GetProfilesAsync(A<string?>._)).MustHaveHappenedOnceExactly();
        }
    }

    /// <summary>
    /// A cache that stores nothing, so every read runs its factory.
    /// </summary>
    private sealed class NonCachingHybridCache : HybridCache
    {
        public override ValueTask<T> GetOrCreateAsync<TState, T>(
            string key,
            TState state,
            Func<TState, CancellationToken, ValueTask<T>> factory,
            HybridCacheEntryOptions? options = null,
            IEnumerable<string>? tags = null,
            CancellationToken cancellationToken = default
        ) => factory(state, cancellationToken);

        public override ValueTask SetAsync<T>(
            string key,
            T value,
            HybridCacheEntryOptions? options = null,
            IEnumerable<string>? tags = null,
            CancellationToken cancellationToken = default
        ) => ValueTask.CompletedTask;

        public override ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public override ValueTask RemoveByTagAsync(
            string tag,
            CancellationToken cancellationToken = default
        ) => ValueTask.CompletedTask;
    }

    /// <summary>
    /// The assignments and the catalog expire independently. A profile that becomes invalid in a
    /// catalog refreshed while the assignments stay cached still refuses the client, and a refresh that
    /// repairs it serves the client again, without refetching the assignments.
    /// </summary>
    [TestFixture]
    public class Given_A_Catalog_Refresh_While_Assignments_Stay_Cached : Given_A_Cms_Backed_Profile_Service
    {
        private ProfileResolutionResult _beforeRefresh = null!;
        private ProfileResolutionResult _afterRejectingRefresh = null!;
        private ProfileResolutionResult _afterRepairingRefresh = null!;

        protected override async Task Act()
        {
            _beforeRefresh = await ImplicitGet();

            Cms.Serve(
                StudentProfilePath,
                CmsReply.Json(
                    JsonSerializer.Serialize(
                        new
                        {
                            id = 5,
                            name = "StudentProfile",
                            definition = "<Invalid>Not a valid profile</Invalid>",
                        }
                    )
                )
            );
            await Cache.RemoveAsync(CachedProfileService.GetCatalogCacheKey(null));
            _afterRejectingRefresh = await ImplicitGet();

            Cms.Serve(
                StudentProfilePath,
                CmsReply.Json(
                    JsonSerializer.Serialize(
                        new
                        {
                            id = 5,
                            name = "StudentProfile",
                            definition = StudentProfileXml,
                        }
                    )
                )
            );
            await Cache.RemoveAsync(CachedProfileService.GetCatalogCacheKey(null));
            _afterRepairingRefresh = await ImplicitGet();
        }

        [Test]
        public void It_serves_the_assigned_profile_before_the_refresh()
        {
            AssertImplicitStudentProfile(_beforeRefresh);
        }

        [Test]
        public void It_refuses_the_client_once_the_refreshed_catalog_rejects_its_profile()
        {
            _afterRejectingRefresh.IsSuccess.Should().BeFalse();
            _afterRejectingRefresh.Error!.StatusCode.Should().Be(406);
            _afterRejectingRefresh
                .Error.Errors.Should()
                .Equal("A profile assigned to the API client is configured but invalid.");
        }

        [Test]
        public void It_serves_the_client_again_once_a_refresh_repairs_the_profile()
        {
            AssertImplicitStudentProfile(_afterRepairingRefresh);
        }

        [Test]
        public void It_keeps_the_assignments_cached_across_the_refreshes()
        {
            Cms.RequestCount(ApplicationPath).Should().Be(1);
            Cms.RequestCount(CatalogPath).Should().Be(3);
        }
    }

    /// <summary>
    /// A CMS 404 for an assigned profile's definition (a catalog race) is not a rejection: the profile
    /// is absent from the catalog, so the assignment is dropped as before rather than refusing the client.
    /// </summary>
    [TestFixture]
    public class Given_An_Assigned_Profile_That_Cms_Reports_Not_Found : Given_A_Cms_Backed_Profile_Service
    {
        private ProfileResolutionResult _implicitGet = null!;

        protected override async Task Act()
        {
            Cms.Serve(StudentProfilePath, CmsReply.Status(HttpStatusCode.NotFound));
            _implicitGet = await ImplicitGet();
        }

        [Test]
        public void It_serves_the_client_without_the_profile()
        {
            _implicitGet.Should().Be(ProfileResolutionResult.NoProfileApplies());
        }
    }

    /// <summary>
    /// A profile whose Object element names a collection is loaded with that rule moved to a
    /// collection rule before it is validated, so it is neither rejected nor ignored.
    /// </summary>
    [TestFixture]
    public class Given_A_Profile_Naming_A_Collection_With_An_Object_Element : CachedProfileServiceTests
    {
        private const string MismatchedProfileXml = """
            <Profile name="MismatchedProfile">
                <Resource name="School">
                    <WriteContentType memberSelection="ExcludeOnly">
                        <Object name="gradeLevels" memberSelection="IncludeAll"/>
                    </WriteContentType>
                </Resource>
            </Profile>
            """;

        private readonly List<ProfileDefinition> _validated = [];
        private ProfileDefinition? _cached;

        [SetUp]
        public async Task Setup()
        {
            _validated.Clear();
            var apiSchemaDocuments = CreateMinimalApiSchemaDocuments();
            var resourceNode = (System.Text.Json.Nodes.JsonObject)
                apiSchemaDocuments
                    .GetCoreProjectSchema()
                    .FindResourceSchemaNodeByResourceName(new("School"))!;
            resourceNode["jsonSchemaForInsert"] = System.Text.Json.Nodes.JsonNode.Parse(
                """
                { "type": "object", "properties": {
                    "gradeLevels": { "type": "array", "items": { "type": "object", "properties": {
                        "gradeLevelDescriptor": { "type": "string" } } } } } }
                """
            );
            var schemaProvider = A.Fake<IEffectiveApiSchemaProvider>();
            A.CallTo(() => schemaProvider.Documents).Returns(apiSchemaDocuments);

            var validator = A.Fake<IProfileDataValidator>();
            A.CallTo(() =>
                    validator.Validate(
                        A<ProfileDefinition>._,
                        A<IEffectiveApiSchemaProvider>._,
                        A<ProfileCollectionItemKeys>._
                    )
                )
                .ReturnsLazily(
                    (
                        ProfileDefinition definition,
                        IEffectiveApiSchemaProvider _,
                        ProfileCollectionItemKeys _
                    ) =>
                    {
                        _validated.Add(definition);
                        return ProfileValidationResult.Success;
                    }
                );

            CmsProfileResponse profile = new(1, "MismatchedProfile", MismatchedProfileXml);
            var cmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => cmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(Task.FromResult<IReadOnlyList<CmsProfileResponse>>([profile]));
            A.CallTo(() => cmsProvider.GetProfileAsync(1, A<string?>._))
                .Returns(Task.FromResult<CmsProfileResponse?>(profile));

            CachedProfileService service = CreateService(
                cmsProvider,
                profileDataValidator: validator,
                effectiveApiSchemaProvider: schemaProvider
            );
            _cached = await service.GetProfileDefinitionAsync("MismatchedProfile", null);
        }

        [Test]
        public void It_validates_the_rule_as_a_collection_rule()
        {
            ContentTypeDefinition write = _validated
                .Should()
                .ContainSingle()
                .Subject.Resources[0]
                .WriteContentType!;
            write.Objects.Should().BeEmpty();
            write.Collections.Should().ContainSingle(c => c.Name == "gradeLevels");
        }

        [Test]
        public void It_caches_the_profile_with_the_collection_rule()
        {
            ContentTypeDefinition write = _cached!.Resources[0].WriteContentType!;
            write.Objects.Should().BeEmpty();
            write.Collections.Should().ContainSingle(c => c.Name == "gradeLevels");
        }
    }

    /// <summary>
    /// A rule the canonicalizer moves is validated both as parsed and in its canonical form, so one
    /// mistake can be reported at two paths with the same text. The catalog logs each text once.
    /// </summary>
    [TestFixture]
    public class Given_A_Rejected_Profile_Whose_Diagnostics_Repeat_A_Message : CachedProfileServiceTests
    {
        private const string ServerGeneratedProfileXml = """
            <Profile name="ServerGeneratedInMovedRule">
                <Resource name="School">
                    <WriteContentType memberSelection="ExcludeOnly">
                        <Object name="gradeLevels" memberSelection="ExcludeOnly">
                            <Property name="id"/>
                            <Property name="NoSuchProperty"/>
                        </Object>
                    </WriteContentType>
                </Resource>
            </Profile>
            """;

        private const string ServerGeneratedIdMessage =
            "Property id in write content type is a server-generated field and is not profile-addressable.";

        [Test]
        public async Task It_rejects_the_profile_and_logs_each_error_message_once()
        {
            var apiSchemaDocuments = CreateMinimalApiSchemaDocuments();
            var resourceNode = (JsonObject)
                apiSchemaDocuments
                    .GetCoreProjectSchema()
                    .FindResourceSchemaNodeByResourceName(new("School"))!;
            resourceNode["jsonSchemaForInsert"] = JsonNode.Parse(
                """
                { "type": "object", "properties": {
                    "gradeLevels": { "type": "array", "items": { "type": "object", "properties": {
                        "gradeLevelDescriptor": { "type": "string" } } } } } }
                """
            );
            var schemaProvider = A.Fake<IEffectiveApiSchemaProvider>();
            A.CallTo(() => schemaProvider.Documents).Returns(apiSchemaDocuments);

            CmsProfileResponse profile = new(1, "ServerGeneratedInMovedRule", ServerGeneratedProfileXml);
            var cmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => cmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(Task.FromResult<IReadOnlyList<CmsProfileResponse>>([profile]));
            A.CallTo(() => cmsProvider.GetProfileAsync(1, A<string?>._))
                .Returns(Task.FromResult<CmsProfileResponse?>(profile));

            var logger = new CapturingLogger();
            CachedProfileService service = CreateService(
                cmsProvider,
                profileDataValidator: new ProfileDataValidator(NullLogger<ProfileDataValidator>.Instance),
                effectiveApiSchemaProvider: schemaProvider,
                logger: logger
            );

            (await service.GetProfileDefinitionAsync("ServerGeneratedInMovedRule", null)).Should().BeNull();

            LoggedMessage record = logger
                .Messages.Should()
                .ContainSingle(logged => logged.Message.StartsWith("Profile validation failed with errors."))
                .Subject;
            record.Level.Should().Be(LogLevel.Error, record.Message);
            string logged = record.Message;
            string[] errors = logged[(logged.IndexOf("Errors: ", StringComparison.Ordinal) + 8)..]
                .Split("; ");
            errors.Should().OnlyHaveUniqueItems(logged);
            errors.Should().ContainSingle(error => error == ServerGeneratedIdMessage, logged);
            errors.Should().Contain(error => error.Contains("NoSuchProperty"), logged);
        }
    }

    /// <summary>
    /// A descriptor's identity is its namespace and codeValue, though its API schema lists no
    /// identityJsonPaths, as for TPDM's AccreditationStatusDescriptor. An ExcludeOnly rule naming
    /// either one is rejected at load with an Error, and a GET naming the profile answers 406
    /// configured but invalid. A rule naming another member still loads.
    /// </summary>
    [TestFixture]
    public class Given_An_ExcludeOnly_Profile_For_An_Authoritative_Descriptor : CachedProfileServiceTests
    {
        private const string ProfileName = "DescriptorExclusion";

        private static (CachedProfileService Service, CapturingLogger Logger) CreateExcludingService(
            string member
        )
        {
            string xml = $"""
                <Profile name="{ProfileName}">
                    <Resource name="AccreditationStatusDescriptor">
                        <ReadContentType memberSelection="ExcludeOnly">
                            <Property name="{member}"/>
                        </ReadContentType>
                    </Resource>
                </Profile>
                """;
            CmsProfileResponse profile = new(1, ProfileName, xml);
            var cmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => cmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(new ApplicationProfileInfo(1, []));
            A.CallTo(() => cmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(Task.FromResult<IReadOnlyList<CmsProfileResponse>>([profile]));
            A.CallTo(() => cmsProvider.GetProfileAsync(1, A<string?>._))
                .Returns(Task.FromResult<CmsProfileResponse?>(profile));

            var logger = new CapturingLogger();
            CachedProfileService service = CreateService(
                cmsProvider,
                profileDataValidator: new ProfileDataValidator(NullLogger<ProfileDataValidator>.Instance),
                effectiveApiSchemaProvider: CreateAuthoritativeSchemaProvider(),
                logger: logger
            );
            return (service, logger);
        }

        [TestCase("codeValue")]
        [TestCase("namespace")]
        public async Task It_rejects_excluding_an_identity_member_and_answers_a_GET_naming_it_with_406(
            string member
        )
        {
            (CachedProfileService service, CapturingLogger logger) = CreateExcludingService(member);

            (await service.GetProfileDefinitionAsync(ProfileName, null)).Should().BeNull();
            LoggedMessage record = logger
                .Messages.Should()
                .ContainSingle(logged => logged.Message.StartsWith("Profile validation failed with errors."))
                .Subject;
            record.Level.Should().Be(LogLevel.Error, record.Message);
            record
                .Message.Should()
                .Contain($"Property {member} in read content type ExcludeOnly is an identity member");

            ProfileResolutionResult result = await service.ResolveProfileAsync(
                new ParsedProfileHeader(
                    "AccreditationStatusDescriptor",
                    ProfileName,
                    ProfileUsageType.Readable
                ),
                RequestMethod.GET,
                "Ed-Fi",
                "AccreditationStatusDescriptor",
                applicationId: 1,
                tenantId: null
            );

            result.IsSuccess.Should().BeFalse();
            result.Error!.StatusCode.Should().Be(406);
            result.Error.ErrorType.Should().Be("urn:ed-fi:api:profile:invalid-profile-usage");
            result
                .Error.Errors.Should()
                .Equal(
                    "The profile specified by the content type in the 'Accept' header is configured but invalid."
                );
        }

        [Test]
        public async Task It_loads_excluding_a_member_outside_the_identity()
        {
            (CachedProfileService service, CapturingLogger logger) = CreateExcludingService(
                "shortDescription"
            );

            (await service.GetProfileDefinitionAsync(ProfileName, null))
                .Should()
                .NotBeNull(string.Join(Environment.NewLine, logger.Messages));
        }
    }

    /// <summary>
    /// BellSchedule's classPeriods is a collection whose items hold a classPeriodReference object.
    /// A read profile that names classPeriods with an Object element, and lists two Object elements
    /// for classPeriodReference in it, loads with the first of them, so a GET projects a populated
    /// classPeriods item instead of failing on the duplicate name.
    /// </summary>
    [TestFixture]
    public class Given_A_Readable_Profile_With_Duplicate_Rules_Inside_An_Object_Element_For_A_Collection
        : CachedProfileServiceTests
    {
        private const string ProfileName = "BellScheduleDuplicateReferenceRules";

        private const string ProfileXml = $"""
            <Profile name="{ProfileName}">
                <Resource name="BellSchedule">
                    <ReadContentType memberSelection="IncludeOnly">
                        <Object name="classPeriods" memberSelection="IncludeOnly">
                            <Object name="classPeriodReference" memberSelection="IncludeOnly">
                                <Property name="classPeriodName"/>
                            </Object>
                            <Object name="classPeriodReference" memberSelection="IncludeAll"/>
                        </Object>
                    </ReadContentType>
                </Resource>
            </Profile>
            """;

        [Test]
        public async Task It_loads_the_first_rule_and_projects_a_populated_item_with_it()
        {
            CmsProfileResponse profile = new(1, ProfileName, ProfileXml);
            var cmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => cmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(Task.FromResult<IReadOnlyList<CmsProfileResponse>>([profile]));
            A.CallTo(() => cmsProvider.GetProfileAsync(1, A<string?>._))
                .Returns(Task.FromResult<CmsProfileResponse?>(profile));
            var logger = new CapturingLogger();
            CachedProfileService service = CreateService(
                cmsProvider,
                profileDataValidator: new ProfileDataValidator(NullLogger<ProfileDataValidator>.Instance),
                effectiveApiSchemaProvider: CreateAuthoritativeSchemaProvider(),
                logger: logger
            );

            ProfileDefinition? definition = await service.GetProfileDefinitionAsync(ProfileName, null);

            definition.Should().NotBeNull(string.Join(Environment.NewLine, logger.Messages));
            JsonNode projected = new ReadableProfileProjector().Project(
                JsonNode.Parse(
                    """
                    {
                      "id": "b1",
                      "bellScheduleName": "Normal",
                      "alternateDayName": "A",
                      "schoolReference": { "schoolId": 255901 },
                      "classPeriods": [
                        { "classPeriodReference": { "classPeriodName": "First", "schoolId": 255901 } }
                      ]
                    }
                    """
                )!,
                definition!.Resources[0].ReadContentType!,
                IReadableProfileProjector.ExtractIdentityPropertyNames([
                    new JsonPath("$.bellScheduleName"),
                    new JsonPath("$.schoolReference.schoolId"),
                ])
            );

            JsonNode
                .DeepEquals(
                    projected,
                    JsonNode.Parse(
                        """
                        {
                          "id": "b1",
                          "bellScheduleName": "Normal",
                          "schoolReference": { "schoolId": 255901 },
                          "classPeriods": [ { "classPeriodReference": { "classPeriodName": "First" } } ]
                        }
                        """
                    )
                )
                .Should()
                .BeTrue(projected.ToJsonString());
        }
    }

    /// <summary>
    /// CMS can hold a loaded profile and a rejected one whose names differ only in case. A header
    /// naming either spelling is answered as the rejected profile, as the ODS/API checks rejected
    /// names first, while the loaded profile still applies to a client it is assigned to.
    /// </summary>
    [TestFixture]
    public class Given_Loaded_And_Rejected_Profiles_Whose_Names_Differ_Only_In_Case
        : CachedProfileServiceTests
    {
        private const long LoadedProfileId = 100;
        private const long RejectedProfileId = 200;

        private static CachedProfileService CreateCaseCollisionService(params long[] assignedProfileIds)
        {
            CmsProfileResponse[] catalog =
            [
                new(
                    LoadedProfileId,
                    "CampusPolicy",
                    StudentProfileXml.Replace("StudentProfile", "CampusPolicy")
                ),
                new(
                    RejectedProfileId,
                    "campuspolicy",
                    StudentProfileXml.Replace("StudentProfile", "campuspolicy")
                ),
            ];

            var cmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => cmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(new ApplicationProfileInfo(1, assignedProfileIds));
            A.CallTo(() => cmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(Task.FromResult<IReadOnlyList<CmsProfileResponse>>(catalog));
            foreach (CmsProfileResponse profile in catalog)
            {
                A.CallTo(() => cmsProvider.GetProfileAsync(profile.Id, A<string?>._))
                    .Returns(Task.FromResult<CmsProfileResponse?>(profile));
            }

            var validator = A.Fake<IProfileDataValidator>();
            A.CallTo(() =>
                    validator.Validate(
                        A<ProfileDefinition>._,
                        A<IEffectiveApiSchemaProvider>._,
                        A<ProfileCollectionItemKeys>._
                    )
                )
                .ReturnsLazily(
                    (
                        ProfileDefinition definition,
                        IEffectiveApiSchemaProvider _,
                        ProfileCollectionItemKeys _
                    ) =>
                        definition.ProfileName == "campuspolicy"
                            ? new ProfileValidationResult([
                                new ValidationFailure(
                                    ValidationSeverity.Error,
                                    "campuspolicy",
                                    "Student",
                                    "NoSuchProperty",
                                    "Property 'NoSuchProperty' does not exist"
                                ),
                            ])
                            : ProfileValidationResult.Success
                );

            return CreateService(cmsProvider, profileDataValidator: validator);
        }

        private static void ShouldRefuseAsInvalid(ProfileResolutionResult result, string header)
        {
            result.IsSuccess.Should().BeFalse();
            result.Error!.StatusCode.Should().Be(406);
            result.Error.ErrorType.Should().Be("urn:ed-fi:api:profile:invalid-profile-usage");
            result
                .Error.Errors.Should()
                .Equal(
                    $"The profile specified by the content type in the '{header}' header is configured but invalid."
                );
        }

        [TestCase("GET", "campuspolicy")]
        [TestCase("GET", "CampusPolicy")]
        [TestCase("GET", "CAMPUSPOLICY")]
        [TestCase("PUT", "campuspolicy")]
        [TestCase("POST", "CampusPolicy")]
        public async Task It_answers_a_resource_request_naming_either_spelling_as_rejected(
            string methodName,
            string profileName
        )
        {
            RequestMethod method = Enum.Parse<RequestMethod>(methodName);
            ProfileUsageType usageType =
                method == RequestMethod.GET ? ProfileUsageType.Readable : ProfileUsageType.Writable;

            var result = await CreateCaseCollisionService()
                .ResolveProfileAsync(
                    new ParsedProfileHeader("Student", profileName, usageType),
                    method,
                    "Ed-Fi",
                    "Student",
                    applicationId: 1,
                    tenantId: null
                );

            ShouldRefuseAsInvalid(result, method == RequestMethod.GET ? "Accept" : "Content-Type");
        }

        [TestCase("campuspolicy")]
        [TestCase("CampusPolicy")]
        [TestCase("CAMPUSPOLICY")]
        public async Task It_answers_a_change_query_naming_either_spelling_as_rejected(string profileName)
        {
            var result = await CreateCaseCollisionService()
                .CheckProfileUsageAsync(
                    new ParsedProfileHeader("Student", profileName, ProfileUsageType.Readable),
                    RequestMethod.GET,
                    applicationId: 1,
                    tenantId: null
                );

            ShouldRefuseAsInvalid(result, "Accept");
        }

        [Test]
        public async Task It_still_applies_the_loaded_profile_to_a_client_it_is_assigned_to()
        {
            var result = await CreateCaseCollisionService(LoadedProfileId)
                .ResolveProfileAsync(
                    null,
                    RequestMethod.GET,
                    "Ed-Fi",
                    "Student",
                    applicationId: 1,
                    tenantId: null
                );

            result.IsSuccess.Should().BeTrue();
            result.ProfileContext!.ProfileName.Should().Be("CampusPolicy");
            result.ProfileContext.WasExplicitlySpecified.Should().BeFalse();
        }
    }

    /// <summary>
    /// Canonicalizing a profile drops the child rules of a rule that names a scalar, and a rule that
    /// an earlier element of the same member displaces. The catalog still rejects such a rule when it
    /// lists a server-generated name or an unknown member, and still loads a valid profile whose
    /// rules name members by another kind.
    /// </summary>
    public class Given_Profiles_Whose_Rules_Canonicalization_Drops : CachedProfileServiceTests
    {
        private static readonly (string Name, string Xml)[] _profiles =
        [
            (
                "ScalarRuleWithServerGeneratedName",
                """
                <Profile name="ScalarRuleWithServerGeneratedName">
                    <Resource name="School">
                        <WriteContentType memberSelection="ExcludeOnly">
                            <Object name="webSite" memberSelection="ExcludeOnly">
                                <Property name="id"/>
                            </Object>
                        </WriteContentType>
                    </Resource>
                </Profile>
                """
            ),
            (
                "DisplacedRuleWithUnknownMember",
                """
                <Profile name="DisplacedRuleWithUnknownMember">
                    <Resource name="School">
                        <WriteContentType memberSelection="IncludeAll">
                            <Object name="gradeLevels" memberSelection="ExcludeOnly">
                                <Property name="NoSuchProperty"/>
                            </Object>
                            <Collection name="gradeLevels" memberSelection="IncludeAll"/>
                        </WriteContentType>
                    </Resource>
                </Profile>
                """
            ),
            (
                "DisplacedRuleOfMemberKindWithUnknownMember",
                """
                <Profile name="DisplacedRuleOfMemberKindWithUnknownMember">
                    <Resource name="School">
                        <WriteContentType memberSelection="IncludeAll">
                            <Object name="gradeLevels" memberSelection="IncludeAll"/>
                            <Collection name="gradeLevels" memberSelection="ExcludeOnly">
                                <Property name="NoSuchProperty"/>
                            </Collection>
                        </WriteContentType>
                    </Resource>
                </Profile>
                """
            ),
            (
                "ValidKindMismatch",
                """
                <Profile name="ValidKindMismatch">
                    <Resource name="School">
                        <WriteContentType memberSelection="ExcludeOnly">
                            <Object name="webSite" memberSelection="IncludeAll"/>
                            <Object name="gradeLevels" memberSelection="ExcludeOnly">
                                <Property name="note"/>
                            </Object>
                        </WriteContentType>
                    </Resource>
                </Profile>
                """
            ),
            (
                "ValidOverlappingRules",
                """
                <Profile name="ValidOverlappingRules">
                    <Resource name="School">
                        <WriteContentType memberSelection="IncludeAll">
                            <Object name="gradeLevels" memberSelection="IncludeAll"/>
                            <Collection name="gradeLevels" memberSelection="ExcludeOnly">
                                <Property name="note"/>
                            </Collection>
                        </WriteContentType>
                    </Resource>
                </Profile>
                """
            ),
        ];

        private CachedProfileService _service = null!;

        [SetUp]
        public void Setup()
        {
            var apiSchemaDocuments = CreateMinimalApiSchemaDocuments();
            var resourceNode = (System.Text.Json.Nodes.JsonObject)
                apiSchemaDocuments
                    .GetCoreProjectSchema()
                    .FindResourceSchemaNodeByResourceName(new("School"))!;
            resourceNode["jsonSchemaForInsert"] = System.Text.Json.Nodes.JsonNode.Parse(
                """
                { "type": "object", "properties": {
                    "webSite": { "type": "string" },
                    "gradeLevels": { "type": "array", "items": { "type": "object", "properties": {
                        "gradeLevelDescriptor": { "type": "string" },
                        "note": { "type": "string" } } } } } }
                """
            );
            var schemaProvider = A.Fake<IEffectiveApiSchemaProvider>();
            A.CallTo(() => schemaProvider.Documents).Returns(apiSchemaDocuments);

            CmsProfileResponse[] catalog =
            [
                .. _profiles.Select(
                    (profile, index) => new CmsProfileResponse(index + 1, profile.Name, profile.Xml)
                ),
            ];
            var cmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => cmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(Task.FromResult<IReadOnlyList<CmsProfileResponse>>(catalog));
            foreach (CmsProfileResponse profile in catalog)
            {
                A.CallTo(() => cmsProvider.GetProfileAsync(profile.Id, A<string?>._))
                    .Returns(Task.FromResult<CmsProfileResponse?>(profile));
            }

            _service = CreateService(
                cmsProvider,
                profileDataValidator: new ProfileDataValidator(NullLogger<ProfileDataValidator>.Instance),
                effectiveApiSchemaProvider: schemaProvider
            );
        }

        private Task<ProfileResolutionResult> Write(string profileName) =>
            _service.ResolveProfileAsync(
                new ParsedProfileHeader("School", profileName, ProfileUsageType.Writable),
                RequestMethod.PUT,
                "Ed-Fi",
                "School",
                applicationId: 1,
                tenantId: null
            );

        [TestCase("ScalarRuleWithServerGeneratedName")]
        [TestCase("DisplacedRuleWithUnknownMember")]
        [TestCase("DisplacedRuleOfMemberKindWithUnknownMember")]
        public async Task It_rejects_the_profile_and_answers_406(string profileName)
        {
            (await _service.GetProfileDefinitionAsync(profileName, null)).Should().BeNull();

            ProfileResolutionResult result = await Write(profileName);

            result.IsSuccess.Should().BeFalse();
            result.Error!.StatusCode.Should().Be(406);
            result.Error.ErrorType.Should().Be("urn:ed-fi:api:profile:invalid-profile-usage");
        }

        [Test]
        public async Task It_loads_a_profile_whose_rules_name_members_by_another_kind()
        {
            (await Write("ValidKindMismatch")).IsSuccess.Should().BeTrue();

            ContentTypeDefinition write = (
                await _service.GetProfileDefinitionAsync("ValidKindMismatch", null)
            )!
                .Resources[0]
                .WriteContentType!;
            write.Objects.Should().BeEmpty();
            write.Properties.Should().ContainSingle(property => property.Name == "webSite");
            write.Collections.Should().ContainSingle(collection => collection.Name == "gradeLevels");
        }

        [Test]
        public async Task It_loads_overlapping_rules_and_keeps_the_rule_of_the_first_element()
        {
            (await Write("ValidOverlappingRules")).IsSuccess.Should().BeTrue();

            ContentTypeDefinition write = (
                await _service.GetProfileDefinitionAsync("ValidOverlappingRules", null)
            )!
                .Resources[0]
                .WriteContentType!;
            write.Objects.Should().BeEmpty();
            write
                .Collections.Should()
                .ContainSingle()
                .Which.MemberSelection.Should()
                .Be(MemberSelection.IncludeAll, "the Object element comes before the Collection element");
        }
    }

    /// <summary>
    /// When an <c>Object</c> and a <c>Collection</c> element name the same collection, the element
    /// that comes first in the XML decides what a read returns, as in the ODS/API.
    /// </summary>
    public class Given_A_Readable_Profile_With_Overlapping_Rules_For_A_Collection : CachedProfileServiceTests
    {
        private const string ExcludingObjectRule = """
            <Object name="addresses" memberSelection="ExcludeOnly">
                <Property name="nameOfCounty"/>
            </Object>
            """;

        private const string IncludingCollectionRule = """
            <Collection name="addresses" memberSelection="IncludeAll"/>
            """;

        private static async Task<JsonNode> ReadThrough(string rules)
        {
            string xml = $"""
                <Profile name="OverlappingRules">
                    <Resource name="School">
                        <ReadContentType memberSelection="IncludeAll">
                            {rules}
                        </ReadContentType>
                    </Resource>
                </Profile>
                """;

            var apiSchemaDocuments = CreateMinimalApiSchemaDocuments();
            var resourceNode = (JsonObject)
                apiSchemaDocuments
                    .GetCoreProjectSchema()
                    .FindResourceSchemaNodeByResourceName(new("School"))!;
            resourceNode["jsonSchemaForInsert"] = JsonNode.Parse(
                """
                { "type": "object", "properties": {
                    "schoolId": { "type": "integer" },
                    "addresses": { "type": "array", "items": { "type": "object", "properties": {
                        "city": { "type": "string" },
                        "nameOfCounty": { "type": "string" } } } } } }
                """
            );
            var schemaProvider = A.Fake<IEffectiveApiSchemaProvider>();
            A.CallTo(() => schemaProvider.Documents).Returns(apiSchemaDocuments);

            CmsProfileResponse profile = new(1, "OverlappingRules", xml);
            var cmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => cmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(Task.FromResult<IReadOnlyList<CmsProfileResponse>>([profile]));
            A.CallTo(() => cmsProvider.GetProfileAsync(1, A<string?>._))
                .Returns(Task.FromResult<CmsProfileResponse?>(profile));

            CachedProfileService service = CreateService(
                cmsProvider,
                profileDataValidator: new ProfileDataValidator(NullLogger<ProfileDataValidator>.Instance),
                effectiveApiSchemaProvider: schemaProvider
            );
            ProfileDefinition definition = (
                await service.GetProfileDefinitionAsync("OverlappingRules", null)
            )!;

            return new ReadableProfileProjector().Project(
                JsonNode.Parse(
                    """
                    { "schoolId": 1, "addresses": [ { "city": "Austin", "nameOfCounty": "Travis" } ] }
                    """
                )!,
                definition.Resources[0].ReadContentType!,
                new HashSet<string> { "schoolId" }
            );
        }

        [Test]
        public async Task It_filters_the_collection_by_an_object_element_that_comes_first()
        {
            JsonNode body = await ReadThrough(ExcludingObjectRule + IncludingCollectionRule);

            JsonObject address = body["addresses"]![0]!.AsObject();
            address["city"]!.GetValue<string>().Should().Be("Austin");
            address.ContainsKey("nameOfCounty").Should().BeFalse();
        }

        [Test]
        public async Task It_includes_the_collection_whole_when_the_collection_element_comes_first()
        {
            JsonNode body = await ReadThrough(IncludingCollectionRule + ExcludingObjectRule);

            JsonObject address = body["addresses"]![0]!.AsObject();
            address["city"]!.GetValue<string>().Should().Be("Austin");
            address["nameOfCounty"]!.GetValue<string>().Should().Be("Travis");
        }
    }

    /// <summary>
    /// A read IncludeAll rule keeps every member, so the catalog drops its Object and Collection
    /// rules that name members the resource lacks, even repeated ones, and the profile loads and
    /// reads every member. A write compiles a scope for each such rule, so the same rules reject a
    /// writable profile, and a read rule that selects members still rejects an unknown member.
    /// </summary>
    [TestFixture]
    public class Given_IncludeAll_Profiles_Naming_Members_The_Resource_Lacks : CachedProfileServiceTests
    {
        private const string UnknownRules = """
            <Object name="NoSuchObject" memberSelection="ExcludeOnly">
                <Property name="NoSuchProperty"/>
            </Object>
            <Object name="NoSuchObject" memberSelection="IncludeAll"/>
            <Collection name="NoSuchCollection" memberSelection="IncludeAll"/>
            <Collection name="NoSuchCollection" memberSelection="IncludeAll"/>
            <Collection name="addresses" memberSelection="IncludeAll">
                <Object name="NoSuchNestedObject" memberSelection="IncludeAll"/>
                <Object name="NoSuchNestedObject" memberSelection="IncludeAll"/>
                <Collection name="NoSuchNestedCollection" memberSelection="IncludeAll"/>
                <Collection name="NoSuchNestedCollection" memberSelection="IncludeAll"/>
            </Collection>
            """;

        private const string UnknownMemberOfExcludeOnlyCollection = """
            <Object name="NoSuchObject" memberSelection="IncludeAll"/>
            <Collection name="addresses" memberSelection="ExcludeOnly">
                <Property name="NoSuchProperty"/>
            </Collection>
            """;

        private const string Document = """
            { "schoolId": 1, "nameOfInstitution": "Alpha", "addresses": [ { "city": "Austin" } ] }
            """;

        private CachedProfileService _service = null!;

        [SetUp]
        public void Setup()
        {
            var apiSchemaDocuments = CreateMinimalApiSchemaDocuments();
            var resourceNode = (JsonObject)
                apiSchemaDocuments
                    .GetCoreProjectSchema()
                    .FindResourceSchemaNodeByResourceName(new("School"))!;
            resourceNode["jsonSchemaForInsert"] = JsonNode.Parse(
                """
                { "type": "object", "properties": {
                    "schoolId": { "type": "integer" },
                    "nameOfInstitution": { "type": "string" },
                    "addresses": { "type": "array", "items": { "type": "object", "properties": {
                        "city": { "type": "string" } } } } } }
                """
            );
            var schemaProvider = A.Fake<IEffectiveApiSchemaProvider>();
            A.CallTo(() => schemaProvider.Documents).Returns(apiSchemaDocuments);

            CmsProfileResponse[] catalog =
            [
                new(
                    1,
                    "ReadableUnknownRules",
                    ProfileXml("ReadableUnknownRules", "ReadContentType", UnknownRules)
                ),
                new(
                    2,
                    "WritableUnknownRules",
                    ProfileXml("WritableUnknownRules", "WriteContentType", UnknownRules)
                ),
                new(
                    3,
                    "ReadableExcludeOnlyUnknown",
                    ProfileXml(
                        "ReadableExcludeOnlyUnknown",
                        "ReadContentType",
                        UnknownMemberOfExcludeOnlyCollection
                    )
                ),
            ];
            var cmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => cmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(new ApplicationProfileInfo(1, []));
            A.CallTo(() => cmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(Task.FromResult<IReadOnlyList<CmsProfileResponse>>(catalog));
            foreach (CmsProfileResponse profile in catalog)
            {
                A.CallTo(() => cmsProvider.GetProfileAsync(profile.Id, A<string?>._))
                    .Returns(Task.FromResult<CmsProfileResponse?>(profile));
            }

            _service = CreateService(
                cmsProvider,
                profileDataValidator: new ProfileDataValidator(NullLogger<ProfileDataValidator>.Instance),
                effectiveApiSchemaProvider: schemaProvider
            );
        }

        private static string ProfileXml(string profileName, string contentType, string rules)
        {
            return $"""
                <Profile name="{profileName}">
                    <Resource name="School">
                        <{contentType} memberSelection="IncludeAll">
                            {rules}
                        </{contentType}>
                    </Resource>
                </Profile>
                """;
        }

        private Task<ProfileResolutionResult> Request(RequestMethod method, string profileName) =>
            _service.ResolveProfileAsync(
                new ParsedProfileHeader(
                    "School",
                    profileName,
                    method == RequestMethod.GET ? ProfileUsageType.Readable : ProfileUsageType.Writable
                ),
                method,
                "Ed-Fi",
                "School",
                applicationId: 1,
                tenantId: null
            );

        [Test]
        public async Task It_selects_the_readable_profile_and_reads_every_member()
        {
            ProfileResolutionResult result = await Request(RequestMethod.GET, "ReadableUnknownRules");

            result.IsSuccess.Should().BeTrue();
            result.ProfileContext!.ProfileName.Should().Be("ReadableUnknownRules");
            ContentTypeDefinition read = result.ProfileContext.ResourceProfile.ReadContentType!;
            read.Objects.Should().BeEmpty();
            CollectionRule addresses = read.Collections.Should().ContainSingle().Subject;
            addresses.Name.Should().Be("addresses");
            addresses.NestedObjects.Should().BeNullOrEmpty();
            addresses.NestedCollections.Should().BeNullOrEmpty();
            JsonNode body = new ReadableProfileProjector().Project(
                JsonNode.Parse(Document)!,
                read,
                new HashSet<string> { "schoolId" }
            );
            JsonNode.DeepEquals(body, JsonNode.Parse(Document)).Should().BeTrue(body.ToJsonString());
        }

        [Test]
        public async Task It_rejects_the_writable_profile()
        {
            ProfileResolutionResult result = await Request(RequestMethod.POST, "WritableUnknownRules");

            result.IsSuccess.Should().BeFalse();
            result.Error!.StatusCode.Should().Be(406);
            result.Error.ErrorType.Should().Be("urn:ed-fi:api:profile:invalid-profile-usage");
            (await _service.GetProfileDefinitionAsync("WritableUnknownRules", null)).Should().BeNull();
        }

        [Test]
        public async Task It_rejects_an_unknown_member_of_a_read_ExcludeOnly_collection()
        {
            ProfileResolutionResult result = await Request(RequestMethod.GET, "ReadableExcludeOnlyUnknown");

            result.IsSuccess.Should().BeFalse();
            result.Error!.StatusCode.Should().Be(406);
            result.Error.ErrorType.Should().Be("urn:ed-fi:api:profile:invalid-profile-usage");
            (await _service.GetProfileDefinitionAsync("ReadableExcludeOnlyUnknown", null)).Should().BeNull();
        }
    }

    /// <summary>
    /// The profile XSD allows a Property, Object or Collection name that is empty or whitespace. As the
    /// ODS/API does, the parser skips an empty name, so the catalog loads a profile with one in any
    /// mode that validates members, at the root and inside a nested rule. It keeps a whitespace name
    /// as written, so validation rejects it as an unknown member wherever members are validated, and
    /// the catalog logs that error and does not load the profile.
    /// </summary>
    [TestFixture]
    public class Given_Profiles_Naming_An_Empty_Or_Whitespace_Member : CachedProfileServiceTests
    {
        public enum Scope
        {
            RootWriteExcludeOnly,
            RootReadIncludeOnly,
            RootWriteIncludeAll,
            NestedReadExcludeOnly,
            NestedWriteIncludeOnly,
            NestedWriteIncludeAll,
        }

        [Test]
        public async Task It_loads_a_profile_naming_an_empty_member(
            [Values("Property", "Object", "Collection")] string kind,
            [Values] Scope scope
        )
        {
            (ProfileDefinition? definition, CapturingLogger logger) = await Load(
                ContentType(scope, Named(kind, ""))
            );

            definition.Should().NotBeNull(string.Join(Environment.NewLine, logger.Messages));
            logger
                .Messages.Should()
                .NotContain(logged => logged.Message.StartsWith("Profile validation failed with errors."));
        }

        [TestCase("Property", "Property ' ' in write content type does not exist in resource 'School'.")]
        [TestCase("Object", "Object ' ' in write content type does not exist in resource 'School'.")]
        [TestCase("Collection", "Collection ' ' in write content type does not exist in resource 'School'.")]
        public async Task It_rejects_a_root_member_rule_named_with_whitespace(string kind, string error)
        {
            await ShouldReject(ContentType(Scope.RootWriteExcludeOnly, Named(kind, " ")), error);
        }

        [TestCase("Property", "Property ' ' in collection 'addresses' (read content type) does not exist.")]
        [TestCase(
            "Object",
            "Nested object ' ' in collection 'addresses' (read content type) does not exist."
        )]
        [TestCase(
            "Collection",
            "Collection ' ' in collection 'addresses' (read content type) does not exist."
        )]
        public async Task It_rejects_a_member_rule_named_with_whitespace_in_a_nested_ExcludeOnly_rule(
            string kind,
            string error
        )
        {
            await ShouldReject(ContentType(Scope.NestedReadExcludeOnly, Named(kind, " ")), error);
        }

        [TestCase(
            "Property",
            Scope.RootReadIncludeOnly,
            "Property ' ' in read content type does not exist in resource 'School'."
        )]
        [TestCase(
            "Object",
            Scope.RootReadIncludeOnly,
            "Object ' ' in read content type does not exist in resource 'School'."
        )]
        [TestCase(
            "Collection",
            Scope.RootReadIncludeOnly,
            "Collection ' ' in read content type does not exist in resource 'School'."
        )]
        [TestCase(
            "Property",
            Scope.NestedWriteIncludeOnly,
            "Property ' ' in collection 'addresses' (write content type) does not exist."
        )]
        [TestCase(
            "Object",
            Scope.NestedWriteIncludeOnly,
            "Nested object ' ' in collection 'addresses' (write content type) does not exist."
        )]
        [TestCase(
            "Collection",
            Scope.NestedWriteIncludeOnly,
            "Collection ' ' in collection 'addresses' (write content type) does not exist."
        )]
        [TestCase(
            "Object",
            Scope.RootWriteIncludeAll,
            "Object ' ' in write content type does not exist in resource 'School'."
        )]
        [TestCase(
            "Collection",
            Scope.RootWriteIncludeAll,
            "Collection ' ' in write content type does not exist in resource 'School'."
        )]
        [TestCase(
            "Object",
            Scope.NestedWriteIncludeAll,
            "Nested object ' ' in collection 'addresses' (write content type) does not exist."
        )]
        [TestCase(
            "Collection",
            Scope.NestedWriteIncludeAll,
            "Collection ' ' in collection 'addresses' (write content type) does not exist."
        )]
        public async Task It_rejects_a_member_rule_named_with_whitespace_in_other_validated_scopes(
            string kind,
            Scope scope,
            string error
        )
        {
            await ShouldReject(ContentType(scope, Named(kind, " ")), error);
        }

        private static string ContentType(Scope scope, string rule) =>
            scope switch
            {
                Scope.RootWriteExcludeOnly => Write("ExcludeOnly", rule),
                Scope.RootReadIncludeOnly => Read("IncludeOnly", rule),
                Scope.RootWriteIncludeAll => Write("IncludeAll", rule),
                Scope.NestedReadExcludeOnly => Read("IncludeAll", Addresses("ExcludeOnly", rule)),
                Scope.NestedWriteIncludeOnly => Write("IncludeAll", Addresses("IncludeOnly", rule)),
                Scope.NestedWriteIncludeAll => Write("IncludeAll", Addresses("IncludeAll", rule)),
                _ => throw new ArgumentOutOfRangeException(nameof(scope)),
            };

        private static string Read(string memberSelection, string rules) =>
            $"""<ReadContentType memberSelection="{memberSelection}">{rules}</ReadContentType>""";

        private static string Write(string memberSelection, string rules) =>
            $"""<WriteContentType memberSelection="{memberSelection}">{rules}</WriteContentType>""";

        private static string Addresses(string memberSelection, string rules) =>
            $"""<Collection name="addresses" memberSelection="{memberSelection}">{rules}</Collection>""";

        /// <summary>
        /// A rule of <paramref name="kind"/> with the given name, as the CMS profile XSD accepts it:
        /// Object and Collection require memberSelection, which Property does not allow.
        /// </summary>
        private static string Named(string kind, string name) =>
            kind == "Property"
                ? $"""<Property name="{name}"/>"""
                : $"""<{kind} name="{name}" memberSelection="IncludeAll"/>""";

        private static async Task ShouldReject(string contentType, string error)
        {
            (ProfileDefinition? definition, CapturingLogger logger) = await Load(contentType);

            definition.Should().BeNull();

            LoggedMessage record = logger
                .Messages.Should()
                .ContainSingle(logged => logged.Message.StartsWith("Profile validation failed with errors."))
                .Subject;
            record.Level.Should().Be(LogLevel.Error, record.Message);
            string logged = record.Message;
            logged[(logged.IndexOf("Errors: ", StringComparison.Ordinal) + 8)..]
                .Split("; ")
                .Should()
                .Equal([LoggingSanitizer.SanitizeInternalValueForLogging(error)], logged);
        }

        private static async Task<(ProfileDefinition? Definition, CapturingLogger Logger)> Load(
            string contentType
        )
        {
            string xml = $"""
                <Profile name="NamedMember">
                    <Resource name="School">
                        {contentType}
                    </Resource>
                </Profile>
                """;
            var apiSchemaDocuments = CreateMinimalApiSchemaDocuments();
            var resourceNode = (JsonObject)
                apiSchemaDocuments
                    .GetCoreProjectSchema()
                    .FindResourceSchemaNodeByResourceName(new("School"))!;
            resourceNode["jsonSchemaForInsert"] = JsonNode.Parse(
                """
                { "type": "object", "properties": {
                    "schoolId": { "type": "integer" },
                    "addresses": { "type": "array", "items": { "type": "object", "properties": {
                        "city": { "type": "string" } } } } } }
                """
            );
            var schemaProvider = A.Fake<IEffectiveApiSchemaProvider>();
            A.CallTo(() => schemaProvider.Documents).Returns(apiSchemaDocuments);

            CmsProfileResponse profile = new(1, "NamedMember", xml);
            var cmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => cmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(Task.FromResult<IReadOnlyList<CmsProfileResponse>>([profile]));
            A.CallTo(() => cmsProvider.GetProfileAsync(1, A<string?>._))
                .Returns(Task.FromResult<CmsProfileResponse?>(profile));

            var logger = new CapturingLogger();
            CachedProfileService service = CreateService(
                cmsProvider,
                profileDataValidator: new ProfileDataValidator(NullLogger<ProfileDataValidator>.Instance),
                effectiveApiSchemaProvider: schemaProvider,
                logger: logger
            );

            return (await service.GetProfileDefinitionAsync("NamedMember", null), logger);
        }
    }

    /// <summary>
    /// The catalog checks ExcludeOnly rules against collection item keys from the compiled
    /// relational model. Here the Sample extension's own addresses collection is keyed by
    /// streetNumberName, a key the merged API schema loses, so a rule inside it may not exclude
    /// streetNumberName but may exclude its schoolReference. Base addresses items are keyed by their
    /// constraint, periods items by their one reference, and a rule may still exclude a whole
    /// collection.
    /// </summary>
    [TestFixture("ReadContentType")]
    [TestFixture("WriteContentType")]
    public class Given_A_Catalog_Keying_Collections_From_The_Compiled_Model(string contentType)
        : CachedProfileServiceTests
    {
        [Test]
        public async Task It_rejects_excluding_the_key_of_an_extension_collection_item()
        {
            (ProfileDefinition? definition, CapturingLogger logger) = await Load(
                Extension(Addresses("""<Property name="streetNumberName"/>"""))
            );

            definition.Should().BeNull();
            RejectionErrors(logger)
                .Should()
                .ContainSingle()
                .Which.Should()
                .Contain("streetNumberName")
                .And.Contain("identity member");
        }

        [Test]
        public async Task It_loads_excluding_a_reference_that_does_not_key_an_extension_collection_item()
        {
            (ProfileDefinition? definition, CapturingLogger logger) = await Load(
                Extension(Addresses("""<Property name="schoolReference"/>"""))
            );

            definition.Should().NotBeNull(string.Join(Environment.NewLine, logger.Messages));
        }

        [Test]
        public async Task It_rejects_excluding_the_key_of_a_base_collection_item()
        {
            (ProfileDefinition? definition, CapturingLogger logger) = await Load(
                Addresses("""<Property name="streetNumberName"/>""")
            );

            definition.Should().BeNull();
            RejectionErrors(logger).Should().ContainSingle().Which.Should().Contain("streetNumberName");
        }

        [Test]
        public async Task It_loads_excluding_a_reference_that_does_not_key_a_base_collection_item()
        {
            (ProfileDefinition? definition, CapturingLogger logger) = await Load(
                Addresses("""<Property name="schoolReference"/>""")
            );

            definition.Should().NotBeNull(string.Join(Environment.NewLine, logger.Messages));
        }

        [Test]
        public async Task It_rejects_excluding_the_reference_that_keys_a_collection_item()
        {
            (ProfileDefinition? definition, CapturingLogger logger) = await Load(
                """
                <Collection name="addresses" memberSelection="IncludeAll">
                    <Collection name="periods" memberSelection="ExcludeOnly">
                        <Property name="schoolReference"/>
                    </Collection>
                </Collection>
                """
            );

            definition.Should().BeNull();
            RejectionErrors(logger).Should().ContainSingle().Which.Should().Contain("schoolReference");
        }

        [Test]
        public async Task It_loads_excluding_a_whole_keyed_collection()
        {
            (ProfileDefinition? definition, CapturingLogger logger) = await Load(
                """
                <Extension name="sample" memberSelection="ExcludeOnly">
                    <Collection name="addresses" memberSelection="IncludeAll"/>
                </Extension>
                """
            );

            definition.Should().NotBeNull(string.Join(Environment.NewLine, logger.Messages));
        }

        [Test]
        public async Task It_rejects_an_object_rule_that_excludes_part_of_the_reference_keying_an_item()
        {
            (ProfileDefinition? definition, CapturingLogger logger) = await Load(
                """
                <Collection name="addresses" memberSelection="IncludeAll">
                    <Collection name="periods" memberSelection="IncludeOnly">
                        <Object name="schoolReference" memberSelection="ExcludeOnly">
                            <Property name="schoolId"/>
                        </Object>
                    </Collection>
                </Collection>
                """
            );

            // The key members cannot be added back once a rule inside the item excludes one.
            definition.Should().BeNull();
            RejectionErrors(logger).Should().ContainSingle().Which.Should().Contain("schoolId");
        }

        [Test]
        public async Task It_caches_IncludeOnly_rules_with_the_item_keys_they_leave_out()
        {
            (ProfileDefinition? definition, CapturingLogger logger) = await Load(
                """
                <Collection name="addresses" memberSelection="IncludeOnly">
                    <Collection name="periods" memberSelection="IncludeOnly">
                        <Property name="note"/>
                    </Collection>
                </Collection>
                <Extension name="Sample" memberSelection="IncludeOnly">
                    <Collection name="addresses" memberSelection="IncludeOnly"/>
                </Extension>
                """
            );

            definition.Should().NotBeNull(string.Join(Environment.NewLine, logger.Messages));
            ResourceProfile resource = definition!.Resources.Should().ContainSingle().Subject;
            ContentTypeDefinition content =
                contentType == "ReadContentType" ? resource.ReadContentType! : resource.WriteContentType!;

            // As in the ODS/API, each IncludeOnly collection rule keeps its items' key members: the
            // base addresses their own key, the periods inside them the reference that keys them, and
            // the extension addresses, once the extension name is canonicalized, their own key.
            CollectionRule addresses = content.CollectionRulesByName["addresses"];
            addresses.PropertyNameSet.Should().BeEquivalentTo("streetNumberName");
            addresses
                .NestedCollectionRulesByName["periods"]
                .PropertyNameSet.Should()
                .BeEquivalentTo("note", "schoolReference");
            content
                .ExtensionRulesByName["sample"]
                .CollectionRulesByName["addresses"]
                .PropertyNameSet.Should()
                .BeEquivalentTo("streetNumberName");
        }

        private static string Extension(string rules) =>
            $"""<Extension name="sample" memberSelection="IncludeAll">{rules}</Extension>""";

        private static string Addresses(string rules) =>
            $"""<Collection name="addresses" memberSelection="ExcludeOnly">{rules}</Collection>""";

        private static IEnumerable<string> RejectionErrors(CapturingLogger logger)
        {
            LoggedMessage record = logger
                .Messages.Should()
                .ContainSingle(logged => logged.Message.StartsWith("Profile validation failed with errors."))
                .Subject;
            string logged = record.Message;
            return logged[(logged.IndexOf("Errors: ", StringComparison.Ordinal) + 8)..].Split("; ");
        }

        private async Task<(ProfileDefinition? Definition, CapturingLogger Logger)> Load(string rules)
        {
            string xml = $"""
                <Profile name="CompiledKeys">
                    <Resource name="BusRoute">
                        <{contentType} memberSelection="IncludeAll">{rules}</{contentType}>
                    </Resource>
                </Profile>
                """;
            CmsProfileResponse profile = new(1, "CompiledKeys", xml);
            var cmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => cmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(Task.FromResult<IReadOnlyList<CmsProfileResponse>>([profile]));
            A.CallTo(() => cmsProvider.GetProfileAsync(1, A<string?>._))
                .Returns(Task.FromResult<CmsProfileResponse?>(profile));

            var logger = new CapturingLogger();
            CachedProfileService service = CreateService(
                cmsProvider,
                profileDataValidator: new ProfileDataValidator(NullLogger<ProfileDataValidator>.Instance),
                effectiveApiSchemaProvider: AlignedExtensionCollectionKeyFixture.CreateEffectiveApiSchemaProvider(),
                logger: logger,
                collectionItemKeyProvider: new ProfileCollectionItemKeyProvider(
                    AlignedExtensionCollectionKeyFixture.CreateMappingSetProvider(),
                    [AlignedExtensionCollectionKeyFixture.CreateRuntimeCompiler()],
                    NullLogger<ProfileCollectionItemKeyProvider>.Instance
                )
            );

            return (await service.GetProfileDefinitionAsync("CompiledKeys", null), logger);
        }
    }

    /// <summary>
    /// BusRoute declares its Sample extension under the <c>_ext</c> wrapper. A Property, Object or
    /// Collection rule naming the wrapper is rejected at load, whatever kind the rule is moved to,
    /// at the top level or nested, while an Extension rule naming a namespace still loads. Writes
    /// would otherwise remove the whole wrapper as an ordinary member while reads keep it.
    /// </summary>
    [TestFixture("ReadContentType")]
    [TestFixture("WriteContentType")]
    public class Given_A_Profile_Selecting_The_Extension_Wrapper(string contentType)
        : CachedProfileServiceTests
    {
        // As logged: the log sanitizer removes the quotes around the member name.
        private const string WrapperError =
            "Member _ext in {0} content type is the extension wrapper and is not profile-addressable. "
            + "Select an extension namespace with an Extension element instead.";

        [TestCase("""<Collection name="_ext" memberSelection="IncludeAll"/>""")]
        [TestCase("""<Object name="_ext" memberSelection="IncludeAll"/>""")]
        [TestCase("""<Property name="_ext"/>""")]
        public async Task It_rejects_a_rule_naming_the_wrapper(string rule)
        {
            (ProfileDefinition? definition, CapturingLogger logger) = await Load("ExcludeOnly", rule);

            definition.Should().BeNull();
            RejectionErrors(logger).Should().Equal(string.Format(WrapperError, ContentTypeLabel));
        }

        [Test]
        public async Task It_rejects_a_rule_naming_the_wrapper_inside_a_collection_item()
        {
            (ProfileDefinition? definition, CapturingLogger logger) = await Load(
                "IncludeAll",
                """
                <Collection name="addresses" memberSelection="ExcludeOnly">
                    <Object name="_ext" memberSelection="IncludeAll"/>
                </Collection>
                """
            );

            definition.Should().BeNull();
            RejectionErrors(logger).Should().Contain(string.Format(WrapperError, ContentTypeLabel));
        }

        [Test]
        public async Task It_loads_an_extension_rule_naming_a_namespace()
        {
            (ProfileDefinition? definition, CapturingLogger logger) = await Load(
                "ExcludeOnly",
                """<Extension name="sample" memberSelection="IncludeAll"/>"""
            );

            definition.Should().NotBeNull(string.Join(Environment.NewLine, logger.Messages));
        }

        [Test]
        public void It_does_not_treat_an_extension_namespace_or_item_filter_named_ext_as_the_wrapper()
        {
            ProfileDefinition definition = ProfileDefinitionParser
                .Parse(
                    $"""
                    <Profile name="Wrapper">
                        <Resource name="BusRoute">
                            <{contentType} memberSelection="IncludeAll">
                                <Extension name="_ext" memberSelection="IncludeAll"/>
                                <Collection name="addresses" memberSelection="IncludeAll">
                                    <Filter propertyName="_ext" filterMode="IncludeOnly">
                                        <Value>x</Value>
                                    </Filter>
                                </Collection>
                            </{contentType}>
                        </Resource>
                    </Profile>
                    """
                )
                .Definition!;

            ProfileDataValidator.CollectInvalidRuleNameFailures(definition).Should().BeEmpty();
        }

        private string ContentTypeLabel => contentType == "ReadContentType" ? "read" : "write";

        private static IEnumerable<string> RejectionErrors(CapturingLogger logger)
        {
            string logged = logger
                .Messages.Should()
                .ContainSingle(logged =>
                    logged.Level == LogLevel.Error
                    && logged.Message.StartsWith("Profile validation failed with errors.")
                )
                .Subject.Message;
            return logged[(logged.IndexOf("Errors: ", StringComparison.Ordinal) + 8)..].Split("; ");
        }

        private async Task<(ProfileDefinition? Definition, CapturingLogger Logger)> Load(
            string memberSelection,
            string rules
        )
        {
            string xml = $"""
                <Profile name="Wrapper">
                    <Resource name="BusRoute">
                        <{contentType} memberSelection="{memberSelection}">{rules}</{contentType}>
                    </Resource>
                </Profile>
                """;
            CmsProfileResponse profile = new(1, "Wrapper", xml);
            var cmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => cmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(Task.FromResult<IReadOnlyList<CmsProfileResponse>>([profile]));
            A.CallTo(() => cmsProvider.GetProfileAsync(1, A<string?>._))
                .Returns(Task.FromResult<CmsProfileResponse?>(profile));

            var logger = new CapturingLogger();
            CachedProfileService service = CreateService(
                cmsProvider,
                profileDataValidator: new ProfileDataValidator(NullLogger<ProfileDataValidator>.Instance),
                effectiveApiSchemaProvider: AlignedExtensionCollectionKeyFixture.CreateEffectiveApiSchemaProvider(),
                logger: logger,
                collectionItemKeyProvider: new ProfileCollectionItemKeyProvider(
                    AlignedExtensionCollectionKeyFixture.CreateMappingSetProvider(),
                    [AlignedExtensionCollectionKeyFixture.CreateRuntimeCompiler()],
                    NullLogger<ProfileCollectionItemKeyProvider>.Instance
                )
            );

            return (await service.GetProfileDefinitionAsync("Wrapper", null), logger);
        }
    }

    /// <summary>
    /// The catalog reads collection keys for every resource in the compiled model before it
    /// validates any profile. A School collection of descriptor URIs is keyed by each item's own
    /// value, so reading its keys must not fail the catalog for a profile of another resource, and a
    /// profile naming that collection loads.
    /// </summary>
    [TestFixture("ReadContentType")]
    [TestFixture("WriteContentType")]
    public class Given_A_Catalog_Whose_Compiled_Model_Has_A_Scalar_Descriptor_Array(string contentType)
        : CachedProfileServiceTests
    {
        [Test]
        public async Task It_loads_a_profile_of_an_unrelated_resource()
        {
            (ProfileDefinition? definition, CapturingLogger logger) = await Load(
                "Student",
                """<Property name="firstName"/>"""
            );

            definition.Should().NotBeNull(string.Join(Environment.NewLine, logger.Messages));
        }

        [Test]
        public async Task It_loads_a_profile_excluding_the_whole_collection()
        {
            (ProfileDefinition? definition, CapturingLogger logger) = await Load(
                "School",
                """<Collection name="gradeLevelDescriptors" memberSelection="IncludeAll"/>"""
            );

            definition.Should().NotBeNull(string.Join(Environment.NewLine, logger.Messages));
        }

        [Test]
        public async Task It_rejects_a_profile_naming_a_member_inside_the_scalar_items()
        {
            (ProfileDefinition? definition, CapturingLogger logger) = await Load(
                "School",
                """
                <Collection name="gradeLevelDescriptors" memberSelection="ExcludeOnly">
                    <Property name="codeValue"/>
                </Collection>
                """
            );

            definition.Should().BeNull(string.Join(Environment.NewLine, logger.Messages));
            logger
                .Messages.Should()
                .ContainSingle(logged =>
                    logged.Level == LogLevel.Error
                    && logged.Message.StartsWith("Profile validation failed with errors.")
                    && logged.Message.EndsWith(
                        "Errors: Property codeValue in collection gradeLevelDescriptors "
                            + $"{(contentType == "ReadContentType" ? "read" : "write")} content type does not exist."
                    )
                );
        }

        private async Task<(ProfileDefinition? Definition, CapturingLogger Logger)> Load(
            string resourceName,
            string excludedRules
        )
        {
            string xml = $"""
                <Profile name="ScalarArray">
                    <Resource name="{resourceName}">
                        <{contentType} memberSelection="ExcludeOnly">{excludedRules}</{contentType}>
                    </Resource>
                </Profile>
                """;
            CmsProfileResponse profile = new(1, "ScalarArray", xml);
            var cmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => cmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(Task.FromResult<IReadOnlyList<CmsProfileResponse>>([profile]));
            A.CallTo(() => cmsProvider.GetProfileAsync(1, A<string?>._))
                .Returns(Task.FromResult<CmsProfileResponse?>(profile));

            var logger = new CapturingLogger();
            CachedProfileService service = CreateService(
                cmsProvider,
                profileDataValidator: new ProfileDataValidator(NullLogger<ProfileDataValidator>.Instance),
                effectiveApiSchemaProvider: ScalarDescriptorArrayKeyFixture.CreateEffectiveApiSchemaProvider(),
                logger: logger,
                collectionItemKeyProvider: new ProfileCollectionItemKeyProvider(
                    ScalarDescriptorArrayKeyFixture.CreateMappingSetProvider(),
                    [ScalarDescriptorArrayKeyFixture.CreateRuntimeCompiler()],
                    NullLogger<ProfileCollectionItemKeyProvider>.Instance
                )
            );

            return (await service.GetProfileDefinitionAsync("ScalarArray", null), logger);
        }
    }

    /// <summary>
    /// The catalog resolves collection keys after the empty-catalog fast path and before it
    /// validates any profile. When the mapping set cannot be resolved, the catalog build fails as
    /// unavailable profile data and nothing is cached, so a later request builds it again.
    /// </summary>
    [TestFixture]
    public class Given_Collection_Keys_That_Are_Unavailable_Once : CachedProfileServiceTests
    {
        private const string Xml = """
            <Profile name="CompiledKeys">
                <Resource name="BusRoute">
                    <ReadContentType memberSelection="IncludeAll"/>
                </Resource>
            </Profile>
            """;

        [Test]
        public async Task It_fails_as_unavailable_then_loads_the_profile_on_the_next_request()
        {
            var compiler = AlignedExtensionCollectionKeyFixture.CreateRuntimeCompiler();
            var mappingSetProvider = A.Fake<IMappingSetProvider>();
            A.CallTo(() => mappingSetProvider.GetOrCreateAsync(A<MappingSetKey>._, A<CancellationToken>._))
                .Throws(new MappingSetUnavailableException("No mapping pack yet."))
                .Once()
                .Then.ReturnsLazily(
                    (MappingSetKey key, CancellationToken cancel) => compiler.CompileAsync(key, cancel)
                );
            CachedProfileService service = CreateCatalog(
                [new CmsProfileResponse(1, "CompiledKeys", Xml)],
                new ProfileCollectionItemKeyProvider(
                    mappingSetProvider,
                    [compiler],
                    NullLogger<ProfileCollectionItemKeyProvider>.Instance
                )
            );

            await service
                .Invoking(s => s.GetProfileDefinitionAsync("CompiledKeys", null))
                .Should()
                .ThrowAsync<ProfileDataUnavailableException>();
            (await service.GetProfileDefinitionAsync("CompiledKeys", null)).Should().NotBeNull();
        }

        [Test]
        public async Task It_does_not_resolve_collection_keys_for_an_empty_catalog()
        {
            var keyProvider = A.Fake<IProfileCollectionItemKeyProvider>();
            CachedProfileService service = CreateCatalog([], keyProvider);

            (await service.GetProfileDefinitionAsync("CompiledKeys", null)).Should().BeNull();
            A.CallTo(() => keyProvider.GetAsync(A<CancellationToken>._)).MustNotHaveHappened();
        }

        private static CachedProfileService CreateCatalog(
            IReadOnlyList<CmsProfileResponse> profiles,
            IProfileCollectionItemKeyProvider keyProvider
        )
        {
            var cmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => cmsProvider.GetProfilesAsync(A<string?>._)).Returns(Task.FromResult(profiles));
            foreach (CmsProfileResponse profile in profiles)
            {
                A.CallTo(() => cmsProvider.GetProfileAsync(profile.Id, A<string?>._))
                    .Returns(Task.FromResult<CmsProfileResponse?>(profile));
            }

            return CreateService(
                cmsProvider,
                profileDataValidator: new ProfileDataValidator(NullLogger<ProfileDataValidator>.Instance),
                effectiveApiSchemaProvider: AlignedExtensionCollectionKeyFixture.CreateEffectiveApiSchemaProvider(),
                collectionItemKeyProvider: keyProvider
            );
        }
    }

    /// <summary>
    /// As in the ODS/API, a Property rule that names a collection, or an object that is not a
    /// reference object, excludes the whole member under ExcludeOnly, and rejects the profile under
    /// IncludeOnly. A Property rule that names a reference object stays a property rule. School
    /// gradeLevels is a collection, LearningStandard contentStandard an embedded object, and
    /// School localEducationAgencyReference and Cohort programs[*].programReference reference
    /// objects of the Data Standard 5.2 schema.
    /// </summary>
    [TestFixture]
    public class Given_Property_Rules_That_Name_Collections_Or_Objects : CachedProfileServiceTests
    {
        private const string ProfileName = "PropertyStructures";

        private static (CachedProfileService Service, CapturingLogger Logger) CreateCatalog(string resources)
        {
            CmsProfileResponse profile = new(
                1,
                ProfileName,
                $"""<Profile name="{ProfileName}">{resources}</Profile>"""
            );
            var cmsProvider = A.Fake<IProfileCmsProvider>();
            A.CallTo(() => cmsProvider.GetApplicationProfileInfoAsync(A<long>._, A<string?>._))
                .Returns(new ApplicationProfileInfo(1, []));
            A.CallTo(() => cmsProvider.GetProfilesAsync(A<string?>._))
                .Returns(Task.FromResult<IReadOnlyList<CmsProfileResponse>>([profile]));
            A.CallTo(() => cmsProvider.GetProfileAsync(1, A<string?>._))
                .Returns(Task.FromResult<CmsProfileResponse?>(profile));

            var logger = new CapturingLogger();
            CachedProfileService service = CreateService(
                cmsProvider,
                profileDataValidator: new ProfileDataValidator(NullLogger<ProfileDataValidator>.Instance),
                effectiveApiSchemaProvider: CreateAuthoritativeSchemaProvider(),
                logger: logger
            );
            return (service, logger);
        }

        private static string Resource(string resourceName, string memberSelection, string rules) => $"""
            <Resource name="{resourceName}">
                <ReadContentType memberSelection="{memberSelection}">{rules}</ReadContentType>
                <WriteContentType memberSelection="{memberSelection}">{rules}</WriteContentType>
            </Resource>
            """;

        [Test]
        public async Task It_loads_an_ExcludeOnly_property_naming_a_collection_or_an_object_as_a_rule_for_the_whole_member()
        {
            (CachedProfileService service, CapturingLogger logger) = CreateCatalog(
                Resource(
                    "School",
                    "ExcludeOnly",
                    """
                    <Property name="gradeLevels"/>
                    <Property name="localEducationAgencyReference"/>
                    <Property name="webSite"/>
                    """
                ) + Resource("LearningStandard", "ExcludeOnly", """<Property name="contentStandard"/>""")
            );

            ProfileDefinition? definition = await service.GetProfileDefinitionAsync(ProfileName, null);

            definition.Should().NotBeNull(string.Join(Environment.NewLine, logger.Messages));
            ResourceProfile school = definition!.Resources.Single(r => r.ResourceName == "School");
            foreach (
                ContentTypeDefinition contentType in new[]
                {
                    school.ReadContentType!,
                    school.WriteContentType!,
                }
            )
            {
                contentType
                    .PropertyNameSet.Should()
                    .BeEquivalentTo("localEducationAgencyReference", "webSite");
                contentType.ObjectRulesByName.Should().BeEmpty();
                contentType
                    .CollectionRulesByName.Should()
                    .ContainSingle()
                    .Which.Value.Should()
                    .BeEquivalentTo(
                        new CollectionRule(
                            "gradeLevels",
                            MemberSelection.IncludeAll,
                            null,
                            null,
                            null,
                            null,
                            null,
                            null
                        )
                    );
            }

            ResourceProfile learningStandard = definition.Resources.Single(r =>
                r.ResourceName == "LearningStandard"
            );
            foreach (
                ContentTypeDefinition contentType in new[]
                {
                    learningStandard.ReadContentType!,
                    learningStandard.WriteContentType!,
                }
            )
            {
                contentType.PropertyNameSet.Should().BeEmpty();
                contentType.CollectionRulesByName.Should().BeEmpty();
                contentType
                    .ObjectRulesByName.Should()
                    .ContainSingle()
                    .Which.Value.Should()
                    .BeEquivalentTo(
                        new ObjectRule(
                            "contentStandard",
                            MemberSelection.IncludeAll,
                            null,
                            null,
                            null,
                            null,
                            null
                        )
                    );
            }
        }

        [Test]
        public async Task It_loads_an_IncludeOnly_property_naming_a_reference_object()
        {
            (CachedProfileService service, CapturingLogger logger) = CreateCatalog(
                Resource(
                    "School",
                    "IncludeOnly",
                    """
                    <Property name="nameOfInstitution"/>
                    <Property name="localEducationAgencyReference"/>
                    """
                )
                    + Resource(
                        "Cohort",
                        "IncludeOnly",
                        """
                        <Collection name="programs" memberSelection="IncludeOnly">
                            <Property name="programReference"/>
                        </Collection>
                        """
                    )
            );

            (await service.GetProfileDefinitionAsync(ProfileName, null))
                .Should()
                .NotBeNull(string.Join(Environment.NewLine, logger.Messages));
        }

        [Test]
        public async Task It_loads_an_IncludeOnly_property_naming_a_collection_inside_an_object_an_ExcludeOnly_rule_lists()
        {
            // The ExcludeOnly rule excludes contentStandard whole, so, as in the ODS/API, the rule
            // under it is never applied and does not make the profile invalid.
            (CachedProfileService service, CapturingLogger logger) = CreateCatalog(
                Resource(
                    "LearningStandard",
                    "ExcludeOnly",
                    """
                    <Object name="contentStandard" memberSelection="IncludeOnly">
                        <Property name="authors"/>
                    </Object>
                    """
                )
            );

            (await service.GetProfileDefinitionAsync(ProfileName, null))
                .Should()
                .NotBeNull(string.Join(Environment.NewLine, logger.Messages));
            logger.Messages.Should().NotContain(logged => logged.Level >= LogLevel.Warning);
        }

        // The Object element comes first, so, as in the ODS/API, it is the rule for contentStandard,
        // and the element after it never applies, whether it is a Collection element or another
        // Object element.
        [TestCase("Collection")]
        [TestCase("Object")]
        public async Task It_loads_an_IncludeOnly_property_naming_a_collection_inside_a_displaced_rule_and_applies_the_first_rule(
            string displacedElement
        )
        {
            (CachedProfileService service, CapturingLogger logger) = CreateCatalog(
                Resource(
                    "LearningStandard",
                    "IncludeAll",
                    $"""
                    <Object name="contentStandard" memberSelection="IncludeAll"/>
                    <{displacedElement} name="contentStandard" memberSelection="IncludeOnly">
                        <Property name="authors"/>
                    </{displacedElement}>
                    """
                )
            );

            (await service.GetProfileDefinitionAsync(ProfileName, null))
                .Should()
                .NotBeNull(string.Join(Environment.NewLine, logger.Messages));
            logger.Messages.Should().NotContain(logged => logged.Level >= LogLevel.Warning);

            foreach (
                (ProfileUsageType usageType, RequestMethod method) in new[]
                {
                    (ProfileUsageType.Readable, RequestMethod.GET),
                    (ProfileUsageType.Writable, RequestMethod.PUT),
                }
            )
            {
                ProfileResolutionResult result = await service.ResolveProfileAsync(
                    new ParsedProfileHeader("LearningStandard", ProfileName, usageType),
                    method,
                    "Ed-Fi",
                    "LearningStandard",
                    applicationId: 1,
                    tenantId: null
                );

                result.IsSuccess.Should().BeTrue(result.Error?.Detail);
                ResourceProfile resourceProfile = result.ProfileContext!.ResourceProfile;
                ContentTypeDefinition contentType =
                    method == RequestMethod.GET
                        ? resourceProfile.ReadContentType!
                        : resourceProfile.WriteContentType!;
                contentType.CollectionRulesByName.Should().BeEmpty();
                ObjectRule contentStandard = contentType
                    .ObjectRulesByName.Should()
                    .ContainSingle()
                    .Which.Value;
                contentStandard.Name.Should().Be("contentStandard");
                contentStandard
                    .MemberSelection.Should()
                    .Be(MemberSelection.IncludeAll, "the IncludeAll Object element comes first");
                contentStandard.Properties.Should().BeNullOrEmpty();
            }
        }

        // The same elements in the other order: the IncludeOnly element comes first and applies, so
        // its Property element naming the authors collection makes the profile invalid.
        [TestCase("Collection")]
        [TestCase("Object")]
        public async Task It_rejects_an_IncludeOnly_property_naming_a_collection_in_the_first_of_two_rules_for_a_member(
            string firstElement
        )
        {
            (CachedProfileService service, CapturingLogger logger) = CreateCatalog(
                Resource(
                    "LearningStandard",
                    "IncludeAll",
                    $"""
                    <{firstElement} name="contentStandard" memberSelection="IncludeOnly">
                        <Property name="authors"/>
                    </{firstElement}>
                    <Object name="contentStandard" memberSelection="IncludeAll"/>
                    """
                )
            );

            (await service.GetProfileDefinitionAsync(ProfileName, null)).Should().BeNull();
            logger
                .Messages.Should()
                .ContainSingle(logged => logged.Message.StartsWith("Profile validation failed with errors."))
                .Which.Message.Should()
                .Contain("authors")
                .And.Contain("names a collection");

            ProfileResolutionResult result = await service.ResolveProfileAsync(
                new ParsedProfileHeader("LearningStandard", ProfileName, ProfileUsageType.Writable),
                RequestMethod.PUT,
                "Ed-Fi",
                "LearningStandard",
                applicationId: 1,
                tenantId: null
            );

            result.IsSuccess.Should().BeFalse();
            result.Error!.StatusCode.Should().Be(406);
        }

        [TestCase(
            "School",
            """<Property name="nameOfInstitution"/><Property name="gradeLevels"/>""",
            "Property gradeLevels in read content type IncludeOnly names a collection",
            ProfileUsageType.Readable
        )]
        [TestCase(
            "LearningStandard",
            """<Property name="description"/><Property name="contentStandard"/>""",
            "Property contentStandard in write content type IncludeOnly names an object that is not a reference",
            ProfileUsageType.Writable
        )]
        public async Task It_rejects_an_IncludeOnly_property_naming_a_collection_or_an_object_and_answers_406(
            string resourceName,
            string rules,
            string message,
            ProfileUsageType usageType
        )
        {
            (CachedProfileService service, CapturingLogger logger) = CreateCatalog(
                Resource(resourceName, "IncludeOnly", rules)
            );

            (await service.GetProfileDefinitionAsync(ProfileName, null)).Should().BeNull();
            LoggedMessage record = logger
                .Messages.Should()
                .ContainSingle(logged => logged.Message.StartsWith("Profile validation failed with errors."))
                .Subject;
            record.Level.Should().Be(LogLevel.Error, record.Message);
            record.Message.Should().Contain(message);

            ProfileResolutionResult result = await service.ResolveProfileAsync(
                new ParsedProfileHeader(resourceName, ProfileName, usageType),
                usageType == ProfileUsageType.Readable ? RequestMethod.GET : RequestMethod.PUT,
                "Ed-Fi",
                resourceName,
                applicationId: 1,
                tenantId: null
            );

            result.IsSuccess.Should().BeFalse();
            result.Error!.StatusCode.Should().Be(406);
            result.Error.ErrorType.Should().Be("urn:ed-fi:api:profile:invalid-profile-usage");
        }
    }
}
