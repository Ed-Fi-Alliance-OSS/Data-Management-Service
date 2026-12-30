// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Ddl.Tests.Unit;

// ═══════════════════════════════════════════════════════════════════
// TrackedChangeTriggerBodyEmitter — plan resolution tests
// ═══════════════════════════════════════════════════════════════════

[TestFixture]
public class Given_TrackedChangeTriggerBodyEmitter_Building_A_Plan
{
    private TrackedChangeInsertPlan _plan = null!;

    [SetUp]
    public void SetUp()
    {
        var tableInfo = TrackedChangeEmitterFixture.BuildTrackedTable();
        var sourceModel = TrackedChangeEmitterFixture.BuildSourceTableModel();
        _plan = TrackedChangeTriggerBodyEmitter.BuildPlan(tableInfo, sourceModel);
    }

    [Test]
    public void It_should_resolve_a_plain_scalar_by_source_json_path()
    {
        // value[0] is the BeginDate scalar — resolved by SourceJsonPath matching,
        // because CanonicalStorageColumn is null on that column entry.
        var value = _plan.Values[0];
        value.Kind.Should().Be(TrackedChangeValueSourceKind.DirectColumn);
        value.SourceColumn.Should().Be(new DbColumnName("BeginDate"));
        value.JoinIndex.Should().Be(-1);
    }

    [Test]
    public void It_should_prefer_the_canonical_storage_column_for_unified_scalars()
    {
        // value[1] is SchoolId — has CanonicalStorageColumn = SchoolId_Unified,
        // so the emitter must use that rather than resolving by JsonPath.
        var value = _plan.Values[1];
        value.Kind.Should().Be(TrackedChangeValueSourceKind.DirectColumn);
        value.SourceColumn.Should().Be(new DbColumnName("SchoolId_Unified"));
        value.JoinIndex.Should().Be(-1);
    }

    [Test]
    public void It_should_resolve_descriptor_part_columns_to_the_table_level_join()
    {
        // values[2] and [3] are the GradeTypeDescriptor Namespace and CodeValue columns.
        var ns = _plan.Values[2];
        ns.Kind.Should().Be(TrackedChangeValueSourceKind.DescriptorJoin);
        ns.JoinIndex.Should().Be(0);
        ns.SourceColumn.Should().BeNull();

        var cv = _plan.Values[3];
        cv.Kind.Should().Be(TrackedChangeValueSourceKind.DescriptorJoin);
        cv.JoinIndex.Should().Be(0);
        cv.SourceColumn.Should().BeNull();
    }

    [Test]
    public void It_should_resolve_person_columns_to_the_table_level_person_join()
    {
        // value[4] is the Student DocumentId column.
        var value = _plan.Values[4];
        value.Kind.Should().Be(TrackedChangeValueSourceKind.PersonJoin);
        value.JoinIndex.Should().Be(0);
        value.SourceColumn.Should().BeNull();
    }

    [Test]
    public void It_should_carry_the_id_change_version_and_document_id_system_columns()
    {
        _plan.IdColumn.Should().Be(new DbColumnName("Id"));
        _plan.ChangeVersionColumn.Should().Be(new DbColumnName("ChangeVersion"));
        _plan.DocumentIdColumn.Should().Be(new DbColumnName("DocumentId"));
    }
}

[TestFixture]
public class Given_TrackedChangeTriggerBodyEmitter_With_Invalid_Inventory
{
    [Test]
    public void It_should_throw_when_scalar_source_json_path_resolves_to_no_column()
    {
        // Build a tracked table whose scalar path does not match any source column.
        var unresolvablePath = "$.nonExistent.value";
        var tableInfo = TrackedChangeEmitterFixture.BuildTrackedTable(overrideScalarPath: unresolvablePath);
        var sourceModel = TrackedChangeEmitterFixture.BuildSourceTableModel();

        var act = () => TrackedChangeTriggerBodyEmitter.BuildPlan(tableInfo, sourceModel);

        act.Should().Throw<InvalidOperationException>().WithMessage($"*{unresolvablePath}*");
    }

    [Test]
    public void It_should_throw_when_descriptor_join_name_is_missing()
    {
        // Build a tracked table whose descriptor columns point to "NoSuchJoin" — a name that is
        // not present in DescriptorJoins — proving lookup is by name, not list non-emptiness.
        var tableInfo = TrackedChangeEmitterFixture.BuildTrackedTable(
            overrideDescriptorJoinName: "NoSuchJoin"
        );
        var sourceModel = TrackedChangeEmitterFixture.BuildSourceTableModel();

        var act = () => TrackedChangeTriggerBodyEmitter.BuildPlan(tableInfo, sourceModel);

        act.Should().Throw<InvalidOperationException>().WithMessage("*NoSuchJoin*");
    }

    [Test]
    public void It_should_throw_when_scalar_source_json_path_matches_multiple_columns()
    {
        // Build a source model with two columns sharing the same SourceJsonPath — exercises the
        // multiple-matches branch in ResolveScalar.
        var ambiguousPath = "$.gradingPeriodReference.beginDate";
        var tableInfo = TrackedChangeEmitterFixture.BuildTrackedTable();
        var sourceModel = TrackedChangeEmitterFixture.BuildSourceTableModel(addDuplicateBeginDate: true);

        var act = () => TrackedChangeTriggerBodyEmitter.BuildPlan(tableInfo, sourceModel);

        act.Should().Throw<InvalidOperationException>().WithMessage($"*{ambiguousPath}*");
    }

    [Test]
    public void It_should_throw_when_person_join_name_is_missing()
    {
        // Build a tracked table with a person column whose join name is not in PersonJoins.
        var tableInfo = TrackedChangeEmitterFixture.BuildTrackedTable();
        var tableInfoWithoutPersonJoin = tableInfo with { PersonJoins = [] };
        var sourceModel = TrackedChangeEmitterFixture.BuildSourceTableModel();

        var act = () => TrackedChangeTriggerBodyEmitter.BuildPlan(tableInfoWithoutPersonJoin, sourceModel);

        act.Should().Throw<InvalidOperationException>().WithMessage("*Student*");
    }

    [Test]
    public void It_should_throw_when_the_person_seek_binding_column_is_absent_from_the_source_table()
    {
        var tableInfo = TrackedChangeEmitterFixture.BuildTrackedTable(
            overrideSourceBindingColumn: new DbColumnName("NoSuchBindingColumn")
        );
        var sourceModel = TrackedChangeEmitterFixture.BuildSourceTableModel();

        var act = () => TrackedChangeTriggerBodyEmitter.BuildPlan(tableInfo, sourceModel);

        act.Should().Throw<InvalidOperationException>().WithMessage("*NoSuchBindingColumn*");
    }

