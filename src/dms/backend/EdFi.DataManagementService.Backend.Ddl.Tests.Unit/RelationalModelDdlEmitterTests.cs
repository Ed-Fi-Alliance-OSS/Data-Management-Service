// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Ddl.Tests.Unit;

// ═══════════════════════════════════════════════════════════════════
// People Auth View Availability Tests
// ═══════════════════════════════════════════════════════════════════

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_People_Auth_View_Availability
{
    private const string StudentViewName = "EducationOrganizationIdToStudentDocumentId";

    [Test]
    public void It_should_emit_people_views_when_shared_availability_is_satisfied()
    {
        var modelSet = AuthPeopleViewsFixture.Build(SqlDialect.Pgsql);
        var availability = AuthObjectDefinitions.GetPeopleAuthViewAvailability(
            modelSet.AuthEdOrgHierarchy,
            modelSet.ConcreteResourcesInNameOrder
        );

        availability.IsAvailable.Should().BeTrue();
        var ddl = EmitPgsql(modelSet);
        ddl.Should().Contain(StudentViewName);
        // The ReadChanges auth views share the same availability guard (DMS-1178).
        ddl.Should().Contain(StudentViewName + "IncludingDeletes");
    }

    [Test]
    public void It_should_not_emit_people_views_when_auth_hierarchy_is_missing_or_empty()
    {
        var modelSet = AuthPeopleViewsFixture.Build(SqlDialect.Pgsql);

        AssertPeopleViewsUnavailableWithoutMissingAssociations(modelSet with { AuthEdOrgHierarchy = null });
        AssertPeopleViewsUnavailableWithoutMissingAssociations(
            modelSet with
            {
                AuthEdOrgHierarchy = new AuthEdOrgHierarchy([]),
            }
        );
    }

    [Test]
    public void It_should_not_emit_people_views_when_required_association_resources_are_missing()
    {
        var modelSet = AuthPeopleViewsFixture.Build(SqlDialect.Pgsql);
        var missingResourceName = AuthObjectDefinitions.RequiredPeopleAuthAssociationResourceNames[0];
        var modelSetWithMissingAssociation = modelSet with
        {
            ConcreteResourcesInNameOrder =
            [
                .. modelSet.ConcreteResourcesInNameOrder.Where(concreteResource =>
                    concreteResource.ResourceKey.Resource.ResourceName != missingResourceName
                ),
            ],
        };
        var availability = AuthObjectDefinitions.GetPeopleAuthViewAvailability(
            modelSetWithMissingAssociation.AuthEdOrgHierarchy,
            modelSetWithMissingAssociation.ConcreteResourcesInNameOrder
        );

        availability.HasAuthEdOrgHierarchy.Should().BeTrue();
        availability.MissingAssociationResourceNames.Should().Equal(missingResourceName);
        availability.IsAvailable.Should().BeFalse();
        var ddl = EmitPgsql(modelSetWithMissingAssociation);
        ddl.Should().NotContain(StudentViewName);
        ddl.Should().NotContain("IncludingDeletes").And.NotContain("DeletedResponsibility");
    }

    [Test]
    public void It_should_not_emit_readchanges_views_when_tracked_change_tables_are_missing()
    {
        // The ReadChanges views additionally join tracked_changes_edfi tables; without the
        // tracked-change inventory the people views still emit but the ReadChanges views must not,
        // or the DDL would reference tables it never creates.
        var modelSet = AuthPeopleViewsFixture.Build(SqlDialect.Pgsql) with
        {
            TrackedChangeTablesInNameOrder = [],
        };

        AuthObjectDefinitions
            .HasReadChangesTrackedChangeTables(modelSet.TrackedChangeTablesInNameOrder)
            .Should()
            .BeFalse();
        var ddl = EmitPgsql(modelSet);
        ddl.Should().Contain(StudentViewName);
        ddl.Should().NotContain("IncludingDeletes").And.NotContain("DeletedResponsibility");
    }

    [Test]
    public void It_should_not_emit_readchanges_views_when_one_tracked_change_table_is_missing()
    {
        // HasReadChangesTrackedChangeTables requires all five association tables; a single missing
        // table must suppress every ReadChanges view, not just the arms that join it.
        var modelSet = AuthPeopleViewsFixture.Build(SqlDialect.Pgsql);
        var missingTableName = AuthObjectDefinitions.RequiredPeopleAuthAssociationResourceNames[^1];
        var modelSetWithMissingTrackedTable = modelSet with
        {
            TrackedChangeTablesInNameOrder =
            [
                .. modelSet.TrackedChangeTablesInNameOrder.Where(trackedChangeTable =>
                    trackedChangeTable.Table.Name != missingTableName
                ),
            ],
        };
        modelSetWithMissingTrackedTable
            .TrackedChangeTablesInNameOrder.Should()
            .HaveCount(modelSet.TrackedChangeTablesInNameOrder.Count - 1);

        AuthObjectDefinitions
            .HasReadChangesTrackedChangeTables(modelSetWithMissingTrackedTable.TrackedChangeTablesInNameOrder)
            .Should()
            .BeFalse();
        var ddl = EmitPgsql(modelSetWithMissingTrackedTable);
        ddl.Should().Contain(StudentViewName);
        ddl.Should().NotContain("IncludingDeletes").And.NotContain("DeletedResponsibility");
    }

    [Test]
    public void It_should_not_count_tracked_change_tables_from_other_schemas()
    {
        // The guard matches on schema AND name: the views join tracked_changes_edfi.* tables, so a
        // same-named association table in another tracked-change schema must not satisfy it.
        var modelSet = AuthPeopleViewsFixture.Build(SqlDialect.Pgsql);
        var movedTableName = AuthObjectDefinitions.RequiredPeopleAuthAssociationResourceNames[0];
        var trackedChangeTables = modelSet
            .TrackedChangeTablesInNameOrder.Select(trackedChangeTable =>
                trackedChangeTable.Table.Name == movedTableName
                    ? trackedChangeTable with
                    {
                        Table = trackedChangeTable.Table with
                        {
                            Schema = new DbSchemaName("tracked_changes_ext"),
                        },
                    }
                    : trackedChangeTable
            )
            .ToList();

        AuthObjectDefinitions.HasReadChangesTrackedChangeTables(trackedChangeTables).Should().BeFalse();
    }

    private static void AssertPeopleViewsUnavailableWithoutMissingAssociations(
        DerivedRelationalModelSet modelSet
    )
    {
        var availability = AuthObjectDefinitions.GetPeopleAuthViewAvailability(
            modelSet.AuthEdOrgHierarchy,
            modelSet.ConcreteResourcesInNameOrder
        );

        availability.HasAuthEdOrgHierarchy.Should().BeFalse();
        availability.MissingAssociationResourceNames.Should().BeEmpty();
        availability.IsAvailable.Should().BeFalse();
        EmitPgsql(modelSet).Should().NotContain(StudentViewName);
    }

    private static string EmitPgsql(DerivedRelationalModelSet modelSet)
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Pgsql);
        var emitter = new RelationalModelDdlEmitter(dialect);

        return emitter.Emit(modelSet);
    }
}

// ═══════════════════════════════════════════════════════════════════
// Phase Ordering Tests
// ═══════════════════════════════════════════════════════════════════

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_Pgsql_And_Foreign_Keys
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Pgsql);
        var emitter = new RelationalModelDdlEmitter(dialect);
        var modelSet = ForeignKeyFixture.Build(dialect.Rules.Dialect);

        _ddl = emitter.Emit(modelSet);
    }

    [Test]
    public void It_should_emit_schemas_first()
    {
        _ddl.Should().Contain("CREATE SCHEMA IF NOT EXISTS");
    }

    [Test]
    public void It_should_emit_foreign_keys_after_tables()
    {
        // RelationalModelDdlEmitter does not emit phase comment markers (unlike CoreDdlEmitter).
        // We verify ordering by finding first occurrence of each DDL construct.
        var schemaIndex = _ddl.IndexOf("CREATE SCHEMA");
        var tableIndex = _ddl.IndexOf("CREATE TABLE");
        var fkIndex = _ddl.IndexOf("ALTER TABLE");

        // First verify each construct is present
        schemaIndex.Should().BeGreaterOrEqualTo(0, "expected CREATE SCHEMA in DDL");
        tableIndex.Should().BeGreaterOrEqualTo(0, "expected CREATE TABLE in DDL");
        fkIndex.Should().BeGreaterOrEqualTo(0, "expected ALTER TABLE in DDL");

        // Then verify ordering: schemas before tables, tables before FKs
        schemaIndex.Should().BeLessThan(tableIndex);
        tableIndex.Should().BeLessThan(fkIndex);
    }

    [Test]
    public void It_should_not_include_foreign_keys_in_create_table()
    {
        var createTableEndIndex = _ddl.IndexOf(");", _ddl.IndexOf("CREATE TABLE"));
        var firstFkIndex = _ddl.IndexOf("FOREIGN KEY");

        firstFkIndex.Should().BeGreaterOrEqualTo(0, "expected at least one FOREIGN KEY in emitted DDL");
        firstFkIndex.Should().BeGreaterThan(createTableEndIndex);
    }

    [Test]
    public void It_should_emit_foreign_keys_with_alter_table()
    {
        _ddl.Should().Contain("ALTER TABLE");
        _ddl.Should().Contain("ADD CONSTRAINT");
        _ddl.Should().Contain("FOREIGN KEY");
        _ddl.Should().Contain("REFERENCES");
    }
}

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_Mssql_And_Foreign_Keys
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Mssql);
        var emitter = new RelationalModelDdlEmitter(dialect);
        var modelSet = ForeignKeyFixture.Build(dialect.Rules.Dialect);

        _ddl = emitter.Emit(modelSet);
    }

    [Test]
    public void It_should_emit_foreign_keys_after_tables()
    {
        var tableIndex = _ddl.IndexOf("CREATE TABLE");
        var fkIndex = _ddl.IndexOf("ALTER TABLE");

        tableIndex.Should().BeGreaterOrEqualTo(0, "expected CREATE TABLE in DDL");
        fkIndex.Should().BeGreaterOrEqualTo(0, "expected ALTER TABLE in DDL");
        tableIndex.Should().BeLessThan(fkIndex);
    }

    [Test]
    public void It_should_not_include_foreign_keys_in_create_table()
    {
        var createTableEndIndex = _ddl.IndexOf(");", _ddl.IndexOf("CREATE TABLE"));
        var firstFkIndex = _ddl.IndexOf("FOREIGN KEY");

        firstFkIndex.Should().BeGreaterOrEqualTo(0, "expected at least one FOREIGN KEY in emitted DDL");
        firstFkIndex.Should().BeGreaterThan(createTableEndIndex);
    }

    [Test]
    public void It_should_emit_schemas_first()
    {
        // MSSQL uses IF NOT EXISTS pattern wrapped in EXEC
        _ddl.Should().Contain("CREATE SCHEMA");
    }

    [Test]
    public void It_should_emit_foreign_keys_with_alter_table()
    {
        _ddl.Should().Contain("ALTER TABLE");
        _ddl.Should().Contain("ADD CONSTRAINT");
        _ddl.Should().Contain("FOREIGN KEY");
        _ddl.Should().Contain("REFERENCES");
    }
}

// ═══════════════════════════════════════════════════════════════════
// Unbounded String Tests
// ═══════════════════════════════════════════════════════════════════

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_Pgsql_And_Unbounded_String
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Pgsql);
        var emitter = new RelationalModelDdlEmitter(dialect);
        var modelSet = UnboundedStringFixture.Build(dialect.Rules.Dialect);

        _ddl = emitter.Emit(modelSet);
    }

    [Test]
    public void It_should_emit_varchar_without_max_suffix()
    {
        _ddl.Should().Contain("\"UnboundedColumn\" varchar NOT NULL");
    }

    [Test]
    public void It_should_not_emit_varchar_max_for_postgresql()
    {
        _ddl.Should().NotContain("varchar(max)");
    }
}

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_Mssql_And_Unbounded_String
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Mssql);
        var emitter = new RelationalModelDdlEmitter(dialect);
        var modelSet = UnboundedStringFixture.Build(dialect.Rules.Dialect);

        _ddl = emitter.Emit(modelSet);
    }

    [Test]
    public void It_should_emit_nvarchar_max_for_unbounded_string()
    {
        _ddl.Should().Contain("[UnboundedColumn] nvarchar(max) NOT NULL");
    }

    [Test]
    public void It_should_not_emit_bare_nvarchar()
    {
        _ddl.Should().NotContain("nvarchar NOT NULL");
    }
}

// ═══════════════════════════════════════════════════════════════════
// Abstract Identity Table Tests
// ═══════════════════════════════════════════════════════════════════

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_Pgsql_And_Abstract_Identity_Table
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Pgsql);
        var emitter = new RelationalModelDdlEmitter(dialect);
        var modelSet = AbstractIdentityTableFixture.Build(dialect.Rules.Dialect);

        _ddl = emitter.Emit(modelSet);
    }

    [Test]
    public void It_should_emit_abstract_identity_table()
    {
        _ddl.Should().Contain("CREATE TABLE IF NOT EXISTS \"edfi\".\"EducationOrganizationIdentity\"");
    }

    [Test]
    public void It_should_include_discriminator_column()
    {
        _ddl.Should().Contain("\"Discriminator\"");
    }

    [Test]
    public void It_should_include_primary_key()
    {
        _ddl.Should().Contain("PRIMARY KEY");
    }

    [Test]
    public void It_should_include_discriminator_as_not_null()
    {
        // Discriminator column must be NOT NULL to ensure every row identifies its concrete type.
        _ddl.Should().MatchRegex(@"""Discriminator""\s+\w+.*NOT NULL");
    }

    [Test]
    public void It_should_include_ResourceKeyId_as_a_non_null_smallint()
    {
        _ddl.Should().Contain("\"ResourceKeyId\" smallint NOT NULL");
    }
}

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_Mssql_And_Abstract_Identity_Table
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Mssql);
        var emitter = new RelationalModelDdlEmitter(dialect);
        var modelSet = AbstractIdentityTableFixture.Build(dialect.Rules.Dialect);

        _ddl = emitter.Emit(modelSet);
    }

    [Test]
    public void It_should_emit_abstract_identity_table()
    {
        // MSSQL uses IF OBJECT_ID for table existence check
        _ddl.Should().Contain("[EducationOrganizationIdentity]");
        _ddl.Should().Contain("IF OBJECT_ID");
    }

    [Test]
    public void It_should_include_discriminator_column()
    {
        _ddl.Should().Contain("[Discriminator]");
    }

    [Test]
    public void It_should_include_primary_key()
    {
        _ddl.Should().Contain("PRIMARY KEY");
    }

    [Test]
    public void It_should_include_discriminator_as_not_null()
    {
        // Discriminator column must be NOT NULL to ensure every row identifies its concrete type.
        _ddl.Should().MatchRegex(@"\[Discriminator\]\s+\w+.*NOT NULL");
    }

    [Test]
    public void It_should_include_ResourceKeyId_as_a_non_null_smallint()
    {
        _ddl.Should().Contain("[ResourceKeyId] smallint NOT NULL");
    }
}

// ═══════════════════════════════════════════════════════════════════
// Abstract Union View Tests
// ═══════════════════════════════════════════════════════════════════

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_Pgsql_And_Abstract_Union_View
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Pgsql);
        var emitter = new RelationalModelDdlEmitter(dialect);
        var modelSet = AbstractUnionViewFixture.Build(dialect.Rules.Dialect);

        _ddl = emitter.Emit(modelSet);
    }

    [Test]
    public void It_should_emit_create_or_replace_view()
    {
        _ddl.Should().Contain("CREATE OR REPLACE VIEW");
    }

    [Test]
    public void It_should_include_union_all()
    {
        _ddl.Should().Contain("UNION ALL");
    }

    [Test]
    public void It_should_include_all_union_arms()
    {
        // Both concrete table names should appear in the view's FROM clauses
        _ddl.Should().Contain("\"School\"");
        _ddl.Should().Contain("\"LocalEducationAgency\"");
    }

    [Test]
    public void It_should_emit_views_after_tables_and_indexes()
    {
        var tableIndex = _ddl.IndexOf("CREATE TABLE");
        var viewIndex = _ddl.IndexOf("CREATE OR REPLACE VIEW");

        tableIndex.Should().BeGreaterOrEqualTo(0, "expected CREATE TABLE in DDL");
        viewIndex.Should().BeGreaterOrEqualTo(0, "expected CREATE OR REPLACE VIEW in DDL");
        viewIndex.Should().BeGreaterThan(tableIndex);
    }

    [Test]
    public void It_should_emit_discriminator_literal_with_postgresql_cast()
    {
        _ddl.Should().Contain("'School'::varchar");
    }

    [Test]
    public void It_should_emit_each_arms_resource_key_as_a_smallint_literal_ahead_of_the_discriminator()
    {
        _ddl.Should()
            .Contain("42::smallint AS \"ResourceKeyId\", 'School'::varchar(50) AS \"Discriminator\"");
        _ddl.Should()
            .Contain(
                "43::smallint AS \"ResourceKeyId\", 'LocalEducationAgency'::varchar(50) AS \"Discriminator\""
            );
    }
}

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_Mssql_And_Abstract_Union_View
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Mssql);
        var emitter = new RelationalModelDdlEmitter(dialect);
        var modelSet = AbstractUnionViewFixture.Build(dialect.Rules.Dialect);

        _ddl = emitter.Emit(modelSet);
    }

    [Test]
    public void It_should_emit_create_or_alter_view()
    {
        _ddl.Should().Contain("CREATE OR ALTER VIEW");
    }

    [Test]
    public void It_should_include_union_all()
    {
        _ddl.Should().Contain("UNION ALL");
    }

    [Test]
    public void It_should_include_all_union_arms()
    {
        // Both concrete table names should appear in the view's FROM clauses
        _ddl.Should().Contain("[School]");
        _ddl.Should().Contain("[LocalEducationAgency]");
    }

    [Test]
    public void It_should_emit_discriminator_literal_with_sql_server_cast()
    {
        _ddl.Should().Contain("CAST(N'School' AS nvarchar(");
    }

    [Test]
    public void It_should_emit_each_arms_resource_key_as_a_smallint_literal_ahead_of_the_discriminator()
    {
        _ddl.Should()
            .Contain(
                "CAST(42 AS smallint) AS [ResourceKeyId], CAST(N'School' AS nvarchar(50)) AS [Discriminator]"
            );
        _ddl.Should()
            .Contain(
                "CAST(43 AS smallint) AS [ResourceKeyId], CAST(N'LocalEducationAgency' AS nvarchar(50)) AS [Discriminator]"
            );
    }

    [Test]
    public void It_should_emit_views_after_tables()
    {
        var tableIndex = _ddl.IndexOf("CREATE TABLE");
        var viewIndex = _ddl.IndexOf("CREATE OR ALTER VIEW");

        tableIndex.Should().BeGreaterOrEqualTo(0, "expected CREATE TABLE in DDL");
        viewIndex.Should().BeGreaterOrEqualTo(0, "expected CREATE OR ALTER VIEW in DDL");
        viewIndex.Should().BeGreaterThan(tableIndex);
    }
}

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_Mssql_And_Unbounded_String_In_Union_View
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Mssql);
        var emitter = new RelationalModelDdlEmitter(dialect);
        var modelSet = UnboundedStringUnionViewFixture.Build(dialect.Rules.Dialect);

        _ddl = emitter.Emit(modelSet);
    }

    [Test]
    public void It_should_emit_unbounded_string_cast_with_nvarchar_max()
    {
        // MssqlDialect.RenderColumnType should emit nvarchar(max) for unbounded strings
        _ddl.Should().Contain("CAST(N'TestValue' AS nvarchar(max))");
    }
}

// ═══════════════════════════════════════════════════════════════════
// Abstract Identity Table FK Tests
// ═══════════════════════════════════════════════════════════════════

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_Pgsql_And_Abstract_Identity_Table_FK
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Pgsql);
        var emitter = new RelationalModelDdlEmitter(dialect);
        var modelSet = AbstractIdentityTableFkFixture.Build(dialect.Rules.Dialect);

        _ddl = emitter.Emit(modelSet);
    }

    [Test]
    public void It_should_emit_fk_from_abstract_identity_table_to_dms_document()
    {
        // Design requirement: abstract identity tables must have FK to dms.Document
        _ddl.Should().Contain("FK_TestIdentity_DocumentResourceKey");
        _ddl.Should().Contain("REFERENCES \"dms\".\"Document\"");
    }

    [Test]
    public void It_should_reference_the_document_resource_candidate_key()
    {
        _ddl.Should()
            .MatchRegex(
                @"FOREIGN KEY \(""DocumentId"", ""ResourceKeyId""\)\s+REFERENCES ""dms"".""Document"" \(""DocumentId"", ""ResourceKeyId""\)"
            );
    }

    [Test]
    public void It_should_not_emit_the_DocumentId_only_document_fk()
    {
        _ddl.Should().NotMatchRegex(@"FK_TestIdentity_Document(?!ResourceKey)");
    }

    [Test]
    public void It_should_emit_abstract_identity_table_fk_in_phase_4()
    {
        // FK emission for abstract identity tables should come after table creation
        var tableIndex = _ddl.IndexOf("CREATE TABLE IF NOT EXISTS \"edfi\".\"TestIdentity\"");
        var fkIndex = _ddl.IndexOf("FK_TestIdentity_DocumentResourceKey");

        tableIndex.Should().BeGreaterOrEqualTo(0, "expected identity table CREATE TABLE in DDL");
        fkIndex.Should().BeGreaterOrEqualTo(0, "expected identity table FK in DDL");
        fkIndex.Should().BeGreaterThan(tableIndex);
    }

    [Test]
    public void It_should_emit_fk_with_cascade_delete()
    {
        // Abstract identity table FK to dms.Document must use CASCADE delete
        // so rows are cleaned up when the Document is deleted.
        _ddl.Should().Contain("ON DELETE CASCADE");
    }

    [Test]
    public void It_should_follow_fk_naming_convention()
    {
        // FK constraint should follow FK_{TableName}_{TargetTableName} convention.
        _ddl.Should().MatchRegex(@"CONSTRAINT\s+""FK_TestIdentity_DocumentResourceKey""");
    }
}

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_Mssql_And_Abstract_Identity_Table_FK
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Mssql);
        var emitter = new RelationalModelDdlEmitter(dialect);
        var modelSet = AbstractIdentityTableFkFixture.Build(dialect.Rules.Dialect);

        _ddl = emitter.Emit(modelSet);
    }

    [Test]
    public void It_should_emit_fk_from_abstract_identity_table_to_dms_document()
    {
        // Design requirement: abstract identity tables must have FK to dms.Document
        _ddl.Should().Contain("FK_TestIdentity_DocumentResourceKey");
        _ddl.Should().Contain("REFERENCES [dms].[Document]");
    }

    [Test]
    public void It_should_reference_the_document_resource_candidate_key()
    {
        _ddl.Should()
            .MatchRegex(
                @"FOREIGN KEY \(\[DocumentId\], \[ResourceKeyId\]\)\s+REFERENCES \[dms\]\.\[Document\] \(\[DocumentId\], \[ResourceKeyId\]\)"
            );
    }

    [Test]
    public void It_should_not_emit_the_DocumentId_only_document_fk()
    {
        _ddl.Should().NotMatchRegex(@"FK_TestIdentity_Document(?!ResourceKey)");
    }

    [Test]
    public void It_should_emit_abstract_identity_table_fk_in_phase_4()
    {
        // FK emission for abstract identity tables should come after table creation
        var tableIndex = _ddl.IndexOf("CREATE TABLE [edfi].[TestIdentity]");
        var fkIndex = _ddl.IndexOf("FK_TestIdentity_DocumentResourceKey");

        tableIndex.Should().BeGreaterOrEqualTo(0, "expected identity table CREATE TABLE in DDL");
        fkIndex.Should().BeGreaterOrEqualTo(0, "expected identity table FK in DDL");
        fkIndex.Should().BeGreaterThan(tableIndex);
    }

    [Test]
    public void It_should_emit_fk_with_cascade_delete()
    {
        // Abstract identity table FK to dms.Document must use CASCADE delete
        // so rows are cleaned up when the Document is deleted.
        _ddl.Should().Contain("ON DELETE CASCADE");
    }

    [Test]
    public void It_should_follow_fk_naming_convention()
    {
        // FK constraint should follow FK_{TableName}_{TargetTableName} convention.
        _ddl.Should().MatchRegex(@"CONSTRAINT\s+\[FK_TestIdentity_DocumentResourceKey\]");
    }
}

