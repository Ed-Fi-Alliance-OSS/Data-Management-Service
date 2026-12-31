// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.RelationalModel.Naming;

namespace EdFi.DataManagementService.Backend.Ddl;

/// <summary>
/// Emits dialect-specific DDL (schemas, tables, indexes, views, and triggers) from a derived relational model set.
/// </summary>
public sealed class RelationalModelDdlEmitter(ISqlDialect dialect)
{
    private readonly ISqlDialect _dialect = dialect ?? throw new ArgumentNullException(nameof(dialect));

    // Frequently-used column names, allocated once to avoid repetitive allocations.
    private static readonly DbColumnName DocumentIdColumn = RelationalNameConventions.DocumentIdColumnName;
    private static readonly DbColumnName ContentVersionColumn = new("ContentVersion");
    private static readonly DbColumnName ContentLastModifiedAtColumn = new("ContentLastModifiedAt");
    private static readonly DbColumnName ContentCreatedAtColumn = new("ContentCreatedAt");
    private static readonly DbColumnName ResourceKeyIdColumn = new("ResourceKeyId");
    private static readonly DbColumnName DiscriminatorColumn = new("Discriminator");

    /// <summary>
    /// Builds a SQL script that creates all schemas, tables, indexes, views, and triggers in the model set.
    /// </summary>
    /// <param name="modelSet">The derived relational model set to emit.</param>
    /// <returns>The emitted DDL script.</returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the model set dialect does not match the emitter dialect rules.
    /// </exception>
    /// <remarks>
    /// For SQL Server (MSSQL), the output contains <c>GO</c> batch separators required
    /// for <c>CREATE OR ALTER</c> statements. These are processed by sqlcmd/SSMS but
    /// are not valid T-SQL. ADO.NET consumers must split on <c>GO</c> lines and execute
    /// each batch separately.
    /// </remarks>
    public string Emit(DerivedRelationalModelSet modelSet)
    {
        ArgumentNullException.ThrowIfNull(modelSet);

        if (modelSet.Dialect != _dialect.Rules.Dialect)
        {
            throw new InvalidOperationException(
                $"Dialect mismatch: model={modelSet.Dialect}, rules={_dialect.Rules.Dialect}."
            );
        }

        var writer = new SqlWriter(_dialect);

        // Apply canonical ordering within each phase so output is byte-for-byte stable
        // regardless of the order in which elements appear in the model set.
        // All comparisons use StringComparer.Ordinal (culture-invariant, case-sensitive).
        // NOTE: These sort keys intentionally duplicate the ordering applied in
        // RelationalModelSetBuilderContext.BuildResult() as a defense-in-depth measure.
        // If sort keys diverge between layers, consider centralizing sort-key definitions.
        var schemas = modelSet
            .ProjectSchemasInEndpointOrder.OrderBy(s => s.PhysicalSchema.Value, StringComparer.Ordinal)
            .ThenBy(s => s.ProjectEndpointName, StringComparer.Ordinal)
            .ToList();

        var concreteResources = modelSet
            .ConcreteResourcesInNameOrder.OrderBy(
                r => r.ResourceKey.Resource.ProjectName,
                StringComparer.Ordinal
            )
            .ThenBy(r => r.ResourceKey.Resource.ResourceName, StringComparer.Ordinal)
            .ToList();

        var abstractIdentityTables = modelSet
            .AbstractIdentityTablesInNameOrder.OrderBy(
                t => t.AbstractResourceKey.Resource.ProjectName,
                StringComparer.Ordinal
            )
            .ThenBy(t => t.AbstractResourceKey.Resource.ResourceName, StringComparer.Ordinal)
            .ToList();

        var abstractUnionViews = modelSet
            .AbstractUnionViewsInNameOrder.OrderBy(v => v.ViewName.Schema.Value, StringComparer.Ordinal)
            .ThenBy(v => v.ViewName.Name, StringComparer.Ordinal)
            .ToList();

        var indexes = modelSet
            .IndexesInCreateOrder.OrderBy(i => i.Table.Schema.Value, StringComparer.Ordinal)
            .ThenBy(i => i.Table.Name, StringComparer.Ordinal)
            .ThenBy(i => i.Name.Value, StringComparer.Ordinal)
            .ToList();

        var triggers = modelSet
            // The shared dms.Descriptor stamping trigger is derived into the model set so its
            // change-tracking attachment flows through manifests/planners, but dms.Descriptor is a core
            // table owned and rendered by CoreDdlEmitter. Exclude it here to avoid double emission.
            .TriggersInCreateOrder.Where(t => t.Table != DmsTableNames.Descriptor)
            .OrderBy(t => t.Table.Schema.Value, StringComparer.Ordinal)
            .ThenBy(t => t.Table.Name, StringComparer.Ordinal)
            .ThenBy(t => t.Name.Value, StringComparer.Ordinal)
            .ToList();

        var trackedChangeTables = modelSet
            .TrackedChangeTablesInNameOrder.OrderBy(t => t.Table.Schema.Value, StringComparer.Ordinal)
            .ThenBy(t => t.Table.Name, StringComparer.Ordinal)
            .ToList();

        var authHierarchy = modelSet.AuthEdOrgHierarchy;

        // Phase 1: Schemas (includes the auth schema when the hierarchy is present, plus each distinct
        // tracked_changes_<project> schema required by the tracked-change inventory).
        var additionalSchemas = new List<DbSchemaName>();
        if (authHierarchy is { EntitiesInNameOrder.Count: > 0 })
        {
            additionalSchemas.Add(AuthNames.AuthSchema);
        }
        foreach (
            var trackedChangeSchema in trackedChangeTables
                .Select(t => t.Table.Schema)
                .Distinct()
                .OrderBy(s => s.Value, StringComparer.Ordinal)
        )
        {
            additionalSchemas.Add(trackedChangeSchema);
        }
        EmitSchemas(writer, schemas, additionalSchemas);

        // Phase 2: Tables (PK/UK/CHECK only, no cross-table FKs; includes auth and tracked-change tables)
        EmitTables(writer, concreteResources);
        EmitAuthTable(writer, authHierarchy);
        EmitTrackedChangeTables(writer, trackedChangeTables);

        // Phase 3: Abstract Identity Tables (must precede FKs that reference them)
        EmitAbstractIdentityTables(writer, abstractIdentityTables);

        // Phase 4: Foreign Keys (separate ALTER TABLE statements)
        EmitForeignKeys(writer, concreteResources, abstractIdentityTables);

        // Phase 5: Indexes
        var tableModelsByTableName = BuildTableModelLookup(concreteResources, abstractIdentityTables);
        EmitIndexes(writer, indexes, tableModelsByTableName);

        // Phase 6: Views (must precede Triggers per design)
        EmitAbstractUnionViews(writer, abstractUnionViews);
        EmitPeopleAuthViews(writer, authHierarchy, concreteResources);
        EmitReadChangesAuthViews(writer, authHierarchy, concreteResources, trackedChangeTables);

        var trackedChangeTablesByName = trackedChangeTables.ToDictionary(t => t.Table, t => t);

        // Phase 7: Triggers (includes auth hierarchy triggers)
        EmitTriggers(writer, triggers, tableModelsByTableName, trackedChangeTablesByName);

        return writer.ToString();
    }

    /// <summary>
    /// Emits <c>CREATE SCHEMA IF NOT EXISTS</c> statements for each project schema
    /// and any additional schemas (e.g., <c>auth</c>).
    /// </summary>
    private void EmitSchemas(
        SqlWriter writer,
        IReadOnlyList<ProjectSchemaInfo> schemas,
        IReadOnlyList<DbSchemaName> additionalSchemas
    )
    {
        foreach (var schema in schemas)
        {
            writer.AppendLine(_dialect.CreateSchemaIfNotExists(schema.PhysicalSchema));
        }

        foreach (var schema in additionalSchemas)
        {
            writer.AppendLine(_dialect.CreateSchemaIfNotExists(schema));
        }

        if (schemas.Count > 0 || additionalSchemas.Count > 0)
        {
            writer.AppendLine();
        }
    }

    /// <summary>
    /// Emits <c>CREATE TABLE IF NOT EXISTS</c> statements for each table in each concrete resource model.
    /// </summary>
    private void EmitTables(SqlWriter writer, IReadOnlyList<ConcreteResourceModel> resources)
    {
        foreach (var resource in resources)
        {
            // Descriptor resources use the shared dms.Descriptor table (emitted by core DDL).
            if (resource.StorageKind == ResourceStorageKind.SharedDescriptorTable)
            {
                continue;
            }

            foreach (var table in resource.RelationalModel.TablesInDependencyOrder)
            {
                EmitCreateTable(writer, table);
            }
        }
    }

    /// <summary>
    /// Emits the <c>auth.EducationOrganizationIdToEducationOrganizationId</c> table when the auth hierarchy is present.
    /// Renders from <see cref="AuthObjectDefinitions.AuthEdOrgTable"/> so the manifest emitter and
    /// the SQL emitter share one source of truth for auth-table shape (DMS-1096 AC).
    /// </summary>
    private void EmitAuthTable(SqlWriter writer, AuthEdOrgHierarchy? authHierarchy)
    {
        if (authHierarchy is not { EntitiesInNameOrder.Count: > 0 })
        {
            return;
        }

        var def = AuthObjectDefinitions.AuthEdOrgTable;

        writer.AppendLine(_dialect.CreateTableHeader(def.Table));
        writer.AppendLine("(");
        using (writer.Indent())
        {
            foreach (var column in def.Columns)
            {
                writer.AppendLine(
                    $"{_dialect.RenderColumnDefinition(column.Name, column.SqlType, column.IsNullable)},"
                );
            }
            writer.AppendLine(
                _dialect.RenderNamedPrimaryKeyClause(def.PrimaryKeyName, def.PrimaryKeyColumns)
            );
        }
        writer.AppendLine(");");
        writer.AppendLine();
    }

    /// <summary>
    /// Emits <c>CREATE TABLE</c> statements for each derived tracked-change table
    /// (<c>tracked_changes_*</c>). Renders the value columns (each as an <c>Old*</c> / <c>New*</c>
    /// pair) in table order, then the fixed-by-role system columns, then the primary key. The inventory
    /// is already shortened and canonicalized, so rendering is purely mechanical (DMS-1177).
    /// </summary>
    private void EmitTrackedChangeTables(
        SqlWriter writer,
        IReadOnlyList<TrackedChangeTableInfo> trackedChangeTables
    )
    {
        foreach (var trackedTable in trackedChangeTables)
        {
            EmitCreateTrackedChangeTable(writer, trackedTable);
        }
    }

    /// <summary>
    /// Emits a single tracked-change <c>CREATE TABLE</c> statement.
    /// </summary>
    private void EmitCreateTrackedChangeTable(SqlWriter writer, TrackedChangeTableInfo trackedTable)
    {
        writer.AppendLine(_dialect.CreateTableHeader(trackedTable.Table));
        writer.AppendLine("(");

        var definitions = new List<string>();

        foreach (var column in trackedTable.ValueColumnsInTableOrder)
        {
            var type = ApplyIdentityCollation(
                _dialect.RenderColumnType(column.ScalarType),
                column.UsesSqlServerIdentityCollation
            );
            definitions.Add(
                _dialect.RenderColumnDefinition(column.OldColumnName, type, column.IsOldColumnNullable)
            );
            definitions.Add(
                _dialect.RenderColumnDefinition(column.NewColumnName, type, column.IsNewColumnNullable)
            );
        }

        foreach (var systemColumn in trackedTable.SystemColumns)
        {
            definitions.Add(RenderTrackedChangeSystemColumn(trackedTable.Table, systemColumn));
        }

        if (trackedTable.PrimaryKeyColumns.Count > 0)
        {
            definitions.Add(
                _dialect.RenderNamedPrimaryKeyClause(
                    ResolveTrackedChangePrimaryKeyName(trackedTable.Table),
                    trackedTable.PrimaryKeyColumns
                )
            );
        }

        using (writer.Indent())
        {
            for (var i = 0; i < definitions.Count; i++)
            {
                writer.Append(definitions[i]);

                if (i < definitions.Count - 1)
                {
                    writer.AppendLine(",");
                }
                else
                {
                    writer.AppendLine();
                }
            }
        }

        writer.AppendLine(");");
        writer.AppendLine();
    }

    /// <summary>
    /// Renders a fixed-by-role tracked-change system column. The <c>Id</c> role has no
    /// <see cref="RelationalScalarType"/> and renders as the dialect UUID type; <c>ResourceKeyId</c>
    /// likewise renders by role as the dialect smallint type. The <c>CreatedAt</c> role
    /// carries the current-UTC-timestamp default under a named <c>DF_*</c> constraint (consistent with the
    /// core DDL convention so SQL Server does not assign a system-generated default-constraint name); all
    /// other roles render directly from their scalar type.
    /// </summary>
    private string RenderTrackedChangeSystemColumn(
        DbTableName table,
        TrackedChangeSystemColumnInfo systemColumn
    )
    {
        var type = systemColumn.Role switch
        {
            TrackedChangeSystemColumnRole.Id => _dialect.UuidColumnType,
            TrackedChangeSystemColumnRole.ResourceKeyId => _dialect.SmallintColumnType,
            _ => systemColumn.ScalarType is null
                ? _dialect.UuidColumnType
                : _dialect.RenderColumnType(systemColumn.ScalarType),
        };

        if (systemColumn.Role == TrackedChangeSystemColumnRole.CreatedAt)
        {
            return _dialect.RenderColumnDefinitionWithNamedDefault(
                systemColumn.ColumnName,
                type,
                systemColumn.IsNullable,
                ResolveTrackedChangeDefaultName(table, systemColumn.ColumnName),
                _dialect.CurrentTimestampDefaultExpression
            );
        }

        return _dialect.RenderColumnDefinition(systemColumn.ColumnName, type, systemColumn.IsNullable);
    }

    /// <summary>
    /// Resolves the primary-key constraint name for a tracked-change table, applying the dialect
    /// identifier limit.
    /// </summary>
    private string ResolveTrackedChangePrimaryKeyName(DbTableName table)
    {
        return _dialect.Rules.ShortenIdentifier(RelationalNameConventions.TrackedChangePrimaryKeyName(table));
    }

    /// <summary>
    /// Resolves a named default-constraint name (<c>DF_&lt;schema&gt;_&lt;table&gt;_&lt;column&gt;</c>) for a
    /// tracked-change system column, applying the dialect identifier limit. Schema-qualified to stay unique
    /// across the per-project <c>tracked_changes_*</c> schemas, mirroring
    /// <see cref="ResolveTrackedChangePrimaryKeyName"/>.
    /// </summary>
    private string ResolveTrackedChangeDefaultName(DbTableName table, DbColumnName column)
    {
        return _dialect.Rules.ShortenIdentifier(
            RelationalNameConventions.TrackedChangeDefaultName(table, column)
        );
    }

    /// <summary>
    /// Emits a <c>CREATE TABLE IF NOT EXISTS</c> statement including columns, key, and table constraints.
    /// </summary>
    private void EmitCreateTable(SqlWriter writer, DbTableModel table)
    {
        writer.AppendLine(_dialect.CreateTableHeader(table.Table));
        writer.AppendLine("(");

        var definitions = new List<string>();

        foreach (var column in table.Columns)
        {
            definitions.Add(RenderColumnDefinition(table, column));
        }

        var documentCluster = ResolveMssqlDocumentCluster(table);

        if (table.Key.Columns.Count > 0)
        {
            var nonclustered = documentCluster is null ? "" : " NONCLUSTERED";
            definitions.Add(
                $"CONSTRAINT {Quote(ResolvePrimaryKeyConstraintName(table))} PRIMARY KEY{nonclustered} ({FormatColumnList(table.Key.Columns)})"
            );
        }

        foreach (var constraint in table.Constraints)
        {
            var formatted =
                documentCluster is not null && ReferenceEquals(constraint, documentCluster.SiblingOrder)
                    ? $"CONSTRAINT {Quote(documentCluster.SiblingOrder.Name)} UNIQUE CLUSTERED ({FormatColumnList(documentCluster.Columns)})"
                    : FormatConstraint(constraint);
            if (formatted is not null) // Skip null (FK) constraints
            {
                definitions.Add(formatted);
            }
        }

        using (writer.Indent())
        {
            for (var i = 0; i < definitions.Count; i++)
            {
                writer.Append(definitions[i]);

                if (i < definitions.Count - 1)
                {
                    writer.AppendLine(",");
                }
                else
                {
                    writer.AppendLine();
                }
            }
        }

        writer.AppendLine(");");
        writer.AppendLine();
    }

