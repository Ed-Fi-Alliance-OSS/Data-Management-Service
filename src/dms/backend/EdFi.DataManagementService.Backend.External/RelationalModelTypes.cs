// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

namespace EdFi.DataManagementService.Backend.External;

/// <summary>
/// Identifies a resource by project and resource name.
/// </summary>
/// <param name="ProjectName">The logical project name (e.g., <c>Ed-Fi</c>).</param>
/// <param name="ResourceName">The logical resource name (e.g., <c>School</c>).</param>
public readonly record struct QualifiedResourceName(string ProjectName, string ResourceName);

/// <summary>
/// Represents a physical database schema name.
/// </summary>
/// <param name="Value">The normalized schema identifier.</param>
public readonly record struct DbSchemaName(string Value);

/// <summary>
/// Represents a fully qualified physical table name.
/// </summary>
/// <param name="Schema">The schema containing the table.</param>
/// <param name="Name">The unqualified table name.</param>
public readonly record struct DbTableName(DbSchemaName Schema, string Name)
{
    /// <summary>
    /// Returns the qualified table name as <c>schema.table</c>.
    /// </summary>
    public override string ToString() => $"{Schema.Value}.{Name}";
}

/// <summary>
/// Represents a physical database column name.
/// </summary>
/// <param name="Value">The column identifier.</param>
public readonly record struct DbColumnName(string Value);

/// <summary>
/// Classifies the storage strategy for a resource.
/// </summary>
public enum ResourceStorageKind
{
    /// <summary>
    /// Default: per-project schema tables (root + child + _ext).
    /// </summary>
    RelationalTables,

    /// <summary>
    /// Descriptor resources stored in shared <c>dms.Descriptor</c>.
    /// </summary>
    SharedDescriptorTable,
}

/// <summary>
/// Classifies the semantic role of a derived column within a table.
/// </summary>
public enum ColumnKind
{
    /// <summary>
    /// A scalar value projected from the request JSON document.
    /// </summary>
    Scalar,

    /// <summary>
    /// A foreign key to another document (stored as <c>DocumentId</c>).
    /// </summary>
    DocumentFk,

    /// <summary>
    /// An Int32 foreign key to the independently allocated <c>dms.Descriptor.DescriptorId</c>.
    /// </summary>
    DescriptorFk,

    /// <summary>
    /// The array ordering column used to preserve element order within collection tables.
    /// </summary>
    Ordinal,

    /// <summary>
    /// The stable physical row identifier for a persisted collection or extension child collection row.
    /// </summary>
    CollectionKey,

    /// <summary>
    /// A key-part column inherited from an ancestor scope (e.g., root document id and parent ordinals).
    /// </summary>
    ParentKeyPart,

    /// <summary>
    /// A synthesized root-table column that mirrors <c>dms.Document.ContentVersion</c> for the row,
    /// enabling row-local change-version range filters without joining <c>dms.Document</c>. Has no
    /// source JSONPath and no target resource; set by the write path when the API creates the document,
    /// otherwise maintained by document-stamping triggers, and excluded from client-writable projections.
    /// </summary>
    MirroredContentVersion,

    /// <summary>
    /// The authoritative last-modified timestamp for the resource row. Has no source JSONPath or
    /// target resource; set by the write path when the API creates the document, otherwise maintained by
    /// stamping triggers, and excluded from client-writable projections.
    /// </summary>
    AuthoritativeContentLastModifiedAt,

    /// <summary>
    /// The authoritative creation timestamp for the current lifetime of the resource row. Has no source
    /// JSONPath or target resource; set on insert, by the write path when the API creates the document and
    /// otherwise by the owner's stamping trigger, never client-writable, and excluded from JSON
    /// reconstitution and representation (no-op) comparisons.
    /// </summary>
    AuthoritativeContentCreatedAt,
}

/// <summary>
/// The dialect-neutral scalar type categories used by the derived relational model.
/// </summary>
public enum ScalarKind
{
    /// <summary>
    /// A string value (<c>varchar</c>/<c>nvarchar</c>) with optional max length metadata.
    /// </summary>
    String,

    /// <summary>
    /// A 32-bit integer (<c>int</c>).
    /// </summary>
    Int32,

    /// <summary>
    /// A 64-bit integer (<c>bigint</c>).
    /// </summary>
    Int64,

    /// <summary>
    /// A fixed-precision decimal (<c>decimal(p,s)</c>).
    /// </summary>
    Decimal,