    [Test]
    public void It_should_throw_when_the_person_seek_metadata_is_unset()
    {
        var tableInfo = TrackedChangeEmitterFixture.BuildTrackedTable();
        var unsetSeek = tableInfo with
        {
            PersonJoins = [tableInfo.PersonJoins[0] with { PersonIdentityColumn = default }],
        };
        var sourceModel = TrackedChangeEmitterFixture.BuildSourceTableModel();

        var act = () => TrackedChangeTriggerBodyEmitter.BuildPlan(unsetSeek, sourceModel);

        act.Should().Throw<InvalidOperationException>().WithMessage("*Student*");
    }

    [Test]
    public void It_should_throw_when_the_document_id_system_column_is_missing()
    {
        var tableInfo = TrackedChangeEmitterFixture.BuildTrackedTable();
        var tableInfoWithoutDocumentId = tableInfo with
        {
            SystemColumns = tableInfo
                .SystemColumns.Where(column => column.Role != TrackedChangeSystemColumnRole.DocumentId)
                .ToList(),
        };
        var sourceModel = TrackedChangeEmitterFixture.BuildSourceTableModel();

        var act = () => TrackedChangeTriggerBodyEmitter.BuildPlan(tableInfoWithoutDocumentId, sourceModel);

        act.Should().Throw<InvalidOperationException>().WithMessage("*DocumentId*");
    }

    [Test]
    public void It_should_throw_when_person_join_step_has_null_target()
    {
        // Build a person join whose steps have null TargetTable / TargetColumnName.
        var tableInfo = TrackedChangeEmitterFixture.BuildTrackedTable(useInvalidPersonJoinPath: true);
        var sourceModel = TrackedChangeEmitterFixture.BuildSourceTableModel();

        var act = () => TrackedChangeTriggerBodyEmitter.BuildPlan(tableInfo, sourceModel);

        act.Should().Throw<InvalidOperationException>().WithMessage("*target*");
    }
}

// ═══════════════════════════════════════════════════════════════════
// TrackedChangeTriggerBodyEmitter — PostgreSQL rendering tests
// ═══════════════════════════════════════════════════════════════════

[TestFixture]
public class Given_TrackedChangeTriggerBodyEmitter_Rendering_Pgsql
{
    private string _tombstone = default!;
    private string _keyChange = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Pgsql);
        var plan = TrackedChangeTriggerBodyEmitter.BuildPlan(
            TrackedChangeEmitterFixture.BuildTrackedTable(),
            TrackedChangeEmitterFixture.BuildSourceTableModel()
        );

        var tombstoneWriter = new SqlWriter(dialect);
        TrackedChangeTriggerBodyEmitter.EmitPgsqlTombstoneInsert(
            tombstoneWriter,
            dialect,
            plan,
            new DbColumnName("DocumentId")
        );
        _tombstone = tombstoneWriter.ToString();

        var keyChangeWriter = new SqlWriter(dialect);
        TrackedChangeTriggerBodyEmitter.EmitPgsqlKeyChangeInsert(
            keyChangeWriter,
            dialect,
            plan,
            new DbColumnName("DocumentId")
        );
        _keyChange = keyChangeWriter.ToString();
    }

    [Test]
    public void It_should_render_the_tombstone_with_old_columns_only()
    {
        _tombstone.Should().Contain("INSERT INTO \"tracked_changes_edfi\".\"Grade\"");
        _tombstone.Should().Contain("\"OldBeginDate\"");
        _tombstone.Should().NotContain("\"NewBeginDate\"");
        _tombstone.Should().Contain("\"Id\"");
        _tombstone.Should().Contain("\"ChangeVersion\"");
    }

    [Test]
    public void It_should_read_tombstone_values_from_the_OLD_image_and_document_row()
    {
        _tombstone.Should().Contain("OLD.\"BeginDate\"");
        _tombstone.Should().Contain("OLD.\"SchoolId_Unified\"");
        _tombstone.Should().Contain("doc.\"DocumentUuid\"");
        _tombstone.Should().Contain("doc.\"ContentVersion\"");
        _tombstone.Should().Contain("WHERE doc.\"DocumentId\" = OLD.\"DocumentId\"");
    }

    [Test]
    public void It_should_bind_the_document_id_system_column_to_the_old_row_in_the_tombstone()
    {
        // Column list: Id, ChangeVersion, DocumentId (system-column order); DocumentId last, no comma.
        _tombstone.Should().Contain("\"Id\",\n    \"ChangeVersion\",\n    \"DocumentId\"\n)");
        // SELECT list: the DocumentId comes from the same key column the statement joins dms.Document on.
        _tombstone.Should().Contain("doc.\"ContentVersion\",\n    OLD.\"DocumentId\"\nFROM");
    }

    [Test]
    public void It_should_bind_the_document_id_system_column_to_the_new_row_in_the_key_change()
    {
        _keyChange.Should().Contain("\"Id\",\n    \"ChangeVersion\",\n    \"DocumentId\"\n)");
        _keyChange.Should().Contain("_stampedContentVersion,\n    NEW.\"DocumentId\"\nFROM");
    }

    [Test]
    public void It_should_join_descriptors_and_seek_the_person_for_the_old_image()
    {
        _tombstone
            .Should()
            .Contain(
                "INNER JOIN \"dms\".\"Descriptor\" oldDj0 ON oldDj0.\"DescriptorId\" = OLD.\"GradeTypeDescriptor_DescriptorId\""
            );
        // One natural-key seek on the person root; no hop through the live association (DMS-1193 Task 44).
        _tombstone
            .Should()
            .Contain(
                "INNER JOIN \"edfi\".\"Student\" oldPj0 ON oldPj0.\"StudentUniqueId\" = OLD.\"StudentSectionAssociation_StudentUniqueId\""
            );
        _tombstone.Should().NotContain("\"StudentSectionAssociation\" oldPj0s0");
        _tombstone.Should().NotContain("oldPj0s1");
        _tombstone.Should().Contain("oldDj0.\"Namespace\"");
        _tombstone.Should().Contain("oldDj0.\"CodeValue\"");
        _tombstone.Should().Contain("oldPj0.\"DocumentId\"");
    }

    [Test]
    public void It_should_render_the_key_change_with_old_and_new_images()
    {
        _keyChange.Should().Contain("\"OldBeginDate\"");
        _keyChange.Should().Contain("\"NewBeginDate\"");
        _keyChange.Should().Contain("OLD.\"BeginDate\"");
        _keyChange.Should().Contain("NEW.\"BeginDate\"");
        _keyChange.Should().Contain("newDj0.\"Namespace\"");
        _keyChange.Should().Contain("newPj0.\"DocumentId\"");
        _keyChange
            .Should()
            .Contain(
                "INNER JOIN \"edfi\".\"Student\" newPj0 ON newPj0.\"StudentUniqueId\" = NEW.\"StudentSectionAssociation_StudentUniqueId\""
            );
        _keyChange.Should().Contain("_stampedContentVersion");
        _keyChange.Should().Contain("WHERE doc.\"DocumentId\" = NEW.\"DocumentId\"");
        _keyChange
            .Should()
            .Contain(
                "INNER JOIN \"dms\".\"Descriptor\" newDj0 ON newDj0.\"DescriptorId\" = NEW.\"GradeTypeDescriptor_DescriptorId\""
            );
        _keyChange.Should().Contain("oldDj0.\"Namespace\"");
        _keyChange.Should().Contain("oldDj0.\"CodeValue\"");
        _keyChange.Should().Contain("oldPj0.\"DocumentId\"");
        _keyChange
            .Should()
            .Contain(
                "INNER JOIN \"dms\".\"Descriptor\" oldDj0 ON oldDj0.\"DescriptorId\" = OLD.\"GradeTypeDescriptor_DescriptorId\""
            );
        _keyChange
            .Should()
            .Contain(
                "INNER JOIN \"edfi\".\"Student\" oldPj0 ON oldPj0.\"StudentUniqueId\" = OLD.\"StudentSectionAssociation_StudentUniqueId\""
            );
        _keyChange.Should().NotContain("\"StudentSectionAssociation\" oldPj0s0");
        _keyChange.Should().NotContain("\"StudentSectionAssociation\" newPj0s0");
    }
}

