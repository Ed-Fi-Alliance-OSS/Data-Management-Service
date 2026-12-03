// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.Profile;
using EdFi.DataManagementService.Core.Startup;
using EdFi.DataManagementService.Core.Validation;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Profile;

/// <summary>
/// A BusRoute whose addresses items are keyed by streetNumberName, and whose Sample extension adds
/// its own <c>_ext.sample.addresses</c> collection, also keyed by streetNumberName and also holding a
/// schoolReference. The relational model compiles each address collection to its own table keyed by
/// its own constraint, and keys the base periods items, which have no constraint, by their one
/// schoolReference. The effective API schema merges array uniqueness constraints by their relative
/// paths alone, so the extension's constraint, whose relative path matches the base one, is dropped
/// from the merged schema: keys inferred from that schema would key the extension addresses items
/// by their schoolReference instead.
/// </summary>
internal static class AlignedExtensionCollectionKeyFixture
{
    public static readonly QualifiedResourceName BusRoute = new("Ed-Fi", "BusRoute");

    private const string CoreProjectSchema = """
        {
          "apiSchemaVersion": "1.0.0",
          "projectSchema": {
            "projectName": "Ed-Fi",
            "projectEndpointName": "ed-fi",
            "projectVersion": "1.0.0",
            "isExtensionProject": false,
            "abstractResources": {},
            "resourceNameMapping": { "BusRoute": "busRoutes", "School": "schools" },
            "caseInsensitiveEndpointNameMapping": { "busroutes": "busRoutes", "schools": "schools" },
            "resourceSchemas": {
              "busRoutes": {
                "resourceName": "BusRoute",
                "isDescriptor": false,
                "isResourceExtension": false,
                "isSubclass": false,
                "allowIdentityUpdates": false,
                "dateTimeJsonPaths": [], "booleanJsonPaths": [], "numericJsonPaths": [], "equalityConstraints": [],
                "arrayUniquenessConstraints": [
                  { "basePath": "$.addresses[*]", "paths": ["$.streetNumberName"] }
                ],
                "identityJsonPaths": ["$.busRouteId"],
                "documentPathsMapping": {
                  "BusRouteId": { "isReference": false, "isPartOfIdentity": true, "isRequired": true,
                    "path": "$.busRouteId" },
                  "AddressSchool": { "isReference": true, "isDescriptor": false, "isRequired": true,
                    "projectName": "Ed-Fi", "resourceName": "School",
                    "referenceJsonPaths": [
                      { "identityJsonPath": "$.schoolId",
                        "referenceJsonPath": "$.addresses[*].schoolReference.schoolId" },
                      { "identityJsonPath": "$.educationOrganizationId",
                        "referenceJsonPath": "$.addresses[*].schoolReference.educationOrganizationId" } ] },
                  "PeriodSchool": { "isReference": true, "isDescriptor": false, "isRequired": true,
                    "projectName": "Ed-Fi", "resourceName": "School",
                    "referenceJsonPaths": [
                      { "identityJsonPath": "$.schoolId",
                        "referenceJsonPath": "$.addresses[*].periods[*].schoolReference.schoolId" },
                      { "identityJsonPath": "$.educationOrganizationId",
                        "referenceJsonPath": "$.addresses[*].periods[*].schoolReference.educationOrganizationId" } ] }
                },
                "jsonSchemaForInsert": {
                  "type": "object",
                  "properties": {
                    "busRouteId": { "type": "integer" },
                    "addresses": { "type": "array", "items": { "type": "object", "properties": {
                      "streetNumberName": { "type": "string", "maxLength": 20 },
                      "schoolReference": { "type": "object", "properties": {
                        "schoolId": { "type": "integer" },
                        "educationOrganizationId": { "type": "integer" },
                        "link": { "type": "string", "maxLength": 255 } } },
                      "periods": { "type": "array", "items": { "type": "object", "properties": {
                        "note": { "type": "string", "maxLength": 20 },
                        "schoolReference": { "type": "object", "properties": {
                          "schoolId": { "type": "integer" },
                          "educationOrganizationId": { "type": "integer" },
                          "link": { "type": "string", "maxLength": 255 } } } } } } } } }
                  },
                  "required": ["busRouteId"]
                }
              },
              "schools": {
                "resourceName": "School",
                "isDescriptor": false,
                "isResourceExtension": false,
                "isSubclass": false,
                "allowIdentityUpdates": true,
                "dateTimeJsonPaths": [], "booleanJsonPaths": [], "numericJsonPaths": [], "equalityConstraints": [],
                "arrayUniquenessConstraints": [],
                "identityJsonPaths": ["$.educationOrganizationId", "$.schoolId"],
                "documentPathsMapping": {
                  "EducationOrganizationId": { "isReference": false, "path": "$.educationOrganizationId" },
                  "SchoolId": { "isReference": false, "path": "$.schoolId" }
                },
                "jsonSchemaForInsert": {
                  "type": "object",
                  "properties": {
                    "schoolId": { "type": "integer" },
                    "educationOrganizationId": { "type": "integer" }
                  },
                  "required": ["schoolId", "educationOrganizationId"]
                }
              }
            }
          }
        }
        """;