    /// <summary>
    /// The clustered index of a SQL Server child table: the sibling-order constraint, led by the document.
    /// A document's rows are always read together, in this order. Clustered by their own id instead, as the
    /// primary key would have it, every row read by document costs a further lookup in the clustered index.
    /// </summary>
    /// <remarks>
    /// The document id is added in front for a nested collection, whose sibling order is unique per parent
    /// row. A parent row belongs to one document, so the constraint admits the same rows as without it.
    /// </remarks>
    private MssqlDocumentCluster? ResolveMssqlDocumentCluster(DbTableModel table)
    {
        var identity = table.IdentityMetadata;

        if (
            _dialect.Rules.Dialect != SqlDialect.Mssql
            || identity.TableKind is not (DbTableKind.Collection or DbTableKind.ExtensionCollection)
            || identity.RootScopeLocatorColumns.Count == 0
        )
        {
            return null;
        }

        DbColumnName[] siblingOrderColumns =
        [
            .. identity.ImmediateParentScopeLocatorColumns,
            RelationalNameConventions.OrdinalColumnName,
        ];
        var siblingOrder = table
            .Constraints.OfType<TableConstraint.Unique>()
            .FirstOrDefault(unique => unique.Columns.SequenceEqual(siblingOrderColumns));

        return siblingOrder is null
            ? null
            : new MssqlDocumentCluster(
                siblingOrder,
                [.. identity.RootScopeLocatorColumns.Union(siblingOrderColumns)]
            );
    }

    private sealed record MssqlDocumentCluster(
        TableConstraint.Unique SiblingOrder,
        IReadOnlyList<DbColumnName> Columns
    );

    /// <summary>
    /// Renders a column definition based on its storage type.
    /// Stored columns emit a normal column definition; UnifiedAlias columns emit a computed column.
    /// </summary>
    private string RenderColumnDefinition(DbTableModel table, DbColumnModel column)
    {
        var type = ResolveColumnType(column);

        if (column.Storage is ColumnStorage.UnifiedAlias alias)
        {
            // Aliases render no COLLATE text: the computed column inherits the canonical column's collation.
            return _dialect.RenderComputedColumnDefinition(
                column.ColumnName,
                type,
                alias.CanonicalColumn,
                alias.PresenceColumn
            );
        }

        type = ApplyIdentityCollation(type, column.UsesSqlServerIdentityCollation);

        if (TryResolveStampNamedDefault(table, column, out var mirrorConstraintName, out var mirrorDefault))
        {
            return _dialect.RenderColumnDefinitionWithNamedDefault(
                column.ColumnName,
                type,
                column.IsNullable,
                mirrorConstraintName,
                mirrorDefault
            );
        }

        var defaultExpression = ResolveDefaultExpression(table, column);

        return _dialect.RenderColumnDefinition(column.ColumnName, type, column.IsNullable, defaultExpression);
    }

    private string? ResolveDefaultExpression(DbTableModel table, DbColumnModel column)
    {
        return UsesCollectionItemSequenceDefault(table, column)
            ? _dialect.RenderSequenceDefaultExpression(
                DmsTableNames.DmsSchema,
                DmsTableNames.CollectionItemIdSequence
            )
            : null;
    }

    /// <summary>
    /// Resolves the named default constraint for a backend-owned root stamp column:
    /// <c>ContentVersion</c> defaults to a non-null sentinel, and <c>ContentLastModifiedAt</c> and
    /// <c>ContentCreatedAt</c> default to the current UTC timestamp. All use a
    /// <c>DF_&lt;Table&gt;_&lt;Column&gt;</c> constraint name (rendered by SQL Server; ignored by PostgreSQL),
    /// The trigger overwrites these defaults at write time.
    /// </summary>
    private bool TryResolveStampNamedDefault(
        DbTableModel table,
        DbColumnModel column,
        out string constraintName,
        out string defaultExpression
    )
    {
        switch (column.Kind)
        {
            case ColumnKind.MirroredContentVersion:
                constraintName = BuildStampDefaultConstraintName(table, column);
                defaultExpression = "0";
                return true;
            case ColumnKind.AuthoritativeContentLastModifiedAt:
            case ColumnKind.AuthoritativeContentCreatedAt:
                constraintName = BuildStampDefaultConstraintName(table, column);
                defaultExpression = _dialect.CurrentTimestampDefaultExpression;
                return true;
            default:
                constraintName = string.Empty;
                defaultExpression = string.Empty;
                return false;
        }
    }

    /// <summary>
    /// Builds the <c>DF_&lt;Table&gt;_&lt;Column&gt;</c> default constraint name for a backend-owned stamp column, applying
    /// the dialect identifier length limit. Resource-root table names can already sit at the dialect limit
    /// after identifier shortening, so the generated default-constraint name must be shortened too (SQL
    /// Server enforces a 128-character identifier limit on the named <c>CONSTRAINT</c>).
    /// </summary>
    private string BuildStampDefaultConstraintName(DbTableModel table, DbColumnModel column)
    {
        return SqlIdentifierShortening.ApplyDialectLimit(
            $"DF_{table.Table.Name}_{column.ColumnName.Value}",
            $"Default|{table.Table}|{column.ColumnName.Value}",
            _dialect.Rules
        );
    }

    private static bool UsesCollectionItemSequenceDefault(DbTableModel table, DbColumnModel column)
    {
        return column.ColumnName.Equals(RelationalNameConventions.CollectionItemIdColumnName)
            && table.IdentityMetadata.TableKind is DbTableKind.Collection or DbTableKind.ExtensionCollection;
    }

    /// <summary>
    /// Emits idempotent <c>ALTER TABLE ADD CONSTRAINT</c> statements for all foreign keys.
    /// </summary>
    private void EmitForeignKeys(
        SqlWriter writer,
        IReadOnlyList<ConcreteResourceModel> resources,
        IReadOnlyList<AbstractIdentityTableInfo> abstractIdentityTables
    )
    {
        // Emit FKs for concrete resource tables (skip descriptors — they use shared dms.Descriptor)
        foreach (var resource in resources)
        {
            if (resource.StorageKind == ResourceStorageKind.SharedDescriptorTable)
            {
                continue;
            }

            foreach (var table in resource.RelationalModel.TablesInDependencyOrder)
            {
                EmitTableForeignKeys(writer, table);
            }
        }

        // Emit FKs for abstract identity tables (e.g., DocumentId -> dms.Document)
        foreach (var tableInfo in abstractIdentityTables)
        {
            EmitTableForeignKeys(writer, tableInfo.TableModel);
        }
    }

    /// <summary>
    /// Emits foreign key constraints for a single table.
    /// </summary>
    private void EmitTableForeignKeys(SqlWriter writer, DbTableModel table)
    {
        // OrderBy is redundant with RelationalModelOrdering.CanonicalizeTable() constraint
        // ordering but kept as defense-in-depth for the emitter's byte-for-byte guarantee.
        foreach (
            var fk in table
                .Constraints.OfType<TableConstraint.ForeignKey>()
                .OrderBy(fk => fk.Name, StringComparer.Ordinal)
        )
        {
            writer.AppendLine(
                _dialect.AddForeignKeyConstraint(
                    table.Table,
                    fk.Name,
                    fk.Columns,
                    fk.TargetTable,
                    fk.TargetColumns,
                    fk.OnDelete,
                    fk.OnUpdate
                )
            );
            writer.AppendLine();
        }
    }

    /// <summary>
    /// Emits <c>CREATE TABLE IF NOT EXISTS</c> statements for abstract identity tables.
    /// </summary>
    private void EmitAbstractIdentityTables(SqlWriter writer, IReadOnlyList<AbstractIdentityTableInfo> tables)
    {
        foreach (var tableInfo in tables)
        {
            // Reuse existing EmitCreateTable - it already handles all table types
            EmitCreateTable(writer, tableInfo.TableModel);
        }
    }

    /// <summary>
    /// Emits <c>CREATE INDEX IF NOT EXISTS</c> statements for each index in create-order.
    /// PK and UK indexes are skipped because their constraint definitions already create
    /// them; every other kind (FK-support, Explicit, Authorization) is emitted here.
    /// </summary>
    private void EmitIndexes(
        SqlWriter writer,
        IReadOnlyList<DbIndexInfo> indexes,
        IReadOnlyDictionary<DbTableName, DbTableModel> tableModelsByTableName
    )
    {
        foreach (var index in indexes)
        {
            // Skip PK and UK indexes - they are already created by constraint definitions
            if (index.Kind is DbIndexKind.PrimaryKey or DbIndexKind.UniqueConstraint)
            {
                continue;
            }

            if (IsCoveredByMssqlDocumentCluster(index, tableModelsByTableName))
            {
                continue;
            }

            writer.AppendLine(
                _dialect.CreateIndexIfNotExists(
                    index.Table,
                    index.Name.Value,
                    index.KeyColumns,
                    index.IsUnique,
                    index.IncludeColumns
                )
            );
            writer.AppendLine();
        }
    }

    /// <summary>
    /// Whether the index only repeats the leading columns of its table's clustered index.
    /// </summary>
    private bool IsCoveredByMssqlDocumentCluster(
        DbIndexInfo index,
        IReadOnlyDictionary<DbTableName, DbTableModel> tableModelsByTableName
    ) =>
        index is { IsUnique: false, IncludeColumns: null or { Count: 0 } }
        && tableModelsByTableName.TryGetValue(index.Table, out var tableModel)
        && ResolveMssqlDocumentCluster(tableModel) is { } documentCluster
        && index.KeyColumns.Count <= documentCluster.Columns.Count
        && index.KeyColumns.SequenceEqual(documentCluster.Columns.Take(index.KeyColumns.Count));

    /// <summary>
    /// Emits <c>CREATE TRIGGER</c> statements for each trigger in create-order.
    /// </summary>
    private void EmitTriggers(
        SqlWriter writer,
        IReadOnlyList<DbTriggerInfo> triggers,
        IReadOnlyDictionary<DbTableName, DbTableModel> tableModelsByTableName,
        IReadOnlyDictionary<DbTableName, TrackedChangeTableInfo> trackedChangeTablesByName
    )
    {
        // MSSQL requires a batch boundary before the first CREATE OR ALTER TRIGGER.
        // Each trigger emits its own trailing GO, so only the leading GO is needed here.
        if (_dialect.Rules.Dialect == SqlDialect.Mssql && triggers.Count > 0)
        {
            writer.AppendLine("GO");
        }

        foreach (var trigger in triggers)
        {
            // Auth hierarchy triggers use AFTER timing with different scaffolding
            // (RETURN NULL for PG, single-event per trigger).
            if (trigger.Parameters is TriggerKindParameters.AuthHierarchyMaintenance auth)
            {
                if (_dialect.Rules.Dialect == SqlDialect.Pgsql)
                {
                    EmitPgsqlAuthTrigger(writer, trigger, auth);
                }
                else
                {
                    EmitMssqlAuthTrigger(writer, trigger, auth);
                }
                continue;
            }

            // Dispatch by dialect enum rather than pattern abstraction for trigger generation.
            // Adding a new dialect requires updating this site and: EmitDocumentStampingBody,
            // EmitAbstractIdentityBody, FormatNullOrTrueCheck,
            // EmitStringLiteralWithCast, EmitInt16LiteralWithCast.
            if (_dialect.Rules.Dialect == SqlDialect.Pgsql)
            {
                EmitPgsqlTrigger(writer, trigger, tableModelsByTableName, trackedChangeTablesByName);
            }
            else
            {
                EmitMssqlTrigger(writer, trigger, tableModelsByTableName, trackedChangeTablesByName);
            }
        }
    }

    /// <summary>
    /// Emits a PostgreSQL trigger (function + trigger).
    /// Uses DROP TRIGGER IF EXISTS + CREATE TRIGGER per design (not CREATE OR REPLACE TRIGGER).
    /// </summary>
    private void EmitPgsqlTrigger(
        SqlWriter writer,
        DbTriggerInfo trigger,
        IReadOnlyDictionary<DbTableName, DbTableModel> tableModelsByTableName,
        IReadOnlyDictionary<DbTableName, TrackedChangeTableInfo> trackedChangeTablesByName
    )
    {
        var funcName = _dialect.Rules.ShortenIdentifier($"TF_{trigger.Name.Value}");
        var schema = trigger.Table.Schema;

        // Non-root DocumentStamping triggers (child, nested-child, root _ext, and collection-aligned
        // _ext tables) render as statement-level triggers with transition tables so a multi-row DML
        // that touches several rows owned by one root allocates exactly one ChangeVersionSequence
        // value per distinct affected DocumentId (DMS-1208). Root and descriptor stamping stay
        // row-level below because they assign NEW's version and timestamp in place.
        if (trigger.Parameters is TriggerKindParameters.DocumentStamping)
        {
            var stampingTableModel = RequireDocumentStampingTableModel(trigger, tableModelsByTableName);
            var stampingMirrorTarget = RequireStampTargetTable(trigger);
            if (!IsRootDocumentStampingTrigger(trigger, stampingTableModel, stampingMirrorTarget))
            {
                EmitPgsqlNonRootStatementLevelStamping(
                    writer,
                    trigger,
                    stampingTableModel,
                    stampingMirrorTarget,
                    trackedChangeTablesByName
                );
                return;
            }
        }

        // Function: CREATE OR REPLACE is supported and idempotent
        writer.Append("CREATE OR REPLACE FUNCTION ");
        writer.Append(Quote(schema));
        writer.Append(".");
        writer.Append(Quote(funcName));
        writer.AppendLine("()");
        writer.AppendLine("RETURNS TRIGGER AS $func$");
        // Root stamping paths capture the document version to assign NEW's version mirror.
        if (
            trigger.Parameters is TriggerKindParameters.DocumentStamping
            && IsRootDocumentStampingTrigger(
                trigger,
                RequireDocumentStampingTableModel(trigger, tableModelsByTableName),
                RequireStampTargetTable(trigger)
            )
        )
        {
            writer.AppendLine("DECLARE");
            using (writer.Indent())
            {
                writer.AppendLine("_stampedContentVersion bigint;");
                PgsqlDocumentStampMarker.EmitDeclarations(writer);
            }
        }
        writer.AppendLine("BEGIN");
        using (writer.Indent())
        {
            // The DELETE branch bumps ContentVersion via OLD and, for triggers with a
            // ChangeTracking attachment, inserts the tracked-change tombstone (DMS-1179).
            // On DELETE there is no NEW row, so it returns OLD and skips the normal body.
            TrackedChangeInsertPlan? trackedChangePlan = null;
            if (trigger.Parameters is TriggerKindParameters.DocumentStamping)
            {
                if (trigger.KeyColumns.Count != 1)
                {
                    throw new InvalidOperationException(
                        $"DocumentStamping trigger '{trigger.Name.Value}' requires exactly one key column in the PgSQL path, but has {trigger.KeyColumns.Count}."
                    );
                }

                var deleteKeyColumn = trigger.KeyColumns[0];
                var tableModel = RequireDocumentStampingTableModel(trigger, tableModelsByTableName);
                var mirrorStampTargetTable = RequireStampTargetTable(trigger);
                var isRootDocumentStampingTrigger = IsRootDocumentStampingTrigger(
                    trigger,
                    tableModel,
                    mirrorStampTargetTable
                );
                // Built once per trigger and shared by the DELETE-branch tombstone below and
                // the UPDATE-path body (EmitPgsqlDocumentStampingBody). Built unconditionally
                // so attachment inconsistencies throw even when neither branch emits.
                trackedChangePlan = TryBuildTrackedChangePlan(trigger, tableModel, trackedChangeTablesByName);

                // A row the write path adds to a document it creates has its stamps already.
                writer.AppendLine(
                    $"IF TG_OP = 'INSERT' AND {PgsqlWriterStampMarker.CoversNewRowSql(Quote(deleteKeyColumn))} THEN"
                );
                using (writer.Indent())
                {
                    writer.AppendLine("RETURN NEW;");
                }
                writer.AppendLine("END IF;");

                writer.AppendLine("IF TG_OP = 'DELETE' THEN");
                using (writer.Indent())
                {
                    EmitPgsqlDocumentContentStampUpdate(
                        writer,
                        Quote(DmsTableNames.Document),
                        FormatSequenceName(),
                        deleteKeyColumn,
                        mirrorStampTargetTable,
                        "OLD",
                        assignToNewMirrorColumns: false,
                        updateMirrorTable: !isRootDocumentStampingTrigger
                    );
                    if (trackedChangePlan is not null)
                    {
                        TrackedChangeTriggerBodyEmitter.EmitPgsqlTombstoneInsert(
                            writer,
                            _dialect,
                            trackedChangePlan,
                            deleteKeyColumn
                        );
                    }
                    writer.AppendLine("RETURN OLD;");
                }
                writer.AppendLine("END IF;");
            }

            EmitTriggerBody(
                writer,
                trigger,
                tableModelsByTableName,
                trackedChangeTablesByName,
                trackedChangePlan
            );
            writer.AppendLine("RETURN NEW;");
        }
        writer.AppendLine("END;");
        writer.AppendLine("$func$ LANGUAGE plpgsql;");
        writer.AppendLine();

        // Trigger: Use DROP + CREATE pattern per design (ddl-generation.md:260-262)
        // PostgreSQL's CREATE OR REPLACE TRIGGER is not available in all versions,
        // so we use the idempotent DROP IF EXISTS + CREATE pattern.
        writer.AppendLine(_dialect.DropTriggerIfExists(trigger.Table, trigger.Name.Value));
        writer.Append("CREATE TRIGGER ");
        writer.AppendLine(Quote(trigger.Name));

        // DELETE is part of the trigger event list because the DELETE branch stamps
        // ContentVersion and emits tracked-change tombstones (DMS-1179).
        var pgsqlTriggerEvent = trigger.Parameters switch
        {
            TriggerKindParameters.DocumentStamping => "BEFORE INSERT OR UPDATE OR DELETE ON ",
            _ => "BEFORE INSERT OR UPDATE ON ",
        };
        writer.Append(pgsqlTriggerEvent);
        writer.AppendLine(Quote(trigger.Table));
        writer.AppendLine("FOR EACH ROW");
        writer.Append("EXECUTE FUNCTION ");
        writer.Append(Quote(schema));
        writer.Append(".");
        writer.Append(Quote(funcName));
        writer.AppendLine("();");
        writer.AppendLine();
    }