// ═══════════════════════════════════════════════════════════════════
// TrackedChangeTriggerBodyEmitter — SQL Server rendering tests
// ═══════════════════════════════════════════════════════════════════

[TestFixture]
public class Given_TrackedChangeTriggerBodyEmitter_Rendering_Mssql
{
    private string _tombstone = default!;
    private string _keyChange = default!;

    [SetUp]
    public void Setup()
    {
        var dialect = SqlDialectFactory.Create(SqlDialect.Mssql);
        var plan = TrackedChangeTriggerBodyEmitter.BuildPlan(
            TrackedChangeEmitterFixture.BuildTrackedTable(),
            TrackedChangeEmitterFixture.BuildSourceTableModel()
        );

        var tombstoneWriter = new SqlWriter(dialect);
        TrackedChangeTriggerBodyEmitter.EmitMssqlTombstoneInsert(
            tombstoneWriter,
            dialect,
            plan,
            new DbColumnName("DocumentId")
        );
        _tombstone = tombstoneWriter.ToString();

        var keyChangeWriter = new SqlWriter(dialect);
        TrackedChangeTriggerBodyEmitter.EmitMssqlKeyChangeInsert(
            keyChangeWriter,
            dialect,
            plan,
            new DbColumnName("DocumentId"),
            "i.[BeginDate] <> del.[BeginDate]"
        );
        _keyChange = keyChangeWriter.ToString();
    }

    [Test]
    public void It_should_render_the_tombstone_from_the_deleted_set()
    {
        _tombstone.Should().Contain("INSERT INTO [tracked_changes_edfi].[Grade]");
        _tombstone.Should().Contain("[OldBeginDate]");
        _tombstone.Should().NotContain("[NewBeginDate]");
        _tombstone.Should().Contain("FROM deleted del");
        _tombstone.Should().Contain("INNER JOIN [dms].[Document] doc ON doc.[DocumentId] = del.[DocumentId]");
        _tombstone
            .Should()
            .Contain(
                "INNER JOIN [dms].[Descriptor] oldDj0 ON oldDj0.[DescriptorId] = del.[GradeTypeDescriptor_DescriptorId]"
            );
        _tombstone
            .Should()
            .Contain(
                "INNER JOIN [edfi].[Student] oldPj0 ON oldPj0.[StudentUniqueId] = del.[StudentSectionAssociation_StudentUniqueId]"
            );
        _tombstone.Should().NotContain("[StudentSectionAssociation] oldPj0s0");
        _tombstone.Should().Contain("oldDj0.[Namespace]");
        _tombstone.Should().Contain("doc.[DocumentUuid]");
        _tombstone.Should().Contain("doc.[ContentVersion]");
        _tombstone.Should().Contain("oldPj0.[DocumentId]");
        // The statement terminator must be attached to the last content line, never on its own line.
        _tombstone.Split('\n').Should().NotContain(l => l.Trim() == ";");
    }

    [Test]
    public void It_should_bind_the_document_id_system_column_to_the_deleted_row_in_the_tombstone()
    {
        _tombstone.Should().Contain("[Id],\n    [ChangeVersion],\n    [DocumentId]\n)");
        _tombstone.Should().Contain("doc.[ContentVersion],\n    del.[DocumentId]\nFROM deleted del");
    }

    [Test]
    public void It_should_bind_the_document_id_system_column_to_the_inserted_row_in_the_key_change()
    {
        _keyChange.Should().Contain("[Id],\n    [ChangeVersion],\n    [DocumentId]\n)");
        _keyChange.Should().Contain("doc.[ContentVersion],\n    i.[DocumentId]\nFROM inserted i");
    }

    [Test]
    public void It_should_render_the_key_change_from_the_rows_whose_identity_differs()
    {
        _keyChange.Should().Contain("[OldBeginDate]");
        _keyChange.Should().Contain("[NewBeginDate]");
        _keyChange
            .Should()
            .Contain(
                "FROM inserted i\nINNER JOIN deleted del ON del.[DocumentId] = i.[DocumentId] AND (i.[BeginDate] <> del.[BeginDate])\n"
            );
        _keyChange.Should().Contain("INNER JOIN [dms].[Document] doc ON doc.[DocumentId] = i.[DocumentId]");
        _keyChange.Should().Contain("del.[BeginDate]");
        _keyChange.Should().Contain("i.[BeginDate]");
        _keyChange.Should().Contain("doc.[ContentVersion]");
        _keyChange
            .Should()
            .Contain(
                "INNER JOIN [dms].[Descriptor] newDj0 ON newDj0.[DescriptorId] = i.[GradeTypeDescriptor_DescriptorId]"
            );
        _keyChange
            .Should()
            .Contain(
                "INNER JOIN [edfi].[Student] newPj0 ON newPj0.[StudentUniqueId] = i.[StudentSectionAssociation_StudentUniqueId]"
            );
        _keyChange.Should().NotContain("[StudentSectionAssociation] newPj0s0");
        _keyChange.Should().Contain("doc.[DocumentUuid]");
        _keyChange.Should().NotContain("idc.[ContentVersion]");
        _keyChange
            .Should()
            .Contain(
                "INNER JOIN [dms].[Descriptor] oldDj0 ON oldDj0.[DescriptorId] = del.[GradeTypeDescriptor_DescriptorId]"
            );
        _keyChange
            .Should()
            .Contain(
                "INNER JOIN [edfi].[Student] oldPj0 ON oldPj0.[StudentUniqueId] = del.[StudentSectionAssociation_StudentUniqueId]"
            );
        _keyChange.Should().NotContain("[StudentSectionAssociation] oldPj0s0");
        _keyChange.Should().Contain("oldDj0.[Namespace]");
        _keyChange.Should().Contain("oldDj0.[CodeValue]");
        _keyChange.Should().Contain("oldPj0.[DocumentId]");
    }
}

// ═══════════════════════════════════════════════════════════════════
// TrackedChangeTriggerBodyEmitter — nullable join rendering
// ═══════════════════════════════════════════════════════════════════