// ═══════════════════════════════════════════════════════════════════
// Abstract Identity Trigger Tests
// ═══════════════════════════════════════════════════════════════════

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_Pgsql_And_Abstract_Identity_Trigger
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Pgsql);
        var emitter = new RelationalModelDdlEmitter(dialect);
        var modelSet = AbstractIdentityTriggerFixture.Build(dialect.Rules.Dialect);

        _ddl = emitter.Emit(modelSet);
    }

    [Test]
    public void It_should_insert_the_resource_key_id_value_before_the_discriminator()
    {
        _ddl.Should()
            .Contain(
                "INSERT INTO \"edfi\".\"EducationOrganizationIdentity\" (\"DocumentId\", \"EducationOrganizationId\", \"SchoolYear\", \"ResourceKeyId\", \"Discriminator\")"
            );
        _ddl.Should()
            .Contain(
                "VALUES (NEW.\"DocumentId\", NEW.\"SchoolId\", NEW.\"SchoolYear\", 4242, 'Ed-Fi:School')"
            );
    }

    [Test]
    public void It_should_update_only_identity_columns_on_conflict()
    {
        _ddl.Should()
            .Contain(
                "DO UPDATE SET \"EducationOrganizationId\" = EXCLUDED.\"EducationOrganizationId\", \"SchoolYear\" = EXCLUDED.\"SchoolYear\";"
            );
    }

    [Test]
    public void It_should_compose_identity_diff_terms_with_or_for_multi_column_identities()
    {
        _ddl.Should()
            .Contain(
                "IF TG_OP = 'INSERT' OR (OLD.\"SchoolId\" IS DISTINCT FROM NEW.\"SchoolId\" OR OLD.\"SchoolYear\" IS DISTINCT FROM NEW.\"SchoolYear\") THEN"
            );
    }
}

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_Mssql_And_Abstract_Identity_Trigger
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Mssql);
        var emitter = new RelationalModelDdlEmitter(dialect);
        var modelSet = AbstractIdentityTriggerFixture.Build(dialect.Rules.Dialect);

        _ddl = emitter.Emit(modelSet);
    }

    [Test]
    public void It_should_insert_the_resource_key_id_value_before_the_discriminator()
    {
        _ddl.Should()
            .Contain(
                "INSERT INTO [edfi].[EducationOrganizationIdentity] ([DocumentId], [EducationOrganizationId], [SchoolYear], [ResourceKeyId], [Discriminator])"
            );
        _ddl.Should().Contain("SELECT s.[DocumentId], s.[SchoolId], s.[SchoolYear], 4242, N'Ed-Fi:School'");
    }

    [Test]
    public void It_should_gate_maintenance_with_changed_docs_value_diff()
    {
        _ddl.Should().Contain("ELSE IF (UPDATE([SchoolId]) OR UPDATE([SchoolYear]))");
        _ddl.Should().Contain("DECLARE @changedDocs TABLE");

        var worksetStart = _ddl.IndexOf("INSERT INTO @changedDocs", StringComparison.Ordinal);
        worksetStart.Should().BeGreaterOrEqualTo(0);

        var worksetEnd = _ddl.IndexOf(';', worksetStart);
        worksetEnd
            .Should()
            .BeGreaterThan(
                worksetStart,
                "@changedDocs INSERT must terminate before any subsequent statement"
            );

        var worksetStatement = _ddl.Substring(worksetStart, worksetEnd - worksetStart);
        worksetStatement
            .Should()
            .Contain(
                "i.[SchoolId] <> d.[SchoolId]",
                "value-diff filter must live inside the @changedDocs INSERT WHERE clause"
            );
        worksetStatement.Should().Contain("i.[SchoolYear] <> d.[SchoolYear]");

        _ddl.IndexOf("IF EXISTS (SELECT 1 FROM @changedDocs)", worksetEnd, StringComparison.Ordinal)
            .Should()
            .BeGreaterThan(
                worksetEnd,
                "maintenance must consume the @changedDocs workset after it is populated"
            );
        _ddl.IndexOf(
                "INNER JOIN @changedDocs cd ON cd.[DocumentId] = i.[DocumentId]",
                worksetEnd,
                StringComparison.Ordinal
            )
            .Should()
            .BeGreaterThan(worksetEnd);
    }

    [Test]
    public void It_should_update_only_identity_columns()
    {
        var setLines = _ddl.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("SET ", StringComparison.Ordinal) && line.Contains(" = "))
            .ToArray();

        setLines.Should().NotBeEmpty();
        setLines.Should().AllSatisfy(line => line.Should().Contain("[EducationOrganizationId]"));
        setLines.Should().AllSatisfy(line => line.Should().NotContainAny("ResourceKeyId", "Discriminator"));
    }
}

// ═══════════════════════════════════════════════════════════════════
// All-Or-None CHECK Constraint Tests
// ═══════════════════════════════════════════════════════════════════

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_Pgsql_And_AllOrNone_CHECK_Constraint
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Pgsql);
        var emitter = new RelationalModelDdlEmitter(dialect);
        var modelSet = AllOrNoneCheckFixture.Build(dialect.Rules.Dialect);

        _ddl = emitter.Emit(modelSet);
    }

    [Test]
    public void It_should_emit_check_constraint_with_bidirectional_all_or_none()
    {
        // Bidirectional: (all NULL) OR (all NOT NULL)
        _ddl.Should().Contain("CHK_Reference_AllOrNone");
        _ddl.Should().Contain("CHECK");
    }

    [Test]
    public void It_should_require_fk_null_when_deps_null()
    {
        // First clause: FK IS NULL AND all deps IS NULL
        _ddl.Should().Contain("\"Reference_DocumentId\" IS NULL");
        _ddl.Should().Contain("\"Reference_IdentityPart1\" IS NULL");
        _ddl.Should().Contain("\"Reference_IdentityPart2\" IS NULL");
    }

    [Test]
    public void It_should_require_fk_not_null_when_deps_not_null()
    {
        // Second clause: FK IS NOT NULL AND all deps IS NOT NULL
        _ddl.Should().Contain("\"Reference_DocumentId\" IS NOT NULL");
        _ddl.Should().Contain("\"Reference_IdentityPart1\" IS NOT NULL");
        _ddl.Should().Contain("\"Reference_IdentityPart2\" IS NOT NULL");
    }

    [Test]
    public void It_should_use_or_between_all_null_and_all_not_null_clauses()
    {
        // Format: (all NULL) OR (all NOT NULL)
        // Use [\s\S]* instead of .* to match across newlines in multiline CHECK expressions
        _ddl.Should()
            .MatchRegex(
                @"IS NULL[\s\S]*AND[\s\S]*IS NULL[\s\S]*\)\s*OR\s*\([\s\S]*IS NOT NULL[\s\S]*AND[\s\S]*IS NOT NULL"
            );
    }
}

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_Mssql_And_AllOrNone_CHECK_Constraint
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Mssql);
        var emitter = new RelationalModelDdlEmitter(dialect);
        var modelSet = AllOrNoneCheckFixture.Build(dialect.Rules.Dialect);

        _ddl = emitter.Emit(modelSet);
    }

    [Test]
    public void It_should_emit_check_constraint_with_bidirectional_all_or_none()
    {
        // Bidirectional: (all NULL) OR (all NOT NULL)
        _ddl.Should().Contain("CHK_Reference_AllOrNone");
        _ddl.Should().Contain("CHECK");
    }

    [Test]
    public void It_should_require_fk_null_when_deps_null()
    {
        // First clause: FK IS NULL AND all deps IS NULL
        _ddl.Should().Contain("[Reference_DocumentId] IS NULL");
        _ddl.Should().Contain("[Reference_IdentityPart1] IS NULL");
        _ddl.Should().Contain("[Reference_IdentityPart2] IS NULL");
    }

    [Test]
    public void It_should_require_fk_not_null_when_deps_not_null()
    {
        // Second clause: FK IS NOT NULL AND all deps IS NOT NULL
        _ddl.Should().Contain("[Reference_DocumentId] IS NOT NULL");
        _ddl.Should().Contain("[Reference_IdentityPart1] IS NOT NULL");
        _ddl.Should().Contain("[Reference_IdentityPart2] IS NOT NULL");
    }

    [Test]
    public void It_should_use_or_between_all_null_and_all_not_null_clauses()
    {
        // Format: (all NULL) OR (all NOT NULL)
        // Use [\s\S]* instead of .* to match across newlines in multiline CHECK expressions
        _ddl.Should()
            .MatchRegex(
                @"IS NULL[\s\S]*AND[\s\S]*IS NULL[\s\S]*\)\s*OR\s*\([\s\S]*IS NOT NULL[\s\S]*AND[\s\S]*IS NOT NULL"
            );
    }
}

// ═══════════════════════════════════════════════════════════════════
// Trigger Tests
// ═══════════════════════════════════════════════════════════════════

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_Pgsql_And_Triggers
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Pgsql);
        var emitter = new RelationalModelDdlEmitter(dialect);
        var modelSet = TriggerFixture.Build(dialect.Rules.Dialect);

        _ddl = emitter.Emit(modelSet);
    }

    [Test]
    public void It_should_emit_document_stamping_trigger_function()
    {
        _ddl.Should().Contain("CREATE OR REPLACE FUNCTION");
        _ddl.Should().Contain("RETURNS TRIGGER");
    }

    [Test]
    public void It_should_emit_document_stamping_trigger_with_delete_prevision_in_drop_then_create_pattern()
    {
        // Design requires DROP + CREATE pattern, not CREATE OR REPLACE TRIGGER (ddl-generation.md:260-262)
        _ddl.Should().Contain("DROP TRIGGER IF EXISTS");
        _ddl.Should().Contain("CREATE TRIGGER");
        _ddl.Should().NotContain("CREATE OR REPLACE TRIGGER");
        _ddl.Should().Contain("EXECUTE FUNCTION");
    }

    [Test]
    public void It_should_emit_plpgsql_language()
    {
        _ddl.Should().Contain("$func$ LANGUAGE plpgsql");
    }

    [Test]
    public void It_should_emit_return_new()
    {
        _ddl.Should().Contain("RETURN NEW;");
    }
}

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_Mssql_And_Triggers
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Mssql);
        var emitter = new RelationalModelDdlEmitter(dialect);
        var modelSet = TriggerFixture.Build(dialect.Rules.Dialect);

        _ddl = emitter.Emit(modelSet);
    }

    [Test]
    public void It_should_never_touch_the_root_creation_timestamp_from_child_or_extension_triggers()
    {
        // The stamping fixture is the one model with nested child and _ext stamp triggers; its tables
        // are dialect-neutral, so it is emitted here as SQL Server.
        var ddl = new RelationalModelDdlEmitter(SqlDialectFactory.Create(SqlDialect.Mssql)).Emit(
            PgsqlDocumentStampingFixture.Build() with
            {
                Dialect = SqlDialect.Mssql,
            }
        );

        foreach (
            var tableName in new[]
            {
                "SchoolAddress",
                "SchoolExtension",
                "SchoolAddressPeriod",
                "SchoolExtensionAddress",
            }
        )
        {
            var triggerStart = ddl.IndexOf(
                $"CREATE OR ALTER TRIGGER [edfi].[TR_{tableName}_Stamp]",
                StringComparison.Ordinal
            );
            triggerStart.Should().BeGreaterOrEqualTo(0, "expected a stamp trigger for {0}", tableName);
            var triggerEnd = ddl.IndexOf("\nGO", triggerStart, StringComparison.Ordinal);
            var triggerBody = ddl[triggerStart..triggerEnd];

            triggerBody.Should().Contain("UPDATE r");
            triggerBody.Should().NotContain("ContentCreatedAt");
        }
    }

    [Test]
    public void It_should_emit_document_stamping_create_or_alter_trigger()
    {
        _ddl.Should().Contain("CREATE OR ALTER TRIGGER");
    }

    [Test]
    public void It_should_emit_document_stamping_after_insert_update_delete_prevision()
    {
        _ddl.Should().Contain("AFTER INSERT, UPDATE");
    }

    [Test]
    public void It_should_emit_set_nocount_on()
    {
        _ddl.Should().Contain("SET NOCOUNT ON;");
    }
}

