// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Backend.RelationalModel.Schema;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Plans.Tests.Unit;

[TestFixture]
public class Given_MappingSetManifestJsonEmitter
{
    private const string FixturePath = "Fixtures/runtime-plan-compilation/ApiSchema.json";
    private const string CollectionsNestedExtensionFixturePath =
        "Fixtures/runtime-plan-compilation/collections-nested-extension/fixture.manifest.json";
    private string _manifest = null!;

    [SetUp]
    public void Setup()
    {
        var mappingSets = BuildPermutedMappingSets(FixturePath, reverseMappingSetOrder: true);
        _manifest = MappingSetManifestJsonEmitter.Emit(mappingSets);
    }

    [Test]
    public void It_should_emit_lf_only_line_endings_with_no_trailing_whitespace()
    {
        _manifest.Should().EndWith("\n");
        _manifest.Should().NotContain("\r");

        foreach (var line in _manifest.Split('\n'))
        {
            line.Should().NotMatchRegex("[ \\t]+$");
        }
    }

    [Test]
    public void It_should_emit_deterministically_when_mapping_set_and_dictionary_inputs_are_permuted()
    {
        var forwardInput = BuildPermutedMappingSets(FixturePath, reverseMappingSetOrder: false);
        var reverseInput = BuildPermutedMappingSets(FixturePath, reverseMappingSetOrder: true);

        var manifestFromForwardInput = MappingSetManifestJsonEmitter.Emit(forwardInput);
        var manifestFromReverseInput = MappingSetManifestJsonEmitter.Emit(reverseInput);

        manifestFromForwardInput.Should().Be(manifestFromReverseInput);

        ReadMappingSetDialects(manifestFromForwardInput).Should().Equal("mssql", "pgsql");
    }

    [Test]
    public void It_should_include_all_resources_in_deterministic_name_order()
    {
        var resourceNamesByDialect = ReadResourceNamesByDialect(_manifest);

        resourceNamesByDialect.Keys.Should().BeEquivalentTo("mssql", "pgsql");
        resourceNamesByDialect["mssql"]
            .Should()
            .Equal(
                "Ed-Fi.AcademicSubjectDescriptor",
                "Ed-Fi.Program",
                "Ed-Fi.School",
                "Ed-Fi.Student",
                "Ed-Fi.StudentAddressCollection"
            );
        resourceNamesByDialect["pgsql"]
            .Should()
            .Equal(
                "Ed-Fi.AcademicSubjectDescriptor",
                "Ed-Fi.Program",
                "Ed-Fi.School",
                "Ed-Fi.Student",
                "Ed-Fi.StudentAddressCollection"
            );
    }

    [Test]
    public void It_should_emit_write_and_read_plan_properties_as_explicit_object_or_null()
    {
        var planPresenceByDialect = ReadPlanPresenceByDialect(_manifest);

        planPresenceByDialect.Keys.Should().BeEquivalentTo("mssql", "pgsql");

        foreach (var dialect in planPresenceByDialect.Keys)
        {
            planPresenceByDialect[dialect]
                ["Ed-Fi.AcademicSubjectDescriptor"]
                .Should()
                .Be(new PlanPresence(WritePlanIsNull: true, ReadPlanIsNull: true));
            planPresenceByDialect[dialect]
                ["Ed-Fi.Program"]
                .Should()
                .Be(new PlanPresence(WritePlanIsNull: false, ReadPlanIsNull: false));
            planPresenceByDialect[dialect]
                ["Ed-Fi.School"]
                .Should()
                .Be(new PlanPresence(WritePlanIsNull: false, ReadPlanIsNull: false));
            planPresenceByDialect[dialect]
                ["Ed-Fi.Student"]
                .Should()
                .Be(new PlanPresence(WritePlanIsNull: false, ReadPlanIsNull: false));
            planPresenceByDialect[dialect]
                ["Ed-Fi.StudentAddressCollection"]
                .Should()
                .Be(new PlanPresence(WritePlanIsNull: false, ReadPlanIsNull: false));
        }
    }

    [Test]
    public void It_should_emit_single_table_read_plan_as_a_compiled_diagnostic_summary()
    {
        var programResource = new QualifiedResourceName("Ed-Fi", "Program");
        var compiledMappingSets = BuildPermutedMappingSets(FixturePath, reverseMappingSetOrder: false);
        var summariesByDialect = ReadManifestReadPlanDiagnosticSummariesByDialect(
            _manifest,
            "Ed-Fi",
            "Program"
        );
        var expectedSummariesByDialect = ReadCompiledReadPlanDiagnosticSummariesByDialect(
            compiledMappingSets,
            programResource
        );

        summariesByDialect.Keys.Should().BeEquivalentTo("mssql", "pgsql");

        foreach (var dialect in summariesByDialect.Keys)
        {
            var readPlanSummary = summariesByDialect[dialect];
            var expectedSummary = expectedSummariesByDialect[dialect];

            readPlanSummary.Should().BeEquivalentTo(expectedSummary, options => options.WithStrictOrdering());
            readPlanSummary.TablePlans.Should().ContainSingle();
            readPlanSummary.TablePlans[0].SelectBySingleDocumentSqlSha256.Should().HaveLength(64);
            readPlanSummary.ReferenceIdentityProjectionPlanCount.Should().Be(0);
            readPlanSummary.DescriptorProjectionPlanCount.Should().Be(0);
        }
    }

    [Test]
    public void It_should_emit_multi_table_read_plan_as_a_compiled_diagnostic_summary()
    {
        var schoolResource = new QualifiedResourceName("Ed-Fi", "School");
        var mappingSets = BuildPermutedMappingSets(
            CollectionsNestedExtensionFixturePath,
            reverseMappingSetOrder: false
        );
        var manifest = MappingSetManifestJsonEmitter.Emit(mappingSets);
        var summariesByDialect = ReadManifestReadPlanDiagnosticSummariesByDialect(
            manifest,
            "Ed-Fi",
            "School"
        );
        var expectedSummariesByDialect = ReadCompiledReadPlanDiagnosticSummariesByDialect(
            mappingSets,
            schoolResource
        );

        summariesByDialect.Keys.Should().BeEquivalentTo("mssql", "pgsql");

        foreach (var dialect in summariesByDialect.Keys)
        {
            var readPlanSummary = summariesByDialect[dialect];
            var expectedSummary = expectedSummariesByDialect[dialect];

            readPlanSummary.Should().BeEquivalentTo(expectedSummary, options => options.WithStrictOrdering());
            readPlanSummary.TablePlans.Should().HaveCountGreaterThan(1);
            readPlanSummary.ReferenceIdentityProjectionPlanCount.Should().Be(0);
            readPlanSummary.DescriptorProjectionPlanCount.Should().Be(0);
        }
    }

    [Test]
    public void It_should_emit_projection_diagnostic_summaries_for_resources_with_compiled_projections()
    {
        var studentResource = new QualifiedResourceName("Ed-Fi", "Student");
        var compiledMappingSets = BuildPermutedMappingSets(FixturePath, reverseMappingSetOrder: false);
        var summariesByDialect = ReadManifestProjectionDiagnosticSummariesByDialect(
            _manifest,
            "Ed-Fi",
            "Student"
        );
        var expectedSummariesByDialect = ReadCompiledProjectionDiagnosticSummariesByDialect(
            compiledMappingSets,
            studentResource
        );

        summariesByDialect.Keys.Should().BeEquivalentTo("mssql", "pgsql");
        _manifest.Should().Contain("\"select_by_keyset_sql_sha256\"");
        _manifest.Should().Contain("\"select_by_single_document_sql_sha256\"");
        _manifest.Should().NotContain("\"select_by_keyset_sql\":");
        _manifest.Should().NotContain("\"select_by_single_document_sql\":");

        foreach (var dialect in summariesByDialect.Keys)
        {
            var projectionSummary = summariesByDialect[dialect];
            var expectedSummary = expectedSummariesByDialect[dialect];

            projectionSummary
                .Should()
                .BeEquivalentTo(expectedSummary, options => options.WithStrictOrdering());
            projectionSummary.ReferenceIdentityProjectionPlans.Should().ContainSingle();
            projectionSummary.DescriptorProjectionPlans.Should().ContainSingle();
            projectionSummary.DescriptorProjectionPlans[0].SelectByKeysetSqlSha256.Should().HaveLength(64);
            projectionSummary
                .DescriptorProjectionPlans[0]
                .SelectBySingleDocumentSqlSha256.Should()
                .HaveLength(64);
        }
    }

    [Test]
    public void It_should_emit_query_capability_diagnostics_for_supported_resources()
    {
        var studentResource = new QualifiedResourceName("Ed-Fi", "Student");
        var mappingSets = BuildPermutedMappingSets(FixturePath, reverseMappingSetOrder: false)
            .Select(mappingSet =>
                ReplaceQueryCapability(
                    mappingSet,
                    studentResource,
                    CreateSupportedQueryCapability(
                        new QualifiedResourceName("Ed-Fi", "AcademicSubjectDescriptor")
                    )
                )
            )
            .ToArray();
        var manifest = MappingSetManifestJsonEmitter.Emit(mappingSets);
        var summariesByDialect = ReadManifestQueryCapabilitySummariesByDialect(manifest, "Ed-Fi", "Student");

        summariesByDialect.Keys.Should().BeEquivalentTo("mssql", "pgsql");

        foreach (var dialect in summariesByDialect.Keys)
        {
            summariesByDialect[dialect]
                .Should()
                .BeEquivalentTo(
                    new QueryCapabilityDiagnosticSummary(
                        new QuerySupportSummary("supported", null, null),
                        [
                            new SupportedQueryFieldSummary(
                                "academicSubjectDescriptor",
                                "$.academicSubjectDescriptor",
                                "string",
                                new QueryFieldTargetSummary(
                                    "descriptor_id_column",
                                    "AcademicSubjectDescriptorId",
                                    new QualifiedResourceNameSummary("Ed-Fi", "AcademicSubjectDescriptor")
                                )
                            ),
                            new SupportedQueryFieldSummary(
                                "id",
                                "$.id",
                                "string",
                                new QueryFieldTargetSummary("document_uuid", null, null)
                            ),
                            new SupportedQueryFieldSummary(
                                "schoolId",
                                "$.schoolReference.schoolId",
                                "integer",
                                new QueryFieldTargetSummary("root_column", "School_SchoolId", null)
                            ),
                        ],
                        []
                    ),
                    options => options.WithStrictOrdering()
                );
        }
    }

    [Test]
    public void It_should_emit_collection_column_targets_and_the_unresolved_identification_code_failure_kind()
    {
        var resource = new QualifiedResourceName("Ed-Fi", "Student");
        var mappingSets = BuildPermutedMappingSets(FixturePath, reverseMappingSetOrder: false)
            .Select(mappingSet =>
                ReplaceQueryCapability(mappingSet, resource, CreateCollectionColumnQueryCapability())
            )
            .ToArray();
        var manifest = MappingSetManifestJsonEmitter.Emit(mappingSets);
        var mappingSetObjects = ParseMappingSetObjects(manifest);

        mappingSetObjects.Should().HaveCount(2);

        foreach (var mappingSetObject in mappingSetObjects)
        {
            var queryCapability = RequireObject(
                FindResource(mappingSetObject, "Ed-Fi", "Student")["query_capability"],
                "query_capability"
            );

            RequireArray(
                    queryCapability["supported_fields_in_query_field_order"],
                    "supported_fields_in_query_field_order"
                )
                .Select(static field => field!["target"]!.ToJsonString())
                .Should()
                .Equal(
                    """{"kind":"collection_column","column_name":"IdentificationCode","table":{"schema":"edfi","name":"StudentIdentificationCode"},"root_locator_column":"Student_DocumentId","descriptor_resource":null}""",
                    """{"kind":"collection_column","column_name":"StudentIdentificationSystemDescriptor_DescriptorId","table":{"schema":"edfi","name":"StudentIdentificationCode"},"root_locator_column":"Student_DocumentId","descriptor_resource":{"project_name":"Ed-Fi","resource_name":"StudentIdentificationSystemDescriptor"}}"""
                );
            RequireArray(
                    queryCapability["unsupported_fields_in_query_field_order"],
                    "unsupported_fields_in_query_field_order"
                )
                .Select(static field => field!["failure_kind"]!.GetValue<string>())
                .Should()
                .Equal("identification_code_collection_unresolved");
        }
    }