[TestFixture]
public class Given_TrackedChangeTriggerBodyEmitter_Rendering_Nullable_Joins
{
    [Test]
    public void It_should_render_nullable_descriptor_joins_as_left_joins()
    {
        var pgsqlDialect = SqlDialectFactory.Create(SqlDialect.Pgsql);
        var mssqlDialect = SqlDialectFactory.Create(SqlDialect.Mssql);
        var plan = TrackedChangeTriggerBodyEmitter.BuildPlan(
            TrackedChangeEmitterFixture.BuildTrackedTable(nullableDescriptorJoin: true),
            TrackedChangeEmitterFixture.BuildSourceTableModel()
        );

        var pgsql = RenderPgsqlKeyChange(pgsqlDialect, plan);
        var mssql = RenderMssqlKeyChange(mssqlDialect, plan);

        pgsql
            .Should()
            .Contain(
                "LEFT JOIN \"dms\".\"Descriptor\" oldDj0 ON oldDj0.\"DescriptorId\" = OLD.\"GradeTypeDescriptor_DescriptorId\""
            );
        pgsql
            .Should()
            .Contain(
                "LEFT JOIN \"dms\".\"Descriptor\" newDj0 ON newDj0.\"DescriptorId\" = NEW.\"GradeTypeDescriptor_DescriptorId\""
            );
        mssql
            .Should()
            .Contain(
                "LEFT JOIN [dms].[Descriptor] oldDj0 ON oldDj0.[DescriptorId] = del.[GradeTypeDescriptor_DescriptorId]"
            );
        mssql
            .Should()
            .Contain(
                "LEFT JOIN [dms].[Descriptor] newDj0 ON newDj0.[DescriptorId] = i.[GradeTypeDescriptor_DescriptorId]"
            );
        // Nullability belongs to the selected join. A nullable descriptor must not
        // turn the unrelated, required person lookup into an outer join.
        pgsql
            .Should()
            .Contain("INNER JOIN \"edfi\".\"Student\" oldPj0")
            .And.Contain("INNER JOIN \"edfi\".\"Student\" newPj0");
        mssql
            .Should()
            .Contain("INNER JOIN [edfi].[Student] oldPj0")
            .And.Contain("INNER JOIN [edfi].[Student] newPj0");
    }

    [Test]
    public void It_should_render_nullable_person_seeks_as_left_joins()
    {
        var pgsqlDialect = SqlDialectFactory.Create(SqlDialect.Pgsql);
        var mssqlDialect = SqlDialectFactory.Create(SqlDialect.Mssql);
        var plan = TrackedChangeTriggerBodyEmitter.BuildPlan(
            TrackedChangeEmitterFixture.BuildTrackedTable(nullablePersonJoin: true),
            TrackedChangeEmitterFixture.BuildSourceTableModel()
        );

        var pgsql = RenderPgsqlKeyChange(pgsqlDialect, plan);
        var mssql = RenderMssqlKeyChange(mssqlDialect, plan);

        pgsql
            .Should()
            .Contain(
                "LEFT JOIN \"edfi\".\"Student\" oldPj0 ON oldPj0.\"StudentUniqueId\" = OLD.\"StudentSectionAssociation_StudentUniqueId\""
            );
        pgsql
            .Should()
            .Contain(
                "LEFT JOIN \"edfi\".\"Student\" newPj0 ON newPj0.\"StudentUniqueId\" = NEW.\"StudentSectionAssociation_StudentUniqueId\""
            );
        mssql
            .Should()
            .Contain(
                "LEFT JOIN [edfi].[Student] oldPj0 ON oldPj0.[StudentUniqueId] = del.[StudentSectionAssociation_StudentUniqueId]"
            );
        mssql
            .Should()
            .Contain(
                "LEFT JOIN [edfi].[Student] newPj0 ON newPj0.[StudentUniqueId] = i.[StudentSectionAssociation_StudentUniqueId]"
            );
        pgsql.Should().NotContain("Pj0s");
        mssql.Should().NotContain("Pj0s");
        pgsql
            .Should()
            .Contain("INNER JOIN \"dms\".\"Descriptor\" oldDj0")
            .And.Contain("INNER JOIN \"dms\".\"Descriptor\" newDj0");
        mssql
            .Should()
            .Contain("INNER JOIN [dms].[Descriptor] oldDj0")
            .And.Contain("INNER JOIN [dms].[Descriptor] newDj0");
    }

    private static string RenderPgsqlKeyChange(ISqlDialect dialect, TrackedChangeInsertPlan plan)
    {
        var writer = new SqlWriter(dialect);
        TrackedChangeTriggerBodyEmitter.EmitPgsqlKeyChangeInsert(
            writer,
            dialect,
            plan,
            new DbColumnName("DocumentId")
        );
        return writer.ToString();
    }

    private static string RenderMssqlKeyChange(ISqlDialect dialect, TrackedChangeInsertPlan plan)
    {
        var writer = new SqlWriter(dialect);
        TrackedChangeTriggerBodyEmitter.EmitMssqlKeyChangeInsert(
            writer,
            dialect,
            plan,
            new DbColumnName("DocumentId"),
            "i.[BeginDate] <> del.[BeginDate]"
        );
        return writer.ToString();
    }
}

// ═══════════════════════════════════════════════════════════════════
// TrackedChangeTriggerBodyEmitter — scalar-only (no-joins) coverage
// ═══════════════════════════════════════════════════════════════════

[TestFixture]
public class Given_TrackedChangeTriggerBodyEmitter_With_Scalar_Only_Table
{
    private string _pgsqlTombstone = default!;
    private string _mssqlTombstone = default!;

    [SetUp]
    public void Setup()
    {
        var pgsqlDialect = SqlDialectFactory.Create(SqlDialect.Pgsql);
        var mssqlDialect = SqlDialectFactory.Create(SqlDialect.Mssql);

        var plan = TrackedChangeTriggerBodyEmitter.BuildPlan(
            TrackedChangeEmitterFixture.BuildScalarOnlyTrackedTable(),
            TrackedChangeEmitterFixture.BuildScalarOnlySourceTableModel()
        );

        var pgWriter = new SqlWriter(pgsqlDialect);
        TrackedChangeTriggerBodyEmitter.EmitPgsqlTombstoneInsert(
            pgWriter,
            pgsqlDialect,
            plan,
            new DbColumnName("DocumentId")
        );
        _pgsqlTombstone = pgWriter.ToString();

        var msWriter = new SqlWriter(mssqlDialect);
        TrackedChangeTriggerBodyEmitter.EmitMssqlTombstoneInsert(
            msWriter,
            mssqlDialect,
            plan,
            new DbColumnName("DocumentId")
        );
        _mssqlTombstone = msWriter.ToString();
    }