    /// <summary>
    /// A boolean value.
    /// </summary>
    Boolean,

    /// <summary>
    /// A date-only value.
    /// </summary>
    Date,

    /// <summary>
    /// A date-time value.
    /// </summary>
    DateTime,

    /// <summary>
    /// A time-only value.
    /// </summary>
    Time,

    /// <summary>
    /// A 16-bit integer (<c>smallint</c>). Model-only: never produced from ApiSchema. Used for
    /// payload columns such as the abstract identity table's <c>ResourceKeyId</c>.
    /// </summary>
    Int16,
}

/// <summary>
/// Supported referential actions for derived foreign keys (a constrained cross-dialect subset).
/// </summary>
public enum ReferentialAction
{
    /// <summary>
    /// No action on update/delete.
    /// </summary>
    NoAction,

    /// <summary>
    /// Cascading behavior on update/delete.
    /// </summary>
    Cascade,

    /// <summary>
    /// Reject the update/delete when referencing rows exist, checked immediately with a single probe per
    /// foreign key. Used for safety-net foreign keys whose referencing rows the application removes first
    /// (the resource root and <c>dms.Descriptor</c> rows that reference <c>dms.Document</c>). PostgreSQL
    /// renders <c>RESTRICT</c>; <c>NO ACTION</c> there performs an extra parent re-check per foreign key
    /// because its check is deferred to the end of the statement. SQL Server has no <c>RESTRICT</c> and
    /// renders <c>NO ACTION</c>, which is already a single immediate probe compiled into the parent's
    /// DELETE plan.
    /// </summary>
    Restrict,
}

/// <summary>
/// Describes the storage type metadata for a scalar column.
/// </summary>
/// <param name="Kind">The scalar kind category.</param>
/// <param name="MaxLength">Maximum string length when <paramref name="Kind"/> is <see cref="ScalarKind.String"/>.</param>
/// <param name="Decimal">Precision and scale when <paramref name="Kind"/> is <see cref="ScalarKind.Decimal"/>.</param>
public sealed record RelationalScalarType(
    ScalarKind Kind,
    int? MaxLength = null,
    (int Precision, int Scale)? Decimal = null
);

/// <summary>
/// A segment of a canonical JSONPath expression used by the relational model builder.
/// </summary>
public abstract record JsonPathSegment
{
    /// <summary>
    /// A property segment (<c>.propertyName</c>).
    /// </summary>
    public sealed record Property(string Name) : JsonPathSegment;

    /// <summary>
    /// An array wildcard segment (<c>[*]</c>).
    /// </summary>
    public sealed record AnyArrayElement : JsonPathSegment;
}

/// <summary>
/// A canonical JSONPath expression along with its structured segment representation.
/// </summary>
/// <param name="Canonical">The canonical JSONPath string.</param>
/// <param name="Segments">The parsed segment sequence.</param>
public readonly record struct JsonPathExpression(string Canonical, IReadOnlyList<JsonPathSegment> Segments);

/// <summary>
/// The derived relational model for a single concrete resource.
/// </summary>
/// <param name="Resource">The logical resource identifier.</param>
/// <param name="PhysicalSchema">
/// The owning project schema. For shared-storage resources (e.g., descriptors), this can differ from
/// <paramref name="Root"/>'s <c>Table.Schema</c>; consumers must use each table's schema when emitting DDL.
/// </param>
/// <param name="StorageKind">The storage strategy for the resource.</param>
/// <param name="Root">The root table (<c>$</c>) for the resource.</param>
/// <param name="TablesInDependencyOrder">
/// Tables ordered in dependency order (root first, then child collection tables).
/// This order is used for both read reconstitution and write flattening.
/// </param>
/// <param name="DocumentReferenceBindings">Document reference bindings derived from metadata.</param>
/// <param name="DescriptorEdgeSources">Descriptor edge bindings derived from metadata.</param>
public sealed record RelationalResourceModel(
    QualifiedResourceName Resource,
    DbSchemaName PhysicalSchema,
    ResourceStorageKind StorageKind,
    DbTableModel Root,
    IReadOnlyList<DbTableModel> TablesInDependencyOrder,
    IReadOnlyList<DocumentReferenceBinding> DocumentReferenceBindings,
    IReadOnlyList<DescriptorEdgeSource> DescriptorEdgeSources
)
{
    /// <summary>
    /// Per-resource equality-constraint diagnostics for key-unification classification.
    /// </summary>
    public KeyUnificationEqualityConstraintDiagnostics KeyUnificationEqualityConstraints { get; init; } =
        KeyUnificationEqualityConstraintDiagnostics.Empty;

    /// <summary>
    /// Per-resource diagnostics for descriptor FK storage de-duplication.
    /// </summary>
    public IReadOnlyList<DescriptorForeignKeyDeduplication> DescriptorForeignKeyDeduplications { get; init; } =
    [];

    /// <summary>
    /// Per-resource diagnostics for decimal properties that fell back to default precision/scale.
    /// </summary>
    public IReadOnlyList<DecimalPrecisionFallback> DecimalPrecisionFallbacks { get; init; } = [];
}