    [Test]
    public void It_should_emit_query_capability_omission_diagnostics_for_unsupported_resources()
    {
        var resource = new QualifiedResourceName("Ed-Fi", "StudentAddressCollection");
        var mappingSets = BuildPermutedMappingSets(FixturePath, reverseMappingSetOrder: false)
            .Select(mappingSet =>
                ReplaceQueryCapability(mappingSet, resource, CreateUnsupportedQueryCapability())
            )
            .ToArray();
        var manifest = MappingSetManifestJsonEmitter.Emit(mappingSets);
        var summariesByDialect = ReadManifestQueryCapabilitySummariesByDialect(
            manifest,
            "Ed-Fi",
            "StudentAddressCollection"
        );

        summariesByDialect.Keys.Should().BeEquivalentTo("mssql", "pgsql");

        foreach (var dialect in summariesByDialect.Keys)
        {
            summariesByDialect[dialect]
                .Should()
                .BeEquivalentTo(
                    new QueryCapabilityDiagnosticSummary(
                        new QuerySupportSummary(
                            "omitted",
                            "unsupported_query_fields",
                            "queryFieldMapping contains unsupported relational GET-many fields: "
                                + "addressType: crosses an array scope and cannot compile to a root-table predicate."
                        ),
                        [],
                        [
                            new UnsupportedQueryFieldSummary(
                                "addressType",
                                "array_crossing",
                                [new QueryFieldPathSummary("$.addresses[*].addressType", "string")]
                            ),
                        ]
                    ),
                    options => options.WithStrictOrdering()
                );
        }
    }

    [Test]
    public void It_should_emit_relational_query_capability_omission_for_descriptor_resources_from_compiled_mapping_sets()
    {
        var summariesByDialect = ReadManifestQueryCapabilitySummariesByDialect(
            _manifest,
            "Ed-Fi",
            "AcademicSubjectDescriptor"
        );

        summariesByDialect.Keys.Should().BeEquivalentTo("mssql", "pgsql");

        foreach (var dialect in summariesByDialect.Keys)
        {
            summariesByDialect[dialect]
                .Support.Should()
                .Be(
                    new QuerySupportSummary(
                        "omitted",
                        "descriptor_resource",
                        "storage kind 'SharedDescriptorTable' uses descriptor-specific query capability metadata instead of compiled relational GET-many support."
                    )
                );
            summariesByDialect[dialect].SupportedFields.Should().BeEmpty();
            summariesByDialect[dialect].UnsupportedFields.Should().BeEmpty();
        }
    }

    [Test]
    public void It_should_emit_descriptor_query_capability_diagnostics_for_supported_descriptor_resources()
    {
        var summariesByDialect = ReadManifestDescriptorQueryCapabilitySummariesByDialect(
            _manifest,
            "Ed-Fi",
            "AcademicSubjectDescriptor"
        );

        summariesByDialect.Keys.Should().BeEquivalentTo("mssql", "pgsql");

        foreach (var dialect in summariesByDialect.Keys)
        {
            summariesByDialect[dialect]
                .Should()
                .BeEquivalentTo(
                    new DescriptorQueryCapabilityDiagnosticSummary(
                        new QuerySupportSummary("supported", null, null),
                        [
                            new SupportedDescriptorQueryFieldSummary(
                                "codeValue",
                                new DescriptorQueryFieldTargetSummary("code_value", "CodeValue")
                            ),
                            new SupportedDescriptorQueryFieldSummary(
                                "description",
                                new DescriptorQueryFieldTargetSummary("description", "Description")
                            ),
                            new SupportedDescriptorQueryFieldSummary(
                                "effectiveBeginDate",
                                new DescriptorQueryFieldTargetSummary(
                                    "effective_begin_date",
                                    "EffectiveBeginDate"
                                )
                            ),
                            new SupportedDescriptorQueryFieldSummary(
                                "effectiveEndDate",
                                new DescriptorQueryFieldTargetSummary(
                                    "effective_end_date",
                                    "EffectiveEndDate"
                                )
                            ),
                            new SupportedDescriptorQueryFieldSummary(
                                "id",
                                new DescriptorQueryFieldTargetSummary("document_uuid", null)
                            ),
                            new SupportedDescriptorQueryFieldSummary(
                                "namespace",
                                new DescriptorQueryFieldTargetSummary("namespace", "Namespace")
                            ),
                            new SupportedDescriptorQueryFieldSummary(
                                "shortDescription",
                                new DescriptorQueryFieldTargetSummary("short_description", "ShortDescription")
                            ),
                        ]
                    ),
                    options => options.WithStrictOrdering()
                );
        }
    }

    [Test]
    public void It_should_emit_descriptor_query_capability_omission_diagnostics_for_descriptor_resources()
    {
        var descriptorResource = new QualifiedResourceName("Ed-Fi", "AcademicSubjectDescriptor");
        var mappingSets = BuildPermutedMappingSets(FixturePath, reverseMappingSetOrder: false)
            .Select(mappingSet =>
                ReplaceDescriptorQueryCapability(
                    mappingSet,
                    descriptorResource,
                    new DescriptorQueryCapability(
                        new DescriptorQuerySupport.Omitted(
                            new DescriptorQueryCapabilityOmission(
                                DescriptorQueryCapabilityOmissionKind.ApiSchemaMismatch,
                                "ApiSchema queryFieldMapping disagrees with the shared descriptor query contract: missing fields: 'id'."
                            )
                        ),
                        new Dictionary<string, SupportedDescriptorQueryField>(
                            StringComparer.OrdinalIgnoreCase
                        )
                    )
                )
            )
            .ToArray();
        var manifest = MappingSetManifestJsonEmitter.Emit(mappingSets);
        var summariesByDialect = ReadManifestDescriptorQueryCapabilitySummariesByDialect(
            manifest,
            "Ed-Fi",
            "AcademicSubjectDescriptor"
        );

        summariesByDialect.Keys.Should().BeEquivalentTo("mssql", "pgsql");

        foreach (var dialect in summariesByDialect.Keys)
        {
            summariesByDialect[dialect]
                .Should()
                .Be(
                    new DescriptorQueryCapabilityDiagnosticSummary(
                        new QuerySupportSummary(
                            "omitted",
                            "api_schema_mismatch",
                            "ApiSchema queryFieldMapping disagrees with the shared descriptor query contract: missing fields: 'id'."
                        ),
                        []
                    )
                );
        }
    }

    [Test]
    public void It_should_emit_null_descriptor_query_capability_for_non_descriptor_resources()
    {
        var descriptorQueryCapabilityNullByDialect = ReadDescriptorQueryCapabilityNullByDialect(
            _manifest,
            "Ed-Fi",
            "Student"
        );

        descriptorQueryCapabilityNullByDialect.Keys.Should().BeEquivalentTo("mssql", "pgsql");
        descriptorQueryCapabilityNullByDialect.Values.Should().OnlyContain(static isNull => isNull);
    }

    [Test]
    public void It_should_derive_single_table_manifest_ordering_arrays_from_compiled_sql_text()
    {
        var programResource = new QualifiedResourceName("Ed-Fi", "Program");
        var mappingSets = BuildPermutedMappingSets(FixturePath, reverseMappingSetOrder: false);
        var targetTableName = mappingSets
            .SelectMany(mappingSet =>
                mappingSet.ReadPlansByResource[programResource].TablePlansInDependencyOrder
            )
            .Select(tablePlan => tablePlan.TableModel.Table.Name)
            .Distinct(StringComparer.Ordinal)
            .Single();
        var mutatedMappingSets = MutateReadPlanTableSql(
            mappingSets,
            programResource,
            targetTableName,
            CreateSqlWithDiagnosticOrderingDrift
        );
        var manifest = MappingSetManifestJsonEmitter.Emit(mutatedMappingSets);
        var summariesByDialect = ReadManifestReadPlanDiagnosticSummariesByDialect(
            manifest,
            "Ed-Fi",
            "Program"
        );

        foreach (var mappingSet in mutatedMappingSets)
        {
            var dialect = PlanManifestConventions.ToManifestDialect(mappingSet.Key.Dialect);
            var tablePlan = mappingSet
                .ReadPlansByResource[programResource]
                .TablePlansInDependencyOrder.Single();
            var manifestTableSummary = summariesByDialect[dialect].TablePlans.Single();

            manifestTableSummary
                .SelectListColumnsInOrder.Should()
                .Equal(ReadPlanSqlShape.ExtractSelectedColumnNames(tablePlan.SelectByKeysetSql));
            manifestTableSummary
                .OrderByKeyColumnsInOrder.Should()
                .Equal(ReadPlanSqlShape.ExtractOrderByColumnNames(tablePlan.SelectByKeysetSql));
            manifestTableSummary
                .SelectListColumnsInOrder.Should()
                .NotEqual(tablePlan.TableModel.Columns.Select(column => column.ColumnName.Value).ToArray());
            manifestTableSummary
                .OrderByKeyColumnsInOrder.Should()
                .NotEqual(
                    tablePlan.TableModel.Key.Columns.Select(column => column.ColumnName.Value).ToArray()
                );
        }
    }

    [Test]
    public void It_should_derive_multi_table_manifest_ordering_arrays_from_compiled_sql_text()
    {
        var schoolResource = new QualifiedResourceName("Ed-Fi", "School");
        var mappingSets = BuildPermutedMappingSets(
            CollectionsNestedExtensionFixturePath,
            reverseMappingSetOrder: false
        );
        var targetTableName = mappingSets[0]
            .ReadPlansByResource[schoolResource]
            .TablePlansInDependencyOrder[^1]
            .TableModel
            .Table
            .Name;
        var mutatedMappingSets = MutateReadPlanTableSql(
            mappingSets,
            schoolResource,
            targetTableName,
            CreateSqlWithDiagnosticOrderingDrift
        );
        var manifest = MappingSetManifestJsonEmitter.Emit(mutatedMappingSets);
        var summariesByDialect = ReadManifestReadPlanDiagnosticSummariesByDialect(
            manifest,
            "Ed-Fi",
            "School"
        );

        foreach (var mappingSet in mutatedMappingSets)
        {
            var dialect = PlanManifestConventions.ToManifestDialect(mappingSet.Key.Dialect);
            var tablePlan = mappingSet
                .ReadPlansByResource[schoolResource]
                .TablePlansInDependencyOrder.Single(plan => plan.TableModel.Table.Name == targetTableName);
            var manifestTableSummary = summariesByDialect[dialect]
                .TablePlans.Single(summary => summary.TableName == targetTableName);

            manifestTableSummary
                .SelectListColumnsInOrder.Should()
                .Equal(ReadPlanSqlShape.ExtractSelectedColumnNames(tablePlan.SelectByKeysetSql));
            manifestTableSummary
                .OrderByKeyColumnsInOrder.Should()
                .Equal(ReadPlanSqlShape.ExtractOrderByColumnNames(tablePlan.SelectByKeysetSql));
            manifestTableSummary
                .SelectListColumnsInOrder.Should()
                .NotEqual(tablePlan.TableModel.Columns.Select(column => column.ColumnName.Value).ToArray());
            manifestTableSummary
                .OrderByKeyColumnsInOrder.Should()
                .NotEqual(
                    tablePlan.TableModel.Key.Columns.Select(column => column.ColumnName.Value).ToArray()
                );
        }
    }