    /// <summary>
    /// Emits the statement-level PostgreSQL DocumentStamping rendering for a non-root stamping
    /// trigger (child, nested-child, root <c>_ext</c>, or collection-aligned <c>_ext</c> table).
    /// PostgreSQL forbids transition tables on a trigger that fires on more than one event, so the
    /// single combined row-level trigger is replaced by three event-specific functions and triggers
    /// (INSERT / UPDATE / DELETE), each using <c>REFERENCING ... FOR EACH STATEMENT</c>. Every event
    /// builds a deduplicated affected-root workset and stamps <c>dms.Document</c> once per distinct
    /// owning <c>DocumentId</c>, then copies the version and stamps the owning root's timestamp — matching
    /// the SQL Server statement-level shape (DMS-1208).
    /// </summary>
    private void EmitPgsqlNonRootStatementLevelStamping(
        SqlWriter writer,
        DbTriggerInfo trigger,
        DbTableModel tableModel,
        DbTableName mirrorStampTargetTable,
        IReadOnlyDictionary<DbTableName, TrackedChangeTableInfo> trackedChangeTablesByName
    )
    {
        if (trigger.KeyColumns.Count != 1)
        {
            throw new InvalidOperationException(
                $"DocumentStamping trigger '{trigger.Name.Value}' requires exactly one key column in the PgSQL path, but has {trigger.KeyColumns.Count}."
            );
        }

        // Validate tracked-change attachment consistency even though non-root stamping never emits
        // tombstones or key-changes: a non-root trigger must not carry a ChangeTracking attachment.
        // Mirrors the unconditional build on the MSSQL and root paths so inconsistencies still throw.
        _ = TryBuildTrackedChangePlan(trigger, tableModel, trackedChangeTablesByName);

        var schema = trigger.Table.Schema;
        var documentTable = Quote(DmsTableNames.Document);
        var sequenceName = FormatSequenceName();
        var keyColumn = trigger.KeyColumns[0];
        var tableKeyColumns = GetKeyColumnsForDocumentStamping(tableModel, trigger.Name.Value);
        var storedColumns = GetStoredColumnsForDocumentStamping(tableModel, trigger.Name.Value);

        // INSERT: every inserted row is a representation change, so the workset is the distinct set
        // of owning roots drawn from the new-row images.
        EmitPgsqlNonRootStampFunction(
            writer,
            schema,
            PerEventStampFunctionName(trigger, "ins"),
            documentTable,
            sequenceName,
            mirrorStampTargetTable,
            keyColumn,
            ["newtab"],
            () => EmitPgsqlAffectedFromSingleTransitionTable(writer, "newtab", keyColumn)
        );

        // UPDATE: correlate old/new images by the table's stable primary key and keep only rows whose
        // stored values changed; the UNION contributes both the new and old owning root so a locator
        // change stamps each side once.
        EmitPgsqlNonRootStampFunction(
            writer,
            schema,
            PerEventStampFunctionName(trigger, "upd"),
            documentTable,
            sequenceName,
            mirrorStampTargetTable,
            keyColumn,
            ["newtab", "oldtab"],
            () =>
                EmitPgsqlAffectedFromUpdateTransitionTables(writer, keyColumn, tableKeyColumns, storedColumns)
        );

        // DELETE: the workset is the distinct set of owning roots drawn from the old-row images. The
        // root-existence guard inside the shared body keeps cascaded child/_ext deletes from advancing
        // the watermark past the owning root's tombstone.
        EmitPgsqlNonRootStampFunction(
            writer,
            schema,
            PerEventStampFunctionName(trigger, "del"),
            documentTable,
            sequenceName,
            mirrorStampTargetTable,
            keyColumn,
            ["oldtab"],
            () => EmitPgsqlAffectedFromSingleTransitionTable(writer, "oldtab", keyColumn)
        );

        // Replace the legacy combined row-level trigger and (re)create the three event-specific
        // statement-level triggers. The legacy DROP is emitted once, ahead of the INSERT trigger.
        EmitPgsqlNonRootStampTrigger(
            writer,
            trigger,
            schema,
            "ins",
            "AFTER INSERT",
            "REFERENCING NEW TABLE AS newtab",
            dropLegacyCombined: true
        );
        EmitPgsqlNonRootStampTrigger(
            writer,
            trigger,
            schema,
            "upd",
            "AFTER UPDATE",
            "REFERENCING OLD TABLE AS oldtab NEW TABLE AS newtab",
            dropLegacyCombined: false
        );
        EmitPgsqlNonRootStampTrigger(
            writer,
            trigger,
            schema,
            "del",
            "AFTER DELETE",
            "REFERENCING OLD TABLE AS oldtab",
            dropLegacyCombined: false
        );
    }

    /// <summary>
    /// Emits one non-root statement-level stamping function. The <paramref name="emitAffectedRows"/>
    /// callback renders the event-specific <c>affected</c> workset (the distinct owning
    /// <c>DocumentId</c> set); the shared tail stamps <c>dms.Document</c> once per affected row under
    /// a root-existence guard, then copies its version and stamps the owning root's timestamp.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The function for added rows first leaves when they all belong to the document the write path creates
    /// (<see cref="PgsqlWriterStampMarker"/>), which has its stamps already.
    /// </para>
    /// <para>
    /// Every function checks the transaction-local single-document stamp marker
    /// (<see cref="PgsqlDocumentStampMarker"/>). When every row of the firing's transition tables
    /// belongs to the marker document and <c>dms.Document</c> still carries the marker version, the
    /// document was already stamped in this transaction and the firing returns immediately. Otherwise a
    /// single-document workset is stamped by keyed statements of its own, which also record the marker;
    /// a multi-document workset keeps the set-based CTE and records no marker.
    /// </para>
    /// <para>
    /// The single-document branch is there for speed, not for statement order. PostgreSQL plans the
    /// set-based statement again on every execution, because it joins the array of document ids, while
    /// the keyed statements reuse a cached plan: measured for DMS-1723, a stamp through the set-based
    /// statement took about three times as long. The marker may be recorded before or after the root
    /// mirror update: that update fires the root trigger, whose no-op check returns before the marker
    /// is read.
    /// </para>
    /// </remarks>
    private void EmitPgsqlNonRootStampFunction(
        SqlWriter writer,
        DbSchemaName schema,
        string funcName,
        string documentTable,
        string sequenceName,
        DbTableName mirrorStampTargetTable,
        DbColumnName keyColumn,
        IReadOnlyList<string> transitionTables,
        Action emitAffectedRows
    )
    {
        var quotedDocumentId = Quote(DocumentIdColumn);
        var quotedContentVersion = Quote(ContentVersionColumn);
        var quotedMirrorTarget = Quote(mirrorStampTargetTable);

        writer.Append("CREATE OR REPLACE FUNCTION ");
        writer.Append(Quote(schema));
        writer.Append(".");
        writer.Append(Quote(funcName));
        writer.AppendLine("()");
        writer.AppendLine("RETURNS TRIGGER AS $func$");
        writer.AppendLine("DECLARE");
        using (writer.Indent())
        {
            PgsqlDocumentStampMarker.EmitDeclarations(writer);
            writer.AppendLine("_affectedDocumentIds bigint[];");
            writer.AppendLine("_stampedContentVersion bigint;");
        }
        writer.AppendLine("BEGIN");
        using (writer.Indent())
        {
            if (transitionTables is ["newtab"])
            {
                writer.AppendLine(
                    $"IF {PgsqlWriterStampMarker.CoversNewRowsSql(Quote(keyColumn), "newtab")} THEN"
                );
                using (writer.Indent())
                {
                    writer.AppendLine("RETURN NULL;");
                }
                writer.AppendLine("END IF;");
            }

            // Marker early exit: the current transaction recorded the marker, every row image belongs
            // to the marker document, and dms.Document still carries the marker version.
            PgsqlDocumentStampMarker.EmitRead(writer);
            writer.Append("IF ");
            writer.Append(PgsqlDocumentStampMarker.DocumentIdVariable);
            writer.AppendLine(" IS NOT NULL");
            using (writer.Indent())
            {
                foreach (var transitionTable in transitionTables)
                {
                    writer.Append("AND NOT EXISTS (SELECT 1 FROM ");
                    writer.Append(transitionTable);
                    writer.Append(" t WHERE t.");
                    writer.Append(Quote(keyColumn));
                    writer.Append(" IS DISTINCT FROM ");
                    writer.Append(PgsqlDocumentStampMarker.DocumentIdVariable);
                    writer.AppendLine(")");
                }
                writer.Append("AND ");
                PgsqlDocumentStampMarker.AppendVerified(writer, documentTable);
                writer.AppendLine(" THEN");
                writer.AppendLine("RETURN NULL;");
            }
            writer.AppendLine("END IF;");

            writer.Append("SELECT array_agg(a.");
            writer.Append(quotedDocumentId);
            writer.AppendLine(") INTO _affectedDocumentIds");
            writer.AppendLine("FROM (");
            using (writer.Indent())
            {
                emitAffectedRows();
            }
            writer.AppendLine(") a;");
            writer.AppendLine("IF _affectedDocumentIds IS NULL THEN");
            using (writer.Indent())
            {
                writer.AppendLine("RETURN NULL;");
            }
            writer.AppendLine("END IF;");

            // Single-document workset: stamp, record the marker, then write the root mirror.
            writer.AppendLine("IF cardinality(_affectedDocumentIds) = 1 THEN");
            using (writer.Indent())
            {
                writer.Append("UPDATE ");
                writer.Append(documentTable);
                writer.AppendLine(" d");
                writer.Append("SET ");
                writer.Append(quotedContentVersion);
                writer.Append(" = nextval('");
                writer.Append(sequenceName);
                writer.AppendLine("')");
                writer.Append("WHERE d.");
                writer.Append(quotedDocumentId);
                writer.AppendLine(" = _affectedDocumentIds[1]");
                // Root-existence guard (see the multi-document statement below).
                writer.Append("AND EXISTS (SELECT 1 FROM ");
                writer.Append(quotedMirrorTarget);
                writer.Append(" r WHERE r.");
                writer.Append(quotedDocumentId);
                writer.AppendLine(" = _affectedDocumentIds[1])");
                writer.Append("RETURNING d.");
                writer.Append(quotedContentVersion);
                writer.AppendLine(" INTO _stampedContentVersion;");
                writer.AppendLine("IF FOUND THEN");
                using (writer.Indent())
                {
                    PgsqlDocumentStampMarker.EmitSet(
                        writer,
                        "_affectedDocumentIds[1]",
                        "_stampedContentVersion"
                    );
                    writer.Append("UPDATE ");
                    writer.Append(quotedMirrorTarget);
                    writer.AppendLine(" r");
                    writer.Append("SET ");
                    writer.Append(quotedContentVersion);
                    writer.Append(" = _stampedContentVersion, ");
                    writer.Append(Quote(ContentLastModifiedAtColumn));
                    writer.AppendLine(" = now()");
                    writer.Append("WHERE r.");
                    writer.Append(quotedDocumentId);
                    writer.AppendLine(" = _affectedDocumentIds[1];");
                }
                writer.AppendLine("END IF;");
                writer.AppendLine("RETURN NULL;");
            }
            writer.AppendLine("END IF;");

            // Multi-document workset: set-based stamp, no marker.
            writer.AppendLine("WITH stamped AS (");
            using (writer.Indent())
            {
                writer.Append("UPDATE ");
                writer.Append(documentTable);
                writer.AppendLine(" d");
                writer.Append("SET ");
                writer.Append(quotedContentVersion);
                writer.Append(" = nextval('");
                writer.Append(sequenceName);
                writer.AppendLine("')");
                writer.Append("FROM unnest(_affectedDocumentIds) AS a(");
                writer.Append(quotedDocumentId);
                writer.AppendLine(")");
                writer.Append("WHERE d.");
                writer.Append(quotedDocumentId);
                writer.Append(" = a.");
                writer.AppendLine(quotedDocumentId);
                // Root-existence guard: during a cascaded root delete the owning root row is already
                // gone, so this skips the stamp and the child/_ext cascade cannot advance the visible
                // watermark past the root tombstone.
                writer.Append("AND EXISTS (SELECT 1 FROM ");
                writer.Append(quotedMirrorTarget);
                writer.Append(" r WHERE r.");
                writer.Append(quotedDocumentId);
                writer.Append(" = a.");
                writer.Append(quotedDocumentId);
                writer.AppendLine(")");
                writer.Append("RETURNING d.");
                writer.Append(quotedDocumentId);
                writer.Append(", d.");
                writer.Append(quotedContentVersion);
                writer.AppendLine();
            }
            writer.AppendLine(")");
            writer.Append("UPDATE ");
            writer.Append(quotedMirrorTarget);
            writer.AppendLine(" r");
            writer.Append("SET ");
            writer.Append(quotedContentVersion);
            writer.Append(" = stamped.");
            writer.Append(quotedContentVersion);
            writer.Append(", ");
            writer.Append(Quote(ContentLastModifiedAtColumn));
            writer.AppendLine(" = now()");
            writer.AppendLine("FROM stamped");
            writer.Append("WHERE r.");
            writer.Append(quotedDocumentId);
            writer.Append(" = stamped.");
            writer.Append(quotedDocumentId);
            writer.AppendLine(";");
            writer.AppendLine("RETURN NULL;");
        }
        writer.AppendLine("END;");
        writer.AppendLine("$func$ LANGUAGE plpgsql;");
        writer.AppendLine();
    }

    /// <summary>
    /// Emits the <c>affected</c> workset for the INSERT or DELETE statement-level stamping function:
    /// the distinct set of owning root <c>DocumentId</c> values drawn from a single transition table
    /// (<c>newtab</c> for INSERT, <c>oldtab</c> for DELETE).
    /// </summary>
    private void EmitPgsqlAffectedFromSingleTransitionTable(
        SqlWriter writer,
        string transitionTable,
        DbColumnName keyColumn
    )
    {
        writer.Append("SELECT DISTINCT ");
        writer.Append(transitionTable);
        writer.Append(".");
        writer.Append(Quote(keyColumn));
        writer.Append(" AS ");
        writer.AppendLine(Quote(DocumentIdColumn));
        writer.Append("FROM ");
        writer.AppendLine(transitionTable);
    }

    /// <summary>
    /// Emits the <c>affected</c> workset for the UPDATE statement-level stamping function. Correlates
    /// the new-image (<c>newtab</c>) and old-image (<c>oldtab</c>) rows by the table's stable primary
    /// key, filters to rows whose stored values changed (null-safe), and UNION-dedupes the new and old
    /// owning roots so a locator change stamps both the source and target document once. Mirrors the
    /// changed-documents query of the SQL Server trigger.
    /// </summary>
    private void EmitPgsqlAffectedFromUpdateTransitionTables(
        SqlWriter writer,
        DbColumnName keyColumn,
        IReadOnlyList<DbColumnName> tableKeyColumns,
        IReadOnlyList<DbColumnName> storedColumns
    )
    {
        var quotedKeyColumn = Quote(keyColumn);
        var quotedDocumentId = Quote(DocumentIdColumn);
        var quotedProbeColumn = Quote(tableKeyColumns[0]);

        // New-image arm: rows present in newtab whose stored values changed (or new-only rows under a
        // primary-key change) contribute the new owning root.
        writer.Append("SELECT n.");
        writer.Append(quotedKeyColumn);
        writer.Append(" AS ");
        writer.AppendLine(quotedDocumentId);
        writer.AppendLine("FROM newtab n");
        writer.Append("LEFT JOIN oldtab o ON ");
        EmitPgsqlJoinConjunction(writer, "o", "n", tableKeyColumns);
        writer.AppendLine();
        writer.Append("WHERE o.");
        writer.Append(quotedProbeColumn);
        writer.Append(" IS NULL OR ");
        EmitPgsqlValueDiffDisjunction(writer, storedColumns, "n", "o");
        writer.AppendLine();
        writer.AppendLine("UNION");
        // Old-image arm: contributes the old owning root, covering locator changes and old-only rows.
        writer.Append("SELECT o.");
        writer.Append(quotedKeyColumn);
        writer.Append(" AS ");
        writer.AppendLine(quotedDocumentId);
        writer.AppendLine("FROM oldtab o");
        writer.Append("LEFT JOIN newtab n ON ");
        EmitPgsqlJoinConjunction(writer, "n", "o", tableKeyColumns);
        writer.AppendLine();
        writer.Append("WHERE n.");
        writer.Append(quotedProbeColumn);
        writer.Append(" IS NULL OR ");
        EmitPgsqlValueDiffDisjunction(writer, storedColumns, "n", "o");
        writer.AppendLine();
    }

