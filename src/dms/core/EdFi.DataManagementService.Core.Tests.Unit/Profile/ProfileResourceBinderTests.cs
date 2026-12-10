// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.External.Profile;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Backend.Profile;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Model;
using EdFi.DataManagementService.Core.Profile;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Profile;

/// <summary>
/// The core project defines School and Contact. The Homograph and Sample extension projects each
/// define their own standalone Contact and Widget, and Sample also extends the core School.
/// </summary>
[TestFixture]
public class Given_Profile_Resources_Bound_To_The_Projects_Of_The_Api_Schema
{
    private static readonly ApiSchemaDocuments _documents = new ApiSchemaBuilder()
        .WithStartProject()
        .WithStartResource("School")
        .WithEndResource()
        .WithStartResource("Contact")
        .WithEndResource()
        .WithEndProject()
        .WithStartProject("Homograph")
        .WithStartResource("Contact")
        .WithEndResource()
        .WithStartResource("Widget")
        .WithEndResource()
        .WithStartResource("Gadget")
        .WithEndResource()
        .WithEndProject()
        .WithStartProject("Sample")
        .WithStartResource("Widget")
        .WithEndResource()
        .WithStartResource("School", isResourceExtension: true)
        .WithEndResource()
        .WithEndProject()
        .ToApiSchemaDocuments();

    private static (string? Project, string Failure) Bind(string resourceName, string? logicalSchema)
    {
        ProfileResourceBinding? binding = ProfileResourceBinder.Bind(
            new ResourceProfile(resourceName, logicalSchema, null, null),
            _documents,
            out string failure
        );
        return (binding?.ProjectSchema.ProjectName.Value, failure);
    }

    [Test]
    public void It_binds_a_resource_without_a_logical_schema_to_the_core_resource()
    {
        Bind("Contact", null).Project.Should().Be("Ed-Fi");
    }

    [TestCase("Homograph")]
    [TestCase("homograph")]
    public void It_binds_a_resource_to_the_project_its_logical_schema_names(string logicalSchema)
    {
        Bind("Contact", logicalSchema).Project.Should().Be("Homograph");
    }

    [Test]
    public void It_binds_a_resource_named_only_by_one_extension_project_without_a_logical_schema()
    {
        Bind("Gadget", null).Project.Should().Be("Homograph");
    }

    [Test]
    public void It_does_not_bind_a_resource_that_several_extension_projects_name_without_a_logical_schema()
    {
        (string? project, string failure) = Bind("Widget", null);

        project.Should().BeNull();
        failure
            .Should()
            .Be(
                "Resource 'Widget' exists in more than one extension project ('Homograph', 'Sample'), so it must give the logicalSchema of the one it names."
            );
    }

    [Test]
    public void It_binds_such_a_resource_by_its_logical_schema()
    {
        Bind("Widget", "Sample").Project.Should().Be("Sample");
    }

    [Test]
    public void It_does_not_bind_a_logical_schema_that_names_no_project()
    {
        (string? project, string failure) = Bind("Contact", "Unknown");

        project.Should().BeNull();
        failure
            .Should()
            .Be(
                "Resource 'Contact' names logical schema 'Unknown', which is not a project of the API schema."
            );
    }

    [Test]
    public void It_does_not_bind_a_resource_that_the_named_project_lacks()
    {
        (string? project, string failure) = Bind("School", "Homograph");

        project.Should().BeNull();
        failure.Should().Be("Resource 'School' does not exist in the 'Homograph' project of the API schema.");
    }

    [Test]
    public void It_does_not_bind_a_resource_extension_as_a_resource_of_its_project()
    {
        Bind("School", "Sample").Project.Should().BeNull();
    }

    [Test]
    public void It_does_not_bind_a_resource_no_project_names()
    {
        (string? project, string failure) = Bind("Course", null);

        project.Should().BeNull();
        failure.Should().Be("Resource 'Course' does not exist in the API schema.");
    }