    [Test]
    public void It_should_emit_write_plan_table_inventory_in_dependency_order_with_required_metadata()
    {
        var resource = new QualifiedResourceName("Ed-Fi", "StudentAddressCollection");
        var mappingSets = BuildPermutedMappingSets(reverseMappingSetOrder: false);
        var summariesByDialect = ReadWriteTablePlanSummariesByDialect(
            _manifest,
            "Ed-Fi",
            "StudentAddressCollection"
        );
        var expectedSummariesByDialect = ReadCompiledWriteTablePlanSummariesByDialect(mappingSets, resource);

        summariesByDialect.Keys.Should().BeEquivalentTo("mssql", "pgsql");

        foreach (var dialect in summariesByDialect.Keys)
        {
            var tableSummaries = summariesByDialect[dialect];
            tableSummaries
                .Should()
                .BeEquivalentTo(expectedSummariesByDialect[dialect], options => options.WithStrictOrdering());

            tableSummaries
                .Select(summary => summary.InsertSqlSha256)
                .Should()
                .OnlyContain(static value => !string.IsNullOrWhiteSpace(value));
            tableSummaries
                .Select(summary => summary.ColumnBindingCount)
                .Should()
                .OnlyContain(static count => count > 0);
            tableSummaries
                .Select(summary => summary.BulkInsertBatching.MaxRowsPerBatch)
                .Should()
                .OnlyContain(static maxRows => maxRows > 0);
            tableSummaries
                .Select(summary => summary.BulkInsertBatching.ParametersPerRow)
                .Should()
                .OnlyContain(static width => width > 0);
            tableSummaries
                .Select(summary => summary.BulkInsertBatching.MaxParametersPerCommand)
                .Should()
                .OnlyContain(static maxParams => maxParams > 0);

            tableSummaries[0].DeleteByParentSqlSha256.Should().BeNull();
            tableSummaries[0].CollectionMergePlan.Should().BeNull();
            tableSummaries
                .Where(summary => summary.CollectionMergePlan is not null)
                .Select(summary => summary.DeleteByParentSqlSha256)
                .Should()
                .OnlyContain(static hash => string.IsNullOrWhiteSpace(hash));
            tableSummaries
                .Count(summary => summary.CollectionMergePlan is not null)
                .Should()
                .BeGreaterThan(0);
        }
    }

    [Test]
    public void It_should_preserve_key_unification_member_order_in_manifest()
    {
        var expectedMemberPathsByDialect = ReadCompiledKeyUnificationMemberPathsByDialect(
            BuildPermutedMappingSets(reverseMappingSetOrder: false),
            new QualifiedResourceName("Ed-Fi", "Program")
        );
        var actualMemberPathsByDialect = ReadManifestKeyUnificationMemberPathsByDialect(
            _manifest,
            "Ed-Fi",
            "Program"
        );

        actualMemberPathsByDialect.Keys.Should().BeEquivalentTo("mssql", "pgsql");

        foreach (var dialect in actualMemberPathsByDialect.Keys)
        {
            actualMemberPathsByDialect[dialect].Should().Equal(expectedMemberPathsByDialect[dialect]);
        }
    }

    [Test]
    public void It_should_emit_reference_derived_write_metadata_in_manifest_output()
    {
        var resource = new QualifiedResourceName("Ed-Fi", "Program");
        var referenceDerivedWritePlan = ReferenceDerivedWritePlanFixture.CreateWritePlan(resource);
        var mappingSets = BuildPermutedMappingSets(reverseMappingSetOrder: false)
            .Select(mappingSet => ReplaceWritePlan(mappingSet, resource, referenceDerivedWritePlan))
            .ToArray();
        var manifest = MappingSetManifestJsonEmitter.Emit(mappingSets);
        var document = JsonNode.Parse(manifest)!.AsObject();
        var mappingSetNodes = RequireArray(document["mapping_sets"], "mapping_sets");

        foreach (var mappingSetNode in mappingSetNodes)
        {
            var mappingSetObject = RequireObject(mappingSetNode, "mapping_sets entry");
            var resourceNode = FindResource(mappingSetObject, resource.ProjectName, resource.ResourceName);
            var writePlan = RequireObject(resourceNode["write_plan"], "write_plan");
            var tablePlan = RequireArray(
                    writePlan["table_plans_in_dependency_order"],
                    "table_plans_in_dependency_order"
                )
                .Single()!
                .AsObject();
            var columnBindings = RequireArray(
                tablePlan["column_bindings_in_order"],
                "column_bindings_in_order"
            );
            var referenceDerivedBinding = RequireObject(
                RequireObject(columnBindings[2], "column_bindings_in_order entry")["write_value_source"],
                "write_value_source"
            );

            RequireString(referenceDerivedBinding, "kind").Should().Be("reference_derived");

            var referenceSource = RequireObject(
                referenceDerivedBinding["reference_source"],
                "reference_source"
            );

            ManifestJsonNodeValueReader
                .RequireIntValue(referenceSource["binding_index"], "binding_index")
                .Should()
                .Be(0);
            RequireString(referenceSource, "reference_object_path").Should().Be("$.schoolReference");
            RequireString(referenceSource, "identity_json_path").Should().Be("$.schoolYear");
            RequireString(referenceSource, "reference_json_path").Should().Be("$.schoolReference.schoolYear");

            var keyUnificationPlan = RequireObject(
                RequireArray(tablePlan["key_unification_plans"], "key_unification_plans").Single(),
                "key_unification_plans entry"
            );
            var referenceDerivedMember = RequireObject(
                RequireArray(keyUnificationPlan["members_in_order"], "members_in_order").Single(),
                "members_in_order entry"
            );

            RequireString(referenceDerivedMember, "kind").Should().Be("reference_derived");
            RequireString(referenceDerivedMember, "member_path_column_name")
                .Should()
                .Be("School_RefSchoolIdAlias");

            var memberReferenceSource = RequireObject(
                referenceDerivedMember["reference_source"],
                "reference_source"
            );

            ManifestJsonNodeValueReader
                .RequireIntValue(memberReferenceSource["binding_index"], "binding_index")
                .Should()
                .Be(0);
            RequireString(memberReferenceSource, "reference_object_path").Should().Be("$.schoolReference");
            RequireString(memberReferenceSource, "identity_json_path").Should().Be("$.schoolId");
            RequireString(memberReferenceSource, "reference_json_path")
                .Should()
                .Be("$.schoolReference.schoolId");
        }
    }

    private static IReadOnlyList<MappingSet> BuildPermutedMappingSets(bool reverseMappingSetOrder)
    {
        return BuildPermutedMappingSets(FixturePath, reverseMappingSetOrder);
    }

    private static IReadOnlyList<MappingSet> BuildPermutedMappingSets(
        string fixturePath,
        bool reverseMappingSetOrder
    )
    {
        var compiler = new MappingSetCompiler();
        var pgsql = compiler.Compile(RuntimePlanFixtureModelSetBuilder.Build(fixturePath, SqlDialect.Pgsql));
        var mssql = compiler.Compile(RuntimePlanFixtureModelSetBuilder.Build(fixturePath, SqlDialect.Mssql));

        var mappingSets = new[] { PermutePlanDictionaries(pgsql), PermutePlanDictionaries(mssql) };

        if (reverseMappingSetOrder)
        {
            Array.Reverse(mappingSets);
        }

        return mappingSets;
    }

    private static MappingSet PermutePlanDictionaries(MappingSet mappingSet)
    {
        var permutedWritePlans = mappingSet
            .WritePlansByResource.OrderByDescending(
                entry => ResourceSortKey(entry.Key),
                StringComparer.Ordinal
            )
            .ToDictionary(entry => entry.Key, entry => entry.Value);
        var permutedReadPlans = mappingSet
            .ReadPlansByResource.OrderByDescending(
                entry => ResourceSortKey(entry.Key),
                StringComparer.Ordinal
            )
            .ToDictionary(entry => entry.Key, entry => entry.Value);

        return mappingSet with
        {
            WritePlansByResource = permutedWritePlans,
            ReadPlansByResource = permutedReadPlans,
        };
    }

    private static MappingSet ReplaceWritePlan(
        MappingSet mappingSet,
        QualifiedResourceName resource,
        ResourceWritePlan writePlan
    )
    {
        var writePlansByResource = mappingSet.WritePlansByResource.ToDictionary(
            entry => entry.Key,
            entry => entry.Value
        );
        writePlansByResource[resource] = writePlan;

        return mappingSet with
        {
            WritePlansByResource = writePlansByResource,
        };
    }

    private static MappingSet ReplaceQueryCapability(
        MappingSet mappingSet,
        QualifiedResourceName resource,
        RelationalQueryCapability queryCapability
    )
    {
        var queryCapabilitiesByResource = mappingSet.QueryCapabilitiesByResource.ToDictionary(
            entry => entry.Key,
            entry => entry.Value
        );
        queryCapabilitiesByResource[resource] = queryCapability;

        return mappingSet with
        {
            QueryCapabilitiesByResource = queryCapabilitiesByResource,
        };
    }

    private static MappingSet ReplaceDescriptorQueryCapability(
        MappingSet mappingSet,
        QualifiedResourceName resource,
        DescriptorQueryCapability queryCapability
    )
    {
        var descriptorQueryCapabilitiesByResource =
            mappingSet.DescriptorQueryCapabilitiesByResource.ToDictionary(
                entry => entry.Key,
                entry => entry.Value
            );
        descriptorQueryCapabilitiesByResource[resource] = queryCapability;

        return mappingSet with
        {
            DescriptorQueryCapabilitiesByResource = descriptorQueryCapabilitiesByResource,
        };
    }

    private static string ResourceSortKey(QualifiedResourceName resource)
    {
        return $"{resource.ProjectName}.{resource.ResourceName}";
    }

    private static RelationalQueryCapability CreateSupportedQueryCapability(
        QualifiedResourceName descriptorResource
    )
    {
        SupportedRelationalQueryField[] supportedFields =
        [
            new(
                "schoolId",
                new RelationalQueryFieldPath(
                    JsonPathExpressionCompiler.Compile("$.schoolReference.schoolId"),
                    "integer"
                ),
                new RelationalQueryFieldTarget.RootColumn(new DbColumnName("School_SchoolId"))
            ),
            new(
                "id",
                new RelationalQueryFieldPath(JsonPathExpressionCompiler.Compile("$.id"), "string"),
                new RelationalQueryFieldTarget.DocumentUuid()
            ),
            new(
                "academicSubjectDescriptor",
                new RelationalQueryFieldPath(
                    JsonPathExpressionCompiler.Compile("$.academicSubjectDescriptor"),
                    "string"
                ),
                new RelationalQueryFieldTarget.DescriptorIdColumn(
                    new DbColumnName("AcademicSubjectDescriptorId"),
                    descriptorResource
                )
            ),
        ];

        return new RelationalQueryCapability(
            new RelationalQuerySupport.Supported(),
            supportedFields.ToDictionary(
                static field => field.QueryFieldName,
                static field => field,
                StringComparer.Ordinal
            ),
            new Dictionary<string, UnsupportedRelationalQueryField>(StringComparer.Ordinal)
        );
    }