// ═══════════════════════════════════════════════════════════════════
// Determinism Tests
// ═══════════════════════════════════════════════════════════════════

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_Pgsql_DocumentStamping
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Pgsql);
        var emitter = new RelationalModelDdlEmitter(dialect);
        var modelSet = PgsqlDocumentStampingFixture.Build();

        _ddl = emitter.Emit(modelSet);
    }

    [Test]
    public void It_should_copy_the_document_version_and_initialize_the_root_timestamp_on_insert()
    {
        var insertBranch = ExtractPlpgsqlSegment(
            GetRootStampFunctionBody(),
            "IF TG_OP = 'INSERT' THEN",
            "ELSIF TG_OP = 'UPDATE' THEN"
        );

        insertBranch.Should().Contain("SELECT \"ContentVersion\"");
        insertBranch.Should().Contain("FROM \"dms\".\"Document\"");
        insertBranch.Should().Contain("WHERE \"DocumentId\" = NEW.\"DocumentId\"");
        insertBranch.Should().Contain("INTO STRICT _stampedContentVersion");
        insertBranch.Should().Contain("NEW.\"ContentVersion\" := _stampedContentVersion;");
        insertBranch.Should().Contain("NEW.\"ContentLastModifiedAt\" := now();");
        insertBranch.Should().Contain("NEW.\"ContentCreatedAt\" := NEW.\"ContentLastModifiedAt\";");
        insertBranch.Should().NotContain("SELECT \"ContentVersion\", \"ContentLastModifiedAt\"");
        insertBranch.Should().NotContain("nextval");
    }

    [Test]
    public void It_should_stamp_the_root_from_child_write_versions()
    {
        // A statement over several documents keeps the set-based shape: one stamp per affected
        // document, and the root mirror written from the captured versions.
        var functionBody = GetPerEventStampFunctionBody("SchoolAddress", "ins");

        var worksetStart = functionBody.IndexOf(
            "SELECT array_agg(a.\"DocumentId\") INTO _affectedDocumentIds",
            StringComparison.Ordinal
        );
        var stampedStart = functionBody.IndexOf("WITH stamped AS (", StringComparison.Ordinal);

        worksetStart
            .Should()
            .BeGreaterOrEqualTo(
                0,
                "the child stamp function must build a deduped affected-document workset before stamping"
            );
        stampedStart.Should().BeGreaterThan(worksetStart);

        var nextvalStart = functionBody.IndexOf(
            "SET \"ContentVersion\" = nextval('\"dms\".\"ChangeVersionSequence\"')",
            stampedStart,
            StringComparison.Ordinal
        );
        var worksetJoinStart = functionBody.IndexOf(
            "FROM unnest(_affectedDocumentIds) AS a(\"DocumentId\")",
            stampedStart,
            StringComparison.Ordinal
        );
        var returningStart = functionBody.IndexOf(
            "RETURNING d.\"DocumentId\", d.\"ContentVersion\"",
            StringComparison.Ordinal
        );
        var mirrorUpdateStart = functionBody.IndexOf(
            "UPDATE \"edfi\".\"School\" r",
            stampedStart,
            StringComparison.Ordinal
        );
        var mirrorSetStart = functionBody.IndexOf(
            "SET \"ContentVersion\" = stamped.\"ContentVersion\", \"ContentLastModifiedAt\" = now()",
            StringComparison.Ordinal
        );
        var mirrorFromStart = functionBody.IndexOf("FROM stamped", StringComparison.Ordinal);
        var mirrorWhereStart = functionBody.IndexOf(
            "WHERE r.\"DocumentId\" = stamped.\"DocumentId\";",
            StringComparison.Ordinal
        );

        nextvalStart.Should().BeGreaterThan(stampedStart);
        worksetJoinStart.Should().BeGreaterThan(nextvalStart);
        returningStart.Should().BeGreaterThan(worksetJoinStart);
        mirrorUpdateStart.Should().BeGreaterThan(returningStart);
        mirrorSetStart.Should().BeGreaterThan(mirrorUpdateStart);
        mirrorFromStart.Should().BeGreaterThan(mirrorSetStart);
        mirrorWhereStart.Should().BeGreaterThan(mirrorFromStart);
    }

    [Test]
    public void It_should_use_keyed_statements_and_record_the_marker_when_a_child_write_stamps_one_document()
    {
        // A firing that stamps one document, the usual case, takes a branch of keyed statements:
        // PostgreSQL reuses their cached plan, while it plans the set-based statement again on every
        // execution. The branch records the marker. Its place relative to the root mirror update is
        // free, because the root trigger's no-op check returns for that update before it reads the
        // marker.
        foreach (var suffix in new[] { "ins", "upd", "del" })
        {
            var functionBody = GetPerEventStampFunctionBody("SchoolAddress", suffix);

            var branchStart = functionBody.IndexOf(
                "IF cardinality(_affectedDocumentIds) = 1 THEN",
                StringComparison.Ordinal
            );
            branchStart.Should().BeGreaterOrEqualTo(0);

            var nextvalStart = functionBody.IndexOf(
                "SET \"ContentVersion\" = nextval('\"dms\".\"ChangeVersionSequence\"')",
                branchStart,
                StringComparison.Ordinal
            );
            var rootGuardStart = functionBody.IndexOf(
                "AND EXISTS (SELECT 1 FROM \"edfi\".\"School\" r WHERE r.\"DocumentId\" = _affectedDocumentIds[1])",
                branchStart,
                StringComparison.Ordinal
            );
            var returningStart = functionBody.IndexOf(
                "RETURNING d.\"ContentVersion\" INTO _stampedContentVersion;",
                branchStart,
                StringComparison.Ordinal
            );
            var markerStart = functionBody.IndexOf(
                "PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true);",
                branchStart,
                StringComparison.Ordinal
            );
            var mirrorSetStart = functionBody.IndexOf(
                "SET \"ContentVersion\" = _stampedContentVersion, \"ContentLastModifiedAt\" = now()",
                branchStart,
                StringComparison.Ordinal
            );
            var multiDocumentStart = functionBody.IndexOf("WITH stamped AS (", StringComparison.Ordinal);

            nextvalStart.Should().BeGreaterThan(branchStart);
            rootGuardStart.Should().BeGreaterThan(nextvalStart);
            returningStart.Should().BeGreaterThan(rootGuardStart);
            markerStart.Should().BeGreaterThan(returningStart);
            mirrorSetStart.Should().BeGreaterThan(returningStart);
            multiDocumentStart
                .Should()
                .BeGreaterThan(
                    Math.Max(markerStart, mirrorSetStart),
                    "a statement over several documents records no marker"
                );
            functionBody
                .Substring(multiDocumentStart)
                .Should()
                .NotContain("set_config", "a statement over several documents records no marker");
        }
    }

    [Test]
    public void It_should_skip_child_delete_stamping_when_the_root_mirror_row_is_absent()
    {
        // The DELETE workset comes from the old-row images, and the root-existence guard keeps a
        // cascaded child delete (owning root already gone) from advancing the watermark past the
        // root tombstone.
        var deleteFunction = GetPerEventStampFunctionBody("SchoolAddress", "del");

        deleteFunction.Should().Contain("SELECT DISTINCT oldtab.\"School_DocumentId\" AS \"DocumentId\"");
        deleteFunction
            .Should()
            .Contain(
                "AND EXISTS (SELECT 1 FROM \"edfi\".\"School\" r WHERE r.\"DocumentId\" = a.\"DocumentId\")"
            );
    }

    [Test]
    public void It_should_allocate_document_stamps_for_root_updates()
    {
        var updateBranch = ExtractPlpgsqlBlock(GetRootStampFunctionBody(), "ELSIF TG_OP = 'UPDATE' THEN");

        updateBranch.Should().Contain("UPDATE \"dms\".\"Document\"");
        updateBranch
            .Should()
            .Contain("SET \"ContentVersion\" = nextval('\"dms\".\"ChangeVersionSequence\"')");
        updateBranch.Should().Contain("WHERE \"DocumentId\" = NEW.\"DocumentId\"");
        updateBranch.Should().Contain("RETURNING \"ContentVersion\" INTO STRICT _stampedContentVersion;");
        updateBranch.Should().Contain("NEW.\"ContentVersion\" := _stampedContentVersion;");
        updateBranch.Should().Contain("NEW.\"ContentLastModifiedAt\" := now();");
    }

    [Test]
    public void It_should_initialize_the_root_creation_timestamp_only_on_root_insert()
    {
        var root = GetRootStampFunctionBody();

        root.Split("\"ContentCreatedAt\"", StringSplitOptions.None).Length.Should().Be(2);
        ExtractPlpgsqlBlock(root, "ELSIF TG_OP = 'UPDATE' THEN").Should().NotContain("ContentCreatedAt");
        ExtractPlpgsqlBlock(root, "IF TG_OP = 'DELETE' THEN").Should().NotContain("ContentCreatedAt");

        foreach (
            var tableName in new[]
            {
                "SchoolAddress",
                "SchoolAddressPeriod",
                "SchoolExtension",
                "SchoolExtensionAddress",
            }
        )
        {
            foreach (var suffix in new[] { "ins", "upd", "del" })
            {
                GetPerEventStampFunctionBody(tableName, suffix).Should().NotContain("ContentCreatedAt");
            }
        }
    }

    [Test]
    public void It_should_never_read_or_write_a_document_timestamp_in_postgresql_stamping()
    {
        var root = GetRootStampFunctionBody();
        root.Should().NotContain("_stampedContentLastModifiedAt");
        root.Should().NotContain("RETURNING \"ContentVersion\", \"ContentLastModifiedAt\"");
        root.Should().Contain("NEW.\"ContentLastModifiedAt\" := now();");

        foreach (var suffix in new[] { "ins", "upd", "del" })
        {
            var child = GetPerEventStampFunctionBody("SchoolAddress", suffix);
            child.Should().NotContain("d.\"ContentLastModifiedAt\"");
            child.Should().Contain("\"ContentLastModifiedAt\" = now()");
            child.Should().Contain("RETURNING d.\"DocumentId\", d.\"ContentVersion\"");
        }
    }

    [Test]
    public void It_should_not_capture_stamp_variables_on_paths_that_never_read_them()
    {
        // The root DELETE path writes no mirror, and a non-root statement over several documents
        // mirrors through a CTE. Neither reads the captured version, so neither captures it.
        _ddl.Should().NotContain("_stampedDocumentId");

        var rootDeleteBranch = ExtractPlpgsqlBlock(GetRootStampFunctionBody(), "IF TG_OP = 'DELETE' THEN");
        rootDeleteBranch.Should().NotContain("RETURNING");

        foreach (var suffix in new[] { "ins", "upd", "del" })
        {
            var childFunctionBody = GetPerEventStampFunctionBody("SchoolAddress", suffix);
            var multiDocumentStatement = childFunctionBody.Substring(
                childFunctionBody.IndexOf("WITH stamped AS (", StringComparison.Ordinal)
            );
            multiDocumentStatement.Should().NotContain("_stampedContentVersion");
            multiDocumentStatement.Should().NotContain(" INTO ");
        }
    }

    [Test]
    public void It_should_read_the_marker_only_when_the_current_transaction_recorded_it()
    {
        // A session can set the marker settings itself, and such a value outlives its transaction. The
        // transaction comparison is text against text, and the two casts are statements of their own
        // behind it, so a value that does not carry the current transaction's id can neither match nor
        // fail a cast.
        const string Read =
            "IF current_setting('dms.stamped_transaction', true) = pg_current_xact_id_if_assigned()::text THEN "
            + "_markerDocumentId := current_setting('dms.stamped_document', true)::bigint; "
            + "_markerContentVersion := current_setting('dms.stamped_version', true)::bigint; "
            + "END IF;";

        var functionBodies = new List<string> { GetRootStampFunctionBody() };
        foreach (var tableName in new[] { "SchoolAddress", "SchoolAddressPeriod", "SchoolExtension" })
        {
            foreach (var suffix in new[] { "ins", "upd", "del" })
            {
                functionBodies.Add(GetPerEventStampFunctionBody(tableName, suffix));
            }
        }

        foreach (var functionBody in functionBodies)
        {
            CollapseWhitespace(functionBody).Should().Contain(Read);
            functionBody
                .Split("current_setting('dms.stamped_document'", StringSplitOptions.None)
                .Length.Should()
                .Be(2, "the marker document is read once, behind the transaction comparison");
            functionBody
                .Split("current_setting('dms.stamped_version'", StringSplitOptions.None)
                .Length.Should()
                .Be(2, "the marker version is read once, behind the transaction comparison");
            functionBody.Should().NotContain("pg_current_xact_id()::text THEN");
        }
    }

    [Test]
    public void It_should_skip_a_child_firing_whose_rows_all_belong_to_the_verified_marker_document()
    {
        var expectedTransitionTables = new Dictionary<string, string[]>
        {
            ["ins"] = ["newtab"],
            ["upd"] = ["newtab", "oldtab"],
            ["del"] = ["oldtab"],
        };

        foreach (var (suffix, transitionTables) in expectedTransitionTables)
        {
            var functionBody = GetPerEventStampFunctionBody("SchoolAddress", suffix);
            var skip = ExtractPlpgsqlSegment(
                functionBody,
                "IF _markerDocumentId IS NOT NULL",
                "SELECT array_agg(a.\"DocumentId\") INTO _affectedDocumentIds"
            );

            foreach (var transitionTable in new[] { "newtab", "oldtab" })
            {
                var predicate =
                    $"AND NOT EXISTS (SELECT 1 FROM {transitionTable} t WHERE t.\"School_DocumentId\" IS DISTINCT FROM _markerDocumentId)";

                if (transitionTables.Contains(transitionTable))
                {
                    skip.Should().Contain(predicate);
                }
                else
                {
                    skip.Should().NotContain(predicate);
                }
            }

            skip.Should()
                .Contain(
                    "AND EXISTS (SELECT 1 FROM \"dms\".\"Document\" md WHERE md.\"DocumentId\" = _markerDocumentId AND md.\"ContentVersion\" = _markerContentVersion) THEN"
                );
            skip.Should().Contain("RETURN NULL;");
            skip.Should().NotContain("nextval");
        }
    }

    [Test]
    public void It_should_skip_a_root_update_of_the_verified_marker_document()
    {
        var root = GetRootStampFunctionBody();

        var noOpGuardStart = root.IndexOf(
            "IF TG_OP = 'UPDATE' AND NOT (OLD.\"DocumentId\" IS DISTINCT FROM NEW.\"DocumentId\"",
            StringComparison.Ordinal
        );
        var skipStart = root.IndexOf("IF TG_OP = 'UPDATE' THEN", StringComparison.Ordinal);
        var insertStart = root.IndexOf("IF TG_OP = 'INSERT' THEN", StringComparison.Ordinal);

        noOpGuardStart.Should().BeGreaterOrEqualTo(0);
        skipStart.Should().BeGreaterThan(noOpGuardStart, "a statement that changes nothing never stamps");
        insertStart.Should().BeGreaterThan(skipStart);

        var skip = CollapseWhitespace(root.Substring(skipStart, insertStart - skipStart));

        skip.Should()
            .Contain(
                "IF _markerDocumentId = NEW.\"DocumentId\" AND OLD.\"DocumentId\" = NEW.\"DocumentId\" "
                    + "AND EXISTS (SELECT 1 FROM \"dms\".\"Document\" md WHERE md.\"DocumentId\" = _markerDocumentId AND md.\"ContentVersion\" = _markerContentVersion) THEN "
                    + "RETURN NEW; END IF;"
            );
        skip.Should().NotContain("nextval");
    }

    [Test]
    public void It_should_record_the_marker_on_root_insert_and_on_a_stamped_root_update()
    {
        const string Record =
            "PERFORM set_config('dms.stamped_transaction', pg_current_xact_id()::text, true); "
            + "PERFORM set_config('dms.stamped_document', NEW.\"DocumentId\"::text, true); "
            + "PERFORM set_config('dms.stamped_version', _stampedContentVersion::text, true);";

        var root = GetRootStampFunctionBody();

        // BEFORE INSERT also fires for an upsert whose row conflicts and is not inserted, so the insert
        // branch records the marker only when the root row does not exist yet.
        CollapseWhitespace(
                ExtractPlpgsqlSegment(root, "IF TG_OP = 'INSERT' THEN", "ELSIF TG_OP = 'UPDATE' THEN")
            )
            .Should()
            .Contain(
                "IF NOT EXISTS (SELECT 1 FROM \"edfi\".\"School\" existing WHERE existing.\"DocumentId\" = NEW.\"DocumentId\") THEN "
                    + Record
                    + " END IF;"
            );
        CollapseWhitespace(ExtractPlpgsqlBlock(root, "ELSIF TG_OP = 'UPDATE' THEN")).Should().Contain(Record);
        ExtractPlpgsqlBlock(root, "IF TG_OP = 'DELETE' THEN")
            .Should()
            .NotContain("set_config", "a root delete records no marker");
    }

    [Test]
    public void It_should_not_write_identity_stamps()
    {
        var triggerBody = GetRootStampFunctionBody();

        triggerBody.Should().Contain("IS DISTINCT FROM");
        triggerBody.Should().Contain("_stampedContentVersion");
        triggerBody.Should().NotContain("IdentityVersion");
        triggerBody.Should().NotContain("IdentityLastModifiedAt");
    }

    [Test]
    public void It_should_not_emit_an_identity_diff_key_change_block_without_an_attachment()
    {
        var triggerBody = GetRootStampFunctionBody();

        triggerBody
            .Should()
            .NotContain("IF TG_OP = 'UPDATE' AND (OLD.\"SchoolId\" IS DISTINCT FROM NEW.\"SchoolId\") THEN");
        triggerBody.Should().NotContain("INSERT INTO \"tracked_changes_");
    }

    [Test]
    public void It_should_not_diff_the_root_creation_timestamp_in_the_no_op_predicate()
    {
        GetRootStampFunctionBody().Should().NotContain("OLD.\"ContentCreatedAt\" IS DISTINCT FROM");
    }

    [Test]
    public void It_should_short_circuit_no_op_updates_by_comparing_stored_root_columns()
    {
        _ddl.Should()
            .Contain(
                "IF TG_OP = 'UPDATE' AND NOT (OLD.\"DocumentId\" IS DISTINCT FROM NEW.\"DocumentId\" OR OLD.\"SchoolId\" IS DISTINCT FROM NEW.\"SchoolId\") THEN"
            );
        _ddl.Should().Contain("RETURN NEW;");
    }

    [Test]
    public void It_should_stamp_child_writes_using_the_root_document_locator()
    {
        // The affected-document workset is drawn from the child's owning root locator column, and
        // dms.Document is stamped by joining that DocumentId — never per-row from a NEW image.
        GetPerEventStampFunctionBody("SchoolAddress", "ins")
            .Should()
            .Contain("SELECT DISTINCT newtab.\"School_DocumentId\" AS \"DocumentId\"");
        GetPerEventStampFunctionBody("SchoolAddress", "del")
            .Should()
            .Contain("SELECT DISTINCT oldtab.\"School_DocumentId\" AS \"DocumentId\"");

        _ddl.Should().Contain("WHERE d.\"DocumentId\" = a.\"DocumentId\"");
        // The old row-level shape stamped dms.Document directly from the NEW image; it must be gone.
        _ddl.Should().NotContain("WHERE \"DocumentId\" = NEW.\"School_DocumentId\"");
    }

    [Test]
    public void It_should_stamp_root_extension_inserts_without_reusing_root_insert_defaults()
    {
        // A root _ext table is a non-root stamping source despite its name: it renders statement-level
        // and, on insert against an already-existing document, allocates a fresh ContentVersion rather
        // than copying dms.Document insert defaults into NEW mirror columns.
        _ddl.Should().Contain("CREATE TRIGGER \"TR_SchoolExtension_Stamp_ins\"");
        _ddl.Should().Contain("AFTER INSERT ON \"edfi\".\"SchoolExtension\"");

        var insertFunction = GetPerEventStampFunctionBody("SchoolExtension", "ins");

        insertFunction.Should().Contain("SELECT DISTINCT newtab.\"DocumentId\" AS \"DocumentId\"");
        insertFunction
            .Should()
            .Contain("SET \"ContentVersion\" = nextval('\"dms\".\"ChangeVersionSequence\"')");
        insertFunction.Should().Contain("UPDATE \"edfi\".\"School\" r");
        // Non-root stamping never reads/copies existing stamps into NEW mirror columns.
        insertFunction.Should().NotContain("INTO STRICT");
        insertFunction.Should().NotContain("NEW.\"ContentVersion\"");
    }

    [Test]
    public void It_should_short_circuit_no_op_updates_by_comparing_child_stored_columns()
    {
        // No-op UPDATEs are filtered inside the UPDATE affected-document workset: only rows whose
        // stored values actually changed (null-safe, correlated by the stable primary key) contribute
        // a document to stamp.
        var updateFunction = GetPerEventStampFunctionBody("SchoolAddress", "upd");

        updateFunction
            .Should()
            .Contain("LEFT JOIN oldtab o ON o.\"CollectionItemId\" = n.\"CollectionItemId\"");
        updateFunction
            .Should()
            .Contain(
                "WHERE o.\"CollectionItemId\" IS NULL OR n.\"CollectionItemId\" IS DISTINCT FROM o.\"CollectionItemId\" OR n.\"School_DocumentId\" IS DISTINCT FROM o.\"School_DocumentId\" OR n.\"StreetNumberName\" IS DISTINCT FROM o.\"StreetNumberName\""
            );
    }

    [Test]
    public void It_should_use_statement_level_triggers_with_transition_tables_for_non_root_stamping()
    {
        // DMS-1208: non-root child/_ext stamping dedupes by owning root so one multi-row DML allocates
        // one ContentVersion per affected document. PostgreSQL forbids transition tables on multi-event
        // triggers, so each non-root trigger splits into three event-specific statement-level triggers,
        // and the legacy combined row-level trigger is dropped for idempotent replacement.
        _ddl.Should()
            .Contain("DROP TRIGGER IF EXISTS \"TR_SchoolAddress_Stamp\" ON \"edfi\".\"SchoolAddress\";");

        _ddl.Should().Contain("CREATE TRIGGER \"TR_SchoolAddress_Stamp_ins\"");
        _ddl.Should().Contain("AFTER INSERT ON \"edfi\".\"SchoolAddress\"");
        _ddl.Should().Contain("REFERENCING NEW TABLE AS newtab");

        _ddl.Should().Contain("CREATE TRIGGER \"TR_SchoolAddress_Stamp_upd\"");
        _ddl.Should().Contain("AFTER UPDATE ON \"edfi\".\"SchoolAddress\"");
        _ddl.Should().Contain("REFERENCING OLD TABLE AS oldtab NEW TABLE AS newtab");

        _ddl.Should().Contain("CREATE TRIGGER \"TR_SchoolAddress_Stamp_del\"");
        _ddl.Should().Contain("AFTER DELETE ON \"edfi\".\"SchoolAddress\"");
        _ddl.Should().Contain("REFERENCING OLD TABLE AS oldtab");

        _ddl.Should().Contain("FOR EACH STATEMENT");

        // The dedupe is explicit: DISTINCT for single-image INSERT/DELETE, UNION for UPDATE.
        GetPerEventStampFunctionBody("SchoolAddress", "ins")
            .Should()
            .Contain("SELECT DISTINCT newtab.\"School_DocumentId\" AS \"DocumentId\"");
        GetPerEventStampFunctionBody("SchoolAddress", "del")
            .Should()
            .Contain("SELECT DISTINCT oldtab.\"School_DocumentId\" AS \"DocumentId\"");
        GetPerEventStampFunctionBody("SchoolAddress", "upd").Should().Contain("UNION");
    }

    [Test]
    public void It_should_include_both_old_and_new_owning_roots_in_the_update_workset()
    {
        // A locator change (child reparented to another root) must stamp both the old and new owning
        // documents once each: the UNION's new-image arm contributes the new root, the old-image arm
        // the old root, correlated by the stable primary key.
        var updateFunction = GetPerEventStampFunctionBody("SchoolAddress", "upd");

        var newArm = updateFunction.IndexOf(
            "SELECT n.\"School_DocumentId\" AS \"DocumentId\"",
            StringComparison.Ordinal
        );
        var unionStart = updateFunction.IndexOf("UNION", StringComparison.Ordinal);
        var oldArm = updateFunction.IndexOf(
            "SELECT o.\"School_DocumentId\" AS \"DocumentId\"",
            StringComparison.Ordinal
        );

        newArm.Should().BeGreaterOrEqualTo(0);
        unionStart.Should().BeGreaterThan(newArm);
        oldArm.Should().BeGreaterThan(unionStart);
    }

    [Test]
    public void It_should_use_statement_level_stamping_for_nested_child_tables()
    {
        // A nested (two-level) collection still stamps the resource ROOT via its root locator, not its
        // immediate parent collection.
        _ddl.Should().Contain("CREATE TRIGGER \"TR_SchoolAddressPeriod_Stamp_upd\"");
        _ddl.Should().Contain("AFTER UPDATE ON \"edfi\".\"SchoolAddressPeriod\"");

        var insertFunction = GetPerEventStampFunctionBody("SchoolAddressPeriod", "ins");
        insertFunction.Should().Contain("SELECT DISTINCT newtab.\"School_DocumentId\" AS \"DocumentId\"");
        insertFunction.Should().Contain("UPDATE \"edfi\".\"School\" r");
    }

    [Test]
    public void It_should_use_statement_level_stamping_for_collection_aligned_extension_tables()
    {
        // A collection-aligned _ext table is a non-root stamping source and stamps the resource ROOT.
        _ddl.Should().Contain("CREATE TRIGGER \"TR_SchoolExtensionAddress_Stamp_del\"");
        _ddl.Should().Contain("AFTER DELETE ON \"edfi\".\"SchoolExtensionAddress\"");

        var deleteFunction = GetPerEventStampFunctionBody("SchoolExtensionAddress", "del");
        deleteFunction.Should().Contain("SELECT DISTINCT oldtab.\"School_DocumentId\" AS \"DocumentId\"");
        deleteFunction
            .Should()
            .Contain(
                "AND EXISTS (SELECT 1 FROM \"edfi\".\"School\" r WHERE r.\"DocumentId\" = a.\"DocumentId\")"
            );
    }

    private static string CollapseWhitespace(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private string GetRootStampFunctionBody()
    {
        var functionStart = _ddl.IndexOf(
            "CREATE OR REPLACE FUNCTION \"edfi\".\"TF_TR_School_Stamp\"()",
            StringComparison.Ordinal
        );
        functionStart.Should().BeGreaterOrEqualTo(0);

        var triggerStart = _ddl.IndexOf(
            "CREATE TRIGGER \"TR_School_Stamp\"",
            functionStart,
            StringComparison.Ordinal
        );

        triggerStart.Should().BeGreaterThan(functionStart);

        return _ddl.Substring(functionStart, triggerStart - functionStart);
    }

    private string GetPerEventStampFunctionBody(string tableName, string suffix)
    {
        var functionStart = _ddl.IndexOf(
            $"CREATE OR REPLACE FUNCTION \"edfi\".\"TF_TR_{tableName}_Stamp_{suffix}\"()",
            StringComparison.Ordinal
        );
        functionStart
            .Should()
            .BeGreaterOrEqualTo(
                0,
                "expected a {0} statement-level stamp function for {1}",
                suffix,
                tableName
            );

        // Each non-root stamping function is self-contained and terminated by the plpgsql tag.
        var functionEnd = _ddl.IndexOf("$func$ LANGUAGE plpgsql;", functionStart, StringComparison.Ordinal);
        functionEnd.Should().BeGreaterThan(functionStart);

        return _ddl.Substring(functionStart, functionEnd - functionStart);
    }

    private static string ExtractPlpgsqlBlock(string functionBody, string marker)
    {
        var blockStart = functionBody.IndexOf(marker, StringComparison.Ordinal);
        blockStart
            .Should()
            .BeGreaterOrEqualTo(
                0,
                "the root stamp function must have a branch that captures stamps for {0}",
                marker
            );

        var blockEnd = functionBody.IndexOf("END IF;", blockStart, StringComparison.Ordinal);
        blockEnd.Should().BeGreaterThan(blockStart);

        return functionBody.Substring(blockStart, blockEnd - blockStart + "END IF;".Length);
    }

    private static string ExtractPlpgsqlSegment(string functionBody, string marker, string endMarker)
    {
        var segmentStart = functionBody.IndexOf(marker, StringComparison.Ordinal);
        segmentStart
            .Should()
            .BeGreaterOrEqualTo(
                0,
                "the root stamp function must have a branch that captures stamps for {0}",
                marker
            );

        var segmentEnd = functionBody.IndexOf(endMarker, segmentStart, StringComparison.Ordinal);
        segmentEnd.Should().BeGreaterThan(segmentStart);

        return functionBody.Substring(segmentStart, segmentEnd - segmentStart);
    }
}

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_Mssql_DocumentStamping
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Mssql);
        var emitter = new RelationalModelDdlEmitter(dialect);
        var modelSet = MssqlDocumentStampingFixture.Build();

        _ddl = emitter.Emit(modelSet);
    }

    [Test]
    public void It_should_capture_document_versions_and_stamp_the_authoritative_root()
    {
        var triggerBody = GetSchoolStampTriggerBody();

        var declareStart = triggerBody.IndexOf("DECLARE @stamped TABLE (", StringComparison.Ordinal);
        var documentIdColumnStart = triggerBody.IndexOf(
            "[DocumentId] bigint NOT NULL PRIMARY KEY",
            StringComparison.Ordinal
        );
        var contentVersionColumnStart = triggerBody.IndexOf(
            "[ContentVersion] bigint NOT NULL",
            StringComparison.Ordinal
        );
        var outputStart = triggerBody.IndexOf(
            "OUTPUT inserted.[DocumentId], inserted.[ContentVersion] INTO @stamped",
            StringComparison.Ordinal
        );
        var mirrorUpdateStart = triggerBody.IndexOf("UPDATE r", StringComparison.Ordinal);
        var mirrorSetVersionStart = triggerBody.IndexOf(
            "SET r.[ContentVersion] = s.[ContentVersion],",
            StringComparison.Ordinal
        );
        var mirrorSetLastModifiedStart = triggerBody.IndexOf(
            "r.[ContentLastModifiedAt] = @stampedAt",
            StringComparison.Ordinal
        );
        var mirrorFromStart = triggerBody.IndexOf("FROM [edfi].[School] r", StringComparison.Ordinal);
        // FORCESEEK is a table hint on the mirror target, so the join still terminates the statement.
        var mirrorJoinStart = triggerBody.IndexOf(
            "INNER JOIN @stamped s ON s.[DocumentId] = r.[DocumentId];",
            StringComparison.Ordinal
        );

        declareStart
            .Should()
            .BeGreaterOrEqualTo(
                0,
                "the School stamp trigger must allocate a capture table for stamped document rows"
            );
        documentIdColumnStart.Should().BeGreaterThan(declareStart);
        contentVersionColumnStart.Should().BeGreaterThan(documentIdColumnStart);
        outputStart.Should().BeGreaterThan(contentVersionColumnStart);
        mirrorUpdateStart.Should().BeGreaterThan(outputStart);
        mirrorSetVersionStart.Should().BeGreaterThan(mirrorUpdateStart);
        mirrorSetLastModifiedStart.Should().BeGreaterThan(mirrorSetVersionStart);
        mirrorFromStart.Should().BeGreaterThan(mirrorSetLastModifiedStart);
        mirrorJoinStart.Should().BeGreaterThan(mirrorFromStart);

        // A scanning plan for this statement takes update locks across mirror rows the transaction
        // never touched, which is the measured deadlock cycle. FORCESEEK forbids the scan; RECOMPILE
        // was measured to cost a compile on every root write, and OPTION (LOOP JOIN) was measured not
        // to prevent the contention at all.
        triggerBody.Should().Contain("FROM [edfi].[School] r WITH (FORCESEEK)");
        triggerBody.Should().NotContain("OPTION (");
        triggerBody.Should().NotContain("d.[ContentLastModifiedAt]");
        triggerBody.Should().NotContain("inserted.[ContentLastModifiedAt]");
        triggerBody.Should().NotContain("s.[ContentLastModifiedAt]");
        triggerBody.Should().NotContain("[ContentLastModifiedAt] datetime2(7) NOT NULL");
    }

    [Test]
    public void It_should_copy_existing_document_version_for_root_inserts()
    {
        var triggerBody = GetSchoolStampTriggerBody();

        triggerBody.Should().Contain("INSERT INTO @stamped ([DocumentId], [ContentVersion])");
        triggerBody.Should().Contain("SELECT d.[DocumentId], d.[ContentVersion]");
        triggerBody.Should().Contain("FROM [dms].[Document] d");
        triggerBody.Should().Contain("INNER JOIN inserted i ON d.[DocumentId] = i.[DocumentId]");
        triggerBody.Should().Contain("LEFT JOIN deleted del ON del.[DocumentId] = i.[DocumentId]");
        triggerBody.Should().Contain("WHERE del.[DocumentId] IS NULL;");
    }

    [Test]
    public void It_should_not_allocate_a_second_sequence_value_when_mirroring()
    {
        var mirrorUpdate = ExtractMirrorUpdateStatement(GetSchoolStampTriggerBody());

        mirrorUpdate.Should().NotContain("NEXT VALUE FOR [dms].[ChangeVersionSequence]");
    }

    [Test]
    public void It_should_use_a_deduped_affected_docs_workset_for_content_stamping()
    {
        _ddl.Should().Contain(";WITH affectedDocs AS (");
        _ddl.Should().Contain("LEFT JOIN deleted del ON del.[DocumentId] = i.[DocumentId]");
        _ddl.Should().Contain("WHERE del.[DocumentId] IS NOT NULL AND (");
        _ddl.Should().Contain("LEFT JOIN inserted i ON i.[DocumentId] = del.[DocumentId]");
        _ddl.Should().Contain("INNER JOIN affectedDocs a ON d.[DocumentId] = a.[DocumentId]");
        _ddl.Should().Contain("LEFT JOIN deleted del ON del.[CollectionItemId] = i.[CollectionItemId]");
        _ddl.Should().Contain("LEFT JOIN inserted i ON i.[CollectionItemId] = del.[CollectionItemId]");
        _ddl.Should().Contain("INNER JOIN affectedDocs a ON d.[DocumentId] = a.[School_DocumentId]");
    }

    [Test]
    public void It_should_skip_child_delete_stamping_when_the_root_mirror_row_is_absent()
    {
        var childTriggerBody = GetStampTriggerBody("SchoolAddress");

        childTriggerBody
            .Should()
            .Contain(
                "INNER JOIN [edfi].[School] stampTarget ON stampTarget.[DocumentId] = a.[School_DocumentId];"
            );
    }

    [Test]
    public void It_should_guard_mirror_updates_against_empty_stamped_worksets()
    {
        // Without this guard the mirror self-UPDATE re-fires the trigger even when
        // @stamped is empty, which recurses to the nesting limit on databases with
        // RECURSIVE_TRIGGERS ON (statement triggers fire on 0 affected rows).
        foreach (var tableName in new[] { "School", "SchoolAddress" })
        {
            var triggerBody = GetStampTriggerBody(tableName);

            var guardStart = triggerBody.IndexOf(
                "IF EXISTS (SELECT 1 FROM @stamped)",
                StringComparison.Ordinal
            );
            guardStart
                .Should()
                .BeGreaterOrEqualTo(
                    0,
                    "the {0} stamp trigger must skip the mirror update for empty stamped worksets",
                    tableName
                );

            var mirrorUpdateStart = triggerBody.IndexOf("UPDATE r", guardStart, StringComparison.Ordinal);
            mirrorUpdateStart.Should().BeGreaterThan(guardStart);
        }
    }

    [Test]
    public void It_should_use_disjoint_affected_docs_branches_for_root_triggers()
    {
        // Root tables key inserted/deleted by the PK, so changed updates land only in the
        // inserted-side branch and the deleted-side branch reduces to a pure anti-join.
        // Disjoint branches allow UNION ALL, so the per-column diff disjunction runs once
        // per row instead of twice plus a dedup sort.
        var rootTriggerBody = GetSchoolStampTriggerBody();
        rootTriggerBody.Should().Contain("UNION ALL");
        rootTriggerBody.Should().NotContain("WHERE i.[DocumentId] IS NULL OR ");

        // Child triggers map many rows to one root document, so UNION's dedup is load-bearing.
        var childTriggerBody = GetStampTriggerBody("SchoolAddress");
        childTriggerBody.Should().NotContain("UNION ALL");
        childTriggerBody.Should().Contain("WHERE i.[CollectionItemId] IS NULL OR ");
    }

    [Test]
    public void It_should_use_next_value_for_directly_in_the_content_stamp_update()
    {
        _ddl.Should().Contain("SET d.[ContentVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]");
        _ddl.Should().NotContain("DECLARE @contentVersion");
        GetStampTriggerBody("SchoolAddress")
            .Should()
            .Contain("OUTPUT inserted.[DocumentId], inserted.[ContentVersion] INTO @stamped");
    }

    [Test]
    public void It_should_not_write_identity_stamps()
    {
        var triggerBody = GetSchoolStampTriggerBody();

        triggerBody.Should().NotContain("IdentityVersion");
        triggerBody.Should().NotContain("IdentityLastModifiedAt");
    }

    [Test]
    public void It_should_not_emit_an_identity_diff_key_change_block_without_an_attachment()
    {
        var triggerBody = GetSchoolStampTriggerBody();

        triggerBody
            .Should()
            .NotContain("IF EXISTS (SELECT 1 FROM deleted) AND EXISTS (SELECT 1 FROM inserted)");
        triggerBody.Should().NotContain("DECLARE @changedDocs TABLE");
        triggerBody.Should().NotContain("INSERT INTO [tracked_changes_");
    }

    [Test]
    public void It_should_not_attempt_identity_gating_on_child_locator_columns()
    {
        _ddl.Should().NotContain("UPDATE([School_DocumentId])");
    }

    /// <summary>
    /// The whole guard predicate, asserted as one literal so the NOT EXISTS disjunct cannot go
    /// missing. A test that pinned only the UPDATE(col) half would keep passing while DELETEs
    /// silently stopped stamping: UPDATE() is false for every column on a DELETE, so without that
    /// disjunct the guard would skip the delete branch entirely.
    /// </summary>
    [Test]
    public void It_should_guard_the_root_content_stamp_with_a_deleted_probe_and_stored_column_prefilter()
    {
        GetSchoolStampTriggerBody()
            .Should()
            .Contain(
                "IF EXISTS (SELECT 1 FROM deleted) AND (NOT EXISTS (SELECT 1 FROM inserted) OR UPDATE([DocumentId]) OR UPDATE([SchoolId]))"
            );
    }

    /// <summary>
    /// The disjunction must cover exactly the stored columns the affectedDocs value diff uses. If it
    /// covered fewer, the guard could skip a statement whose diff would have been non-empty; if it
    /// covered a mirrored stamp column, a stamp-only mirror UPDATE would re-open the recursion the
    /// guard exists to close.
    /// </summary>
    [Test]
    public void It_should_not_prefilter_the_root_content_stamp_on_mirrored_stamp_columns()
    {
        var triggerBody = GetSchoolStampTriggerBody();

        triggerBody.Should().NotContain("UPDATE([ContentVersion])");
        triggerBody.Should().NotContain("UPDATE([ContentLastModifiedAt])");
        triggerBody.Should().NotContain("UPDATE([ContentCreatedAt])");
    }

    [Test]
    public void It_should_not_diff_the_root_creation_timestamp_in_the_no_op_filter()
    {
        GetSchoolStampTriggerBody().Should().NotContain("i.[ContentCreatedAt] <> del.[ContentCreatedAt]");
    }

    [Test]
    public void It_should_place_the_root_affected_docs_workset_inside_the_guard()
    {
        var triggerBody = GetSchoolStampTriggerBody();

        var stampedPrepopulationStart = triggerBody.IndexOf(
            "INSERT INTO @stamped ([DocumentId], [ContentVersion])",
            StringComparison.Ordinal
        );
        var guardStart = triggerBody.IndexOf(
            "IF EXISTS (SELECT 1 FROM deleted) AND (NOT EXISTS (SELECT 1 FROM inserted) OR UPDATE(",
            StringComparison.Ordinal
        );
        var worksetStart = triggerBody.IndexOf(";WITH affectedDocs AS (", StringComparison.Ordinal);
        var documentUpdateStart = triggerBody.IndexOf(
            "INNER JOIN affectedDocs a ON d.[DocumentId] = a.[DocumentId];",
            StringComparison.Ordinal
        );
        var mirrorGuardStart = triggerBody.IndexOf(
            "IF EXISTS (SELECT 1 FROM @stamped)",
            StringComparison.Ordinal
        );

        stampedPrepopulationStart.Should().BeGreaterOrEqualTo(0);
        guardStart.Should().BeGreaterOrEqualTo(0);

        // Outside the guard: a pure INSERT skips the guarded stamp, and this is what still carries the
        // document's existing stamps into the mirror. Inside the guard it would stop running for the
        // exact case the guard exists to skip.
        stampedPrepopulationStart
            .Should()
            .BeLessThan(guardStart, "@stamped pre-population must stay outside the guard");

        worksetStart.Should().BeGreaterThan(guardStart);
        documentUpdateStart.Should().BeGreaterThan(worksetStart);
        mirrorGuardStart
            .Should()
            .BeGreaterThan(documentUpdateStart, "the mirror stamp must follow the guarded block");
    }

    /// <summary>
    /// The child shape's inserted-side branch legitimately matches pure inserts - a new collection row
    /// must stamp its root document - so a deleted-row guard there would drop real stamps.
    /// </summary>
    [Test]
    public void It_should_not_guard_the_child_collection_content_stamp()
    {
        GetStampTriggerBody("SchoolAddress")
            .Should()
            .NotContain("IF EXISTS (SELECT 1 FROM deleted) AND (NOT EXISTS (SELECT 1 FROM inserted)");
    }

    /// <summary>
    /// The blocks after the guarded content stamp keep their order. This fixture configures no
    /// tracked-change tables, so its School trigger emits no tombstone block; that block's placement
    /// relative to the mirror update is pinned where a tracked-change table actually exists, by
    /// <see cref="Given_RelationalModelDdlEmitter_With_TrackedChange_Attached_Resource_Mssql.It_should_place_tombstone_branch_after_mirror_update_block"/>.
    /// </summary>
    [Test]
    public void It_should_keep_the_mirror_guard_after_the_content_stamp_guard()
    {
        var triggerBody = GetSchoolStampTriggerBody();

        var contentGuardStart = triggerBody.IndexOf(
            "IF EXISTS (SELECT 1 FROM deleted) AND (NOT EXISTS (SELECT 1 FROM inserted) OR UPDATE(",
            StringComparison.Ordinal
        );
        var mirrorGuardStart = triggerBody.IndexOf(
            "IF EXISTS (SELECT 1 FROM @stamped)",
            StringComparison.Ordinal
        );
        var identityStampStart = triggerBody.IndexOf(
            "SET d.[IdentityVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]",
            StringComparison.Ordinal
        );

        contentGuardStart.Should().BeGreaterOrEqualTo(0);
        mirrorGuardStart.Should().BeGreaterThan(0);
        mirrorGuardStart.Should().BeGreaterThan(contentGuardStart);
        identityStampStart.Should().Be(-1, "document-level identity stamps are no longer emitted");
    }

    [Test]
    public void It_should_gate_the_non_root_child_collection_stamp_on_a_null_safe_value_diff_not_update_of_column()
    {
        // DMS-1127: pins the "never UPDATE(column)" invariant on the non-root child-collection stamp
        // path — the path a mutable parent-identity rename actually cascades through into a child
        // binding. Attached-Resource key-change paths are pinned by the Change Queries trigger
        // tests. ConcreteAbstract attachments remain tombstone-only, without an identity-stamp
        // UPDATE(column) path; It_should_emit_tombstone_but_no_key_change closes that path at
        // the unit layer.
        // SchoolAddress is a child collection of the (immutable) School, so it exercises the
        // child-collection stamp path structurally: the change is detected by a null-safe stored-value
        // diff (CAST(...) <> CAST(...) with explicit IS NULL / IS NOT NULL handling), never by an
        // UPDATE(column) probe. The mutable-cascade behavior itself is proven end-to-end by the
        // integration tests (ClassPeriod -> BellSchedule); this is the DB-free structural backstop.
        var childStampTriggerBody = GetStampTriggerBody("SchoolAddress");

        childStampTriggerBody.Should().NotContain("UPDATE(");
        childStampTriggerBody.Should().Contain("AS varbinary(max)) <> CAST(");
        childStampTriggerBody.Should().Contain(" IS NULL AND ");
        childStampTriggerBody.Should().Contain(" IS NOT NULL");
    }

    [Test]
    public void It_should_not_read_Mssql_Enqueue_story_server_config_or_use_execute_as_in_stamp_triggers()
    {
        _ddl.Should().NotContain("sys.configurations");
        _ddl.Should().NotContain("EXECUTE AS");
    }

    [Test]
    public void It_should_filter_no_op_updates_by_comparing_stored_row_values()
    {
        _ddl.Should()
            .Contain(
                "WHERE del.[DocumentId] IS NOT NULL AND ((i.[DocumentId] <> del.[DocumentId] OR (i.[DocumentId] IS NULL AND del.[DocumentId] IS NOT NULL) OR (i.[DocumentId] IS NOT NULL AND del.[DocumentId] IS NULL)) OR (i.[SchoolId] <> del.[SchoolId] OR (i.[SchoolId] IS NULL AND del.[SchoolId] IS NOT NULL) OR (i.[SchoolId] IS NOT NULL AND del.[SchoolId] IS NULL)))"
            );
        _ddl.Should()
            .Contain(
                "WHERE del.[CollectionItemId] IS NULL OR (i.[CollectionItemId] <> del.[CollectionItemId] OR (i.[CollectionItemId] IS NULL AND del.[CollectionItemId] IS NOT NULL) OR (i.[CollectionItemId] IS NOT NULL AND del.[CollectionItemId] IS NULL)) OR (i.[School_DocumentId] <> del.[School_DocumentId] OR (i.[School_DocumentId] IS NULL AND del.[School_DocumentId] IS NOT NULL) OR (i.[School_DocumentId] IS NOT NULL AND del.[School_DocumentId] IS NULL)) OR (CAST(i.[StreetNumberName] AS varbinary(max)) <> CAST(del.[StreetNumberName] AS varbinary(max)) OR (i.[StreetNumberName] IS NULL AND del.[StreetNumberName] IS NOT NULL) OR (i.[StreetNumberName] IS NOT NULL AND del.[StreetNumberName] IS NULL))"
            );
    }

    /// <summary>
    /// Update and delete firings keep the single owner stamp; only the root INSERT firing (empty deleted
    /// set) initializes the creation time, from the same captured value as the initial last-modified
    /// time, because the column defaults and this AFTER trigger read the clock separately.
    /// </summary>
    [Test]
    public void It_should_initialize_the_root_creation_timestamp_only_in_the_insert_firing_branch()
    {
        var triggerBody = CollapseWhitespace(GetSchoolStampTriggerBody());

        triggerBody
            .Should()
            .Contain(
                "IF EXISTS (SELECT 1 FROM @stamped) BEGIN "
                    + StampClock
                    + " IF (SELECT COUNT(*) FROM @stamped) = 1 AND EXISTS (SELECT 1 FROM inserted) BEGIN "
                    + MarkerRecord
                    + " END"
                    + " IF EXISTS (SELECT 1 FROM deleted) BEGIN UPDATE r SET r.[ContentVersion] = s.[ContentVersion], r.[ContentLastModifiedAt] = @stampedAt FROM [edfi].[School] r WITH (FORCESEEK) INNER JOIN @stamped s ON s.[DocumentId] = r.[DocumentId]; END ELSE BEGIN UPDATE r SET r.[ContentVersion] = s.[ContentVersion], r.[ContentLastModifiedAt] = @stampedAt, r.[ContentCreatedAt] = @stampedAt FROM [edfi].[School] r WITH (FORCESEEK) INNER JOIN @stamped s ON s.[DocumentId] = r.[DocumentId]; END END"
            );
        triggerBody.Split("[ContentCreatedAt]", StringSplitOptions.None).Length.Should().Be(2);
        // The shared transaction clock is the trigger's only clock read.
        triggerBody.Split("sysutcdatetime()", StringSplitOptions.None).Length.Should().Be(2);
    }

    [Test]
    public void It_should_keep_the_child_owner_stamp_free_of_the_creation_timestamp()
    {
        var triggerBody = GetStampTriggerBody("SchoolAddress");

        triggerBody.Should().NotContain("ContentCreatedAt");
        // A child stamp in the creating transaction reuses the root insert's clock value.
        triggerBody.Split("sysutcdatetime()", StringSplitOptions.None).Length.Should().Be(2);
        // The marker is recorded before the owner stamp update, so the root-trigger firing that update
        // causes finds it.
        CollapseWhitespace(triggerBody)
            .Should()
            .Contain(
                "IF EXISTS (SELECT 1 FROM @stamped) BEGIN "
                    + StampClock
                    + " IF (SELECT COUNT(*) FROM @stamped) = 1 BEGIN "
                    + MarkerRecord
                    + " END"
                    + " UPDATE r SET r.[ContentVersion] = s.[ContentVersion], r.[ContentLastModifiedAt] = @stampedAt FROM [edfi].[School] r WITH (FORCESEEK) INNER JOIN @stamped s ON s.[DocumentId] = r.[DocumentId]; END"
            );
    }

    [Test]
    public void It_should_read_the_marker_only_for_the_current_transaction_and_database()
    {
        // Session context belongs to the connection: it survives the transaction, and one transaction
        // can change two DMS databases. The document and the version are read only behind that gate.
        foreach (var tableName in new[] { "School", "SchoolAddress" })
        {
            var triggerBody = CollapseWhitespace(GetStampTriggerBody(tableName));

            triggerBody.Should().Contain(MarkerRead);
            triggerBody
                .Replace(MarkerRead, string.Empty, StringComparison.Ordinal)
                .Should()
                .NotContain("SESSION_CONTEXT(N'dms.Marker");
        }
    }

    [Test]
    public void It_should_skip_a_child_firing_whose_rows_all_belong_to_the_verified_marker_document()
    {
        var triggerBody = CollapseWhitespace(GetStampTriggerBody("SchoolAddress"));

        var skipStart = triggerBody.IndexOf(MarkerRead, StringComparison.Ordinal);
        var tableVariableStart = triggerBody.IndexOf("DECLARE @stamped TABLE (", StringComparison.Ordinal);

        skipStart.Should().BeGreaterOrEqualTo(0);
        tableVariableStart
            .Should()
            .BeGreaterThan(skipStart, "the skip runs ahead of any table-variable work");
        triggerBody
            .Substring(skipStart, tableVariableStart - skipStart)
            .Should()
            .Be(
                MarkerRead
                    + " IF @markerDocumentId IS NOT NULL BEGIN"
                    + " IF NOT EXISTS (SELECT 1 FROM inserted WHERE [School_DocumentId] <> @markerDocumentId OR [School_DocumentId] IS NULL)"
                    + " AND NOT EXISTS (SELECT 1 FROM deleted WHERE [School_DocumentId] <> @markerDocumentId OR [School_DocumentId] IS NULL)"
                    + " AND EXISTS (SELECT 1 FROM [dms].[Document] WHERE [DocumentId] = @markerDocumentId AND [ContentVersion] = @markerContentVersion)"
                    + " RETURN; END "
            );
    }

    [Test]
    public void It_should_skip_only_update_firings_of_the_root_for_the_verified_marker_document()
    {
        // A root INSERT copies the document version, and a root DELETE writes a tombstone, so neither
        // may return on the marker.
        var triggerBody = CollapseWhitespace(GetSchoolStampTriggerBody());

        var skipStart = triggerBody.IndexOf(
            "IF EXISTS (SELECT 1 FROM inserted) AND EXISTS (SELECT 1 FROM deleted) BEGIN " + MarkerRead,
            StringComparison.Ordinal
        );
        var tableVariableStart = triggerBody.IndexOf("DECLARE @stamped TABLE (", StringComparison.Ordinal);

        skipStart.Should().BeGreaterOrEqualTo(0);
        tableVariableStart.Should().BeGreaterThan(skipStart);
        triggerBody
            .Substring(skipStart, tableVariableStart - skipStart)
            .Should()
            .EndWith(
                " IF @markerDocumentId IS NOT NULL BEGIN"
                    + " IF NOT EXISTS (SELECT 1 FROM inserted WHERE [DocumentId] <> @markerDocumentId OR [DocumentId] IS NULL)"
                    + " AND NOT EXISTS (SELECT 1 FROM deleted WHERE [DocumentId] <> @markerDocumentId OR [DocumentId] IS NULL)"
                    + " AND EXISTS (SELECT 1 FROM [dms].[Document] WHERE [DocumentId] = @markerDocumentId AND [ContentVersion] = @markerContentVersion)"
                    + " RETURN; END END "
            );
    }

    [Test]
    public void It_should_return_before_any_work_when_a_firing_has_no_rows()
    {
        foreach (var tableName in new[] { "School", "SchoolAddress" })
        {
            CollapseWhitespace(GetStampTriggerBody(tableName))
                .Should()
                .Contain(
                    "SET NOCOUNT ON; IF NOT EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted) RETURN;"
                );
        }
    }

    private const string MarkerRead =
        "DECLARE @markerDocumentId bigint; DECLARE @markerContentVersion bigint;"
        + " IF CAST(SESSION_CONTEXT(N'dms.MarkerTransactionId') AS bigint) = CURRENT_TRANSACTION_ID()"
        + " AND CAST(SESSION_CONTEXT(N'dms.MarkerDatabaseId') AS int) = DB_ID()"
        + " BEGIN SET @markerDocumentId = CAST(SESSION_CONTEXT(N'dms.MarkerDocumentId') AS bigint);"
        + " SET @markerContentVersion = CAST(SESSION_CONTEXT(N'dms.MarkerContentVersion') AS bigint); END";

    private const string MarkerRecord =
        "DECLARE @newMarkerTransactionId bigint = CURRENT_TRANSACTION_ID(); DECLARE @newMarkerDatabaseId int = DB_ID();"
        + " DECLARE @newMarkerDocumentId bigint; DECLARE @newMarkerContentVersion bigint;"
        + " SELECT @newMarkerDocumentId = [DocumentId], @newMarkerContentVersion = [ContentVersion] FROM @stamped;"
        + " EXEC sys.sp_set_session_context @key = N'dms.MarkerTransactionId', @value = @newMarkerTransactionId;"
        + " EXEC sys.sp_set_session_context @key = N'dms.MarkerDatabaseId', @value = @newMarkerDatabaseId;"
        + " EXEC sys.sp_set_session_context @key = N'dms.MarkerDocumentId', @value = @newMarkerDocumentId;"
        + " EXEC sys.sp_set_session_context @key = N'dms.MarkerContentVersion', @value = @newMarkerContentVersion;";

    private const string StampClock =
        "DECLARE @stampTransactionId bigint = CURRENT_TRANSACTION_ID(); DECLARE @stampedAt datetime2(7) = CASE WHEN CAST(SESSION_CONTEXT(N'dms.StampTransactionId') AS bigint) = @stampTransactionId THEN CAST(SESSION_CONTEXT(N'dms.StampedAt') AS datetime2(7)) END; IF @stampedAt IS NULL BEGIN SET @stampedAt = sysutcdatetime(); EXEC sys.sp_set_session_context @key = N'dms.StampedAt', @value = @stampedAt; EXEC sys.sp_set_session_context @key = N'dms.StampTransactionId', @value = @stampTransactionId; END";

    private static string CollapseWhitespace(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private string GetSchoolStampTriggerBody()
    {
        return GetStampTriggerBody("School");
    }

    private string GetStampTriggerBody(string tableName)
    {
        var triggerStart = _ddl.IndexOf(
            $"CREATE OR ALTER TRIGGER [edfi].[TR_{tableName}_Stamp]",
            StringComparison.Ordinal
        );
        triggerStart.Should().BeGreaterOrEqualTo(0);

        var triggerEnd = _ddl.IndexOf("\nGO", triggerStart, StringComparison.Ordinal);
        triggerEnd.Should().BeGreaterThan(triggerStart);

        return _ddl.Substring(triggerStart, triggerEnd - triggerStart);
    }

    private static string ExtractMirrorUpdateStatement(string triggerBody)
    {
        var mirrorUpdateStart = triggerBody.IndexOf("UPDATE r", StringComparison.Ordinal);
        mirrorUpdateStart
            .Should()
            .BeGreaterOrEqualTo(
                0,
                "the School stamp trigger must mirror captured stamps to the target table"
            );

        // The mirror join terminates the statement, so the slice runs to the end of that line. If a
        // query hint were ever appended after it, this slice would stop short of the statement's tail
        // and silently hide whatever the caller asserts about it - which is why the emission test
        // above pins the absence of "OPTION (".
        const string statementEnd = "INNER JOIN @stamped s ON s.[DocumentId] = r.[DocumentId];";
        var statementEndStart = triggerBody.IndexOf(
            statementEnd,
            mirrorUpdateStart,
            StringComparison.Ordinal
        );
        statementEndStart.Should().BeGreaterThan(mirrorUpdateStart);

        return triggerBody.Substring(
            mirrorUpdateStart,
            statementEndStart - mirrorUpdateStart + statementEnd.Length
        );
    }
}

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_Pgsql_Emitting_Twice
{
    private string _first = default!;
    private string _second = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Pgsql);
        var modelSet = ForeignKeyFixture.Build(dialect.Rules.Dialect);

        // Use separate emitter instances to prove construction + emission is stateless
        var emitter1 = new RelationalModelDdlEmitter(dialect);
        var emitter2 = new RelationalModelDdlEmitter(dialect);

        _first = emitter1.Emit(modelSet);
        _second = emitter2.Emit(modelSet);
    }

    [Test]
    public void It_should_produce_byte_for_byte_identical_output()
    {
        _first.Should().Be(_second);
    }
}

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_Mssql_Emitting_Twice
{
    private string _first = default!;
    private string _second = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Mssql);
        var modelSet = ForeignKeyFixture.Build(dialect.Rules.Dialect);

        // Use separate emitter instances to prove construction + emission is stateless
        var emitter1 = new RelationalModelDdlEmitter(dialect);
        var emitter2 = new RelationalModelDdlEmitter(dialect);

        _first = emitter1.Emit(modelSet);
        _second = emitter2.Emit(modelSet);
    }

    [Test]
    public void It_should_produce_byte_for_byte_identical_output()
    {
        _first.Should().Be(_second);
    }
}