    [Test]
    public void It_records_the_project_and_endpoint_name_of_each_bound_resource()
    {
        ProfileDefinition recorded = ProfileResourceBinder.RecordProjects(
            new ProfileDefinition(
                "Contacts",
                [
                    new ResourceProfile("Contact", null, null, null),
                    new ResourceProfile("Contact", "Homograph", null, null),
                    new ResourceProfile("Course", null, null, null),
                ]
            ),
            _documents
        );

        recorded
            .Resources.Select(resource => resource.Project)
            .Should()
            .Equal(
                new ProfileResourceProject("Ed-Fi", "ed-fi"),
                new ProfileResourceProject("Homograph", "homograph"),
                null
            );
    }

    [Test]
    public void It_applies_bound_rules_only_to_the_resource_of_their_project()
    {
        ResourceProfile bound = new("Contact", "Homograph", null, null)
        {
            Project = new ProfileResourceProject("Homograph", "homograph"),
        };

        bound.AppliesTo("Homograph", "contact").Should().BeTrue();
        bound.AppliesTo("Ed-Fi", "Contact").Should().BeFalse();
        bound.AppliesTo("Homograph", "Widget").Should().BeFalse();
    }

    [Test]
    public void It_records_the_project_without_changing_the_public_record_signatures()
    {
        // ResourceProfile ships in the packable Core assembly. A compiled consumer binds to the
        // four-parameter constructor and the four-output Deconstruct, so the project must not be
        // a positional parameter.
        Type contentType = typeof(ContentTypeDefinition);
        Type[] positionalTypes = [typeof(string), typeof(string), contentType, contentType];
        Type[] deconstructTypes = [.. positionalTypes.Select(type => type.MakeByRefType())];

        typeof(ResourceProfile).GetConstructor(positionalTypes).Should().NotBeNull();
        typeof(ResourceProfile).GetMethod("Deconstruct", deconstructTypes).Should().NotBeNull();
        typeof(ResourceProfile)
            .GetConstructors()
            .Where(constructor => constructor.IsPublic)
            .Should()
            .ContainSingle("only the positional constructor is public");
        typeof(ResourceProfile).GetMethods().Count(method => method.Name == "Deconstruct").Should().Be(1);
    }

    [Test]
    public void It_applies_rules_that_were_not_bound_to_no_resource()
    {
        ResourceProfile unbound = new("Contact", null, null, null);

        unbound.AppliesTo("Ed-Fi", "Contact").Should().BeFalse();
        unbound.AppliesTo("Homograph", "Contact").Should().BeFalse();
    }
}

/// <summary>
/// The core Contact and the Homograph Contact both have addresses items with addressType, city and
/// streetNumberName, but the core items are keyed by addressType and the Homograph items by city.
/// Only the Homograph Contact has a nickname. One profile holds an IncludeOnly addresses rule for
/// each Contact that lists only streetNumberName. The profile is loaded by the profile catalog with
/// the keys of the compiled relational model, and selected for each endpoint as the profile
/// resolution middleware selects it.
/// </summary>
[TestFixture]
public class Given_A_Profile_With_Rules_For_Same_Named_Resources_Of_Two_Projects
{
    private const string ProfileName = "Contact-Addresses";
    private const long ApplicationId = 1;

    private static readonly string _addressesRule = """
        <Collection name="addresses" memberSelection="IncludeOnly">
            <Property name="streetNumberName"/>
        </Collection>
        """;

    private static readonly string _profileXml = $"""
        <Profile name="{ProfileName}">
            <Resource name="Contact">
                <ReadContentType memberSelection="IncludeAll">{_addressesRule}</ReadContentType>
                <WriteContentType memberSelection="IncludeAll">{_addressesRule}</WriteContentType>
            </Resource>
            <Resource name="Contact" logicalSchema="Homograph">
                <ReadContentType memberSelection="IncludeAll">{_addressesRule}</ReadContentType>
                <WriteContentType memberSelection="IncludeAll">{_addressesRule}</WriteContentType>
            </Resource>
        </Profile>
        """;

    /// <summary>The Homograph Contact's nickname is a member only it has.</summary>
    private const string HomographNicknameProfile = """
        <Profile name="Homograph-Nickname">
            <Resource name="Contact" logicalSchema="Homograph">
                <ReadContentType memberSelection="ExcludeOnly">
                    <Property name="nickname"/>
                </ReadContentType>
            </Resource>
        </Profile>
        """;

    private const string CoreNicknameProfile = """
        <Profile name="Core-Nickname">
            <Resource name="Contact">
                <ReadContentType memberSelection="ExcludeOnly">
                    <Property name="nickname"/>
                </ReadContentType>
            </Resource>
        </Profile>
        """;

