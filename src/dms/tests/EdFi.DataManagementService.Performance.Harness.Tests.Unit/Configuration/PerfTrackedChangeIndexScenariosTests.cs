// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Backend.RelationalModel.Build;
using EdFi.DataManagementService.Backend.RelationalModel.SetPasses;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using FluentAssertions;

namespace EdFi.DataManagementService.Performance.Harness.Tests.Unit.Configuration;

[TestFixture]
public class Given_The_Tracked_Change_Index_Read_Matrix
{
    [Test]
    public void It_probes_all_four_views_at_both_cardinalities()
    {
        PerfTrackedChangeIndexScenarios
            .ViewCells.Select(cell => cell.Id)
            .Should()
            .Equal(
                "view-Student-SingleSubject",
                "view-Student-District",
                "view-Contact-SingleSubject",
                "view-Contact-District",
                "view-Staff-SingleSubject",
                "view-Staff-District",
                "view-StudentDeletedResponsibility-SingleSubject",
                "view-StudentDeletedResponsibility-District"
            );
    }

    [Test]
    public void It_measures_the_five_primary_associations_and_one_other_resource()
    {
        string[] resourceNames =
        [
            .. PerfTrackedChangeIndexScenarios.Resources.Select(resource => resource.ResourceName),
        ];

        resourceNames.Should().HaveCount(6).And.OnlyHaveUniqueItems();
        resourceNames.Should().Contain(AuthObjectDefinitions.RequiredPeopleAuthAssociationResourceNames);
    }

    [Test]
    public void It_covers_the_complete_endpoint_cross_product_exactly_once()
    {
        // Spelled out rather than read from the enums, so that dropping a value drops a cell here.
        string[] expectedIds =
        [
            .. from endpoint in new[] { "Deletes", "KeyChanges" }
            from resource in PerfTrackedChangeIndexScenarios.Resources
            from window in new[] { "NoBounds", "MinOnly", "MaxOnly", "BothFull", "BothNarrow" }
            from cardinality in new[] { "SingleSubject", "District" }
            select $"{endpoint}-{resource.ResourceName}-{window}-{cardinality}",
        ];

        PerfTrackedChangeIndexScenarios.EndpointCells.Should().HaveCount(120);
        PerfTrackedChangeIndexScenarios.EndpointCells.Select(cell => cell.Id).Should().Equal(expectedIds);
    }

    [Test]
    public void It_measures_the_page_and_count_statement_of_every_cell_separately()
    {
        PerfTrackedChangeIndexScenarios.EndpointShapes.Should().HaveCount(240);
        PerfTrackedChangeIndexScenarios
            .EndpointShapes.Select(shape => shape.Id)
            .Should()
            .Equal(
                PerfTrackedChangeIndexScenarios.EndpointCells.SelectMany(cell =>
                    new[] { $"{cell.Id}-Page", $"{cell.Id}-Count" }
                )
            );
    }

    [Test]
    public void It_adds_twenty_descriptor_controls_after_the_248_primary_association_shapes()
    {
        string[] controls =
        [
            .. from strategy in new[] { "NoFurtherAuthorizationRequired", "NamespaceBased" }
            from window in new[] { "NoBounds", "MinOnly", "MaxOnly", "BothFull", "BothNarrow" }
            from statement in new[] { "Page", "Count" }
            select $"Deletes-GradeLevelDescriptor-{strategy}-{window}-{statement}",
        ];

        controls.Should().HaveCount(20);
        PerfTrackedChangeIndexScenarios.ShapeIds.Should().HaveCount(268).And.OnlyHaveUniqueItems();
        PerfTrackedChangeIndexScenarios
            .ShapeIds.Should()
            .Equal(
                PerfTrackedChangeIndexScenarios
                    .ViewCells.Select(cell => cell.Id)
                    .Concat(PerfTrackedChangeIndexScenarios.EndpointShapes.Select(shape => shape.Id))
                    .Concat(controls)
            );
    }

    [Test]
    public void It_inserts_each_kind_by_itself_into_each_primary_association()
    {
        PerfTrackedChangeIndexScenarios
            .WriteShapes.Select(shape => shape.Id)
            .Should()
            .Equal(
                "Tombstone-StudentSchoolAssociation",
                "KeyChange-StudentSchoolAssociation",
                "Tombstone-StudentContactAssociation",
                "KeyChange-StudentContactAssociation",
                "Tombstone-StaffEducationOrganizationAssignmentAssociation",
                "KeyChange-StaffEducationOrganizationAssignmentAssociation",
                "Tombstone-StaffEducationOrganizationEmploymentAssociation",
                "KeyChange-StaffEducationOrganizationEmploymentAssociation",
                "Tombstone-StudentEducationOrganizationResponsibilityAssociation",
                "KeyChange-StudentEducationOrganizationResponsibilityAssociation"
            );
        PerfTrackedChangeIndexSeedContract.Full.WriteBatchRows.Should().Be(100_000);
        PerfTrackedChangeIndexSeedContract.Smoke.WriteBatchRows.Should().Be(400);
    }
}