    [Test]
    public void It_should_render_valid_sql_for_tables_without_joins()
    {
        // PG tombstone has INSERT INTO and scalar columns, no descriptor/person joins
        _pgsqlTombstone.Should().Contain("INSERT INTO \"tracked_changes_edfi\".\"Grade\"");
        _pgsqlTombstone.Should().Contain("\"OldBeginDate\"");
        _pgsqlTombstone.Should().Contain("\"OldSchoolId\"");
        _pgsqlTombstone.Should().NotContain("INNER JOIN \"dms\".\"Descriptor\"");
        _pgsqlTombstone.Should().NotContain("Pj0");

        // MSSQL tombstone has INSERT INTO and scalar columns, no descriptor/person joins
        _mssqlTombstone.Should().Contain("INSERT INTO [tracked_changes_edfi].[Grade]");
        _mssqlTombstone.Should().Contain("[OldBeginDate]");
        _mssqlTombstone.Should().Contain("[OldSchoolId]");
        _mssqlTombstone.Should().NotContain("INNER JOIN [dms].[Descriptor]");
        _mssqlTombstone.Should().NotContain("Pj0");
    }
}

// ═══════════════════════════════════════════════════════════════════
// TrackedChangeTriggerBodyEmitter — self person DocumentId coverage
// ═══════════════════════════════════════════════════════════════════

[TestFixture]
public class Given_TrackedChangeTriggerBodyEmitter_With_Self_Person_DocumentId
{
    private TrackedChangeInsertPlan _plan = default!;
    private string _pgsqlTombstone = default!;
    private string _pgsqlKeyChange = default!;
    private string _mssqlTombstone = default!;
    private string _mssqlKeyChange = default!;

    [SetUp]
    public void Setup()
    {
        _plan = TrackedChangeTriggerBodyEmitter.BuildPlan(
            TrackedChangeEmitterFixture.BuildSelfPersonTrackedTable(),
            TrackedChangeEmitterFixture.BuildSelfPersonSourceTableModel()
        );

        var pgsqlDialect = SqlDialectFactory.Create(SqlDialect.Pgsql);
        var pgsqlTombstoneWriter = new SqlWriter(pgsqlDialect);
        TrackedChangeTriggerBodyEmitter.EmitPgsqlTombstoneInsert(
            pgsqlTombstoneWriter,
            pgsqlDialect,
            _plan,
            new DbColumnName("DocumentId")
        );
        _pgsqlTombstone = pgsqlTombstoneWriter.ToString();

        var pgsqlKeyChangeWriter = new SqlWriter(pgsqlDialect);
        TrackedChangeTriggerBodyEmitter.EmitPgsqlKeyChangeInsert(
            pgsqlKeyChangeWriter,
            pgsqlDialect,
            _plan,
            new DbColumnName("DocumentId")
        );
        _pgsqlKeyChange = pgsqlKeyChangeWriter.ToString();

        var mssqlDialect = SqlDialectFactory.Create(SqlDialect.Mssql);
        var mssqlTombstoneWriter = new SqlWriter(mssqlDialect);
        TrackedChangeTriggerBodyEmitter.EmitMssqlTombstoneInsert(
            mssqlTombstoneWriter,
            mssqlDialect,
            _plan,
            new DbColumnName("DocumentId")
        );
        _mssqlTombstone = mssqlTombstoneWriter.ToString();

        var mssqlKeyChangeWriter = new SqlWriter(mssqlDialect);
        TrackedChangeTriggerBodyEmitter.EmitMssqlKeyChangeInsert(
            mssqlKeyChangeWriter,
            mssqlDialect,
            _plan,
            new DbColumnName("DocumentId"),
            "i.[StudentUniqueId] <> del.[StudentUniqueId]"
        );
        _mssqlKeyChange = mssqlKeyChangeWriter.ToString();
    }

    [Test]
    public void It_should_resolve_no_person_value_column_for_the_self_person_table()
    {
        // The Student tombstone tracks only its identity scalar; the self person path is served by the
        // DocumentId system column and materializes no PersonDocumentId value column.
        _plan.Values.Should().ContainSingle();
        _plan.Values[0].Kind.Should().Be(TrackedChangeValueSourceKind.DirectColumn);
        _plan.Values[0].SourceColumn.Should().Be(new DbColumnName("StudentUniqueId"));
        _plan
            .Values.Should()
            .NotContain(value => value.Column.Role == TrackedChangeColumnRole.PersonDocumentId);
        _plan.DocumentIdColumn.Should().Be(new DbColumnName("DocumentId"));
    }

    [Test]
    public void It_should_render_pgsql_self_person_rows_from_the_document_id_system_column_only()
    {
        _pgsqlTombstone.Should().NotContain("OldStudent_DocumentId");
        _pgsqlTombstone.Should().Contain("\"ChangeVersion\",\n    \"DocumentId\"\n)");
        _pgsqlTombstone.Should().Contain("doc.\"ContentVersion\",\n    OLD.\"DocumentId\"\nFROM");
        _pgsqlTombstone.Should().NotContain("oldPj");

        _pgsqlKeyChange.Should().NotContain("OldStudent_DocumentId");
        _pgsqlKeyChange.Should().NotContain("NewStudent_DocumentId");
        _pgsqlKeyChange.Should().Contain("_stampedContentVersion,\n    NEW.\"DocumentId\"\nFROM");
        _pgsqlKeyChange.Should().NotContain("newPj");
    }

    [Test]
    public void It_should_render_mssql_self_person_rows_from_the_document_id_system_column_only()
    {
        _mssqlTombstone.Should().NotContain("OldStudent_DocumentId");
        _mssqlTombstone.Should().Contain("[ChangeVersion],\n    [DocumentId]\n)");
        _mssqlTombstone.Should().Contain("doc.[ContentVersion],\n    del.[DocumentId]\nFROM deleted del");
        _mssqlTombstone.Should().NotContain("oldPj");

        _mssqlKeyChange.Should().NotContain("OldStudent_DocumentId");
        _mssqlKeyChange.Should().NotContain("NewStudent_DocumentId");
        _mssqlKeyChange.Should().Contain("doc.[ContentVersion],\n    i.[DocumentId]\nFROM inserted i");
        _mssqlKeyChange.Should().NotContain("newPj");
    }
}

// ═══════════════════════════════════════════════════════════════════
// Shared fixture
// ═══════════════════════════════════════════════════════════════════

internal static class TrackedChangeEmitterFixture
{
    internal static readonly DbSchemaName EdfiSchema = new("edfi");
    internal static readonly DbTableName SourceTable = new(EdfiSchema, "Grade");
    internal static readonly DbTableName TrackedTable = new(
        new DbSchemaName("tracked_changes_edfi"),
        "Grade"
    );
    internal static readonly DbTableName SsaTable = new(EdfiSchema, "StudentSectionAssociation");
    internal static readonly DbTableName StudentTable = new(EdfiSchema, "Student");