/// <summary>
/// The model for a physical table derived from a JSONPath scope.
/// </summary>
/// <param name="Table">The physical table name.</param>
/// <param name="JsonScope">
/// The owning JSONPath scope for rows in this table (e.g., <c>$</c> for the root table or
/// <c>$.addresses[*]</c> for a collection table).
/// </param>
/// <param name="Key">The primary key definition for the physical row.</param>
/// <param name="Columns">All columns in the table, including key parts and derived scalar/FK columns.</param>
/// <param name="Constraints">Derived constraints (FKs, unique constraints, etc.).</param>
public sealed record DbTableModel(
    DbTableName Table,
    JsonPathExpression JsonScope,
    TableKey Key,
    IReadOnlyList<DbColumnModel> Columns,
    IReadOnlyList<TableConstraint> Constraints
)
{
    /// <summary>
    /// Per-table key-unification classes in deterministic order.
    /// </summary>
    public IReadOnlyList<KeyUnificationClass> KeyUnificationClasses { get; init; } = [];

    /// <summary>
    /// Explicit table identity metadata used by downstream consumers to distinguish physical row identity,
    /// root-scope locators, immediate parent-scope locators, and semantic-identity bindings without
    /// inferring them from key shape or column naming conventions.
    /// </summary>
    public DbTableIdentityMetadata IdentityMetadata { get; init; } = DbTableIdentityMetadata.Empty;
}

/// <summary>
/// Classifies the physical role of a derived table.
/// </summary>
public enum DbTableKind
{
    /// <summary>
    /// No explicit classification has been assigned yet.
    /// </summary>
    Unspecified,

    /// <summary>
    /// The resource root table at JSON scope <c>$</c>.
    /// </summary>
    Root,

    /// <summary>
    /// A persisted multi-row base-resource table, such as a collection or repeated common-type scope.
    /// </summary>
    Collection,

    /// <summary>
    /// A root-scope extension table aligned to the resource root row.
    /// </summary>
    RootExtension,

    /// <summary>
    /// A collection/common-type extension scope table aligned to the owning base collection row.
    /// </summary>
    CollectionExtensionScope,

    /// <summary>
    /// A persisted extension child collection table under an <c>_ext</c> scope.
    /// </summary>
    ExtensionCollection,
}

/// <summary>
/// Captures which compilation path produced a table's semantic-identity bindings.
/// </summary>
public enum CollectionSemanticIdentitySource
{
    /// <summary>
    /// No semantic-identity source has been recorded.
    /// </summary>
    Unspecified,

    /// <summary>
    /// Semantic identity came from <c>arrayUniquenessConstraints</c>.
    /// </summary>
    ArrayUniquenessConstraint,

    /// <summary>
    /// Semantic identity came from the single qualifying reference-derived fallback.
    /// </summary>
    ReferenceFallback,
}