[TestFixture(PerfProvider.Postgresql, SqlDialect.Pgsql)]
[TestFixture(PerfProvider.Mssql, SqlDialect.Mssql)]
public class Given_The_Tracked_Change_Index_Inputs_Over_The_Strict_Ds52_Model(
    PerfProvider provider,
    SqlDialect dialect
)
{
    private DerivedRelationalModelSet _baselineModel = null!;
    private string _baselineDdl = null!;
    private string _candidateDdl = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        EffectiveSchemaSet schema = EffectiveSchemaFixtureLoader.LoadFromFixtureDirectory(
            FixturePathResolver.ResolveRepositoryRelativePath(
                AppContext.BaseDirectory,
                PerfTrackedChangeIndexInputs.BaselineFixtureDirectory
            )
        );

        (_baselineModel, _baselineDdl) = DdlPipelineHelpers.BuildDdlForDialect(schema, dialect);

        // The candidate runs the same strict pipeline with the five indexes added before shortening,
        // so production code names, orders, validates and renders them.
        (ISqlDialect sqlDialect, ISqlDialectRules rules) = DdlPipelineHelpers.CreateDialect(dialect);
        List<IRelationalModelSetPass> passes = [.. RelationalModelSetPasses.CreateStrict()];
        passes.Insert(
            passes.FindIndex(pass => pass is ApplyDialectIdentifierShorteningPass),
            new AddTrackedPrimaryAssociationIndexesPass()
        );
        _candidateDdl = FullDdlEmitter.Emit(
            sqlDialect,
            new DerivedRelationalModelSetBuilder(passes).Build(
                DdlPipelineHelpers.CloneEffectiveSchemaSet(schema),
                dialect,
                rules
            )
        );
    }

    [Test]
    public void It_pins_the_measured_baseline_objects()
    {
        IReadOnlyList<string> objects = PerfTrackedChangeIndexInputs.SelectBaselineObjects(_baselineDdl);

        objects.Should().HaveCount(11, "six tables, four views, and the shipped shared-descriptor index");
        PerfTrackedIndexDefinition descriptorIndex = PerfTrackedIndexDefinition.SharedDescriptor;
        objects
            .Where(statement => statement.Contains(" INDEX "))
            .Should()
            .ContainSingle()
            .Which.Replace('[', '"')
            .Replace(']', '"')
            .Should()
            .Contain($"\"{descriptorIndex.Name}\" ON \"tracked_changes_edfi\".\"{descriptorIndex.Table}\"")
            .And.EndWith($"(\"{descriptorIndex.KeyColumns.Replace(",", "\", \"")}\");");
        PerfTrackedChangeIndexInputs
            .ComputeSha256(objects)
            .Should()
            .Be(
                PerfTrackedChangeIndexInputs.BaselineObjectsSha256(provider),
                "a changed baseline invalidates the recorded DMS-1357 evidence"
            );
    }

    [Test]
    public void It_overlays_exactly_the_five_indexes_the_ddl_emitter_would_render()
    {
        IReadOnlyList<string> baseline = PerfTrackedChangeIndexInputs.SplitStatements(_baselineDdl);
        IReadOnlyList<string> candidate = PerfTrackedChangeIndexInputs.SplitStatements(_candidateDdl);
        HashSet<string> baselineStatements = [.. baseline];
        string[] added = [.. candidate.Where(statement => !baselineStatements.Contains(statement))];

        added.Should().HaveCount(5);
        PerfTrackedChangeIndexInputs.ReadPrimaryAssociationOverlay(provider).Should().Equal(added);
        candidate.Except(added).Should().Equal(baseline.Distinct(), "the overlay changes nothing else");
    }

    [Test]
    public void It_reads_the_overlay_as_five_covering_index_definitions()
    {
        const string organization = "OldEducationOrganization_EducationOrganizationId";
        IReadOnlyList<PerfTrackedIndexDefinition> definitions = PerfTrackedIndexDefinition.FromOverlay(
            provider
        );

        definitions
            .Select(definition => (definition.Table, definition.KeyColumns, definition.IncludedColumns))
            .Should()
            .Equal(
                ("StaffEducationOrganizationAssignmentAssociation", organization, "OldStaff_DocumentId"),
                ("StaffEducationOrganizationEmploymentAssociation", organization, "OldStaff_DocumentId"),
                ("StudentContactAssociation", "OldStudent_DocumentId", "OldContact_DocumentId"),
                (
                    "StudentEducationOrganizationResponsibilityAssociation",
                    organization,
                    "OldStudent_DocumentId"
                ),
                ("StudentSchoolAssociation", "OldSchoolId_Unified", "OldStudent_DocumentId")
            );
    }

    [Test]
    public void It_pins_strategies_that_plan_and_together_reach_every_view()
    {
        MappingSet mappingSet = new MappingSetCompiler().Compile(_baselineModel);

        Dictionary<string, string[]> viewsByResource = PerfTrackedChangeIndexScenarios.Resources.ToDictionary(
            resource => resource.ResourceName,
            resource => PlanAuthorizationViews(mappingSet, resource)
        );

        const string EdOrg = "EducationOrganizationIdToEducationOrganizationId";
        const string Student = "EducationOrganizationIdToStudentDocumentIdIncludingDeletes";
        const string Staff = "EducationOrganizationIdToStaffDocumentIdIncludingDeletes";
        viewsByResource["StudentSchoolAssociation"].Should().Equal(EdOrg, Student);
        viewsByResource["StudentContactAssociation"].Should().Equal(Student);
        viewsByResource["StaffEducationOrganizationAssignmentAssociation"].Should().Equal(EdOrg, Staff);
        viewsByResource["StaffEducationOrganizationEmploymentAssociation"].Should().Equal(EdOrg, Staff);
        viewsByResource["StudentEducationOrganizationResponsibilityAssociation"]
            .Should()
            .Equal("EducationOrganizationIdToStudentDocumentIdDeletedResponsibility");
        viewsByResource["Contact"]
            .Should()
            .Equal("EducationOrganizationIdToContactDocumentIdIncludingDeletes");
    }

    private static string[] PlanAuthorizationViews(MappingSet mappingSet, PerfTrackedChangeResource resource)
    {
        ConcreteResourceModel model = mappingSet.Model.ConcreteResourcesInNameOrder.Single(candidate =>
            candidate.ResourceKey.Resource == new QualifiedResourceName("Ed-Fi", resource.ResourceName)
        );
        TrackedChangeTableInfo table = mappingSet.Model.TrackedChangeTablesInNameOrder.Single(candidate =>
            candidate.SourceTable == model.RelationalModel.Root.Table
        );

        ReadChangesAuthorizationPlanOutcome outcome = ReadChangesAuthorizationPlanner.Plan(
            mappingSet,
            model,
            table,
            [new ConfiguredAuthorizationStrategy(resource.AuthorizationStrategyName, 0)],
            new RelationalAuthorizationContext([1L])
        );

        return
        [
            .. outcome
                .Should()
                .BeOfType<ReadChangesAuthorizationPlanOutcome.Plan>()
                .Which.AuthorizationPlan.RelationshipChecks.Single()
                .Subjects.Select(subject => subject.AuthView.Name),
        ];
    }

    /// <summary>
    /// Mirrors the live PrimaryAssociation covering indexes onto the tracked tables' old-value columns,
    /// taking each name from the live index so the test follows the production naming convention.
    /// </summary>
    private sealed class AddTrackedPrimaryAssociationIndexesPass : IRelationalModelSetPass
    {
        private static readonly (string Resource, DbColumnName Key, DbColumnName Include)[] _indexes =
        [
            ("StudentSchoolAssociation", AuthNames.SchoolIdUnified, AuthNames.StudentDocumentId),
            ("StudentContactAssociation", AuthNames.StudentDocumentId, AuthNames.ContactDocumentId),
            (
                "StaffEducationOrganizationAssignmentAssociation",
                AuthNames.EdOrgEdOrgId,
                AuthNames.StaffDocumentId
            ),
            (
                "StaffEducationOrganizationEmploymentAssociation",
                AuthNames.EdOrgEdOrgId,
                AuthNames.StaffDocumentId
            ),
            (
                "StudentEducationOrganizationResponsibilityAssociation",
                AuthNames.EdOrgEdOrgId,
                AuthNames.StudentDocumentId
            ),
        ];

        public void Execute(RelationalModelSetBuilderContext context)
        {
            foreach ((string resource, DbColumnName key, DbColumnName include) in _indexes)
            {
                TrackedChangeTableInfo tracked = context.TrackedChangeInventory.Single(table =>
                    table.SourceTable == new DbTableName(new DbSchemaName("edfi"), resource)
                );
                DbIndexInfo live = context.IndexInventory.Single(index =>
                    index.Table == tracked.SourceTable
                    && index.Kind == DbIndexKind.Authorization
                    && index.KeyColumns.SequenceEqual([key])
                );
                live.IncludeColumns.Should().Contain(include);

                DbColumnName oldKey = OldColumn(tracked, key);
                context.IndexInventory.Add(
                    live with
                    {
                        Name = new DbIndexName(
                            live.Name.Value.Replace($"_{key.Value}_", $"_{oldKey.Value}_")
                        ),
                        Table = tracked.Table,
                        KeyColumns = [oldKey],
                        IncludeColumns = [OldColumn(tracked, include)],
                    }
                );
            }
        }

        private static DbColumnName OldColumn(TrackedChangeTableInfo table, DbColumnName liveColumn) =>
            table
                .ValueColumnsInTableOrder.Single(column =>
                    column.OldColumnName == TrackedChangeNameConventions.OldValueColumn(liveColumn)
                )
                .OldColumnName;
    }
}
