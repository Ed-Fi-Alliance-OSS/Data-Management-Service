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
/// with IncludeOnly and no child rules. As before rules were moved by member kind, the rule selects
/// nothing, so the write leaves the array out: the relational backend stores only object items and
/// would otherwise reject the request. The scope catalog, request shaping and stored projection are
/// built the way the profile write middleware builds them, from the compiled write plan, and the
/// shaped body is flattened by the relational writer.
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
    protected ContentTypeDefinition WriteContentType { get; private set; } = null!;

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

        // The profile as the catalog caches it.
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
        WriteContentType = writeContentType;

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

    protected void It_caches_no_rule_for_the_array()
    {
        WriteContentType.Objects.Should().BeEmpty();
        WriteContentType.Collections.Should().BeEmpty();
    }

    protected void It_shapes_the_body_without_the_descriptor_uris()
    {
        Result.Failures.Should().BeEmpty();
        Result.DeferredFailures.Should().BeEmpty();
        JsonObject body = Result.Request!.WritableRequestBody.AsObject();
        body.ContainsKey("gradeLevelDescriptors").Should().BeFalse(body.ToJsonString());
        body["nameOfInstitution"]!.GetValue<string>().Should().Be("A School");
        Result.Request.VisibleRequestCollectionItems.Should().BeEmpty();
    }

    /// <summary>
    /// The relational writer flattens the shaped body into the School row, with its name and no
    /// gradeLevelDescriptors rows, where the submitted URIs would fail its request validation.
    /// </summary>
    protected void It_flattens_the_school_without_descriptor_rows(
        RelationalWriteOperationKind operationKind,
        RelationalWriteTargetContext targetContext
    )
    {
        FlattenedWriteSet writeSet = new RelationalWriteFlattener().Flatten(
            new FlatteningInput(
                operationKind,
                targetContext,
                WritePlan,
                Result.Request!.WritableRequestBody,
                ResolvedReferenceSets.Create()
            )
        );

        writeSet.RootRow.CollectionCandidates.Should().BeEmpty();
        int nameColumn = writeSet
            .RootRow.TableWritePlan.ColumnBindings.Select(binding => binding.Column.ColumnName.Value)
            .ToList()
            .IndexOf("NameOfInstitution");
        nameColumn.Should().BeGreaterThanOrEqualTo(0);
        writeSet.RootRow.Values[nameColumn].Should().Be(new FlattenedWriteValue.Literal("A School"));
    }

    [TestFixture("IncludeAll")]
    [TestFixture("IncludeOnly")]
    public class Given_A_Create_With_Two_Descriptor_Uris(string itemMemberSelection)
        : ScalarCollectionItemWriteTests
    {
        [SetUp]
        public Task Setup() => ExecutePipeline(itemMemberSelection, storedDocument: null);

        [Test]
        public void It_keeps_no_rule_for_the_array() => It_caches_no_rule_for_the_array();

        [Test]
        public void It_leaves_the_uris_out_of_the_shaped_body() =>
            It_shapes_the_body_without_the_descriptor_uris();

        [Test]
        public void It_flattens_a_school_row_without_descriptor_rows() =>
            It_flattens_the_school_without_descriptor_rows(
                RelationalWriteOperationKind.Post,
                new RelationalWriteTargetContext.CreateNew(new DocumentUuid(Guid.NewGuid()))
            );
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
                JsonNode.Parse("""{ "schoolId": 1, "nameOfInstitution": "Stored School" }""")
            );

        [Test]
        public void It_keeps_no_rule_for_the_array() => It_caches_no_rule_for_the_array();

        [Test]
        public void It_leaves_the_uris_out_of_the_shaped_body() =>
            It_shapes_the_body_without_the_descriptor_uris();

        [Test]
        public void It_flattens_a_school_row_without_descriptor_rows() =>
            It_flattens_the_school_without_descriptor_rows(
                RelationalWriteOperationKind.Put,
                new RelationalWriteTargetContext.ExistingDocument(1, new DocumentUuid(Guid.NewGuid()))
            );

        [Test]
        public void It_projects_the_stored_school_without_descriptor_rows()
        {
            Result.Context!.VisibleStoredBody["nameOfInstitution"]!
                .GetValue<string>()
                .Should()
                .Be("Stored School");
            Result.Context.VisibleStoredCollectionRows.Should().BeEmpty();
        }
    }
}