// ═══════════════════════════════════════════════════════════════════
// Component-Level Ordering Stability Tests
// ═══════════════════════════════════════════════════════════════════

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_Multiple_Schemas_Emitting_Twice
{
    private string _first = default!;
    private string _second = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Pgsql);

        // Build fixture with multiple schemas to verify ordering stability
        var modelSet = MultiSchemaFixture.Build(dialect.Rules.Dialect);

        var emitter1 = new RelationalModelDdlEmitter(dialect);
        var emitter2 = new RelationalModelDdlEmitter(dialect);

        _first = emitter1.Emit(modelSet);
        _second = emitter2.Emit(modelSet);
    }

    [Test]
    public void It_should_produce_identical_output()
    {
        _first.Should().Be(_second);
    }

    [Test]
    public void It_should_emit_schemas_in_consistent_order()
    {
        // Verify schema creation statements appear in a deterministic order
        var alphaIndex = _first.IndexOf("\"alpha\"");
        var betaIndex = _first.IndexOf("\"beta\"");

        alphaIndex.Should().BeGreaterOrEqualTo(0, "expected alpha schema in DDL");
        betaIndex.Should().BeGreaterOrEqualTo(0, "expected beta schema in DDL");

        // Alpha should appear before beta (alphabetical order)
        alphaIndex.Should().BeLessThan(betaIndex);
    }

    [Test]
    public void It_should_emit_tables_in_consistent_order_within_schema()
    {
        // Verify tables within the same schema are emitted in deterministic order
        var alphaAaaIndex = _first.IndexOf("\"alpha\".\"Aaa\"");
        var alphaBbbIndex = _first.IndexOf("\"alpha\".\"Bbb\"");

        alphaAaaIndex.Should().BeGreaterOrEqualTo(0, "expected alpha.Aaa table in DDL");
        alphaBbbIndex.Should().BeGreaterOrEqualTo(0, "expected alpha.Bbb table in DDL");

        // Aaa should appear before Bbb (alphabetical order by resource name)
        alphaAaaIndex.Should().BeLessThan(alphaBbbIndex);
    }
}

