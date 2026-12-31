// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Plans;
using FakeItEasy;
using FluentAssertions;
using NUnit.Framework;
using static EdFi.DataManagementService.Backend.Plans.Tests.Unit.ReadPlanProjectionMutationHelper;

namespace EdFi.DataManagementService.Backend.Plans.Tests.Unit;

[TestFixture]
public class Given_ReadPlanCompiler : WritePlanCompilerTestBase
{
    private const string RuntimePlanCompilationFixturePath =
        "Fixtures/runtime-plan-compilation/ApiSchema.json";
    private const string CollectionsNestedExtensionFixturePath =
        "Fixtures/runtime-plan-compilation/collections-nested-extension/fixture.manifest.json";
    private static readonly QualifiedResourceName _rootOnlyFixtureResource = new("Ed-Fi", "School");
    private static readonly QualifiedResourceName _projectionFixtureResource = new("Ed-Fi", "Student");
    private static readonly QualifiedResourceName _multiTableFixtureResource = new(
        "Ed-Fi",
        "StudentAddressCollection"
    );
    private RelationalResourceModel _projectionResourceModel = null!;
    private RelationalResourceModel _rootOnlyResourceModel = null!;
    private RelationalResourceModel _resourceModel = null!;
    private ResourceReadPlan _pgsqlProjectionReadPlan = null!;
    private ResourceReadPlan _pgsqlRootOnlyReadPlan = null!;
    private ResourceReadPlan _pgsqlReadPlan = null!;
    private ResourceReadPlan _mssqlProjectionReadPlan = null!;
    private ResourceReadPlan _mssqlRootOnlyReadPlan = null!;
    private ResourceReadPlan _mssqlReadPlan = null!;

    [SetUp]
    public void SetUpReadPlanCompiler()
    {
        _projectionResourceModel = CreateProjectionMetadataResourceModel();
        _rootOnlyResourceModel = CreateRootOnlyResourceModel();
        _resourceModel = CreateMultiTableResourceModel();
        _pgsqlProjectionReadPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(_projectionResourceModel);
        _pgsqlRootOnlyReadPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(_rootOnlyResourceModel);
        _pgsqlReadPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(_resourceModel);
        _mssqlProjectionReadPlan = new ReadPlanCompiler(SqlDialect.Mssql).Compile(_projectionResourceModel);
        _mssqlRootOnlyReadPlan = new ReadPlanCompiler(SqlDialect.Mssql).Compile(_rootOnlyResourceModel);
        _mssqlReadPlan = new ReadPlanCompiler(SqlDialect.Mssql).Compile(_resourceModel);
    }

    [Test]
    public void It_should_compile_a_table_plan_for_every_table_in_dependency_order()
    {
        _pgsqlReadPlan
            .TablePlansInDependencyOrder.Select(static tablePlan => tablePlan.TableModel)
            .Should()
            .Equal(_resourceModel.TablesInDependencyOrder);
    }