    /// <summary>
    /// Builds a source table model for the Grade-like resource, covering:
    ///   DocumentId (Int64, no path),
    ///   BeginDate (Date, path "$.gradingPeriodReference.beginDate"),
    ///   SchoolId_Unified (Int64, path "$.schoolReference.schoolId"),
    ///   GradeTypeDescriptor_DescriptorId (Int32, path "$.gradeTypeDescriptor"),
    ///   StudentSectionAssociation_DocumentId (Int64, no path).
    /// </summary>
    /// <param name="addDuplicateBeginDate">
    /// When true, adds a second column with the same SourceJsonPath as BeginDate to exercise
    /// the multiple-matches error path in scalar resolution.
    /// </param>
    internal static DbTableModel BuildSourceTableModel(bool addDuplicateBeginDate = false)
    {
        var columns = new List<DbColumnModel>
        {
            new DbColumnModel(
                new DbColumnName("DocumentId"),
                ColumnKind.ParentKeyPart,
                new RelationalScalarType(ScalarKind.Int64),
                IsNullable: false,
                SourceJsonPath: null,
                TargetResource: null
            ),
            new DbColumnModel(
                new DbColumnName("BeginDate"),
                ColumnKind.Scalar,
                new RelationalScalarType(ScalarKind.Date),
                IsNullable: false,
                SourceJsonPath: new JsonPathExpression("$.gradingPeriodReference.beginDate", []),
                TargetResource: null
            ),
            new DbColumnModel(
                new DbColumnName("SchoolId_Unified"),
                ColumnKind.Scalar,
                new RelationalScalarType(ScalarKind.Int64),
                IsNullable: false,
                SourceJsonPath: new JsonPathExpression("$.schoolReference.schoolId", []),
                TargetResource: null
            ),
            new DbColumnModel(
                new DbColumnName("GradeTypeDescriptor_DescriptorId"),
                ColumnKind.DescriptorFk,
                new RelationalScalarType(ScalarKind.Int32),
                IsNullable: false,
                SourceJsonPath: new JsonPathExpression("$.gradeTypeDescriptor", []),
                TargetResource: null
            ),
            new DbColumnModel(
                new DbColumnName("StudentSectionAssociation_DocumentId"),
                ColumnKind.ParentKeyPart,
                new RelationalScalarType(ScalarKind.Int64),
                IsNullable: false,
                SourceJsonPath: null,
                TargetResource: null
            ),
            new DbColumnModel(
                new DbColumnName("StudentSectionAssociation_StudentUniqueId"),
                ColumnKind.Scalar,
                new RelationalScalarType(ScalarKind.String, 32),
                IsNullable: false,
                SourceJsonPath: new JsonPathExpression(
                    "$.studentSectionAssociationReference.studentUniqueId",
                    []
                ),
                TargetResource: null
            ),
        };

        if (addDuplicateBeginDate)
        {
            // A second column sharing the same SourceJsonPath — triggers the ambiguous-scalar error.
            columns.Add(
                new DbColumnModel(
                    new DbColumnName("BeginDate_Duplicate"),
                    ColumnKind.Scalar,
                    new RelationalScalarType(ScalarKind.Date),
                    IsNullable: true,
                    SourceJsonPath: new JsonPathExpression("$.gradingPeriodReference.beginDate", []),
                    TargetResource: null
                )
            );
        }

        return new DbTableModel(
            SourceTable,
            new JsonPathExpression("$", []),
            new TableKey(
                "PK_Grade",
                [new DbKeyColumn(new DbColumnName("DocumentId"), ColumnKind.ParentKeyPart)]
            ),
            columns,
            []
        );
    }

    /// <summary>
    /// Builds a source table model for a top-level Student resource.
    /// </summary>
    internal static DbTableModel BuildSelfPersonSourceTableModel()
    {
        var columns = new List<DbColumnModel>
        {
            new DbColumnModel(
                new DbColumnName("DocumentId"),
                ColumnKind.ParentKeyPart,
                new RelationalScalarType(ScalarKind.Int64),
                IsNullable: false,
                SourceJsonPath: null,
                TargetResource: null
            ),
            new DbColumnModel(
                new DbColumnName("StudentUniqueId"),
                ColumnKind.Scalar,
                new RelationalScalarType(ScalarKind.String, 32),
                IsNullable: false,
                SourceJsonPath: new JsonPathExpression("$.studentUniqueId", []),
                TargetResource: null
            ),
        };

        return new DbTableModel(
            StudentTable,
            new JsonPathExpression("$", []),
            new TableKey(
                "PK_Student",
                [new DbKeyColumn(new DbColumnName("DocumentId"), ColumnKind.ParentKeyPart)]
            ),
            columns,
            []
        );
    }

    /// <summary>
    /// Builds a TrackedChangeTableInfo for a top-level Student resource: the identity scalar only, no
    /// person value column and no person joins (the self person path is the DocumentId system column).
    /// </summary>
    internal static TrackedChangeTableInfo BuildSelfPersonTrackedTable()
    {
        var valueColumns = new List<TrackedChangeColumnInfo>
        {
            new TrackedChangeColumnInfo(
                OldColumnName: new DbColumnName("OldStudentUniqueId"),
                NewColumnName: new DbColumnName("NewStudentUniqueId"),
                SourceJsonPath: "$.studentUniqueId",
                CanonicalStorageColumn: null,
                IsOldColumnNullable: false,
                IsNewColumnNullable: true,
                ScalarType: new RelationalScalarType(ScalarKind.String, 32),
                Role: TrackedChangeColumnRole.Scalar,
                Origin: TrackedChangeColumnOrigin.Identity
            ),
        };

        var systemColumns = new List<TrackedChangeSystemColumnInfo>
        {
            new TrackedChangeSystemColumnInfo(
                TrackedChangeSystemColumnRole.Id,
                new DbColumnName("Id"),
                ScalarType: null,
                IsNullable: false,
                IsPrimaryKey: false
            ),
            new TrackedChangeSystemColumnInfo(
                TrackedChangeSystemColumnRole.ChangeVersion,
                new DbColumnName("ChangeVersion"),
                new RelationalScalarType(ScalarKind.Int64),
                IsNullable: false,
                IsPrimaryKey: true
            ),
            new TrackedChangeSystemColumnInfo(
                TrackedChangeSystemColumnRole.DocumentId,
                new DbColumnName("DocumentId"),
                new RelationalScalarType(ScalarKind.Int64),
                IsNullable: false,
                IsPrimaryKey: false
            ),
            new TrackedChangeSystemColumnInfo(
                TrackedChangeSystemColumnRole.CreatedAt,
                new DbColumnName("CreatedAt"),
                ScalarType: null,
                IsNullable: false,
                IsPrimaryKey: false
            ),
        };

        return new TrackedChangeTableInfo(
            Table: new DbTableName(new DbSchemaName("tracked_changes_edfi"), "Student"),
            Kind: TrackedChangeTableKind.Resource,
            SourceTable: StudentTable,
            ValueColumnsInTableOrder: valueColumns,
            SystemColumns: systemColumns,
            PrimaryKeyColumns: [new DbColumnName("ChangeVersion")],
            DescriptorJoins: [],
            PersonJoins: []
        );
    }