internal static class MultiSchemaFixture
{
    internal static DerivedRelationalModelSet Build(SqlDialect dialect)
    {
        var alphaSchema = new DbSchemaName("alpha");
        var betaSchema = new DbSchemaName("beta");
        var documentIdColumn = new DbColumnName("DocumentId");

        var alphaAaaResource = new QualifiedResourceName("Alpha", "Aaa");
        var alphaBbbResource = new QualifiedResourceName("Alpha", "Bbb");
        var betaCccResource = new QualifiedResourceName("Beta", "Ccc");

        var alphaAaaKey = new ResourceKeyEntry(1, alphaAaaResource, "1.0.0", false);
        var alphaBbbKey = new ResourceKeyEntry(2, alphaBbbResource, "1.0.0", false);
        var betaCccKey = new ResourceKeyEntry(3, betaCccResource, "1.0.0", false);

        DbTableModel CreateTable(DbSchemaName schema, string tableName)
        {
            var tableDef = new DbTableName(schema, tableName);
            return new DbTableModel(
                tableDef,
                new JsonPathExpression("$", []),
                new TableKey(
                    $"PK_{tableName}",
                    [new DbKeyColumn(documentIdColumn, ColumnKind.ParentKeyPart)]
                ),
                [
                    new DbColumnModel(
                        documentIdColumn,
                        ColumnKind.ParentKeyPart,
                        new RelationalScalarType(ScalarKind.Int64),
                        IsNullable: false,
                        SourceJsonPath: null,
                        TargetResource: null
                    ),
                ],
                []
            );
        }

        RelationalResourceModel CreateResourceModel(
            QualifiedResourceName resource,
            DbSchemaName schema,
            string tableName
        )
        {
            var table = CreateTable(schema, tableName);
            return new RelationalResourceModel(
                resource,
                schema,
                ResourceStorageKind.RelationalTables,
                table,
                [table],
                [],
                []
            );
        }

        return new DerivedRelationalModelSet(
            new EffectiveSchemaInfo(
                "1.0.0",
                "1.0.0",
                "hash",
                3,
                [0x01, 0x02, 0x03],
                [
                    new SchemaComponentInfo(
                        "alpha",
                        "Alpha",
                        "1.0.0",
                        false,
                        "aaaa0000aaaa0000aaaa0000aaaa0000aaaa0000aaaa0000aaaa0000aaaa0000"
                    ),
                    new SchemaComponentInfo(
                        "beta",
                        "Beta",
                        "1.0.0",
                        false,
                        "bbbb0000bbbb0000bbbb0000bbbb0000bbbb0000bbbb0000bbbb0000bbbb0000"
                    ),
                ],
                [alphaAaaKey, alphaBbbKey, betaCccKey]
            ),
            dialect,
            [
                new ProjectSchemaInfo("alpha", "Alpha", "1.0.0", false, alphaSchema),
                new ProjectSchemaInfo("beta", "Beta", "1.0.0", false, betaSchema),
            ],
            [
                new ConcreteResourceModel(
                    alphaAaaKey,
                    ResourceStorageKind.RelationalTables,
                    CreateResourceModel(alphaAaaResource, alphaSchema, "Aaa")
                ),
                new ConcreteResourceModel(
                    alphaBbbKey,
                    ResourceStorageKind.RelationalTables,
                    CreateResourceModel(alphaBbbResource, alphaSchema, "Bbb")
                ),
                new ConcreteResourceModel(
                    betaCccKey,
                    ResourceStorageKind.RelationalTables,
                    CreateResourceModel(betaCccResource, betaSchema, "Ccc")
                ),
            ],
            [],
            [],
            [],
            []
        );
    }
}

// ═══════════════════════════════════════════════════════════════════
// Basic Tests (existing)
// ═══════════════════════════════════════════════════════════════════

[TestFixture]
public class Given_Pgsql_Ddl_Emitter_With_Primary_Key_Constraint_Name
{
    private string _sql = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Pgsql);
        var emitter = new RelationalModelDdlEmitter(dialect);
        var modelSet = PrimaryKeyFixture.Build(dialect.Rules.Dialect, "PK_School");

        _sql = emitter.Emit(modelSet);
    }

    [Test]
    public void It_should_emit_named_primary_key_constraint()
    {
        _sql.Should().Contain("CONSTRAINT \"PK_School\" PRIMARY KEY (\"DocumentId\")");
    }
}

[TestFixture]
public class Given_Mssql_Ddl_Emitter_With_Primary_Key_Constraint_Name
{
    private string _sql = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Mssql);
        var emitter = new RelationalModelDdlEmitter(dialect);
        var modelSet = PrimaryKeyFixture.Build(dialect.Rules.Dialect, "PK_School");

        _sql = emitter.Emit(modelSet);
    }

    [Test]
    public void It_should_emit_named_primary_key_constraint()
    {
        _sql.Should().Contain("CONSTRAINT [PK_School] PRIMARY KEY ([DocumentId])");
    }
}

