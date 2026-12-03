// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.External.Profile;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Profile;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Profile;

/// <summary>
/// A writable IncludeOnly profile whose <c>Object</c> rule names the School's
/// <c>gradeLevelDescriptors</c> array of descriptor URIs, selecting the items with IncludeAll or
/// with IncludeOnly and no child rules. The rule is canonicalized to a collection rule, so the
/// array is visible. Each item is its own key, which no rule inside the item can hide. The scope catalog, request shaping and stored
/// projection are built the way the profile write middleware builds them, from the compiled
/// write plan.
/// </summary>
public abstract class ScalarCollectionItemWriteTests
{
    private const string ProfileName = "Repro";
    private const string ResourceName = "School";
    private const string FirstUri = "uri://ed-fi.org/GradeLevelDescriptor#First grade";
    private const string SecondUri = "uri://ed-fi.org/GradeLevelDescriptor#Second grade";

    private const string RequestBody = $$"""
        {
          "schoolId": 1,
          "nameOfInstitution": "A School",
          "gradeLevelDescriptors": ["{{FirstUri}}", "{{SecondUri}}"]
        }
        """;

    protected ResourceWritePlan WritePlan { get; private set; } = null!;
    protected ProfileWritePipelineResult Result { get; private set; } = null!;

    protected async Task ExecutePipeline(string itemMemberSelection, JsonNode? storedDocument)
    {
        var compiler = ScalarDescriptorArrayKeyFixture.CreateRuntimeCompiler();
        MappingSet mappingSet = await compiler.CompileAsync(compiler.GetCurrentKey(), CancellationToken.None);
        WritePlan = mappingSet.GetWritePlanOrThrow(ScalarDescriptorArrayKeyFixture.School);

        IEffectiveApiSchemaProvider schemaProvider =
            ScalarDescriptorArrayKeyFixture.CreateEffectiveApiSchemaProvider();
        JsonNode insertSchema = schemaProvider
            .Documents.GetCoreProjectSchema()
            .FindResourceSchemaNodeByResourceName(new ResourceName(ResourceName))!["jsonSchemaForInsert"]!;

        ContentTypeDefinition writeContentType = ProfileMemberKindCanonicalizer
            .Canonicalize(
                ProfileDefinitionParser
                    .Parse(
                        $"""
                        <Profile name="Repro">
                            <Resource name="School">
                                <WriteContentType memberSelection="IncludeOnly">
                                    <Property name="nameOfInstitution" />
                                    <Object name="gradeLevelDescriptors" memberSelection="{itemMemberSelection}" />
                                </WriteContentType>
                            </Resource>
                        </Profile>
                        """
                    )
                    .Definition!,
                schemaProvider
            )
            .Resources[0]
            .WriteContentType!;
        writeContentType
            .Collections.Should()
            .ContainSingle(rule =>
                rule.Name == "gradeLevelDescriptors" && rule.MemberSelection.ToString() == itemMemberSelection
            );

        IReadOnlyList<string> identityPaths = ["$.schoolId"];
        IReadOnlyList<CompiledScopeDescriptor> catalog = CompiledScopeAdapterFactory.BuildFromWritePlan(
            WritePlan,
            ContentTypeScopeDiscovery.DiscoverInlinedScopes(
                writeContentType,
                WritePlan
                    .TablePlansInDependencyOrder.Select(table => table.TableModel.JsonScope.Canonical)
                    .ToHashSet(),
                insertSchema,
                identityPaths
            )
        );

        Result = ProfileWritePipeline.Execute(
            canonicalizedRequestBody: JsonNode.Parse(RequestBody)!,
            writeContentType: writeContentType,
            resolvedContentType: ProfileContentType.Write,
            scopeCatalog: catalog,
            storedDocument: storedDocument,
            isCreate: storedDocument is null,
            profileName: ProfileName,
            resourceName: ResourceName,
            method: storedDocument is null ? "POST" : "PUT",
            operation: "write",
            effectiveSchemaRequiredMembersByScope: EffectiveSchemaRequiredMembersBuilder.Build(
                insertSchema,
                catalog
            ),
            deferCreatabilityViolations: true,
            resourceIdentityJsonPaths: identityPaths
        );
    }

    protected void It_keeps_both_descriptor_uris_in_the_shaped_body()
    {
        Result.Failures.Should().BeEmpty();
        Result.DeferredFailures.Should().BeEmpty();
        Result.Request!.WritableRequestBody["gradeLevelDescriptors"]!
            .AsArray()
            .Select(item => item!.GetValue<string>())
            .Should()
            .Equal(FirstUri, SecondUri);
    }

    protected void It_keys_each_item_by_its_own_uri()
    {
        Result
            .Request!.VisibleRequestCollectionItems.Select(item =>
                item.Address.SemanticIdentityInOrder.Single()
            )
            .Select(part => (part.RelativePath, Value: part.Value!.GetValue<string>(), part.IsPresent))
            .Should()
            .Equal(("$", FirstUri, true), ("$", SecondUri, true));
    }

    [TestFixture("IncludeAll")]
    [TestFixture("IncludeOnly")]
    public class Given_A_Create_With_Two_Descriptor_Uris(string itemMemberSelection)
        : ScalarCollectionItemWriteTests
    {
        [SetUp]
        public Task Setup() => ExecutePipeline(itemMemberSelection, storedDocument: null);

        [Test]
        public void It_keeps_both_uris_in_the_shaped_body() =>
            It_keeps_both_descriptor_uris_in_the_shaped_body();

        [Test]
        public void It_keys_each_item_by_its_uri() => It_keys_each_item_by_its_own_uri();

        /// <summary>
        /// The relational backend stores only object collection items, with or without a profile,
        /// so it rejects the shaped body with the same request-shape validation failure.
        /// </summary>
        [Test]
        public void It_leaves_the_scalar_items_to_backend_request_validation()
        {
            Action flatten = () =>
                new RelationalWriteFlattener().Flatten(
                    new FlatteningInput(
                        RelationalWriteOperationKind.Post,
                        new RelationalWriteTargetContext.CreateNew(new DocumentUuid(Guid.NewGuid())),
                        WritePlan,
                        Result.Request!.WritableRequestBody,
                        ResolvedReferenceSets.Create()
                    )
                );

            flatten
                .Should()
                .Throw<RelationalWriteRequestValidationException>()
                .Which.ValidationFailures.Select(failure => failure.Message)
                .Should()
                .ContainSingle(message => message.Contains("expected object items"));
        }
    }

    [TestFixture("IncludeAll")]
    [TestFixture("IncludeOnly")]
    public class Given_An_Update_With_Two_Descriptor_Uris(string itemMemberSelection)
        : ScalarCollectionItemWriteTests
    {
        [SetUp]
        public Task Setup() =>
            ExecutePipeline(
                itemMemberSelection,
                JsonNode.Parse("""{ "schoolId": 1, "nameOfInstitution": "A School" }""")
            );

        [Test]
        public void It_keeps_both_uris_in_the_shaped_body() =>
            It_keeps_both_descriptor_uris_in_the_shaped_body();

        [Test]
        public void It_keys_each_item_by_its_uri() => It_keys_each_item_by_its_own_uri();

        [Test]
        public void It_projects_the_stored_state() =>
            Result.Context!.Request.WritableRequestBody["gradeLevelDescriptors"]!
                .AsArray()
                .Should()
                .HaveCount(2);
    }
}