    private const string SampleProjectSchema = """
        {
          "apiSchemaVersion": "1.0.0",
          "projectSchema": {
            "projectName": "Sample",
            "projectEndpointName": "sample",
            "projectVersion": "1.0.0",
            "isExtensionProject": true,
            "abstractResources": {},
            "resourceNameMapping": { "BusRoute": "busRoutes" },
            "caseInsensitiveEndpointNameMapping": { "busroutes": "busRoutes" },
            "resourceSchemas": {
              "busRoutes": {
                "resourceName": "BusRoute",
                "isDescriptor": false,
                "isResourceExtension": true,
                "isSubclass": false,
                "allowIdentityUpdates": false,
                "dateTimeJsonPaths": [], "booleanJsonPaths": [], "numericJsonPaths": [], "equalityConstraints": [],
                "arrayUniquenessConstraints": [
                  { "basePath": "$._ext.sample.addresses[*]", "paths": ["$.streetNumberName"] }
                ],
                "identityJsonPaths": [],
                "documentPathsMapping": {
                  "ExtensionAddressSchool": { "isReference": true, "isDescriptor": false, "isRequired": true,
                    "projectName": "Ed-Fi", "resourceName": "School",
                    "referenceJsonPaths": [
                      { "identityJsonPath": "$.schoolId",
                        "referenceJsonPath": "$._ext.sample.addresses[*].schoolReference.schoolId" },
                      { "identityJsonPath": "$.educationOrganizationId",
                        "referenceJsonPath": "$._ext.sample.addresses[*].schoolReference.educationOrganizationId" } ] }
                },
                "jsonSchemaForInsert": {
                  "type": "object",
                  "properties": {
                    "_ext": { "type": "object", "properties": {
                      "sample": { "type": "object", "properties": {
                        "addresses": { "type": "array", "items": { "type": "object", "properties": {
                          "streetNumberName": { "type": "string", "maxLength": 20 },
                          "schoolReference": { "type": "object", "properties": {
                            "schoolId": { "type": "integer" },
                            "educationOrganizationId": { "type": "integer" },
                            "link": { "type": "string", "maxLength": 255 } } } } } } } } } }
                  }
                }
              }
            }
          }
        }
        """;

    /// <summary>
    /// The effective API schema profile validation reads, with the extension merged into the core
    /// resource as the deployment merges it.
    /// </summary>
    public static IEffectiveApiSchemaProvider CreateEffectiveApiSchemaProvider()
    {
        var provider = new EffectiveApiSchemaProvider(
            NullLogger<EffectiveApiSchemaProvider>.Instance,
            A.Fake<ICompiledSchemaCache>()
        );
        provider.Initialize(NormalizedNodes);
        return provider;
    }

    /// <summary>
    /// A runtime compiler for the same schema, with the strict passes the deployment compiles with.
    /// </summary>
    public static RuntimeMappingSetCompiler CreateRuntimeCompiler() =>
        new(() => EffectiveSchemaSet, new MappingSetCompiler(), SqlDialect.Pgsql, new PgsqlDialectRules());

    /// <summary>A mapping set provider that compiles the schema, as a deployment's provider does.</summary>
    public static IMappingSetProvider CreateMappingSetProvider()
    {
        var compiler = CreateRuntimeCompiler();
        var provider = A.Fake<IMappingSetProvider>();
        A.CallTo(() => provider.GetOrCreateAsync(A<MappingSetKey>._, A<CancellationToken>._))
            .ReturnsLazily(
                (MappingSetKey key, CancellationToken cancel) => compiler.CompileAsync(key, cancel)
            );
        return provider;
    }

    private static ApiSchemaDocumentNodes NormalizedNodes
    {
        get
        {
            var result = new ApiSchemaInputNormalizer(
                NullLogger<ApiSchemaInputNormalizer>.Instance
            ).Normalize(
                new ApiSchemaDocumentNodes(
                    JsonNode.Parse(CoreProjectSchema)!,
                    [JsonNode.Parse(SampleProjectSchema)!]
                )
            );

            return result is ApiSchemaNormalizationResult.SuccessResult success
                ? success.NormalizedNodes
                : throw new InvalidOperationException($"Schema normalization failed: {result}");
        }
    }

    private static EffectiveSchemaSet EffectiveSchemaSet =>
        new EffectiveSchemaSetBuilder(
            new EffectiveSchemaHashProvider(NullLogger<EffectiveSchemaHashProvider>.Instance),
            new ResourceKeySeedProvider(NullLogger<ResourceKeySeedProvider>.Instance)
        ).Build(NormalizedNodes);
}