internal static class PrimaryKeyFixture
{
    internal static DerivedRelationalModelSet Build(SqlDialect dialect, string primaryKeyName)
    {
        var schema = new DbSchemaName("edfi");
        var tableName = new DbTableName(schema, "School");
        var columnName = new DbColumnName("DocumentId");
        var keyColumn = new DbKeyColumn(columnName, ColumnKind.ParentKeyPart);
        var resource = new QualifiedResourceName("Ed-Fi", "School");
        var resourceKey = new ResourceKeyEntry(1, resource, "1.0.0", false);
        var table = new DbTableModel(
            tableName,
            new JsonPathExpression("$", []),
            new TableKey(primaryKeyName, [keyColumn]),
            [
                new DbColumnModel(
                    columnName,
                    ColumnKind.ParentKeyPart,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
            ],
            []
        );
        var relationalModel = new RelationalResourceModel(
            resource,
            schema,
            ResourceStorageKind.RelationalTables,
            table,
            [table],
            [],
            []
        );

        return new DerivedRelationalModelSet(
            new EffectiveSchemaInfo(
                "1.0.0",
                "1.0.0",
                "hash",
                1,
                [0x01],
                [
                    new SchemaComponentInfo(
                        "ed-fi",
                        "Ed-Fi",
                        "1.0.0",
                        false,
                        "edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1"
                    ),
                ],
                [resourceKey]
            ),
            dialect,
            [new ProjectSchemaInfo("ed-fi", "Ed-Fi", "1.0.0", false, schema)],
            [new ConcreteResourceModel(resourceKey, ResourceStorageKind.RelationalTables, relationalModel)],
            [],
            [],
            [],
            []
        );
    }
}

internal static class ForeignKeyFixture
{
    internal static DerivedRelationalModelSet Build(SqlDialect dialect)
    {
        var schema = new DbSchemaName("edfi");
        var parentTableName = new DbTableName(schema, "School");
        var childTableName = new DbTableName(schema, "SchoolAddress");
        var documentIdColumn = new DbColumnName("DocumentId");
        var schoolIdColumn = new DbColumnName("SchoolId");
        var resource = new QualifiedResourceName("Ed-Fi", "School");
        var resourceKey = new ResourceKeyEntry(1, resource, "1.0.0", false);

        var parentTable = new DbTableModel(
            parentTableName,
            new JsonPathExpression("$", []),
            new TableKey("PK_School", [new DbKeyColumn(documentIdColumn, ColumnKind.ParentKeyPart)]),
            [
                new DbColumnModel(
                    documentIdColumn,
                    ColumnKind.ParentKeyPart,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    schoolIdColumn,
                    ColumnKind.Scalar,
                    new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
            ],
            []
        );

        var childTable = new DbTableModel(
            childTableName,
            new JsonPathExpression("$.addresses[*]", []),
            new TableKey(
                "PK_SchoolAddress",
                [
                    new DbKeyColumn(documentIdColumn, ColumnKind.ParentKeyPart),
                    new DbKeyColumn(new DbColumnName("AddressTypeId"), ColumnKind.Scalar),
                ]
            ),
            [
                new DbColumnModel(
                    documentIdColumn,
                    ColumnKind.ParentKeyPart,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    new DbColumnName("AddressTypeId"),
                    ColumnKind.Scalar,
                    new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
            ],
            [
                new TableConstraint.ForeignKey(
                    "FK_SchoolAddress_School",
                    [documentIdColumn],
                    parentTableName,
                    [documentIdColumn],
                    ReferentialAction.Cascade,
                    ReferentialAction.NoAction
                ),
            ]
        );

        var relationalModel = new RelationalResourceModel(
            resource,
            schema,
            ResourceStorageKind.RelationalTables,
            parentTable,
            [parentTable, childTable],
            [],
            []
        );

        return new DerivedRelationalModelSet(
            new EffectiveSchemaInfo(
                "1.0.0",
                "1.0.0",
                "hash",
                1,
                [0x01],
                [
                    new SchemaComponentInfo(
                        "ed-fi",
                        "Ed-Fi",
                        "1.0.0",
                        false,
                        "edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1"
                    ),
                ],
                [resourceKey]
            ),
            dialect,
            [new ProjectSchemaInfo("ed-fi", "Ed-Fi", "1.0.0", false, schema)],
            [new ConcreteResourceModel(resourceKey, ResourceStorageKind.RelationalTables, relationalModel)],
            [],
            [],
            [],
            []
        );
    }
}

internal static class UnboundedStringFixture
{
    internal static DerivedRelationalModelSet Build(SqlDialect dialect)
    {
        var schema = new DbSchemaName("edfi");
        var tableName = new DbTableName(schema, "School");
        var documentIdColumn = new DbColumnName("DocumentId");
        var unboundedColumn = new DbColumnName("UnboundedColumn");
        var resource = new QualifiedResourceName("Ed-Fi", "School");
        var resourceKey = new ResourceKeyEntry(1, resource, "1.0.0", false);

        var table = new DbTableModel(
            tableName,
            new JsonPathExpression("$", []),
            new TableKey("PK_School", [new DbKeyColumn(documentIdColumn, ColumnKind.ParentKeyPart)]),
            [
                new DbColumnModel(
                    documentIdColumn,
                    ColumnKind.ParentKeyPart,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    unboundedColumn,
                    ColumnKind.Scalar,
                    new RelationalScalarType(ScalarKind.String, MaxLength: null), // Unbounded
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
            ],
            []
        );

        var relationalModel = new RelationalResourceModel(
            resource,
            schema,
            ResourceStorageKind.RelationalTables,
            table,
            [table],
            [],
            []
        );

        return new DerivedRelationalModelSet(
            new EffectiveSchemaInfo(
                "1.0.0",
                "1.0.0",
                "hash",
                1,
                [0x01],
                [
                    new SchemaComponentInfo(
                        "ed-fi",
                        "Ed-Fi",
                        "1.0.0",
                        false,
                        "edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1"
                    ),
                ],
                [resourceKey]
            ),
            dialect,
            [new ProjectSchemaInfo("ed-fi", "Ed-Fi", "1.0.0", false, schema)],
            [new ConcreteResourceModel(resourceKey, ResourceStorageKind.RelationalTables, relationalModel)],
            [],
            [],
            [],
            []
        );
    }
}

internal static class AbstractIdentityTableFixture
{
    internal static DerivedRelationalModelSet Build(SqlDialect dialect)
    {
        var schema = new DbSchemaName("edfi");
        var identityTableName = new DbTableName(schema, "EducationOrganizationIdentity");
        var documentIdColumn = new DbColumnName("DocumentId");
        var resourceKeyIdColumn = new DbColumnName("ResourceKeyId");
        var discriminatorColumn = new DbColumnName("Discriminator");
        var resource = new QualifiedResourceName("Ed-Fi", "EducationOrganization");
        var resourceKey = new ResourceKeyEntry(1, resource, "1.0.0", true); // Abstract

        var identityTable = new DbTableModel(
            identityTableName,
            new JsonPathExpression("$", []),
            new TableKey(
                "PK_EducationOrganizationIdentity",
                [new DbKeyColumn(documentIdColumn, ColumnKind.ParentKeyPart)]
            ),
            [
                new DbColumnModel(
                    documentIdColumn,
                    ColumnKind.ParentKeyPart,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    resourceKeyIdColumn,
                    ColumnKind.Scalar,
                    new RelationalScalarType(ScalarKind.Int16),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    discriminatorColumn,
                    ColumnKind.Scalar,
                    new RelationalScalarType(ScalarKind.String, MaxLength: 50),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
            ],
            []
        );

        var abstractIdentityTable = new AbstractIdentityTableInfo(resourceKey, identityTable);

        return new DerivedRelationalModelSet(
            new EffectiveSchemaInfo(
                "1.0.0",
                "1.0.0",
                "hash",
                1,
                [0x01],
                [
                    new SchemaComponentInfo(
                        "ed-fi",
                        "Ed-Fi",
                        "1.0.0",
                        false,
                        "edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1"
                    ),
                ],
                [resourceKey]
            ),
            dialect,
            [new ProjectSchemaInfo("ed-fi", "Ed-Fi", "1.0.0", false, schema)],
            [],
            [abstractIdentityTable],
            [],
            [],
            []
        );
    }
}

internal static class AbstractUnionViewFixture
{
    internal static DerivedRelationalModelSet Build(SqlDialect dialect)
    {
        var schema = new DbSchemaName("edfi");
        var schoolTableName = new DbTableName(schema, "School");
        var districtTableName = new DbTableName(schema, "LocalEducationAgency");
        var viewName = new DbTableName(schema, "EducationOrganization");
        var documentIdColumn = new DbColumnName("DocumentId");
        var resourceKeyIdColumn = new DbColumnName("ResourceKeyId");
        var discriminatorColumn = new DbColumnName("Discriminator");

        var abstractResource = new QualifiedResourceName("Ed-Fi", "EducationOrganization");
        var schoolResource = new QualifiedResourceName("Ed-Fi", "School");
        var districtResource = new QualifiedResourceName("Ed-Fi", "LocalEducationAgency");
        var abstractResourceKey = new ResourceKeyEntry(1, abstractResource, "1.0.0", true);
        var schoolResourceKey = new ResourceKeyEntry(42, schoolResource, "1.0.0", false);
        var districtResourceKey = new ResourceKeyEntry(43, districtResource, "1.0.0", false);

        List<AbstractUnionViewOutputColumn> outputColumns =
        [
            new(documentIdColumn, new RelationalScalarType(ScalarKind.Int64), null, null),
            new(resourceKeyIdColumn, new RelationalScalarType(ScalarKind.Int16), null, null),
            new(discriminatorColumn, new RelationalScalarType(ScalarKind.String, MaxLength: 50), null, null),
        ];

        var schoolArm = new AbstractUnionViewArm(
            schoolResourceKey,
            schoolTableName,
            [
                new AbstractUnionViewProjectionExpression.SourceColumn(documentIdColumn),
                new AbstractUnionViewProjectionExpression.Int16Literal(schoolResourceKey.ResourceKeyId),
                new AbstractUnionViewProjectionExpression.StringLiteral("School"),
            ]
        );

        var districtArm = new AbstractUnionViewArm(
            districtResourceKey,
            districtTableName,
            [
                new AbstractUnionViewProjectionExpression.SourceColumn(documentIdColumn),
                new AbstractUnionViewProjectionExpression.Int16Literal(districtResourceKey.ResourceKeyId),
                new AbstractUnionViewProjectionExpression.StringLiteral("LocalEducationAgency"),
            ]
        );

        var unionView = new AbstractUnionViewInfo(
            abstractResourceKey,
            viewName,
            outputColumns,
            [schoolArm, districtArm]
        );

        // Create identity table
        var identityTable = new DbTableModel(
            new DbTableName(schema, "EducationOrganizationIdentity"),
            new JsonPathExpression("$", []),
            new TableKey(
                "PK_EducationOrganizationIdentity",
                [new DbKeyColumn(documentIdColumn, ColumnKind.ParentKeyPart)]
            ),
            [
                new DbColumnModel(
                    documentIdColumn,
                    ColumnKind.ParentKeyPart,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    resourceKeyIdColumn,
                    ColumnKind.Scalar,
                    new RelationalScalarType(ScalarKind.Int16),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    discriminatorColumn,
                    ColumnKind.Scalar,
                    new RelationalScalarType(ScalarKind.String, MaxLength: 50),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
            ],
            []
        );

        var abstractIdentityTable = new AbstractIdentityTableInfo(abstractResourceKey, identityTable);

        return new DerivedRelationalModelSet(
            new EffectiveSchemaInfo(
                "1.0.0",
                "1.0.0",
                "hash",
                3,
                [0x01, 0x02, 0x03],
                [
                    new SchemaComponentInfo(
                        "ed-fi",
                        "Ed-Fi",
                        "1.0.0",
                        false,
                        "edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1"
                    ),
                ],
                [abstractResourceKey, schoolResourceKey, districtResourceKey]
            ),
            dialect,
            [new ProjectSchemaInfo("ed-fi", "Ed-Fi", "1.0.0", false, schema)],
            [],
            [abstractIdentityTable],
            [unionView],
            [],
            []
        );
    }
}

internal static class UnboundedStringUnionViewFixture
{
    internal static DerivedRelationalModelSet Build(SqlDialect dialect)
    {
        var schema = new DbSchemaName("edfi");
        var testTableName = new DbTableName(schema, "Test");
        var viewName = new DbTableName(schema, "TestView");
        var documentIdColumn = new DbColumnName("DocumentId");
        var unboundedColumn = new DbColumnName("UnboundedField");

        var abstractResource = new QualifiedResourceName("Ed-Fi", "TestAbstract");
        var concreteResource = new QualifiedResourceName("Ed-Fi", "Test");
        var abstractResourceKey = new ResourceKeyEntry(1, abstractResource, "1.0.0", true);
        var concreteResourceKey = new ResourceKeyEntry(2, concreteResource, "1.0.0", false);

        // Output column with unbounded string (no MaxLength)
        List<AbstractUnionViewOutputColumn> outputColumns =
        [
            new(documentIdColumn, new RelationalScalarType(ScalarKind.Int64), null, null),
            new(unboundedColumn, new RelationalScalarType(ScalarKind.String), null, null), // No MaxLength = unbounded
        ];

        var testArm = new AbstractUnionViewArm(
            concreteResourceKey,
            testTableName,
            [
                new AbstractUnionViewProjectionExpression.SourceColumn(documentIdColumn),
                new AbstractUnionViewProjectionExpression.StringLiteral("TestValue"),
            ]
        );

        var unionView = new AbstractUnionViewInfo(abstractResourceKey, viewName, outputColumns, [testArm]);

        return new DerivedRelationalModelSet(
            new EffectiveSchemaInfo(
                "1.0.0",
                "1.0.0",
                "hash",
                1,
                [0x01],
                [
                    new SchemaComponentInfo(
                        "ed-fi",
                        "Ed-Fi",
                        "1.0.0",
                        false,
                        "edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1"
                    ),
                ],
                [abstractResourceKey, concreteResourceKey]
            ),
            dialect,
            [new ProjectSchemaInfo("ed-fi", "Ed-Fi", "1.0.0", false, schema)],
            [],
            [],
            [unionView],
            [],
            []
        );
    }
}

// ═══════════════════════════════════════════════════════════════════
// Extension Table Tests
// ═══════════════════════════════════════════════════════════════════

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_Pgsql_And_Extension_Tables
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Pgsql);
        var emitter = new RelationalModelDdlEmitter(dialect);
        var modelSet = ExtensionTableFixture.Build(dialect.Rules.Dialect);

        _ddl = emitter.Emit(modelSet);
    }

    [Test]
    public void It_should_create_core_schema()
    {
        _ddl.Should().Contain("CREATE SCHEMA IF NOT EXISTS \"edfi\"");
    }

    [Test]
    public void It_should_create_extension_schema()
    {
        _ddl.Should().Contain("CREATE SCHEMA IF NOT EXISTS \"sample\"");
    }

    [Test]
    public void It_should_create_extension_table_in_extension_schema()
    {
        _ddl.Should().Contain("CREATE TABLE IF NOT EXISTS \"sample\".\"SchoolExtension\"");
    }

    [Test]
    public void It_should_create_cascade_fk_to_base_table()
    {
        _ddl.Should().Contain("\"FK_SchoolExtension_School\"");
        _ddl.Should().Contain("REFERENCES \"edfi\".\"School\"");
        _ddl.Should().Contain("ON DELETE CASCADE");
    }

    [Test]
    public void It_should_emit_extension_schema_before_extension_tables()
    {
        var sampleSchemaIndex = _ddl.IndexOf("CREATE SCHEMA IF NOT EXISTS \"sample\"");
        var extensionTableIndex = _ddl.IndexOf("CREATE TABLE IF NOT EXISTS \"sample\".\"SchoolExtension\"");

        sampleSchemaIndex
            .Should()
            .BeGreaterOrEqualTo(0, "expected CREATE SCHEMA IF NOT EXISTS \"sample\" in DDL");
        extensionTableIndex
            .Should()
            .BeGreaterOrEqualTo(
                0,
                "expected CREATE TABLE IF NOT EXISTS \"sample\".\"SchoolExtension\" in DDL"
            );
        sampleSchemaIndex.Should().BeLessThan(extensionTableIndex);
    }

    [Test]
    public void It_should_emit_base_table_before_extension_table()
    {
        var baseTableIndex = _ddl.IndexOf("CREATE TABLE IF NOT EXISTS \"edfi\".\"School\"");
        var extensionTableIndex = _ddl.IndexOf("CREATE TABLE IF NOT EXISTS \"sample\".\"SchoolExtension\"");

        baseTableIndex
            .Should()
            .BeGreaterOrEqualTo(0, "expected CREATE TABLE IF NOT EXISTS \"edfi\".\"School\" in DDL");
        extensionTableIndex
            .Should()
            .BeGreaterOrEqualTo(
                0,
                "expected CREATE TABLE IF NOT EXISTS \"sample\".\"SchoolExtension\" in DDL"
            );
        baseTableIndex.Should().BeLessThan(extensionTableIndex);
    }
}

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_Mssql_And_Extension_Tables
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Mssql);
        var emitter = new RelationalModelDdlEmitter(dialect);
        var modelSet = ExtensionTableFixture.Build(dialect.Rules.Dialect);

        _ddl = emitter.Emit(modelSet);
    }

    [Test]
    public void It_should_create_extension_table_in_extension_schema()
    {
        // MSSQL uses IF OBJECT_ID() IS NULL pattern for idempotent table creation
        _ddl.Should().Contain("CREATE TABLE [sample].[SchoolExtension]");
        _ddl.Should().Contain("IF OBJECT_ID(N'sample.SchoolExtension', N'U') IS NULL");
    }

    [Test]
    public void It_should_create_cascade_fk_to_base_table()
    {
        _ddl.Should().Contain("[FK_SchoolExtension_School]");
        _ddl.Should().Contain("REFERENCES [edfi].[School]");
        _ddl.Should().Contain("ON DELETE CASCADE");
    }

    [Test]
    public void It_should_emit_base_table_before_extension_table()
    {
        // MSSQL uses IF OBJECT_ID() IS NULL pattern for idempotent table creation
        var baseTableIndex = _ddl.IndexOf("CREATE TABLE [edfi].[School]");
        var extensionTableIndex = _ddl.IndexOf("CREATE TABLE [sample].[SchoolExtension]");

        baseTableIndex.Should().BeGreaterOrEqualTo(0, "expected CREATE TABLE [edfi].[School] in DDL");
        extensionTableIndex
            .Should()
            .BeGreaterOrEqualTo(0, "expected CREATE TABLE [sample].[SchoolExtension] in DDL");
        baseTableIndex.Should().BeLessThan(extensionTableIndex);
    }
}