/// <summary>
/// Explicit physical identity metadata for one derived table.
/// </summary>
/// <param name="TableKind">The physical role of the table in the derived model.</param>
/// <param name="PhysicalRowIdentityColumns">
/// The columns whose values identify the persisted physical row independently of sibling ordering.
/// </param>
/// <param name="RootScopeLocatorColumns">
/// The columns that locate the owning root document scope for this table's rows.
/// </param>
/// <param name="ImmediateParentScopeLocatorColumns">
/// The columns that locate the immediately owning scope row for this table's rows.
/// Empty only for resource root tables.
/// </param>
/// <param name="SemanticIdentityBindings">
/// The ordered semantic-identity bindings for persisted multi-item collection scopes.
/// </param>
public sealed record DbTableIdentityMetadata(
    DbTableKind TableKind,
    IReadOnlyList<DbColumnName> PhysicalRowIdentityColumns,
    IReadOnlyList<DbColumnName> RootScopeLocatorColumns,
    IReadOnlyList<DbColumnName> ImmediateParentScopeLocatorColumns,
    IReadOnlyList<CollectionSemanticIdentityBinding> SemanticIdentityBindings
)
{
    /// <summary>
    /// The authoritative compilation path that produced <see cref="SemanticIdentityBindings"/>.
    /// </summary>
    public CollectionSemanticIdentitySource SemanticIdentitySource { get; init; } =
        CollectionSemanticIdentitySource.Unspecified;

    /// <summary>
    /// Empty identity metadata for tables that have not been classified yet.
    /// </summary>
    public static DbTableIdentityMetadata Empty { get; } = new(DbTableKind.Unspecified, [], [], [], []);
}

/// <summary>
/// Maps one compiled semantic-identity member path to its physical storage column.
/// </summary>
/// <param name="RelativePath">
/// The canonical scope-relative JSONPath for the semantic-identity member, in compiled order.
/// </param>
/// <param name="ColumnName">The physical storage column that binds the semantic-identity member.</param>
public sealed record CollectionSemanticIdentityBinding(
    JsonPathExpression RelativePath,
    DbColumnName ColumnName
);

/// <summary>
/// Describes one key-unification class on a table.
/// </summary>
/// <param name="CanonicalColumn">The canonical stored source-of-truth column.</param>
/// <param name="MemberPathColumns">The ordered member path columns in the class.</param>
public sealed record KeyUnificationClass(
    DbColumnName CanonicalColumn,
    IReadOnlyList<DbColumnName> MemberPathColumns
);

/// <summary>
/// Ignore reasons for key-unification equality constraints.
/// </summary>
public enum KeyUnificationIgnoredReason
{
    /// <summary>
    /// Endpoint bindings resolved to different physical tables.
    /// </summary>
    CrossTable,
}

/// <summary>
/// One resolved endpoint binding for key-unification diagnostics.
/// </summary>
/// <param name="Table">The physical table containing the endpoint binding column.</param>
/// <param name="Column">The endpoint binding column.</param>
public sealed record KeyUnificationEndpointBinding(DbTableName Table, DbColumnName Column);

/// <summary>
/// Applied equality-constraint diagnostic entry.
/// </summary>
/// <param name="EndpointAPath">Canonical endpoint-a path (ordinal minimum).</param>
/// <param name="EndpointBPath">Canonical endpoint-b path (ordinal maximum).</param>
/// <param name="Table">The table owning both endpoint bindings.</param>
/// <param name="EndpointAColumn">Endpoint-a binding column.</param>
/// <param name="EndpointBColumn">Endpoint-b binding column.</param>
/// <param name="CanonicalColumn">The resolved canonical storage column for the applied class.</param>
public sealed record KeyUnificationAppliedConstraint(
    JsonPathExpression EndpointAPath,
    JsonPathExpression EndpointBPath,
    DbTableName Table,
    DbColumnName EndpointAColumn,
    DbColumnName EndpointBColumn,
    DbColumnName CanonicalColumn
);

/// <summary>
/// Redundant equality-constraint diagnostic entry.
/// </summary>
/// <param name="EndpointAPath">Canonical endpoint-a path (ordinal minimum).</param>
/// <param name="EndpointBPath">Canonical endpoint-b path (ordinal maximum).</param>
/// <param name="Binding">The shared endpoint binding for both paths.</param>
public sealed record KeyUnificationRedundantConstraint(
    JsonPathExpression EndpointAPath,
    JsonPathExpression EndpointBPath,
    KeyUnificationEndpointBinding Binding
);

/// <summary>
/// Ignored equality-constraint diagnostic entry.
/// </summary>
/// <param name="EndpointAPath">Canonical endpoint-a path (ordinal minimum).</param>
/// <param name="EndpointBPath">Canonical endpoint-b path (ordinal maximum).</param>
/// <param name="Reason">The deterministic ignore reason.</param>
/// <param name="EndpointABinding">Endpoint-a resolved binding.</param>
/// <param name="EndpointBBinding">Endpoint-b resolved binding.</param>
public sealed record KeyUnificationIgnoredConstraint(
    JsonPathExpression EndpointAPath,
    JsonPathExpression EndpointBPath,
    KeyUnificationIgnoredReason Reason,
    KeyUnificationEndpointBinding EndpointABinding,
    KeyUnificationEndpointBinding EndpointBBinding
);