    /// <summary>
    /// Emits the DROP + CREATE for one event-specific non-root statement-level stamping trigger.
    /// The legacy combined row-level trigger is dropped once (ahead of the INSERT trigger) so
    /// regeneration idempotently replaces it.
    /// </summary>
    private void EmitPgsqlNonRootStampTrigger(
        SqlWriter writer,
        DbTriggerInfo trigger,
        DbSchemaName schema,
        string suffix,
        string triggerEvent,
        string referencingClause,
        bool dropLegacyCombined
    )
    {
        var triggerName = PerEventStampTriggerName(trigger, suffix);
        var funcName = PerEventStampFunctionName(trigger, suffix);

        if (dropLegacyCombined)
        {
            writer.AppendLine(_dialect.DropTriggerIfExists(trigger.Table, trigger.Name.Value));
        }
        writer.AppendLine(_dialect.DropTriggerIfExists(trigger.Table, triggerName));
        writer.Append("CREATE TRIGGER ");
        writer.AppendLine(Quote(triggerName));
        writer.Append(triggerEvent);
        writer.Append(" ON ");
        writer.AppendLine(Quote(trigger.Table));
        writer.AppendLine(referencingClause);
        writer.AppendLine("FOR EACH STATEMENT");
        writer.Append("EXECUTE FUNCTION ");
        writer.Append(Quote(schema));
        writer.Append(".");
        writer.Append(Quote(funcName));
        writer.AppendLine("();");
        writer.AppendLine();
    }

    /// <summary>
    /// Resolves the deterministic event-specific trigger name (<c>&lt;triggerName&gt;_&lt;suffix&gt;</c>),
    /// applying the dialect identifier-length limit.
    /// </summary>
    private string PerEventStampTriggerName(DbTriggerInfo trigger, string suffix) =>
        _dialect.Rules.ShortenIdentifier($"{trigger.Name.Value}_{suffix}");

    /// <summary>
    /// Resolves the deterministic event-specific trigger-function name
    /// (<c>TF_&lt;triggerName&gt;_&lt;suffix&gt;</c>), applying the dialect identifier-length limit.
    /// </summary>
    private string PerEventStampFunctionName(DbTriggerInfo trigger, string suffix) =>
        _dialect.Rules.ShortenIdentifier($"TF_{trigger.Name.Value}_{suffix}");

    /// <summary>
    /// Emits a SQL Server trigger.
    /// </summary>
    private void EmitMssqlTrigger(
        SqlWriter writer,
        DbTriggerInfo trigger,
        IReadOnlyDictionary<DbTableName, DbTableModel> tableModelsByTableName,
        IReadOnlyDictionary<DbTableName, TrackedChangeTableInfo> trackedChangeTablesByName
    )
    {
        writer.Append("CREATE OR ALTER TRIGGER ");
        writer.Append(Quote(trigger.Table.Schema));
        writer.Append(".");
        writer.AppendLine(Quote(trigger.Name));
        writer.Append("ON ");
        writer.AppendLine(Quote(trigger.Table));
        var mssqlTriggerEvent = trigger.Parameters switch
        {
            TriggerKindParameters.DocumentStamping => "AFTER INSERT, UPDATE, DELETE",
            _ => "AFTER INSERT, UPDATE",
        };
        writer.AppendLine(mssqlTriggerEvent);
        writer.AppendLine("AS");
        writer.AppendLine("BEGIN");
        using (writer.Indent())
        {
            writer.AppendLine("SET NOCOUNT ON;");
            // SQL Server emits DELETE tombstones inside EmitMssqlDocumentStampingBody, where
            // the tracked-change plan is built. PostgreSQL prebuilds it in the function
            // wrapper because the PostgreSQL DELETE branch is emitted there.
            EmitTriggerBody(writer, trigger, tableModelsByTableName, trackedChangeTablesByName, null);
        }
        writer.AppendLine("END;");
        // Close the batch so that the next trigger (or any subsequent DDL/DML
        // concatenated after the relational model DDL) starts in a fresh batch.
        writer.AppendLine("GO");
        writer.AppendLine();
    }

    /// <summary>
    /// Emits a PostgreSQL auth hierarchy trigger (AFTER, row-level, RETURN NULL).
    /// </summary>
    private void EmitPgsqlAuthTrigger(
        SqlWriter writer,
        DbTriggerInfo trigger,
        TriggerKindParameters.AuthHierarchyMaintenance auth
    )
    {
        var schema = trigger.Table.Schema;
        var funcName = _dialect.Rules.ShortenIdentifier($"TF_{trigger.Name.Value}");
        var triggerEvent = auth.TriggerEvent switch
        {
            AuthHierarchyTriggerEvent.Insert => "INSERT",
            AuthHierarchyTriggerEvent.Update => "UPDATE",
            AuthHierarchyTriggerEvent.Delete => "DELETE",
            _ => throw new ArgumentOutOfRangeException(
                nameof(auth),
                auth.TriggerEvent,
                "Unsupported auth hierarchy trigger event."
            ),
        };

        // Trigger function
        writer.Append("CREATE OR REPLACE FUNCTION ");
        writer.Append(Quote(schema));
        writer.Append(".");
        writer.Append(Quote(funcName));
        writer.AppendLine("()");
        writer.AppendLine("RETURNS TRIGGER AS $$");
        writer.AppendLine("BEGIN");
        using (writer.Indent())
        {
            AuthTriggerBodyEmitter.EmitBody(writer, _dialect, auth.Entity, auth.TriggerEvent);
            writer.AppendLine("RETURN NULL;");
        }
        writer.AppendLine("END;");
        writer.AppendLine("$$ LANGUAGE plpgsql;");
        writer.AppendLine();

        // Drop + Create trigger
        writer.AppendLine(_dialect.DropTriggerIfExists(trigger.Table, trigger.Name.Value));
        writer.Append("CREATE TRIGGER ");
        writer.AppendLine(Quote(trigger.Name));
        using (writer.Indent())
        {
            writer.Append($"AFTER {triggerEvent} ON ");
            writer.AppendLine(Quote(trigger.Table));
            writer.AppendLine("FOR EACH ROW");
            writer.Append("EXECUTE FUNCTION ");
            writer.Append(Quote(schema));
            writer.Append(".");
            writer.Append(Quote(funcName));
            writer.AppendLine("();");
        }
        writer.AppendLine();
    }

    /// <summary>
    /// Emits a SQL Server auth hierarchy trigger (AFTER, single-event).
    /// </summary>
    private void EmitMssqlAuthTrigger(
        SqlWriter writer,
        DbTriggerInfo trigger,
        TriggerKindParameters.AuthHierarchyMaintenance auth
    )
    {
        var schema = trigger.Table.Schema;
        var triggerEvent = auth.TriggerEvent switch
        {
            AuthHierarchyTriggerEvent.Insert => "INSERT",
            AuthHierarchyTriggerEvent.Update => "UPDATE",
            AuthHierarchyTriggerEvent.Delete => "DELETE",
            _ => throw new ArgumentOutOfRangeException(
                nameof(auth),
                auth.TriggerEvent,
                "Unsupported auth hierarchy trigger event."
            ),
        };

        writer.Append("CREATE OR ALTER TRIGGER ");
        writer.Append(Quote(schema));
        writer.Append(".");
        writer.AppendLine(Quote(trigger.Name));
        writer.Append("ON ");
        writer.AppendLine(Quote(trigger.Table));
        writer.AppendLine($"AFTER {triggerEvent}");
        writer.AppendLine("AS");
        writer.AppendLine("BEGIN");
        using (writer.Indent())
        {
            writer.AppendLine("SET NOCOUNT ON;");
            AuthTriggerBodyEmitter.EmitBody(writer, _dialect, auth.Entity, auth.TriggerEvent);
        }
        writer.AppendLine("END;");
        // Close the batch so that the next trigger (or any subsequent DDL/DML
        // concatenated after the relational model DDL) starts in a fresh batch.
        writer.AppendLine("GO");
        writer.AppendLine();
    }

    /// <summary>
    /// Emits the trigger body logic based on trigger kind.
    /// The <paramref name="pgsqlTrackedChangePlan"/> is the prebuilt PG tracked-change plan;
    /// it is only meaningful on the PostgreSQL document-stamping path and is null for MSSQL callers.
    /// </summary>
    private void EmitTriggerBody(
        SqlWriter writer,
        DbTriggerInfo trigger,
        IReadOnlyDictionary<DbTableName, DbTableModel> tableModelsByTableName,
        IReadOnlyDictionary<DbTableName, TrackedChangeTableInfo> trackedChangeTablesByName,
        TrackedChangeInsertPlan? pgsqlTrackedChangePlan
    )
    {
        switch (trigger.Parameters)
        {
            case TriggerKindParameters.DocumentStamping:
                var tableModel = RequireDocumentStampingTableModel(trigger, tableModelsByTableName);
                EmitDocumentStampingBody(
                    writer,
                    trigger,
                    tableModel,
                    trackedChangeTablesByName,
                    pgsqlTrackedChangePlan
                );
                break;
            case TriggerKindParameters.AbstractIdentityMaintenance abstractId:
                if (!tableModelsByTableName.TryGetValue(trigger.Table, out var abstractIdTableModel))
                {
                    throw new InvalidOperationException(
                        $"AbstractIdentityMaintenance trigger '{trigger.Name.Value}' requires a table model for "
                            + $"'{trigger.Table.Schema.Value}.{trigger.Table.Name}', but none was found."
                    );
                }
                EmitAbstractIdentityBody(writer, trigger, abstractIdTableModel, abstractId);
                break;
            case TriggerKindParameters.AuthHierarchyMaintenance:
                // Auth triggers are handled by dedicated scaffolding methods
                // (EmitPgsqlAuthTrigger / EmitMssqlAuthTrigger), not this switch.
                throw new InvalidOperationException(
                    $"Auth hierarchy trigger '{trigger.Name.Value}' should not reach EmitTriggerBody."
                );
            default:
                throw new ArgumentOutOfRangeException(
                    nameof(trigger),
                    trigger.Parameters,
                    "Unsupported trigger kind parameters type."
                );
        }
    }

    /// <summary>
    /// Emits the document stamping trigger body: INSERT/UPDATE representation stamping,
    /// and, for triggers with a ChangeTracking attachment, tracked-change tombstones on DELETE and
    /// key changes on UPDATE (DMS-1179).
    /// </summary>
    private void EmitDocumentStampingBody(
        SqlWriter writer,
        DbTriggerInfo trigger,
        DbTableModel tableModel,
        IReadOnlyDictionary<DbTableName, TrackedChangeTableInfo> trackedChangeTablesByName,
        TrackedChangeInsertPlan? pgsqlTrackedChangePlan
    )
    {
        if (trigger.KeyColumns.Count != 1)
        {
            throw new InvalidOperationException(
                $"DocumentStamping trigger '{trigger.Name.Value}' requires exactly one key column, but has {trigger.KeyColumns.Count}."
            );
        }

        var documentTable = Quote(DmsTableNames.Document);
        var sequenceName = FormatSequenceName();
        var keyColumn = trigger.KeyColumns[0];
        var mirrorStampTargetTable = RequireStampTargetTable(trigger);

        if (_dialect.Rules.Dialect == SqlDialect.Pgsql)
        {
            EmitPgsqlDocumentStampingBody(
                writer,
                trigger,
                tableModel,
                documentTable,
                sequenceName,
                keyColumn,
                mirrorStampTargetTable,
                pgsqlTrackedChangePlan
            );
        }
        else
        {
            EmitMssqlDocumentStampingBody(
                writer,
                trigger,
                tableModel,
                keyColumn,
                mirrorStampTargetTable,
                trackedChangeTablesByName
            );
        }
    }

    /// <summary>
    /// Resolves the tracked-change insert plan for a <see cref="TriggerKindParameters.DocumentStamping"/>
    /// trigger that carries a <see cref="TrackedChangeAttachment"/>, or returns <c>null</c> when the
    /// trigger is not a stamping trigger or has no attachment. Validation runs for every attached
    /// trigger regardless of which body branches are ultimately emitted.
    /// </summary>
    /// <param name="trigger">The trigger whose parameters may carry a tracked-change attachment.</param>
    /// <param name="tableModel">The live source table model used to resolve value column sources.</param>
    /// <param name="trackedChangeTablesByName">The tracked-change inventory keyed by table name.</param>
    /// <returns>The resolved insert plan, or <c>null</c> when the trigger is unattached.</returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the attachment references a table absent from the tracked-change inventory; when the
    /// tracked table is <see cref="TrackedChangeTableKind.Resource"/> but the trigger has no identity
    /// projection columns (key-change detection would be impossible); or when
    /// <see cref="TrackedChangeTriggerBodyEmitter.BuildPlan"/> finds an inventory inconsistency.
    /// </exception>
    private static TrackedChangeInsertPlan? TryBuildTrackedChangePlan(
        DbTriggerInfo trigger,
        DbTableModel tableModel,
        IReadOnlyDictionary<DbTableName, TrackedChangeTableInfo> trackedChangeTablesByName
    )
    {
        if (
            trigger.Parameters
            is not TriggerKindParameters.DocumentStamping { ChangeTracking: { } attachment }
        )
        {
            return null;
        }

        if (!trackedChangeTablesByName.TryGetValue(attachment.TrackedChangeTable, out var tableInfo))
        {
            throw new InvalidOperationException(
                $"DocumentStamping trigger '{trigger.Name.Value}' references tracked-change table "
                    + $"'{attachment.TrackedChangeTable.Schema.Value}.{attachment.TrackedChangeTable.Name}', "
                    + "but no such table exists in the tracked-change inventory."
            );
        }

        if (tableInfo.Kind == TrackedChangeTableKind.Resource && trigger.IdentityProjectionColumns.Count == 0)
        {
            throw new InvalidOperationException(
                $"DocumentStamping trigger '{trigger.Name.Value}' is attached to Resource-kind "
                    + $"tracked-change table '{tableInfo.Table.Schema.Value}.{tableInfo.Table.Name}' "
                    + "but has empty IdentityProjectionColumns; key-change detection requires a "
                    + "non-empty identity workset."
            );
        }

        var mirrorTarget = RequireStampTargetTable(trigger);
        if (!IsRootDocumentStampingTrigger(trigger, tableModel, mirrorTarget))
        {
            throw new InvalidOperationException(
                $"DocumentStamping trigger '{trigger.Name.Value}' is attached to tracked-change table "
                    + $"'{attachment.TrackedChangeTable.Schema.Value}.{attachment.TrackedChangeTable.Name}' "
                    + "but is not a root document-stamping trigger; only root triggers may carry a "
                    + "tracked-change attachment."
            );
        }

        return TrackedChangeTriggerBodyEmitter.BuildPlan(tableInfo, tableModel);
    }

    private static DbTableName RequireStampTargetTable(DbTriggerInfo trigger)
    {
        if (trigger.StampTargetTable is not { } mirrorStampTargetTable)
        {
            throw new InvalidOperationException(
                $"DocumentStamping trigger '{trigger.Name.Value}' requires a non-null StampTargetTable."
            );
        }

        return mirrorStampTargetTable;
    }

    private static DbTableModel RequireDocumentStampingTableModel(
        DbTriggerInfo trigger,
        IReadOnlyDictionary<DbTableName, DbTableModel> tableModelsByTableName
    )
    {
        if (tableModelsByTableName.TryGetValue(trigger.Table, out var tableModel))
        {
            return tableModel;
        }

        throw new InvalidOperationException(
            $"DocumentStamping trigger '{trigger.Name.Value}' requires a table model for '{trigger.Table.Schema.Value}.{trigger.Table.Name}', but none was found."
        );
    }

    private static bool IsRootDocumentStampingTrigger(
        DbTriggerInfo trigger,
        DbTableModel tableModel,
        DbTableName mirrorStampTargetTable
    )
    {
        var tableKindIdentifiesRoot = tableModel.IdentityMetadata.TableKind == DbTableKind.Root;
        var mirrorTargetIdentifiesRoot = trigger.Table.Equals(mirrorStampTargetTable);

        if (tableModel.IdentityMetadata.TableKind == DbTableKind.Unspecified)
        {
            return mirrorTargetIdentifiesRoot;
        }

        if (tableKindIdentifiesRoot != mirrorTargetIdentifiesRoot)
        {
            throw new InvalidOperationException(
                $"DocumentStamping trigger '{trigger.Name.Value}' has inconsistent root classification: "
                    + $"table kind is '{tableModel.IdentityMetadata.TableKind}', but StampTargetTable is "
                    + $"'{mirrorStampTargetTable.Schema.Value}.{mirrorStampTargetTable.Name}'."
            );
        }

        return tableKindIdentifiesRoot;
    }