internal static class ExtensionTableFixture
{
    internal static DerivedRelationalModelSet Build(SqlDialect dialect)
    {
        var edfiSchema = new DbSchemaName("edfi");
        var sampleSchema = new DbSchemaName("sample");
        var resource = new QualifiedResourceName("Ed-Fi", "School");
        var resourceKey = new ResourceKeyEntry(1, resource, "1.0.0", false);

        var documentIdColumn = new DbColumnName("DocumentId");
        var schoolIdColumn = new DbColumnName("SchoolId");
        var extensionDataColumn = new DbColumnName("ExtensionData");

        // Core table: School
        var schoolTableName = new DbTableName(edfiSchema, "School");
        var schoolTable = new DbTableModel(
            schoolTableName,
            new JsonPathExpression("$", []),
            new TableKey("PK_School", [new DbKeyColumn(documentIdColumn, ColumnKind.ParentKeyPart)]),
            [
                new DbColumnModel(
                    documentIdColumn,
                    ColumnKind.ParentKeyPart,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    schoolIdColumn,
                    ColumnKind.Scalar,
                    new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
            ],
            []
        );

        // Extension table: SchoolExtension
        var schoolExtTableName = new DbTableName(sampleSchema, "SchoolExtension");
        var schoolExtTable = new DbTableModel(
            schoolExtTableName,
            new JsonPathExpression("$._ext.sample", []),
            new TableKey("PK_SchoolExtension", [new DbKeyColumn(documentIdColumn, ColumnKind.ParentKeyPart)]),
            [
                new DbColumnModel(
                    documentIdColumn,
                    ColumnKind.ParentKeyPart,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    extensionDataColumn,
                    ColumnKind.Scalar,
                    new RelationalScalarType(ScalarKind.String, MaxLength: 200),
                    IsNullable: true,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
            ],
            [
                new TableConstraint.ForeignKey(
                    "FK_SchoolExtension_School",
                    [documentIdColumn],
                    schoolTableName,
                    [documentIdColumn],
                    ReferentialAction.Cascade,
                    ReferentialAction.NoAction
                ),
            ]
        );

        var relationalModel = new RelationalResourceModel(
            resource,
            edfiSchema,
            ResourceStorageKind.RelationalTables,
            schoolTable,
            [schoolTable, schoolExtTable],
            [],
            []
        );

        return new DerivedRelationalModelSet(
            new EffectiveSchemaInfo(
                "1.0.0",
                "1.0.0",
                "hash",
                1,
                [0x01],
                [
                    new SchemaComponentInfo(
                        "ed-fi",
                        "Ed-Fi",
                        "1.0.0",
                        false,
                        "edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1"
                    ),
                    new SchemaComponentInfo(
                        "sample",
                        "Sample",
                        "1.0.0",
                        false,
                        "aaaa0000aaaa0000aaaa0000aaaa0000aaaa0000aaaa0000aaaa0000aaaa0000"
                    ),
                ],
                [resourceKey]
            ),
            dialect,
            [
                new ProjectSchemaInfo("ed-fi", "Ed-Fi", "1.0.0", false, edfiSchema),
                new ProjectSchemaInfo("sample", "Sample", "1.0.0", false, sampleSchema),
            ],
            [new ConcreteResourceModel(resourceKey, ResourceStorageKind.RelationalTables, relationalModel)],
            [],
            [],
            [],
            []
        );
    }
}

internal static class TriggerFixture
{
    internal static DerivedRelationalModelSet Build(SqlDialect dialect)
    {
        var schema = new DbSchemaName("edfi");
        var tableName = new DbTableName(schema, "School");
        var documentIdColumn = new DbColumnName("DocumentId");
        var resource = new QualifiedResourceName("Ed-Fi", "School");
        var resourceKey = new ResourceKeyEntry(1, resource, "1.0.0", false);

        var table = new DbTableModel(
            tableName,
            new JsonPathExpression("$", []),
            new TableKey("PK_School", [new DbKeyColumn(documentIdColumn, ColumnKind.ParentKeyPart)]),
            [
                new DbColumnModel(
                    documentIdColumn,
                    ColumnKind.ParentKeyPart,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
            ],
            []
        );

        var relationalModel = new RelationalResourceModel(
            resource,
            schema,
            ResourceStorageKind.RelationalTables,
            table,
            [table],
            [],
            []
        );

        var trigger = new DbTriggerInfo(
            new DbTriggerName("TR_School_DocumentStamping"),
            tableName,
            [documentIdColumn],
            [],
            new TriggerKindParameters.DocumentStamping(),
            StampTargetTable: tableName
        );

        return new DerivedRelationalModelSet(
            new EffectiveSchemaInfo(
                "1.0.0",
                "1.0.0",
                "hash",
                1,
                [0x01],
                [
                    new SchemaComponentInfo(
                        "ed-fi",
                        "Ed-Fi",
                        "1.0.0",
                        false,
                        "edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1"
                    ),
                ],
                [resourceKey]
            ),
            dialect,
            [new ProjectSchemaInfo("ed-fi", "Ed-Fi", "1.0.0", false, schema)],
            [new ConcreteResourceModel(resourceKey, ResourceStorageKind.RelationalTables, relationalModel)],
            [],
            [],
            [],
            [trigger]
        );
    }
}

internal static class PgsqlDocumentStampingFixture
{
    internal static DerivedRelationalModelSet Build()
    {
        var dialect = SqlDialect.Pgsql;
        var schema = new DbSchemaName("edfi");
        var tableName = new DbTableName(schema, "School");
        var childTableName = new DbTableName(schema, "SchoolAddress");
        var collectionItemIdColumn = new DbColumnName("CollectionItemId");
        var documentIdColumn = new DbColumnName("DocumentId");
        var schoolIdColumn = new DbColumnName("SchoolId");
        var contentVersionColumn = new DbColumnName("ContentVersion");
        var contentLastModifiedAtColumn = new DbColumnName("ContentLastModifiedAt");
        var extensionDataColumn = new DbColumnName("ExtensionData");
        var childDocumentIdColumn = new DbColumnName("School_DocumentId");
        var streetNumberNameColumn = new DbColumnName("StreetNumberName");
        var extensionTableName = new DbTableName(schema, "SchoolExtension");
        var nestedChildTableName = new DbTableName(schema, "SchoolAddressPeriod");
        var collectionAlignedExtTableName = new DbTableName(schema, "SchoolExtensionAddress");
        var addressCollectionItemIdColumn = new DbColumnName("SchoolAddress_CollectionItemId");
        var beginDateColumn = new DbColumnName("BeginDate");
        var extAddressDataColumn = new DbColumnName("ExtAddressData");
        var resource = new QualifiedResourceName("Ed-Fi", "School");
        var resourceKey = new ResourceKeyEntry(1, resource, "1.0.0", false);

        var rootTable = new DbTableModel(
            tableName,
            new JsonPathExpression("$", []),
            new TableKey("PK_School", [new DbKeyColumn(documentIdColumn, ColumnKind.ParentKeyPart)]),
            [
                new DbColumnModel(
                    documentIdColumn,
                    ColumnKind.ParentKeyPart,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    schoolIdColumn,
                    ColumnKind.Scalar,
                    new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: false,
                    SourceJsonPath: new JsonPathExpression("$.schoolId", []),
                    TargetResource: null
                ),
                new DbColumnModel(
                    contentVersionColumn,
                    ColumnKind.MirroredContentVersion,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                )
                {
                    IsWritable = false,
                },
                new DbColumnModel(
                    contentLastModifiedAtColumn,
                    ColumnKind.AuthoritativeContentLastModifiedAt,
                    new RelationalScalarType(ScalarKind.DateTime),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                )
                {
                    IsWritable = false,
                },
                new DbColumnModel(
                    new DbColumnName("ContentCreatedAt"),
                    ColumnKind.AuthoritativeContentCreatedAt,
                    new RelationalScalarType(ScalarKind.DateTime),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                )
                {
                    IsWritable = false,
                },
            ],
            []
        )
        {
            IdentityMetadata = new DbTableIdentityMetadata(
                DbTableKind.Root,
                [documentIdColumn],
                [documentIdColumn],
                [],
                []
            ),
        };

        var childTable = new DbTableModel(
            childTableName,
            new JsonPathExpression("$.addresses[*]", []),
            new TableKey(
                "PK_SchoolAddress",
                [new DbKeyColumn(collectionItemIdColumn, ColumnKind.CollectionKey)]
            ),
            [
                new DbColumnModel(
                    collectionItemIdColumn,
                    ColumnKind.CollectionKey,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    childDocumentIdColumn,
                    ColumnKind.ParentKeyPart,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    streetNumberNameColumn,
                    ColumnKind.Scalar,
                    new RelationalScalarType(ScalarKind.String, MaxLength: 150),
                    IsNullable: true,
                    SourceJsonPath: new JsonPathExpression("$.addresses[*].streetNumberName", []),
                    TargetResource: null
                ),
            ],
            []
        )
        {
            IdentityMetadata = new DbTableIdentityMetadata(
                DbTableKind.Collection,
                [collectionItemIdColumn],
                [childDocumentIdColumn],
                [childDocumentIdColumn],
                []
            ),
        };

        var rootExtensionTable = new DbTableModel(
            extensionTableName,
            new JsonPathExpression("$._ext.sample", []),
            new TableKey("PK_SchoolExtension", [new DbKeyColumn(documentIdColumn, ColumnKind.ParentKeyPart)]),
            [
                new DbColumnModel(
                    documentIdColumn,
                    ColumnKind.ParentKeyPart,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    extensionDataColumn,
                    ColumnKind.Scalar,
                    new RelationalScalarType(ScalarKind.String, MaxLength: 150),
                    IsNullable: true,
                    SourceJsonPath: new JsonPathExpression("$._ext.sample.extensionData", []),
                    TargetResource: null
                ),
            ],
            []
        )
        {
            IdentityMetadata = new DbTableIdentityMetadata(
                DbTableKind.RootExtension,
                [documentIdColumn],
                [documentIdColumn],
                [documentIdColumn],
                []
            ),
        };

        // A nested (two-level) collection: its owning root locator is still the resource root
        // (School_DocumentId), not its immediate parent (SchoolAddress). Proves nested-child stamping
        // resolves to the resource root.
        var nestedChildTable = new DbTableModel(
            nestedChildTableName,
            new JsonPathExpression("$.addresses[*].periods[*]", []),
            new TableKey(
                "PK_SchoolAddressPeriod",
                [new DbKeyColumn(collectionItemIdColumn, ColumnKind.CollectionKey)]
            ),
            [
                new DbColumnModel(
                    collectionItemIdColumn,
                    ColumnKind.CollectionKey,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    addressCollectionItemIdColumn,
                    ColumnKind.ParentKeyPart,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    childDocumentIdColumn,
                    ColumnKind.ParentKeyPart,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    beginDateColumn,
                    ColumnKind.Scalar,
                    new RelationalScalarType(ScalarKind.String, MaxLength: 10),
                    IsNullable: true,
                    SourceJsonPath: new JsonPathExpression("$.addresses[*].periods[*].beginDate", []),
                    TargetResource: null
                ),
            ],
            []
        )
        {
            IdentityMetadata = new DbTableIdentityMetadata(
                DbTableKind.Collection,
                [collectionItemIdColumn],
                [childDocumentIdColumn],
                [addressCollectionItemIdColumn],
                []
            ),
        };

        // A collection-aligned _ext table: a non-root stamping source (despite the _ext name) whose
        // owning root locator is the resource root (School_DocumentId).
        var collectionAlignedExtTable = new DbTableModel(
            collectionAlignedExtTableName,
            new JsonPathExpression("$.addresses[*]._ext.sample", []),
            new TableKey(
                "PK_SchoolExtensionAddress",
                [new DbKeyColumn(collectionItemIdColumn, ColumnKind.CollectionKey)]
            ),
            [
                new DbColumnModel(
                    collectionItemIdColumn,
                    ColumnKind.CollectionKey,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    childDocumentIdColumn,
                    ColumnKind.ParentKeyPart,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    extAddressDataColumn,
                    ColumnKind.Scalar,
                    new RelationalScalarType(ScalarKind.String, MaxLength: 150),
                    IsNullable: true,
                    SourceJsonPath: new JsonPathExpression("$.addresses[*]._ext.sample.extAddressData", []),
                    TargetResource: null
                ),
            ],
            []
        )
        {
            IdentityMetadata = new DbTableIdentityMetadata(
                DbTableKind.ExtensionCollection,
                [collectionItemIdColumn],
                [childDocumentIdColumn],
                [childDocumentIdColumn],
                []
            ),
        };

        var relationalModel = new RelationalResourceModel(
            resource,
            schema,
            ResourceStorageKind.RelationalTables,
            rootTable,
            [rootTable, childTable, rootExtensionTable, nestedChildTable, collectionAlignedExtTable],
            [],
            []
        );

        IReadOnlyList<DbTriggerInfo> triggers =
        [
            new(
                new DbTriggerName("TR_School_Stamp"),
                tableName,
                [documentIdColumn],
                [schoolIdColumn],
                new TriggerKindParameters.DocumentStamping(),
                StampTargetTable: tableName
            ),
            new(
                new DbTriggerName("TR_SchoolAddress_Stamp"),
                childTableName,
                [childDocumentIdColumn],
                [],
                new TriggerKindParameters.DocumentStamping(),
                StampTargetTable: tableName
            ),
            new(
                new DbTriggerName("TR_SchoolExtension_Stamp"),
                extensionTableName,
                [documentIdColumn],
                [],
                new TriggerKindParameters.DocumentStamping(),
                StampTargetTable: tableName
            ),
            new(
                new DbTriggerName("TR_SchoolAddressPeriod_Stamp"),
                nestedChildTableName,
                [childDocumentIdColumn],
                [],
                new TriggerKindParameters.DocumentStamping(),
                StampTargetTable: tableName
            ),
            new(
                new DbTriggerName("TR_SchoolExtensionAddress_Stamp"),
                collectionAlignedExtTableName,
                [childDocumentIdColumn],
                [],
                new TriggerKindParameters.DocumentStamping(),
                StampTargetTable: tableName
            ),
        ];

        return new DerivedRelationalModelSet(
            new EffectiveSchemaInfo(
                "1.0.0",
                "1.0.0",
                "hash",
                1,
                [0x01],
                [
                    new SchemaComponentInfo(
                        "ed-fi",
                        "Ed-Fi",
                        "1.0.0",
                        false,
                        "edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1"
                    ),
                ],
                [resourceKey]
            ),
            dialect,
            [new ProjectSchemaInfo("ed-fi", "Ed-Fi", "1.0.0", false, schema)],
            [new ConcreteResourceModel(resourceKey, ResourceStorageKind.RelationalTables, relationalModel)],
            [],
            [],
            [],
            triggers
        );
    }
}

internal static class MssqlDocumentStampingFixture
{
    internal static DerivedRelationalModelSet Build()
    {
        var dialect = SqlDialect.Mssql;
        var schema = new DbSchemaName("edfi");
        var tableName = new DbTableName(schema, "School");
        var childTableName = new DbTableName(schema, "SchoolAddress");
        var collectionItemIdColumn = new DbColumnName("CollectionItemId");
        var documentIdColumn = new DbColumnName("DocumentId");
        var schoolIdColumn = new DbColumnName("SchoolId");
        var contentVersionColumn = new DbColumnName("ContentVersion");
        var contentLastModifiedAtColumn = new DbColumnName("ContentLastModifiedAt");
        var childDocumentIdColumn = new DbColumnName("School_DocumentId");
        var streetNumberNameColumn = new DbColumnName("StreetNumberName");
        var resource = new QualifiedResourceName("Ed-Fi", "School");
        var resourceKey = new ResourceKeyEntry(1, resource, "1.0.0", false);

        var rootTable = new DbTableModel(
            tableName,
            new JsonPathExpression("$", []),
            new TableKey("PK_School", [new DbKeyColumn(documentIdColumn, ColumnKind.ParentKeyPart)]),
            [
                new DbColumnModel(
                    documentIdColumn,
                    ColumnKind.ParentKeyPart,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    schoolIdColumn,
                    ColumnKind.Scalar,
                    new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: false,
                    SourceJsonPath: new JsonPathExpression("$.schoolId", []),
                    TargetResource: null
                ),
                new DbColumnModel(
                    contentVersionColumn,
                    ColumnKind.MirroredContentVersion,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                )
                {
                    IsWritable = false,
                },
                new DbColumnModel(
                    contentLastModifiedAtColumn,
                    ColumnKind.AuthoritativeContentLastModifiedAt,
                    new RelationalScalarType(ScalarKind.DateTime),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                )
                {
                    IsWritable = false,
                },
                new DbColumnModel(
                    new DbColumnName("ContentCreatedAt"),
                    ColumnKind.AuthoritativeContentCreatedAt,
                    new RelationalScalarType(ScalarKind.DateTime),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                )
                {
                    IsWritable = false,
                },
            ],
            []
        );

        var childTable = new DbTableModel(
            childTableName,
            new JsonPathExpression("$.addresses[*]", []),
            new TableKey(
                "PK_SchoolAddress",
                [new DbKeyColumn(collectionItemIdColumn, ColumnKind.CollectionKey)]
            ),
            [
                new DbColumnModel(
                    collectionItemIdColumn,
                    ColumnKind.CollectionKey,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    childDocumentIdColumn,
                    ColumnKind.ParentKeyPart,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    streetNumberNameColumn,
                    ColumnKind.Scalar,
                    new RelationalScalarType(ScalarKind.String, MaxLength: 150),
                    IsNullable: true,
                    SourceJsonPath: new JsonPathExpression("$.addresses[*].streetNumberName", []),
                    TargetResource: null
                ),
            ],
            []
        );

        var relationalModel = new RelationalResourceModel(
            resource,
            schema,
            ResourceStorageKind.RelationalTables,
            rootTable,
            [rootTable, childTable],
            [],
            []
        );

        IReadOnlyList<DbTriggerInfo> triggers =
        [
            new(
                new DbTriggerName("TR_School_Stamp"),
                tableName,
                [documentIdColumn],
                [schoolIdColumn],
                new TriggerKindParameters.DocumentStamping(),
                StampTargetTable: tableName
            ),
            new(
                new DbTriggerName("TR_SchoolAddress_Stamp"),
                childTableName,
                [childDocumentIdColumn],
                [],
                new TriggerKindParameters.DocumentStamping(),
                StampTargetTable: tableName
            ),
        ];

        return new DerivedRelationalModelSet(
            new EffectiveSchemaInfo(
                "1.0.0",
                "1.0.0",
                "hash",
                1,
                [0x01],
                [
                    new SchemaComponentInfo(
                        "ed-fi",
                        "Ed-Fi",
                        "1.0.0",
                        false,
                        "edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1"
                    ),
                ],
                [resourceKey]
            ),
            dialect,
            [new ProjectSchemaInfo("ed-fi", "Ed-Fi", "1.0.0", false, schema)],
            [new ConcreteResourceModel(resourceKey, ResourceStorageKind.RelationalTables, relationalModel)],
            [],
            [],
            [],
            triggers
        );
    }
}

internal static class AbstractIdentityTableFkFixture
{
    internal static DerivedRelationalModelSet Build(SqlDialect dialect)
    {
        var edfiSchema = new DbSchemaName("edfi");
        var dmsSchema = new DbSchemaName("dms");
        var documentIdColumn = new DbColumnName("DocumentId");
        var testIdColumn = new DbColumnName("TestId");
        var resourceKeyIdColumn = new DbColumnName("ResourceKeyId");
        var discriminatorColumn = new DbColumnName("Discriminator");

        var abstractResource = new QualifiedResourceName("Ed-Fi", "Test");
        var abstractResourceKey = new ResourceKeyEntry(1, abstractResource, "1.0.0", true);

        // Abstract identity table with FK to dms.Document
        var identityTableName = new DbTableName(edfiSchema, "TestIdentity");
        var identityTable = new AbstractIdentityTableInfo(
            abstractResourceKey,
            new DbTableModel(
                identityTableName,
                new JsonPathExpression("$", []),
                new TableKey(
                    "PK_TestIdentity",
                    [new DbKeyColumn(documentIdColumn, ColumnKind.ParentKeyPart)]
                ),
                [
                    new DbColumnModel(
                        documentIdColumn,
                        ColumnKind.ParentKeyPart,
                        new RelationalScalarType(ScalarKind.Int64),
                        IsNullable: false,
                        SourceJsonPath: null,
                        TargetResource: null
                    ),
                    new DbColumnModel(
                        testIdColumn,
                        ColumnKind.Scalar,
                        new RelationalScalarType(ScalarKind.Int32),
                        IsNullable: false,
                        SourceJsonPath: null,
                        TargetResource: null
                    ),
                    new DbColumnModel(
                        resourceKeyIdColumn,
                        ColumnKind.Scalar,
                        new RelationalScalarType(ScalarKind.Int16),
                        IsNullable: false,
                        SourceJsonPath: null,
                        TargetResource: null
                    ),
                    new DbColumnModel(
                        discriminatorColumn,
                        ColumnKind.Scalar,
                        new RelationalScalarType(ScalarKind.String, MaxLength: 50),
                        IsNullable: false,
                        SourceJsonPath: null,
                        TargetResource: null
                    ),
                ],
                [
                    // FK from abstract identity table to dms.Document (as created by BuildIdentityTableConstraints)
                    new TableConstraint.ForeignKey(
                        "FK_TestIdentity_DocumentResourceKey",
                        [documentIdColumn, resourceKeyIdColumn],
                        new DbTableName(dmsSchema, "Document"),
                        [documentIdColumn, resourceKeyIdColumn],
                        ReferentialAction.Cascade,
                        ReferentialAction.NoAction
                    ),
                ]
            )
        );

        return new DerivedRelationalModelSet(
            new EffectiveSchemaInfo(
                "1.0.0",
                "1.0.0",
                "hash",
                1,
                [0x01],
                [
                    new SchemaComponentInfo(
                        "ed-fi",
                        "Ed-Fi",
                        "1.0.0",
                        false,
                        "edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1"
                    ),
                ],
                [abstractResourceKey]
            ),
            dialect,
            [new ProjectSchemaInfo("ed-fi", "Ed-Fi", "1.0.0", false, edfiSchema)],
            [],
            [identityTable],
            [],
            [],
            []
        );
    }
}

internal static class AbstractIdentityTriggerFixture
{
    // Deliberately unrelated to the discriminator and to the member's resource key entry, so an emitter that
    // derives the key from either cannot produce it.
    internal const short ResourceKeyIdValue = 4242;

    internal static DerivedRelationalModelSet Build(SqlDialect dialect)
    {
        var schema = new DbSchemaName("edfi");
        var documentIdColumn = new DbColumnName("DocumentId");
        var schoolIdColumn = new DbColumnName("SchoolId");
        var organizationIdColumn = new DbColumnName("EducationOrganizationId");
        // A second identity part, so the identity change guards must compose more than one column.
        var schoolYearColumn = new DbColumnName("SchoolYear");
        var resourceKeyIdColumn = new DbColumnName("ResourceKeyId");
        var discriminatorColumn = new DbColumnName("Discriminator");

        var abstractResourceKey = new ResourceKeyEntry(
            1,
            new QualifiedResourceName("Ed-Fi", "EducationOrganization"),
            "1.0.0",
            true
        );
        var schoolResourceKey = new ResourceKeyEntry(
            2,
            new QualifiedResourceName("Ed-Fi", "School"),
            "1.0.0",
            false
        );

        var identityTableName = new DbTableName(schema, "EducationOrganizationIdentity");
        var identityTable = new DbTableModel(
            identityTableName,
            new JsonPathExpression("$", []),
            new TableKey(
                "PK_EducationOrganizationIdentity",
                [new DbKeyColumn(documentIdColumn, ColumnKind.ParentKeyPart)]
            ),
            [
                new DbColumnModel(
                    documentIdColumn,
                    ColumnKind.ParentKeyPart,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    organizationIdColumn,
                    ColumnKind.Scalar,
                    new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: false,
                    SourceJsonPath: new JsonPathExpression("$.educationOrganizationId", []),
                    TargetResource: null
                ),
                new DbColumnModel(
                    schoolYearColumn,
                    ColumnKind.Scalar,
                    new RelationalScalarType(ScalarKind.Int16),
                    IsNullable: false,
                    SourceJsonPath: new JsonPathExpression("$.schoolYear", []),
                    TargetResource: null
                ),
                new DbColumnModel(
                    resourceKeyIdColumn,
                    ColumnKind.Scalar,
                    new RelationalScalarType(ScalarKind.Int16),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    discriminatorColumn,
                    ColumnKind.Scalar,
                    new RelationalScalarType(ScalarKind.String, MaxLength: 256),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
            ],
            [
                new TableConstraint.ForeignKey(
                    "FK_EducationOrganizationIdentity_DocumentResourceKey",
                    [documentIdColumn, resourceKeyIdColumn],
                    new DbTableName(new DbSchemaName("dms"), "Document"),
                    [documentIdColumn, resourceKeyIdColumn],
                    ReferentialAction.Cascade,
                    ReferentialAction.NoAction
                ),
            ]
        );

        var schoolTableName = new DbTableName(schema, "School");
        var schoolTable = new DbTableModel(
            schoolTableName,
            new JsonPathExpression("$", []),
            new TableKey("PK_School", [new DbKeyColumn(documentIdColumn, ColumnKind.ParentKeyPart)]),
            [
                new DbColumnModel(
                    documentIdColumn,
                    ColumnKind.ParentKeyPart,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    schoolIdColumn,
                    ColumnKind.Scalar,
                    new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: false,
                    SourceJsonPath: new JsonPathExpression("$.schoolId", []),
                    TargetResource: null
                ),
                new DbColumnModel(
                    schoolYearColumn,
                    ColumnKind.Scalar,
                    new RelationalScalarType(ScalarKind.Int16),
                    IsNullable: false,
                    SourceJsonPath: new JsonPathExpression("$.schoolYear", []),
                    TargetResource: null
                ),
            ],
            []
        );

        var schoolModel = new RelationalResourceModel(
            schoolResourceKey.Resource,
            schema,
            ResourceStorageKind.RelationalTables,
            schoolTable,
            [schoolTable],
            [],
            []
        );

        IReadOnlyList<DbTriggerInfo> triggers =
        [
            new(
                new DbTriggerName("TR_School_AbstractIdentity"),
                schoolTableName,
                [documentIdColumn],
                [schoolIdColumn, schoolYearColumn],
                new TriggerKindParameters.AbstractIdentityMaintenance(
                    identityTableName,
                    [
                        new TriggerColumnMapping(schoolIdColumn, organizationIdColumn),
                        new TriggerColumnMapping(schoolYearColumn, schoolYearColumn),
                    ],
                    ResourceKeyIdValue,
                    "Ed-Fi:School"
                )
            ),
        ];

        return new DerivedRelationalModelSet(
            new EffectiveSchemaInfo(
                "1.0.0",
                "1.0.0",
                "hash",
                2,
                [0x01, 0x02],
                [
                    new SchemaComponentInfo(
                        "ed-fi",
                        "Ed-Fi",
                        "1.0.0",
                        false,
                        "edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1"
                    ),
                ],
                [abstractResourceKey, schoolResourceKey]
            ),
            dialect,
            [new ProjectSchemaInfo("ed-fi", "Ed-Fi", "1.0.0", false, schema)],
            [new ConcreteResourceModel(schoolResourceKey, ResourceStorageKind.RelationalTables, schoolModel)],
            [new AbstractIdentityTableInfo(abstractResourceKey, identityTable)],
            [],
            [],
            triggers
        );
    }
}

internal static class AllOrNoneCheckFixture
{
    internal static DerivedRelationalModelSet Build(SqlDialect dialect)
    {
        var edfiSchema = new DbSchemaName("edfi");
        var resource = new QualifiedResourceName("Ed-Fi", "Test");
        var resourceKey = new ResourceKeyEntry(1, resource, "1.0.0", false);

        var documentIdColumn = new DbColumnName("DocumentId");
        var testIdColumn = new DbColumnName("TestId");
        var referenceFkColumn = new DbColumnName("Reference_DocumentId");
        var identityPart1Column = new DbColumnName("Reference_IdentityPart1");
        var identityPart2Column = new DbColumnName("Reference_IdentityPart2");

        // Root table with a document reference that has an all-or-none check constraint
        var tableName = new DbTableName(edfiSchema, "Test");
        var table = new DbTableModel(
            tableName,
            new JsonPathExpression("$", []),
            new TableKey("PK_Test", [new DbKeyColumn(documentIdColumn, ColumnKind.ParentKeyPart)]),
            [
                new DbColumnModel(
                    documentIdColumn,
                    ColumnKind.ParentKeyPart,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    testIdColumn,
                    ColumnKind.Scalar,
                    new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: false,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                // Document reference FK column (nullable for optional reference)
                new DbColumnModel(
                    referenceFkColumn,
                    ColumnKind.DocumentFk,
                    new RelationalScalarType(ScalarKind.Int64),
                    IsNullable: true,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                // Propagated identity columns (nullable for optional reference)
                new DbColumnModel(
                    identityPart1Column,
                    ColumnKind.Scalar,
                    new RelationalScalarType(ScalarKind.Int32),
                    IsNullable: true,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
                new DbColumnModel(
                    identityPart2Column,
                    ColumnKind.Scalar,
                    new RelationalScalarType(ScalarKind.String, MaxLength: 50),
                    IsNullable: true,
                    SourceJsonPath: null,
                    TargetResource: null
                ),
            ],
            [
                // All-or-none check: FK and identity columns must all be null or all be not null
                new TableConstraint.AllOrNoneNullability(
                    "CHK_Reference_AllOrNone",
                    referenceFkColumn,
                    [identityPart1Column, identityPart2Column]
                ),
            ]
        );

        var relationalModel = new RelationalResourceModel(
            resource,
            edfiSchema,
            ResourceStorageKind.RelationalTables,
            table,
            [table],
            [],
            []
        );

        return new DerivedRelationalModelSet(
            new EffectiveSchemaInfo(
                "1.0.0",
                "1.0.0",
                "hash",
                1,
                [0x01],
                [
                    new SchemaComponentInfo(
                        "ed-fi",
                        "Ed-Fi",
                        "1.0.0",
                        false,
                        "edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1"
                    ),
                ],
                [resourceKey]
            ),
            dialect,
            [new ProjectSchemaInfo("ed-fi", "Ed-Fi", "1.0.0", false, edfiSchema)],
            [new ConcreteResourceModel(resourceKey, ResourceStorageKind.RelationalTables, relationalModel)],
            [],
            [],
            [],
            []
        );
    }
}

// ═══════════════════════════════════════════════════════════════════
// Child-collection identity propagation: MSSQL emits propagation
// trigger including the child referrer, PG emits composite FK with
// ON UPDATE CASCADE instead of any propagation trigger.
// ═══════════════════════════════════════════════════════════════════

// ═══════════════════════════════════════════════════════════════════
// Tracked-Change Rendering Tests (DMS-1179)
// ═══════════════════════════════════════════════════════════════════

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_TrackedChange_Attached_Resource_Pgsql
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Pgsql);
        _ddl = new RelationalModelDdlEmitter(dialect).Emit(
            TrackedChangeTriggerFixture.BuildAttachedResource(SqlDialect.Pgsql)
        );
    }

    [Test]
    public void It_should_insert_a_tombstone_in_the_delete_branch()
    {
        _ddl.Should().Contain("IF TG_OP = 'DELETE' THEN");
        _ddl.Should().Contain("INSERT INTO \"tracked_changes_edfi\".");
        _ddl.IndexOf("INSERT INTO \"tracked_changes_edfi\".", StringComparison.Ordinal)
            .Should()
            .BeLessThan(_ddl.IndexOf("RETURN OLD;", StringComparison.Ordinal));
    }

    [Test]
    public void It_should_stamp_content_before_inserting_a_key_change_inside_the_identity_diff_guard()
    {
        var functionBody = GetAttachedResourceFunctionBody();
        const string identityGuard =
            "IF TG_OP = 'UPDATE' AND (OLD.\"BeginDate\" IS DISTINCT FROM NEW.\"BeginDate\" OR OLD.\"SchoolId_Unified\" IS DISTINCT FROM NEW.\"SchoolId_Unified\") THEN";

        var contentStampCapture = functionBody.IndexOf(
            "RETURNING \"ContentVersion\" INTO STRICT _stampedContentVersion",
            StringComparison.Ordinal
        );
        var identityGuardStart = functionBody.IndexOf(identityGuard, StringComparison.Ordinal);
        var newIdentityProjection = functionBody.IndexOf("\"NewBeginDate\"", StringComparison.Ordinal);
        newIdentityProjection.Should().BeGreaterThanOrEqualTo(0);
        var keyChangeInsert = functionBody.LastIndexOf(
            "INSERT INTO \"tracked_changes_edfi\".\"Grade\" (",
            newIdentityProjection,
            StringComparison.Ordinal
        );
        var identityGuardEnd = functionBody.IndexOf("END IF;", identityGuardStart, StringComparison.Ordinal);

        contentStampCapture.Should().BeGreaterThanOrEqualTo(0);
        identityGuardStart.Should().BeGreaterThan(contentStampCapture);
        keyChangeInsert.Should().BeGreaterThan(identityGuardStart);
        identityGuardEnd.Should().BeGreaterThan(keyChangeInsert);
        functionBody.Should().NotContain("IdentityVersion");
        functionBody.Should().NotContain("IdentityLastModifiedAt");
    }

    [Test]
    public void It_should_not_gate_key_change_eligibility_on_update_of_column_lists()
    {
        // AC: PostgreSQL must not use UPDATE OF target-list checks for key-change
        // row eligibility — the null-safe identity-workset diff is the only gate.
        // Mirrors the MSSQL fixture's NotContain("UPDATE(") assertion.
        _ddl.Should().NotContain("UPDATE OF");
    }

    [Test]
    public void It_should_not_skip_an_identity_change_of_the_marker_document()
    {
        // A key-change row is keyed by its version alone, so an identity change never returns on the
        // marker: the skip requires that no identity projection column differs.
        var functionBody = string.Join(
            ' ',
            GetAttachedResourceFunctionBody().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
        );

        functionBody
            .Should()
            .Contain(
                "IF _markerDocumentId = NEW.\"DocumentId\" AND OLD.\"DocumentId\" = NEW.\"DocumentId\" "
                    + "AND NOT (OLD.\"BeginDate\" IS DISTINCT FROM NEW.\"BeginDate\" OR OLD.\"SchoolId_Unified\" IS DISTINCT FROM NEW.\"SchoolId_Unified\") "
                    + "AND EXISTS (SELECT 1 FROM \"dms\".\"Document\" md WHERE md.\"DocumentId\" = _markerDocumentId AND md.\"ContentVersion\" = _markerContentVersion) THEN "
                    + "RETURN NEW; END IF;"
            );
    }

    private string GetAttachedResourceFunctionBody()
    {
        var functionStart = _ddl.IndexOf(
            "CREATE OR REPLACE FUNCTION \"edfi\".\"TF_TR_Grade_DocumentStamping\"()",
            StringComparison.Ordinal
        );
        functionStart.Should().BeGreaterThanOrEqualTo(0);

        var functionEnd = _ddl.IndexOf("$func$ LANGUAGE plpgsql;", functionStart, StringComparison.Ordinal);
        functionEnd.Should().BeGreaterThan(functionStart);

        return _ddl.Substring(functionStart, functionEnd - functionStart + "$func$ LANGUAGE plpgsql;".Length);
    }

    [Test]
    public void It_should_place_tombstone_insert_after_delete_branch_content_stamp_update()
    {
        // Locate the delete-branch marker, the content-stamp UPDATE that follows it,
        // and the tombstone INSERT — the INSERT must come after the UPDATE.
        var deleteBranchIdx = _ddl.IndexOf("IF TG_OP = 'DELETE' THEN", StringComparison.Ordinal);
        deleteBranchIdx.Should().BeGreaterThanOrEqualTo(0, "delete branch must be present");

        // The UPDATE on dms."Document" inside the delete branch
        var stampUpdateIdx = _ddl.IndexOf(
            "UPDATE \"dms\".\"Document\"",
            deleteBranchIdx,
            StringComparison.Ordinal
        );
        stampUpdateIdx.Should().BeGreaterThanOrEqualTo(0, "content-stamp UPDATE must follow delete branch");

        var tombstoneIdx = _ddl.IndexOf(
            "INSERT INTO \"tracked_changes_edfi\".",
            stampUpdateIdx,
            StringComparison.Ordinal
        );
        tombstoneIdx
            .Should()
            .BeGreaterThan(stampUpdateIdx, "tombstone INSERT must appear after the content-stamp UPDATE");
    }
}

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_TrackedChange_Attached_Resource_Mssql
{
    private string _ddl = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Mssql);
        _ddl = new RelationalModelDdlEmitter(dialect).Emit(
            TrackedChangeTriggerFixture.BuildAttachedResource(SqlDialect.Mssql)
        );
    }

    [Test]
    public void It_should_insert_a_tombstone_in_a_delete_only_branch()
    {
        _ddl.Should().Contain("IF EXISTS (SELECT 1 FROM deleted) AND NOT EXISTS (SELECT 1 FROM inserted)");
        _ddl.Should().Contain("INSERT INTO [tracked_changes_edfi].");
    }

    [Test]
    public void It_should_stamp_content_then_build_a_guarded_workset_before_inserting_a_key_change()
    {
        var triggerBody = GetAttachedResourceTriggerBody();
        const string identityGuard = "IF EXISTS (SELECT 1 FROM deleted) AND EXISTS (SELECT 1 FROM inserted)";

        var contentStampCapture = triggerBody.IndexOf(
            "OUTPUT inserted.[DocumentId], inserted.[ContentVersion] INTO @stamped",
            StringComparison.Ordinal
        );
        var identityGuardStart = triggerBody.IndexOf(identityGuard, StringComparison.Ordinal);
        var worksetStart = triggerBody.IndexOf("DECLARE @changedDocs TABLE", StringComparison.Ordinal);
        var newIdentityProjection = triggerBody.IndexOf("[NewBeginDate]", StringComparison.Ordinal);
        newIdentityProjection.Should().BeGreaterThanOrEqualTo(0);
        var keyChangeInsert = triggerBody.LastIndexOf(
            "INSERT INTO [tracked_changes_edfi].[Grade] (",
            newIdentityProjection,
            StringComparison.Ordinal
        );
        var identityGuardEnd = triggerBody.IndexOf("\n    END", identityGuardStart, StringComparison.Ordinal);

        contentStampCapture.Should().BeGreaterThanOrEqualTo(0);
        identityGuardStart.Should().BeGreaterThan(contentStampCapture);
        worksetStart.Should().BeGreaterThan(identityGuardStart);
        keyChangeInsert.Should().BeGreaterThan(worksetStart);
        identityGuardEnd.Should().BeGreaterThan(keyChangeInsert);

        var guardedBlock = triggerBody.Substring(identityGuardStart, identityGuardEnd - identityGuardStart);
        guardedBlock
            .Should()
            .Contain("DECLARE @changedDocs TABLE ([DocumentId] bigint NOT NULL PRIMARY KEY)");
        guardedBlock.Should().Contain("FROM inserted i INNER JOIN deleted d");
        guardedBlock
            .Should()
            .Contain(
                "(i.[BeginDate] <> d.[BeginDate] OR (i.[BeginDate] IS NULL AND d.[BeginDate] IS NOT NULL) OR (i.[BeginDate] IS NOT NULL AND d.[BeginDate] IS NULL))"
            );
        guardedBlock
            .Should()
            .Contain(
                "(i.[SchoolId_Unified] <> d.[SchoolId_Unified] OR (i.[SchoolId_Unified] IS NULL AND d.[SchoolId_Unified] IS NOT NULL) OR (i.[SchoolId_Unified] IS NOT NULL AND d.[SchoolId_Unified] IS NULL))"
            );
        guardedBlock.Should().Contain("FROM @changedDocs cd");
        guardedBlock.Should().Contain("doc.[ContentVersion]");
        triggerBody.Should().NotContain("@identityChangedDocs");
        triggerBody
            .Should()
            .NotContain("OUTPUT inserted.[DocumentId], inserted.[ContentVersion] INTO @identityChangedDocs");
        triggerBody.Should().NotContain("IdentityVersion");
    }

    [Test]
    public void It_should_not_skip_an_identity_change_of_the_marker_document()
    {
        // A key-change row is keyed by its version alone, so an identity change never returns on the
        // marker: the skip requires that no identity projection column differs.
        var triggerBody = string.Join(
            ' ',
            GetAttachedResourceTriggerBody().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
        );

        triggerBody
            .Should()
            .Contain(
                "AND NOT EXISTS (SELECT 1 FROM deleted WHERE [DocumentId] <> @markerDocumentId OR [DocumentId] IS NULL) "
                    + "AND NOT EXISTS (SELECT 1 FROM inserted i INNER JOIN deleted del ON del.[DocumentId] = i.[DocumentId] WHERE "
                    + "(i.[BeginDate] <> del.[BeginDate] OR (i.[BeginDate] IS NULL AND del.[BeginDate] IS NOT NULL) OR (i.[BeginDate] IS NOT NULL AND del.[BeginDate] IS NULL)) "
                    + "OR (i.[SchoolId_Unified] <> del.[SchoolId_Unified] OR (i.[SchoolId_Unified] IS NULL AND del.[SchoolId_Unified] IS NOT NULL) OR (i.[SchoolId_Unified] IS NOT NULL AND del.[SchoolId_Unified] IS NULL))) "
                    + "AND EXISTS (SELECT 1 FROM [dms].[Document] WHERE [DocumentId] = @markerDocumentId AND [ContentVersion] = @markerContentVersion) "
                    + "RETURN;"
            );
    }

    private string GetAttachedResourceTriggerBody()
    {
        var triggerStart = _ddl.IndexOf(
            "CREATE OR ALTER TRIGGER [edfi].[TR_Grade_DocumentStamping]",
            StringComparison.Ordinal
        );
        triggerStart.Should().BeGreaterThanOrEqualTo(0);

        var triggerEnd = _ddl.IndexOf("\nGO", triggerStart, StringComparison.Ordinal);
        triggerEnd.Should().BeGreaterThan(triggerStart);

        return _ddl.Substring(triggerStart, triggerEnd - triggerStart);
    }

    [Test]
    public void It_should_place_tombstone_branch_after_mirror_update_block()
    {
        // The mirror-update guard block must appear before the tombstone DELETE-only branch.
        var mirrorUpdateIdx = _ddl.IndexOf("IF EXISTS (SELECT 1 FROM @stamped)", StringComparison.Ordinal);
        mirrorUpdateIdx.Should().BeGreaterThanOrEqualTo(0, "mirror-update guard must be present");

        var tombstoneBranchIdx = _ddl.IndexOf(
            "IF EXISTS (SELECT 1 FROM deleted) AND NOT EXISTS (SELECT 1 FROM inserted)",
            StringComparison.Ordinal
        );
        tombstoneBranchIdx
            .Should()
            .BeGreaterThan(mirrorUpdateIdx, "tombstone branch must appear after the mirror-update block");
    }
}

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_TrackedChange_ConcreteAbstract
{
    [TestCase(SqlDialect.Pgsql)]
    [TestCase(SqlDialect.Mssql)]
    public void It_should_emit_tombstone_but_no_key_change(SqlDialect sqlDialect)
    {
        var dialect = SqlDialectFactory.Create(sqlDialect);
        var ddl = new RelationalModelDdlEmitter(dialect).Emit(
            TrackedChangeTriggerFixture.BuildAttachedConcreteAbstract(sqlDialect)
        );

        ddl.Should().Contain("tracked_changes_edfi");
        ddl.Should().NotContain("@identityChangedDocs");
        ddl.Should().NotContain("IdentityVersion");

        // The tombstone itself never emits New* columns, so their absence from the trigger
        // section proves no key-change INSERT was rendered. (The tracked-change CREATE TABLE
        // earlier in the script legitimately names New* columns.)
        var triggerSectionStart =
            sqlDialect == SqlDialect.Pgsql
                ? ddl.IndexOf("CREATE OR REPLACE FUNCTION", StringComparison.Ordinal)
                : ddl.IndexOf("CREATE OR ALTER TRIGGER", StringComparison.Ordinal);
        triggerSectionStart.Should().BeGreaterThanOrEqualTo(0);
        var triggerSection = ddl[triggerSectionStart..];
        triggerSection.Should().NotContain("\"NewBeginDate\"").And.NotContain("[NewBeginDate]");
        triggerSection
            .Should()
            .Contain(
                sqlDialect == SqlDialect.Pgsql
                    ? "INSERT INTO \"tracked_changes_edfi\"."
                    : "INSERT INTO [tracked_changes_edfi]."
            );

        ddl.Should().NotContain("@identityChangedDocs");
        ddl.Should().NotContain("IdentityVersion");
    }
}

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_TrackedChange_Resource_Without_Identity_Columns
{
    [TestCase(SqlDialect.Pgsql)]
    [TestCase(SqlDialect.Mssql)]
    public void It_should_throw_on_emission(SqlDialect sqlDialect)
    {
        var dialect = SqlDialectFactory.Create(sqlDialect);

        var act = () =>
            new RelationalModelDdlEmitter(dialect).Emit(
                TrackedChangeTriggerFixture.BuildAttachedResourceWithEmptyIdentity(sqlDialect)
            );

        act.Should().Throw<InvalidOperationException>().WithMessage("*IdentityProjectionColumns*");
    }
}

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_Attachment_To_Unknown_Tracked_Table
{
    [Test]
    public void It_should_throw_on_emission()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Pgsql);
        var modelSet = TrackedChangeTriggerFixture.BuildAttachedResource(SqlDialect.Pgsql) with
        {
            TrackedChangeTablesInNameOrder = [],
        };

        var act = () => new RelationalModelDdlEmitter(dialect).Emit(modelSet);

        act.Should().Throw<InvalidOperationException>().WithMessage("*tracked-change table*");
    }
}