    private static RelationalQueryCapability CreateUnsupportedQueryCapability()
    {
        UnsupportedRelationalQueryField[] unsupportedFields =
        [
            new(
                "addressType",
                [
                    new RelationalQueryFieldPath(
                        JsonPathExpressionCompiler.Compile("$.addresses[*].addressType"),
                        "string"
                    ),
                ],
                RelationalQueryFieldFailureKind.ArrayCrossing
            ),
        ];

        return new RelationalQueryCapability(
            new RelationalQuerySupport.Omitted(
                new RelationalQueryCapabilityOmission(
                    RelationalQueryCapabilityOmissionKind.UnsupportedQueryFields,
                    "queryFieldMapping contains unsupported relational GET-many fields: "
                        + "addressType: crosses an array scope and cannot compile to a root-table predicate."
                )
            ),
            new Dictionary<string, SupportedRelationalQueryField>(StringComparer.Ordinal),
            unsupportedFields.ToDictionary(
                static field => field.QueryFieldName,
                static field => field,
                StringComparer.Ordinal
            )
        );
    }

    private static RelationalQueryCapability CreateCollectionColumnQueryCapability()
    {
        var collectionTable = new DbTableName(new DbSchemaName("edfi"), "StudentIdentificationCode");
        var rootLocatorColumn = new DbColumnName("Student_DocumentId");

        SupportedRelationalQueryField[] supportedFields =
        [
            new(
                "studentIdentificationSystemDescriptor",
                new RelationalQueryFieldPath(
                    JsonPathExpressionCompiler.Compile(
                        "$.studentIdentificationCodes[*].studentIdentificationSystemDescriptor"
                    ),
                    "string"
                ),
                new RelationalQueryFieldTarget.CollectionColumn(
                    collectionTable,
                    rootLocatorColumn,
                    new DbColumnName("StudentIdentificationSystemDescriptor_DescriptorId"),
                    new QualifiedResourceName("Ed-Fi", "StudentIdentificationSystemDescriptor")
                )
            ),
            new(
                "identificationCode",
                new RelationalQueryFieldPath(
                    JsonPathExpressionCompiler.Compile("$.studentIdentificationCodes[*].identificationCode"),
                    "string"
                ),
                new RelationalQueryFieldTarget.CollectionColumn(
                    collectionTable,
                    rootLocatorColumn,
                    new DbColumnName("IdentificationCode"),
                    DescriptorResource: null
                )
            ),
        ];
        UnsupportedRelationalQueryField[] unsupportedFields =
        [
            new(
                "assigningOrganizationIdentificationCode",
                [
                    new RelationalQueryFieldPath(
                        JsonPathExpressionCompiler.Compile(
                            "$.studentIdentificationCodes[*].assigningOrganizationIdentificationCode"
                        ),
                        "string"
                    ),
                ],
                RelationalQueryFieldFailureKind.IdentificationCodeCollectionUnresolved
            ),
        ];

        return new RelationalQueryCapability(
            new RelationalQuerySupport.Omitted(
                new RelationalQueryCapabilityOmission(
                    RelationalQueryCapabilityOmissionKind.UnsupportedQueryFields,
                    "unsupported identification-code query field"
                )
            ),
            supportedFields.ToDictionary(
                static field => field.QueryFieldName,
                static field => field,
                StringComparer.Ordinal
            ),
            unsupportedFields.ToDictionary(
                static field => field.QueryFieldName,
                static field => field,
                StringComparer.Ordinal
            )
        );
    }

    private static IReadOnlyDictionary<
        string,
        IReadOnlyList<WriteTablePlanSummary>
    > ReadCompiledWriteTablePlanSummariesByDialect(
        IReadOnlyList<MappingSet> mappingSets,
        QualifiedResourceName resource
    )
    {
        Dictionary<string, IReadOnlyList<WriteTablePlanSummary>> summariesByDialect = [];

        foreach (var mappingSet in mappingSets)
        {
            var dialect = PlanManifestConventions.ToManifestDialect(mappingSet.Key.Dialect);

            if (!mappingSet.WritePlansByResource.TryGetValue(resource, out var writePlan))
            {
                throw new InvalidOperationException(
                    $"Compiled write plan for resource '{resource.ProjectName}.{resource.ResourceName}' is required."
                );
            }

            summariesByDialect[dialect] = writePlan
                .TablePlansInDependencyOrder.Select(ReadCompiledWriteTablePlanSummary)
                .ToArray();
        }

        return summariesByDialect;
    }

    private static IReadOnlyDictionary<
        string,
        ReadPlanDiagnosticSummary
    > ReadCompiledReadPlanDiagnosticSummariesByDialect(
        IReadOnlyList<MappingSet> mappingSets,
        QualifiedResourceName resource
    )
    {
        Dictionary<string, ReadPlanDiagnosticSummary> summariesByDialect = [];

        foreach (var mappingSet in mappingSets)
        {
            var dialect = PlanManifestConventions.ToManifestDialect(mappingSet.Key.Dialect);

            if (!mappingSet.ReadPlansByResource.TryGetValue(resource, out var readPlan))
            {
                throw new InvalidOperationException(
                    $"Compiled read plan for resource '{resource.ProjectName}.{resource.ResourceName}' is required."
                );
            }

            summariesByDialect[dialect] = ReadCompiledReadPlanDiagnosticSummary(readPlan);
        }

        return summariesByDialect;
    }

    private static IReadOnlyDictionary<
        string,
        ProjectionDiagnosticSummary
    > ReadCompiledProjectionDiagnosticSummariesByDialect(
        IReadOnlyList<MappingSet> mappingSets,
        QualifiedResourceName resource
    )
    {
        Dictionary<string, ProjectionDiagnosticSummary> summariesByDialect = [];

        foreach (var mappingSet in mappingSets)
        {
            var dialect = PlanManifestConventions.ToManifestDialect(mappingSet.Key.Dialect);

            if (!mappingSet.ReadPlansByResource.TryGetValue(resource, out var readPlan))
            {
                throw new InvalidOperationException(
                    $"Compiled read plan for resource '{resource.ProjectName}.{resource.ResourceName}' is required."
                );
            }

            summariesByDialect[dialect] = new ProjectionDiagnosticSummary(
                ReferenceIdentityProjectionPlans: readPlan
                    .ReferenceIdentityProjectionPlansInDependencyOrder.Select(
                        ReadCompiledReferenceIdentityProjectionTablePlanSummary
                    )
                    .ToArray(),
                DescriptorProjectionPlans: readPlan
                    .DescriptorProjectionPlansInOrder.Select(ReadCompiledDescriptorProjectionPlanSummary)
                    .ToArray()
            );
        }

        return summariesByDialect;
    }

    private static IReadOnlyDictionary<
        string,
        IReadOnlyList<string>
    > ReadCompiledKeyUnificationMemberPathsByDialect(
        IReadOnlyList<MappingSet> mappingSets,
        QualifiedResourceName resource
    )
    {
        Dictionary<string, IReadOnlyList<string>> memberPathsByDialect = [];

        foreach (var mappingSet in mappingSets)
        {
            var dialect = PlanManifestConventions.ToManifestDialect(mappingSet.Key.Dialect);

            if (!mappingSet.WritePlansByResource.TryGetValue(resource, out var writePlan))
            {
                throw new InvalidOperationException(
                    $"Compiled write plan for resource '{resource.ProjectName}.{resource.ResourceName}' is required."
                );
            }

            memberPathsByDialect[dialect] = writePlan
                .TablePlansInDependencyOrder.SelectMany(tablePlan => tablePlan.KeyUnificationPlans)
                .SelectMany(keyUnificationPlan => keyUnificationPlan.MembersInOrder)
                .Select(member => member.MemberPathColumn.Value)
                .ToArray();
        }

        return memberPathsByDialect;
    }