    /// <summary>
    /// Builds a TrackedChangeTableInfo for the Grade-like resource.
    /// </summary>
    /// <param name="overrideScalarPath">
    /// When set, overrides the BeginDate value column's SourceJsonPath to a non-matching value
    /// (used to exercise the unresolvable-path error path).
    /// </param>
    /// <param name="overrideDescriptorJoinName">
    /// When set, overrides the join name used by the descriptor value columns (default "GradeTypeDescriptor").
    /// Pass a name not present in DescriptorJoins to exercise the missing-join error path.
    /// </param>
    /// <param name="useInvalidPersonJoinPath">
    /// When true, builds a person join whose path steps have null TargetTable/TargetColumnName.
    /// </param>
    /// <param name="overrideCanonicalStorageColumn">
    /// Overrides the OldSchoolId column's canonical storage column; pass a column name absent
    /// from the source table to exercise the missing-canonical-column validation.
    /// </param>
    internal static TrackedChangeTableInfo BuildTrackedTable(
        string? overrideScalarPath = null,
        string? overrideDescriptorJoinName = null,
        bool useInvalidPersonJoinPath = false,
        DbColumnName? overrideCanonicalStorageColumn = null,
        bool nullableDescriptorJoin = false,
        bool nullablePersonJoin = false,
        DbColumnName? overrideSourceBindingColumn = null
    )
    {
        var descriptorJoinName = overrideDescriptorJoinName ?? "GradeTypeDescriptor";

        var beginDatePath = overrideScalarPath ?? "$.gradingPeriodReference.beginDate";

        var valueColumns = new List<TrackedChangeColumnInfo>
        {
            // [0] BeginDate — plain Scalar, no canonical storage column
            new TrackedChangeColumnInfo(
                OldColumnName: new DbColumnName("OldBeginDate"),
                NewColumnName: new DbColumnName("NewBeginDate"),
                SourceJsonPath: beginDatePath,
                CanonicalStorageColumn: null,
                IsOldColumnNullable: false,
                IsNewColumnNullable: true,
                ScalarType: new RelationalScalarType(ScalarKind.Date),
                Role: TrackedChangeColumnRole.Scalar,
                Origin: TrackedChangeColumnOrigin.Identity
            ),
            // [1] SchoolId — Scalar with CanonicalStorageColumn set (key unification)
            new TrackedChangeColumnInfo(
                OldColumnName: new DbColumnName("OldSchoolId"),
                NewColumnName: new DbColumnName("NewSchoolId"),
                SourceJsonPath: "$.schoolReference.schoolId",
                CanonicalStorageColumn: overrideCanonicalStorageColumn
                    ?? new DbColumnName("SchoolId_Unified"),
                IsOldColumnNullable: false,
                IsNewColumnNullable: true,
                ScalarType: new RelationalScalarType(ScalarKind.Int64),
                Role: TrackedChangeColumnRole.Scalar,
                Origin: TrackedChangeColumnOrigin.Identity
            ),
            // [2] GradeTypeDescriptor Namespace
            new TrackedChangeColumnInfo(
                OldColumnName: new DbColumnName("OldGradeTypeDescriptor_Namespace"),
                NewColumnName: new DbColumnName("NewGradeTypeDescriptor_Namespace"),
                SourceJsonPath: "$.gradeTypeDescriptor",
                CanonicalStorageColumn: null,
                IsOldColumnNullable: nullableDescriptorJoin,
                IsNewColumnNullable: true,
                ScalarType: new RelationalScalarType(ScalarKind.String, MaxLength: 255),
                Role: TrackedChangeColumnRole.DescriptorNamespace,
                Origin: TrackedChangeColumnOrigin.Identity,
                DescriptorJoinName: descriptorJoinName
            ),
            // [3] GradeTypeDescriptor CodeValue
            new TrackedChangeColumnInfo(
                OldColumnName: new DbColumnName("OldGradeTypeDescriptor_CodeValue"),
                NewColumnName: new DbColumnName("NewGradeTypeDescriptor_CodeValue"),
                SourceJsonPath: "$.gradeTypeDescriptor",
                CanonicalStorageColumn: null,
                IsOldColumnNullable: nullableDescriptorJoin,
                IsNewColumnNullable: true,
                ScalarType: new RelationalScalarType(ScalarKind.String, MaxLength: 50),
                Role: TrackedChangeColumnRole.DescriptorCodeValue,
                Origin: TrackedChangeColumnOrigin.Identity,
                DescriptorJoinName: descriptorJoinName
            ),
            // [4] Student DocumentId — PersonDocumentId
            new TrackedChangeColumnInfo(
                OldColumnName: new DbColumnName("OldStudentSectionAssociation_Student_DocumentId"),
                NewColumnName: new DbColumnName("NewStudentSectionAssociation_Student_DocumentId"),
                SourceJsonPath: "$.studentSectionAssociationReference.studentReference.studentUniqueId",
                CanonicalStorageColumn: null,
                IsOldColumnNullable: nullablePersonJoin,
                IsNewColumnNullable: true,
                ScalarType: new RelationalScalarType(ScalarKind.Int64),
                Role: TrackedChangeColumnRole.PersonDocumentId,
                Origin: TrackedChangeColumnOrigin.SecurableElement,
                PersonJoinName: "Student"
            ),
        };

        var systemColumns = new List<TrackedChangeSystemColumnInfo>
        {
            new TrackedChangeSystemColumnInfo(
                TrackedChangeSystemColumnRole.Id,
                new DbColumnName("Id"),
                ScalarType: null,
                IsNullable: false,
                IsPrimaryKey: false
            ),
            new TrackedChangeSystemColumnInfo(
                TrackedChangeSystemColumnRole.ChangeVersion,
                new DbColumnName("ChangeVersion"),
                new RelationalScalarType(ScalarKind.Int64),
                IsNullable: false,
                IsPrimaryKey: true
            ),
            new TrackedChangeSystemColumnInfo(
                TrackedChangeSystemColumnRole.DocumentId,
                new DbColumnName("DocumentId"),
                new RelationalScalarType(ScalarKind.Int64),
                IsNullable: false,
                IsPrimaryKey: false
            ),
            new TrackedChangeSystemColumnInfo(
                TrackedChangeSystemColumnRole.CreatedAt,
                new DbColumnName("CreatedAt"),
                ScalarType: null,
                IsNullable: false,
                IsPrimaryKey: false
            ),
        };

        var descriptorJoins = new List<TrackedChangeDescriptorJoinInfo>
        {
            new TrackedChangeDescriptorJoinInfo(
                DescriptorJoinName: "GradeTypeDescriptor",
                SourceColumn: new DbColumnName("GradeTypeDescriptor_DescriptorId"),
                DescriptorResource: new QualifiedResourceName("Ed-Fi", "GradeTypeDescriptor")
            ),
        };

        IReadOnlyList<ColumnPathStep> personJoinPath = useInvalidPersonJoinPath
            ?
            [
                // Step with null TargetTable/TargetColumnName — triggers the validation error.
                new ColumnPathStep(
                    SourceTable,
                    new DbColumnName("StudentSectionAssociation_DocumentId"),
                    TargetTable: null,
                    TargetColumnName: null
                ),
            ]
            :
            [
                new ColumnPathStep(
                    SourceTable,
                    new DbColumnName("StudentSectionAssociation_DocumentId"),
                    SsaTable,
                    new DbColumnName("DocumentId")
                ),
                new ColumnPathStep(
                    SsaTable,
                    new DbColumnName("Student_DocumentId"),
                    StudentTable,
                    new DbColumnName("DocumentId")
                ),
            ];

        var personJoins = new List<TrackedChangePersonJoinInfo>
        {
            new TrackedChangePersonJoinInfo(
                PersonJoinName: "Student",
                PersonKind: SecurableElementKind.Student,
                JoinPath: personJoinPath,
                PersonTable: StudentTable,
                PersonIdentityColumn: new DbColumnName("StudentUniqueId"),
                SourceBindingColumn: overrideSourceBindingColumn
                    ?? new DbColumnName("StudentSectionAssociation_StudentUniqueId")
            ),
        };

        return new TrackedChangeTableInfo(
            Table: TrackedTable,
            Kind: TrackedChangeTableKind.Resource,
            SourceTable: SourceTable,
            ValueColumnsInTableOrder: valueColumns,
            SystemColumns: systemColumns,
            PrimaryKeyColumns: [new DbColumnName("ChangeVersion")],
            DescriptorJoins: descriptorJoins,
            PersonJoins: personJoins
        );
    }