/// <summary>
/// Aggregate ignored-entry count by reason.
/// </summary>
/// <param name="Reason">The ignore reason.</param>
/// <param name="Count">The number of ignored entries with this reason.</param>
public sealed record KeyUnificationIgnoredByReasonEntry(KeyUnificationIgnoredReason Reason, int Count);

/// <summary>
/// Skipped equality-constraint diagnostic entry, recorded when one or both endpoint binding paths
/// could not be resolved to any physical column.
/// </summary>
/// <param name="SourcePath">The source (left) endpoint JSONPath.</param>
/// <param name="TargetPath">The target (right) endpoint JSONPath.</param>
/// <param name="UnresolvedEndpoint">Which endpoint(s) were unresolved: "source", "target", or "both".</param>
public sealed record KeyUnificationSkippedConstraint(
    JsonPathExpression SourcePath,
    JsonPathExpression TargetPath,
    string UnresolvedEndpoint
);

/// <summary>
/// Per-resource key-unification equality-constraint diagnostics.
/// </summary>
/// <param name="Applied">Applied same-table constraints.</param>
/// <param name="Redundant">Redundant same-binding constraints.</param>
/// <param name="Ignored">Ignored constraints (for v1: cross-table only).</param>
/// <param name="IgnoredByReason">Aggregate ignored counts by reason.</param>
/// <param name="Skipped">Constraints skipped because endpoint binding paths were unresolved.</param>
public sealed record KeyUnificationEqualityConstraintDiagnostics(
    IReadOnlyList<KeyUnificationAppliedConstraint> Applied,
    IReadOnlyList<KeyUnificationRedundantConstraint> Redundant,
    IReadOnlyList<KeyUnificationIgnoredConstraint> Ignored,
    IReadOnlyList<KeyUnificationIgnoredByReasonEntry> IgnoredByReason,
    IReadOnlyList<KeyUnificationSkippedConstraint> Skipped
)
{
    /// <summary>
    /// Empty diagnostics payload.
    /// </summary>
    public static KeyUnificationEqualityConstraintDiagnostics Empty { get; } = new([], [], [], [], []);
}

/// <summary>
/// Descriptor FK de-duplication diagnostics for one storage-column group.
/// </summary>
/// <param name="Table">The table where descriptor FK storage de-duplication was applied.</param>
/// <param name="StorageColumn">
/// The final storage column that receives the single emitted descriptor FK constraint.
/// </param>
/// <param name="BindingColumns">
/// The descriptor binding/path columns that mapped to <paramref name="StorageColumn"/> (ordinal sorted).
/// </param>
public sealed record DescriptorForeignKeyDeduplication(
    DbTableName Table,
    DbColumnName StorageColumn,
    IReadOnlyList<DbColumnName> BindingColumns
);

/// <summary>
/// Diagnostic entry for a decimal property that fell back to the default precision/scale
/// because validation metadata was missing or incomplete.
/// </summary>
/// <param name="SourcePath">The canonical JSONPath of the decimal property.</param>
/// <param name="Reason">Why the fallback occurred: "missing" or "incomplete".</param>
public sealed record DecimalPrecisionFallback(JsonPathExpression SourcePath, string Reason);

/// <summary>
/// Primary key definition for a derived table.
/// </summary>
/// <param name="ConstraintName">The physical primary-key constraint name.</param>
/// <param name="Columns">The key columns in order.</param>
public sealed record TableKey(string ConstraintName, IReadOnlyList<DbKeyColumn> Columns);

/// <summary>
/// A primary-key column and its semantic role.
/// </summary>
/// <param name="ColumnName">The physical column name.</param>
/// <param name="Kind">The key column kind.</param>
public sealed record DbKeyColumn(DbColumnName ColumnName, ColumnKind Kind);

/// <summary>
/// Discriminated union describing how a derived table column is physically stored.
/// <list type="bullet">
/// <item><see cref="Stored"/> — the column is directly stored.</item>
/// <item><see cref="UnifiedAlias"/> — the column is a generated (persisted computed) alias
/// over a canonical stored column, optionally gated by a presence column.</item>
/// </list>
/// </summary>
public abstract record ColumnStorage
{
    /// <summary>
    /// Column is physically stored.
    /// </summary>
    public sealed record Stored : ColumnStorage;