    private static readonly CmsProfileResponse[] _profiles =
    [
        new(1, ProfileName, _profileXml),
        new(2, "Homograph-Nickname", HomographNicknameProfile),
        new(3, "Core-Nickname", CoreNicknameProfile),
    ];

    private IEffectiveApiSchemaProvider _schema = null!;
    private MappingSet _mappingSet = null!;
    private CachedProfileService _service = null!;

    [OneTimeSetUp]
    public async Task Setup()
    {
        _schema = SameNamedContactsFixture.CreateEffectiveApiSchemaProvider();
        var compiler = SameNamedContactsFixture.CreateRuntimeCompiler();
        _mappingSet = await compiler.CompileAsync(compiler.GetCurrentKey(), CancellationToken.None);

        var cmsProvider = A.Fake<IProfileCmsProvider>();
        A.CallTo(() => cmsProvider.GetProfilesAsync(A<string?>._))
            .Returns(Task.FromResult<IReadOnlyList<CmsProfileResponse>>(_profiles));
        foreach (CmsProfileResponse profile in _profiles)
        {
            A.CallTo(() => cmsProvider.GetProfileAsync(profile.Id, A<string?>._))
                .Returns(Task.FromResult<CmsProfileResponse?>(profile));
        }
        A.CallTo(() => cmsProvider.GetApplicationProfileInfoAsync(ApplicationId, A<string?>._))
            .Returns(
                Task.FromResult<ApplicationProfileInfo?>(new ApplicationProfileInfo(ApplicationId, [1]))
            );

        var keyProvider = A.Fake<IProfileCollectionItemKeyProvider>();
        A.CallTo(() => keyProvider.GetAsync(A<CancellationToken>._))
            .Returns(ProfileCollectionItemKeys.FromModel(_mappingSet.Model));

        var services = new ServiceCollection();
        services.AddHybridCache();

        _service = new CachedProfileService(
            cmsProvider,
            new ProfileDataValidator(NullLogger<ProfileDataValidator>.Instance),
            _schema,
            keyProvider,
            services.BuildServiceProvider().GetRequiredService<HybridCache>(),
            new CacheSettings { ProfileCacheExpirationSeconds = 1800 },
            NullLogger<CachedProfileService>.Instance
        );
    }

    private async Task<ResourceProfile> Select(string projectName, RequestMethod method, bool explicitly)
    {
        ProfileUsageType usageType =
            method == RequestMethod.GET ? ProfileUsageType.Readable : ProfileUsageType.Writable;
        ParsedProfileHeader? header = explicitly
            ? new ParsedProfileHeader("Contact", ProfileName, usageType)
            : null;

        ProfileResolutionResult result = await _service.ResolveProfileAsync(
            header,
            method,
            projectName,
            "Contact",
            ApplicationId,
            tenantId: null
        );

        result.IsSuccess.Should().BeTrue(result.Error?.Errors.FirstOrDefault());
        result.ProfileContext.Should().NotBeNull();
        result.ProfileContext!.WasExplicitlySpecified.Should().Be(explicitly);
        return result.ProfileContext.ResourceProfile;
    }

    [TestCase("Ed-Fi", true)]
    [TestCase("Ed-Fi", false)]
    [TestCase("Homograph", true)]
    [TestCase("Homograph", false)]
    public async Task It_selects_the_rules_bound_to_the_endpoint_project(string projectName, bool explicitly)
    {
        foreach (RequestMethod method in new[] { RequestMethod.GET, RequestMethod.PUT })
        {
            (await Select(projectName, method, explicitly))
                .Project!.ProjectName.Should()
                .Be(projectName, $"{method}");
        }
    }