    /// <summary>
    /// Builds a source table model with ONLY two scalar value columns (BeginDate + SchoolId_Unified),
    /// no descriptor or person FK columns.
    /// </summary>
    internal static DbTableModel BuildScalarOnlySourceTableModel()
    {
        var columns = new List<DbColumnModel>
        {
            new DbColumnModel(
                new DbColumnName("DocumentId"),
                ColumnKind.ParentKeyPart,
                new RelationalScalarType(ScalarKind.Int64),
                IsNullable: false,
                SourceJsonPath: null,
                TargetResource: null
            ),
            new DbColumnModel(
                new DbColumnName("BeginDate"),
                ColumnKind.Scalar,
                new RelationalScalarType(ScalarKind.Date),
                IsNullable: false,
                SourceJsonPath: new JsonPathExpression("$.gradingPeriodReference.beginDate", []),
                TargetResource: null
            ),
            new DbColumnModel(
                new DbColumnName("SchoolId_Unified"),
                ColumnKind.Scalar,
                new RelationalScalarType(ScalarKind.Int64),
                IsNullable: false,
                SourceJsonPath: new JsonPathExpression("$.schoolReference.schoolId", []),
                TargetResource: null
            ),
        };

        return new DbTableModel(
            SourceTable,
            new JsonPathExpression("$", []),
            new TableKey(
                "PK_Grade",
                [new DbKeyColumn(new DbColumnName("DocumentId"), ColumnKind.ParentKeyPart)]
            ),
            columns,
            []
        );
    }

    /// <summary>
    /// Builds a TrackedChangeTableInfo for a Grade-like resource with ONLY two scalar value
    /// columns (BeginDate + SchoolId), empty DescriptorJoins, and empty PersonJoins.
    /// </summary>
    internal static TrackedChangeTableInfo BuildScalarOnlyTrackedTable()
    {
        var valueColumns = new List<TrackedChangeColumnInfo>
        {
            // [0] BeginDate — plain Scalar
            new TrackedChangeColumnInfo(
                OldColumnName: new DbColumnName("OldBeginDate"),
                NewColumnName: new DbColumnName("NewBeginDate"),
                SourceJsonPath: "$.gradingPeriodReference.beginDate",
                CanonicalStorageColumn: null,
                IsOldColumnNullable: false,
                IsNewColumnNullable: true,
                ScalarType: new RelationalScalarType(ScalarKind.Date),
                Role: TrackedChangeColumnRole.Scalar,
                Origin: TrackedChangeColumnOrigin.Identity
            ),
            // [1] SchoolId — Scalar with CanonicalStorageColumn (key unification)
            new TrackedChangeColumnInfo(
                OldColumnName: new DbColumnName("OldSchoolId"),
                NewColumnName: new DbColumnName("NewSchoolId"),
                SourceJsonPath: "$.schoolReference.schoolId",
                CanonicalStorageColumn: new DbColumnName("SchoolId_Unified"),
                IsOldColumnNullable: false,
                IsNewColumnNullable: true,
                ScalarType: new RelationalScalarType(ScalarKind.Int64),
                Role: TrackedChangeColumnRole.Scalar,
                Origin: TrackedChangeColumnOrigin.Identity
            ),
        };

        var systemColumns = new List<TrackedChangeSystemColumnInfo>
        {
            new TrackedChangeSystemColumnInfo(
                TrackedChangeSystemColumnRole.Id,
                new DbColumnName("Id"),
                ScalarType: null,
                IsNullable: false,
                IsPrimaryKey: false
            ),
            new TrackedChangeSystemColumnInfo(
                TrackedChangeSystemColumnRole.ChangeVersion,
                new DbColumnName("ChangeVersion"),
                new RelationalScalarType(ScalarKind.Int64),
                IsNullable: false,
                IsPrimaryKey: true
            ),
            new TrackedChangeSystemColumnInfo(
                TrackedChangeSystemColumnRole.DocumentId,
                new DbColumnName("DocumentId"),
                new RelationalScalarType(ScalarKind.Int64),
                IsNullable: false,
                IsPrimaryKey: false
            ),
            new TrackedChangeSystemColumnInfo(
                TrackedChangeSystemColumnRole.CreatedAt,
                new DbColumnName("CreatedAt"),
                ScalarType: null,
                IsNullable: false,
                IsPrimaryKey: false
            ),
        };

        return new TrackedChangeTableInfo(
            Table: TrackedTable,
            Kind: TrackedChangeTableKind.Resource,
            SourceTable: SourceTable,
            ValueColumnsInTableOrder: valueColumns,
            SystemColumns: systemColumns,
            PrimaryKeyColumns: [new DbColumnName("ChangeVersion")],
            DescriptorJoins: [],
            PersonJoins: []
        );
    }
}

// ═══════════════════════════════════════════════════════════════════
// TrackedChangeTriggerBodyEmitter — canonical storage column validation
// ═══════════════════════════════════════════════════════════════════

[TestFixture]
public class Given_TrackedChangeTriggerBodyEmitter_With_Missing_Canonical_Storage_Column
{
    [Test]
    public void It_should_throw_when_the_canonical_storage_column_is_absent_from_the_source_table()
    {
        var act = () =>
            TrackedChangeTriggerBodyEmitter.BuildPlan(
                TrackedChangeEmitterFixture.BuildTrackedTable(
                    overrideCanonicalStorageColumn: new DbColumnName("SchoolId_Missing")
                ),
                TrackedChangeEmitterFixture.BuildSourceTableModel()
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*canonical storage column 'SchoolId_Missing'*");
    }
}