[TestFixture]
public class Given_RelationalModelDdlEmitter_With_NonRoot_Attachment
{
    [TestCase(SqlDialect.Pgsql)]
    [TestCase(SqlDialect.Mssql)]
    public void It_should_throw_because_attachment_requires_root_trigger(SqlDialect sqlDialect)
    {
        var dialect = SqlDialectFactory.Create(sqlDialect);

        var act = () =>
            new RelationalModelDdlEmitter(dialect).Emit(
                TrackedChangeTriggerFixture.BuildNonRootAttachedResource(sqlDialect)
            );

        act.Should().Throw<InvalidOperationException>().WithMessage("*root*");
    }
}

/// <summary>
/// Builds <see cref="DerivedRelationalModelSet"/> instances whose single DocumentStamping trigger is
/// attached to a tracked-change table (<see cref="TriggerKindParameters.DocumentStamping.ChangeTracking"/>),
/// reusing the Grade-shaped source table and tracked-change inventory from
/// <see cref="TrackedChangeEmitterFixture"/>. Table models for the person-join targets
/// (edfi.StudentSectionAssociation, edfi.Student) are not required because the emitted SQL references
/// them by name only.
/// </summary>
internal static class TrackedChangeTriggerFixture
{
    internal static DerivedRelationalModelSet BuildAttachedResource(SqlDialect dialect)
    {
        return Build(
            dialect,
            TrackedChangeTableKind.Resource,
            [new DbColumnName("BeginDate"), new DbColumnName("SchoolId_Unified")]
        );
    }

    internal static DerivedRelationalModelSet BuildAttachedConcreteAbstract(SqlDialect dialect)
    {
        return Build(
            dialect,
            TrackedChangeTableKind.ConcreteAbstract,
            [new DbColumnName("BeginDate"), new DbColumnName("SchoolId_Unified")]
        );
    }

    internal static DerivedRelationalModelSet BuildAttachedResourceWithEmptyIdentity(SqlDialect dialect)
    {
        return Build(dialect, TrackedChangeTableKind.Resource, []);
    }

    /// <summary>
    /// Builds a model set whose stamping trigger has a <see cref="TrackedChangeAttachment"/> but
    /// whose <see cref="DbTriggerInfo.StampTargetTable"/> points to a parent table rather than
    /// the trigger's own table, making it non-root per
    /// <see cref="RelationalModelDdlEmitter"/>.<c>IsRootDocumentStampingTrigger</c>.
    /// Used to verify that <c>TryBuildTrackedChangePlan</c> rejects non-root attached triggers.
    /// </summary>
    internal static DerivedRelationalModelSet BuildNonRootAttachedResource(SqlDialect dialect)
    {
        return Build(
            dialect,
            TrackedChangeTableKind.Resource,
            [new DbColumnName("BeginDate"), new DbColumnName("SchoolId_Unified")],
            mirrorStampTargetTable: new DbTableName(TrackedChangeEmitterFixture.EdfiSchema, "CourseOffering")
        );
    }

    private static DerivedRelationalModelSet Build(
        SqlDialect dialect,
        TrackedChangeTableKind kind,
        IReadOnlyList<DbColumnName> identityProjectionColumns,
        DbTableName? mirrorStampTargetTable = null
    )
    {
        var schema = TrackedChangeEmitterFixture.EdfiSchema;
        var sourceTable = TrackedChangeEmitterFixture.BuildSourceTableModel();
        var trackedTable = TrackedChangeEmitterFixture.BuildTrackedTable() with { Kind = kind };
        var resource = new QualifiedResourceName("Ed-Fi", "Grade");
        var resourceKey = new ResourceKeyEntry(1, resource, "1.0.0", false);

        var relationalModel = new RelationalResourceModel(
            resource,
            schema,
            ResourceStorageKind.RelationalTables,
            sourceTable,
            [sourceTable],
            [],
            []
        );

        var trigger = new DbTriggerInfo(
            new DbTriggerName("TR_Grade_DocumentStamping"),
            sourceTable.Table,
            [new DbColumnName("DocumentId")],
            identityProjectionColumns,
            new TriggerKindParameters.DocumentStamping(new TrackedChangeAttachment(trackedTable.Table)),
            StampTargetTable: mirrorStampTargetTable ?? sourceTable.Table
        );

        return new DerivedRelationalModelSet(
            new EffectiveSchemaInfo(
                "1.0.0",
                "1.0.0",
                "hash",
                1,
                [0x01],
                [
                    new SchemaComponentInfo(
                        "ed-fi",
                        "Ed-Fi",
                        "1.0.0",
                        false,
                        "edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1edf1"
                    ),
                ],
                [resourceKey]
            ),
            dialect,
            [new ProjectSchemaInfo("ed-fi", "Ed-Fi", "1.0.0", false, schema)],
            [new ConcreteResourceModel(resourceKey, ResourceStorageKind.RelationalTables, relationalModel)],
            [],
            [],
            [],
            [trigger],
            TrackedChangeTablesInNameOrder: [trackedTable]
        );
    }
}