    private void EmitPgsqlDocumentStampingBody(
        SqlWriter writer,
        DbTriggerInfo trigger,
        DbTableModel tableModel,
        string documentTable,
        string sequenceName,
        DbColumnName keyColumn,
        DbTableName mirrorStampTargetTable,
        TrackedChangeInsertPlan? trackedChangePlan
    )
    {
        var storedColumns = GetStoredColumnsForDocumentStamping(tableModel, trigger.Name.Value);
        var isRootDocumentStampingTrigger = IsRootDocumentStampingTrigger(
            trigger,
            tableModel,
            mirrorStampTargetTable
        );

        // Skip successful no-op UPDATEs that do not change any stored row values.
        writer.Append("IF TG_OP = 'UPDATE' AND NOT (");
        EmitPgsqlValueDiffDisjunction(writer, storedColumns);
        writer.AppendLine(") THEN");
        using (writer.Indent())
        {
            writer.AppendLine("RETURN NEW;");
        }
        writer.AppendLine("END IF;");

        // The plan of the key-change row this trigger writes on an identity change, or null when it
        // writes none. The marker skip and the key-change block below both test it.
        var keyChangePlan =
            trigger.IdentityProjectionColumns.Count > 0
            && trackedChangePlan is { Table.Kind: TrackedChangeTableKind.Resource }
                ? trackedChangePlan
                : null;

        // Root INSERTs copy the document version; changed UPDATEs allocate a new version.
        // The root owns its timestamp, so neither path reads one from dms.Document.
        if (isRootDocumentStampingTrigger)
        {
            var quotedKeyColumn = Quote(keyColumn);

            // Marker skip: the document already carries a version stamped in this transaction. A firing
            // that writes a tracked-change row must allocate a fresh version (tracked-change primary
            // key is ChangeVersion alone), so identity-changing updates never take this path; deletes
            // returned above.
            writer.AppendLine("IF TG_OP = 'UPDATE' THEN");
            using (writer.Indent())
            {
                PgsqlDocumentStampMarker.EmitRead(writer);
                writer.Append("IF ");
                writer.Append(PgsqlDocumentStampMarker.DocumentIdVariable);
                writer.Append(" = NEW.");
                writer.AppendLine(quotedKeyColumn);
                using (writer.Indent())
                {
                    writer.Append("AND OLD.");
                    writer.Append(quotedKeyColumn);
                    writer.Append(" = NEW.");
                    writer.AppendLine(quotedKeyColumn);
                    if (keyChangePlan is not null)
                    {
                        writer.Append("AND NOT (");
                        EmitPgsqlValueDiffDisjunction(writer, trigger.IdentityProjectionColumns);
                        writer.AppendLine(")");
                    }
                    writer.Append("AND ");
                    PgsqlDocumentStampMarker.AppendVerified(writer, documentTable);
                    writer.AppendLine(" THEN");
                    writer.AppendLine("RETURN NEW;");
                }
                writer.AppendLine("END IF;");
            }
            writer.AppendLine("END IF;");

            writer.AppendLine("IF TG_OP = 'INSERT' THEN");
            using (writer.Indent())
            {
                EmitPgsqlExistingDocumentContentVersionRead(
                    writer,
                    documentTable,
                    keyColumn,
                    "NEW",
                    assignToNewMirrorColumns: true
                );

                // A BEFORE INSERT trigger also fires for an upsert whose row conflicts and is not
                // inserted. A marker left by such a firing would hide the change that follows it, so
                // the marker is recorded only when the root row does not exist yet.
                writer.Append("IF NOT EXISTS (SELECT 1 FROM ");
                writer.Append(Quote(trigger.Table));
                writer.Append(" existing WHERE existing.");
                writer.Append(quotedKeyColumn);
                writer.Append(" = NEW.");
                writer.Append(quotedKeyColumn);
                writer.AppendLine(") THEN");
                using (writer.Indent())
                {
                    PgsqlDocumentStampMarker.EmitSet(
                        writer,
                        $"NEW.{quotedKeyColumn}",
                        "_stampedContentVersion"
                    );
                }
                writer.AppendLine("END IF;");
            }
            writer.AppendLine("ELSIF TG_OP = 'UPDATE' THEN");
            using (writer.Indent())
            {
                EmitPgsqlDocumentContentStampUpdate(
                    writer,
                    documentTable,
                    sequenceName,
                    keyColumn,
                    mirrorStampTargetTable,
                    "NEW",
                    assignToNewMirrorColumns: true,
                    updateMirrorTable: false
                );
                PgsqlDocumentStampMarker.EmitSet(writer, $"NEW.{quotedKeyColumn}", "_stampedContentVersion");
            }
            writer.AppendLine("END IF;");
        }
        else
        {
            EmitPgsqlDocumentContentStampUpdate(
                writer,
                documentTable,
                sequenceName,
                keyColumn,
                mirrorStampTargetTable,
                "NEW",
                assignToNewMirrorColumns: false,
                updateMirrorTable: true
            );
        }

        if (keyChangePlan is not null)
        {
            writer.Append("IF TG_OP = 'UPDATE' AND (");
            EmitPgsqlValueDiffDisjunction(writer, trigger.IdentityProjectionColumns);
            writer.AppendLine(") THEN");
            using (writer.Indent())
            {
                TrackedChangeTriggerBodyEmitter.EmitPgsqlKeyChangeInsert(
                    writer,
                    _dialect,
                    keyChangePlan,
                    keyColumn
                );
            }
            writer.AppendLine("END IF;");
        }
    }

    private void EmitPgsqlExistingDocumentContentVersionRead(
        SqlWriter writer,
        string documentTable,
        DbColumnName keyColumn,
        string sourceRowAlias,
        bool assignToNewMirrorColumns
    )
    {
        writer.Append("SELECT ");
        writer.Append(Quote(ContentVersionColumn));
        writer.AppendLine();
        // STRICT: a missing dms.Document row must fail with a clear no-rows error here,
        // not as a misleading not-null violation when the NULL locals reach NEW.
        writer.AppendLine("INTO STRICT _stampedContentVersion");
        writer.Append("FROM ");
        writer.AppendLine(documentTable);
        writer.Append("WHERE ");
        writer.Append(Quote(DocumentIdColumn));
        writer.Append(" = ");
        writer.Append(sourceRowAlias);
        writer.Append(".");
        writer.Append(Quote(keyColumn));
        writer.AppendLine(";");

        if (assignToNewMirrorColumns)
        {
            writer.Append("NEW.");
            writer.Append(Quote(ContentVersionColumn));
            writer.AppendLine(" := _stampedContentVersion;");
            writer.Append("NEW.");
            writer.Append(Quote(ContentLastModifiedAtColumn));
            writer.AppendLine(" := now();");
            // Creation time starts the resource lifetime from the same timestamp as the initial
            // last-modified value; no later path assigns it.
            writer.Append("NEW.");
            writer.Append(Quote(ContentCreatedAtColumn));
            writer.Append(" := NEW.");
            writer.Append(Quote(ContentLastModifiedAtColumn));
            writer.AppendLine(";");
        }
    }

    private void EmitPgsqlDocumentContentStampUpdate(
        SqlWriter writer,
        string documentTable,
        string sequenceName,
        DbColumnName keyColumn,
        DbTableName mirrorStampTargetTable,
        string sourceRowAlias,
        bool assignToNewMirrorColumns,
        bool updateMirrorTable
    )
    {
        if (assignToNewMirrorColumns || !updateMirrorTable)
        {
            writer.Append("UPDATE ");
            writer.AppendLine(documentTable);
            writer.Append("SET ");
            writer.Append(Quote(ContentVersionColumn));
            writer.Append(" = nextval('");
            writer.Append(sequenceName);
            writer.AppendLine("')");
            writer.Append("WHERE ");
            writer.Append(Quote(DocumentIdColumn));
            writer.Append(" = ");
            writer.Append(sourceRowAlias);
            writer.Append(".");
            writer.Append(Quote(keyColumn));

            if (assignToNewMirrorColumns)
            {
                writer.AppendLine();
                writer.Append("RETURNING ");
                writer.Append(Quote(ContentVersionColumn));
                // STRICT: a missing dms.Document row must fail with a clear no-rows error
                // here, not as a misleading not-null violation when the NULL locals reach NEW.
                writer.AppendLine(" INTO STRICT _stampedContentVersion;");
                writer.Append("NEW.");
                writer.Append(Quote(ContentVersionColumn));
                writer.AppendLine(" := _stampedContentVersion;");
                writer.Append("NEW.");
                writer.Append(Quote(ContentLastModifiedAtColumn));
                writer.AppendLine(" := now();");
            }
            else
            {
                writer.AppendLine(";");
            }

            return;
        }

        writer.AppendLine("WITH stamped AS (");
        using (writer.Indent())
        {
            writer.Append("UPDATE ");
            writer.AppendLine(documentTable);
            writer.Append("SET ");
            writer.Append(Quote(ContentVersionColumn));
            writer.Append(" = nextval('");
            writer.Append(sequenceName);
            writer.AppendLine("')");
            writer.Append("WHERE ");
            writer.Append(Quote(DocumentIdColumn));
            writer.Append(" = ");
            writer.Append(sourceRowAlias);
            writer.Append(".");
            writer.Append(Quote(keyColumn));
            writer.AppendLine();
            writer.Append("AND EXISTS (");
            writer.Append("SELECT 1 FROM ");
            writer.Append(Quote(mirrorStampTargetTable));
            writer.Append(" r WHERE r.");
            writer.Append(Quote(DocumentIdColumn));
            writer.Append(" = ");
            writer.Append(sourceRowAlias);
            writer.Append(".");
            writer.Append(Quote(keyColumn));
            writer.AppendLine(")");
            writer.Append("RETURNING ");
            writer.Append(Quote(DocumentIdColumn));
            writer.Append(", ");
            writer.Append(Quote(ContentVersionColumn));
            writer.AppendLine();
        }
        writer.AppendLine(")");
        writer.Append("UPDATE ");
        writer.Append(Quote(mirrorStampTargetTable));
        writer.AppendLine(" r");
        writer.Append("SET ");
        writer.Append(Quote(ContentVersionColumn));
        writer.Append(" = stamped.");
        writer.Append(Quote(ContentVersionColumn));
        writer.Append(", ");
        writer.Append(Quote(ContentLastModifiedAtColumn));
        writer.Append(" = now()");
        writer.AppendLine();
        writer.AppendLine("FROM stamped");
        writer.Append("WHERE r.");
        writer.Append(Quote(DocumentIdColumn));
        writer.Append(" = stamped.");
        writer.Append(Quote(DocumentIdColumn));
        writer.AppendLine(";");
    }

    /// <summary>
    /// Emits the body of the SQL Server trigger that gives the document of every changed row a new version. A
    /// new root row takes the version its document already has.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It is the only judge of an update, also of one the write path sends: it compares the stored values, so a
    /// statement that changes none of them leaves the document as it was.
    /// </para>
    /// <para>
    /// It has no table variables. SQL Server sets them up whenever a trigger fires, even when it leaves at once,
    /// as it does when the write path creates a document.
    /// </para>
    /// </remarks>
    private void EmitMssqlDocumentStampingBody(
        SqlWriter writer,
        DbTriggerInfo trigger,
        DbTableModel tableModel,
        DbColumnName keyColumn,
        DbTableName mirrorStampTargetTable,
        IReadOnlyDictionary<DbTableName, TrackedChangeTableInfo> trackedChangeTablesByName
    )
    {
        // Built unconditionally so attachment inconsistencies (unknown tracked table, empty identity
        // workset on a Resource-kind attachment) throw even when no tracked-change block is emitted.
        var trackedChangePlan = TryBuildTrackedChangePlan(trigger, tableModel, trackedChangeTablesByName);

        EmitMssqlStampingExits(writer, Quote(keyColumn));
        MssqlCanonicalWriteObservationEmitter.EmitDeclarations(writer);
        MssqlStampClock.EmitDeclarations(writer);
        MssqlDocumentStampMarker.EmitDeclarations(writer);

        if (IsRootDocumentStampingTrigger(trigger, tableModel, mirrorStampTargetTable))
        {
            writer.AppendLine("IF NOT EXISTS (SELECT 1 FROM deleted)");
            writer.AppendLine("BEGIN");
            using (writer.Indent())
            {
                EmitMssqlRootInsertStamp(writer, trigger);
            }
            writer.AppendLine("END");
            writer.AppendLine("ELSE IF NOT EXISTS (SELECT 1 FROM inserted)");
            writer.AppendLine("BEGIN");
            using (writer.Indent())
            {
                EmitMssqlRootDeleteStamp(writer, keyColumn, trackedChangePlan);
            }
            writer.AppendLine("END");
            writer.AppendLine("ELSE");
            writer.AppendLine("BEGIN");
            using (writer.Indent())
            {
                EmitMssqlRootUpdateStamp(writer, trigger, tableModel, keyColumn, trackedChangePlan);
            }
            writer.AppendLine("END");
        }
        else
        {
            EmitMssqlMarkerSkip(writer, Quote(keyColumn));
            EmitMssqlChangedDocumentsStamp(writer, trigger, tableModel, keyColumn, mirrorStampTargetTable);
        }

        MssqlCanonicalWriteObservationEmitter.EmitMessage(writer, AnyRowPredicate);
    }

    /// <summary>
    /// Emits the stamp of deleted root rows: a fresh version for each document, which its tombstone carries.
    /// </summary>
    private void EmitMssqlRootDeleteStamp(
        SqlWriter writer,
        DbColumnName keyColumn,
        TrackedChangeInsertPlan? trackedChangePlan
    )
    {
        writer.AppendLine("UPDATE d");
        writer.AppendLine($"SET d.{Quote(ContentVersionColumn)} = NEXT VALUE FOR {FormatSequenceName()}");
        writer.AppendLine("FROM deleted del");
        writer.AppendLine(
            $"INNER LOOP JOIN {Quote(DmsTableNames.Document)} d WITH (FORCESEEK) ON d.{Quote(DocumentIdColumn)} = del.{Quote(keyColumn)}"
        );
        writer.AppendLine("OPTION (FORCE ORDER);");
        MssqlCanonicalWriteObservationEmitter.EmitStampCapture(writer);

        if (trackedChangePlan is not null)
        {
            TrackedChangeTriggerBodyEmitter.EmitMssqlTombstoneInsert(
                writer,
                _dialect,
                trackedChangePlan,
                keyColumn
            );
        }
    }

    /// <summary>
    /// Emits the stamp of updated root rows and, for those whose identity changed, the key-change rows.
    /// </summary>
    private void EmitMssqlRootUpdateStamp(
        SqlWriter writer,
        DbTriggerInfo trigger,
        DbTableModel tableModel,
        DbColumnName keyColumn,
        TrackedChangeInsertPlan? trackedChangePlan
    )
    {
        var quotedKeyColumn = Quote(keyColumn);

        // The owner stamps of the child tables fire this trigger as an UPDATE that touches only
        // ContentVersion/ContentLastModifiedAt, and so does its own on databases with RECURSIVE_TRIGGERS ON.
        // There is nothing to do then, and this exit ends the recursion.
        //
        // UPDATE(col) is a performance pre-filter only: it reports that a column appeared in
        // a SET clause, not that its value changed. The null-safe value diff of the changed documents stays
        // authoritative, so the guard can only skip firings without such a document. The disjunction covers
        // exactly the stored columns that diff already uses, so the two cannot disagree.
        //
        // The case this has to survive is a stored column written by an FK cascade rather than by
        // a client statement, because UPDATE(col) is documented to report an INSERT or UPDATE
        // attempt and not every cascade case. That is covered by
        // MssqlGeneratedDdlAuthoritativeSmokeTests.It_should_stamp_indirect_Identity_propagation_changes_via_native_fk_cascades_without_disabling_constraints,
        // which cascades edfi.Session.SessionName into root edfi.CourseOffering and asserts its
        // ContentVersion advances. If that test ever goes red, this guard is the cause.
        writer.Append("IF NOT (");
        EmitMssqlUpdateColumnDisjunction(
            writer,
            GetStoredColumnsForDocumentStamping(tableModel, trigger.Name.Value)
        );
        writer.AppendLine(")");
        using (writer.Indent())
        {
            writer.AppendLine("RETURN;");
        }

        if (
            trigger.IdentityProjectionColumns.Count == 0
            || trackedChangePlan is not { Table.Kind: TrackedChangeTableKind.Resource }
        )
        {
            EmitMssqlMarkerSkip(writer, quotedKeyColumn);
            EmitMssqlChangedDocumentsStamp(writer, trigger, tableModel, keyColumn, trigger.Table);
            return;
        }

        var identityChanged = new SqlWriter(_dialect);
        EmitMssqlColumnValueDiffDisjunction(
            identityChanged,
            tableModel,
            "i",
            "del",
            trigger.IdentityProjectionColumns
        );
        var identityChangedSql = identityChanged.ToString();

        // Counted rather than tested with EXISTS, which is planned for an early hit: without one it compares
        // every inserted row with every deleted row.
        writer.AppendLine("DECLARE @keyChanges int;");
        writer.AppendLine(
            $"SELECT @keyChanges = COUNT(*) FROM inserted i INNER JOIN deleted del ON del.{quotedKeyColumn} = i.{quotedKeyColumn} AND ({identityChangedSql});"
        );

        // An identity change writes tracked-change rows, whose primary key is ChangeVersion alone, so it always
        // allocates a fresh version.
        EmitMssqlMarkerSkip(writer, quotedKeyColumn, "@keyChanges = 0");
        EmitMssqlChangedDocumentsStamp(writer, trigger, tableModel, keyColumn, trigger.Table);

        writer.AppendLine("IF @keyChanges > 0");
        writer.AppendLine("BEGIN");
        using (writer.Indent())
        {
            TrackedChangeTriggerBodyEmitter.EmitMssqlKeyChangeInsert(
                writer,
                _dialect,
                trackedChangePlan,
                keyColumn,
                identityChangedSql
            );
        }
        writer.AppendLine("END");
    }