    /// <summary>
    /// Column is a generated alias over a canonical stored column, optionally presence-gated.
    /// </summary>
    /// <param name="CanonicalColumn">Canonical stored column on the same table.</param>
    /// <param name="PresenceColumn">Optional presence-gate column on the same table.</param>
    public sealed record UnifiedAlias(DbColumnName CanonicalColumn, DbColumnName? PresenceColumn)
        : ColumnStorage;
}

/// <summary>
/// A derived table column definition.
/// </summary>
/// <param name="ColumnName">The physical column name.</param>
/// <param name="Kind">The semantic role for the column.</param>
/// <param name="ScalarType">The scalar type metadata (when applicable).</param>
/// <param name="IsNullable">Whether the column allows NULL.</param>
/// <param name="SourceJsonPath">The JSONPath that sources the column value (when applicable).</param>
/// <param name="TargetResource">The referenced resource type for FK columns (when applicable).</param>
/// <param name="Storage">Storage metadata for bind-vs-storage behavior.</param>
/// <param name="IsWritable">
/// Whether this stored column is writable by write-plan compilation. Defaults to
/// <see langword="true" /> for <see cref="ColumnStorage.Stored"/> columns and
/// <see langword="false" /> for <see cref="ColumnStorage.UnifiedAlias"/> columns.
/// </param>
/// <param name="UsesSqlServerIdentityCollation">
/// True only for generated SQL Server string columns that store or copy identity values. When true,
/// DDL generation appends the <see cref="IdentityEqualityContract.IdentityTextCollation"/> to stored
/// columns, and runtime comparer selection uses <see cref="IdentityEqualityContract.ComparerFor"/>.
/// Unified aliases over a flagged canonical column carry the flag for comparer selection only; their
/// effective collation is the canonical column's. Ordinary non-identity string payload columns leave
/// this false and inherit the database default collation.
/// </param>
public sealed record DbColumnModel(
    DbColumnName ColumnName,
    ColumnKind Kind,
    RelationalScalarType? ScalarType,
    bool IsNullable,
    JsonPathExpression? SourceJsonPath,
    QualifiedResourceName? TargetResource,
    ColumnStorage Storage,
    bool UsesSqlServerIdentityCollation = false
)
{
    /// <summary>
    /// Whether the column should participate in write bindings when stored.
    /// Key columns and key-unification precomputed targets may still be required by write-plan compilation.
    /// </summary>
    public bool IsWritable { get; init; } = Storage is ColumnStorage.Stored;

    /// <summary>
    /// Initializes a new instance with stored-column default behavior.
    /// </summary>
#pragma warning disable IDE0055
    public DbColumnModel(
        DbColumnName ColumnName,
        ColumnKind Kind,
        RelationalScalarType? ScalarType,
        bool IsNullable,
        JsonPathExpression? SourceJsonPath,
        QualifiedResourceName? TargetResource
    )
        : this(
            ColumnName,
            Kind,
            ScalarType,
            IsNullable,
            SourceJsonPath,
            TargetResource,
            new ColumnStorage.Stored()
        ) { }
#pragma warning restore IDE0055
}

/// <summary>
/// Base type for table constraint models derived from schema and metadata.
/// </summary>
public abstract record TableConstraint
{
    /// <summary>
    /// A UNIQUE constraint over one or more columns.
    /// </summary>
    /// <param name="Name">The physical constraint name.</param>
    /// <param name="Columns">The constrained columns, in key order.</param>
    public sealed record Unique(string Name, IReadOnlyList<DbColumnName> Columns) : TableConstraint;

    /// <summary>
    /// A foreign key constraint.
    /// </summary>
    /// <param name="Name">The physical constraint name.</param>
    /// <param name="Columns">The local FK columns.</param>
    /// <param name="TargetTable">The referenced table.</param>
    /// <param name="TargetColumns">The referenced columns.</param>
    /// <param name="OnDelete">The delete referential action.</param>
    /// <param name="OnUpdate">The update referential action.</param>
    public sealed record ForeignKey(
        string Name,
        IReadOnlyList<DbColumnName> Columns,
        DbTableName TargetTable,
        IReadOnlyList<DbColumnName> TargetColumns,
        ReferentialAction OnDelete = ReferentialAction.NoAction,
        ReferentialAction OnUpdate = ReferentialAction.NoAction
    ) : TableConstraint;