    private static IReadOnlyList<string> ReadMappingSetDialects(string manifest)
    {
        return ParseMappingSetObjects(manifest)
            .Select(mappingSetObject => mappingSetObject["mapping_set_key"]?["dialect"]?.GetValue<string>())
            .Select(value =>
                value is null
                    ? throw new InvalidOperationException("Manifest mapping set key dialect is required.")
                    : value
            )
            .ToArray();
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<string>> ReadResourceNamesByDialect(
        string manifest
    )
    {
        Dictionary<string, IReadOnlyList<string>> resourceNamesByDialect = [];

        foreach (var mappingSetObject in ParseMappingSetObjects(manifest))
        {
            var dialect = mappingSetObject["mapping_set_key"]?["dialect"]?.GetValue<string>();

            if (dialect is null)
            {
                throw new InvalidOperationException("Manifest mapping set key dialect is required.");
            }

            var resourcesNode = mappingSetObject["resources"];

            if (resourcesNode is not JsonArray resources)
            {
                throw new InvalidOperationException("Manifest mapping set resources array is required.");
            }

            resourceNamesByDialect[dialect] = resources
                .Select(ReadResourceName)
                .OrderBy(static name => name, StringComparer.Ordinal)
                .ToArray();
        }

        return resourceNamesByDialect;
    }

    private static IReadOnlyDictionary<
        string,
        IReadOnlyDictionary<string, PlanPresence>
    > ReadPlanPresenceByDialect(string manifest)
    {
        Dictionary<string, IReadOnlyDictionary<string, PlanPresence>> planPresenceByDialect = [];

        foreach (var mappingSetObject in ParseMappingSetObjects(manifest))
        {
            var dialect = mappingSetObject["mapping_set_key"]?["dialect"]?.GetValue<string>();

            if (dialect is null)
            {
                throw new InvalidOperationException("Manifest mapping set key dialect is required.");
            }

            if (mappingSetObject["resources"] is not JsonArray resources)
            {
                throw new InvalidOperationException("Manifest mapping set resources array is required.");
            }

            Dictionary<string, PlanPresence> resourcePlanPresence = [];

            foreach (var resource in resources)
            {
                if (resource is not JsonObject resourceObject)
                {
                    throw new InvalidOperationException(
                        "Manifest mapping set resources entries must be JSON objects."
                    );
                }

                if (!resourceObject.ContainsKey("write_plan") || !resourceObject.ContainsKey("read_plan"))
                {
                    throw new InvalidOperationException(
                        "Manifest resource entries must contain write_plan and read_plan properties."
                    );
                }

                var resourceIdentity = ReadResourceName(resourceObject);
                resourcePlanPresence[resourceIdentity] = new PlanPresence(
                    WritePlanIsNull: resourceObject["write_plan"] is null,
                    ReadPlanIsNull: resourceObject["read_plan"] is null
                );
            }

            planPresenceByDialect[dialect] = resourcePlanPresence;
        }

        return planPresenceByDialect;
    }

    private static IReadOnlyDictionary<
        string,
        IReadOnlyList<WriteTablePlanSummary>
    > ReadWriteTablePlanSummariesByDialect(string manifest, string projectName, string resourceName)
    {
        Dictionary<string, IReadOnlyList<WriteTablePlanSummary>> summariesByDialect = [];

        foreach (var mappingSetObject in ParseMappingSetObjects(manifest))
        {
            var dialect = mappingSetObject["mapping_set_key"]?["dialect"]?.GetValue<string>();

            if (dialect is null)
            {
                throw new InvalidOperationException("Manifest mapping set key dialect is required.");
            }

            var resource = FindResource(mappingSetObject, projectName, resourceName);
            var writePlan = RequireObject(resource["write_plan"], "write_plan");
            var tablePlans = RequireArray(
                writePlan["table_plans_in_dependency_order"],
                "table_plans_in_dependency_order"
            );

            summariesByDialect[dialect] = tablePlans
                .Select(tablePlanNode =>
                    RequireObject(tablePlanNode, "table_plans_in_dependency_order entry")
                )
                .Select(ReadWriteTablePlanSummary)
                .ToArray();
        }

        return summariesByDialect;
    }

    private static IReadOnlyDictionary<
        string,
        ReadPlanDiagnosticSummary
    > ReadManifestReadPlanDiagnosticSummariesByDialect(
        string manifest,
        string projectName,
        string resourceName
    )
    {
        Dictionary<string, ReadPlanDiagnosticSummary> summariesByDialect = [];

        foreach (var mappingSetObject in ParseMappingSetObjects(manifest))
        {
            var dialect = mappingSetObject["mapping_set_key"]?["dialect"]?.GetValue<string>();

            if (dialect is null)
            {
                throw new InvalidOperationException("Manifest mapping set key dialect is required.");
            }

            var resource = FindResource(mappingSetObject, projectName, resourceName);
            var readPlan = RequireObject(resource["read_plan"], "read_plan");
            var keysetTable = ReadKeysetTableSummary(RequireObject(readPlan["keyset_table"], "keyset_table"));
            var tablePlans = RequireArray(
                readPlan["table_plans_in_dependency_order"],
                "table_plans_in_dependency_order"
            );
            var referenceIdentityProjectionPlans = RequireArray(
                readPlan["reference_identity_projection_plans_in_dependency_order"],
                "reference_identity_projection_plans_in_dependency_order"
            );
            var descriptorProjectionPlans = RequireArray(
                readPlan["descriptor_projection_plans_in_order"],
                "descriptor_projection_plans_in_order"
            );

            summariesByDialect[dialect] = new ReadPlanDiagnosticSummary(
                KeysetTable: keysetTable,
                TablePlans: tablePlans
                    .Select(tablePlanNode =>
                        RequireObject(tablePlanNode, "table_plans_in_dependency_order entry")
                    )
                    .Select(ReadManifestReadTablePlanDiagnosticSummary)
                    .ToArray(),
                ReferenceIdentityProjectionPlanCount: referenceIdentityProjectionPlans.Count,
                DescriptorProjectionPlanCount: descriptorProjectionPlans.Count
            );
        }

        return summariesByDialect;
    }

    private static IReadOnlyDictionary<
        string,
        ProjectionDiagnosticSummary
    > ReadManifestProjectionDiagnosticSummariesByDialect(
        string manifest,
        string projectName,
        string resourceName
    )
    {
        Dictionary<string, ProjectionDiagnosticSummary> summariesByDialect = [];

        foreach (var mappingSetObject in ParseMappingSetObjects(manifest))
        {
            var dialect = mappingSetObject["mapping_set_key"]?["dialect"]?.GetValue<string>();

            if (dialect is null)
            {
                throw new InvalidOperationException("Manifest mapping set key dialect is required.");
            }

            var resource = FindResource(mappingSetObject, projectName, resourceName);
            var readPlan = RequireObject(resource["read_plan"], "read_plan");
            var referenceIdentityProjectionPlans = RequireArray(
                readPlan["reference_identity_projection_plans_in_dependency_order"],
                "reference_identity_projection_plans_in_dependency_order"
            );
            var descriptorProjectionPlans = RequireArray(
                readPlan["descriptor_projection_plans_in_order"],
                "descriptor_projection_plans_in_order"
            );

            summariesByDialect[dialect] = new ProjectionDiagnosticSummary(
                ReferenceIdentityProjectionPlans: referenceIdentityProjectionPlans
                    .Select(planNode =>
                        ReadManifestReferenceIdentityProjectionTablePlanSummary(
                            RequireObject(
                                planNode,
                                "reference_identity_projection_plans_in_dependency_order entry"
                            )
                        )
                    )
                    .ToArray(),
                DescriptorProjectionPlans: descriptorProjectionPlans
                    .Select(planNode =>
                        ReadManifestDescriptorProjectionPlanSummary(
                            RequireObject(planNode, "descriptor_projection_plans_in_order entry")
                        )
                    )
                    .ToArray()
            );
        }

        return summariesByDialect;
    }

    private static IReadOnlyDictionary<
        string,
        QueryCapabilityDiagnosticSummary
    > ReadManifestQueryCapabilitySummariesByDialect(string manifest, string projectName, string resourceName)
    {
        Dictionary<string, QueryCapabilityDiagnosticSummary> summariesByDialect = [];

        foreach (var mappingSetObject in ParseMappingSetObjects(manifest))
        {
            var dialect = mappingSetObject["mapping_set_key"]?["dialect"]?.GetValue<string>();

            if (dialect is null)
            {
                throw new InvalidOperationException("Manifest mapping set key dialect is required.");
            }

            var resource = FindResource(mappingSetObject, projectName, resourceName);
            var queryCapability = RequireObject(resource["query_capability"], "query_capability");
            var support = ReadQuerySupportSummary(RequireObject(queryCapability["support"], "support"));
            var supportedFields = RequireArray(
                queryCapability["supported_fields_in_query_field_order"],
                "supported_fields_in_query_field_order"
            );
            var unsupportedFields = RequireArray(
                queryCapability["unsupported_fields_in_query_field_order"],
                "unsupported_fields_in_query_field_order"
            );

            summariesByDialect[dialect] = new QueryCapabilityDiagnosticSummary(
                support,
                supportedFields
                    .Select(fieldNode =>
                        ReadSupportedQueryFieldSummary(
                            RequireObject(fieldNode, "supported_fields_in_query_field_order entry")
                        )
                    )
                    .ToArray(),
                unsupportedFields
                    .Select(fieldNode =>
                        ReadUnsupportedQueryFieldSummary(
                            RequireObject(fieldNode, "unsupported_fields_in_query_field_order entry")
                        )
                    )
                    .ToArray()
            );
        }

        return summariesByDialect;
    }

    private static IReadOnlyDictionary<
        string,
        DescriptorQueryCapabilityDiagnosticSummary
    > ReadManifestDescriptorQueryCapabilitySummariesByDialect(
        string manifest,
        string projectName,
        string resourceName
    )
    {
        Dictionary<string, DescriptorQueryCapabilityDiagnosticSummary> summariesByDialect = [];

        foreach (var mappingSetObject in ParseMappingSetObjects(manifest))
        {
            var dialect = mappingSetObject["mapping_set_key"]?["dialect"]?.GetValue<string>();

            if (dialect is null)
            {
                throw new InvalidOperationException("Manifest mapping set key dialect is required.");
            }

            var resource = FindResource(mappingSetObject, projectName, resourceName);
            var descriptorQueryCapability = RequireObject(
                resource["descriptor_query_capability"],
                "descriptor_query_capability"
            );
            var support = ReadQuerySupportSummary(
                RequireObject(descriptorQueryCapability["support"], "support")
            );
            var supportedFields = RequireArray(
                descriptorQueryCapability["supported_fields_in_query_field_order"],
                "supported_fields_in_query_field_order"
            );

            summariesByDialect[dialect] = new DescriptorQueryCapabilityDiagnosticSummary(
                support,
                supportedFields
                    .Select(fieldNode =>
                        ReadSupportedDescriptorQueryFieldSummary(
                            RequireObject(fieldNode, "supported_fields_in_query_field_order entry")
                        )
                    )
                    .ToArray()
            );
        }

        return summariesByDialect;
    }

    private static IReadOnlyDictionary<string, bool> ReadDescriptorQueryCapabilityNullByDialect(
        string manifest,
        string projectName,
        string resourceName
    )
    {
        Dictionary<string, bool> descriptorQueryCapabilityNullByDialect = [];

        foreach (var mappingSetObject in ParseMappingSetObjects(manifest))
        {
            var dialect = mappingSetObject["mapping_set_key"]?["dialect"]?.GetValue<string>();

            if (dialect is null)
            {
                throw new InvalidOperationException("Manifest mapping set key dialect is required.");
            }

            var resource = FindResource(mappingSetObject, projectName, resourceName);

            if (!resource.ContainsKey("descriptor_query_capability"))
            {
                throw new InvalidOperationException(
                    "Manifest resource entries must contain descriptor_query_capability property."
                );
            }

            descriptorQueryCapabilityNullByDialect[dialect] = resource["descriptor_query_capability"] is null;
        }

        return descriptorQueryCapabilityNullByDialect;
    }

    private static IReadOnlyDictionary<
        string,
        IReadOnlyList<string>
    > ReadManifestKeyUnificationMemberPathsByDialect(string manifest, string projectName, string resourceName)
    {
        Dictionary<string, IReadOnlyList<string>> memberPathsByDialect = [];

        foreach (var mappingSetObject in ParseMappingSetObjects(manifest))
        {
            var dialect = mappingSetObject["mapping_set_key"]?["dialect"]?.GetValue<string>();

            if (dialect is null)
            {
                throw new InvalidOperationException("Manifest mapping set key dialect is required.");
            }

            var resource = FindResource(mappingSetObject, projectName, resourceName);
            var writePlan = RequireObject(resource["write_plan"], "write_plan");
            var tablePlans = RequireArray(
                writePlan["table_plans_in_dependency_order"],
                "table_plans_in_dependency_order"
            );

            memberPathsByDialect[dialect] = tablePlans
                .SelectMany(tablePlanNode =>
                    RequireArray(
                        RequireObject(tablePlanNode, "table_plans_in_dependency_order entry")[
                            "key_unification_plans"
                        ],
                        "key_unification_plans"
                    )
                )
                .SelectMany(keyPlanNode =>
                    RequireArray(
                        RequireObject(keyPlanNode, "key_unification_plans entry")["members_in_order"],
                        "members_in_order"
                    )
                )
                .Select(memberNode =>
                    RequireString(
                        RequireObject(memberNode, "members_in_order entry"),
                        "member_path_column_name"
                    )
                )
                .ToArray();
        }

        return memberPathsByDialect;
    }

    private static WriteTablePlanSummary ReadWriteTablePlanSummary(JsonObject tablePlan)
    {
        var table = RequireObject(tablePlan["table"], "table");
        var batching = RequireObject(tablePlan["bulk_insert_batching"], "bulk_insert_batching");
        var columnBindings = RequireArray(tablePlan["column_bindings_in_order"], "column_bindings_in_order");
        var keyUnificationPlans = RequireArray(tablePlan["key_unification_plans"], "key_unification_plans");
        var collectionKeyPreallocationPlan = tablePlan["collection_key_preallocation_plan"];
        var collectionMergePlan = ReadCollectionMergePlanSummary(tablePlan);

        if (collectionKeyPreallocationPlan is not null)
        {
            if (collectionKeyPreallocationPlan is JsonObject collectionKeyPreallocationObject)
            {
                _ = RequireString(collectionKeyPreallocationObject, "column_name");
                _ = RequireInt(collectionKeyPreallocationObject, "binding_index");
            }
            else
            {
                collectionKeyPreallocationPlan
                    .Should()
                    .BeOfType<JsonValue>("collection_key_preallocation_plan should be an object or null");
                collectionKeyPreallocationPlan.GetValueKind().Should().Be(JsonValueKind.Null);
            }
        }

        // Validate key-unification member metadata shape while building summary.
        foreach (var keyUnificationPlanNode in keyUnificationPlans)
        {
            var keyUnificationPlan = RequireObject(keyUnificationPlanNode, "key_unification_plans entry");
            _ = RequireString(keyUnificationPlan, "canonical_column_name");
            _ = RequireInt(keyUnificationPlan, "canonical_binding_index");

            var membersInOrder = RequireArray(keyUnificationPlan["members_in_order"], "members_in_order");

            foreach (var memberNode in membersInOrder)
            {
                var member = RequireObject(memberNode, "members_in_order entry");
                _ = RequireString(member, "kind");
                _ = RequireString(member, "member_path_column_name");
                _ = RequireString(member, "relative_path");
                _ = ReadOptionalString(member, "presence_column_name");
                _ = ReadOptionalInt(member, "presence_binding_index");
                _ = RequireBool(member, "presence_is_synthetic");
            }
        }

        return new WriteTablePlanSummary(
            Schema: RequireString(table, "schema"),
            TableName: RequireString(table, "name"),
            InsertSqlSha256: RequireString(tablePlan, "insert_sql_sha256"),
            UpdateSqlSha256: ReadOptionalString(tablePlan, "update_sql_sha256"),
            DeleteByParentSqlSha256: ReadOptionalString(tablePlan, "delete_by_parent_sql_sha256"),
            CollectionMergePlan: collectionMergePlan,
            BulkInsertBatching: new BulkInsertBatchingSummary(
                MaxRowsPerBatch: RequireInt(batching, "max_rows_per_batch"),
                ParametersPerRow: RequireInt(batching, "parameters_per_row"),
                MaxParametersPerCommand: RequireInt(batching, "max_parameters_per_command")
            ),
            ColumnBindingCount: columnBindings.Count
        );
    }

    private static CollectionMergePlanSummary? ReadCollectionMergePlanSummary(JsonObject tablePlan)
    {
        if (!tablePlan.ContainsKey("collection_merge_plan"))
        {
            throw new InvalidOperationException(
                "Manifest property 'collection_merge_plan' is required on write table plans."
            );
        }

        var collectionMergePlanNode = tablePlan["collection_merge_plan"];

        if (collectionMergePlanNode is null)
        {
            return null;
        }

        var collectionMergePlan = RequireObject(collectionMergePlanNode, "collection_merge_plan");
        var semanticIdentityBindings = RequireArray(
            collectionMergePlan["semantic_identity_bindings_in_order"],
            "semantic_identity_bindings_in_order"
        );
        var compareBindingIndexes = RequireArray(
            collectionMergePlan["compare_binding_indexes_in_order"],
            "compare_binding_indexes_in_order"
        );

        return new CollectionMergePlanSummary(
            SemanticIdentityBindingsInOrder: semanticIdentityBindings
                .Select(bindingNode =>
                {
                    var binding = RequireObject(bindingNode, "semantic_identity_bindings_in_order entry");

                    return new CollectionMergeSemanticIdentityBindingSummary(
                        RelativePath: RequireString(binding, "relative_path"),
                        BindingIndex: RequireInt(binding, "binding_index")
                    );
                })
                .ToArray(),
            StableRowIdentityBindingIndex: RequireInt(
                collectionMergePlan,
                "stable_row_identity_binding_index"
            ),
            UpdateByStableRowIdentitySqlSha256: RequireString(
                collectionMergePlan,
                "update_by_stable_row_identity_sql_sha256"
            ),
            DeleteByStableRowIdentitySqlSha256: RequireString(
                collectionMergePlan,
                "delete_by_stable_row_identity_sql_sha256"
            ),
            OrdinalBindingIndex: RequireInt(collectionMergePlan, "ordinal_binding_index"),
            CompareBindingIndexesInOrder: compareBindingIndexes
                .Select(bindingIndexNode =>
                    ManifestJsonNodeValueReader.RequireIntValue(
                        bindingIndexNode,
                        "compare_binding_indexes_in_order entry"
                    )
                )
                .ToArray()
        );
    }

    private static WriteTablePlanSummary ReadCompiledWriteTablePlanSummary(TableWritePlan tablePlan)
    {
        return new WriteTablePlanSummary(
            Schema: tablePlan.TableModel.Table.Schema.Value,
            TableName: tablePlan.TableModel.Table.Name,
            InsertSqlSha256: PlanManifestConventions.ComputeNormalizedSha256(tablePlan.InsertSql),
            UpdateSqlSha256: tablePlan.UpdateSql is null
                ? null
                : PlanManifestConventions.ComputeNormalizedSha256(tablePlan.UpdateSql),
            DeleteByParentSqlSha256: tablePlan.DeleteByParentSql is null
                ? null
                : PlanManifestConventions.ComputeNormalizedSha256(tablePlan.DeleteByParentSql),
            CollectionMergePlan: tablePlan.CollectionMergePlan is null
                ? null
                : new CollectionMergePlanSummary(
                    SemanticIdentityBindingsInOrder: tablePlan
                        .CollectionMergePlan.SemanticIdentityBindings.Select(
                            binding => new CollectionMergeSemanticIdentityBindingSummary(
                                RelativePath: binding.RelativePath.Canonical,
                                BindingIndex: binding.BindingIndex
                            )
                        )
                        .ToArray(),
                    StableRowIdentityBindingIndex: tablePlan
                        .CollectionMergePlan
                        .StableRowIdentityBindingIndex,
                    UpdateByStableRowIdentitySqlSha256: PlanManifestConventions.ComputeNormalizedSha256(
                        tablePlan.CollectionMergePlan.UpdateByStableRowIdentitySql
                    ),
                    DeleteByStableRowIdentitySqlSha256: PlanManifestConventions.ComputeNormalizedSha256(
                        tablePlan.CollectionMergePlan.DeleteByStableRowIdentitySql
                    ),
                    OrdinalBindingIndex: tablePlan.CollectionMergePlan.OrdinalBindingIndex,
                    CompareBindingIndexesInOrder:
                    [
                        .. tablePlan.CollectionMergePlan.CompareBindingIndexesInOrder,
                    ]
                ),
            BulkInsertBatching: new BulkInsertBatchingSummary(
                MaxRowsPerBatch: tablePlan.BulkInsertBatching.MaxRowsPerBatch,
                ParametersPerRow: tablePlan.BulkInsertBatching.ParametersPerRow,
                MaxParametersPerCommand: tablePlan.BulkInsertBatching.MaxParametersPerCommand
            ),
            ColumnBindingCount: tablePlan.ColumnBindings.Length
        );
    }

    private static ReadPlanDiagnosticSummary ReadCompiledReadPlanDiagnosticSummary(ResourceReadPlan readPlan)
    {
        return new ReadPlanDiagnosticSummary(
            KeysetTable: readPlan.KeysetTable.Table switch
            {
                SqlRelationRef.TempTable tempTable => new KeysetTableSummary(
                    TempTableName: tempTable.Name,
                    RelationKind: null,
                    DocumentIdsParameterName: null,
                    CarrierSettingName: null,
                    DocumentIdColumnName: readPlan.KeysetTable.DocumentIdColumnName.Value
                ),
                SqlRelationRef.PgsqlPageKeyset pageKeyset => new KeysetTableSummary(
                    TempTableName: null,
                    RelationKind: "pgsql_page_keyset",
                    DocumentIdsParameterName: pageKeyset.DocumentIdsParameterName,
                    CarrierSettingName: pageKeyset.CarrierSettingName,
                    DocumentIdColumnName: readPlan.KeysetTable.DocumentIdColumnName.Value
                ),
                _ => throw new InvalidOperationException(
                    "Expected a keyset temp table or page keyset relation."
                ),
            },
            TablePlans: readPlan
                .TablePlansInDependencyOrder.Select(ReadCompiledReadTablePlanDiagnosticSummary)
                .ToArray(),
            ReferenceIdentityProjectionPlanCount: readPlan
                .ReferenceIdentityProjectionPlansInDependencyOrder
                .Length,
            DescriptorProjectionPlanCount: readPlan.DescriptorProjectionPlansInOrder.Length
        );
    }

    private static ReferenceIdentityProjectionTablePlanSummary ReadCompiledReferenceIdentityProjectionTablePlanSummary(
        ReferenceIdentityProjectionTablePlan tablePlan
    )
    {
        return new ReferenceIdentityProjectionTablePlanSummary(
            Table: new TableNameSummary(Schema: tablePlan.Table.Schema.Value, Name: tablePlan.Table.Name),
            BindingsInOrder: tablePlan
                .BindingsInOrder.Select(binding => new ReferenceIdentityProjectionBindingSummary(
                    IsIdentityComponent: binding.IsIdentityComponent,
                    ReferenceObjectPath: binding.ReferenceObjectPath.Canonical,
                    TargetResource: new QualifiedResourceNameSummary(
                        ProjectName: binding.TargetResource.ProjectName,
                        ResourceName: binding.TargetResource.ResourceName
                    ),
                    FkColumnOrdinal: binding.FkColumnOrdinal,
                    IdentityFieldOrdinalsInOrder: binding
                        .IdentityFieldOrdinalsInOrder.Select(
                            fieldOrdinal => new ReferenceIdentityProjectionFieldOrdinalSummary(
                                ReferenceJsonPath: fieldOrdinal.ReferenceJsonPath.Canonical,
                                ColumnOrdinal: fieldOrdinal.ColumnOrdinal,
                                ScalarKind: MappingSetManifestJsonEmitter.ToScalarKindToken(
                                    fieldOrdinal.ScalarType.Kind
                                )
                            )
                        )
                        .ToArray()
                ))
                .ToArray()
        );
    }

    private static DescriptorProjectionPlanSummary ReadCompiledDescriptorProjectionPlanSummary(
        DescriptorProjectionPlan descriptorProjectionPlan
    )
    {
        return new DescriptorProjectionPlanSummary(
            SelectByKeysetSqlSha256: PlanManifestConventions.ComputeNormalizedSha256(
                descriptorProjectionPlan.SelectByKeysetSql
            ),
            SelectBySingleDocumentSqlSha256: descriptorProjectionPlan.SelectBySingleDocumentSql is null
                ? null
                : PlanManifestConventions.ComputeNormalizedSha256(
                    descriptorProjectionPlan.SelectBySingleDocumentSql
                ),
            ResultShape: new DescriptorProjectionResultShapeSummary(
                DescriptorIdOrdinal: descriptorProjectionPlan.ResultShape.DescriptorIdOrdinal,
                UriOrdinal: descriptorProjectionPlan.ResultShape.UriOrdinal
            ),
            SourcesInOrder: descriptorProjectionPlan
                .SourcesInOrder.Select(source => new DescriptorProjectionSourceSummary(
                    DescriptorValuePath: source.DescriptorValuePath.Canonical,
                    Table: new TableNameSummary(Schema: source.Table.Schema.Value, Name: source.Table.Name),
                    DescriptorResource: new QualifiedResourceNameSummary(
                        ProjectName: source.DescriptorResource.ProjectName,
                        ResourceName: source.DescriptorResource.ResourceName
                    ),
                    DescriptorIdColumnOrdinal: source.DescriptorIdColumnOrdinal
                ))
                .ToArray()
        );
    }

    private static ReadTablePlanDiagnosticSummary ReadManifestReadTablePlanDiagnosticSummary(
        JsonObject tablePlan
    )
    {
        var table = RequireObject(tablePlan["table"], "table");

        return new ReadTablePlanDiagnosticSummary(
            Schema: RequireString(table, "schema"),
            TableName: RequireString(table, "name"),
            SelectByKeysetSqlSha256: RequireString(tablePlan, "select_by_keyset_sql_sha256"),
            SelectBySingleDocumentSqlSha256: ReadOptionalString(
                tablePlan,
                "select_by_single_document_sql_sha256"
            ),
            SelectListColumnsInOrder: ReadRequiredStringArray(
                tablePlan["select_list_columns_in_order"],
                "select_list_columns_in_order"
            ),
            OrderByKeyColumnsInOrder: ReadRequiredStringArray(
                tablePlan["order_by_key_columns_in_order"],
                "order_by_key_columns_in_order"
            )
        );
    }

    private static ReadTablePlanDiagnosticSummary ReadCompiledReadTablePlanDiagnosticSummary(
        TableReadPlan tablePlan
    )
    {
        return new ReadTablePlanDiagnosticSummary(
            Schema: tablePlan.TableModel.Table.Schema.Value,
            TableName: tablePlan.TableModel.Table.Name,
            SelectByKeysetSqlSha256: PlanManifestConventions.ComputeNormalizedSha256(
                tablePlan.SelectByKeysetSql
            ),
            SelectBySingleDocumentSqlSha256: tablePlan.SelectBySingleDocumentSql is null
                ? null
                : PlanManifestConventions.ComputeNormalizedSha256(tablePlan.SelectBySingleDocumentSql),
            SelectListColumnsInOrder: ReadPlanSqlShape
                .ExtractSelectedColumnNames(tablePlan.SelectByKeysetSql)
                .ToArray(),
            OrderByKeyColumnsInOrder: ReadPlanSqlShape
                .ExtractOrderByColumnNames(tablePlan.SelectByKeysetSql)
                .ToArray()
        );
    }

    private static ReferenceIdentityProjectionTablePlanSummary ReadManifestReferenceIdentityProjectionTablePlanSummary(
        JsonObject tablePlan
    )
    {
        var table = RequireObject(tablePlan["table"], "table");
        var bindingsInOrder = RequireArray(tablePlan["bindings_in_order"], "bindings_in_order");

        return new ReferenceIdentityProjectionTablePlanSummary(
            Table: new TableNameSummary(
                Schema: RequireString(table, "schema"),
                Name: RequireString(table, "name")
            ),
            BindingsInOrder: bindingsInOrder
                .Select(bindingNode =>
                    ReadManifestReferenceIdentityProjectionBindingSummary(
                        RequireObject(bindingNode, "bindings_in_order entry")
                    )
                )
                .ToArray()
        );
    }

    private static ReferenceIdentityProjectionBindingSummary ReadManifestReferenceIdentityProjectionBindingSummary(
        JsonObject binding
    )
    {
        var targetResource = RequireObject(binding["target_resource"], "target_resource");
        var identityFieldOrdinalsInOrder = RequireArray(
            binding["identity_field_ordinals_in_order"],
            "identity_field_ordinals_in_order"
        );

        return new ReferenceIdentityProjectionBindingSummary(
            IsIdentityComponent: RequireBool(binding, "is_identity_component"),
            ReferenceObjectPath: RequireString(binding, "reference_object_path"),
            TargetResource: new QualifiedResourceNameSummary(
                ProjectName: RequireString(targetResource, "project_name"),
                ResourceName: RequireString(targetResource, "resource_name")
            ),
            FkColumnOrdinal: RequireInt(binding, "fk_column_ordinal"),
            IdentityFieldOrdinalsInOrder: identityFieldOrdinalsInOrder
                .Select(fieldNode =>
                    ReadManifestReferenceIdentityProjectionFieldOrdinalSummary(
                        RequireObject(fieldNode, "identity_field_ordinals_in_order entry")
                    )
                )
                .ToArray()
        );
    }

    private static ReferenceIdentityProjectionFieldOrdinalSummary ReadManifestReferenceIdentityProjectionFieldOrdinalSummary(
        JsonObject fieldOrdinal
    )
    {
        return new ReferenceIdentityProjectionFieldOrdinalSummary(
            ReferenceJsonPath: RequireString(fieldOrdinal, "reference_json_path"),
            ColumnOrdinal: RequireInt(fieldOrdinal, "column_ordinal"),
            ScalarKind: RequireString(fieldOrdinal, "scalar_kind")
        );
    }

    private static DescriptorProjectionPlanSummary ReadManifestDescriptorProjectionPlanSummary(
        JsonObject descriptorProjectionPlan
    )
    {
        var resultShape = RequireObject(descriptorProjectionPlan["result_shape"], "result_shape");
        var sourcesInOrder = RequireArray(descriptorProjectionPlan["sources_in_order"], "sources_in_order");

        return new DescriptorProjectionPlanSummary(
            SelectByKeysetSqlSha256: RequireString(descriptorProjectionPlan, "select_by_keyset_sql_sha256"),
            SelectBySingleDocumentSqlSha256: ReadOptionalString(
                descriptorProjectionPlan,
                "select_by_single_document_sql_sha256"
            ),
            ResultShape: new DescriptorProjectionResultShapeSummary(
                DescriptorIdOrdinal: RequireInt(resultShape, "descriptor_id_ordinal"),
                UriOrdinal: RequireInt(resultShape, "uri_ordinal")
            ),
            SourcesInOrder: sourcesInOrder
                .Select(sourceNode =>
                    ReadManifestDescriptorProjectionSourceSummary(
                        RequireObject(sourceNode, "sources_in_order entry")
                    )
                )
                .ToArray()
        );
    }

    private static DescriptorProjectionSourceSummary ReadManifestDescriptorProjectionSourceSummary(
        JsonObject source
    )
    {
        var table = RequireObject(source["table"], "table");
        var descriptorResource = RequireObject(source["descriptor_resource"], "descriptor_resource");

        return new DescriptorProjectionSourceSummary(
            DescriptorValuePath: RequireString(source, "descriptor_value_path"),
            Table: new TableNameSummary(
                Schema: RequireString(table, "schema"),
                Name: RequireString(table, "name")
            ),
            DescriptorResource: new QualifiedResourceNameSummary(
                ProjectName: RequireString(descriptorResource, "project_name"),
                ResourceName: RequireString(descriptorResource, "resource_name")
            ),
            DescriptorIdColumnOrdinal: RequireInt(source, "descriptor_id_column_ordinal")
        );
    }

    private static QuerySupportSummary ReadQuerySupportSummary(JsonObject support)
    {
        return new QuerySupportSummary(
            RequireString(support, "kind"),
            ReadOptionalString(support, "omission_kind"),
            ReadOptionalString(support, "reason")
        );
    }

    private static SupportedQueryFieldSummary ReadSupportedQueryFieldSummary(JsonObject field)
    {
        return new SupportedQueryFieldSummary(
            RequireString(field, "query_field_name"),
            RequireString(field, "json_path"),
            RequireString(field, "api_schema_type"),
            ReadQueryFieldTargetSummary(RequireObject(field["target"], "target"))
        );
    }

    private static QueryFieldTargetSummary ReadQueryFieldTargetSummary(JsonObject target)
    {
        QualifiedResourceNameSummary? descriptorResource = null;

        if (target["descriptor_resource"] is not null)
        {
            var descriptorResourceObject = RequireObject(
                target["descriptor_resource"],
                "descriptor_resource"
            );
            descriptorResource = new QualifiedResourceNameSummary(
                RequireString(descriptorResourceObject, "project_name"),
                RequireString(descriptorResourceObject, "resource_name")
            );
        }

        return new QueryFieldTargetSummary(
            RequireString(target, "kind"),
            ReadOptionalString(target, "column_name"),
            descriptorResource
        );
    }

    private static SupportedDescriptorQueryFieldSummary ReadSupportedDescriptorQueryFieldSummary(
        JsonObject field
    )
    {
        return new SupportedDescriptorQueryFieldSummary(
            RequireString(field, "query_field_name"),
            ReadDescriptorQueryFieldTargetSummary(RequireObject(field["target"], "target"))
        );
    }

    private static DescriptorQueryFieldTargetSummary ReadDescriptorQueryFieldTargetSummary(JsonObject target)
    {
        return new DescriptorQueryFieldTargetSummary(
            RequireString(target, "kind"),
            ReadOptionalString(target, "column_name")
        );
    }

    private static UnsupportedQueryFieldSummary ReadUnsupportedQueryFieldSummary(JsonObject field)
    {
        return new UnsupportedQueryFieldSummary(
            RequireString(field, "query_field_name"),
            RequireString(field, "failure_kind"),
            RequireArray(field["paths_in_order"], "paths_in_order")
                .Select(pathNode =>
                    ReadQueryFieldPathSummary(RequireObject(pathNode, "paths_in_order entry"))
                )
                .ToArray()
        );
    }

    private static QueryFieldPathSummary ReadQueryFieldPathSummary(JsonObject path)
    {
        return new QueryFieldPathSummary(
            RequireString(path, "json_path"),
            RequireString(path, "api_schema_type")
        );
    }

    private static IReadOnlyList<MappingSet> MutateReadPlanTableSql(
        IReadOnlyList<MappingSet> mappingSets,
        QualifiedResourceName resource,
        string tableName,
        Func<TableReadPlan, string> mutateSql
    )
    {
        return
        [
            .. mappingSets.Select(mappingSet =>
            {
                var readPlan = mappingSet.ReadPlansByResource[resource];
                var mutatedReadPlan = readPlan with
                {
                    TablePlansInDependencyOrder =
                    [
                        .. readPlan.TablePlansInDependencyOrder.Select(tablePlan =>
                            tablePlan.TableModel.Table.Name == tableName
                                ? tablePlan with
                                {
                                    SelectByKeysetSql = mutateSql(tablePlan),
                                }
                                : tablePlan
                        ),
                    ],
                };
                var mutatedReadPlans = mappingSet.ReadPlansByResource.ToDictionary(
                    entry => entry.Key,
                    entry => entry.Key == resource ? mutatedReadPlan : entry.Value
                );

                return mappingSet with
                {
                    ReadPlansByResource = mutatedReadPlans,
                };
            }),
        ];
    }

    private static string CreateSqlWithDiagnosticOrderingDrift(TableReadPlan tablePlan)
    {
        var selectExpressions = ReadPlanSqlShape
            .ExtractSelectedColumnExpressions(tablePlan.SelectByKeysetSql)
            .Reverse()
            .ToArray();
        var orderByExpressions = selectExpressions.Take(Math.Min(2, selectExpressions.Length)).ToArray();
        // SQL Server page reads end with query hints.
        var orderByEnd = tablePlan.SelectByKeysetSql.Contains("\nOPTION (", StringComparison.Ordinal)
            ? "OPTION ("
            : ";";

        return ReplaceSqlSectionExpressions(
            ReplaceSqlSectionExpressions(
                tablePlan.SelectByKeysetSql,
                "SELECT",
                "FROM",
                selectExpressions,
                expression => expression
            ),
            "ORDER BY",
            orderByEnd,
            orderByExpressions,
            expression => $"{expression} ASC"
        );
    }

    private static string ReplaceSqlSectionExpressions(
        string sql,
        string sectionStart,
        string sectionEnd,
        IReadOnlyList<string> expressions,
        Func<string, string> formatExpression
    )
    {
        if (expressions.Count == 0)
        {
            throw new InvalidOperationException(
                $"Replacement SQL section '{sectionStart}' requires at least one expression."
            );
        }

        var lines = sql.Split('\n').ToList();
        var startIndex = FindLineIndex(lines, sectionStart);
        var endIndex = FindLineIndex(lines, sectionEnd, startIndex + 1, startsWith: true);

        lines.RemoveRange(startIndex + 1, endIndex - startIndex - 1);
        lines.InsertRange(
            startIndex + 1,
            expressions.Select(
                (expression, index) =>
                    $"    {formatExpression(expression)}{(index + 1 < expressions.Count ? "," : string.Empty)}"
            )
        );

        return string.Join('\n', lines);
    }

    private static int FindLineIndex(
        IReadOnlyList<string> lines,
        string match,
        int startIndex = 0,
        bool startsWith = false
    )
    {
        for (var index = startIndex; index < lines.Count; index++)
        {
            var trimmedLine = lines[index].Trim();

            if (
                (!startsWith && trimmedLine == match)
                || (startsWith && trimmedLine.StartsWith(match, StringComparison.Ordinal))
            )
            {
                return index;
            }
        }

        throw new InvalidOperationException($"Could not find SQL line matching '{match}'.");
    }

    private static string ReadResourceName(JsonNode? resourceNode)
    {
        var projectName = resourceNode?["resource"]?["project_name"]?.GetValue<string>();
        var resourceName = resourceNode?["resource"]?["resource_name"]?.GetValue<string>();

        if (projectName is null || resourceName is null)
        {
            throw new InvalidOperationException("Manifest resource identity is required.");
        }

        return $"{projectName}.{resourceName}";
    }

    private static JsonObject FindResource(
        JsonObject mappingSetObject,
        string projectName,
        string resourceName
    )
    {
        if (mappingSetObject["resources"] is not JsonArray resources)
        {
            throw new InvalidOperationException("Manifest mapping set resources array is required.");
        }

        foreach (var resource in resources)
        {
            var candidateProjectName = resource?["resource"]?["project_name"]?.GetValue<string>();
            var candidateResourceName = resource?["resource"]?["resource_name"]?.GetValue<string>();

            if (candidateProjectName == projectName && candidateResourceName == resourceName)
            {
                return resource as JsonObject
                    ?? throw new InvalidOperationException(
                        "Manifest mapping set resources entries must be JSON objects."
                    );
            }
        }

        throw new InvalidOperationException($"Manifest resource '{projectName}.{resourceName}' is required.");
    }

    private static JsonArray RequireArray(JsonNode? node, string propertyName)
    {
        return node switch
        {
            JsonArray array => array,
            null => throw new InvalidOperationException($"Manifest property '{propertyName}' is required."),
            _ => throw new InvalidOperationException(
                $"Manifest property '{propertyName}' must be a JSON array."
            ),
        };
    }

    private static JsonObject RequireObject(JsonNode? node, string propertyName)
    {
        return node switch
        {
            JsonObject jsonObject => jsonObject,
            null => throw new InvalidOperationException($"Manifest property '{propertyName}' is required."),
            _ => throw new InvalidOperationException(
                $"Manifest property '{propertyName}' must be a JSON object."
            ),
        };
    }

    private static string RequireString(JsonObject node, string propertyName)
    {
        var value = node[propertyName] switch
        {
            JsonValue jsonValue => jsonValue.GetValue<string>(),
            null => throw new InvalidOperationException($"Manifest property '{propertyName}' is required."),
            _ => throw new InvalidOperationException($"Manifest property '{propertyName}' must be a string."),
        };

        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"Manifest property '{propertyName}' must be non-empty.");
        }