    /// <summary>
    /// Emits the stamp of the documents whose rows a statement added, removed or changed: each gets a new
    /// version in <c>dms.Document</c>, and its root row takes that version and the time. A document without a
    /// root row, as in the cascade of a root DELETE, has nothing to stamp.
    /// </summary>
    private void EmitMssqlChangedDocumentsStamp(
        SqlWriter writer,
        DbTriggerInfo trigger,
        DbTableModel tableModel,
        DbColumnName keyColumn,
        DbTableName rootTable
    )
    {
        var tableKeyColumns = GetKeyColumnsForDocumentStamping(tableModel, trigger.Name.Value);
        var storedColumns = GetStoredColumnsForDocumentStamping(tableModel, trigger.Name.Value);
        var quotedKeyColumn = Quote(keyColumn);
        var quotedProbeKeyColumn = Quote(tableKeyColumns[0]);
        var documentIdColumn = Quote(DocumentIdColumn);
        var contentVersionColumn = Quote(ContentVersionColumn);
        var quotedRootTable = Quote(rootTable);

        // No-op UPDATEs are excluded.
        void EmitFromChangedDocuments(string setOperator)
        {
            writer.AppendLine("FROM (");
            using (writer.Indent())
            {
                writer.AppendLine($"SELECT i.{quotedKeyColumn}");
                writer.AppendLine("FROM inserted i");
                writer.Append("LEFT JOIN deleted del ON ");
                EmitMssqlJoinConjunction(writer, "del", "i", tableKeyColumns);
                writer.AppendLine();
                writer.Append($"WHERE del.{quotedProbeKeyColumn} IS NULL OR ");
                EmitMssqlColumnValueDiffDisjunction(writer, tableModel, "i", "del", storedColumns);
                writer.AppendLine();
                writer.AppendLine(setOperator);
                // The inserted side already has the document of every changed row. This side adds the documents
                // of removed rows and those that lost a row to another document.
                writer.AppendLine($"SELECT del.{quotedKeyColumn}");
                writer.AppendLine("FROM deleted del");
                writer.Append("LEFT JOIN inserted i ON ");
                EmitMssqlJoinConjunction(writer, "i", "del", tableKeyColumns);
                writer.AppendLine();
                writer.AppendLine(
                    $"WHERE i.{quotedProbeKeyColumn} IS NULL OR i.{quotedKeyColumn} <> del.{quotedKeyColumn}"
                );
            }
            writer.Append(") a");
        }

        // Most statements change rows of one document. The set-based stamp costs such a firing a sort with a
        // memory grant, so the lowest and the highest document are read first, which needs no sort. When they
        // are the same document it is stamped by its id.
        writer.AppendLine("DECLARE @firstDocumentId bigint;");
        writer.AppendLine("DECLARE @lastDocumentId bigint;");
        writer.AppendLine(
            $"SELECT @firstDocumentId = MIN(a.{quotedKeyColumn}), @lastDocumentId = MAX(a.{quotedKeyColumn})"
        );
        EmitFromChangedDocuments("UNION ALL");
        writer.AppendLine(";");
        writer.AppendLine("IF @firstDocumentId IS NOT NULL");
        writer.AppendLine("BEGIN");
        using (writer.Indent())
        {
            // One value per transaction, so a stamp that follows an earlier one in a creating
            // transaction keeps the root's ContentLastModifiedAt equal to the ContentCreatedAt its
            // insert firing set.
            MssqlStampClock.Emit(writer);

            writer.AppendLine("IF @firstDocumentId = @lastDocumentId");
            writer.AppendLine("BEGIN");
            using (writer.Indent())
            {
                writer.AppendLine("DECLARE @newContentVersion bigint;");
                writer.AppendLine("UPDATE d");
                writer.AppendLine(
                    $"SET @newContentVersion = d.{contentVersionColumn} = NEXT VALUE FOR {FormatSequenceName()}"
                );
                writer.AppendLine($"FROM {Quote(DmsTableNames.Document)} d");
                writer.AppendLine($"WHERE d.{documentIdColumn} = @firstDocumentId");
                writer.AppendLine(
                    $"AND EXISTS (SELECT 1 FROM {quotedRootTable} r WHERE r.{documentIdColumn} = @firstDocumentId);"
                );
                MssqlCanonicalWriteObservationEmitter.EmitStampCapture(writer);
                writer.AppendLine("IF @newContentVersion IS NOT NULL");
                writer.AppendLine("BEGIN");
                using (writer.Indent())
                {
                    MssqlDocumentStampMarker.EmitSet(
                        writer,
                        "(VALUES (@firstDocumentId, @newContentVersion)) stamped ([DocumentId], [ContentVersion])"
                    );
                    writer.AppendLine("UPDATE r");
                    writer.AppendLine($"SET r.{contentVersionColumn} = @newContentVersion,");
                    writer.AppendLine(
                        $"    r.{Quote(ContentLastModifiedAtColumn)} = {MssqlStampClock.Variable}"
                    );
                    writer.AppendLine($"FROM {quotedRootTable} r WITH (FORCESEEK)");
                    writer.AppendLine($"WHERE r.{documentIdColumn} = @firstDocumentId;");
                }
                writer.AppendLine("END");
            }
            writer.AppendLine("END");
            writer.AppendLine("ELSE");
            writer.AppendLine("BEGIN");
            using (writer.Indent())
            {
                writer.AppendLine("UPDATE d");
                writer.AppendLine($"SET d.{contentVersionColumn} = NEXT VALUE FOR {FormatSequenceName()}");
                EmitFromChangedDocuments("UNION");
                writer.AppendLine();
                EmitMssqlStampTargetJoins(writer, quotedRootTable, quotedKeyColumn);
                MssqlCanonicalWriteObservationEmitter.EmitStampCapture(writer);

                // The rows of the statement do not change meanwhile, so this finds the same documents.
                writer.AppendLine("UPDATE r");
                writer.AppendLine($"SET r.{contentVersionColumn} = d.{contentVersionColumn},");
                writer.AppendLine($"    r.{Quote(ContentLastModifiedAtColumn)} = {MssqlStampClock.Variable}");
                EmitFromChangedDocuments("UNION");
                writer.AppendLine();
                EmitMssqlStampTargetJoins(writer, quotedRootTable, quotedKeyColumn);
            }
            writer.AppendLine("END");
        }
        writer.AppendLine("END");
    }

    /// <summary>
    /// Emits the joins from the documents of a stamping statement, alias <c>a</c>, to their root rows and to
    /// <c>dms.Document</c>, and ends the statement.
    /// </summary>
    /// <remarks>
    /// The cached plan reflects the number of rows of whichever firing compiled it. The hints keep it a seek
    /// per document: a scan takes update locks across rows the transaction never touched. Measured without
    /// them, that contention is the sole cycle in every deadlock graph a concurrent child-collection load
    /// produces. OPTION (LOOP JOIN) alone is not sufficient, because it still permits a scan of the inner input.
    /// </remarks>
    private void EmitMssqlStampTargetJoins(SqlWriter writer, string quotedRootTable, string quotedKeyColumn)
    {
        var documentIdColumn = Quote(DocumentIdColumn);

        writer.AppendLine(
            $"INNER LOOP JOIN {quotedRootTable} r WITH (FORCESEEK) ON r.{documentIdColumn} = a.{quotedKeyColumn}"
        );
        writer.AppendLine(
            $"INNER LOOP JOIN {Quote(DmsTableNames.Document)} d WITH (FORCESEEK) ON d.{documentIdColumn} = a.{quotedKeyColumn}"
        );
        writer.AppendLine("OPTION (FORCE ORDER);");
    }

    /// <summary>
    /// Emits the stamp of new root rows. Each takes the version its document already has, and both timestamps
    /// from one clock reading, because the column defaults and an AFTER trigger read the clock separately.
    /// </summary>
    private void EmitMssqlRootInsertStamp(SqlWriter writer, DbTriggerInfo trigger)
    {
        var documentTable = Quote(DmsTableNames.Document);
        var documentIdColumn = Quote(DocumentIdColumn);

        MssqlStampClock.Emit(writer);

        // The marker holds one document.
        writer.AppendLine("IF (SELECT COUNT(*) FROM inserted) = 1");
        writer.AppendLine("BEGIN");
        using (writer.Indent())
        {
            MssqlDocumentStampMarker.EmitSet(
                writer,
                $"{documentTable} WHERE {documentIdColumn} = (SELECT {documentIdColumn} FROM inserted)"
            );
        }
        writer.AppendLine("END");

        writer.AppendLine("UPDATE r");
        writer.AppendLine($"SET r.{Quote(ContentVersionColumn)} = d.{Quote(ContentVersionColumn)},");
        writer.AppendLine($"    r.{Quote(ContentCreatedAtColumn)} = {MssqlStampClock.Variable},");
        writer.AppendLine($"    r.{Quote(ContentLastModifiedAtColumn)} = {MssqlStampClock.Variable}");
        writer.AppendLine("FROM inserted a");
        EmitMssqlStampTargetJoins(writer, Quote(trigger.Table), documentIdColumn);
    }

    /// <summary>
    /// Emits the two early exits of a stamping trigger: all rows are new and belong to the document the write
    /// path creates, which has its stamps already, or the statement touched no rows.
    /// </summary>
    private static void EmitMssqlStampingExits(SqlWriter writer, string quotedKeyColumn)
    {
        MssqlWriterStampMarker.EmitRead(writer);
        MssqlWriterStampMarker.EmitIfCoversInsertedRows(writer, quotedKeyColumn);
        using (writer.Indent())
        {
            writer.AppendLine("AND NOT EXISTS (SELECT 1 FROM deleted)");
            writer.AppendLine("RETURN;");
        }
        writer.AppendLine("IF NOT EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted)");
        using (writer.Indent())
        {
            writer.AppendLine("RETURN;");
        }
    }

    private const string AnyRowPredicate =
        "EXISTS (SELECT 1 FROM inserted) OR EXISTS (SELECT 1 FROM deleted)";

    /// <summary>
    /// Emits the SQL Server marker skip: returns from the trigger when the marker of the current
    /// transaction and database exists, every <c>inserted</c>/<c>deleted</c> row belongs to the marker
    /// document, <paramref name="condition"/> holds, and <c>dms.Document</c> still carries the marker
    /// version (scalar primary-key seek).
    /// </summary>
    private void EmitMssqlMarkerSkip(SqlWriter writer, string quotedKeyColumn, string? condition = null)
    {
        MssqlDocumentStampMarker.EmitRead(writer);
        writer.Append("IF ");
        writer.Append(MssqlDocumentStampMarker.DocumentIdVariable);
        writer.AppendLine(" IS NOT NULL");
        writer.AppendLine("BEGIN");
        using (writer.Indent())
        {
            writer.Append("IF ");
            MssqlDocumentStampMarker.AppendAllRowsBelongToMarker(writer, "inserted", quotedKeyColumn);
            writer.AppendLine();
            using (writer.Indent())
            {
                writer.Append("AND ");
                MssqlDocumentStampMarker.AppendAllRowsBelongToMarker(writer, "deleted", quotedKeyColumn);
                writer.AppendLine();
                if (condition is not null)
                {
                    writer.AppendLine($"AND {condition}");
                }
                writer.Append("AND ");
                MssqlDocumentStampMarker.AppendVerified(writer, Quote(DmsTableNames.Document));
                writer.AppendLine();
                writer.AppendLine("RETURN;");
            }
        }
        writer.AppendLine("END");
    }

    /// <summary>
    /// Emits abstract identity maintenance trigger body that maintains abstract identity
    /// tables from concrete resource root tables.
    /// </summary>
    private void EmitAbstractIdentityBody(
        SqlWriter writer,
        DbTriggerInfo trigger,
        DbTableModel tableModel,
        TriggerKindParameters.AbstractIdentityMaintenance abstractId
    )
    {
        if (_dialect.Rules.Dialect == SqlDialect.Pgsql)
        {
            EmitPgsqlAbstractIdentityBody(
                writer,
                trigger.IdentityProjectionColumns,
                abstractId.TargetTable,
                abstractId.TargetColumnMappings,
                abstractId.ResourceKeyIdValue,
                abstractId.DiscriminatorValue
            );
        }
        else
        {
            EmitMssqlAbstractIdentityBody(
                writer,
                tableModel,
                trigger.IdentityProjectionColumns,
                abstractId.TargetTable,
                abstractId.TargetColumnMappings,
                abstractId.ResourceKeyIdValue,
                abstractId.DiscriminatorValue
            );
        }
    }

    private void EmitPgsqlAbstractIdentityBody(
        SqlWriter writer,
        IReadOnlyList<DbColumnName> identityProjectionColumns,
        DbTableName targetTableName,
        IReadOnlyList<TriggerColumnMapping> mappings,
        short resourceKeyIdValue,
        string discriminatorValue
    )
    {
        // Guard: skip recomputation on no-op UPDATEs where identity columns didn't change
        writer.Append("IF TG_OP = 'INSERT' OR (");
        EmitPgsqlValueDiffDisjunction(writer, identityProjectionColumns);
        writer.AppendLine(") THEN");

        using (writer.Indent())
        {
            var targetTable = Quote(targetTableName);

            // INSERT ... ON CONFLICT DO UPDATE
            writer.Append("INSERT INTO ");
            writer.Append(targetTable);
            writer.Append(" (");
            writer.Append(Quote(DocumentIdColumn));
            foreach (var mapping in mappings)
            {
                writer.Append(", ");
                writer.Append(Quote(mapping.TargetColumn));
            }
            writer.Append(", ");
            writer.Append(Quote(ResourceKeyIdColumn));
            writer.Append(", ");
            writer.Append(Quote(DiscriminatorColumn));
            writer.AppendLine(")");

            writer.Append("VALUES (NEW.");
            writer.Append(Quote(DocumentIdColumn));
            foreach (var mapping in mappings)
            {
                writer.Append(", NEW.");
                writer.Append(Quote(mapping.SourceColumn));
            }
            // ResourceKeyId is the compile-time member key, never derived from the discriminator or the row.
            writer.Append(", ");
            writer.Append(_dialect.RenderSmallintLiteral(resourceKeyIdValue));
            writer.Append(", '");
            writer.Append(SqlDialectBase.EscapeSingleQuote(discriminatorValue));
            writer.AppendLine("')");

            writer.Append("ON CONFLICT (");
            writer.Append(Quote(DocumentIdColumn));
            writer.AppendLine(")");

            writer.Append("DO UPDATE SET ");
            for (int i = 0; i < mappings.Count; i++)
            {
                if (i > 0)
                {
                    writer.Append(", ");
                }
                writer.Append(Quote(mappings[i].TargetColumn));
                writer.Append(" = EXCLUDED.");
                writer.Append(Quote(mappings[i].TargetColumn));
            }
            writer.AppendLine(";");
        }

        writer.AppendLine("END IF;");
    }

    private void EmitMssqlAbstractIdentityBody(
        SqlWriter writer,
        DbTableModel tableModel,
        IReadOnlyList<DbColumnName> identityProjectionColumns,
        DbTableName targetTableName,
        IReadOnlyList<TriggerColumnMapping> mappings,
        short resourceKeyIdValue,
        string discriminatorValue
    )
    {
        EmitMssqlInsertUpdateDispatch(writer, identityProjectionColumns, tableModel, isInsert =>
            EmitMssqlAbstractIdentityUpsert(
                writer,
                targetTableName,
                mappings,
                resourceKeyIdValue,
                discriminatorValue,
                isInsert
            )
        );
    }

    /// <summary>
    /// Shared MSSQL INSERT/UPDATE dispatch skeleton. Emits the IF NOT EXISTS (deleted) / ELSE IF UPDATE()
    /// branching structure, delegating the block-specific logic to <paramref name="emitBlock"/>.
    /// </summary>
    private void EmitMssqlInsertUpdateDispatch(
        SqlWriter writer,
        IReadOnlyList<DbColumnName> identityProjectionColumns,
        DbTableModel tableModel,
        Action<bool> emitBlock
    )
    {
        // INSERT case: no deleted rows, so process all inserted rows.
        writer.AppendLine("IF NOT EXISTS (SELECT 1 FROM deleted)");
        writer.AppendLine("BEGIN");

        using (writer.Indent())
        {
            emitBlock(true);
        }

        writer.AppendLine("END");

        // UPDATE case: use UPDATE(col) as a performance pre-filter only, then compute a value-diff
        // workset to find rows whose identity projection values actually changed (null-safe).
        // This is critical for key-unification correctness: UPDATE(aliasColumn) returns false when
        // a CASCADE updates the canonical column, so UPDATE() alone would miss those changes.
        writer.Append("ELSE IF (");
        EmitMssqlUpdateColumnDisjunction(writer, identityProjectionColumns);
        writer.AppendLine(")");
        writer.AppendLine("BEGIN");

        using (writer.Indent())
        {
            EmitMssqlValueDiffWorkset(writer, tableModel, identityProjectionColumns);

            // Identity projections change rarely, but the maintenance DML below still executes its
            // full plan against an empty workset - and the abstract-identity UPDATE's plan carries a
            // referential-check apparatus spanning every FK that references the identity table.
            // Skip the whole block when nothing actually changed.
            writer.AppendLine("IF EXISTS (SELECT 1 FROM @changedDocs)");
            writer.AppendLine("BEGIN");

            using (writer.Indent())
            {
                emitBlock(false);
            }

            writer.AppendLine("END");
        }

        writer.AppendLine("END");
    }