    /// <summary>
    /// A check constraint that enforces all-or-none nullability for a document reference group.
    /// </summary>
    /// <param name="Name">The physical constraint name.</param>
    /// <param name="FkColumn">The <c>..._DocumentId</c> FK column for the reference.</param>
    /// <param name="DependentColumns">
    /// The identity columns that must be populated when the FK column is populated.
    /// </param>
    public sealed record AllOrNoneNullability(
        string Name,
        DbColumnName FkColumn,
        IReadOnlyList<DbColumnName> DependentColumns
    ) : TableConstraint;

    /// <summary>
    /// A check constraint that enforces a nullable boolean column can only be <c>NULL</c> or <c>TRUE</c>.
    /// </summary>
    /// <param name="Name">The physical constraint name.</param>
    /// <param name="Column">The constrained nullable-boolean column.</param>
    public sealed record NullOrTrue(string Name, DbColumnName Column) : TableConstraint;
}

/// <summary>
/// Binds a JSON reference object path to a stored <c>..._DocumentId</c> FK column plus projected identity
/// component columns.
/// </summary>
/// <param name="IsIdentityComponent">
/// Indicates whether the reference participates in the resource identity projection.
/// </param>
/// <param name="ReferenceObjectPath">The JSONPath of the reference object in the document.</param>
/// <param name="Table">The table that owns the reference (the scope containing the reference path).</param>
/// <param name="FkColumn">The <c>..._DocumentId</c> FK column representing the reference.</param>
/// <param name="TargetResource">The referenced resource type.</param>
/// <param name="IdentityBindings">Per-identity-part bindings for locally stored reference identity columns.</param>
public sealed record DocumentReferenceBinding(
    bool IsIdentityComponent,
    JsonPathExpression ReferenceObjectPath,
    DbTableName Table,
    DbColumnName FkColumn,
    QualifiedResourceName TargetResource,
    IReadOnlyList<ReferenceIdentityBinding> IdentityBindings,
    bool IsRequired = false,
    bool IsRoleNamed = false
);

/// <summary>
/// Binds a referenced identity JSONPath under a reference object to its stored local column.
/// </summary>
/// <param name="IdentityJsonPath">The authoritative identity JSONPath on the target resource.</param>
/// <param name="ReferenceJsonPath">The JSONPath to the identity value under the reference object.</param>
/// <param name="Column">The local column that stores the referenced identity value.</param>
public sealed record ReferenceIdentityBinding
{
    public ReferenceIdentityBinding(
        JsonPathExpression IdentityJsonPath,
        JsonPathExpression ReferenceJsonPath,
        DbColumnName Column
    )
    {
        this.IdentityJsonPath = IdentityJsonPath;
        this.ReferenceJsonPath = ReferenceJsonPath;
        this.Column = Column;
    }

    public JsonPathExpression IdentityJsonPath { get; init; }

    public JsonPathExpression ReferenceJsonPath { get; init; }

    public DbColumnName Column { get; init; }
}

/// <summary>
/// Records a descriptor value JSONPath and its corresponding FK column for resolution and read-time
/// reconstitution.
/// </summary>
/// <param name="IsIdentityComponent">
/// Indicates whether the descriptor participates in the resource identity projection.
/// </param>
/// <param name="DescriptorValuePath">The JSONPath of the descriptor value in the request document.</param>
/// <param name="Table">The table that stores the descriptor FK column.</param>
/// <param name="FkColumn">The descriptor FK column name.</param>
/// <param name="DescriptorResource">The descriptor resource type expected at this path.</param>
/// <param name="IsRequired">Indicates whether the descriptor path is required by the API schema.</param>
/// <param name="IsRoleNamed">Indicates whether this descriptor is reached through a role-named reference mapping.</param>
public sealed record DescriptorEdgeSource(
    bool IsIdentityComponent,
    JsonPathExpression DescriptorValuePath,
    DbTableName Table,
    DbColumnName FkColumn,
    QualifiedResourceName DescriptorResource,
    bool IsRequired = false,
    bool IsRoleNamed = false
);

/// <summary>
/// Represents an extension mapping site (<c>_ext</c>) aligned to an owning JSONPath table scope.
/// </summary>
/// <param name="OwningScope">The JSONPath scope of the table that owns the extension site.</param>
/// <param name="ExtensionPath">The JSONPath of the <c>_ext</c> object under the owning scope.</param>
/// <param name="ProjectKeys">The extension project keys present under this site.</param>
public sealed record ExtensionSite(
    JsonPathExpression OwningScope,
    JsonPathExpression ExtensionPath,
    IReadOnlyList<string> ProjectKeys
);