        return value;
    }

    private static string? ReadOptionalString(JsonObject node, string propertyName)
    {
        return node[propertyName] switch
        {
            JsonValue jsonValue => jsonValue.GetValue<string>(),
            null => null,
            _ => throw new InvalidOperationException(
                $"Manifest property '{propertyName}' must be a string or null."
            ),
        };
    }

    private static int RequireInt(JsonObject node, string propertyName)
    {
        var value = node[propertyName] switch
        {
            JsonValue jsonValue => jsonValue.GetValue<int>(),
            null => throw new InvalidOperationException($"Manifest property '{propertyName}' is required."),
            _ => throw new InvalidOperationException(
                $"Manifest property '{propertyName}' must be an integer."
            ),
        };

        return value;
    }

    private static int? ReadOptionalInt(JsonObject node, string propertyName)
    {
        return node[propertyName] switch
        {
            JsonValue jsonValue => jsonValue.GetValue<int>(),
            null => null,
            _ => throw new InvalidOperationException(
                $"Manifest property '{propertyName}' must be an integer or null."
            ),
        };
    }

    private static bool RequireBool(JsonObject node, string propertyName)
    {
        return node[propertyName] switch
        {
            JsonValue jsonValue => jsonValue.GetValue<bool>(),
            null => throw new InvalidOperationException($"Manifest property '{propertyName}' is required."),
            _ => throw new InvalidOperationException(
                $"Manifest property '{propertyName}' must be a boolean."
            ),
        };
    }

    private static KeysetTableSummary ReadKeysetTableSummary(JsonObject keysetTable)
    {
        if (ReadOptionalString(keysetTable, "relation_kind") is { } relationKind)
        {
            return new KeysetTableSummary(
                TempTableName: ReadOptionalString(keysetTable, "temp_table_name"),
                RelationKind: relationKind,
                DocumentIdsParameterName: RequireString(keysetTable, "document_ids_parameter_name"),
                CarrierSettingName: RequireString(keysetTable, "carrier_setting_name"),
                DocumentIdColumnName: RequireString(keysetTable, "document_id_column_name")
            );
        }

        return new KeysetTableSummary(
            TempTableName: RequireString(keysetTable, "temp_table_name"),
            RelationKind: null,
            DocumentIdsParameterName: null,
            CarrierSettingName: null,
            DocumentIdColumnName: RequireString(keysetTable, "document_id_column_name")
        );
    }

    private static IReadOnlyList<string> ReadRequiredStringArray(JsonNode? node, string propertyName)
    {
        return RequireArray(node, propertyName)
            .Select(arrayNode => arrayNode?.GetValue<string>())
            .Select(value =>
                value is null
                    ? throw new InvalidOperationException(
                        $"Manifest property '{propertyName}' must contain only string values."
                    )
                    : value
            )
            .ToArray();
    }

    private static JsonArray ParseMappingSetArray(string manifest)
    {
        var root = JsonNode.Parse(manifest);

        if (root is not JsonObject rootObject)
        {
            throw new InvalidOperationException("Manifest root must be a JSON object.");
        }

        var mappingSetsNode = rootObject["mapping_sets"];

        return mappingSetsNode switch
        {
            JsonArray mappingSets => mappingSets,
            null => throw new InvalidOperationException("Manifest mapping_sets property is required."),
            _ => throw new InvalidOperationException("Manifest mapping_sets property must be a JSON array."),
        };
    }

    private static IReadOnlyList<JsonObject> ParseMappingSetObjects(string manifest)
    {
        return ParseMappingSetArray(manifest)
            .Select(mappingSet =>
                mappingSet as JsonObject
                ?? throw new InvalidOperationException("Manifest mapping_sets entries must be JSON objects.")
            )
            .ToArray();
    }

    private sealed record PlanPresence(bool WritePlanIsNull, bool ReadPlanIsNull);

    private sealed record BulkInsertBatchingSummary(
        int MaxRowsPerBatch,
        int ParametersPerRow,
        int MaxParametersPerCommand
    );

    private sealed record WriteTablePlanSummary(
        string Schema,
        string TableName,
        string InsertSqlSha256,
        string? UpdateSqlSha256,
        string? DeleteByParentSqlSha256,
        CollectionMergePlanSummary? CollectionMergePlan,
        BulkInsertBatchingSummary BulkInsertBatching,
        int ColumnBindingCount
    );

    private sealed record CollectionMergePlanSummary(
        IReadOnlyList<CollectionMergeSemanticIdentityBindingSummary> SemanticIdentityBindingsInOrder,
        int StableRowIdentityBindingIndex,
        string UpdateByStableRowIdentitySqlSha256,
        string DeleteByStableRowIdentitySqlSha256,
        int OrdinalBindingIndex,
        IReadOnlyList<int> CompareBindingIndexesInOrder
    );

    private sealed record CollectionMergeSemanticIdentityBindingSummary(
        string RelativePath,
        int BindingIndex
    );

    private sealed record KeysetTableSummary(
        string? TempTableName,
        string? RelationKind,
        string? DocumentIdsParameterName,
        string? CarrierSettingName,
        string DocumentIdColumnName
    );

    private sealed record ReadPlanDiagnosticSummary(
        KeysetTableSummary KeysetTable,
        IReadOnlyList<ReadTablePlanDiagnosticSummary> TablePlans,
        int ReferenceIdentityProjectionPlanCount,
        int DescriptorProjectionPlanCount
    );

    private sealed record ReadTablePlanDiagnosticSummary(
        string Schema,
        string TableName,
        string SelectByKeysetSqlSha256,
        string? SelectBySingleDocumentSqlSha256,
        IReadOnlyList<string> SelectListColumnsInOrder,
        IReadOnlyList<string> OrderByKeyColumnsInOrder
    );

    private sealed record ProjectionDiagnosticSummary(
        IReadOnlyList<ReferenceIdentityProjectionTablePlanSummary> ReferenceIdentityProjectionPlans,
        IReadOnlyList<DescriptorProjectionPlanSummary> DescriptorProjectionPlans
    );

    private sealed record QueryCapabilityDiagnosticSummary(
        QuerySupportSummary Support,
        IReadOnlyList<SupportedQueryFieldSummary> SupportedFields,
        IReadOnlyList<UnsupportedQueryFieldSummary> UnsupportedFields
    );

    private sealed record DescriptorQueryCapabilityDiagnosticSummary(
        QuerySupportSummary Support,
        IReadOnlyList<SupportedDescriptorQueryFieldSummary> SupportedFields
    );

    private sealed record QuerySupportSummary(string Kind, string? OmissionKind, string? Reason);

    private sealed record SupportedQueryFieldSummary(
        string QueryFieldName,
        string JsonPath,
        string ApiSchemaType,
        QueryFieldTargetSummary Target
    );

    private sealed record SupportedDescriptorQueryFieldSummary(
        string QueryFieldName,
        DescriptorQueryFieldTargetSummary Target
    );

    private sealed record QueryFieldTargetSummary(
        string Kind,
        string? ColumnName,
        QualifiedResourceNameSummary? DescriptorResource
    );

    private sealed record DescriptorQueryFieldTargetSummary(string Kind, string? ColumnName);

    private sealed record UnsupportedQueryFieldSummary(
        string QueryFieldName,
        string FailureKind,
        IReadOnlyList<QueryFieldPathSummary> PathsInOrder
    );

    private sealed record QueryFieldPathSummary(string JsonPath, string ApiSchemaType);

    private sealed record QualifiedResourceNameSummary(string ProjectName, string ResourceName);

    private sealed record TableNameSummary(string Schema, string Name);

    private sealed record ReferenceIdentityProjectionTablePlanSummary(
        TableNameSummary Table,
        IReadOnlyList<ReferenceIdentityProjectionBindingSummary> BindingsInOrder
    );

    private sealed record ReferenceIdentityProjectionBindingSummary(
        bool IsIdentityComponent,
        string ReferenceObjectPath,
        QualifiedResourceNameSummary TargetResource,
        int FkColumnOrdinal,
        IReadOnlyList<ReferenceIdentityProjectionFieldOrdinalSummary> IdentityFieldOrdinalsInOrder
    );

    private sealed record ReferenceIdentityProjectionFieldOrdinalSummary(
        string ReferenceJsonPath,
        int ColumnOrdinal,
        string ScalarKind
    );

    private sealed record DescriptorProjectionPlanSummary(
        string SelectByKeysetSqlSha256,
        string? SelectBySingleDocumentSqlSha256,
        DescriptorProjectionResultShapeSummary ResultShape,
        IReadOnlyList<DescriptorProjectionSourceSummary> SourcesInOrder
    );

    private sealed record DescriptorProjectionResultShapeSummary(int DescriptorIdOrdinal, int UriOrdinal);

    private sealed record DescriptorProjectionSourceSummary(
        string DescriptorValuePath,
        TableNameSummary Table,
        QualifiedResourceNameSummary DescriptorResource,
        int DescriptorIdColumnOrdinal
    );
}