public class ProfileCollectionItemKeysTests
{
    /// <summary>
    /// The keys read from a compiled model are the model's semantic identity bindings: each address
    /// collection, base and extension, is keyed by its own constraint, and the base periods items,
    /// which have none, by their one reference.
    /// </summary>
    [TestFixture]
    public class Given_A_Compiled_Model_With_An_Extension_Collection_Key : ProfileCollectionItemKeysTests
    {
        private IReadOnlyList<CollectionItemKeyPath> _keyPaths = null!;

        [SetUp]
        public async Task Setup()
        {
            var compiler = AlignedExtensionCollectionKeyFixture.CreateRuntimeCompiler();
            MappingSet mappingSet = await compiler.CompileAsync(
                compiler.GetCurrentKey(),
                CancellationToken.None
            );

            ProfileCollectionItemKeys
                .FromModel(mappingSet.Model)
                .TryGetKeyPaths(AlignedExtensionCollectionKeyFixture.BusRoute, out _keyPaths)
                .Should()
                .BeTrue();
        }

        [Test]
        public void It_keys_each_address_collection_by_its_own_constraint()
        {
            KeysOf("$.addresses[].").Should().Equal("$.addresses[].streetNumberName");
            KeysOf("$._ext.sample.addresses[].").Should().Equal("$._ext.sample.addresses[].streetNumberName");
        }

        [Test]
        public void It_keys_a_collection_without_a_constraint_by_its_one_reference()
        {
            KeysOf("$.addresses[].periods[].")
                .Should()
                .BeEquivalentTo(
                    "$.addresses[].periods[].schoolReference.schoolId",
                    "$.addresses[].periods[].schoolReference.educationOrganizationId"
                );
        }

        [Test]
        public void It_has_no_keys_for_any_other_scope()
        {
            _keyPaths
                .Select(key => key.ItemPrefix)
                .Distinct()
                .Should()
                .BeEquivalentTo("$.addresses[].", "$._ext.sample.addresses[].", "$.addresses[].periods[].");
        }

        private IEnumerable<string> KeysOf(string itemPrefix) =>
            _keyPaths.Where(key => key.ItemPrefix == itemPrefix).Select(key => key.KeyPath);
    }

    /// <summary>
    /// The provider resolves the deployment's mapping set by the compiler's current key and
    /// reports a mapping set it cannot resolve as profile data that is unavailable for now.
    /// </summary>
    [TestFixture]
    public class Given_A_Profile_Collection_Item_Key_Provider : ProfileCollectionItemKeysTests
    {
        [Test]
        public async Task It_reads_the_keys_of_the_current_mapping_set()
        {
            var provider = new ProfileCollectionItemKeyProvider(
                AlignedExtensionCollectionKeyFixture.CreateMappingSetProvider(),
                [AlignedExtensionCollectionKeyFixture.CreateRuntimeCompiler()],
                NullLogger<ProfileCollectionItemKeyProvider>.Instance
            );

            ProfileCollectionItemKeys keys = await provider.GetAsync(CancellationToken.None);

            keys.TryGetKeyPaths(AlignedExtensionCollectionKeyFixture.BusRoute, out var keyPaths)
                .Should()
                .BeTrue();
            keyPaths
                .Should()
                .Contain(new CollectionItemKeyPath("$.addresses[].", "$.addresses[].streetNumberName"));
        }

        [Test]
        public async Task It_reports_an_unavailable_mapping_set_as_unavailable_profile_data()
        {
            var mappingSetProvider = A.Fake<IMappingSetProvider>();
            A.CallTo(() => mappingSetProvider.GetOrCreateAsync(A<MappingSetKey>._, A<CancellationToken>._))
                .Throws(new MappingSetUnavailableException("No mapping pack."));
            var provider = new ProfileCollectionItemKeyProvider(
                mappingSetProvider,
                [AlignedExtensionCollectionKeyFixture.CreateRuntimeCompiler()],
                NullLogger<ProfileCollectionItemKeyProvider>.Instance
            );

            (
                await provider
                    .Invoking(p => p.GetAsync(CancellationToken.None))
                    .Should()
                    .ThrowAsync<ProfileDataUnavailableException>()
            ).WithInnerException<MappingSetUnavailableException>();
        }

        [Test]
        public async Task It_reports_a_missing_compiler_as_unavailable_profile_data()
        {
            var provider = new ProfileCollectionItemKeyProvider(
                A.Fake<IMappingSetProvider>(),
                [],
                NullLogger<ProfileCollectionItemKeyProvider>.Instance
            );

            await provider
                .Invoking(p => p.GetAsync(CancellationToken.None))
                .Should()
                .ThrowAsync<ProfileDataUnavailableException>();
        }
    }
}