/// <summary>
/// Classifies a derived tracked-change table (<c>tracked_changes_*</c>) by the kind of source it tracks.
/// </summary>
public enum TrackedChangeTableKind
{
    /// <summary>
    /// A per-resource tracked-change table for a regular <see cref="ResourceStorageKind.RelationalTables"/> resource.
    /// </summary>
    Resource,

    /// <summary>
    /// A per-resource tracked-change table for a concrete subclass of an abstract resource
    /// (e.g. <c>School</c>, <c>LocalEducationAgency</c>, <c>OrganizationDepartment</c>). Each concrete
    /// abstract resource gets its own table rather than sharing an abstract parent table.
    /// </summary>
    ConcreteAbstract,

    /// <summary>
    /// The single shared descriptor tracked-change table (<c>tracked_changes_*.Descriptor</c>) covering
    /// every <see cref="ResourceStorageKind.SharedDescriptorTable"/> resource, routed by
    /// <see cref="TrackedChangeSystemColumnRole.ResourceKeyId"/>.
    /// </summary>
    SharedDescriptor,
}

/// <summary>
/// The materialization shape of a tracked-change value column — how the tracked old/new value is stored.
/// </summary>
public enum TrackedChangeColumnRole
{
    /// <summary>
    /// A plain scalar value mirrored from a live identity or securable-element storage column.
    /// </summary>
    Scalar,

    /// <summary>
    /// The <c>Namespace</c> half of a materialized descriptor reference. Pairs with a
    /// <see cref="DescriptorCodeValue"/> column and references a table-level descriptor join.
    /// </summary>
    DescriptorNamespace,

    /// <summary>
    /// The <c>CodeValue</c> half of a materialized descriptor reference. Pairs with a
    /// <see cref="DescriptorNamespace"/> column and references a table-level descriptor join.
    /// </summary>
    DescriptorCodeValue,

    /// <summary>
    /// A materialized person (Student/Contact/Staff) resource <c>DocumentId</c>, reached via a
    /// table-level person join.
    /// </summary>
    PersonDocumentId,
}

/// <summary>
/// The authorization purpose(s) a tracked-change value column serves. A single column can serve more
/// than one purpose (e.g. a path that is both an identity component and a securable element), so the
/// values are combinable. Lets <c>/deletes</c>, <c>/keyChanges</c>, and authorization planners read a
/// column's purpose without re-deriving it from <c>SourceJsonPath</c>.
/// </summary>
[Flags]
public enum TrackedChangeColumnOrigin
{
    /// <summary>
    /// No classified origin.
    /// </summary>
    None = 0,

    /// <summary>
    /// The column tracks a resource identity path (<c>IdentityJsonPaths</c>).
    /// </summary>
    Identity = 1,

    /// <summary>
    /// The column tracks a securable-element path (<c>SecurableElements</c>).
    /// </summary>
    SecurableElement = 2,
}

/// <summary>
/// Identifies a fixed-by-role system column on a tracked-change table. These columns are determined by
/// role rather than by ApiSchema value metadata.
/// </summary>
public enum TrackedChangeSystemColumnRole
{
    /// <summary>
    /// <c>Id</c> — the source document's <c>DocumentUuid</c>.
    /// </summary>
    Id,

    /// <summary>
    /// <c>ChangeVersion</c> — the bumped <c>dms.Document.ContentVersion</c> at the tracked event.
    /// </summary>
    ChangeVersion,

    /// <summary>
    /// <c>DocumentId</c> — the tracked document's <c>dms.Document.DocumentId</c>, read from the row being
    /// deleted or changed. Carries no <c>Old</c>/<c>New</c> prefix because a document's DocumentId never
    /// changes. Serves the zero-hop self person path and the custom view-based tombstone probe.
    /// </summary>
    DocumentId,

    /// <summary>
    /// <c>CreatedAt</c> — the tracked row insert timestamp.
    /// </summary>
    CreatedAt,

    /// <summary>
    /// <c>ResourceKeyId</c> — the owning document's qualified descriptor type key, copied from the
    /// deleted descriptor row. Present only on the shared descriptor tracked-change table.
    /// </summary>
    ResourceKeyId,
}