    [Test]
    public void It_should_retain_content_version_mirror_columns_on_the_read_plan_model()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            WithContentVersionMirrorColumns(_projectionResourceModel)
        );

        readPlan
            .Model.Root.Columns.Select(static column => column.Kind)
            .Should()
            .Contain(ColumnKind.MirroredContentVersion)
            .And.Contain(ColumnKind.AuthoritativeContentLastModifiedAt)
            .And.Contain(ColumnKind.AuthoritativeContentCreatedAt);
    }

    [Test]
    public void It_should_exclude_content_version_mirror_columns_from_the_hydration_projection()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            WithContentVersionMirrorColumns(_projectionResourceModel)
        );
        var rootPlan = readPlan.TablePlansInDependencyOrder.Single();

        rootPlan
            .TableModel.Columns.Where(static column =>
                column.Kind
                    is ColumnKind.MirroredContentVersion
                        or ColumnKind.AuthoritativeContentLastModifiedAt
                        or ColumnKind.AuthoritativeContentCreatedAt
            )
            .Should()
            .BeEmpty();

        rootPlan
            .SelectByKeysetSql.Should()
            .NotContain("ContentVersion")
            .And.NotContain("ContentLastModifiedAt")
            .And.NotContain("ContentCreatedAt");
    }

    [Test]
    public void It_should_keep_reference_and_descriptor_hydration_ordinals_unchanged_by_mirror_columns()
    {
        // The mirror columns are inserted ahead of the FK and descriptor columns (mimicking canonical
        // ordering). Without hydration exclusion their presence would shift every read-plan ordinal; the
        // exclusion keeps the ordinals identical to the model compiled without mirror columns.
        var withMirrors = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            WithContentVersionMirrorColumns(_projectionResourceModel)
        );

        ReferenceFkOrdinals(withMirrors).Should().Equal(ReferenceFkOrdinals(_pgsqlProjectionReadPlan));
        DescriptorIdOrdinals(withMirrors).Should().Equal(DescriptorIdOrdinals(_pgsqlProjectionReadPlan));
    }

    private static RelationalResourceModel WithContentVersionMirrorColumns(RelationalResourceModel model)
    {
        var existing = model.Root.Columns;
        DbColumnModel[] mirrorColumns =
        [
            new DbColumnModel(
                ColumnName: new DbColumnName("ContentVersion"),
                Kind: ColumnKind.MirroredContentVersion,
                ScalarType: new RelationalScalarType(ScalarKind.Int64),
                IsNullable: false,
                SourceJsonPath: null,
                TargetResource: null
            )
            {
                IsWritable = false,
            },
            new DbColumnModel(
                ColumnName: new DbColumnName("ContentLastModifiedAt"),
                Kind: ColumnKind.AuthoritativeContentLastModifiedAt,
                ScalarType: new RelationalScalarType(ScalarKind.DateTime),
                IsNullable: false,
                SourceJsonPath: null,
                TargetResource: null
            )
            {
                IsWritable = false,
            },
            new DbColumnModel(
                ColumnName: new DbColumnName("ContentCreatedAt"),
                Kind: ColumnKind.AuthoritativeContentCreatedAt,
                ScalarType: new RelationalScalarType(ScalarKind.DateTime),
                IsNullable: false,
                SourceJsonPath: null,
                TargetResource: null
            )
            {
                IsWritable = false,
            },
        ];

        // Insert after the DocumentId key column to mimic canonical ordering placing the mirror columns
        // ahead of the FK/descriptor columns; an un-excluded projection would then shift their ordinals.
        DbColumnModel[] rebuilt = [existing[0], .. mirrorColumns, .. existing.Skip(1)];
        var rootTable = model.Root with { Columns = rebuilt };

        return model with
        {
            Root = rootTable,
            TablesInDependencyOrder = [rootTable],
        };
    }

    private static IEnumerable<int> ReferenceFkOrdinals(ResourceReadPlan readPlan)
    {
        return readPlan
            .ReferenceIdentityProjectionPlansInDependencyOrder.SelectMany(plan => plan.BindingsInOrder)
            .Select(binding => binding.FkColumnOrdinal);
    }

    private static IEnumerable<int> DescriptorIdOrdinals(ResourceReadPlan readPlan)
    {
        return readPlan
            .DescriptorProjectionPlansInOrder.SelectMany(plan => plan.SourcesInOrder)
            .Select(source => source.DescriptorIdColumnOrdinal);
    }

    [Test]
    public void It_should_preserve_the_keyset_contract_and_emit_no_projection_plans_when_model_has_no_projection_metadata()
    {
        _pgsqlReadPlan.Model.Should().Be(_resourceModel);
        _pgsqlReadPlan
            .KeysetTable.Should()
            .Be(KeysetTableConventions.GetKeysetTableContract(SqlDialect.Pgsql));
        _pgsqlReadPlan.ReferenceIdentityProjectionPlansInDependencyOrder.Should().BeEmpty();
        _pgsqlReadPlan.DescriptorProjectionPlansInOrder.Should().BeEmpty();
    }

    [Test]
    public void It_should_compile_reference_identity_projection_metadata_from_document_reference_bindings()
    {
        AssertReferenceIdentityProjectionPlan(_pgsqlProjectionReadPlan);
        AssertReferenceIdentityProjectionPlan(_mssqlProjectionReadPlan);
    }

    [Test]
    public void It_should_compile_root_table_reference_identity_projection_bindings_in_model_order()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateRootMultiBindingReferenceProjectionResourceModel()
        );

        readPlan.ReferenceIdentityProjectionPlansInDependencyOrder.Should().ContainSingle();

        var tablePlan = readPlan.ReferenceIdentityProjectionPlansInDependencyOrder.Single();
        tablePlan.Table.Should().Be(readPlan.Model.Root.Table);
        tablePlan.BindingsInOrder.Should().HaveCount(2);

        AssertReferenceIdentityProjectionBinding(
            tablePlan.BindingsInOrder[0],
            isIdentityComponent: true,
            referenceObjectPath: "$.schoolReference",
            targetResource: new QualifiedResourceName("Ed-Fi", "School"),
            fkColumnOrdinal: 1,
            ("$.schoolReference.schoolId", 2),
            ("$.schoolReference.schoolYear", 3)
        );
        AssertReferenceIdentityProjectionBinding(
            tablePlan.BindingsInOrder[1],
            isIdentityComponent: false,
            referenceObjectPath: "$.calendarReference",
            targetResource: new QualifiedResourceName("Ed-Fi", "Calendar"),
            fkColumnOrdinal: 4,
            ("$.calendarReference.calendarCode", 5)
        );
    }

    [Test]
    public void It_should_accept_valid_reference_identity_projection_binding_coverage_for_multi_binding_tables()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateRootMultiBindingReferenceProjectionResourceModel()
        );

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                readPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should().NotThrow();
    }

    [Test]
    public void It_should_skip_projection_contract_validation_for_non_relational_storage()
    {
        var readPlan = CreateReadPlanWithoutProjectionPlans(
            _pgsqlProjectionReadPlan with
            {
                Model = _pgsqlProjectionReadPlan.Model with
                {
                    StorageKind = ResourceStorageKind.SharedDescriptorTable,
                },
            }
        );

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                readPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should().NotThrow();
    }

    [Test]
    public void It_should_accept_single_document_sql_validation_for_pgsql_and_mssql_read_plans()
    {
        var pgsqlAct = ValidateSingleDocumentSql(_pgsqlProjectionReadPlan, SqlDialect.Pgsql);
        var mssqlAct = ValidateSingleDocumentSql(_mssqlProjectionReadPlan, SqlDialect.Mssql);

        pgsqlAct.Should().NotThrow();
        mssqlAct.Should().NotThrow();
    }

    [Test]
    public void It_should_skip_single_document_sql_validation_for_non_relational_storage()
    {
        var readPlan = _pgsqlProjectionReadPlan with
        {
            Model = _pgsqlProjectionReadPlan.Model with
            {
                StorageKind = ResourceStorageKind.SharedDescriptorTable,
            },
            TablePlansInDependencyOrder = [],
            DescriptorProjectionPlansInOrder = [],
            DocumentReferenceLookup = null,
        };

        var act = ValidateSingleDocumentSql(readPlan, SqlDialect.Pgsql);

        act.Should().NotThrow();
    }

    [Test]
    public void It_should_reject_pgsql_table_read_plans_missing_single_document_sql()
    {
        var readPlan = CreateReadPlanWithTableSingleDocumentSql(_pgsqlProjectionReadPlan, null);

        var act = ValidateSingleDocumentSql(readPlan, SqlDialect.Pgsql);

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "table read plan at index '0' for table 'edfi.StudentProjection' is missing required SelectBySingleDocumentSql for PostgreSQL read plans"
            );
    }

    [Test]
    public void It_should_reject_pgsql_descriptor_projection_plans_missing_single_document_sql()
    {
        var readPlan = CreateReadPlanWithDescriptorProjectionSingleDocumentSql(
            _pgsqlProjectionReadPlan,
            null
        );

        var act = ValidateSingleDocumentSql(readPlan, SqlDialect.Pgsql);

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "descriptor projection plan at index '0' is missing required SelectBySingleDocumentSql for PostgreSQL read plans"
            );
    }

    [Test]
    public void It_should_reject_pgsql_document_reference_lookup_plans_missing_single_document_sql()
    {
        var readPlan = CreateReadPlanWithDocumentReferenceLookupSingleDocumentSql(
            _pgsqlProjectionReadPlan,
            null
        );

        var act = ValidateSingleDocumentSql(readPlan, SqlDialect.Pgsql);

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "document-reference lookup plan is missing required SelectBySingleDocumentSql for PostgreSQL read plans"
            );
    }

    [Test]
    public void It_should_reject_mssql_table_read_plans_missing_single_document_sql()
    {
        var readPlan = CreateReadPlanWithTableSingleDocumentSql(_mssqlProjectionReadPlan, null);

        var act = ValidateSingleDocumentSql(readPlan, SqlDialect.Mssql);

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "table read plan at index '0' for table 'edfi.StudentProjection' is missing required SelectBySingleDocumentSql for SQL Server read plans"
            );
    }

    [Test]
    public void It_should_reject_mssql_descriptor_projection_plans_missing_single_document_sql()
    {
        var readPlan = CreateReadPlanWithDescriptorProjectionSingleDocumentSql(
            _mssqlProjectionReadPlan,
            null
        );

        var act = ValidateSingleDocumentSql(readPlan, SqlDialect.Mssql);

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "descriptor projection plan at index '0' is missing required SelectBySingleDocumentSql for SQL Server read plans"
            );
    }

    [Test]
    public void It_should_reject_mssql_document_reference_lookup_plans_missing_single_document_sql()
    {
        var readPlan = CreateReadPlanWithDocumentReferenceLookupSingleDocumentSql(
            _mssqlProjectionReadPlan,
            null
        );

        var act = ValidateSingleDocumentSql(readPlan, SqlDialect.Mssql);

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "document-reference lookup plan is missing required SelectBySingleDocumentSql for SQL Server read plans"
            );
    }

    [Test]
    public void It_should_reject_table_read_plans_carrying_single_document_sql_for_a_dialect_without_support()
    {
        var readPlan = CreateReadPlanWithTableSingleDocumentSql(_mssqlProjectionReadPlan, "SELECT 1;");

        var act = ValidateSingleDocumentSql(readPlan, DialectWithoutSingleDocumentHydration());

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "table read plan at index '0' for table 'edfi.StudentProjection' has unexpected SelectBySingleDocumentSql for SQL Server read plans"
            );
    }

    [Test]
    public void It_should_reject_descriptor_projection_plans_carrying_single_document_sql_for_a_dialect_without_support()
    {
        var readPlan = CreateReadPlanWithDescriptorProjectionSingleDocumentSql(
            CreateReadPlanWithoutTableSingleDocumentSql(_mssqlProjectionReadPlan),
            "SELECT 1;"
        );

        var act = ValidateSingleDocumentSql(readPlan, DialectWithoutSingleDocumentHydration());

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "descriptor projection plan at index '0' has unexpected SelectBySingleDocumentSql for SQL Server read plans"
            );
    }

    [Test]
    public void It_should_reject_document_reference_lookup_plans_carrying_single_document_sql_for_a_dialect_without_support()
    {
        var readPlan = CreateReadPlanWithDocumentReferenceLookupSingleDocumentSql(
            CreateReadPlanWithoutTableOrDescriptorSingleDocumentSql(_mssqlProjectionReadPlan),
            "SELECT 1;"
        );

        var act = ValidateSingleDocumentSql(readPlan, DialectWithoutSingleDocumentHydration());

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "document-reference lookup plan has unexpected SelectBySingleDocumentSql for SQL Server read plans"
            );
    }

    [Test]
    public void It_should_reject_missing_reference_identity_projection_plans_when_document_reference_bindings_are_present()
    {
        var readPlan = CreateReadPlanWithoutReferenceIdentityProjectionPlans(_pgsqlProjectionReadPlan);

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                readPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "DocumentReferenceBindings are present while ReferenceIdentityProjectionPlansInDependencyOrder is empty"
            );
    }

    [Test]
    public void It_should_reject_missing_descriptor_projection_plans_when_descriptor_edge_sources_are_present()
    {
        var readPlan = CreateReadPlanWithoutDescriptorProjectionPlans(_pgsqlProjectionReadPlan);

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                readPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("DescriptorEdgeSources are present while DescriptorProjectionPlansInOrder is empty");
    }

    [Test]
    public void It_should_reject_missing_projection_plan_sets_when_reference_and_descriptor_metadata_are_present()
    {
        var readPlan = CreateReadPlanWithoutProjectionPlans(_pgsqlProjectionReadPlan);

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                readPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "DocumentReferenceBindings are present while ReferenceIdentityProjectionPlansInDependencyOrder is empty, and DescriptorEdgeSources are present while DescriptorProjectionPlansInOrder is empty"
            );
    }

    [Test]
    public void It_should_reject_reference_identity_projection_plans_when_document_reference_bindings_are_absent()
    {
        var readPlan = CreateReadPlanWithUnexpectedReferenceIdentityProjectionPlans(
            _pgsqlRootOnlyReadPlan,
            _pgsqlProjectionReadPlan
        );

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                readPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "DocumentReferenceBindings are absent while ReferenceIdentityProjectionPlansInDependencyOrder is populated"
            );
    }

    [Test]
    public void It_should_reject_descriptor_projection_plans_when_descriptor_edge_sources_are_absent()
    {
        var readPlan = CreateReadPlanWithUnexpectedDescriptorProjectionPlans(
            _pgsqlRootOnlyReadPlan,
            _pgsqlProjectionReadPlan
        );

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                readPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "DescriptorEdgeSources are absent while DescriptorProjectionPlansInOrder is populated"
            );
    }

    [Test]
    public void It_should_reject_reference_identity_projection_binding_duplicates_that_omit_another_modeled_binding()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateRootMultiBindingReferenceProjectionResourceModel()
        );
        var duplicatedReadPlan = CreateReadPlanWithDuplicatedReferenceProjectionBinding(
            readPlan,
            sourceIndex: 0,
            targetIndex: 1
        );

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                duplicatedReadPlan,
                reason => new InvalidOperationException(reason)
            );

        var exception = act.Should().Throw<InvalidOperationException>().Which;
        exception.Message.Should().Contain("reference identity projection binding at index '1'");
        exception.Message.Should().Contain("$.schoolReference");
        exception.Message.Should().Contain("$.calendarReference");
    }

    [Test]
    public void It_should_reject_reference_identity_projection_binding_order_that_differs_from_document_reference_bindings()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateRootMultiBindingReferenceProjectionResourceModel()
        );
        var reorderedReadPlan = CreateReadPlanWithSwappedReferenceProjectionBindings(readPlan);

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                reorderedReadPlan,
                reason => new InvalidOperationException(reason)
            );

        var exception = act.Should().Throw<InvalidOperationException>().Which;
        exception.Message.Should().Contain("reference identity projection binding at index '0'");
        exception.Message.Should().Contain("$.calendarReference");
        exception.Message.Should().Contain("$.schoolReference");
    }

    [Test]
    public void It_should_reject_extra_reference_identity_projection_table_plans_with_a_deterministic_validator_error()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateInterleavedReferenceProjectionResourceModel(rootBindingFirst: false)
        );
        var mutatedReadPlan = CreateReadPlanWithAppendedReferenceProjectionTablePlan(
            readPlan,
            sourceIndex: 1
        );

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                mutatedReadPlan,
                reason => new InvalidOperationException(reason)
            );

        var exception = act.Should().Throw<InvalidOperationException>().Which;
        exception
            .Message.Should()
            .Contain("reference identity projection includes extra table plan at index '2'");
        exception.Message.Should().Contain("edfi.StudentAddressReferenceGrouping");
        exception
            .Message.Should()
            .Contain("authoritative DocumentReferenceBindings only require '2' projection table plan(s)");
    }

    [Test]
    public void It_should_group_reference_identity_projection_bindings_by_dependency_order_subset_when_bindings_are_interleaved()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateInterleavedReferenceProjectionResourceModel(rootBindingFirst: false)
        );

        readPlan
            .ReferenceIdentityProjectionPlansInDependencyOrder.Select(static plan => plan.Table)
            .Should()
            .Equal(
                readPlan.Model.TablesInDependencyOrder[0].Table,
                readPlan.Model.TablesInDependencyOrder[1].Table
            );

        var rootTablePlan = readPlan.ReferenceIdentityProjectionPlansInDependencyOrder[0];
        rootTablePlan.BindingsInOrder.Should().ContainSingle();

        AssertReferenceIdentityProjectionBinding(
            rootTablePlan.BindingsInOrder[0],
            isIdentityComponent: true,
            referenceObjectPath: "$.schoolReference",
            targetResource: new QualifiedResourceName("Ed-Fi", "School"),
            fkColumnOrdinal: 1,
            ("$.schoolReference.schoolId", 2)
        );

        var childTablePlan = readPlan.ReferenceIdentityProjectionPlansInDependencyOrder[1];
        childTablePlan.BindingsInOrder.Should().HaveCount(2);

        AssertReferenceIdentityProjectionBinding(
            childTablePlan.BindingsInOrder[0],
            isIdentityComponent: false,
            referenceObjectPath: "$.addresses[*].calendarReference",
            targetResource: new QualifiedResourceName("Ed-Fi", "Calendar"),
            fkColumnOrdinal: 2,
            ("$.addresses[*].calendarReference.calendarCode", 3)
        );
        AssertReferenceIdentityProjectionBinding(
            childTablePlan.BindingsInOrder[1],
            isIdentityComponent: false,
            referenceObjectPath: "$.addresses[*].sessionReference",
            targetResource: new QualifiedResourceName("Ed-Fi", "Session"),
            fkColumnOrdinal: 4,
            ("$.addresses[*].sessionReference.sessionName", 5)
        );
    }

    [Test]
    public void It_should_compile_identical_multi_table_reference_projection_plans_across_repeated_compilation_and_cross_table_binding_interleavings()
    {
        var compiler = new ReadPlanCompiler(SqlDialect.Pgsql);

        var first = compiler.Compile(CreateInterleavedReferenceProjectionResourceModel(false));
        var second = compiler.Compile(CreateInterleavedReferenceProjectionResourceModel(false));
        var permuted = compiler.Compile(CreateInterleavedReferenceProjectionResourceModel(true));

        var firstFingerprint = CreateReadPlanFingerprint(first);
        var secondFingerprint = CreateReadPlanFingerprint(second);
        var permutedFingerprint = CreateReadPlanFingerprint(permuted);

        secondFingerprint.Should().Be(firstFingerprint);
        permutedFingerprint.Should().Be(firstFingerprint);
    }

    [Test]
    public void It_should_compile_key_unified_reference_identity_projection_bindings_against_unified_alias_column_ordinals()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateKeyUnifiedReferenceProjectionResourceModel()
        );

        readPlan.ReferenceIdentityProjectionPlansInDependencyOrder.Should().ContainSingle();

        var tablePlan = readPlan.ReferenceIdentityProjectionPlansInDependencyOrder.Single();
        tablePlan.BindingsInOrder.Should().ContainSingle();

        var binding = tablePlan.BindingsInOrder.Single();

        AssertReferenceIdentityProjectionBinding(
            binding,
            isIdentityComponent: true,
            referenceObjectPath: "$.schoolReference",
            targetResource: new QualifiedResourceName("Ed-Fi", "School"),
            fkColumnOrdinal: 3,
            ("$.schoolReference.localSchoolYear", 5),
            ("$.schoolReference.schoolYear", 4)
        );

        var tableColumns = readPlan.TablePlansInDependencyOrder.Single().TableModel.Columns;
        tableColumns[binding.FkColumnOrdinal].ColumnName.Should().Be(new DbColumnName("School_DocumentId"));
        tableColumns[binding.FkColumnOrdinal].Kind.Should().Be(ColumnKind.DocumentFk);
        tableColumns[binding.FkColumnOrdinal].Storage.Should().BeOfType<ColumnStorage.Stored>();
        tableColumns[binding.IdentityFieldOrdinalsInOrder[0].ColumnOrdinal]
            .ColumnName.Should()
            .Be(new DbColumnName("SchoolYearSecondary"));
        tableColumns[binding.IdentityFieldOrdinalsInOrder[0].ColumnOrdinal]
            .Storage.Should()
            .Be(
                new ColumnStorage.UnifiedAlias(
                    CanonicalColumn: new DbColumnName("SchoolYearCanonical"),
                    PresenceColumn: new DbColumnName("School_DocumentId")
                )
            );
        tableColumns[binding.IdentityFieldOrdinalsInOrder[1].ColumnOrdinal]
            .ColumnName.Should()
            .Be(new DbColumnName("SchoolYearPrimary"));
        tableColumns[binding.IdentityFieldOrdinalsInOrder[1].ColumnOrdinal]
            .Storage.Should()
            .Be(
                new ColumnStorage.UnifiedAlias(
                    CanonicalColumn: new DbColumnName("SchoolYearCanonical"),
                    PresenceColumn: new DbColumnName("School_DocumentId")
                )
            );
    }

    [Test]
    public void It_should_reject_single_member_key_unified_reference_identity_projection_fields_when_alias_presence_gate_does_not_match_the_reference_fk()
    {
        var act = () =>
            new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
                CreateKeyUnifiedReferenceProjectionResourceModelWithNonFkPresenceGate()
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot compile reference identity projection plan for 'edfi.Student': reference identity projection binding '$.schoolReference' on table 'edfi.Student' grouped logical field '$.schoolReference.localSchoolYear' resolves alias presence column 'SchoolIdAlternate_Present', but owning reference FK column is 'School_DocumentId'."
            );
    }

    [Test]
    public void It_should_reject_grouped_reference_identity_projection_fields_when_unified_alias_resolution_is_transitive()
    {
        var act = () =>
            new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
                CreateGroupedReferenceProjectionResourceModelWithTransitiveUnifiedAlias()
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot compile reference identity projection plan for 'edfi.StudentGroupedReferenceProjection': reference identity projection binding '$.schoolReference' on table 'edfi.StudentGroupedReferenceProjection' grouped logical field '$.schoolReference.schoolId' member column 'School_RefSchoolIdSecondary' resolves to canonical alias column 'School_RefSchoolIdPrimary'. Transitive UnifiedAlias resolution is not supported for alias column 'School_RefSchoolIdSecondary' -> 'School_RefSchoolIdPrimary'."
            );
    }

    [Test]
    public void It_should_compile_grouped_reference_identity_projection_fields_once_per_logical_reference_path()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateGroupedReferenceProjectionResourceModel()
        );

        readPlan.ReferenceIdentityProjectionPlansInDependencyOrder.Should().ContainSingle();

        var binding = readPlan
            .ReferenceIdentityProjectionPlansInDependencyOrder.Single()
            .BindingsInOrder.Single();

        AssertReferenceIdentityProjectionBinding(
            binding,
            isIdentityComponent: true,
            referenceObjectPath: "$.schoolReference",
            targetResource: new QualifiedResourceName("Ed-Fi", "School"),
            fkColumnOrdinal: 1,
            ("$.schoolReference.schoolId", 3),
            ("$.schoolReference.schoolYear", 4)
        );
    }

    [Test]
    public void It_should_fail_fast_when_document_reference_binding_has_no_identity_bindings()
    {
        var act = () =>
            new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
                CreateProjectionMetadataResourceModelWithNoIdentityBindings()
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot compile reference identity projection plan for 'edfi.StudentProjection': reference identity projection binding '$.schoolReference' on table 'edfi.StudentProjection' does not contain any identity bindings."
            );
    }

    [Test]
    public void It_should_reject_grouped_reference_identity_projection_fields_when_duplicate_members_use_conflicting_presence_gates()
    {
        var act = () =>
            new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
                CreateGroupedReferenceProjectionResourceModelWithConflictingPresenceGates()
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot compile reference identity projection plan for 'edfi.StudentGroupedReferenceProjection': reference identity projection binding '$.schoolReference' on table 'edfi.StudentGroupedReferenceProjection' grouped logical field '$.schoolReference.schoolId' resolves to multiple presence columns: 'School_RefSchoolIdSecondary' -> 'School_DocumentId', 'School_RefSchoolIdPrimary' -> 'SchoolIdAlternate_Present'."
            );
    }

    [Test]
    public void It_should_reject_grouped_reference_identity_projection_fields_when_alias_presence_gate_does_not_match_the_reference_fk()
    {
        var act = () =>
            new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
                CreateGroupedReferenceProjectionResourceModelWithNonFkPresenceGate()
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot compile reference identity projection plan for 'edfi.StudentGroupedReferenceProjection': reference identity projection binding '$.schoolReference' on table 'edfi.StudentGroupedReferenceProjection' grouped logical field '$.schoolReference.schoolId' resolves alias presence column 'SchoolIdAlternate_Present', but owning reference FK column is 'School_DocumentId'."
            );
    }

    [Test]
    public void It_should_reject_reference_identity_projection_bindings_that_duplicate_a_grouped_logical_field()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateGroupedReferenceProjectionResourceModel()
        );
        var mutatedReadPlan = CreateReadPlanWithDuplicatedReferenceProjectionField(
            readPlan,
            sourceIndex: 0,
            targetIndex: 1
        );

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                mutatedReadPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "reference identity projection binding '$.schoolReference' on table 'edfi.StudentGroupedReferenceProjection' contains duplicate logical field '$.schoolReference.schoolId'"
            );
    }

    [Test]
    public void It_should_reject_reference_identity_projection_bindings_that_omit_a_grouped_logical_field()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateGroupedReferenceProjectionResourceModel()
        );
        var mutatedReadPlan = CreateReadPlanWithOmittedReferenceProjectionField(
            readPlan,
            omittedFieldIndex: 1
        );

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                mutatedReadPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "reference identity projection binding '$.schoolReference' on table 'edfi.StudentGroupedReferenceProjection' field count '1' does not match authoritative grouped logical field count '2' for ordered logical fields ['$.schoolReference.schoolId', '$.schoolReference.schoolYear']; compiled order was ['$.schoolReference.schoolId']; missing logical field(s): '$.schoolReference.schoolYear'; unexpected logical field(s): <none>"
            );
    }

    [Test]
    public void It_should_reject_reference_identity_projection_bindings_that_reorder_grouped_logical_fields()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateGroupedReferenceProjectionResourceModel()
        );
        var mutatedReadPlan = CreateReadPlanWithSwappedReferenceProjectionFields(readPlan);

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                mutatedReadPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "reference identity projection field at index '0' for reference '$.schoolReference' on table 'edfi.StudentGroupedReferenceProjection' has ReferenceJsonPath '$.schoolReference.schoolYear', but grouped model binding requires '$.schoolReference.schoolId'"
            );
    }

    [Test]
    public void It_should_populate_reference_identity_field_scalar_types_from_the_hydration_columns()
    {
        var tableModelsByTable = _pgsqlProjectionReadPlan.TablePlansInDependencyOrder.ToDictionary(
            static tablePlan => tablePlan.TableModel.Table,
            static tablePlan => tablePlan.TableModel
        );

        var fieldOrdinalsWithTables = _pgsqlProjectionReadPlan
            .ReferenceIdentityProjectionPlansInDependencyOrder.SelectMany(projectionPlan =>
                projectionPlan.BindingsInOrder.SelectMany(binding =>
                    binding.IdentityFieldOrdinalsInOrder.Select(fieldOrdinal =>
                        (FieldOrdinal: fieldOrdinal, TableModel: tableModelsByTable[projectionPlan.Table])
                    )
                )
            )
            .ToArray();

        fieldOrdinalsWithTables.Should().NotBeEmpty();
        fieldOrdinalsWithTables
            .Should()
            .AllSatisfy(pair =>
                pair.FieldOrdinal.ScalarType.Should()
                    .Be(pair.TableModel.Columns[pair.FieldOrdinal.ColumnOrdinal].ScalarType)
            );
    }

    [Test]
    public void It_should_fail_fast_when_a_projected_reference_identity_column_lacks_a_scalar_type()
    {
        var act = () =>
            new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
                CreateModelWithNullReferenceIdentityColumnScalarType(_projectionResourceModel)
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot compile reference identity projection plan for 'edfi.StudentProjection': grouped reference-identity binding '$.schoolReference.schoolId' for reference '$.schoolReference' representative column 'School_RefSchoolId' does not declare a scalar type."
            );
    }

    [Test]
    public void It_should_reject_a_reference_identity_field_scalar_type_that_differs_from_the_column()
    {
        var mutatedReadPlan = CreateReadPlanWithReferenceProjectionFieldScalarType(
            _pgsqlProjectionReadPlan,
            new RelationalScalarType(ScalarKind.Boolean)
        );

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                mutatedReadPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "reference identity projection field '$.schoolReference.schoolId' at index '0' for reference '$.schoolReference' on table 'edfi.StudentProjection' has ScalarType 'Boolean', but column 'School_RefSchoolId' declares 'Int32'"
            );
    }

    [Test]
    public void It_should_emit_null_DocumentReferenceLookup_when_model_has_no_document_reference_bindings()
    {
        _pgsqlRootOnlyReadPlan.DocumentReferenceLookup.Should().BeNull();
        _mssqlRootOnlyReadPlan.DocumentReferenceLookup.Should().BeNull();
        _pgsqlReadPlan.DocumentReferenceLookup.Should().BeNull();
    }

    [Test]
    public void It_should_emit_DocumentReferenceLookup_result_shape_with_fixed_ordinals()
    {
        _pgsqlProjectionReadPlan
            .DocumentReferenceLookup!.ResultShape.Should()
            .Be(
                new DocumentReferenceLookupResultShape(
                    DocumentIdOrdinal: 0,
                    DocumentUuidOrdinal: 1,
                    ResourceKeyIdOrdinal: 2
                )
            );
    }

    [Test]
    public void It_should_emit_exact_pgsql_DocumentReferenceLookup_sql_for_single_binding_with_SELECT_DISTINCT()
    {
        var lookup = _pgsqlProjectionReadPlan.DocumentReferenceLookup;

        lookup.Should().NotBeNull();
        lookup!
            .SelectByKeysetSql.Should()
            .Be(
                """
                SELECT
                    doc."DocumentId",
                    doc."DocumentUuid",
                    doc."ResourceKeyId"
                FROM
                    (
                        SELECT DISTINCT t0."School_DocumentId" AS "DocumentId"
                        FROM (SELECT u."DocumentId", CASE WHEN CAST(@page_document_ids AS bigint[]) IS NULL THEN NULL ELSE CAST(u."Ordinal" - 1 AS int) END AS "Ordinal" FROM unnest(COALESCE(CAST(@page_document_ids AS bigint[]), CAST(string_to_array(current_setting('dms.page_keyset', true), ',') AS bigint[]))) WITH ORDINALITY AS u("DocumentId", "Ordinal")) k
                        INNER JOIN "edfi"."StudentProjection" t0 ON t0."DocumentId" = k."DocumentId"
                        WHERE t0."School_DocumentId" IS NOT NULL
                    ) p
                INNER JOIN "dms"."Document" doc ON doc."DocumentId" = p."DocumentId"
                ORDER BY
                    doc."DocumentId" ASC
                ;

                """
            );

        lookup.SourcesInOrder.Should().ContainSingle();
        var source = lookup.SourcesInOrder.Single();
        source.Table.Should().Be(_projectionResourceModel.Root.Table);
        source.FkColumn.Value.Should().Be("School_DocumentId");
    }

    [Test]
    public void It_should_emit_exact_pgsql_DocumentReferenceLookup_single_document_sql_for_single_binding_with_SELECT_DISTINCT()
    {
        var lookup = _pgsqlProjectionReadPlan.DocumentReferenceLookup;

        lookup.Should().NotBeNull();
        lookup!
            .SelectBySingleDocumentSql.Should()
            .Be(
                """
                SELECT
                    doc."DocumentId",
                    doc."DocumentUuid",
                    doc."ResourceKeyId"
                FROM
                    (
                        SELECT DISTINCT t0."School_DocumentId" AS "DocumentId"
                        FROM "edfi"."StudentProjection" t0
                        WHERE t0."DocumentId" = @DocumentId
                        AND t0."School_DocumentId" IS NOT NULL
                    ) p
                INNER JOIN "dms"."Document" doc ON doc."DocumentId" = p."DocumentId"
                ORDER BY
                    doc."DocumentId" ASC
                ;

                """
            );
        lookup.SelectBySingleDocumentSql.Should().NotContain("INNER JOIN \"page\"");
    }

    [Test]
    public void It_should_emit_exact_mssql_DocumentReferenceLookup_sql_for_single_binding_with_SELECT_DISTINCT()
    {
        var lookup = _mssqlProjectionReadPlan.DocumentReferenceLookup;

        lookup.Should().NotBeNull();
        lookup!
            .SelectByKeysetSql.Should()
            .Be(
                """
                SELECT
                    doc.[DocumentId],
                    doc.[DocumentUuid],
                    doc.[ResourceKeyId]
                FROM
                    (
                        SELECT DISTINCT t0.[School_DocumentId] AS [DocumentId]
                        FROM [#page] k
                        INNER JOIN [edfi].[StudentProjection] t0 WITH (FORCESEEK) ON t0.[DocumentId] = k.[DocumentId]
                        WHERE t0.[School_DocumentId] IS NOT NULL
                    ) p
                INNER JOIN [dms].[Document] doc ON doc.[DocumentId] = p.[DocumentId]
                ORDER BY
                    doc.[DocumentId] ASC
                OPTION (FORCE ORDER, LOOP JOIN);

                """
            );
    }

    [Test]
    public void It_should_emit_exact_mssql_DocumentReferenceLookup_single_document_sql_for_single_binding_with_SELECT_DISTINCT()
    {
        var lookup = _mssqlProjectionReadPlan.DocumentReferenceLookup;

        lookup.Should().NotBeNull();
        lookup!
            .SelectBySingleDocumentSql.Should()
            .Be(
                """
                SELECT
                    doc.[DocumentId],
                    doc.[DocumentUuid],
                    doc.[ResourceKeyId]
                FROM
                    (
                        SELECT DISTINCT t0.[School_DocumentId] AS [DocumentId]
                        FROM [edfi].[StudentProjection] t0
                        WHERE t0.[DocumentId] = @DocumentId
                        AND t0.[School_DocumentId] IS NOT NULL
                    ) p
                INNER JOIN [dms].[Document] doc ON doc.[DocumentId] = p.[DocumentId]
                ORDER BY
                    doc.[DocumentId] ASC
                ;

                """
            );
    }

    [Test]
    public void It_should_emit_exact_pgsql_DocumentReferenceLookup_sql_for_multiple_bindings_on_one_table_as_a_single_scan()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateRootMultiBindingReferenceProjectionResourceModel()
        );
        var lookup = readPlan.DocumentReferenceLookup;

        lookup.Should().NotBeNull();
        lookup!
            .SelectByKeysetSql.Should()
            .Be(
                """
                SELECT
                    doc."DocumentId",
                    doc."DocumentUuid",
                    doc."ResourceKeyId"
                FROM
                    (
                        SELECT DISTINCT v0."DocumentId"
                        FROM (SELECT u."DocumentId", CASE WHEN CAST(@page_document_ids AS bigint[]) IS NULL THEN NULL ELSE CAST(u."Ordinal" - 1 AS int) END AS "Ordinal" FROM unnest(COALESCE(CAST(@page_document_ids AS bigint[]), CAST(string_to_array(current_setting('dms.page_keyset', true), ',') AS bigint[]))) WITH ORDINALITY AS u("DocumentId", "Ordinal")) k
                        INNER JOIN "edfi"."StudentReferenceProjection" t0 ON t0."DocumentId" = k."DocumentId"
                        CROSS JOIN LATERAL (VALUES (t0."School_DocumentId"), (t0."Calendar_DocumentId")) AS v0("DocumentId")
                        WHERE v0."DocumentId" IS NOT NULL
                    ) p
                INNER JOIN "dms"."Document" doc ON doc."DocumentId" = p."DocumentId"
                ORDER BY
                    doc."DocumentId" ASC
                ;

                """
            );

        lookup.SelectByKeysetSql.Should().NotContain("UNION");
        lookup
            .SourcesInOrder.Select(static source => source.FkColumn.Value)
            .Should()
            .Equal("School_DocumentId", "Calendar_DocumentId");
        lookup
            .SourcesInOrder.Select(static source => source.Table)
            .Should()
            .AllBeEquivalentTo(readPlan.Model.Root.Table);
    }

    [Test]
    public void It_should_emit_exact_mssql_DocumentReferenceLookup_sql_for_multiple_bindings_on_one_table_as_a_single_scan()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Mssql).Compile(
            CreateRootMultiBindingReferenceProjectionResourceModel()
        );
        var lookup = readPlan.DocumentReferenceLookup;

        lookup.Should().NotBeNull();
        lookup!
            .SelectByKeysetSql.Should()
            .Be(
                """
                SELECT
                    doc.[DocumentId],
                    doc.[DocumentUuid],
                    doc.[ResourceKeyId]
                FROM
                    (
                        SELECT DISTINCT v0.[DocumentId]
                        FROM [#page] k
                        INNER JOIN [edfi].[StudentReferenceProjection] t0 WITH (FORCESEEK) ON t0.[DocumentId] = k.[DocumentId]
                        CROSS APPLY (VALUES (t0.[School_DocumentId]), (t0.[Calendar_DocumentId])) AS v0([DocumentId])
                        WHERE v0.[DocumentId] IS NOT NULL
                    ) p
                INNER JOIN [dms].[Document] doc ON doc.[DocumentId] = p.[DocumentId]
                ORDER BY
                    doc.[DocumentId] ASC
                OPTION (FORCE ORDER, LOOP JOIN);

                """
            );
    }

    [Test]
    public void It_should_emit_exact_pgsql_DocumentReferenceLookup_single_document_sql_for_multiple_bindings_on_one_table_as_a_single_scan()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateRootMultiBindingReferenceProjectionResourceModel()
        );
        var lookup = readPlan.DocumentReferenceLookup;

        lookup.Should().NotBeNull();
        lookup!
            .SelectBySingleDocumentSql.Should()
            .Be(
                """
                SELECT
                    doc."DocumentId",
                    doc."DocumentUuid",
                    doc."ResourceKeyId"
                FROM
                    (
                        SELECT DISTINCT v0."DocumentId"
                        FROM "edfi"."StudentReferenceProjection" t0
                        CROSS JOIN LATERAL (VALUES (t0."School_DocumentId"), (t0."Calendar_DocumentId")) AS v0("DocumentId")
                        WHERE t0."DocumentId" = @DocumentId
                        AND v0."DocumentId" IS NOT NULL
                    ) p
                INNER JOIN "dms"."Document" doc ON doc."DocumentId" = p."DocumentId"
                ORDER BY
                    doc."DocumentId" ASC
                ;

                """
            );
        lookup.SelectBySingleDocumentSql.Should().NotContain("INNER JOIN \"page\"");
    }

    /// <summary>
    /// The <c>CROSS APPLY (VALUES ...)</c> single-scan form is what SQL Server emits for any root table
    /// carrying two or more document references, so it needs its own pin rather than riding on the
    /// single-binding case.
    /// </summary>
    [Test]
    public void It_should_emit_exact_mssql_DocumentReferenceLookup_single_document_sql_for_multiple_bindings_on_one_table_as_a_single_scan()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Mssql).Compile(
            CreateRootMultiBindingReferenceProjectionResourceModel()
        );
        var lookup = readPlan.DocumentReferenceLookup;

        lookup.Should().NotBeNull();
        lookup!
            .SelectBySingleDocumentSql.Should()
            .Be(
                """
                SELECT
                    doc.[DocumentId],
                    doc.[DocumentUuid],
                    doc.[ResourceKeyId]
                FROM
                    (
                        SELECT DISTINCT v0.[DocumentId]
                        FROM [edfi].[StudentReferenceProjection] t0
                        CROSS APPLY (VALUES (t0.[School_DocumentId]), (t0.[Calendar_DocumentId])) AS v0([DocumentId])
                        WHERE t0.[DocumentId] = @DocumentId
                        AND v0.[DocumentId] IS NOT NULL
                    ) p
                INNER JOIN [dms].[Document] doc ON doc.[DocumentId] = p.[DocumentId]
                ORDER BY
                    doc.[DocumentId] ASC
                ;

                """
            );
    }

    [TestCase(SqlDialect.Pgsql)]
    [TestCase(SqlDialect.Mssql)]
    public void It_should_join_DocumentReferenceLookup_keysets_through_explicit_root_locators_for_stable_key_tables(
        SqlDialect dialect
    )
    {
        var model = CreateStableKeyDocumentReferenceLookupResourceModel(dialect);
        var readPlan = new ReadPlanCompiler(dialect).Compile(model);
        var lookup = readPlan.DocumentReferenceLookup;
        var rootTable = readPlan.Model.Root;
        var collectionTable = readPlan.Model.TablesInDependencyOrder.Single(table =>
            table.JsonScope.Canonical == "$.addresses[*]"
        );
        var alignedExtensionTable = readPlan.Model.TablesInDependencyOrder.Single(table =>
            table.JsonScope.Canonical == "$._ext.sample.addresses[*]._ext.sample"
        );

        lookup.Should().NotBeNull();
        lookup!
            .SourcesInOrder.Select(static source => source.Table)
            .Should()
            .Equal(rootTable.Table, alignedExtensionTable.Table, collectionTable.Table);
        lookup
            .SourcesInOrder.Select(static source => source.FkColumn.Value)
            .Should()
            .Equal("LocalEducationAgency_DocumentId", "Bus_DocumentId", "County_DocumentId");

        AssertDocumentReferenceLookupKeysetJoinUsesExpectedRootLocator(
            lookup.SelectByKeysetSql,
            dialect,
            sourceIndex: 0,
            tableModel: rootTable
        );
        AssertDocumentReferenceLookupKeysetJoinUsesExpectedRootLocator(
            lookup.SelectByKeysetSql,
            dialect,
            sourceIndex: 1,
            tableModel: alignedExtensionTable
        );
        AssertDocumentReferenceLookupKeysetJoinUsesExpectedRootLocator(
            lookup.SelectByKeysetSql,
            dialect,
            sourceIndex: 2,
            tableModel: collectionTable
        );

        lookup.SelectBySingleDocumentSql.Should().NotBeNull();
        lookup.SelectBySingleDocumentSql.Should().NotContain(BatchPageJoinToken(dialect));
        AssertDocumentReferenceLookupSingleDocumentWhereUsesExpectedRootLocator(
            lookup.SelectBySingleDocumentSql!,
            dialect,
            sourceIndex: 0,
            tableModel: rootTable
        );
        AssertDocumentReferenceLookupSingleDocumentWhereUsesExpectedRootLocator(
            lookup.SelectBySingleDocumentSql!,
            dialect,
            sourceIndex: 1,
            tableModel: alignedExtensionTable
        );
        AssertDocumentReferenceLookupSingleDocumentWhereUsesExpectedRootLocator(
            lookup.SelectBySingleDocumentSql!,
            dialect,
            sourceIndex: 2,
            tableModel: collectionTable
        );
    }

    [Test]
    public void It_should_throw_when_compiled_DocumentReferenceLookup_source_FK_column_kind_is_not_DocumentFk()
    {
        // Start with a valid compiled plan, then mutate the lookup's SourcesInOrder so it
        // references a Scalar-kind column (School_RefSchoolId) instead of the actual
        // DocumentFk (School_DocumentId). Upstream reference-projection validation still
        // passes because the model's DocumentReferenceBinding is left untouched, so the
        // mismatch only surfaces in the new lookup-plan validation path.
        var validReadPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateProjectionMetadataResourceModel()
        );
        var mutatedReadPlan = validReadPlan with
        {
            DocumentReferenceLookup = validReadPlan.DocumentReferenceLookup! with
            {
                SourcesInOrder =
                [
                    new DocumentReferenceLookupSource(
                        Table: _projectionResourceModel.Root.Table,
                        FkColumn: new DbColumnName("School_RefSchoolId")
                    ),
                ],
            },
        };

        Action act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                mutatedReadPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "*document-reference lookup plan source at index '0'*FK column 'School_RefSchoolId' has kind 'Scalar'*Expected 'DocumentFk'*"
            );
    }

    [Test]
    public void It_should_reject_DocumentReferenceLookup_when_SourcesInOrder_is_missing_a_binding_required_source()
    {
        // Compile a valid two-binding plan (School + Calendar), then drop the Calendar
        // source from SourcesInOrder while leaving the model's DocumentReferenceBindings
        // untouched. Per-source validation still passes for the surviving School entry,
        // so the gap surfaces only via the coverage check.
        var validReadPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateRootMultiBindingReferenceProjectionResourceModel()
        );
        var schoolSource = validReadPlan.DocumentReferenceLookup!.SourcesInOrder.Single(source =>
            source.FkColumn.Value == "School_DocumentId"
        );
        var mutatedReadPlan = validReadPlan with
        {
            DocumentReferenceLookup = validReadPlan.DocumentReferenceLookup! with
            {
                SourcesInOrder = [schoolSource],
            },
        };

        Action act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                mutatedReadPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "*document-reference lookup plan is missing authoritative source for table*FK column 'Calendar_DocumentId'*"
            );
    }

    [Test]
    public void It_should_reject_DocumentReferenceLookup_when_SourcesInOrder_contains_a_source_not_backed_by_any_binding()
    {
        // Compile a valid single-binding plan (School), then append a second source
        // (Calendar_DocumentId) that has no corresponding DocumentReferenceBinding in
        // the model. The strayed source is still a valid DocumentFk column, so per-
        // source kind validation passes; the bindings-coverage check is the only path
        // that flags it.
        var unboundFkModel = CreateProjectionMetadataResourceModelWithUnboundDocumentFkColumn();
        var validReadPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(unboundFkModel);
        var schoolSource = validReadPlan.DocumentReferenceLookup!.SourcesInOrder.Single();
        var mutatedReadPlan = validReadPlan with
        {
            DocumentReferenceLookup = validReadPlan.DocumentReferenceLookup! with
            {
                SourcesInOrder =
                [
                    schoolSource,
                    new DocumentReferenceLookupSource(
                        Table: unboundFkModel.Root.Table,
                        FkColumn: new DbColumnName("Calendar_DocumentId")
                    ),
                ],
            },
        };

        Action act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                mutatedReadPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "*document-reference lookup plan source at index '1'*FK column 'Calendar_DocumentId' does not correspond to any authoritative DocumentReferenceBinding*"
            );
    }

    [Test]
    public void It_should_reject_DocumentReferenceLookup_when_SourcesInOrder_dependency_order_is_swapped()
    {
        // Compile a valid two-binding plan (School first, Calendar second per the
        // compiler's TableDependencyOrdinal+FkColumnOrdinal sort), then swap the two
        // entries. Each entry still corresponds to an authoritative binding and per-
        // source validation passes, so the order mismatch surfaces only via the
        // ordering check against the bindings-derived expected sequence.
        var validReadPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateRootMultiBindingReferenceProjectionResourceModel()
        );
        var orderedSources = validReadPlan.DocumentReferenceLookup!.SourcesInOrder;
        orderedSources.Length.Should().Be(2);
        var mutatedReadPlan = validReadPlan with
        {
            DocumentReferenceLookup = validReadPlan.DocumentReferenceLookup! with
            {
                SourcesInOrder = [orderedSources[1], orderedSources[0]],
            },
        };

        Action act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                mutatedReadPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "*document-reference lookup plan source at index '0' targets table*FK column 'Calendar_DocumentId'*authoritative dependency-order requires table*FK column 'School_DocumentId'*"
            );
    }

    [Test]
    public void It_should_reject_null_DocumentReferenceLookup_when_document_reference_bindings_are_present()
    {
        var mutatedReadPlan = _pgsqlProjectionReadPlan with { DocumentReferenceLookup = null };

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                mutatedReadPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("DocumentReferenceBindings are present while DocumentReferenceLookup is null");
    }

    [Test]
    public void It_should_reject_populated_DocumentReferenceLookup_when_document_reference_bindings_are_absent()
    {
        var mutatedReadPlan = _pgsqlRootOnlyReadPlan with
        {
            DocumentReferenceLookup = _pgsqlProjectionReadPlan.DocumentReferenceLookup,
        };

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                mutatedReadPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("DocumentReferenceBindings are absent while DocumentReferenceLookup is populated");
    }

    [Test]
    public void It_should_reject_DocumentReferenceLookup_result_shape_that_changes_fixed_ordinals()
    {
        var mutatedReadPlan = _pgsqlProjectionReadPlan with
        {
            DocumentReferenceLookup = _pgsqlProjectionReadPlan.DocumentReferenceLookup! with
            {
                ResultShape = new DocumentReferenceLookupResultShape(
                    DocumentIdOrdinal: 0,
                    DocumentUuidOrdinal: 2,
                    ResourceKeyIdOrdinal: 1
                ),
            },
        };

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                mutatedReadPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "document-reference lookup plan result shape must expose DocumentId at ordinal '0', DocumentUuid at ordinal '1', and ResourceKeyId at ordinal '2', but was DocumentId='0', DocumentUuid='2', ResourceKeyId='1'"
            );
    }

    [Test]
    public void It_should_reject_populated_DocumentReferenceLookup_with_empty_sources()
    {
        var mutatedReadPlan = _pgsqlProjectionReadPlan with
        {
            DocumentReferenceLookup = _pgsqlProjectionReadPlan.DocumentReferenceLookup! with
            {
                SourcesInOrder = [],
            },
        };

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                mutatedReadPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("document-reference lookup plan must contain at least one source when populated");
    }

    [Test]
    public void It_should_reject_DocumentReferenceLookup_sources_that_duplicate_table_and_FK_column()
    {
        var source = _pgsqlProjectionReadPlan.DocumentReferenceLookup!.SourcesInOrder.Single();
        var mutatedReadPlan = _pgsqlProjectionReadPlan with
        {
            DocumentReferenceLookup = _pgsqlProjectionReadPlan.DocumentReferenceLookup! with
            {
                SourcesInOrder = [source, source],
            },
        };

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                mutatedReadPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "document-reference lookup plan source at index '1' duplicates table 'edfi.StudentProjection' FK column 'School_DocumentId'"
            );
    }

    [Test]
    public void It_should_reject_DocumentReferenceLookup_sources_that_reference_missing_hydration_tables()
    {
        var source = _pgsqlProjectionReadPlan.DocumentReferenceLookup!.SourcesInOrder.Single();
        var mutatedReadPlan = _pgsqlProjectionReadPlan with
        {
            DocumentReferenceLookup = _pgsqlProjectionReadPlan.DocumentReferenceLookup! with
            {
                SourcesInOrder =
                [
                    source with
                    {
                        Table = new DbTableName(new DbSchemaName("edfi"), "MissingStudentProjection"),
                    },
                ],
            },
        };

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                mutatedReadPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "document-reference lookup plan source at index '0' references table 'edfi.MissingStudentProjection' that is not present in compiled table plans"
            );
    }

    [Test]
    public void It_should_reject_DocumentReferenceLookup_sources_that_reference_missing_FK_columns()
    {
        var source = _pgsqlProjectionReadPlan.DocumentReferenceLookup!.SourcesInOrder.Single();
        var mutatedReadPlan = _pgsqlProjectionReadPlan with
        {
            DocumentReferenceLookup = _pgsqlProjectionReadPlan.DocumentReferenceLookup! with
            {
                SourcesInOrder = [source with { FkColumn = new DbColumnName("Missing_DocumentId") }],
            },
        };

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                mutatedReadPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "document-reference lookup plan source at index '0' on table 'edfi.StudentProjection' references FK column 'Missing_DocumentId' that does not exist in table columns"
            );
    }

    [Test]
    public void It_should_emit_exact_pgsql_DescriptorProjection_sql_for_projection_metadata_resources()
    {
        AssertDescriptorProjectionPlan(
            _pgsqlProjectionReadPlan,
            """
            SELECT
                p."DescriptorId",
                d."Namespace" || '#' || d."CodeValue" AS "Uri"
            FROM
                (
                    SELECT DISTINCT t0."AcademicSubjectDescriptorId" AS "DescriptorId"
                    FROM (SELECT u."DocumentId", CASE WHEN CAST(@page_document_ids AS bigint[]) IS NULL THEN NULL ELSE CAST(u."Ordinal" - 1 AS int) END AS "Ordinal" FROM unnest(COALESCE(CAST(@page_document_ids AS bigint[]), CAST(string_to_array(current_setting('dms.page_keyset', true), ',') AS bigint[]))) WITH ORDINALITY AS u("DocumentId", "Ordinal")) k
                    INNER JOIN "edfi"."StudentProjection" t0 ON t0."DocumentId" = k."DocumentId"
                    WHERE t0."AcademicSubjectDescriptorId" IS NOT NULL
                ) p
            INNER JOIN "dms"."Descriptor" d ON d."DescriptorId" = p."DescriptorId"
            ORDER BY
                p."DescriptorId" ASC
            ;

            """
        );
    }

    [Test]
    public void It_should_emit_exact_pgsql_DescriptorProjection_single_document_sql_for_projection_metadata_resources()
    {
        var descriptorPlan = _pgsqlProjectionReadPlan.DescriptorProjectionPlansInOrder.Single();

        descriptorPlan
            .SelectBySingleDocumentSql.Should()
            .Be(
                """
                SELECT
                    p."DescriptorId",
                    d."Namespace" || '#' || d."CodeValue" AS "Uri"
                FROM
                    (
                        SELECT DISTINCT t0."AcademicSubjectDescriptorId" AS "DescriptorId"
                        FROM "edfi"."StudentProjection" t0
                        WHERE t0."DocumentId" = @DocumentId
                        AND t0."AcademicSubjectDescriptorId" IS NOT NULL
                    ) p
                INNER JOIN "dms"."Descriptor" d ON d."DescriptorId" = p."DescriptorId"
                ORDER BY
                    p."DescriptorId" ASC
                ;

                """
            );
    }

    [Test]
    public void It_should_emit_exact_mssql_DescriptorProjection_sql_for_projection_metadata_resources()
    {
        AssertDescriptorProjectionPlan(
            _mssqlProjectionReadPlan,
            """
            SELECT
                p.[DescriptorId],
                d.[Namespace] + N'#' + d.[CodeValue] AS [Uri]
            FROM
                (
                    SELECT DISTINCT t0.[AcademicSubjectDescriptorId] AS [DescriptorId]
                    FROM [#page] k
                    INNER JOIN [edfi].[StudentProjection] t0 WITH (FORCESEEK) ON t0.[DocumentId] = k.[DocumentId]
                    WHERE t0.[AcademicSubjectDescriptorId] IS NOT NULL
                ) p
            INNER JOIN [dms].[Descriptor] d ON d.[DescriptorId] = p.[DescriptorId]
            ORDER BY
                p.[DescriptorId] ASC
            OPTION (FORCE ORDER, LOOP JOIN);

            """
        );
    }

    [Test]
    public void It_should_emit_exact_mssql_DescriptorProjection_single_document_sql_for_projection_metadata_resources()
    {
        var descriptorPlan = _mssqlProjectionReadPlan.DescriptorProjectionPlansInOrder.Single();

        descriptorPlan
            .SelectBySingleDocumentSql.Should()
            .Be(
                """
                SELECT
                    p.[DescriptorId],
                    d.[Namespace] + N'#' + d.[CodeValue] AS [Uri]
                FROM
                    (
                        SELECT DISTINCT t0.[AcademicSubjectDescriptorId] AS [DescriptorId]
                        FROM [edfi].[StudentProjection] t0
                        WHERE t0.[DocumentId] = @DocumentId
                        AND t0.[AcademicSubjectDescriptorId] IS NOT NULL
                    ) p
                INNER JOIN [dms].[Descriptor] d ON d.[DescriptorId] = p.[DescriptorId]
                ORDER BY
                    p.[DescriptorId] ASC
                ;

                """
            );
    }

    [Test]
    public void It_should_preserve_all_logical_DescriptorProjection_sources_in_order_while_deduplicating_pgsql_sql_inputs_by_storage_column()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateKeyUnifiedDescriptorProjectionResourceModel()
        );

        AssertKeyUnifiedDescriptorProjectionPlan(
            readPlan,
            """
            SELECT
                p."DescriptorId",
                d."Namespace" || '#' || d."CodeValue" AS "Uri"
            FROM
                (
                    SELECT DISTINCT t0."SchoolYearTypeDescriptorIdCanonical" AS "DescriptorId"
                    FROM (SELECT u."DocumentId", CASE WHEN CAST(@page_document_ids AS bigint[]) IS NULL THEN NULL ELSE CAST(u."Ordinal" - 1 AS int) END AS "Ordinal" FROM unnest(COALESCE(CAST(@page_document_ids AS bigint[]), CAST(string_to_array(current_setting('dms.page_keyset', true), ',') AS bigint[]))) WITH ORDINALITY AS u("DocumentId", "Ordinal")) k
                    INNER JOIN "edfi"."Student" t0 ON t0."DocumentId" = k."DocumentId"
                    WHERE t0."SchoolYearTypeDescriptorIdCanonical" IS NOT NULL
                ) p
            INNER JOIN "dms"."Descriptor" d ON d."DescriptorId" = p."DescriptorId"
            ORDER BY
                p."DescriptorId" ASC
            ;

            """
        );
    }

    [Test]
    public void It_should_preserve_all_logical_DescriptorProjection_sources_in_order_while_deduplicating_mssql_sql_inputs_by_storage_column()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Mssql).Compile(
            CreateKeyUnifiedDescriptorProjectionResourceModel()
        );

        AssertKeyUnifiedDescriptorProjectionPlan(
            readPlan,
            """
            SELECT
                p.[DescriptorId],
                d.[Namespace] + N'#' + d.[CodeValue] AS [Uri]
            FROM
                (
                    SELECT DISTINCT t0.[SchoolYearTypeDescriptorIdCanonical] AS [DescriptorId]
                    FROM [#page] k
                    INNER JOIN [edfi].[Student] t0 WITH (FORCESEEK) ON t0.[DocumentId] = k.[DocumentId]
                    WHERE t0.[SchoolYearTypeDescriptorIdCanonical] IS NOT NULL
                ) p
            INNER JOIN [dms].[Descriptor] d ON d.[DescriptorId] = p.[DescriptorId]
            ORDER BY
                p.[DescriptorId] ASC
            OPTION (FORCE ORDER, LOOP JOIN);

            """
        );
    }

    [Test]
    public void It_should_accept_key_unified_projection_path_columns_while_descriptor_sql_still_deduplicates_by_storage_column()
    {
        var referenceReadPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateKeyUnifiedReferenceProjectionResourceModel()
        );
        var descriptorReadPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateKeyUnifiedDescriptorProjectionResourceModel()
        );

        var binding = referenceReadPlan
            .ReferenceIdentityProjectionPlansInDependencyOrder.Single()
            .BindingsInOrder.Single();

        AssertReferenceIdentityProjectionBinding(
            binding,
            isIdentityComponent: true,
            referenceObjectPath: "$.schoolReference",
            targetResource: new QualifiedResourceName("Ed-Fi", "School"),
            fkColumnOrdinal: 3,
            ("$.schoolReference.localSchoolYear", 5),
            ("$.schoolReference.schoolYear", 4)
        );

        AssertKeyUnifiedDescriptorProjectionPlan(
            descriptorReadPlan,
            """
            SELECT
                p."DescriptorId",
                d."Namespace" || '#' || d."CodeValue" AS "Uri"
            FROM
                (
                    SELECT DISTINCT t0."SchoolYearTypeDescriptorIdCanonical" AS "DescriptorId"
                    FROM (SELECT u."DocumentId", CASE WHEN CAST(@page_document_ids AS bigint[]) IS NULL THEN NULL ELSE CAST(u."Ordinal" - 1 AS int) END AS "Ordinal" FROM unnest(COALESCE(CAST(@page_document_ids AS bigint[]), CAST(string_to_array(current_setting('dms.page_keyset', true), ',') AS bigint[]))) WITH ORDINALITY AS u("DocumentId", "Ordinal")) k
                    INNER JOIN "edfi"."Student" t0 ON t0."DocumentId" = k."DocumentId"
                    WHERE t0."SchoolYearTypeDescriptorIdCanonical" IS NOT NULL
                ) p
            INNER JOIN "dms"."Descriptor" d ON d."DescriptorId" = p."DescriptorId"
            ORDER BY
                p."DescriptorId" ASC
            ;

            """
        );
    }

    [Test]
    public void It_should_order_descriptor_projection_sql_by_table_column_order_when_storage_only_canonical_columns_are_not_hydrated()
    {
        var model = CreateKeyUnifiedDescriptorProjectionResourceModelWithStoredDescriptorSource();
        var descriptorProjectionPlans = CompileDescriptorProjectionPlans(
            model,
            SqlDialect.Pgsql,
            CreateHydrationColumnOrdinalsExcludingStorageOnlyColumns(model.Root)
        );

        descriptorProjectionPlans.Should().ContainSingle();

        var descriptorProjectionPlan = descriptorProjectionPlans.Single();

        descriptorProjectionPlan
            .SelectByKeysetSql.Should()
            .Be(
                """
                SELECT
                    p."DescriptorId",
                    d."Namespace" || '#' || d."CodeValue" AS "Uri"
                FROM
                    (
                        SELECT t0."SchoolYearTypeDescriptorIdCanonical" AS "DescriptorId"
                        FROM (SELECT u."DocumentId", CASE WHEN CAST(@page_document_ids AS bigint[]) IS NULL THEN NULL ELSE CAST(u."Ordinal" - 1 AS int) END AS "Ordinal" FROM unnest(COALESCE(CAST(@page_document_ids AS bigint[]), CAST(string_to_array(current_setting('dms.page_keyset', true), ',') AS bigint[]))) WITH ORDINALITY AS u("DocumentId", "Ordinal")) k
                        INNER JOIN "edfi"."Student" t0 ON t0."DocumentId" = k."DocumentId"
                        WHERE t0."SchoolYearTypeDescriptorIdCanonical" IS NOT NULL
                        UNION
                        SELECT t1."ProgramTypeDescriptorId" AS "DescriptorId"
                        FROM (SELECT u."DocumentId", CASE WHEN CAST(@page_document_ids AS bigint[]) IS NULL THEN NULL ELSE CAST(u."Ordinal" - 1 AS int) END AS "Ordinal" FROM unnest(COALESCE(CAST(@page_document_ids AS bigint[]), CAST(string_to_array(current_setting('dms.page_keyset', true), ',') AS bigint[]))) WITH ORDINALITY AS u("DocumentId", "Ordinal")) k
                        INNER JOIN "edfi"."Student" t1 ON t1."DocumentId" = k."DocumentId"
                        WHERE t1."ProgramTypeDescriptorId" IS NOT NULL
                    ) p
                INNER JOIN "dms"."Descriptor" d ON d."DescriptorId" = p."DescriptorId"
                ORDER BY
                    p."DescriptorId" ASC
                ;

                """
            );
        descriptorProjectionPlan
            .SourcesInOrder.Select(static source => source.DescriptorValuePath.Canonical)
            .Should()
            .Equal(
                "$.localSchoolYearTypeDescriptor",
                "$.schoolYearTypeDescriptor",
                "$.programTypeDescriptor"
            );
        descriptorProjectionPlan
            .SourcesInOrder.Select(static source => source.DescriptorIdColumnOrdinal)
            .Should()
            .Equal(5, 4, 6);
    }

    [Test]
    public void It_should_emit_exact_pgsql_DescriptorProjection_single_document_sql_for_multiple_sources_joined_with_UNION()
    {
        var model = CreateKeyUnifiedDescriptorProjectionResourceModelWithStoredDescriptorSource();
        var descriptorProjectionPlans = CompileDescriptorProjectionPlans(
            model,
            SqlDialect.Pgsql,
            CreateHydrationColumnOrdinalsExcludingStorageOnlyColumns(model.Root)
        );

        descriptorProjectionPlans.Should().ContainSingle();

        descriptorProjectionPlans
            .Single()
            .SelectBySingleDocumentSql.Should()
            .Be(
                """
                SELECT
                    p."DescriptorId",
                    d."Namespace" || '#' || d."CodeValue" AS "Uri"
                FROM
                    (
                        SELECT t0."SchoolYearTypeDescriptorIdCanonical" AS "DescriptorId"
                        FROM "edfi"."Student" t0
                        WHERE t0."DocumentId" = @DocumentId
                        AND t0."SchoolYearTypeDescriptorIdCanonical" IS NOT NULL
                        UNION
                        SELECT t1."ProgramTypeDescriptorId" AS "DescriptorId"
                        FROM "edfi"."Student" t1
                        WHERE t1."DocumentId" = @DocumentId
                        AND t1."ProgramTypeDescriptorId" IS NOT NULL
                    ) p
                INNER JOIN "dms"."Descriptor" d ON d."DescriptorId" = p."DescriptorId"
                ORDER BY
                    p."DescriptorId" ASC
                ;

                """
            );
    }

    [Test]
    public void It_should_emit_exact_mssql_DescriptorProjection_sql_for_multiple_sources_on_one_table_as_a_single_scan()
    {
        var model = CreateKeyUnifiedDescriptorProjectionResourceModelWithStoredDescriptorSource();
        var descriptorProjectionPlans = CompileDescriptorProjectionPlans(
            model,
            SqlDialect.Mssql,
            CreateHydrationColumnOrdinalsExcludingStorageOnlyColumns(model.Root)
        );

        descriptorProjectionPlans.Should().ContainSingle();

        var descriptorProjectionPlan = descriptorProjectionPlans.Single();

        descriptorProjectionPlan
            .SelectByKeysetSql.Should()
            .Be(
                """
                SELECT
                    p.[DescriptorId],
                    d.[Namespace] + N'#' + d.[CodeValue] AS [Uri]
                FROM
                    (
                        SELECT DISTINCT v0.[DescriptorId]
                        FROM [#page] k
                        INNER JOIN [edfi].[Student] t0 WITH (FORCESEEK) ON t0.[DocumentId] = k.[DocumentId]
                        CROSS APPLY (VALUES (t0.[SchoolYearTypeDescriptorIdCanonical]), (t0.[ProgramTypeDescriptorId])) AS v0([DescriptorId])
                        WHERE v0.[DescriptorId] IS NOT NULL
                    ) p
                INNER JOIN [dms].[Descriptor] d ON d.[DescriptorId] = p.[DescriptorId]
                ORDER BY
                    p.[DescriptorId] ASC
                OPTION (FORCE ORDER, LOOP JOIN);

                """
            );
        descriptorProjectionPlan
            .SelectBySingleDocumentSql.Should()
            .Be(
                """
                SELECT
                    p.[DescriptorId],
                    d.[Namespace] + N'#' + d.[CodeValue] AS [Uri]
                FROM
                    (
                        SELECT DISTINCT v0.[DescriptorId]
                        FROM [edfi].[Student] t0
                        CROSS APPLY (VALUES (t0.[SchoolYearTypeDescriptorIdCanonical]), (t0.[ProgramTypeDescriptorId])) AS v0([DescriptorId])
                        WHERE t0.[DocumentId] = @DocumentId
                        AND v0.[DescriptorId] IS NOT NULL
                    ) p
                INNER JOIN [dms].[Descriptor] d ON d.[DescriptorId] = p.[DescriptorId]
                ORDER BY
                    p.[DescriptorId] ASC
                ;

                """
            );
    }

    [TestCase(SqlDialect.Pgsql)]
    [TestCase(SqlDialect.Mssql)]
    public void It_should_join_descriptor_projection_keysets_through_explicit_root_locators_for_stable_key_tables(
        SqlDialect dialect
    )
    {
        var model = CreateStableKeyDescriptorProjectionResourceModel(dialect);
        var readPlan = new ReadPlanCompiler(dialect).Compile(model);
        var descriptorProjectionPlan = readPlan
            .DescriptorProjectionPlansInOrder.Should()
            .ContainSingle()
            .Subject;
        var rootTable = readPlan.Model.Root;
        var collectionTable = readPlan.Model.TablesInDependencyOrder.Single(table =>
            table.JsonScope.Canonical == "$.addresses[*]"
        );
        var alignedExtensionTable = readPlan.Model.TablesInDependencyOrder.Single(table =>
            table.JsonScope.Canonical == "$._ext.sample.addresses[*]._ext.sample"
        );

        descriptorProjectionPlan
            .SourcesInOrder.Select(static source => source.DescriptorValuePath.Canonical)
            .Should()
            .Equal(
                "$.schoolCategoryDescriptor",
                "$.addresses[*].addressTypeDescriptor",
                "$._ext.sample.addresses[*]._ext.sample.zoneDescriptor"
            );
        descriptorProjectionPlan
            .SourcesInOrder.Select(static source => source.Table)
            .Should()
            .Equal(rootTable.Table, collectionTable.Table, alignedExtensionTable.Table);

        AssertDescriptorProjectionKeysetJoinUsesExpectedRootLocator(
            descriptorProjectionPlan.SelectByKeysetSql,
            dialect,
            sourceIndex: 0,
            tableModel: rootTable
        );
        AssertDescriptorProjectionKeysetJoinUsesExpectedRootLocator(
            descriptorProjectionPlan.SelectByKeysetSql,
            dialect,
            sourceIndex: 1,
            tableModel: collectionTable
        );
        AssertDescriptorProjectionKeysetJoinUsesExpectedRootLocator(
            descriptorProjectionPlan.SelectByKeysetSql,
            dialect,
            sourceIndex: 2,
            tableModel: alignedExtensionTable
        );

        // Three distinct source tables each contributing one descriptor column stay three separate
        // branches, and none is expanded through the row-set primitive.
        descriptorProjectionPlan
            .SelectByKeysetSql.Split("UNION", StringSplitOptions.None)
            .Should()
            .HaveCount(3);
        descriptorProjectionPlan.SelectByKeysetSql.Should().NotContain("VALUES (");

        descriptorProjectionPlan.SelectBySingleDocumentSql.Should().NotBeNull();
        descriptorProjectionPlan.SelectBySingleDocumentSql.Should().NotContain(BatchPageJoinToken(dialect));
        AssertDescriptorProjectionSingleDocumentWhereUsesExpectedRootLocator(
            descriptorProjectionPlan.SelectBySingleDocumentSql!,
            dialect,
            sourceIndex: 0,
            tableModel: rootTable
        );
        AssertDescriptorProjectionSingleDocumentWhereUsesExpectedRootLocator(
            descriptorProjectionPlan.SelectBySingleDocumentSql!,
            dialect,
            sourceIndex: 1,
            tableModel: collectionTable
        );
        AssertDescriptorProjectionSingleDocumentWhereUsesExpectedRootLocator(
            descriptorProjectionPlan.SelectBySingleDocumentSql!,
            dialect,
            sourceIndex: 2,
            tableModel: alignedExtensionTable
        );
    }

    [Test]
    public void It_should_accept_valid_descriptor_projection_source_coverage_for_key_unified_models()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateKeyUnifiedDescriptorProjectionResourceModel()
        );

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                readPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should().NotThrow();
    }

    [Test]
    public void It_should_accept_valid_split_descriptor_projection_plan_slices()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateKeyUnifiedDescriptorProjectionResourceModel()
        );
        var splitReadPlan = CreateReadPlanWithSplitDescriptorProjectionPlans(readPlan);

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                splitReadPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should().NotThrow();
    }

    [Test]
    public void It_should_reject_descriptor_projection_source_duplicates_that_omit_another_modeled_source()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateKeyUnifiedDescriptorProjectionResourceModel()
        );
        var duplicatedReadPlan = CreateReadPlanWithDuplicatedDescriptorProjectionSource(
            readPlan,
            sourceIndex: 0,
            targetIndex: 1
        );

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                duplicatedReadPlan,
                reason => new InvalidOperationException(reason)
            );

        var exception = act.Should().Throw<InvalidOperationException>().Which;
        exception
            .Message.Should()
            .Contain("descriptor projection source at plan index '0', source index '1'");
        exception.Message.Should().Contain("$.localSchoolYearTypeDescriptor");
        exception.Message.Should().Contain("$.schoolYearTypeDescriptor");
    }

    [Test]
    public void It_should_reject_descriptor_projection_source_order_that_differs_from_descriptor_edge_sources()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateKeyUnifiedDescriptorProjectionResourceModel()
        );
        var reorderedReadPlan = CreateReadPlanWithSwappedDescriptorProjectionSources(readPlan);

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                reorderedReadPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "descriptor projection source at plan index '0', source index '0' resolves to '$.schoolYearTypeDescriptor' on table 'edfi.Student' FK column 'SchoolYearTypeDescriptorPrimary', but authoritative DescriptorEdgeSources at index '0' requires '$.localSchoolYearTypeDescriptor' on table 'edfi.Student' FK column 'SchoolYearTypeDescriptorSecondary'"
            );
    }

    [Test]
    public void It_should_reject_descriptor_projection_plan_lists_that_include_empty_trailing_result_sets()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateKeyUnifiedDescriptorProjectionResourceModel()
        );
        var descriptorProjectionPlan = readPlan.DescriptorProjectionPlansInOrder.Single();
        var mutatedReadPlan = readPlan with
        {
            DescriptorProjectionPlansInOrder =
            [
                descriptorProjectionPlan,
                descriptorProjectionPlan with
                {
                    SelectByKeysetSql = "SELECT descriptor_plan_empty;\n",
                    SourcesInOrder = [],
                },
            ],
        };

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                mutatedReadPlan,
                reason => new InvalidOperationException(reason)
            );

        var exception = act.Should().Throw<InvalidOperationException>().Which;
        exception
            .Message.Should()
            .Contain("descriptor projection plan at index '1' must contain at least one source");
        exception.Message.Should().Contain("contiguous slice of authoritative DescriptorEdgeSources");
    }

    [Test]
    public void It_should_reject_descriptor_projection_sources_that_reference_missing_hydration_tables()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateKeyUnifiedDescriptorProjectionResourceModel()
        );
        var mutatedReadPlan = CreateReadPlanWithDescriptorProjectionSourceTable(
            readPlan,
            new DbTableName(new DbSchemaName("edfi"), "MissingStudent")
        );

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                mutatedReadPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "descriptor projection plan at index '0' source '$.localSchoolYearTypeDescriptor' references table 'edfi.MissingStudent' that is not present in compiled table plans"
            );
    }

    [Test]
    public void It_should_reject_descriptor_projection_sources_with_out_of_range_hydration_ordinals()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateKeyUnifiedDescriptorProjectionResourceModel()
        );
        var outOfRangeOrdinal = readPlan.TablePlansInDependencyOrder.Single().TableModel.Columns.Count;
        var mutatedReadPlan = CreateReadPlanWithDescriptorProjectionSourceOrdinal(
            readPlan,
            outOfRangeOrdinal
        );

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                mutatedReadPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                $"ordinal '{outOfRangeOrdinal}' for descriptor projection plan at index '0' source ordinal '$.localSchoolYearTypeDescriptor' for table 'edfi.Student' is out of range for hydration select-list columns (count: {outOfRangeOrdinal})"
            );
    }

    [Test]
    public void It_should_reject_descriptor_projection_sources_that_exceed_authoritative_source_count()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateKeyUnifiedDescriptorProjectionResourceModel()
        );
        var mutatedReadPlan = CreateReadPlanWithAppendedDescriptorProjectionSource(readPlan, sourceIndex: 0);

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                mutatedReadPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "descriptor projection source at plan index '0', source index '2' resolves to '$.localSchoolYearTypeDescriptor' on table 'edfi.Student' FK column 'SchoolYearTypeDescriptorSecondary', but authoritative DescriptorEdgeSources count is only '2'"
            );
    }

    [Test]
    public void It_should_reject_descriptor_projection_sources_that_omit_an_authoritative_source()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateKeyUnifiedDescriptorProjectionResourceModelWithStoredDescriptorSource()
        );
        var mutatedReadPlan = CreateReadPlanWithDescriptorProjectionSourceCount(readPlan, sourceCount: 1);

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                mutatedReadPlan,
                reason => new InvalidOperationException(reason)
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "descriptor projection source count '1' across plan count '1' does not match DescriptorEdgeSources count '3'; missing authoritative DescriptorEdgeSource(s): '$.schoolYearTypeDescriptor' on table 'edfi.Student' FK column 'SchoolYearTypeDescriptorPrimary', '$.programTypeDescriptor' on table 'edfi.Student' FK column 'ProgramTypeDescriptorId'"
            );
    }

    [Test]
    public void It_should_reject_descriptor_projection_plans_that_have_empty_source_slices()
    {
        var readPlan = new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
            CreateKeyUnifiedDescriptorProjectionResourceModel()
        );
        var splitReadPlan = CreateReadPlanWithSplitDescriptorProjectionPlans(readPlan);
        var descriptorProjectionPlans = splitReadPlan.DescriptorProjectionPlansInOrder.ToArray();
        var mutatedReadPlan = splitReadPlan with
        {
            DescriptorProjectionPlansInOrder =
            [
                descriptorProjectionPlans[0],
                descriptorProjectionPlans[1] with
                {
                    SourcesInOrder = [],
                },
            ],
        };

        var act = () =>
            ReadPlanProjectionContractValidator.ValidateOrThrow(
                mutatedReadPlan,
                reason => new InvalidOperationException(reason)
            );

        var exception = act.Should().Throw<InvalidOperationException>().Which;
        exception
            .Message.Should()
            .Contain("descriptor projection plan at index '1' must contain at least one source");
        exception.Message.Should().Contain("contiguous slice of authoritative DescriptorEdgeSources");
    }

    [Test]
    public void It_should_compile_a_single_root_only_table_plan_with_expected_keyset_contract()
    {
        _pgsqlRootOnlyReadPlan.Model.Should().Be(_rootOnlyResourceModel);
        _pgsqlRootOnlyReadPlan
            .KeysetTable.Should()
            .Be(KeysetTableConventions.GetKeysetTableContract(SqlDialect.Pgsql));
        _pgsqlRootOnlyReadPlan.TablePlansInDependencyOrder.Should().ContainSingle();
        _pgsqlRootOnlyReadPlan.ReferenceIdentityProjectionPlansInDependencyOrder.Should().BeEmpty();
        _pgsqlRootOnlyReadPlan.DescriptorProjectionPlansInOrder.Should().BeEmpty();
    }

    [Test]
    public void It_should_compile_identical_root_only_read_plans_across_repeated_compilation_and_fixture_resource_order_permutations()
    {
        var compiler = new ReadPlanCompiler(SqlDialect.Pgsql);

        var first = compiler.Compile(
            BuildFixtureResourceModel(_rootOnlyFixtureResource, SqlDialect.Pgsql, false)
        );
        var second = compiler.Compile(
            BuildFixtureResourceModel(_rootOnlyFixtureResource, SqlDialect.Pgsql, false)
        );
        var permuted = compiler.Compile(
            BuildFixtureResourceModel(_rootOnlyFixtureResource, SqlDialect.Pgsql, true)
        );

        var firstFingerprint = CreateReadPlanFingerprint(first);
        var secondFingerprint = CreateReadPlanFingerprint(second);
        var permutedFingerprint = CreateReadPlanFingerprint(permuted);

        secondFingerprint.Should().Be(firstFingerprint);
        permutedFingerprint.Should().Be(firstFingerprint);
    }

    [Test]
    public void It_should_compile_identical_projection_read_plans_across_repeated_compilation_and_fixture_resource_order_permutations()
    {
        var compiler = new ReadPlanCompiler(SqlDialect.Pgsql);

        var first = compiler.Compile(
            BuildFixtureResourceModel(_projectionFixtureResource, SqlDialect.Pgsql, false)
        );
        var second = compiler.Compile(
            BuildFixtureResourceModel(_projectionFixtureResource, SqlDialect.Pgsql, false)
        );
        var permuted = compiler.Compile(
            BuildFixtureResourceModel(_projectionFixtureResource, SqlDialect.Pgsql, true)
        );

        var firstFingerprint = CreateReadPlanFingerprint(first);
        var secondFingerprint = CreateReadPlanFingerprint(second);
        var permutedFingerprint = CreateReadPlanFingerprint(permuted);

        secondFingerprint.Should().Be(firstFingerprint);
        permutedFingerprint.Should().Be(firstFingerprint);
    }

    [Test]
    public void It_should_compile_identical_multi_table_read_plans_across_repeated_compilation_and_fixture_resource_order_permutations()
    {
        var compiler = new ReadPlanCompiler(SqlDialect.Pgsql);

        var first = compiler.Compile(
            BuildFixtureResourceModel(_multiTableFixtureResource, SqlDialect.Pgsql, false)
        );
        var second = compiler.Compile(
            BuildFixtureResourceModel(_multiTableFixtureResource, SqlDialect.Pgsql, false)
        );
        var permuted = compiler.Compile(
            BuildFixtureResourceModel(_multiTableFixtureResource, SqlDialect.Pgsql, true)
        );

        var firstFingerprint = CreateReadPlanFingerprint(first);
        var secondFingerprint = CreateReadPlanFingerprint(second);
        var permutedFingerprint = CreateReadPlanFingerprint(permuted);

        secondFingerprint.Should().Be(firstFingerprint);
        permutedFingerprint.Should().Be(firstFingerprint);
    }

    [TestCase(SqlDialect.Pgsql)]
    [TestCase(SqlDialect.Mssql)]
    public void It_should_use_explicit_locator_metadata_for_fixture_models_with_stable_collection_keys(
        SqlDialect dialect
    )
    {
        var readPlan = new ReadPlanCompiler(dialect).Compile(
            BuildFixtureResourceModel(
                CollectionsNestedExtensionFixturePath,
                _rootOnlyFixtureResource,
                dialect,
                reverseResourceSchemaOrder: false
            )
        );

        AssertSqlProjectionAndOrderingMatchesModel(readPlan);
    }

    [Test]
    public void It_should_emit_select_list_and_order_by_columns_in_model_order_for_every_table_plan()
    {
        AssertSqlProjectionAndOrderingMatchesModel(_pgsqlReadPlan);
        AssertSqlProjectionAndOrderingMatchesModel(_mssqlReadPlan);
    }

    [Test]
    public void It_should_emit_pgsql_single_document_select_list_filter_and_order_by_columns_in_model_order_for_every_table_plan()
    {
        AssertSingleDocumentSqlProjectionAndOrderingMatchesModel(_pgsqlRootOnlyReadPlan);
        AssertSingleDocumentSqlProjectionAndOrderingMatchesModel(_pgsqlReadPlan);
    }

    [Test]
    public void It_should_use_stable_root_table_non_root_table_and_keyset_aliases_across_dialects()
    {
        AssertStableAliases(_pgsqlRootOnlyReadPlan);
        AssertStableAliases(_mssqlRootOnlyReadPlan);
        AssertStableAliases(_pgsqlReadPlan);
        AssertStableAliases(_mssqlReadPlan);
    }

    [Test]
    public void It_should_emit_mssql_single_document_select_list_filter_and_order_by_columns_in_model_order_for_every_table_plan()
    {
        AssertSingleDocumentSqlProjectionAndOrderingMatchesModel(_mssqlRootOnlyReadPlan);
        AssertSingleDocumentSqlProjectionAndOrderingMatchesModel(_mssqlReadPlan);
    }

    [Test]
    public void It_should_emit_exact_pgsql_SelectByKeysetSql_for_root_only_tables()
    {
        AssertSelectByKeysetSql(
            _pgsqlRootOnlyReadPlan,
            "Student",
            """
            SELECT
                r."DocumentId",
                r."SchoolYear",
                r."LocalEducationAgencyId",
                r."SchoolYearAlias"
            FROM (SELECT u."DocumentId", CASE WHEN CAST(@page_document_ids AS bigint[]) IS NULL THEN NULL ELSE CAST(u."Ordinal" - 1 AS int) END AS "Ordinal" FROM unnest(COALESCE(CAST(@page_document_ids AS bigint[]), CAST(string_to_array(current_setting('dms.page_keyset', true), ',') AS bigint[]))) WITH ORDINALITY AS u("DocumentId", "Ordinal")) k
            INNER JOIN "edfi"."Student" r ON r."DocumentId" = k."DocumentId"
            ORDER BY
                r."DocumentId" ASC
            ;

            """
        );
    }

    [Test]
    public void It_should_emit_exact_pgsql_SelectBySingleDocumentSql_for_root_only_tables()
    {
        AssertSelectBySingleDocumentSql(
            _pgsqlRootOnlyReadPlan,
            "Student",
            """
            SELECT
                r."DocumentId",
                r."SchoolYear",
                r."LocalEducationAgencyId",
                r."SchoolYearAlias"
            FROM "edfi"."Student" r
            WHERE r."DocumentId" = @DocumentId
            ORDER BY
                r."DocumentId" ASC
            ;

            """
        );
    }

    [Test]
    public void It_should_emit_exact_mssql_SelectByKeysetSql_for_root_only_tables()
    {
        AssertSelectByKeysetSql(
            _mssqlRootOnlyReadPlan,
            "Student",
            """
            SELECT
                r.[DocumentId],
                r.[SchoolYear],
                r.[LocalEducationAgencyId],
                r.[SchoolYearAlias]
            FROM [#page] k
            INNER JOIN [edfi].[Student] r WITH (FORCESEEK) ON r.[DocumentId] = k.[DocumentId]
            ORDER BY
                r.[DocumentId] ASC
            OPTION (FORCE ORDER, LOOP JOIN);

            """
        );
    }

    [Test]
    public void It_should_emit_exact_pgsql_SelectByKeysetSql_for_root_child_nested_and_extension_tables()
    {
        AssertSelectByKeysetSql(
            _pgsqlReadPlan,
            "Student",
            """
            SELECT
                r."DocumentId",
                r."StudentUniqueId"
            FROM (SELECT u."DocumentId", CASE WHEN CAST(@page_document_ids AS bigint[]) IS NULL THEN NULL ELSE CAST(u."Ordinal" - 1 AS int) END AS "Ordinal" FROM unnest(COALESCE(CAST(@page_document_ids AS bigint[]), CAST(string_to_array(current_setting('dms.page_keyset', true), ',') AS bigint[]))) WITH ORDINALITY AS u("DocumentId", "Ordinal")) k
            INNER JOIN "edfi"."Student" r ON r."DocumentId" = k."DocumentId"
            ORDER BY
                r."DocumentId" ASC
            ;

            """
        );

        AssertSelectByKeysetSql(
            _pgsqlReadPlan,
            "StudentAddress",
            """
            SELECT
                t."Student_DocumentId",
                t."Ordinal",
                t."City"
            FROM (SELECT u."DocumentId", CASE WHEN CAST(@page_document_ids AS bigint[]) IS NULL THEN NULL ELSE CAST(u."Ordinal" - 1 AS int) END AS "Ordinal" FROM unnest(COALESCE(CAST(@page_document_ids AS bigint[]), CAST(string_to_array(current_setting('dms.page_keyset', true), ',') AS bigint[]))) WITH ORDINALITY AS u("DocumentId", "Ordinal")) k
            INNER JOIN "edfi"."StudentAddress" t ON t."Student_DocumentId" = k."DocumentId"
            ORDER BY
                t."Student_DocumentId" ASC,
                t."Ordinal" ASC
            ;

            """
        );

        AssertSelectByKeysetSql(
            _pgsqlReadPlan,
            "StudentAddressPeriod",
            """
            SELECT
                t."Student_DocumentId",
                t."AddressOrdinal",
                t."Ordinal",
                t."BeginDate"
            FROM (SELECT u."DocumentId", CASE WHEN CAST(@page_document_ids AS bigint[]) IS NULL THEN NULL ELSE CAST(u."Ordinal" - 1 AS int) END AS "Ordinal" FROM unnest(COALESCE(CAST(@page_document_ids AS bigint[]), CAST(string_to_array(current_setting('dms.page_keyset', true), ',') AS bigint[]))) WITH ORDINALITY AS u("DocumentId", "Ordinal")) k
            INNER JOIN "edfi"."StudentAddressPeriod" t ON t."Student_DocumentId" = k."DocumentId"
            ORDER BY
                t."Student_DocumentId" ASC,
                t."AddressOrdinal" ASC,
                t."Ordinal" ASC
            ;

            """
        );

        AssertSelectByKeysetSql(
            _pgsqlReadPlan,
            "StudentExtension",
            """
            SELECT
                t."DocumentId",
                t."FavoriteColor"
            FROM (SELECT u."DocumentId", CASE WHEN CAST(@page_document_ids AS bigint[]) IS NULL THEN NULL ELSE CAST(u."Ordinal" - 1 AS int) END AS "Ordinal" FROM unnest(COALESCE(CAST(@page_document_ids AS bigint[]), CAST(string_to_array(current_setting('dms.page_keyset', true), ',') AS bigint[]))) WITH ORDINALITY AS u("DocumentId", "Ordinal")) k
            INNER JOIN "sample"."StudentExtension" t ON t."DocumentId" = k."DocumentId"
            ORDER BY
                t."DocumentId" ASC
            ;

            """
        );
    }

    [Test]
    public void It_should_emit_exact_pgsql_SelectBySingleDocumentSql_for_root_child_nested_and_extension_tables()
    {
        AssertSelectBySingleDocumentSql(
            _pgsqlReadPlan,
            "Student",
            """
            SELECT
                r."DocumentId",
                r."StudentUniqueId"
            FROM "edfi"."Student" r
            WHERE r."DocumentId" = @DocumentId
            ORDER BY
                r."DocumentId" ASC
            ;

            """
        );

        AssertSelectBySingleDocumentSql(
            _pgsqlReadPlan,
            "StudentAddress",
            """
            SELECT
                t."Student_DocumentId",
                t."Ordinal",
                t."City"
            FROM "edfi"."StudentAddress" t
            WHERE t."Student_DocumentId" = @DocumentId
            ORDER BY
                t."Student_DocumentId" ASC,
                t."Ordinal" ASC
            ;

            """
        );

        AssertSelectBySingleDocumentSql(
            _pgsqlReadPlan,
            "StudentAddressPeriod",
            """
            SELECT
                t."Student_DocumentId",
                t."AddressOrdinal",
                t."Ordinal",
                t."BeginDate"
            FROM "edfi"."StudentAddressPeriod" t
            WHERE t."Student_DocumentId" = @DocumentId
            ORDER BY
                t."Student_DocumentId" ASC,
                t."AddressOrdinal" ASC,
                t."Ordinal" ASC
            ;

            """
        );

        AssertSelectBySingleDocumentSql(
            _pgsqlReadPlan,
            "StudentExtension",
            """
            SELECT
                t."DocumentId",
                t."FavoriteColor"
            FROM "sample"."StudentExtension" t
            WHERE t."DocumentId" = @DocumentId
            ORDER BY
                t."DocumentId" ASC
            ;

            """
        );
    }

    [Test]
    public void It_should_emit_exact_mssql_SelectByKeysetSql_for_root_child_nested_and_extension_tables()
    {
        AssertSelectByKeysetSql(
            _mssqlReadPlan,
            "Student",
            """
            SELECT
                r.[DocumentId],
                r.[StudentUniqueId]
            FROM [#page] k
            INNER JOIN [edfi].[Student] r WITH (FORCESEEK) ON r.[DocumentId] = k.[DocumentId]
            ORDER BY
                r.[DocumentId] ASC
            OPTION (FORCE ORDER, LOOP JOIN);

            """
        );

        AssertSelectByKeysetSql(
            _mssqlReadPlan,
            "StudentAddress",
            """
            SELECT
                t.[Student_DocumentId],
                t.[Ordinal],
                t.[City]
            FROM [#page] k
            INNER JOIN [edfi].[StudentAddress] t WITH (FORCESEEK) ON t.[Student_DocumentId] = k.[DocumentId]
            ORDER BY
                t.[Student_DocumentId] ASC,
                t.[Ordinal] ASC
            OPTION (FORCE ORDER, LOOP JOIN);

            """
        );

        AssertSelectByKeysetSql(
            _mssqlReadPlan,
            "StudentAddressPeriod",
            """
            SELECT
                t.[Student_DocumentId],
                t.[AddressOrdinal],
                t.[Ordinal],
                t.[BeginDate]
            FROM [#page] k
            INNER JOIN [edfi].[StudentAddressPeriod] t WITH (FORCESEEK) ON t.[Student_DocumentId] = k.[DocumentId]
            ORDER BY
                t.[Student_DocumentId] ASC,
                t.[AddressOrdinal] ASC,
                t.[Ordinal] ASC
            OPTION (FORCE ORDER, LOOP JOIN);

            """
        );

        AssertSelectByKeysetSql(
            _mssqlReadPlan,
            "StudentExtension",
            """
            SELECT
                t.[DocumentId],
                t.[FavoriteColor]
            FROM [#page] k
            INNER JOIN [sample].[StudentExtension] t WITH (FORCESEEK) ON t.[DocumentId] = k.[DocumentId]
            ORDER BY
                t.[DocumentId] ASC
            OPTION (FORCE ORDER, LOOP JOIN);

            """
        );
    }

    [Test]
    public void It_should_fail_fast_when_tables_in_dependency_order_is_empty()
    {
        var act = () =>
            new ReadPlanCompiler(SqlDialect.Pgsql).Compile(CreateModelWithNoTablesInDependencyOrder());

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot compile read plan for resource 'Ed-Fi.Student': no tables were found in dependency order."
            );
    }

    [Test]
    public void It_should_fail_fast_when_resource_model_root_is_not_root_scope()
    {
        var act = () =>
            new ReadPlanCompiler(SqlDialect.Pgsql).Compile(CreateModelWithNonRootResourceModelRoot());

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot compile read plan for resource 'Ed-Fi.Student': resourceModel.Root must have JsonScope '$', but was '$.shadow'."
            );
    }

    [Test]
    public void It_should_fail_fast_when_tables_in_dependency_order_has_no_root_scope_table()
    {
        var unsupportedModel = CreateSupportedMultiTableModelWithoutRootScopeTable();
        var act = () => new ReadPlanCompiler(SqlDialect.Pgsql).Compile(unsupportedModel);

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot compile read plan for resource 'Ed-Fi.Student': expected exactly one root-scope table (JsonScope '$') in TablesInDependencyOrder, but found 0."
            );
    }

    [Test]
    public void It_should_fail_fast_when_tables_in_dependency_order_has_multiple_root_scope_tables()
    {
        var unsupportedModel = CreateSupportedMultiTableModelWithMultipleRootScopeTables();
        var act = () => new ReadPlanCompiler(SqlDialect.Pgsql).Compile(unsupportedModel);

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot compile read plan for resource 'Ed-Fi.Student': expected exactly one root-scope table (JsonScope '$') in TablesInDependencyOrder, but found 2."
            );
    }

    [Test]
    public void It_should_fail_fast_when_root_scope_table_does_not_match_resource_model_root_table()
    {
        var unsupportedModel = CreateSupportedMultiTableModelWithMismatchedRootScopeTable();
        var act = () => new ReadPlanCompiler(SqlDialect.Pgsql).Compile(unsupportedModel);

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot compile read plan for resource 'Ed-Fi.Student': root-scope table 'edfi.StudentShadow' does not match resourceModel.Root table 'edfi.Student'."
            );
    }

    [TestCaseSource(
        typeof(SharedInvalidKeyShapeTestCases),
        nameof(SharedInvalidKeyShapeTestCases.ForReadPlanCompiler)
    )]
    public void It_should_preserve_shared_key_shape_validation_messages_for_malformed_table_keys(
        Func<RelationalResourceModel> createModel,
        string expectedMessage
    )
    {
        var act = () => new ReadPlanCompiler(SqlDialect.Pgsql).Compile(createModel());

        act.Should().Throw<InvalidOperationException>().WithMessage(expectedMessage);
    }

    [Test]
    public void It_should_fail_fast_when_key_column_kind_is_not_parent_key_part_or_ordinal()
    {
        var act = () =>
            new ReadPlanCompiler(SqlDialect.Pgsql).Compile(CreateModelWithUnsupportedKeyColumnKind());

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot compile read plan for 'edfi.Student': key column 'SchoolYear' has unsupported kind 'Scalar'. Supported key kinds are ParentKeyPart and Ordinal."
            );
    }

    [Test]
    public void It_should_fail_fast_when_document_reference_fk_column_does_not_resolve_to_a_hydration_select_list_ordinal()
    {
        var act = () =>
            new ReadPlanCompiler(SqlDialect.Pgsql).Compile(CreateModelWithMissingDocumentReferenceFkColumn());

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot compile read plan for 'edfi.StudentAddress': document-reference binding '$.addresses[*].schoolReference' FK column 'MissingSchool_DocumentId' does not exist in hydration select-list columns."
            );
    }

    [Test]
    public void It_should_fail_fast_when_reference_identity_binding_column_does_not_resolve_to_a_hydration_select_list_ordinal()
    {
        var act = () =>
            new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
                CreateModelWithMissingReferenceIdentityBindingColumn()
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot compile read plan for 'edfi.StudentAddress': reference-identity binding '$.addresses[*].schoolReference.schoolId' for reference '$.addresses[*].schoolReference' column 'MissingSchoolId' does not exist in hydration select-list columns."
            );
    }

    [Test]
    public void It_should_fail_fast_when_document_reference_binding_table_is_not_present_in_tables_in_dependency_order()
    {
        var act = () =>
            new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
                CreateModelWithMissingDocumentReferenceBindingTable()
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot compile read plan for 'edfi.MissingStudentAddress': owning table is not present in TablesInDependencyOrder."
            );
    }

    [Test]
    public void It_should_fail_fast_when_document_reference_fk_column_source_json_path_does_not_match_reference_object_path()
    {
        var act = () =>
            new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
                CreateModelWithMismatchedDocumentReferenceFkSourcePath()
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot compile read plan for 'edfi.StudentProjection': document-reference binding '$.schoolReference' FK column 'School_DocumentId' has DbColumnModel.SourceJsonPath '$.studentUniqueId', which does not match DocumentReferenceBinding.ReferenceObjectPath '$.schoolReference'."
            );
    }

    [Test]
    public void It_should_fail_fast_when_document_reference_fk_column_is_not_a_document_fk()
    {
        var act = () =>
            new ReadPlanCompiler(SqlDialect.Pgsql).Compile(CreateModelWithNonDocumentReferenceFkKind());

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot compile read plan for 'edfi.StudentProjection': document-reference binding '$.schoolReference' FK column 'School_DocumentId' has kind 'Scalar'. Expected 'DocumentFk'."
            );
    }

    [Test]
    public void It_should_fail_fast_when_document_reference_fk_column_is_not_stored()
    {
        var act = () =>
            new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
                CreateModelWithNonStoredDocumentReferenceFkColumn()
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot compile read plan for 'edfi.StudentProjection': document-reference binding '$.schoolReference' FK column 'School_DocumentId' is not stored."
            );
    }

    [Test]
    public void It_should_fail_fast_when_document_reference_binding_target_resource_does_not_match_fk_column_target_resource()
    {
        var act = () =>
            new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
                CreateProjectionMetadataResourceModelWithMismatchedDocumentReferenceTargetResource()
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot compile read plan for 'edfi.StudentProjection': document-reference binding '$.schoolReference' on table 'edfi.StudentProjection' FK column 'School_DocumentId' targets 'Ed-Fi.Calendar', but FK column DbColumnModel.TargetResource is 'Ed-Fi.School'."
            );
    }

    [Test]
    public void It_should_fail_fast_when_key_unified_reference_identity_binding_points_at_canonical_storage_column()
    {
        var act = () =>
            new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
                CreateKeyUnifiedModelWithCanonicalReferenceIdentityBindingColumn()
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot compile read plan for 'edfi.Student': reference-identity binding '$.schoolReference.localSchoolYear' for reference '$.schoolReference' column 'SchoolYearCanonical' has DbColumnModel.SourceJsonPath '<null>', which does not match ReferenceIdentityBinding.ReferenceJsonPath '$.schoolReference.localSchoolYear'."
            );
    }

    [Test]
    public void It_should_fail_fast_when_descriptor_edge_source_fk_column_does_not_resolve_to_a_hydration_select_list_ordinal()
    {
        var act = () =>
            new ReadPlanCompiler(SqlDialect.Pgsql).Compile(CreateModelWithMissingDescriptorEdgeFkColumn());

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot compile read plan for 'edfi.StudentAddress': descriptor edge source '$.addresses[*].programTypeDescriptor' FK column 'MissingProgramTypeDescriptorId' does not exist in hydration select-list columns."
            );
    }

    [Test]
    public void It_should_fail_fast_when_descriptor_edge_source_table_is_not_present_in_tables_in_dependency_order()
    {
        var act = () =>
            new ReadPlanCompiler(SqlDialect.Pgsql).Compile(CreateModelWithMissingDescriptorEdgeTable());

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot compile read plan for 'edfi.MissingStudentAddress': owning table is not present in TablesInDependencyOrder."
            );
    }

    [Test]
    public void It_should_fail_fast_when_key_unified_descriptor_edge_source_points_at_canonical_storage_column()
    {
        var act = () =>
            new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
                CreateKeyUnifiedModelWithCanonicalDescriptorEdgeBindingColumn()
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot compile read plan for 'edfi.Student': descriptor edge source '$.localSchoolYearTypeDescriptor' FK column 'SchoolYearTypeDescriptorIdCanonical' has DbColumnModel.SourceJsonPath '<null>', which does not match DescriptorEdgeSource.DescriptorValuePath '$.localSchoolYearTypeDescriptor'."
            );
    }

    [Test]
    public void It_should_fail_fast_when_descriptor_edge_source_descriptor_resource_does_not_match_fk_column_target_resource()
    {
        var act = () =>
            new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
                CreateModelWithDescriptorEdgeSourceDescriptorResource(
                    CreateProjectionMetadataResourceModel(),
                    new QualifiedResourceName("Ed-Fi", "GradeLevelDescriptor")
                )
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot compile read plan for 'edfi.StudentProjection': descriptor edge source '$.academicSubjectDescriptor' on table 'edfi.StudentProjection' FK column 'AcademicSubjectDescriptorId' targets 'Ed-Fi.GradeLevelDescriptor', but FK column DbColumnModel.TargetResource is 'Ed-Fi.AcademicSubjectDescriptor'."
            );
    }

    [Test]
    public void It_should_fail_fast_when_key_unified_descriptor_edge_source_descriptor_resource_does_not_match_fk_column_target_resource()
    {
        var act = () =>
            new ReadPlanCompiler(SqlDialect.Pgsql).Compile(
                CreateModelWithDescriptorEdgeSourceDescriptorResource(
                    CreateKeyUnifiedDescriptorProjectionResourceModel(),
                    new QualifiedResourceName("Ed-Fi", "ProgramTypeDescriptor")
                )
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot compile read plan for 'edfi.Student': descriptor edge source '$.localSchoolYearTypeDescriptor' on table 'edfi.Student' FK column 'SchoolYearTypeDescriptorSecondary' targets 'Ed-Fi.ProgramTypeDescriptor', but FK column DbColumnModel.TargetResource is 'Ed-Fi.SchoolYearTypeDescriptor'."
            );
    }

    [Test]
    public void It_should_fail_fast_when_descriptor_edge_source_fk_column_is_not_a_descriptor_fk()
    {
        var act = () =>
            new ReadPlanCompiler(SqlDialect.Pgsql).Compile(CreateModelWithNonDescriptorEdgeFkKind());

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "Cannot compile descriptor projection plan for 'edfi.StudentProjection': descriptor edge source '$.academicSubjectDescriptor' FK column 'AcademicSubjectDescriptorId' has kind 'Scalar'. Expected 'DescriptorFk'."
            );
    }

    [Test]
    public void It_should_mark_shared_descriptor_storage_as_unsupported()
    {
        var unsupportedModel = _resourceModel with
        {
            StorageKind = ResourceStorageKind.SharedDescriptorTable,
        };

        ReadPlanCompiler.IsSupported(unsupportedModel).Should().BeFalse();

        var wasCompiled = new ReadPlanCompiler(SqlDialect.Pgsql).TryCompile(
            unsupportedModel,
            out var readPlan
        );

        wasCompiled.Should().BeFalse();
        readPlan.Should().BeNull();
    }

    private static void AssertSelectByKeysetSql(
        ResourceReadPlan readPlan,
        string tableName,
        string expectedSql
    )
    {
        readPlan
            .TablePlansInDependencyOrder.Single(tablePlan => tablePlan.TableModel.Table.Name == tableName)
            .SelectByKeysetSql.Should()
            .Be(expectedSql);
    }

    private static void AssertSelectBySingleDocumentSql(
        ResourceReadPlan readPlan,
        string tableName,
        string expectedSql
    )
    {
        readPlan
            .TablePlansInDependencyOrder.Single(tablePlan => tablePlan.TableModel.Table.Name == tableName)
            .SelectBySingleDocumentSql.Should()
            .Be(expectedSql);
    }

    private static void AssertSqlProjectionAndOrderingMatchesModel(ResourceReadPlan readPlan)
    {
        foreach (var tablePlan in readPlan.TablePlansInDependencyOrder)
        {
            var expectedSelectList = tablePlan
                .TableModel.Columns.Select(static column => column.ColumnName.Value)
                .ToArray();
            var expectedOrderBy = RelationalResourceModelCompileValidator
                .ResolveHydrationOrderingColumnsOrThrow(tablePlan.TableModel, "read plan")
                .Select(static column => column.Value)
                .ToArray();
            var expectedJoinLeftColumn =
                RelationalResourceModelCompileValidator.ResolveRootScopeLocatorColumnOrThrow(
                    tablePlan.TableModel,
                    "read plan"
                );

            ReadPlanSqlShape
                .ExtractSelectedColumnNames(tablePlan.SelectByKeysetSql)
                .Should()
                .Equal(expectedSelectList);
            ReadPlanSqlShape
                .ExtractJoinLeftColumnName(tablePlan.SelectByKeysetSql)
                .Should()
                .Be(expectedJoinLeftColumn.Value);
            ReadPlanSqlShape
                .ExtractJoinRightColumnName(tablePlan.SelectByKeysetSql)
                .Should()
                .Be(readPlan.KeysetTable.DocumentIdColumnName.Value);
            ReadPlanSqlShape
                .ExtractOrderByColumnNames(tablePlan.SelectByKeysetSql)
                .Should()
                .Equal(expectedOrderBy);
        }
    }

    private static void AssertSingleDocumentSqlProjectionAndOrderingMatchesModel(ResourceReadPlan readPlan)
    {
        foreach (var tablePlan in readPlan.TablePlansInDependencyOrder)
        {
            var expectedSelectList = tablePlan
                .TableModel.Columns.Select(static column => column.ColumnName.Value)
                .ToArray();
            var expectedOrderBy = RelationalResourceModelCompileValidator
                .ResolveHydrationOrderingColumnsOrThrow(tablePlan.TableModel, "read plan")
                .Select(static column => column.Value)
                .ToArray();
            var expectedWhereColumn =
                RelationalResourceModelCompileValidator.ResolveRootScopeLocatorColumnOrThrow(
                    tablePlan.TableModel,
                    "read plan"
                );
            var sql = tablePlan.SelectBySingleDocumentSql;

            sql.Should().NotBeNull();
            ReadPlanSqlShape.ExtractSelectedColumnNames(sql!).Should().Equal(expectedSelectList);
            ReadPlanSqlShape.ExtractWhereLeftColumnName(sql!).Should().Be(expectedWhereColumn.Value);
            ReadPlanSqlShape
                .ExtractWhereRightParameterName(sql!)
                .Should()
                .Be(HydrationSqlConventions.SingleDocumentIdParameterName);
            ReadPlanSqlShape.ExtractOrderByColumnNames(sql!).Should().Equal(expectedOrderBy);
        }
    }

    private static void AssertStableAliases(ResourceReadPlan readPlan)
    {
        for (var index = 0; index < readPlan.TablePlansInDependencyOrder.Length; index++)
        {
            var tablePlan = readPlan.TablePlansInDependencyOrder[index];
            var expectedTableAlias =
                index == 0
                    ? PlanNamingConventions.GetFixedAlias(PlanSqlAliasRole.Root)
                    : PlanNamingConventions.GetFixedAlias(PlanSqlAliasRole.Table);

            ReadPlanSqlShape
                .ExtractFromAlias(tablePlan.SelectByKeysetSql)
                .Should()
                .Be(PlanNamingConventions.GetFixedAlias(PlanSqlAliasRole.Keyset));
            ReadPlanSqlShape.ExtractJoinAlias(tablePlan.SelectByKeysetSql).Should().Be(expectedTableAlias);
        }
    }

    private static RelationalResourceModel BuildFixtureResourceModel(
        QualifiedResourceName resourceName,
        SqlDialect dialect,
        bool reverseResourceSchemaOrder
    )
    {
        return BuildFixtureResourceModel(
            RuntimePlanCompilationFixturePath,
            resourceName,
            dialect,
            reverseResourceSchemaOrder
        );
    }

    private static RelationalResourceModel BuildFixtureResourceModel(
        string fixtureRelativePath,
        QualifiedResourceName resourceName,
        SqlDialect dialect,
        bool reverseResourceSchemaOrder
    )
    {
        var modelSet = RuntimePlanFixtureModelSetBuilder.Build(
            fixtureRelativePath,
            dialect,
            reverseResourceSchemaOrder
        );

        return modelSet
            .ConcreteResourcesInNameOrder.Single(resource => resource.ResourceKey.Resource == resourceName)
            .RelationalModel;
    }

    private void AssertReferenceIdentityProjectionPlan(ResourceReadPlan readPlan)
    {
        readPlan.ReferenceIdentityProjectionPlansInDependencyOrder.Should().ContainSingle();

        var tablePlan = readPlan.ReferenceIdentityProjectionPlansInDependencyOrder.Single();
        tablePlan.Table.Should().Be(_projectionResourceModel.Root.Table);
        tablePlan.BindingsInOrder.Should().ContainSingle();

        var binding = tablePlan.BindingsInOrder.Single();
        binding.IsIdentityComponent.Should().BeTrue();
        binding.ReferenceObjectPath.Canonical.Should().Be("$.schoolReference");
        binding.TargetResource.Should().Be(new QualifiedResourceName("Ed-Fi", "School"));
        binding.FkColumnOrdinal.Should().Be(2);
        binding
            .IdentityFieldOrdinalsInOrder.Select(static field => field.ReferenceJsonPath.Canonical)
            .Should()
            .Equal("$.schoolReference.schoolId", "$.schoolReference.schoolYear");
        binding.IdentityFieldOrdinalsInOrder.Select(static field => field.ColumnOrdinal).Should().Equal(3, 4);
    }

    private static void AssertReferenceIdentityProjectionBinding(
        ReferenceIdentityProjectionBinding binding,
        bool isIdentityComponent,
        string referenceObjectPath,
        QualifiedResourceName targetResource,
        int fkColumnOrdinal,
        params (string ReferenceJsonPath, int ColumnOrdinal)[] identityFieldOrdinals
    )
    {
        binding.IsIdentityComponent.Should().Be(isIdentityComponent);
        binding.ReferenceObjectPath.Canonical.Should().Be(referenceObjectPath);
        binding.TargetResource.Should().Be(targetResource);
        binding.FkColumnOrdinal.Should().Be(fkColumnOrdinal);
        binding
            .IdentityFieldOrdinalsInOrder.Select(static field => field.ReferenceJsonPath.Canonical)
            .Should()
            .Equal(identityFieldOrdinals.Select(static field => field.ReferenceJsonPath));
        binding
            .IdentityFieldOrdinalsInOrder.Select(static field => field.ColumnOrdinal)
            .Should()
            .Equal(identityFieldOrdinals.Select(static field => field.ColumnOrdinal));
    }

    private void AssertDescriptorProjectionPlan(ResourceReadPlan readPlan, string expectedSql)
    {
        readPlan.DescriptorProjectionPlansInOrder.Should().ContainSingle();

        var descriptorPlan = readPlan.DescriptorProjectionPlansInOrder.Single();
        descriptorPlan.SelectByKeysetSql.Should().Be(expectedSql);
        descriptorPlan.ResultShape.Should().Be(new DescriptorProjectionResultShape(0, 1));
        descriptorPlan.SourcesInOrder.Should().ContainSingle();

        var source = descriptorPlan.SourcesInOrder.Single();
        source.DescriptorValuePath.Canonical.Should().Be("$.academicSubjectDescriptor");
        source.Table.Should().Be(_projectionResourceModel.Root.Table);
        source
            .DescriptorResource.Should()
            .Be(new QualifiedResourceName("Ed-Fi", "AcademicSubjectDescriptor"));
        source.DescriptorIdColumnOrdinal.Should().Be(5);
    }

    private static void AssertKeyUnifiedDescriptorProjectionPlan(
        ResourceReadPlan readPlan,
        string expectedSql
    )
    {
        readPlan.DescriptorProjectionPlansInOrder.Should().ContainSingle();

        var descriptorPlan = readPlan.DescriptorProjectionPlansInOrder.Single();
        descriptorPlan.SelectByKeysetSql.Should().Be(expectedSql);
        descriptorPlan.ResultShape.Should().Be(new DescriptorProjectionResultShape(0, 1));
        descriptorPlan
            .SourcesInOrder.Select(static source => source.DescriptorValuePath.Canonical)
            .Should()
            .Equal("$.localSchoolYearTypeDescriptor", "$.schoolYearTypeDescriptor");
        descriptorPlan
            .SourcesInOrder.Select(static source => source.Table)
            .Should()
            .Equal(readPlan.Model.Root.Table, readPlan.Model.Root.Table);
        descriptorPlan
            .SourcesInOrder.Select(static source => source.DescriptorResource)
            .Should()
            .Equal(
                new QualifiedResourceName("Ed-Fi", "SchoolYearTypeDescriptor"),
                new QualifiedResourceName("Ed-Fi", "SchoolYearTypeDescriptor")
            );
        descriptorPlan
            .SourcesInOrder.Select(static source => source.DescriptorIdColumnOrdinal)
            .Should()
            .Equal(7, 6);
        descriptorPlan.SelectByKeysetSql.Should().NotContain("SchoolYearTypeDescriptorPrimary");
        descriptorPlan.SelectByKeysetSql.Should().NotContain("SchoolYearTypeDescriptorSecondary");
    }

    private static void AssertDescriptorProjectionKeysetJoinUsesExpectedRootLocator(
        string sql,
        SqlDialect dialect,
        int sourceIndex,
        DbTableModel tableModel
    )
    {
        var rootScopeLocatorColumn =
            RelationalResourceModelCompileValidator.ResolveRootScopeLocatorColumnOrThrow(
                tableModel,
                "descriptor projection plan"
            );
        var expectedJoinCondition =
            $" ON t{sourceIndex}.{QuoteIdentifier(dialect, rootScopeLocatorColumn.Value)} = "
            + $"k.{QuoteIdentifier(dialect, "DocumentId")}";

        sql.Should().Contain(expectedJoinCondition);

        var firstKeyColumn = tableModel.Key.Columns[0].ColumnName;

        if (firstKeyColumn.Equals(rootScopeLocatorColumn))
        {
            return;
        }

        sql.Should()
            .NotContain(
                $" ON t{sourceIndex}.{QuoteIdentifier(dialect, firstKeyColumn.Value)} = "
                    + $"k.{QuoteIdentifier(dialect, "DocumentId")}"
            );
    }

    private static void AssertDescriptorProjectionSingleDocumentWhereUsesExpectedRootLocator(
        string sql,
        SqlDialect dialect,
        int sourceIndex,
        DbTableModel tableModel
    )
    {
        var rootScopeLocatorColumn =
            RelationalResourceModelCompileValidator.ResolveRootScopeLocatorColumnOrThrow(
                tableModel,
                "descriptor projection plan"
            );
        var expectedWhereCondition =
            $"WHERE t{sourceIndex}.{QuoteIdentifier(dialect, rootScopeLocatorColumn.Value)} = @"
            + HydrationSqlConventions.SingleDocumentIdParameterName;

        sql.Should().Contain(expectedWhereCondition);

        var firstKeyColumn = tableModel.Key.Columns[0].ColumnName;

        if (firstKeyColumn.Equals(rootScopeLocatorColumn))
        {
            return;
        }

        sql.Should().NotContain($"WHERE t{sourceIndex}.{QuoteIdentifier(dialect, firstKeyColumn.Value)} = @");
    }

    private static void AssertDocumentReferenceLookupKeysetJoinUsesExpectedRootLocator(
        string sql,
        SqlDialect dialect,
        int sourceIndex,
        DbTableModel tableModel
    )
    {
        var rootScopeLocatorColumn =
            RelationalResourceModelCompileValidator.ResolveRootScopeLocatorColumnOrThrow(
                tableModel,
                "document-reference lookup plan"
            );
        var expectedJoinCondition =
            $" ON t{sourceIndex}.{QuoteIdentifier(dialect, rootScopeLocatorColumn.Value)} = "
            + $"k.{QuoteIdentifier(dialect, "DocumentId")}";

        sql.Should().Contain(expectedJoinCondition);

        var firstKeyColumn = tableModel.Key.Columns[0].ColumnName;

        if (firstKeyColumn.Equals(rootScopeLocatorColumn))
        {
            return;
        }

        sql.Should()
            .NotContain(
                $" ON t{sourceIndex}.{QuoteIdentifier(dialect, firstKeyColumn.Value)} = "
                    + $"k.{QuoteIdentifier(dialect, "DocumentId")}"
            );
    }

    private static void AssertDocumentReferenceLookupSingleDocumentWhereUsesExpectedRootLocator(
        string sql,
        SqlDialect dialect,
        int sourceIndex,
        DbTableModel tableModel
    )
    {
        var rootScopeLocatorColumn =
            RelationalResourceModelCompileValidator.ResolveRootScopeLocatorColumnOrThrow(
                tableModel,
                "document-reference lookup plan"
            );
        var expectedWhereCondition =
            $"WHERE t{sourceIndex}.{QuoteIdentifier(dialect, rootScopeLocatorColumn.Value)} = @"
            + HydrationSqlConventions.SingleDocumentIdParameterName;

        sql.Should().Contain(expectedWhereCondition);

        var firstKeyColumn = tableModel.Key.Columns[0].ColumnName;

        if (firstKeyColumn.Equals(rootScopeLocatorColumn))
        {
            return;
        }

        sql.Should().NotContain($"WHERE t{sourceIndex}.{QuoteIdentifier(dialect, firstKeyColumn.Value)} = @");
    }

    private static string QuoteIdentifier(SqlDialect dialect, string identifier)
    {
        return dialect == SqlDialect.Pgsql ? $"\"{identifier}\"" : $"[{identifier}]";
    }

    private static string BatchPageJoinToken(SqlDialect dialect)
    {
        return dialect == SqlDialect.Pgsql ? "INNER JOIN \"page\"" : "INNER JOIN [#page]";
    }

    private static string CreateReadPlanFingerprint(ResourceReadPlan readPlan)
    {
        return NormalizedPlanDtoJson.EmitCanonicalJson(NormalizedPlanContractCodec.Encode(readPlan));
    }

    private static Action ValidateSingleDocumentSql(ResourceReadPlan readPlan, SqlDialect dialect)
    {
        return () =>
            ReadPlanSingleDocumentSqlValidator.ValidateOrThrow(
                readPlan,
                PlanSqlDialectFactory.Create(dialect),
                reason => new InvalidOperationException(reason)
            );
    }

    private static Action ValidateSingleDocumentSql(ResourceReadPlan readPlan, IPlanSqlDialect planDialect)
    {
        return () =>
            ReadPlanSingleDocumentSqlValidator.ValidateOrThrow(
                readPlan,
                planDialect,
                reason => new InvalidOperationException(reason)
            );
    }

    /// <summary>
    /// A dialect that declines single-document hydration while behaving like SQL Server in every other
    /// respect. Both shipped dialects support single-document hydration, so this is the only way to
    /// reach the validator's absent-SQL arm, which is the contract a future dialect would land against.
    /// Wrapping a real dialect rather than hand-implementing the interface keeps this test from
    /// breaking every time <see cref="IPlanSqlDialect"/> gains a member.
    /// </summary>
    private static IPlanSqlDialect DialectWithoutSingleDocumentHydration()
    {
        var dialect = A.Fake<IPlanSqlDialect>(options =>
            options.Wrapping(PlanSqlDialectFactory.Create(SqlDialect.Mssql))
        );
        A.CallTo(() => dialect.SupportsSingleDocumentHydration).Returns(false);
        return dialect;
    }

    private static ResourceReadPlan CreateReadPlanWithTableSingleDocumentSql(
        ResourceReadPlan readPlan,
        string? selectBySingleDocumentSql,
        int tablePlanIndex = 0
    )
    {
        var tablePlans = readPlan.TablePlansInDependencyOrder.ToArray();
        tablePlans[tablePlanIndex] = tablePlans[tablePlanIndex] with
        {
            SelectBySingleDocumentSql = selectBySingleDocumentSql,
        };

        return readPlan with
        {
            TablePlansInDependencyOrder = [.. tablePlans],
        };
    }

    /// <summary>
    /// Clears single-document SQL from every table plan. The absent-SQL validation arm checks table
    /// plans before descriptor and lookup plans, so reaching either of those arms requires the table
    /// plans to be clean first.
    /// </summary>
    private static ResourceReadPlan CreateReadPlanWithoutTableSingleDocumentSql(ResourceReadPlan readPlan)
    {
        var tablePlans = readPlan
            .TablePlansInDependencyOrder.Select(tablePlan =>
                tablePlan with
                {
                    SelectBySingleDocumentSql = null,
                }
            )
            .ToArray();

        return readPlan with
        {
            TablePlansInDependencyOrder = [.. tablePlans],
        };
    }

    /// <summary>
    /// Clears single-document SQL from every table and descriptor projection plan, which is what the
    /// lookup arm of absent-SQL validation needs in order to be reached at all.
    /// </summary>
    private static ResourceReadPlan CreateReadPlanWithoutTableOrDescriptorSingleDocumentSql(
        ResourceReadPlan readPlan
    )
    {
        var cleared = CreateReadPlanWithoutTableSingleDocumentSql(readPlan);

        var descriptorPlans = cleared
            .DescriptorProjectionPlansInOrder.Select(descriptorPlan =>
                descriptorPlan with
                {
                    SelectBySingleDocumentSql = null,
                }
            )
            .ToArray();

        return cleared with
        {
            DescriptorProjectionPlansInOrder = [.. descriptorPlans],
        };
    }

    private static ResourceReadPlan CreateReadPlanWithDescriptorProjectionSingleDocumentSql(
        ResourceReadPlan readPlan,
        string? selectBySingleDocumentSql,
        int descriptorPlanIndex = 0
    )
    {
        var descriptorPlans = readPlan.DescriptorProjectionPlansInOrder.ToArray();
        descriptorPlans[descriptorPlanIndex] = descriptorPlans[descriptorPlanIndex] with
        {
            SelectBySingleDocumentSql = selectBySingleDocumentSql,
        };

        return readPlan with
        {
            DescriptorProjectionPlansInOrder = [.. descriptorPlans],
        };
    }

    private static ResourceReadPlan CreateReadPlanWithDocumentReferenceLookupSingleDocumentSql(
        ResourceReadPlan readPlan,
        string? selectBySingleDocumentSql
    )
    {
        return readPlan with
        {
            DocumentReferenceLookup = readPlan.DocumentReferenceLookup! with
            {
                SelectBySingleDocumentSql = selectBySingleDocumentSql,
            },
        };
    }

    private static RelationalResourceModel CreateRootOnlyResourceModel()
    {
        var rootTable = new DbTableModel(
            Table: new DbTableName(new DbSchemaName("edfi"), "Student"),
            JsonScope: new JsonPathExpression("$", []),
            Key: new TableKey(
                ConstraintName: "PK_Student",
                Columns: [new DbKeyColumn(new DbColumnName("DocumentId"), ColumnKind.ParentKeyPart)]
            ),
            Columns:
            [
                new DbColumnModel(
                    ColumnName: new DbColumnName("DocumentId"),
                    Kind: ColumnKind.ParentKeyPart,
                    ScalarType: new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("SchoolYear"),
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: false,
                    SourceJsonPath: new JsonPathExpression(
                        "$.schoolYear",
                        [new JsonPathSegment.Property("schoolYear")]
                    ),
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("LocalEducationAgencyId"),
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: false,
                    SourceJsonPath: new JsonPathExpression(
                        "$.localEducationAgencyId",
                        [new JsonPathSegment.Property("localEducationAgencyId")]
                    ),
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("SchoolYearAlias"),
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: false,
                    SourceJsonPath: new JsonPathExpression(
                        "$.schoolYear",
                        [new JsonPathSegment.Property("schoolYear")]
                    ),
                    TargetResource: null,
                    Storage: new ColumnStorage.UnifiedAlias(
                        CanonicalColumn: new DbColumnName("SchoolYear"),
                        PresenceColumn: null
                    )
                ),
            ],
            Constraints: []
        );

        return new RelationalResourceModel(
            Resource: new QualifiedResourceName("Ed-Fi", "Student"),
            PhysicalSchema: new DbSchemaName("edfi"),
            StorageKind: ResourceStorageKind.RelationalTables,
            Root: rootTable,
            TablesInDependencyOrder: [rootTable],
            DocumentReferenceBindings: [],
            DescriptorEdgeSources: []
        );
    }

    private static RelationalResourceModel CreateProjectionMetadataResourceModel()
    {
        var rootTable = new DbTableModel(
            Table: new DbTableName(new DbSchemaName("edfi"), "StudentProjection"),
            JsonScope: new JsonPathExpression("$", []),
            Key: new TableKey(
                ConstraintName: "PK_StudentProjection",
                Columns: [new DbKeyColumn(new DbColumnName("DocumentId"), ColumnKind.ParentKeyPart)]
            ),
            Columns:
            [
                new DbColumnModel(
                    ColumnName: new DbColumnName("DocumentId"),
                    Kind: ColumnKind.ParentKeyPart,
                    ScalarType: new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("StudentUniqueId"),
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.String),
                    IsNullable: false,
                    SourceJsonPath: new JsonPathExpression(
                        "$.studentUniqueId",
                        [new JsonPathSegment.Property("studentUniqueId")]
                    ),
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("School_DocumentId"),
                    Kind: ColumnKind.DocumentFk,
                    ScalarType: new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: true,
                    SourceJsonPath: new JsonPathExpression(
                        "$.schoolReference",
                        [new JsonPathSegment.Property("schoolReference")]
                    ),
                    TargetResource: new QualifiedResourceName("Ed-Fi", "School")
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("School_RefSchoolId"),
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: true,
                    SourceJsonPath: new JsonPathExpression(
                        "$.schoolReference.schoolId",
                        [
                            new JsonPathSegment.Property("schoolReference"),
                            new JsonPathSegment.Property("schoolId"),
                        ]
                    ),
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("School_RefSchoolYear"),
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: true,
                    SourceJsonPath: new JsonPathExpression(
                        "$.schoolReference.schoolYear",
                        [
                            new JsonPathSegment.Property("schoolReference"),
                            new JsonPathSegment.Property("schoolYear"),
                        ]
                    ),
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("AcademicSubjectDescriptorId"),
                    Kind: ColumnKind.DescriptorFk,
                    ScalarType: new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: true,
                    SourceJsonPath: new JsonPathExpression(
                        "$.academicSubjectDescriptor",
                        [new JsonPathSegment.Property("academicSubjectDescriptor")]
                    ),
                    TargetResource: new QualifiedResourceName("Ed-Fi", "AcademicSubjectDescriptor")
                ),
            ],
            Constraints: []
        );

        return new RelationalResourceModel(
            Resource: new QualifiedResourceName("Ed-Fi", "StudentProjection"),
            PhysicalSchema: new DbSchemaName("edfi"),
            StorageKind: ResourceStorageKind.RelationalTables,
            Root: rootTable,
            TablesInDependencyOrder: [rootTable],
            DocumentReferenceBindings:
            [
                new DocumentReferenceBinding(
                    IsIdentityComponent: true,
                    ReferenceObjectPath: new JsonPathExpression(
                        "$.schoolReference",
                        [new JsonPathSegment.Property("schoolReference")]
                    ),
                    Table: rootTable.Table,
                    FkColumn: new DbColumnName("School_DocumentId"),
                    TargetResource: new QualifiedResourceName("Ed-Fi", "School"),
                    IdentityBindings:
                    [
                        new ReferenceIdentityBinding(
                            IdentityJsonPath: new JsonPathExpression(
                                "$.schoolReference.schoolId",
                                [
                                    new JsonPathSegment.Property("schoolReference"),
                                    new JsonPathSegment.Property("schoolId"),
                                ]
                            ),
                            ReferenceJsonPath: new JsonPathExpression(
                                "$.schoolReference.schoolId",
                                [
                                    new JsonPathSegment.Property("schoolReference"),
                                    new JsonPathSegment.Property("schoolId"),
                                ]
                            ),
                            Column: new DbColumnName("School_RefSchoolId")
                        ),
                        new ReferenceIdentityBinding(
                            IdentityJsonPath: new JsonPathExpression(
                                "$.schoolReference.schoolYear",
                                [
                                    new JsonPathSegment.Property("schoolReference"),
                                    new JsonPathSegment.Property("schoolYear"),
                                ]
                            ),
                            ReferenceJsonPath: new JsonPathExpression(
                                "$.schoolReference.schoolYear",
                                [
                                    new JsonPathSegment.Property("schoolReference"),
                                    new JsonPathSegment.Property("schoolYear"),
                                ]
                            ),
                            Column: new DbColumnName("School_RefSchoolYear")
                        ),
                    ]
                ),
            ],
            DescriptorEdgeSources:
            [
                new DescriptorEdgeSource(
                    IsIdentityComponent: false,
                    DescriptorValuePath: new JsonPathExpression(
                        "$.academicSubjectDescriptor",
                        [new JsonPathSegment.Property("academicSubjectDescriptor")]
                    ),
                    Table: rootTable.Table,
                    FkColumn: new DbColumnName("AcademicSubjectDescriptorId"),
                    DescriptorResource: new QualifiedResourceName("Ed-Fi", "AcademicSubjectDescriptor")
                ),
            ]
        );
    }

    private static RelationalResourceModel CreateKeyUnifiedDescriptorProjectionResourceModel()
    {
        var model = CreateRootOnlyModelWithReferenceSitePresence();

        return model with
        {
            DescriptorEdgeSources =
            [
                new DescriptorEdgeSource(
                    IsIdentityComponent: false,
                    DescriptorValuePath: new JsonPathExpression(
                        "$.localSchoolYearTypeDescriptor",
                        [new JsonPathSegment.Property("localSchoolYearTypeDescriptor")]
                    ),
                    Table: model.Root.Table,
                    FkColumn: new DbColumnName("SchoolYearTypeDescriptorSecondary"),
                    DescriptorResource: new QualifiedResourceName("Ed-Fi", "SchoolYearTypeDescriptor")
                ),
                new DescriptorEdgeSource(
                    IsIdentityComponent: false,
                    DescriptorValuePath: new JsonPathExpression(
                        "$.schoolYearTypeDescriptor",
                        [new JsonPathSegment.Property("schoolYearTypeDescriptor")]
                    ),
                    Table: model.Root.Table,
                    FkColumn: new DbColumnName("SchoolYearTypeDescriptorPrimary"),
                    DescriptorResource: new QualifiedResourceName("Ed-Fi", "SchoolYearTypeDescriptor")
                ),
            ],
        };
    }

    private static RelationalResourceModel CreateKeyUnifiedDescriptorProjectionResourceModelWithStoredDescriptorSource()
    {
        var model = CreateKeyUnifiedDescriptorProjectionResourceModel();
        var descriptorResource = new QualifiedResourceName("Ed-Fi", "ProgramTypeDescriptor");
        var programTypeDescriptorPath = CreatePath(
            "$.programTypeDescriptor",
            new JsonPathSegment.Property("programTypeDescriptor")
        );
        var rootTable = model.Root with
        {
            Columns =
            [
                .. model.Root.Columns,
                new DbColumnModel(
                    ColumnName: new DbColumnName("ProgramTypeDescriptorId"),
                    Kind: ColumnKind.DescriptorFk,
                    ScalarType: new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: true,
                    SourceJsonPath: programTypeDescriptorPath,
                    TargetResource: descriptorResource
                ),
            ],
        };

        return model with
        {
            Root = rootTable,
            TablesInDependencyOrder = [rootTable],
            DescriptorEdgeSources =
            [
                .. model.DescriptorEdgeSources,
                new DescriptorEdgeSource(
                    IsIdentityComponent: false,
                    DescriptorValuePath: programTypeDescriptorPath,
                    Table: rootTable.Table,
                    FkColumn: new DbColumnName("ProgramTypeDescriptorId"),
                    DescriptorResource: descriptorResource
                ),
            ],
        };
    }

    private static RelationalResourceModel CreateStableKeyDescriptorProjectionResourceModel(
        SqlDialect dialect
    )
    {
        const string fixturePath =
            "Fixtures/runtime-plan-compilation/focused-stable-key/positive/extension-child-collections/fixture.manifest.json";
        var model = BuildFixtureResourceModel(
            fixturePath,
            new QualifiedResourceName("Ed-Fi", "School"),
            dialect,
            reverseResourceSchemaOrder: false
        );
        var rootDescriptorPath = CreatePath(
            "$.schoolCategoryDescriptor",
            new JsonPathSegment.Property("schoolCategoryDescriptor")
        );
        var collectionDescriptorPath = CreatePath(
            "$.addresses[*].addressTypeDescriptor",
            new JsonPathSegment.Property("addresses"),
            new JsonPathSegment.AnyArrayElement(),
            new JsonPathSegment.Property("addressTypeDescriptor")
        );
        var alignedExtensionDescriptorPath = CreatePath(
            "$._ext.sample.addresses[*]._ext.sample.zoneDescriptor",
            new JsonPathSegment.Property("_ext"),
            new JsonPathSegment.Property("sample"),
            new JsonPathSegment.Property("addresses"),
            new JsonPathSegment.AnyArrayElement(),
            new JsonPathSegment.Property("_ext"),
            new JsonPathSegment.Property("sample"),
            new JsonPathSegment.Property("zoneDescriptor")
        );
        var rootTable = AppendDescriptorColumn(
            model.Root,
            new DbColumnName("SchoolCategoryDescriptorId"),
            rootDescriptorPath,
            new QualifiedResourceName("Ed-Fi", "SchoolCategoryDescriptor")
        );
        var collectionTable = AppendDescriptorColumn(
            model.TablesInDependencyOrder.Single(table => table.JsonScope.Canonical == "$.addresses[*]"),
            new DbColumnName("AddressTypeDescriptorId"),
            collectionDescriptorPath,
            new QualifiedResourceName("Ed-Fi", "AddressTypeDescriptor")
        );
        var alignedExtensionTable = AppendDescriptorColumn(
            model.TablesInDependencyOrder.Single(table =>
                table.JsonScope.Canonical == "$._ext.sample.addresses[*]._ext.sample"
            ),
            new DbColumnName("ZoneDescriptorId"),
            alignedExtensionDescriptorPath,
            new QualifiedResourceName("Ed-Fi", "ZoneDescriptor")
        );

        return model with
        {
            Root = rootTable,
            TablesInDependencyOrder =
            [
                .. model.TablesInDependencyOrder.Select(table =>
                    table.JsonScope.Canonical switch
                    {
                        "$" => rootTable,
                        "$.addresses[*]" => collectionTable,
                        "$._ext.sample.addresses[*]._ext.sample" => alignedExtensionTable,
                        _ => table,
                    }
                ),
            ],
            DescriptorEdgeSources =
            [
                CreateDescriptorEdgeSource(
                    rootTable,
                    new DbColumnName("SchoolCategoryDescriptorId"),
                    rootDescriptorPath,
                    new QualifiedResourceName("Ed-Fi", "SchoolCategoryDescriptor")
                ),
                CreateDescriptorEdgeSource(
                    collectionTable,
                    new DbColumnName("AddressTypeDescriptorId"),
                    collectionDescriptorPath,
                    new QualifiedResourceName("Ed-Fi", "AddressTypeDescriptor")
                ),
                CreateDescriptorEdgeSource(
                    alignedExtensionTable,
                    new DbColumnName("ZoneDescriptorId"),
                    alignedExtensionDescriptorPath,
                    new QualifiedResourceName("Ed-Fi", "ZoneDescriptor")
                ),
            ],
        };
    }

    private static RelationalResourceModel CreateStableKeyDocumentReferenceLookupResourceModel(
        SqlDialect dialect
    )
    {
        const string fixturePath =
            "Fixtures/runtime-plan-compilation/focused-stable-key/positive/extension-child-collections/fixture.manifest.json";
        var model = BuildFixtureResourceModel(
            fixturePath,
            new QualifiedResourceName("Ed-Fi", "School"),
            dialect,
            reverseResourceSchemaOrder: false
        );

        var localEducationAgencyReferencePath = CreatePath(
            "$.localEducationAgencyReference",
            new JsonPathSegment.Property("localEducationAgencyReference")
        );
        var localEducationAgencyIdPath = CreatePath(
            "$.localEducationAgencyReference.localEducationAgencyId",
            new JsonPathSegment.Property("localEducationAgencyReference"),
            new JsonPathSegment.Property("localEducationAgencyId")
        );
        var countyReferencePath = CreatePath(
            "$.addresses[*].countyReference",
            new JsonPathSegment.Property("addresses"),
            new JsonPathSegment.AnyArrayElement(),
            new JsonPathSegment.Property("countyReference")
        );
        var countyIdPath = CreatePath(
            "$.addresses[*].countyReference.countyId",
            new JsonPathSegment.Property("addresses"),
            new JsonPathSegment.AnyArrayElement(),
            new JsonPathSegment.Property("countyReference"),
            new JsonPathSegment.Property("countyId")
        );
        var busReferencePath = CreatePath(
            "$._ext.sample.addresses[*]._ext.sample.busReference",
            new JsonPathSegment.Property("_ext"),
            new JsonPathSegment.Property("sample"),
            new JsonPathSegment.Property("addresses"),
            new JsonPathSegment.AnyArrayElement(),
            new JsonPathSegment.Property("_ext"),
            new JsonPathSegment.Property("sample"),
            new JsonPathSegment.Property("busReference")
        );
        var busIdPath = CreatePath(
            "$._ext.sample.addresses[*]._ext.sample.busReference.busId",
            new JsonPathSegment.Property("_ext"),
            new JsonPathSegment.Property("sample"),
            new JsonPathSegment.Property("addresses"),
            new JsonPathSegment.AnyArrayElement(),
            new JsonPathSegment.Property("_ext"),
            new JsonPathSegment.Property("sample"),
            new JsonPathSegment.Property("busReference"),
            new JsonPathSegment.Property("busId")
        );

        var localEducationAgencyResource = new QualifiedResourceName("Ed-Fi", "LocalEducationAgency");
        var countyResource = new QualifiedResourceName("Ed-Fi", "County");
        var busResource = new QualifiedResourceName("Ed-Fi", "Bus");

        var rootLocalEducationAgencyDocumentIdColumn = new DbColumnName("LocalEducationAgency_DocumentId");
        var rootLocalEducationAgencyIdentityColumn = new DbColumnName(
            "LocalEducationAgency_RefLocalEducationAgencyId"
        );
        var countyDocumentIdColumn = new DbColumnName("County_DocumentId");
        var countyIdentityColumn = new DbColumnName("County_RefCountyId");
        var busDocumentIdColumn = new DbColumnName("Bus_DocumentId");
        var busIdentityColumn = new DbColumnName("Bus_RefBusId");

        var rootTable = AppendDocumentReferenceColumns(
            model.Root,
            rootLocalEducationAgencyDocumentIdColumn,
            localEducationAgencyReferencePath,
            rootLocalEducationAgencyIdentityColumn,
            localEducationAgencyIdPath,
            localEducationAgencyResource
        );
        var collectionTable = AppendDocumentReferenceColumns(
            model.TablesInDependencyOrder.Single(table => table.JsonScope.Canonical == "$.addresses[*]"),
            countyDocumentIdColumn,
            countyReferencePath,
            countyIdentityColumn,
            countyIdPath,
            countyResource
        );
        var alignedExtensionTable = AppendDocumentReferenceColumns(
            model.TablesInDependencyOrder.Single(table =>
                table.JsonScope.Canonical == "$._ext.sample.addresses[*]._ext.sample"
            ),
            busDocumentIdColumn,
            busReferencePath,
            busIdentityColumn,
            busIdPath,
            busResource
        );

        return model with
        {
            Root = rootTable,
            TablesInDependencyOrder =
            [
                .. model.TablesInDependencyOrder.Select(table =>
                    table.JsonScope.Canonical switch
                    {
                        "$" => rootTable,
                        "$.addresses[*]" => collectionTable,
                        "$._ext.sample.addresses[*]._ext.sample" => alignedExtensionTable,
                        _ => table,
                    }
                ),
            ],
            DocumentReferenceBindings =
            [
                CreateDocumentReferenceBinding(
                    rootTable,
                    rootLocalEducationAgencyDocumentIdColumn,
                    localEducationAgencyReferencePath,
                    rootLocalEducationAgencyIdentityColumn,
                    localEducationAgencyIdPath,
                    localEducationAgencyResource
                ),
                CreateDocumentReferenceBinding(
                    collectionTable,
                    countyDocumentIdColumn,
                    countyReferencePath,
                    countyIdentityColumn,
                    countyIdPath,
                    countyResource
                ),
                CreateDocumentReferenceBinding(
                    alignedExtensionTable,
                    busDocumentIdColumn,
                    busReferencePath,
                    busIdentityColumn,
                    busIdPath,
                    busResource
                ),
            ],
        };
    }

    private static DbTableModel AppendDescriptorColumn(
        DbTableModel tableModel,
        DbColumnName columnName,
        JsonPathExpression sourceJsonPath,
        QualifiedResourceName descriptorResource
    )
    {
        return tableModel with
        {
            Columns =
            [
                .. tableModel.Columns,
                new DbColumnModel(
                    ColumnName: columnName,
                    Kind: ColumnKind.DescriptorFk,
                    ScalarType: new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: true,
                    SourceJsonPath: sourceJsonPath,
                    TargetResource: descriptorResource
                ),
            ],
        };
    }

    private static DbTableModel AppendDocumentReferenceColumns(
        DbTableModel tableModel,
        DbColumnName fkColumnName,
        JsonPathExpression referenceObjectPath,
        DbColumnName identityColumnName,
        JsonPathExpression identityPath,
        QualifiedResourceName targetResource
    )
    {
        return tableModel with
        {
            Columns =
            [
                .. tableModel.Columns,
                new DbColumnModel(
                    ColumnName: fkColumnName,
                    Kind: ColumnKind.DocumentFk,
                    ScalarType: new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: true,
                    SourceJsonPath: referenceObjectPath,
                    TargetResource: targetResource
                ),
                new DbColumnModel(
                    ColumnName: identityColumnName,
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: true,
                    SourceJsonPath: identityPath,
                    TargetResource: null
                ),
            ],
        };
    }

    private static DocumentReferenceBinding CreateDocumentReferenceBinding(
        DbTableModel tableModel,
        DbColumnName fkColumnName,
        JsonPathExpression referenceObjectPath,
        DbColumnName identityColumnName,
        JsonPathExpression identityPath,
        QualifiedResourceName targetResource
    )
    {
        return new DocumentReferenceBinding(
            IsIdentityComponent: false,
            ReferenceObjectPath: referenceObjectPath,
            Table: tableModel.Table,
            FkColumn: fkColumnName,
            TargetResource: targetResource,
            IdentityBindings:
            [
                new ReferenceIdentityBinding(
                    IdentityJsonPath: identityPath,
                    ReferenceJsonPath: identityPath,
                    Column: identityColumnName
                ),
            ]
        );
    }

    private static DescriptorEdgeSource CreateDescriptorEdgeSource(
        DbTableModel tableModel,
        DbColumnName fkColumn,
        JsonPathExpression descriptorValuePath,
        QualifiedResourceName descriptorResource
    )
    {
        return new DescriptorEdgeSource(
            IsIdentityComponent: false,
            DescriptorValuePath: descriptorValuePath,
            Table: tableModel.Table,
            FkColumn: fkColumn,
            DescriptorResource: descriptorResource
        );
    }

    private static RelationalResourceModel CreateRootMultiBindingReferenceProjectionResourceModel()
    {
        var rootTable = new DbTableModel(
            Table: new DbTableName(new DbSchemaName("edfi"), "StudentReferenceProjection"),
            JsonScope: CreatePath("$"),
            Key: new TableKey(
                ConstraintName: "PK_StudentReferenceProjection",
                Columns: [new DbKeyColumn(new DbColumnName("DocumentId"), ColumnKind.ParentKeyPart)]
            ),
            Columns:
            [
                new DbColumnModel(
                    ColumnName: new DbColumnName("DocumentId"),
                    Kind: ColumnKind.ParentKeyPart,
                    ScalarType: new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("School_DocumentId"),
                    Kind: ColumnKind.DocumentFk,
                    ScalarType: new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: true,
                    SourceJsonPath: CreatePath(
                        "$.schoolReference",
                        new JsonPathSegment.Property("schoolReference")
                    ),
                    TargetResource: new QualifiedResourceName("Ed-Fi", "School")
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("School_RefSchoolId"),
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: true,
                    SourceJsonPath: CreatePath(
                        "$.schoolReference.schoolId",
                        new JsonPathSegment.Property("schoolReference"),
                        new JsonPathSegment.Property("schoolId")
                    ),
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("School_RefSchoolYear"),
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: true,
                    SourceJsonPath: CreatePath(
                        "$.schoolReference.schoolYear",
                        new JsonPathSegment.Property("schoolReference"),
                        new JsonPathSegment.Property("schoolYear")
                    ),
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("Calendar_DocumentId"),
                    Kind: ColumnKind.DocumentFk,
                    ScalarType: new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: true,
                    SourceJsonPath: CreatePath(
                        "$.calendarReference",
                        new JsonPathSegment.Property("calendarReference")
                    ),
                    TargetResource: new QualifiedResourceName("Ed-Fi", "Calendar")
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("Calendar_RefCalendarCode"),
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.String, MaxLength: 50),
                    IsNullable: true,
                    SourceJsonPath: CreatePath(
                        "$.calendarReference.calendarCode",
                        new JsonPathSegment.Property("calendarReference"),
                        new JsonPathSegment.Property("calendarCode")
                    ),
                    TargetResource: null
                ),
            ],
            Constraints: []
        );

        return new RelationalResourceModel(
            Resource: new QualifiedResourceName("Ed-Fi", "StudentReferenceProjection"),
            PhysicalSchema: new DbSchemaName("edfi"),
            StorageKind: ResourceStorageKind.RelationalTables,
            Root: rootTable,
            TablesInDependencyOrder: [rootTable],
            DocumentReferenceBindings:
            [
                new DocumentReferenceBinding(
                    IsIdentityComponent: true,
                    ReferenceObjectPath: CreatePath(
                        "$.schoolReference",
                        new JsonPathSegment.Property("schoolReference")
                    ),
                    Table: rootTable.Table,
                    FkColumn: new DbColumnName("School_DocumentId"),
                    TargetResource: new QualifiedResourceName("Ed-Fi", "School"),
                    IdentityBindings:
                    [
                        new ReferenceIdentityBinding(
                            IdentityJsonPath: CreatePath(
                                "$.schoolReference.schoolId",
                                new JsonPathSegment.Property("schoolReference"),
                                new JsonPathSegment.Property("schoolId")
                            ),
                            ReferenceJsonPath: CreatePath(
                                "$.schoolReference.schoolId",
                                new JsonPathSegment.Property("schoolReference"),
                                new JsonPathSegment.Property("schoolId")
                            ),
                            Column: new DbColumnName("School_RefSchoolId")
                        ),
                        new ReferenceIdentityBinding(
                            IdentityJsonPath: CreatePath(
                                "$.schoolReference.schoolYear",
                                new JsonPathSegment.Property("schoolReference"),
                                new JsonPathSegment.Property("schoolYear")
                            ),
                            ReferenceJsonPath: CreatePath(
                                "$.schoolReference.schoolYear",
                                new JsonPathSegment.Property("schoolReference"),
                                new JsonPathSegment.Property("schoolYear")
                            ),
                            Column: new DbColumnName("School_RefSchoolYear")
                        ),
                    ]
                ),
                new DocumentReferenceBinding(
                    IsIdentityComponent: false,
                    ReferenceObjectPath: CreatePath(
                        "$.calendarReference",
                        new JsonPathSegment.Property("calendarReference")
                    ),
                    Table: rootTable.Table,
                    FkColumn: new DbColumnName("Calendar_DocumentId"),
                    TargetResource: new QualifiedResourceName("Ed-Fi", "Calendar"),
                    IdentityBindings:
                    [
                        new ReferenceIdentityBinding(
                            IdentityJsonPath: CreatePath(
                                "$.calendarReference.calendarCode",
                                new JsonPathSegment.Property("calendarReference"),
                                new JsonPathSegment.Property("calendarCode")
                            ),
                            ReferenceJsonPath: CreatePath(
                                "$.calendarReference.calendarCode",
                                new JsonPathSegment.Property("calendarReference"),
                                new JsonPathSegment.Property("calendarCode")
                            ),
                            Column: new DbColumnName("Calendar_RefCalendarCode")
                        ),
                    ]
                ),
            ],
            DescriptorEdgeSources: []
        );
    }

    private static RelationalResourceModel CreateInterleavedReferenceProjectionResourceModel(
        bool rootBindingFirst
    )
    {
        var rootTable = new DbTableModel(
            Table: new DbTableName(new DbSchemaName("edfi"), "StudentReferenceGrouping"),
            JsonScope: CreatePath("$"),
            Key: new TableKey(
                ConstraintName: "PK_StudentReferenceGrouping",
                Columns: [new DbKeyColumn(new DbColumnName("DocumentId"), ColumnKind.ParentKeyPart)]
            ),
            Columns:
            [
                new DbColumnModel(
                    ColumnName: new DbColumnName("DocumentId"),
                    Kind: ColumnKind.ParentKeyPart,
                    ScalarType: new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("School_DocumentId"),
                    Kind: ColumnKind.DocumentFk,
                    ScalarType: new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: true,
                    SourceJsonPath: CreatePath(
                        "$.schoolReference",
                        new JsonPathSegment.Property("schoolReference")
                    ),
                    TargetResource: new QualifiedResourceName("Ed-Fi", "School")
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("School_RefSchoolId"),
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: true,
                    SourceJsonPath: CreatePath(
                        "$.schoolReference.schoolId",
                        new JsonPathSegment.Property("schoolReference"),
                        new JsonPathSegment.Property("schoolId")
                    ),
                    TargetResource: null
                ),
            ],
            Constraints: []
        );

        var childTable = new DbTableModel(
            Table: new DbTableName(new DbSchemaName("edfi"), "StudentAddressReferenceGrouping"),
            JsonScope: CreatePath(
                "$.addresses[*]",
                new JsonPathSegment.Property("addresses"),
                new JsonPathSegment.AnyArrayElement()
            ),
            Key: new TableKey(
                ConstraintName: "PK_StudentAddressReferenceGrouping",
                Columns:
                [
                    new DbKeyColumn(new DbColumnName("DocumentId"), ColumnKind.ParentKeyPart),
                    new DbKeyColumn(new DbColumnName("Ordinal"), ColumnKind.Ordinal),
                ]
            ),
            Columns:
            [
                new DbColumnModel(
                    ColumnName: new DbColumnName("DocumentId"),
                    Kind: ColumnKind.ParentKeyPart,
                    ScalarType: new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("Ordinal"),
                    Kind: ColumnKind.Ordinal,
                    ScalarType: new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("Calendar_DocumentId"),
                    Kind: ColumnKind.DocumentFk,
                    ScalarType: new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: true,
                    SourceJsonPath: CreatePath(
                        "$.addresses[*].calendarReference",
                        new JsonPathSegment.Property("addresses"),
                        new JsonPathSegment.AnyArrayElement(),
                        new JsonPathSegment.Property("calendarReference")
                    ),
                    TargetResource: new QualifiedResourceName("Ed-Fi", "Calendar")
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("Calendar_RefCalendarCode"),
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.String, MaxLength: 50),
                    IsNullable: true,
                    SourceJsonPath: CreatePath(
                        "$.addresses[*].calendarReference.calendarCode",
                        new JsonPathSegment.Property("addresses"),
                        new JsonPathSegment.AnyArrayElement(),
                        new JsonPathSegment.Property("calendarReference"),
                        new JsonPathSegment.Property("calendarCode")
                    ),
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("Session_DocumentId"),
                    Kind: ColumnKind.DocumentFk,
                    ScalarType: new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: true,
                    SourceJsonPath: CreatePath(
                        "$.addresses[*].sessionReference",
                        new JsonPathSegment.Property("addresses"),
                        new JsonPathSegment.AnyArrayElement(),
                        new JsonPathSegment.Property("sessionReference")
                    ),
                    TargetResource: new QualifiedResourceName("Ed-Fi", "Session")
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("Session_RefSessionName"),
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.String, MaxLength: 128),
                    IsNullable: true,
                    SourceJsonPath: CreatePath(
                        "$.addresses[*].sessionReference.sessionName",
                        new JsonPathSegment.Property("addresses"),
                        new JsonPathSegment.AnyArrayElement(),
                        new JsonPathSegment.Property("sessionReference"),
                        new JsonPathSegment.Property("sessionName")
                    ),
                    TargetResource: null
                ),
            ],
            Constraints: []
        );

        var extensionTable = new DbTableModel(
            Table: new DbTableName(new DbSchemaName("sample"), "StudentReferenceGroupingExtension"),
            JsonScope: CreatePath(
                "$._ext.sample",
                new JsonPathSegment.Property("_ext"),
                new JsonPathSegment.Property("sample")
            ),
            Key: new TableKey(
                ConstraintName: "PK_StudentReferenceGroupingExtension",
                Columns: [new DbKeyColumn(new DbColumnName("DocumentId"), ColumnKind.ParentKeyPart)]
            ),
            Columns:
            [
                new DbColumnModel(
                    ColumnName: new DbColumnName("DocumentId"),
                    Kind: ColumnKind.ParentKeyPart,
                    ScalarType: new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("FavoriteColor"),
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.String, MaxLength: 32),
                    IsNullable: true,
                    SourceJsonPath: CreatePath(
                        "$._ext.sample.favoriteColor",
                        new JsonPathSegment.Property("_ext"),
                        new JsonPathSegment.Property("sample"),
                        new JsonPathSegment.Property("favoriteColor")
                    ),
                    TargetResource: null
                ),
            ],
            Constraints: []
        );

        var rootBinding = new DocumentReferenceBinding(
            IsIdentityComponent: true,
            ReferenceObjectPath: CreatePath(
                "$.schoolReference",
                new JsonPathSegment.Property("schoolReference")
            ),
            Table: rootTable.Table,
            FkColumn: new DbColumnName("School_DocumentId"),
            TargetResource: new QualifiedResourceName("Ed-Fi", "School"),
            IdentityBindings:
            [
                new ReferenceIdentityBinding(
                    IdentityJsonPath: CreatePath(
                        "$.schoolReference.schoolId",
                        new JsonPathSegment.Property("schoolReference"),
                        new JsonPathSegment.Property("schoolId")
                    ),
                    ReferenceJsonPath: CreatePath(
                        "$.schoolReference.schoolId",
                        new JsonPathSegment.Property("schoolReference"),
                        new JsonPathSegment.Property("schoolId")
                    ),
                    Column: new DbColumnName("School_RefSchoolId")
                ),
            ]
        );
        var calendarBinding = new DocumentReferenceBinding(
            IsIdentityComponent: false,
            ReferenceObjectPath: CreatePath(
                "$.addresses[*].calendarReference",
                new JsonPathSegment.Property("addresses"),
                new JsonPathSegment.AnyArrayElement(),
                new JsonPathSegment.Property("calendarReference")
            ),
            Table: childTable.Table,
            FkColumn: new DbColumnName("Calendar_DocumentId"),
            TargetResource: new QualifiedResourceName("Ed-Fi", "Calendar"),
            IdentityBindings:
            [
                new ReferenceIdentityBinding(
                    IdentityJsonPath: CreatePath(
                        "$.addresses[*].calendarReference.calendarCode",
                        new JsonPathSegment.Property("addresses"),
                        new JsonPathSegment.AnyArrayElement(),
                        new JsonPathSegment.Property("calendarReference"),
                        new JsonPathSegment.Property("calendarCode")
                    ),
                    ReferenceJsonPath: CreatePath(
                        "$.addresses[*].calendarReference.calendarCode",
                        new JsonPathSegment.Property("addresses"),
                        new JsonPathSegment.AnyArrayElement(),
                        new JsonPathSegment.Property("calendarReference"),
                        new JsonPathSegment.Property("calendarCode")
                    ),
                    Column: new DbColumnName("Calendar_RefCalendarCode")
                ),
            ]
        );
        var sessionBinding = new DocumentReferenceBinding(
            IsIdentityComponent: false,
            ReferenceObjectPath: CreatePath(
                "$.addresses[*].sessionReference",
                new JsonPathSegment.Property("addresses"),
                new JsonPathSegment.AnyArrayElement(),
                new JsonPathSegment.Property("sessionReference")
            ),
            Table: childTable.Table,
            FkColumn: new DbColumnName("Session_DocumentId"),
            TargetResource: new QualifiedResourceName("Ed-Fi", "Session"),
            IdentityBindings:
            [
                new ReferenceIdentityBinding(
                    IdentityJsonPath: CreatePath(
                        "$.addresses[*].sessionReference.sessionName",
                        new JsonPathSegment.Property("addresses"),
                        new JsonPathSegment.AnyArrayElement(),
                        new JsonPathSegment.Property("sessionReference"),
                        new JsonPathSegment.Property("sessionName")
                    ),
                    ReferenceJsonPath: CreatePath(
                        "$.addresses[*].sessionReference.sessionName",
                        new JsonPathSegment.Property("addresses"),
                        new JsonPathSegment.AnyArrayElement(),
                        new JsonPathSegment.Property("sessionReference"),
                        new JsonPathSegment.Property("sessionName")
                    ),
                    Column: new DbColumnName("Session_RefSessionName")
                ),
            ]
        );

        var documentReferenceBindings = rootBindingFirst
            ? new[] { rootBinding, calendarBinding, sessionBinding }
            : new[] { calendarBinding, rootBinding, sessionBinding };

        return new RelationalResourceModel(
            Resource: new QualifiedResourceName("Ed-Fi", "StudentReferenceGrouping"),
            PhysicalSchema: new DbSchemaName("edfi"),
            StorageKind: ResourceStorageKind.RelationalTables,
            Root: rootTable,
            TablesInDependencyOrder: [rootTable, childTable, extensionTable],
            DocumentReferenceBindings: documentReferenceBindings,
            DescriptorEdgeSources: []
        );
    }

    private static RelationalResourceModel CreateKeyUnifiedReferenceProjectionResourceModel() =>
        CreateKeyUnifiedReferenceProjectionResourceModel(
            secondaryAliasPresenceColumn: new DbColumnName("School_DocumentId"),
            primaryAliasPresenceColumn: new DbColumnName("School_DocumentId"),
            includeAlternatePresenceColumn: false
        );

    private static RelationalResourceModel CreateKeyUnifiedReferenceProjectionResourceModelWithNonFkPresenceGate() =>
        CreateKeyUnifiedReferenceProjectionResourceModel(
            secondaryAliasPresenceColumn: new DbColumnName("SchoolIdAlternate_Present"),
            primaryAliasPresenceColumn: new DbColumnName("School_DocumentId"),
            includeAlternatePresenceColumn: true
        );

    private static RelationalResourceModel CreateKeyUnifiedReferenceProjectionResourceModel(
        DbColumnName secondaryAliasPresenceColumn,
        DbColumnName primaryAliasPresenceColumn,
        bool includeAlternatePresenceColumn
    )
    {
        var schoolResource = new QualifiedResourceName("Ed-Fi", "School");
        var model = CreateRootOnlyModelWithReferenceGroupDocumentFkPresence(false);
        var schoolDocumentIdColumn = new DbColumnName("School_DocumentId");
        var primaryColumnName = new DbColumnName("SchoolYearPrimary");
        var secondaryColumnName = new DbColumnName("SchoolYearSecondary");
        var alternatePresenceColumn = new DbColumnName("SchoolIdAlternate_Present");

        DbColumnModel MapColumn(DbColumnModel column)
        {
            if (
                column.ColumnName.Equals(primaryColumnName)
                && column.Storage is ColumnStorage.UnifiedAlias primaryAlias
            )
            {
                return column with
                {
                    SourceJsonPath = CreatePath(
                        "$.schoolReference.schoolYear",
                        new JsonPathSegment.Property("schoolReference"),
                        new JsonPathSegment.Property("schoolYear")
                    ),
                    Storage = primaryAlias with { PresenceColumn = primaryAliasPresenceColumn },
                };
            }

            if (
                column.ColumnName.Equals(secondaryColumnName)
                && column.Storage is ColumnStorage.UnifiedAlias secondaryAlias
            )
            {
                return column with
                {
                    SourceJsonPath = CreatePath(
                        "$.schoolReference.localSchoolYear",
                        new JsonPathSegment.Property("schoolReference"),
                        new JsonPathSegment.Property("localSchoolYear")
                    ),
                    Storage = secondaryAlias with { PresenceColumn = secondaryAliasPresenceColumn },
                };
            }

            return column;
        }

        DbColumnModel[] rootColumns = includeAlternatePresenceColumn
            ?
            [
                .. model.Root.Columns.Select(MapColumn),
                new DbColumnModel(
                    ColumnName: alternatePresenceColumn,
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.Boolean),
                    IsNullable: true,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
            ]
            : [.. model.Root.Columns.Select(MapColumn)];

        var rootTable = model.Root with { Columns = rootColumns };

        return model with
        {
            Root = rootTable,
            TablesInDependencyOrder = [rootTable],
            DocumentReferenceBindings =
            [
                new DocumentReferenceBinding(
                    IsIdentityComponent: true,
                    ReferenceObjectPath: CreatePath(
                        "$.schoolReference",
                        new JsonPathSegment.Property("schoolReference")
                    ),
                    Table: rootTable.Table,
                    FkColumn: schoolDocumentIdColumn,
                    TargetResource: schoolResource,
                    IdentityBindings:
                    [
                        new ReferenceIdentityBinding(
                            IdentityJsonPath: CreatePath(
                                "$.schoolReference.localSchoolYear",
                                new JsonPathSegment.Property("schoolReference"),
                                new JsonPathSegment.Property("localSchoolYear")
                            ),
                            ReferenceJsonPath: CreatePath(
                                "$.schoolReference.localSchoolYear",
                                new JsonPathSegment.Property("schoolReference"),
                                new JsonPathSegment.Property("localSchoolYear")
                            ),
                            Column: new DbColumnName("SchoolYearSecondary")
                        ),
                        new ReferenceIdentityBinding(
                            IdentityJsonPath: CreatePath(
                                "$.schoolReference.schoolYear",
                                new JsonPathSegment.Property("schoolReference"),
                                new JsonPathSegment.Property("schoolYear")
                            ),
                            ReferenceJsonPath: CreatePath(
                                "$.schoolReference.schoolYear",
                                new JsonPathSegment.Property("schoolReference"),
                                new JsonPathSegment.Property("schoolYear")
                            ),
                            Column: new DbColumnName("SchoolYearPrimary")
                        ),
                    ]
                ),
            ],
        };
    }

    private static RelationalResourceModel CreateGroupedReferenceProjectionResourceModel() =>
        CreateGroupedReferenceProjectionResourceModel(
            secondaryAliasPresenceColumn: new DbColumnName("School_DocumentId"),
            primaryAliasPresenceColumn: new DbColumnName("School_DocumentId")
        );

    private static RelationalResourceModel CreateGroupedReferenceProjectionResourceModelWithConflictingPresenceGates() =>
        CreateGroupedReferenceProjectionResourceModel(
            secondaryAliasPresenceColumn: new DbColumnName("School_DocumentId"),
            primaryAliasPresenceColumn: new DbColumnName("SchoolIdAlternate_Present")
        );

    private static RelationalResourceModel CreateGroupedReferenceProjectionResourceModelWithTransitiveUnifiedAlias()
    {
        var model = CreateGroupedReferenceProjectionResourceModel();
        var secondaryAliasColumn = new DbColumnName("School_RefSchoolIdSecondary");
        var primaryAliasColumn = new DbColumnName("School_RefSchoolIdPrimary");
        var rootTable = model.Root with
        {
            Columns = model
                .Root.Columns.Select(column =>
                    column.ColumnName.Equals(secondaryAliasColumn)
                    && column.Storage is ColumnStorage.UnifiedAlias secondaryAlias
                        ? column with
                        {
                            Storage = secondaryAlias with { CanonicalColumn = primaryAliasColumn },
                        }
                        : column
                )
                .ToArray(),
        };

        return model with
        {
            Root = rootTable,
            TablesInDependencyOrder = [rootTable],
        };
    }

    private static RelationalResourceModel CreateGroupedReferenceProjectionResourceModelWithNonFkPresenceGate() =>
        CreateGroupedReferenceProjectionResourceModel(
            secondaryAliasPresenceColumn: new DbColumnName("SchoolIdAlternate_Present"),
            primaryAliasPresenceColumn: new DbColumnName("SchoolIdAlternate_Present")
        );

    private static RelationalResourceModel CreateGroupedReferenceProjectionResourceModel(
        DbColumnName secondaryAliasPresenceColumn,
        DbColumnName primaryAliasPresenceColumn
    )
    {
        var schoolResource = new QualifiedResourceName("Ed-Fi", "School");
        var schoolDocumentIdColumn = new DbColumnName("School_DocumentId");
        var schoolReferencePath = CreatePath(
            "$.schoolReference",
            new JsonPathSegment.Property("schoolReference")
        );
        var schoolIdPath = CreatePath(
            "$.schoolReference.schoolId",
            new JsonPathSegment.Property("schoolReference"),
            new JsonPathSegment.Property("schoolId")
        );
        var schoolYearPath = CreatePath(
            "$.schoolReference.schoolYear",
            new JsonPathSegment.Property("schoolReference"),
            new JsonPathSegment.Property("schoolYear")
        );
        var rootTable = new DbTableModel(
            Table: new DbTableName(new DbSchemaName("edfi"), "StudentGroupedReferenceProjection"),
            JsonScope: CreatePath("$"),
            Key: new TableKey(
                ConstraintName: "PK_StudentGroupedReferenceProjection",
                Columns: [new DbKeyColumn(new DbColumnName("DocumentId"), ColumnKind.ParentKeyPart)]
            ),
            Columns:
            [
                new DbColumnModel(
                    ColumnName: new DbColumnName("DocumentId"),
                    Kind: ColumnKind.ParentKeyPart,
                    ScalarType: new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: schoolDocumentIdColumn,
                    Kind: ColumnKind.DocumentFk,
                    ScalarType: new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: true,
                    SourceJsonPath: schoolReferencePath,
                    TargetResource: schoolResource
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("SchoolIdCanonical"),
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: true,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("School_RefSchoolIdSecondary"),
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: true,
                    SourceJsonPath: schoolIdPath,
                    TargetResource: null,
                    Storage: new ColumnStorage.UnifiedAlias(
                        CanonicalColumn: new DbColumnName("SchoolIdCanonical"),
                        PresenceColumn: secondaryAliasPresenceColumn
                    )
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("School_RefSchoolYear"),
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: true,
                    SourceJsonPath: schoolYearPath,
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("School_RefSchoolIdPrimary"),
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: true,
                    SourceJsonPath: schoolIdPath,
                    TargetResource: null,
                    Storage: new ColumnStorage.UnifiedAlias(
                        CanonicalColumn: new DbColumnName("SchoolIdCanonical"),
                        PresenceColumn: primaryAliasPresenceColumn
                    )
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("SchoolIdAlternate_Present"),
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.Boolean),
                    IsNullable: true,
                    SourceJsonPath: null,
                    TargetResource: null,
                    Storage: new ColumnStorage.Stored()
                ),
            ],
            Constraints: []
        )
        {
            KeyUnificationClasses =
            [
                new KeyUnificationClass(
                    CanonicalColumn: new DbColumnName("SchoolIdCanonical"),
                    MemberPathColumns:
                    [
                        new DbColumnName("School_RefSchoolIdSecondary"),
                        new DbColumnName("School_RefSchoolIdPrimary"),
                    ]
                ),
            ],
        };

        return new RelationalResourceModel(
            Resource: new QualifiedResourceName("Ed-Fi", "StudentGroupedReferenceProjection"),
            PhysicalSchema: new DbSchemaName("edfi"),
            StorageKind: ResourceStorageKind.RelationalTables,
            Root: rootTable,
            TablesInDependencyOrder: [rootTable],
            DocumentReferenceBindings:
            [
                new DocumentReferenceBinding(
                    IsIdentityComponent: true,
                    ReferenceObjectPath: schoolReferencePath,
                    Table: rootTable.Table,
                    FkColumn: schoolDocumentIdColumn,
                    TargetResource: schoolResource,
                    IdentityBindings:
                    [
                        new ReferenceIdentityBinding(
                            IdentityJsonPath: schoolIdPath,
                            ReferenceJsonPath: schoolIdPath,
                            Column: new DbColumnName("School_RefSchoolIdSecondary")
                        ),
                        new ReferenceIdentityBinding(
                            IdentityJsonPath: schoolYearPath,
                            ReferenceJsonPath: schoolYearPath,
                            Column: new DbColumnName("School_RefSchoolYear")
                        ),
                        new ReferenceIdentityBinding(
                            IdentityJsonPath: schoolIdPath,
                            ReferenceJsonPath: schoolIdPath,
                            Column: new DbColumnName("School_RefSchoolIdPrimary")
                        ),
                    ]
                ),
            ],
            DescriptorEdgeSources: []
        );
    }

    private static RelationalResourceModel CreateMultiTableResourceModel()
    {
        var rootTable = new DbTableModel(
            Table: new DbTableName(new DbSchemaName("edfi"), "Student"),
            JsonScope: new JsonPathExpression("$", []),
            Key: new TableKey(
                ConstraintName: "PK_Student",
                Columns: [new DbKeyColumn(new DbColumnName("DocumentId"), ColumnKind.ParentKeyPart)]
            ),
            Columns:
            [
                new DbColumnModel(
                    ColumnName: new DbColumnName("DocumentId"),
                    Kind: ColumnKind.ParentKeyPart,
                    ScalarType: new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("StudentUniqueId"),
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.String),
                    IsNullable: false,
                    SourceJsonPath: new JsonPathExpression(
                        "$.studentUniqueId",
                        [new JsonPathSegment.Property("studentUniqueId")]
                    ),
                    TargetResource: null
                ),
            ],
            Constraints: []
        );

        var childTable = new DbTableModel(
            Table: new DbTableName(new DbSchemaName("edfi"), "StudentAddress"),
            JsonScope: new JsonPathExpression(
                "$.addresses[*]",
                [new JsonPathSegment.Property("addresses"), new JsonPathSegment.AnyArrayElement()]
            ),
            Key: new TableKey(
                ConstraintName: "PK_StudentAddress",
                Columns:
                [
                    new DbKeyColumn(new DbColumnName("Student_DocumentId"), ColumnKind.ParentKeyPart),
                    new DbKeyColumn(new DbColumnName("Ordinal"), ColumnKind.Ordinal),
                ]
            ),
            Columns:
            [
                new DbColumnModel(
                    ColumnName: new DbColumnName("Student_DocumentId"),
                    Kind: ColumnKind.ParentKeyPart,
                    ScalarType: new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("Ordinal"),
                    Kind: ColumnKind.Ordinal,
                    ScalarType: new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("City"),
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.String),
                    IsNullable: false,
                    SourceJsonPath: new JsonPathExpression(
                        "$.addresses[*].city",
                        [
                            new JsonPathSegment.Property("addresses"),
                            new JsonPathSegment.AnyArrayElement(),
                            new JsonPathSegment.Property("city"),
                        ]
                    ),
                    TargetResource: null
                ),
            ],
            Constraints: []
        );

        var nestedTable = new DbTableModel(
            Table: new DbTableName(new DbSchemaName("edfi"), "StudentAddressPeriod"),
            JsonScope: new JsonPathExpression(
                "$.addresses[*].periods[*]",
                [
                    new JsonPathSegment.Property("addresses"),
                    new JsonPathSegment.AnyArrayElement(),
                    new JsonPathSegment.Property("periods"),
                    new JsonPathSegment.AnyArrayElement(),
                ]
            ),
            Key: new TableKey(
                ConstraintName: "PK_StudentAddressPeriod",
                Columns:
                [
                    new DbKeyColumn(new DbColumnName("Student_DocumentId"), ColumnKind.ParentKeyPart),
                    new DbKeyColumn(new DbColumnName("AddressOrdinal"), ColumnKind.ParentKeyPart),
                    new DbKeyColumn(new DbColumnName("Ordinal"), ColumnKind.Ordinal),
                ]
            ),
            Columns:
            [
                new DbColumnModel(
                    ColumnName: new DbColumnName("Student_DocumentId"),
                    Kind: ColumnKind.ParentKeyPart,
                    ScalarType: new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("AddressOrdinal"),
                    Kind: ColumnKind.ParentKeyPart,
                    ScalarType: new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("Ordinal"),
                    Kind: ColumnKind.Ordinal,
                    ScalarType: new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("BeginDate"),
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.Date),
                    IsNullable: false,
                    SourceJsonPath: new JsonPathExpression(
                        "$.addresses[*].periods[*].beginDate",
                        [
                            new JsonPathSegment.Property("addresses"),
                            new JsonPathSegment.AnyArrayElement(),
                            new JsonPathSegment.Property("periods"),
                            new JsonPathSegment.AnyArrayElement(),
                            new JsonPathSegment.Property("beginDate"),
                        ]
                    ),
                    TargetResource: null
                ),
            ],
            Constraints: []
        );

        var extensionTable = new DbTableModel(
            Table: new DbTableName(new DbSchemaName("sample"), "StudentExtension"),
            JsonScope: new JsonPathExpression(
                "$._ext.sample",
                [new JsonPathSegment.Property("_ext"), new JsonPathSegment.Property("sample")]
            ),
            Key: new TableKey(
                ConstraintName: "PK_StudentExtension",
                Columns: [new DbKeyColumn(new DbColumnName("DocumentId"), ColumnKind.ParentKeyPart)]
            ),
            Columns:
            [
                new DbColumnModel(
                    ColumnName: new DbColumnName("DocumentId"),
                    Kind: ColumnKind.ParentKeyPart,
                    ScalarType: new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    ColumnName: new DbColumnName("FavoriteColor"),
                    Kind: ColumnKind.Scalar,
                    ScalarType: new RelationalScalarType(ScalarKind.String),
                    IsNullable: true,
                    SourceJsonPath: new JsonPathExpression(
                        "$._ext.sample.favoriteColor",
                        [
                            new JsonPathSegment.Property("_ext"),
                            new JsonPathSegment.Property("sample"),
                            new JsonPathSegment.Property("favoriteColor"),
                        ]
                    ),
                    TargetResource: null
                ),
            ],
            Constraints: []
        );

        return new RelationalResourceModel(
            Resource: new QualifiedResourceName("Ed-Fi", "Student"),
            PhysicalSchema: new DbSchemaName("edfi"),
            StorageKind: ResourceStorageKind.RelationalTables,
            Root: rootTable,
            TablesInDependencyOrder: [rootTable, childTable, nestedTable, extensionTable],
            DocumentReferenceBindings: [],
            DescriptorEdgeSources: []
        );
    }

    private static RelationalResourceModel CreateModelWithNoTablesInDependencyOrder()
    {
        var model = CreateSupportedRootOnlyModel();

        return model with
        {
            TablesInDependencyOrder = [],
        };
    }

    private static RelationalResourceModel CreateModelWithNonRootResourceModelRoot()
    {
        var model = CreateSupportedRootOnlyModel();
        var rootTable = model.Root with
        {
            JsonScope = new JsonPathExpression("$.shadow", [new JsonPathSegment.Property("shadow")]),
        };

        return model with
        {
            Root = rootTable,
            TablesInDependencyOrder = [rootTable],
        };
    }

    private static RelationalResourceModel CreateModelWithUnsupportedKeyColumnKind()
    {
        var model = CreateSupportedRootOnlyModel();
        var rootTable = model.Root with
        {
            Key = new TableKey(
                ConstraintName: model.Root.Key.ConstraintName,
                Columns: [new DbKeyColumn(new DbColumnName("SchoolYear"), ColumnKind.Scalar)]
            ),
        };

        return model with
        {
            Root = rootTable,
            TablesInDependencyOrder = [rootTable],
        };
    }

    private static RelationalResourceModel CreateModelWithMissingDocumentReferenceFkColumn()
    {
        var model = CreateSingleTableModelCoveringWriteValueSourceKinds();
        var binding = model.DocumentReferenceBindings.Single() with
        {
            FkColumn = new DbColumnName("MissingSchool_DocumentId"),
        };

        return model with
        {
            DocumentReferenceBindings = [binding],
        };
    }

    private static RelationalResourceModel CreateModelWithMissingReferenceIdentityBindingColumn()
    {
        var model = CreateSingleTableModelCoveringWriteValueSourceKinds();
        var binding = model.DocumentReferenceBindings.Single() with
        {
            IdentityBindings =
            [
                new ReferenceIdentityBinding(
                    IdentityJsonPath: CreatePath(
                        "$.addresses[*].schoolReference.schoolId",
                        new JsonPathSegment.Property("addresses"),
                        new JsonPathSegment.AnyArrayElement(),
                        new JsonPathSegment.Property("schoolReference"),
                        new JsonPathSegment.Property("schoolId")
                    ),
                    ReferenceJsonPath: CreatePath(
                        "$.addresses[*].schoolReference.schoolId",
                        new JsonPathSegment.Property("addresses"),
                        new JsonPathSegment.AnyArrayElement(),
                        new JsonPathSegment.Property("schoolReference"),
                        new JsonPathSegment.Property("schoolId")
                    ),
                    Column: new DbColumnName("MissingSchoolId")
                ),
            ],
        };

        return model with
        {
            DocumentReferenceBindings = [binding],
        };
    }

    private static RelationalResourceModel CreateModelWithMissingDocumentReferenceBindingTable()
    {
        var model = CreateSingleTableModelCoveringWriteValueSourceKinds();
        var binding = model.DocumentReferenceBindings.Single() with
        {
            Table = new DbTableName(new DbSchemaName("edfi"), "MissingStudentAddress"),
        };

        return model with
        {
            DocumentReferenceBindings = [binding],
        };
    }

    private static RelationalResourceModel CreateModelWithMismatchedDocumentReferenceFkSourcePath()
    {
        var model = CreateProjectionMetadataResourceModel();
        var fkColumn = new DbColumnName("School_DocumentId");
        var rootTable = model.Root with
        {
            Columns = model
                .Root.Columns.Select(column =>
                    column.ColumnName.Equals(fkColumn)
                        ? column with
                        {
                            SourceJsonPath = CreatePath(
                                "$.studentUniqueId",
                                new JsonPathSegment.Property("studentUniqueId")
                            ),
                        }
                        : column
                )
                .ToArray(),
        };

        return model with
        {
            Root = rootTable,
            TablesInDependencyOrder = [rootTable],
        };
    }

    private static RelationalResourceModel CreateModelWithNonDocumentReferenceFkKind()
    {
        var model = CreateProjectionMetadataResourceModel();
        var fkColumn = new DbColumnName("School_DocumentId");
        var rootTable = model.Root with
        {
            Columns = model
                .Root.Columns.Select(column =>
                    column.ColumnName.Equals(fkColumn) ? column with { Kind = ColumnKind.Scalar } : column
                )
                .ToArray(),
        };

        return model with
        {
            Root = rootTable,
            TablesInDependencyOrder = [rootTable],
        };
    }

    private static RelationalResourceModel CreateModelWithNonStoredDocumentReferenceFkColumn()
    {
        var model = CreateProjectionMetadataResourceModel();
        var fkColumn = new DbColumnName("School_DocumentId");
        var rootTable = model.Root with
        {
            Columns = model
                .Root.Columns.Select(column =>
                    column.ColumnName.Equals(fkColumn)
                        ? column with
                        {
                            Storage = new ColumnStorage.UnifiedAlias(
                                CanonicalColumn: new DbColumnName("DocumentId"),
                                PresenceColumn: null
                            ),
                        }
                        : column
                )
                .ToArray(),
        };

        return model with
        {
            Root = rootTable,
            TablesInDependencyOrder = [rootTable],
        };
    }

    private static RelationalResourceModel CreateProjectionMetadataResourceModelWithNoIdentityBindings()
    {
        var model = CreateProjectionMetadataResourceModel();
        var binding = model.DocumentReferenceBindings.Single() with { IdentityBindings = [] };

        return model with
        {
            DocumentReferenceBindings = [binding],
        };
    }

    // Returns a model whose root table retains both `School_DocumentId` and `Calendar_DocumentId`
    // DocumentFk columns from the multi-binding fixture, but only the School DocumentReferenceBinding.
    // The compiler emits a single-source lookup; test code can then append a stray Calendar source
    // to SourcesInOrder and rely on the bindings-coverage check to flag it.
    private static RelationalResourceModel CreateProjectionMetadataResourceModelWithUnboundDocumentFkColumn()
    {
        var model = CreateRootMultiBindingReferenceProjectionResourceModel();
        var schoolBinding = model.DocumentReferenceBindings.Single(binding =>
            binding.FkColumn.Value == "School_DocumentId"
        );

        return model with
        {
            DocumentReferenceBindings = [schoolBinding],
        };
    }

    private static RelationalResourceModel CreateProjectionMetadataResourceModelWithMismatchedDocumentReferenceTargetResource()
    {
        return CreateModelWithDocumentReferenceBindingTargetResource(
            CreateProjectionMetadataResourceModel(),
            new QualifiedResourceName("Ed-Fi", "Calendar")
        );
    }

    private static RelationalResourceModel CreateModelWithMissingDescriptorEdgeFkColumn()
    {
        var model = CreateSingleTableModelCoveringWriteValueSourceKinds();
        var edgeSource = model.DescriptorEdgeSources.Single() with
        {
            FkColumn = new DbColumnName("MissingProgramTypeDescriptorId"),
        };

        return model with
        {
            DescriptorEdgeSources = [edgeSource],
        };
    }

    private static RelationalResourceModel CreateModelWithMissingDescriptorEdgeTable()
    {
        var model = CreateSingleTableModelCoveringWriteValueSourceKinds();
        var edgeSource = model.DescriptorEdgeSources.Single() with
        {
            Table = new DbTableName(new DbSchemaName("edfi"), "MissingStudentAddress"),
        };

        return model with
        {
            DescriptorEdgeSources = [edgeSource],
        };
    }

    private static RelationalResourceModel CreateModelWithNonDescriptorEdgeFkKind()
    {
        var model = CreateProjectionMetadataResourceModel();
        var descriptorColumnName = new DbColumnName("AcademicSubjectDescriptorId");
        var rootTable = model.Root with
        {
            Columns = model
                .Root.Columns.Select(column =>
                    column.ColumnName.Equals(descriptorColumnName)
                        ? column with
                        {
                            Kind = ColumnKind.Scalar,
                        }
                        : column
                )
                .ToArray(),
        };

        return model with
        {
            Root = rootTable,
            TablesInDependencyOrder = [rootTable],
        };
    }

    private static RelationalResourceModel CreateKeyUnifiedModelWithCanonicalReferenceIdentityBindingColumn()
    {
        var model = CreateKeyUnifiedReferenceProjectionResourceModel();
        var binding = model.DocumentReferenceBindings.Single();

        return model with
        {
            DocumentReferenceBindings =
            [
                binding with
                {
                    IdentityBindings =
                    [
                        new ReferenceIdentityBinding(
                            IdentityJsonPath: CreatePath(
                                "$.schoolReference.localSchoolYear",
                                new JsonPathSegment.Property("schoolReference"),
                                new JsonPathSegment.Property("localSchoolYear")
                            ),
                            ReferenceJsonPath: CreatePath(
                                "$.schoolReference.localSchoolYear",
                                new JsonPathSegment.Property("schoolReference"),
                                new JsonPathSegment.Property("localSchoolYear")
                            ),
                            Column: new DbColumnName("SchoolYearCanonical")
                        ),
                        .. binding.IdentityBindings.Skip(1),
                    ],
                },
            ],
        };
    }

    private static RelationalResourceModel CreateKeyUnifiedModelWithCanonicalDescriptorEdgeBindingColumn()
    {
        var model = CreateKeyUnifiedDescriptorProjectionResourceModel();
        var localDescriptorEdge = model.DescriptorEdgeSources[0];

        return model with
        {
            DescriptorEdgeSources =
            [
                localDescriptorEdge with
                {
                    FkColumn = new DbColumnName("SchoolYearTypeDescriptorIdCanonical"),
                },
                .. model.DescriptorEdgeSources.Skip(1),
            ],
        };
    }

    private static IReadOnlyDictionary<
        DbTableName,
        IReadOnlyDictionary<DbColumnName, int>
    > CreateHydrationColumnOrdinalsExcludingStorageOnlyColumns(DbTableModel tableModel)
    {
        Dictionary<DbColumnName, int> columnOrdinals = [];
        var ordinal = 0;

        foreach (var column in tableModel.Columns)
        {
            if (column.Kind is ColumnKind.ParentKeyPart || column.SourceJsonPath is not null)
            {
                columnOrdinals.Add(column.ColumnName, ordinal);
                ordinal++;
            }
        }

        return new Dictionary<DbTableName, IReadOnlyDictionary<DbColumnName, int>>
        {
            [tableModel.Table] = columnOrdinals,
        };
    }

    private static IReadOnlyList<DescriptorProjectionPlan> CompileDescriptorProjectionPlans(
        RelationalResourceModel model,
        SqlDialect dialect,
        IReadOnlyDictionary<DbTableName, IReadOnlyDictionary<DbColumnName, int>> columnOrdinalsByTable
    )
    {
        var compilerType = typeof(ReadPlanCompiler).Assembly.GetType(
            "EdFi.DataManagementService.Backend.Plans.DescriptorProjectionPlanCompiler",
            throwOnError: true
        )!;
        var compiler = Activator.CreateInstance(compilerType, dialect)!;
        var compileMethod = compilerType.GetMethod(nameof(ReadPlanCompiler.Compile))!;

        return (IReadOnlyList<DescriptorProjectionPlan>)
            compileMethod.Invoke(
                compiler,
                [
                    model,
                    KeysetTableConventions.GetKeysetTableContract(dialect),
                    new Dictionary<DbTableName, DbTableModel> { [model.Root.Table] = model.Root },
                    columnOrdinalsByTable,
                ]
            )!;
    }
}