    /// <summary>
    /// Each endpoint reads its own items' key, and the other project's key field, an ordinary member
    /// there, stays hidden.
    /// </summary>
    [TestCase("Ed-Fi", "addressType", "city")]
    [TestCase("Homograph", "city", "addressType")]
    public async Task It_reads_the_key_of_the_endpoint_project_items_and_hides_the_other_field(
        string projectName,
        string keyField,
        string ordinaryField
    )
    {
        ResourceProfile resourceProfile = await Select(projectName, RequestMethod.GET, explicitly: true);

        JsonNode projected = new ReadableProfileProjector().Project(
            JsonNode.Parse(
                """
                {
                  "contactId": "C1",
                  "addresses": [ { "addressType": "Home", "city": "Austin", "streetNumberName": "1 Main" } ]
                }
                """
            )!,
            resourceProfile.ReadContentType!,
            new HashSet<string> { "contactId" }
        );

        JsonObject address = projected["addresses"]![0]!.AsObject();
        address.Select(member => member.Key).Should().BeEquivalentTo(keyField, "streetNumberName");
        address.ContainsKey(ordinaryField).Should().BeFalse(projected.ToJsonString());
    }

    /// <summary>
    /// A PUT that changes the streetNumberName of one stored item matches the item, at its full
    /// collection address, by the endpoint's compiled key, so the item is an update rather than a
    /// new item. The stored row reports the other field, which the rule hides, as a hidden member.
    /// No persisted merge runs here.
    /// </summary>
    [TestCase("Ed-Fi", "addressType", "Work", "city")]
    [TestCase("Homograph", "city", "Dallas", "addressType")]
    public async Task It_matches_the_stored_item_by_the_endpoint_project_key_and_reports_the_other_field_hidden(
        string projectName,
        string keyField,
        string keyValue,
        string hiddenField
    )
    {
        ResourceProfile resourceProfile = await Select(projectName, RequestMethod.PUT, explicitly: false);
        var resource = new QualifiedResourceName(projectName, "Contact");
        ResourceWritePlan writePlan = _mappingSet.GetWritePlanOrThrow(resource);
        JsonNode insertSchema = _schema
            .Documents.FindProjectSchemaForProjectName(new ProjectName(projectName))!
            .FindResourceSchemaNodeByResourceName(new ResourceName("Contact"))!["jsonSchemaForInsert"]!;
        IReadOnlyList<string> identityPaths = ["$.contactId"];
        IReadOnlyList<CompiledScopeDescriptor> catalog = CompiledScopeAdapterFactory.BuildFromWritePlan(
            writePlan,
            ContentTypeScopeDiscovery.DiscoverInlinedScopes(
                resourceProfile.WriteContentType!,
                writePlan
                    .TablePlansInDependencyOrder.Select(table => table.TableModel.JsonScope.Canonical)
                    .ToHashSet(),
                insertSchema,
                identityPaths
            )
        );

        ProfileWritePipelineResult result = ProfileWritePipeline.Execute(
            canonicalizedRequestBody: JsonNode.Parse(
                $$"""
                { "contactId": "C1", "addresses": [ { "{{keyField}}": "{{keyValue}}", "streetNumberName": "3 Oak" } ] }
                """
            )!,
            writeContentType: resourceProfile.WriteContentType!,
            resolvedContentType: ProfileContentType.Write,
            scopeCatalog: catalog,
            storedDocument: JsonNode.Parse(
                """
                {
                  "contactId": "C1",
                  "addresses": [
                    { "addressType": "Home", "city": "Austin", "streetNumberName": "1 Main" },
                    { "addressType": "Work", "city": "Dallas", "streetNumberName": "2 Elm" }
                  ]
                }
                """
            ),
            isCreate: false,
            profileName: ProfileName,
            resourceName: "Contact",
            method: "PUT",
            operation: "write",
            effectiveSchemaRequiredMembersByScope: EffectiveSchemaRequiredMembersBuilder.Build(
                insertSchema,
                catalog
            ),
            resourceIdentityJsonPaths: identityPaths
        );

        // Creatability is not deferred, so a new item the rule could not create would fail here.
        result.Failures.Should().BeEmpty();
        result.DeferredFailures.Should().BeEmpty();

        // An item that matches a stored row is an update, which the analyzer marks not creatable.
        VisibleRequestCollectionItem requestItem = result
            .Request!.VisibleRequestCollectionItems.Should()
            .ContainSingle()
            .Subject;
        requestItem.Creatable.Should().BeFalse("the item updates the stored row its key matches");
        requestItem.Address.JsonScope.Should().Be("$.addresses[*]");
        requestItem.Address.ParentAddress.JsonScope.Should().Be("$");
        requestItem.Address.ParentAddress.AncestorCollectionInstances.Should().BeEmpty();
        SemanticIdentityPart keyPart = requestItem
            .Address.SemanticIdentityInOrder.Should()
            .ContainSingle()
            .Subject;
        keyPart.RelativePath.Should().Be(keyField);
        keyPart.IsPresent.Should().BeTrue();
        keyPart.Value!.GetValue<string>().Should().Be(keyValue);

        result
            .Context!.VisibleStoredCollectionRows.Should()
            .ContainSingle(row =>
                CollectionRowAddressComparer.Instance.Equals(row.Address, requestItem.Address)
            )
            .Which.HiddenMemberPaths.Should()
            .Equal(hiddenField);
        ProfileWriteContractValidator
            .ValidateRequestContract(result.Request, catalog, ProfileName, "Contact", "PUT", "write")
            .Should()
            .BeEmpty();
        ProfileWriteContractValidator
            .ValidateWriteContext(result.Context, catalog, ProfileName, "Contact", "PUT", "write")
            .Should()
            .BeEmpty();
    }