    /// <summary>
    /// Emits an UPDATE + INSERT upsert for abstract identity maintenance.
    /// When <paramref name="isInsert"/> is true, scopes to all <c>inserted</c> rows;
    /// otherwise scopes to the <c>@changedDocs</c> value-diff workset.
    /// </summary>
    private void EmitMssqlAbstractIdentityUpsert(
        SqlWriter writer,
        DbTableName targetTableName,
        IReadOnlyList<TriggerColumnMapping> mappings,
        short resourceKeyIdValue,
        string discriminatorValue,
        bool isInsert
    )
    {
        var targetTable = Quote(targetTableName);
        var documentIdCol = Quote(DocumentIdColumn);

        if (isInsert)
        {
            // On the insert path a matching identity row only exists in reseed/repair scenarios,
            // yet the UPDATE's plan carries a referential-check apparatus spanning every FK that
            // references the identity table. Probe with a cheap PK seek and skip the UPDATE in the
            // (overwhelmingly common) no-match case.
            writer.Append("IF EXISTS (SELECT 1 FROM ");
            writer.Append(targetTable);
            writer.Append(" t INNER JOIN inserted i ON t.");
            writer.Append(documentIdCol);
            writer.Append(" = i.");
            writer.Append(documentIdCol);
            writer.AppendLine(")");
            writer.AppendLine("BEGIN");

            using (writer.Indent())
            {
                EmitMssqlAbstractIdentityUpdateStatement(
                    writer,
                    targetTable,
                    documentIdCol,
                    mappings,
                    isInsert
                );
            }

            writer.AppendLine("END");
        }
        else
        {
            EmitMssqlAbstractIdentityUpdateStatement(writer, targetTable, documentIdCol, mappings, isInsert);
        }

        // INSERT only the rows that do not already exist in the target table.
        writer.Append("INSERT INTO ");
        writer.Append(targetTable);
        writer.Append(" (");
        writer.Append(documentIdCol);
        foreach (var mapping in mappings)
        {
            writer.Append(", ");
            writer.Append(Quote(mapping.TargetColumn));
        }
        writer.Append(", ");
        writer.Append(Quote(ResourceKeyIdColumn));
        writer.Append(", ");
        writer.Append(Quote(DiscriminatorColumn));
        writer.AppendLine(")");
        writer.Append("SELECT s.");
        writer.Append(documentIdCol);
        foreach (var mapping in mappings)
        {
            writer.Append(", s.");
            writer.Append(Quote(mapping.SourceColumn));
        }
        // ResourceKeyId is the compile-time member key, never derived from the discriminator or the row.
        writer.Append(", ");
        writer.Append(_dialect.RenderSmallintLiteral(resourceKeyIdValue));
        writer.Append(", N'");
        writer.Append(SqlDialectBase.EscapeSingleQuote(discriminatorValue));
        writer.AppendLine("'");

        if (isInsert)
        {
            writer.AppendLine("FROM inserted s");
        }
        else
        {
            writer.Append("FROM (SELECT i.* FROM inserted i INNER JOIN ");
            writer.Append("@changedDocs");
            writer.Append(" cd ON cd.");
            writer.Append(documentIdCol);
            writer.Append(" = i.");
            writer.Append(documentIdCol);
            writer.AppendLine(") AS s");
        }

        writer.Append("LEFT JOIN ");
        writer.Append(targetTable);
        writer.Append(" existing ON existing.");
        writer.Append(documentIdCol);
        writer.Append(" = s.");
        writer.Append(documentIdCol);
        writer.AppendLine();
        writer.Append("WHERE existing.");
        writer.Append(documentIdCol);
        writer.AppendLine(" IS NULL;");
    }

    /// <summary>
    /// Emits the abstract-identity UPDATE statement. Its plan validates every FK that references
    /// the identity table (~90 tables for EducationOrganizationIdentity), so it carries
    /// KEEPFIXED PLAN: auto-stats events on any referenced table would otherwise recompile the
    /// trigger continuously, and the optimal plan (a PK-seek update) cannot change with statistics.
    /// </summary>
    private void EmitMssqlAbstractIdentityUpdateStatement(
        SqlWriter writer,
        string targetTable,
        string documentIdCol,
        IReadOnlyList<TriggerColumnMapping> mappings,
        bool isInsert
    )
    {
        writer.AppendLine("UPDATE t");
        writer.Append("SET ");
        for (int i = 0; i < mappings.Count; i++)
        {
            if (i > 0)
            {
                writer.Append(", ");
            }
            writer.Append("t.");
            writer.Append(Quote(mappings[i].TargetColumn));
            writer.Append(" = s.");
            writer.Append(Quote(mappings[i].SourceColumn));
        }
        writer.AppendLine();
        writer.Append("FROM ");
        writer.Append(targetTable);
        writer.AppendLine(" t");

        if (isInsert)
        {
            writer.Append("INNER JOIN inserted s ON t.");
        }
        else
        {
            writer.Append("INNER JOIN (SELECT i.* FROM inserted i INNER JOIN ");
            writer.Append("@changedDocs");
            writer.Append(" cd ON cd.");
            writer.Append(documentIdCol);
            writer.Append(" = i.");
            writer.Append(documentIdCol);
            writer.Append(") AS s ON t.");
        }
        writer.Append(documentIdCol);
        writer.Append(" = s.");
        writer.Append(documentIdCol);
        writer.AppendLine();
        writer.AppendLine("OPTION (KEEPFIXED PLAN);");
    }

    /// <summary>
    /// Emits a PostgreSQL <c>OLD.col IS DISTINCT FROM NEW.col</c> disjunction for identity
    /// projection columns, used as a value-diff guard in trigger bodies.
    /// </summary>
    private void EmitPgsqlValueDiffDisjunction(SqlWriter writer, IReadOnlyList<DbColumnName> columns) =>
        EmitPgsqlValueDiffDisjunction(writer, columns, "OLD", "NEW");

    /// <summary>
    /// Emits a PostgreSQL null-safe value-diff disjunction
    /// (<c>{left}.col IS DISTINCT FROM {right}.col OR ...</c>) over the given columns. Row-level
    /// trigger bodies use the default <c>OLD</c>/<c>NEW</c> aliases; statement-level non-root stamping
    /// passes the transition-table aliases (<c>n</c>/<c>o</c>) to diff correlated new/old images.
    /// </summary>
    private void EmitPgsqlValueDiffDisjunction(
        SqlWriter writer,
        IReadOnlyList<DbColumnName> columns,
        string leftAlias,
        string rightAlias
    )
    {
        for (int i = 0; i < columns.Count; i++)
        {
            if (i > 0)
            {
                writer.Append(" OR ");
            }
            var col = Quote(columns[i]);
            writer.Append(leftAlias);
            writer.Append(".");
            writer.Append(col);
            writer.Append(" IS DISTINCT FROM ");
            writer.Append(rightAlias);
            writer.Append(".");
            writer.Append(col);
        }
    }

    /// <summary>
    /// Emits a PostgreSQL equi-join conjunction (<c>{left}.col = {right}.col AND ...</c>) over the
    /// given key columns, used to correlate the transition-table new/old images by the table's stable
    /// primary key in statement-level non-root stamping. Mirrors <see cref="EmitMssqlJoinConjunction"/>.
    /// </summary>
    private void EmitPgsqlJoinConjunction(
        SqlWriter writer,
        string leftAlias,
        string rightAlias,
        IReadOnlyList<DbColumnName> keyColumns
    )
    {
        for (int i = 0; i < keyColumns.Count; i++)
        {
            if (i > 0)
            {
                writer.Append(" AND ");
            }
            var quotedColumn = Quote(keyColumns[i]);
            writer.Append(leftAlias);
            writer.Append(".");
            writer.Append(quotedColumn);
            writer.Append(" = ");
            writer.Append(rightAlias);
            writer.Append(".");
            writer.Append(quotedColumn);
        }
    }

    /// <summary>
    /// Emits a MSSQL <c>UPDATE(col)</c> disjunction for identity projection columns, used
    /// as a <b>performance pre-filter only</b> (not a correctness gate). <c>UPDATE(col)</c>
    /// returns true if the column appeared in the SET clause regardless of whether the value
    /// actually changed, and returns false for computed alias columns updated via CASCADE.
    /// </summary>
    private void EmitMssqlUpdateColumnDisjunction(
        SqlWriter writer,
        IReadOnlyList<DbColumnName> identityProjectionColumns
    )
    {
        for (int i = 0; i < identityProjectionColumns.Count; i++)
        {
            if (i > 0)
            {
                writer.Append(" OR ");
            }
            writer.Append("UPDATE(");
            writer.Append(Quote(identityProjectionColumns[i]));
            writer.Append(")");
        }
    }

    /// <summary>
    /// Emits a MSSQL table variable <c>@changedDocs</c> populated with the set of
    /// <c>DocumentId</c> values whose identity projection columns actually changed
    /// (null-safe value diff between <c>inserted</c> and <c>deleted</c>).
    /// </summary>
    /// <remarks>
    /// A table variable is used instead of a CTE so the materialized workset can be reused by
    /// multi-consumer trigger shapes and joined consistently by single-consumer shapes. This is
    /// the authoritative workset for UPDATE triggers and is correct under key unification where
    /// <c>UPDATE(aliasColumn)</c> returns false for CASCADE-driven canonical column changes.
    /// </remarks>
    private void EmitMssqlValueDiffWorkset(
        SqlWriter writer,
        DbTableModel tableModel,
        IReadOnlyList<DbColumnName> identityProjectionColumns
    )
    {
        var documentIdCol = Quote(DocumentIdColumn);
        writer.Append("DECLARE @changedDocs TABLE (");
        writer.Append(documentIdCol);
        writer.AppendLine(" bigint NOT NULL PRIMARY KEY);");
        writer.Append("INSERT INTO @changedDocs (");
        writer.Append(documentIdCol);
        writer.AppendLine(")");
        writer.Append("SELECT i.");
        writer.AppendLine(documentIdCol);
        writer.Append("FROM inserted i INNER JOIN deleted d ON d.");
        writer.Append(documentIdCol);
        writer.Append(" = i.");
        writer.AppendLine(documentIdCol);
        writer.Append("WHERE ");
        for (int i = 0; i < identityProjectionColumns.Count; i++)
        {
            if (i > 0)
            {
                writer.Append(" OR ");
            }
            EmitMssqlColumnValueDiffPredicate(writer, tableModel, "i", "d", identityProjectionColumns[i]);
        }
        writer.AppendLine(";");
    }

    /// <summary>
    /// Appends the dialect's identity text collation to a stored column type when the column carries the
    /// identity-text role. Dialects without an identity collation never set the role.
    /// </summary>
    private string ApplyIdentityCollation(string type, bool usesIdentityCollation)
    {
        return usesIdentityCollation && _dialect.Rules.IdentityEquality.IdentityTextCollation is { } collation
            ? $"{type} COLLATE {collation}"
            : type;
    }

    /// <summary>
    /// Resolves the SQL type for a column using explicit scalar type metadata or dialect defaults.
    /// For columns with an explicit <see cref="RelationalScalarType"/>, delegates to
    /// <see cref="ISqlDialect.RenderColumnType"/>. For implicit key columns (Ordinal, FK, etc.),
    /// falls back to dialect-specific integer defaults.
    /// </summary>
    private string ResolveColumnType(DbColumnModel column)
    {
        var scalarType = column.ScalarType;

        if (scalarType is null)
        {
            // ColumnKind.Scalar always has an explicit ScalarType from schema projection.
            // The cases below are implicit system columns with no ScalarType.
            return column.Kind switch
            {
                ColumnKind.Ordinal => _dialect.OrdinalColumnType,
                ColumnKind.DocumentFk or ColumnKind.DescriptorFk or ColumnKind.ParentKeyPart =>
                    _dialect.DocumentIdColumnType,
                _ => throw new InvalidOperationException(
                    $"Column '{column.ColumnName.Value}' of kind {column.Kind} has no ScalarType."
                ),
            };
        }

        return _dialect.RenderColumnType(scalarType);
    }

    /// <summary>
    /// Formats a table constraint for inclusion within a <c>CREATE TABLE</c> statement.
    /// Returns null for FK constraints which are emitted separately in Phase 4.
    /// </summary>
    private string? FormatConstraint(TableConstraint constraint)
    {
        return constraint switch
        {
            TableConstraint.Unique unique =>
                $"CONSTRAINT {Quote(unique.Name)} UNIQUE ({FormatColumnList(unique.Columns)})",
            TableConstraint.ForeignKey => null, // Skip FKs, emit in Phase 4
            TableConstraint.AllOrNoneNullability allOrNone =>
                $"CONSTRAINT {Quote(allOrNone.Name)} CHECK ({FormatAllOrNoneCheck(allOrNone)})",
            TableConstraint.NullOrTrue nullOrTrue =>
                $"CONSTRAINT {Quote(nullOrTrue.Name)} CHECK ({FormatNullOrTrueCheck(nullOrTrue)})",
            _ => throw new ArgumentOutOfRangeException(
                nameof(constraint),
                constraint,
                "Unsupported table constraint."
            ),
        };
    }

    /// <summary>
    /// Formats the expression for an all-or-none nullability check constraint.
    /// Enforces bidirectional all-or-none semantics: either all columns (FK + dependents)
    /// are NULL, or all columns are NOT NULL. This prevents partial composite FK values.
    /// </summary>
    private string FormatAllOrNoneCheck(TableConstraint.AllOrNoneNullability constraint)
    {
        var fkCol = Quote(constraint.FkColumn);

        // All columns NULL case
        var allNullClause = string.Join(
            " AND ",
            constraint
                .DependentColumns.Select(column => $"{Quote(column)} IS NULL")
                .Prepend($"{fkCol} IS NULL")
        );

        // All columns NOT NULL case
        var allNotNullClause = string.Join(
            " AND ",
            constraint
                .DependentColumns.Select(column => $"{Quote(column)} IS NOT NULL")
                .Prepend($"{fkCol} IS NOT NULL")
        );

        return $"({allNullClause}) OR ({allNotNullClause})";
    }

    /// <summary>
    /// Formats the expression for a null-or-true check constraint.
    /// </summary>
    private string FormatNullOrTrueCheck(TableConstraint.NullOrTrue constraint)
    {
        var trueLiteral = _dialect.RenderBooleanLiteral(true);
        return $"{Quote(constraint.Column)} IS NULL OR {Quote(constraint.Column)} = {trueLiteral}";
    }

    /// <summary>
    /// Formats a comma-separated list of quoted column names.
    /// </summary>
    private string FormatColumnList(IReadOnlyList<DbColumnName> columns)
    {
        return string.Join(", ", columns.Select(Quote));
    }

    /// <summary>
    /// Formats a comma-separated list of quoted key column names.
    /// </summary>
    private string FormatColumnList(IReadOnlyList<DbKeyColumn> columns)
    {
        return string.Join(", ", columns.Select(column => Quote(column.ColumnName)));
    }

    /// <summary>
    /// Emits <c>CREATE VIEW</c> statements for abstract union views.
    /// </summary>
    private void EmitAbstractUnionViews(SqlWriter writer, IReadOnlyList<AbstractUnionViewInfo> views)
    {
        foreach (var viewInfo in views)
        {
            EmitCreateView(writer, viewInfo);
        }
    }

    /// <summary>
    /// Emits a <c>CREATE VIEW</c> statement for a single abstract union view.
    /// </summary>
    private void EmitCreateView(SqlWriter writer, AbstractUnionViewInfo viewInfo)
    {
        EmitViewHeader(writer, viewInfo.ViewName);

        // Emit UNION ALL arms
        if (viewInfo.UnionArmsInOrder.Count == 0)
        {
            throw new InvalidOperationException(
                $"Abstract union view '{viewInfo.ViewName.Schema.Value}.{viewInfo.ViewName.Name}' "
                    + "has no union arms. This indicates a bug in the model derivation phase."
            );
        }

        for (int i = 0; i < viewInfo.UnionArmsInOrder.Count; i++)
        {
            var arm = viewInfo.UnionArmsInOrder[i];

            if (arm.ProjectionExpressionsInSelectOrder.Count != viewInfo.OutputColumnsInSelectOrder.Count)
            {
                throw new InvalidOperationException(
                    $"Union arm from table '{arm.FromTable.Schema.Value}.{arm.FromTable.Name}' has "
                        + $"{arm.ProjectionExpressionsInSelectOrder.Count} projection expressions but the view expects "
                        + $"{viewInfo.OutputColumnsInSelectOrder.Count} output columns."
                );
            }

            if (i > 0)
            {
                writer.AppendLine("UNION ALL");
            }

            writer.Append("SELECT ");

            // Emit projection expressions
            for (int j = 0; j < arm.ProjectionExpressionsInSelectOrder.Count; j++)
            {
                if (j > 0)
                {
                    writer.Append(", ");
                }

                var expr = arm.ProjectionExpressionsInSelectOrder[j];
                var outputColumn = viewInfo.OutputColumnsInSelectOrder[j];

                EmitProjectionExpression(writer, expr, outputColumn.ScalarType);
                writer.Append(" AS ");
                writer.Append(Quote(outputColumn.ColumnName));
            }

            writer.AppendLine();
            writer.Append("FROM ");
            writer.AppendLine(Quote(arm.FromTable));
        }

        writer.AppendLine(";");
        writer.AppendLine();
    }