    /// <summary>
    /// A rule bound to the Homograph Contact is validated against it, so it may name nickname,
    /// while the same rule bound to the core Contact names a member that resource lacks.
    /// </summary>
    [Test]
    public async Task It_validates_each_rule_against_the_resource_it_is_bound_to()
    {
        (await _service.GetProfileDefinitionAsync("Homograph-Nickname", null))
            .Should()
            .NotBeNull("the Homograph Contact has a nickname");
        (await _service.GetProfileDefinitionAsync("Core-Nickname", null))
            .Should()
            .BeNull("the core Contact has no nickname");
    }
}

/// <summary>
/// A core Contact and a Homograph Contact whose addresses items hold the same members, keyed by
/// addressType in the core project and by city in the Homograph project. Only the Homograph Contact
/// has a nickname.
/// </summary>
internal static class SameNamedContactsFixture
{
    private static string ContactSchema(string projectName, string keyField, string extraMember) => $$"""
        {
          "apiSchemaVersion": "1.0.0",
          "projectSchema": {
            "projectName": "{{projectName}}",
            "projectEndpointName": "{{projectName.ToLowerInvariant()}}",
            "projectVersion": "1.0.0",
            "isExtensionProject": {{(projectName == "Ed-Fi" ? "false" : "true")}},
            "abstractResources": {},
            "resourceNameMapping": { "Contact": "contacts" },
            "caseInsensitiveEndpointNameMapping": { "contacts": "contacts" },
            "resourceSchemas": {
              "contacts": {
                "resourceName": "Contact",
                "isDescriptor": false,
                "isResourceExtension": false,
                "isSubclass": false,
                "allowIdentityUpdates": false,
                "dateTimeJsonPaths": [], "booleanJsonPaths": [], "numericJsonPaths": [], "equalityConstraints": [],
                "arrayUniquenessConstraints": [
                  { "basePath": "$.addresses[*]", "paths": ["$.{{keyField}}"] }
                ],
                "identityJsonPaths": ["$.contactId"],
                "documentPathsMapping": {
                  "ContactId": { "isReference": false, "isPartOfIdentity": true, "isRequired": true,
                    "path": "$.contactId" }
                },
                "jsonSchemaForInsert": {
                  "type": "object",
                  "properties": {
                    "contactId": { "type": "string", "maxLength": 20 },
                    {{extraMember}}
                    "addresses": { "type": "array", "items": { "type": "object", "properties": {
                      "addressType": { "type": "string", "maxLength": 20 },
                      "city": { "type": "string", "maxLength": 20 },
                      "streetNumberName": { "type": "string", "maxLength": 20 } } } }
                  },
                  "required": ["contactId"]
                }
              }
            }
          }
        }
        """;

    private static readonly CompiledProfileSchema Schema = new(
        ContactSchema("Ed-Fi", "addressType", ""),
        ContactSchema("Homograph", "city", """ "nickname": { "type": "string", "maxLength": 20 }, """)
    );

    public static IEffectiveApiSchemaProvider CreateEffectiveApiSchemaProvider() =>
        Schema.CreateEffectiveApiSchemaProvider();

    public static RuntimeMappingSetCompiler CreateRuntimeCompiler() => Schema.CreateRuntimeCompiler();
}