    /// <summary>
    /// Emits a projection expression for an abstract union view select list.
    /// </summary>
    private void EmitProjectionExpression(
        SqlWriter writer,
        AbstractUnionViewProjectionExpression expr,
        RelationalScalarType targetType
    )
    {
        switch (expr)
        {
            case AbstractUnionViewProjectionExpression.SourceColumn sourceCol:
                if (sourceCol.SourceType is not null && sourceCol.SourceType != targetType)
                {
                    EmitColumnWithCast(writer, sourceCol.ColumnName, targetType);
                }
                else
                {
                    writer.Append(Quote(sourceCol.ColumnName));
                }
                break;

            case AbstractUnionViewProjectionExpression.StringLiteral literal:
                EmitStringLiteralWithCast(writer, literal.Value, targetType);
                break;

            case AbstractUnionViewProjectionExpression.Int16Literal literal:
                EmitInt16LiteralWithCast(writer, literal.Value, targetType);
                break;

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(expr),
                    expr,
                    "Unsupported projection expression"
                );
        }
    }

    /// <summary>
    /// Emits hard-coded <c>CREATE VIEW</c> statements for the four people authorization views
    /// in the <c>auth</c> schema. These views map <c>SourceEducationOrganizationId</c> to person
    /// <c>DocumentId</c> values through their respective association tables and the EdOrg hierarchy.
    /// </summary>
    /// <remarks>
    /// Views are emitted in alphabetical order by name:
    /// <list type="number">
    ///   <item><c>auth.EducationOrganizationIdToContactDocumentId</c></item>
    ///   <item><c>auth.EducationOrganizationIdToStaffDocumentId</c></item>
    ///   <item><c>auth.EducationOrganizationIdToStudentDocumentId</c></item>
    ///   <item><c>auth.EducationOrganizationIdToStudentDocumentIdThroughResponsibility</c></item>
    /// </list>
    /// The definitions are hard-coded because people types are rarely added/modified and their
    /// join structures are not easily generalizable (e.g., Staff joins against two association
    /// tables; Contact goes through Student). See <c>auth.md</c> ("People auth views") for design.
    /// </remarks>
    private void EmitPeopleAuthViews(
        SqlWriter writer,
        AuthEdOrgHierarchy? authHierarchy,
        IReadOnlyList<ConcreteResourceModel> concreteResources
    )
    {
        // Guard: skip when there is no auth hierarchy table or the model does not include all
        // association resources the people auth views join against. This is intentional for
        // synthetic/partial test models. Emitting views that reference nonexistent auth objects or
        // tables would cause SQL deployment failures.
        if (
            !AuthObjectDefinitions.GetPeopleAuthViewAvailability(authHierarchy, concreteResources).IsAvailable
        )
        {
            return;
        }

        foreach (var view in AuthObjectDefinitions.PeopleAuthViews)
        {
            EmitPeopleAuthView(writer, view);
        }
    }

    /// <summary>
    /// Emits the <c>CREATE VIEW</c> statements for the four <c>ReadChanges</c> authorization views
    /// in the <c>auth</c> schema, rendered from
    /// <see cref="AuthObjectDefinitions.ReadChangesAuthViews"/>. Each view unions
    /// current-association arms with tracked-change (<c>tracked_changes_edfi.*</c>) arms — combined
    /// with <c>UNION</c>, not <c>UNION ALL</c>, so duplicate authorization pairs are eliminated —
    /// against the current EdOrg hierarchy. Used only by <c>ReadChanges</c> authorization for
    /// Change Query <c>/deletes</c> and <c>/keyChanges</c>.
    /// </summary>
    /// <remarks>
    /// Guarded by the same prerequisites as <see cref="EmitPeopleAuthViews"/> — the auth hierarchy
    /// and all five PrimaryAssociation resources must be present — plus the five
    /// <c>tracked_changes_edfi</c> association tables the tracked arms join, so a synthetic /
    /// partial model set without the tracked-change inventory never emits views referencing
    /// nonexistent tables. Must be emitted after the people auth views (the current/current arms
    /// select from them) and after the tracked-change tables.
    /// </remarks>
    private void EmitReadChangesAuthViews(
        SqlWriter writer,
        AuthEdOrgHierarchy? authHierarchy,
        IReadOnlyList<ConcreteResourceModel> concreteResources,
        IReadOnlyList<TrackedChangeTableInfo> trackedChangeTables
    )
    {
        if (
            !AuthObjectDefinitions.GetPeopleAuthViewAvailability(authHierarchy, concreteResources).IsAvailable
            || !AuthObjectDefinitions.HasReadChangesTrackedChangeTables(trackedChangeTables)
        )
        {
            return;
        }

        foreach (var view in AuthObjectDefinitions.ReadChangesAuthViews)
        {
            EmitPeopleAuthView(writer, view);
        }
    }

    /// <summary>
    /// Emits a single people auth view from its shared <see cref="AuthViewDefinition"/>: header,
    /// arms joined by the view's set-operator, and trailing terminator.
    /// </summary>
    private void EmitPeopleAuthView(SqlWriter writer, AuthViewDefinition view)
    {
        EmitViewHeader(writer, view.View);

        for (int i = 0; i < view.Arms.Count; i++)
        {
            if (i > 0)
            {
                writer.AppendLine(SetOperatorKeyword(view));
            }
            EmitPeopleAuthViewArm(writer, view.Arms[i]);
        }

        writer.AppendLine(";");
        writer.AppendLine();
    }

    /// <summary>
    /// Emits a single <c>SELECT [DISTINCT] ... FROM ... INNER JOIN ...</c> arm of a people auth view.
    /// </summary>
    private void EmitPeopleAuthViewArm(SqlWriter writer, AuthViewArm arm)
    {
        writer.AppendLine(arm.SelectDistinct ? "SELECT DISTINCT" : "SELECT");
        using (writer.Indent())
        {
            for (int j = 0; j < arm.OutputColumns.Count; j++)
            {
                var column = arm.OutputColumns[j];
                var rename = column.OutputName is { } outputName ? $" AS {Quote(outputName)}" : string.Empty;
                var trailing = j < arm.OutputColumns.Count - 1 ? "," : string.Empty;
                writer.AppendLine($"{column.Alias}.{Quote(column.Column)}{rename}{trailing}");
            }
        }
        writer.AppendLine($"FROM {Quote(arm.SourceTable)} {arm.SourceAlias}");
        foreach (var join in arm.Joins)
        {
            var predicates = string.Join(
                " AND ",
                join.On.Select(p =>
                    $"{p.LeftAlias}.{Quote(p.LeftColumn)} = {p.RightAlias}.{Quote(p.RightColumn)}"
                )
            );
            writer.AppendLine($"INNER JOIN {Quote(join.Table)} {join.Alias} ON {predicates}");
        }
    }

    private static string SetOperatorKeyword(AuthViewDefinition view) =>
        view.ArmsSetOperator switch
        {
            AuthViewSetOperator.Union => "UNION",
            AuthViewSetOperator.UnionAll => "UNION ALL",
            AuthViewSetOperator.None => throw new InvalidOperationException(
                $"Auth view '{view.View.Schema.Value}.{view.View.Name}' has multiple arms but "
                    + $"ArmsSetOperator is {nameof(AuthViewSetOperator.None)}."
            ),
            _ => throw new ArgumentOutOfRangeException(
                nameof(view),
                view.ArmsSetOperator,
                "Unsupported AuthViewSetOperator."
            ),
        };

    /// <summary>
    /// Emits the dialect-specific <c>CREATE VIEW</c> header: an optional <c>GO</c> batch separator
    /// (MSSQL) followed by <c>CREATE OR REPLACE VIEW</c> / <c>CREATE OR ALTER VIEW</c> and <c> AS</c>.
    /// </summary>
    /// <param name="writer">The SQL writer.</param>
    /// <param name="viewName">The schema-qualified view name (quoted internally).</param>
    private void EmitViewHeader(SqlWriter writer, DbTableName viewName)
    {
        if (_dialect.ViewCreationPattern == DdlPattern.CreateOrAlter)
        {
            writer.AppendLine("GO");
        }

        var createKeyword = _dialect.ViewCreationPattern switch
        {
            DdlPattern.CreateOrReplace => "CREATE OR REPLACE VIEW",
            DdlPattern.CreateOrAlter => "CREATE OR ALTER VIEW",
            _ => throw new InvalidOperationException(
                $"Unsupported view creation pattern: {_dialect.ViewCreationPattern}."
            ),
        };

        writer.Append(createKeyword);
        writer.Append(" ");
        writer.Append(Quote(viewName));
        writer.AppendLine(" AS");
    }

    /// <summary>
    /// Emits a string literal with dialect-specific CAST expression.
    /// </summary>
    private void EmitStringLiteralWithCast(SqlWriter writer, string value, RelationalScalarType targetType)
    {
        var sqlType = _dialect.RenderColumnType(targetType);

        if (_dialect.Rules.Dialect == SqlDialect.Pgsql)
        {
            // PostgreSQL: 'literal'::type
            writer.Append("'");
            writer.Append(SqlDialectBase.EscapeSingleQuote(value));
            writer.Append("'::");
            writer.Append(sqlType);
        }
        else
        {
            // SQL Server: CAST(N'literal' AS type)
            writer.Append("CAST(N'");
            writer.Append(SqlDialectBase.EscapeSingleQuote(value));
            writer.Append("' AS ");
            writer.Append(sqlType);
            writer.Append(")");
        }
    }

    /// <summary>
    /// Emits a 16-bit integer literal with dialect-specific CAST expression.
    /// </summary>
    private void EmitInt16LiteralWithCast(SqlWriter writer, short value, RelationalScalarType targetType)
    {
        var sqlType = _dialect.RenderColumnType(targetType);
        var literal = _dialect.RenderSmallintLiteral(value);

        if (_dialect.Rules.Dialect == SqlDialect.Pgsql)
        {
            // PostgreSQL: literal::type
            writer.Append(literal);
            writer.Append("::");
            writer.Append(sqlType);
        }
        else
        {
            // SQL Server: CAST(literal AS type)
            writer.Append("CAST(");
            writer.Append(literal);
            writer.Append(" AS ");
            writer.Append(sqlType);
            writer.Append(")");
        }
    }

    /// <summary>
    /// Emits a column reference with a dialect-specific CAST to the target type.
    /// Used when a source column's type differs from the view's canonical output type.
    /// </summary>
    private void EmitColumnWithCast(
        SqlWriter writer,
        DbColumnName columnName,
        RelationalScalarType targetType
    )
    {
        var sqlType = _dialect.RenderColumnType(targetType);

        if (_dialect.Rules.Dialect == SqlDialect.Pgsql)
        {
            // PostgreSQL: "ColumnName"::type
            writer.Append(Quote(columnName));
            writer.Append("::");
            writer.Append(sqlType);
        }
        else
        {
            // SQL Server: CAST([ColumnName] AS type)
            writer.Append("CAST(");
            writer.Append(Quote(columnName));
            writer.Append(" AS ");
            writer.Append(sqlType);
            writer.Append(")");
        }
    }

    private static IReadOnlyDictionary<DbTableName, DbTableModel> BuildTableModelLookup(
        IReadOnlyList<ConcreteResourceModel> concreteResources,
        IReadOnlyList<AbstractIdentityTableInfo> abstractIdentityTables
    )
    {
        Dictionary<DbTableName, DbTableModel> tableModelsByTableName = [];

        foreach (var resource in concreteResources)
        {
            foreach (var table in resource.RelationalModel.TablesInDependencyOrder)
            {
                tableModelsByTableName[table.Table] = table;
            }
        }

        foreach (var tableModel in abstractIdentityTables.Select(a => a.TableModel))
        {
            tableModelsByTableName[tableModel.Table] = tableModel;
        }

        return tableModelsByTableName;
    }

    private static IReadOnlyList<DbColumnName> GetStoredColumnsForDocumentStamping(
        DbTableModel tableModel,
        string triggerName
    )
    {
        // Exclude the backend-owned version mirror and authoritative timestamps: they are stamp targets, not client
        // content, so a stamp-only mirror update must not be treated as a representation change. This
        // matches change-queries.md invariant #5 (a row that differs only in stamp
        // columns has not changed) and keeps mirror columns out of the no-op diff predicate.
        var storedColumns = tableModel
            .Columns.Where(column =>
                column.Storage is ColumnStorage.Stored
                && column.Kind
                    is not (
                        ColumnKind.MirroredContentVersion
                        or ColumnKind.AuthoritativeContentLastModifiedAt
                        or ColumnKind.AuthoritativeContentCreatedAt
                    )
            )
            .Select(column => column.ColumnName)
            .ToArray();

        if (storedColumns.Length == 0)
        {
            throw new InvalidOperationException(
                $"DocumentStamping trigger '{triggerName}' requires at least one stored column on table '{tableModel.Table.Schema.Value}.{tableModel.Table.Name}'."
            );
        }

        return storedColumns;
    }

    private static IReadOnlyList<DbColumnName> GetKeyColumnsForDocumentStamping(
        DbTableModel tableModel,
        string triggerName
    )
    {
        var keyColumns = tableModel.Key.Columns.Select(column => column.ColumnName).ToArray();

        if (keyColumns.Length == 0)
        {
            throw new InvalidOperationException(
                $"DocumentStamping trigger '{triggerName}' requires at least one key column on table '{tableModel.Table.Schema.Value}.{tableModel.Table.Name}'."
            );
        }

        return keyColumns;
    }

    private void EmitMssqlJoinConjunction(
        SqlWriter writer,
        string leftAlias,
        string rightAlias,
        IReadOnlyList<DbColumnName> keyColumns
    )
    {
        for (int i = 0; i < keyColumns.Count; i++)
        {
            if (i > 0)
            {
                writer.Append(" AND ");
            }

            var quotedColumn = Quote(keyColumns[i]);
            writer.Append(leftAlias);
            writer.Append(".");
            writer.Append(quotedColumn);
            writer.Append(" = ");
            writer.Append(rightAlias);
            writer.Append(".");
            writer.Append(quotedColumn);
        }
    }

    private void EmitMssqlColumnValueDiffDisjunction(
        SqlWriter writer,
        DbTableModel tableModel,
        string leftAlias,
        string rightAlias,
        IReadOnlyList<DbColumnName> columns
    )
    {
        for (int i = 0; i < columns.Count; i++)
        {
            if (i > 0)
            {
                writer.Append(" OR ");
            }

            EmitMssqlColumnValueDiffPredicate(writer, tableModel, leftAlias, rightAlias, columns[i]);
        }
    }

    private void EmitMssqlColumnValueDiffPredicate(
        SqlWriter writer,
        DbTableModel tableModel,
        string leftAlias,
        string rightAlias,
        DbColumnName columnName
    )
    {
        var quotedColumn = Quote(columnName);
        MssqlTriggerDiffEmitter.EmitNullSafeNotEqual(
            writer,
            leftAlias,
            quotedColumn,
            rightAlias,
            quotedColumn,
            GetScalarKind(tableModel, columnName)
        );
    }

    private static ScalarKind? GetScalarKind(DbTableModel tableModel, DbColumnName columnName)
    {
        var columnModel = tableModel.Columns.FirstOrDefault(column => column.ColumnName == columnName);

        if (columnModel is null)
        {
            throw new InvalidOperationException(
                $"Column '{columnName.Value}' was not found on table '{tableModel.Table.Schema.Value}.{tableModel.Table.Name}'."
            );
        }

        return columnModel.ScalarType?.Kind;
    }

    /// <summary>
    /// Resolves the primary key constraint name, falling back to a conventional default when unset.
    /// </summary>
    private string ResolvePrimaryKeyConstraintName(DbTableModel table)
    {
        return string.IsNullOrWhiteSpace(table.Key.ConstraintName)
            ? _dialect.Rules.ShortenIdentifier($"PK_{table.Table.Schema.Value}_{table.Table.Name}")
            : table.Key.ConstraintName;
    }

    /// <summary>
    /// Quotes a raw identifier using the configured dialect.
    /// </summary>
    private string Quote(string identifier) => _dialect.QuoteIdentifier(identifier);

    /// <summary>
    /// Quotes a schema name using the configured dialect.
    /// </summary>
    private string Quote(DbSchemaName schema) => _dialect.QuoteIdentifier(schema.Value);

    /// <summary>
    /// Quotes a fully-qualified table name using the configured dialect.
    /// </summary>
    private string Quote(DbTableName table) => _dialect.QualifyTable(table);

    /// <summary>
    /// Quotes a column name using the configured dialect.
    /// </summary>
    private string Quote(DbColumnName column) => _dialect.QuoteIdentifier(column.Value);

    /// <summary>
    /// Quotes a trigger name using the configured dialect.
    /// </summary>
    private string Quote(DbTriggerName trigger) => _dialect.QuoteIdentifier(trigger.Value);

    /// <summary>
    /// Formats the qualified <c>dms.ChangeVersionSequence</c> name for the current dialect.
    /// </summary>
    private string FormatSequenceName()
    {
        return $"{Quote(DmsTableNames.Document.Schema)}.{Quote(DmsTableNames.ChangeVersionSequence)}";
    }
}
