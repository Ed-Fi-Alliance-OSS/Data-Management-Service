# Backend Redesign: DDL Generation (Tables per Resource)

## Status

Draft.

This document is the DDL Generation deep dive for `overview.md`:

- Overview: [overview.md](overview.md)
- Data model: [data-model.md](data-model.md)
- Authentication & authorization: [auth.md](auth.md)
- Flattening & reconstitution deep dive: [flattening-reconstitution.md](flattening-reconstitution.md)
- Unified mapping models (derived model set + mapping set): [compiled-mapping-set.md](compiled-mapping-set.md)
- Extensions: [extensions.md](extensions.md)
- Transactions, concurrency, and cascades: [transactions-and-concurrency.md](transactions-and-concurrency.md)
- DDL generator verification harness: [ddl-generator-testing.md](ddl-generator-testing.md)
- Strengths and risks: [strengths-risks.md](strengths-risks.md)

## Purpose

DMS compiles a derived relational resource model from each configured effective `ApiSchema.json` set (core + extensions) (see “Derived Relational Resource Model” in [flattening-reconstitution.md](flattening-reconstitution.md)). DMS treats schema changes as an operational concern outside the server process and validates compatibility per database using the recorded schema fingerprint (see “Schema Validation (EffectiveSchema)” in [transactions-and-concurrency.md](transactions-and-concurrency.md)).

This redesign makes the existing legacy `EdFi.DataManagementService.SchemaGenerator` obsolete. The DDL generation utility described in this document is the replacement, and the legacy SchemaGenerator should be removed rather than extended for the relational-primary-store design.

Optionally, the same derived model and dialect-specific plans could be compiled **ahead-of-time** into redistributable mapping packs keyed by `EffectiveSchemaHash` (see [aot-compilation.md](aot-compilation.md)).

This redesign therefore requires a separate utility (“DDL generation utility”) that:

- Builds the same derived relational model as runtime (no separate metadata source).
- Generates deterministic, dialect-specific SQL DDL for PostgreSQL and SQL Server.
- Optionally creates the target database (when configured), provisions the schema, and records the resulting schema fingerprint in the singleton `dms.EffectiveSchema` row plus `dms.SchemaComponent` rows keyed by `EffectiveSchemaHash`.

## Scope

The DDL generation utility is responsible for database objects derived from the effective schema:

- Core `dms.*` objects required for correctness, projection support, and update tracking:
  - `dms.ResourceKey`, `dms.Document`, `dms.Descriptor`
  - always-provisioned `dms.DataStoreIdentity`, `dms.DocumentCache`,
    `dms.DocumentProjectionWork`, and singleton `dms.DocumentCacheState`; projection
    starts in durable lifecycle state `Disabled`
  - SQL Server-only singleton `dms.MssqlPhysicalSchema` for the cache column's
    physical baseline
  - provider-equivalent `dms.Document` transactional enqueue triggers/functions,
    lifecycle constraints, work paging/oldest-work indexes, and trigger-execution
    ownership/grants defined by the
    [projector/source ADR](cdc/0001-relational-cdc-projector-and-sources.md#transactional-enqueue)
  - update tracking / Change Queries: `dms.ChangeVersionSequence`, `GetMaxChangeVersion` function (`"dms"."GetMaxChangeVersion"()` in PostgreSQL, `[dms].[GetMaxChangeVersion]` in SQL Server)
  - schema fingerprinting: `dms.EffectiveSchema`, `dms.SchemaComponent`
- Project-derived DDL for Change Queries and update tracking (see [change-queries.md](change-queries.md) and [update-tracking.md](update-tracking.md)):
  - per-resource `tracked_changes_<schema>.<resource>` tables and the shared `tracked_changes_edfi.Descriptor`
  - per-resource `ContentVersion` mirrors and authoritative `ContentLastModifiedAt` columns on every `StorageKind = RelationalTables` root and on `dms.Descriptor`, with supporting indexes (`IX_<Table>_ContentVersion`, `IX_Descriptor_ResourceKeyId_ContentVersion_DocumentId`)
  - `*_Stamp` triggers on resource tables and `dms.Descriptor` (extended with `DocumentStamping.ChangeTracking` where applicable), which advance `dms.Document.ContentVersion`, copy it and generate the authoritative timestamp on `StampTargetTable`, and populate `tracked_changes_*`
  - ReadChanges authorization views
- Optional CDC objects:
  - the opt-in physical `dms.CdcHeartbeat` object defined by
    [data-model.md](data-model.md#7-dmscdcheartbeat-opt-in-cdc-integration-object)
  - provider-specific enablement and validation defined by
    [Relational CDC and Document Projection](cdc/cdc-streaming.md#schema-and-query-integration)
- Authorization companion objects required for API authorization (see [auth.md](auth.md)):
  - `auth` schema
  - `auth.EducationOrganizationIdToEducationOrganizationId` (table) and its maintenance triggers/functions
  - baseline relationship-based authorization views that map EdOrgIds → person `DocumentId`s
  - required supporting indexes and SQL Server user-defined table types (TVPs) used by authorization query parameterization
- Per-project schemas (derived from `ProjectEndpointName`) and per-resource tables (root + child tables).
- Extension project schemas and extension tables derived from `_ext` (see [extensions.md](extensions.md)).
- Abstract identity tables (e.g., `{schema}.{AbstractResource}Identity`) derived from `projectSchema.abstractResources` (see [data-model.md](data-model.md)), plus union views for diagnostics/integrations.

Explicitly out of scope for this redesign phase:

- authorization *configuration* and admin/security metadata stores (claim sets, clients, vendors, etc.)
- implementer-defined custom authorization views (for `{BasisResource}With{SomeDescription}` strategies) and their indexes (these are created/managed outside of DMS schema provisioning)

## Inputs and Outputs

**Inputs**

- Core + extension `ApiSchema.json` files (same configuration as DMS).
- Target engine: PostgreSQL or SQL Server.
  - Target platforms: the latest generally-available (GA) non-cloud releases of PostgreSQL and SQL Server.

**Outputs**

- A deterministic SQL script (recommended even when provisioning directly)
  - All schemas, tables, views, sequences, triggers
  - Insert-if-absent initialization for the singleton `dms.DataStoreIdentity`; the SQL
    text is deterministic and the database generates the random UUID at first apply
  - Insert-if-absent initialization for singleton `dms.DocumentCacheState` with lifecycle
    `Disabled` and its cache-ahead recovery latch clear; ordinary reruns never reset an
    existing lifecycle, latch, cache, or pending-work row
  - SQL Server-only initialization of `dms.MssqlPhysicalSchema` with `(1, 'v2')` in
    the table-creation branch. A rerun validates and preserves the existing marker.
  - Deterministic seed inserts for `dms.ResourceKey` (`ResourceKeyId ↔ (ProjectName, ResourceName, ResourceVersion)`)
  - Deterministic `ResourceKeySeedHash`/smallint-bounded `ResourceKeyCount` recorded alongside `EffectiveSchemaHash` in `dms.EffectiveSchema` (fast runtime validation; `ResourceKeySeedHash` stored as raw SHA-256 bytes, 32 bytes)
  - Insert-if-missing statements for the singleton `dms.EffectiveSchema` row and the corresponding `dms.SchemaComponent` rows (keyed by `EffectiveSchemaHash`). These make the emitted SQL script idempotent for standalone execution (`psql -f` / `sqlcmd -b -i`). Note: when provisioning via `ddl provision`, a preflight check runs first — if the `dms.EffectiveSchema` table exists but the singleton row is missing, this is treated as a partial/corrupt state and provisioning fails fast with a diagnostic directing the operator to drop and recreate the database.
  - Indexes explicitly called out in the design docs plus supporting indexes for all
    foreign keys; the generator does not infer additional ad hoc query indexes
- Optional deterministic **diagnostic/test artifacts** (non-SQL) used by the verification harness:
  - `effective-schema.manifest.json` (schema fingerprint inputs + schema components + resource-key seed summary)
  - `relational-model.{dialect}.manifest.json` (per-dialect derived model inventory used to generate DDL and compile plans)
  - `ddl.manifest.json` (per-dialect normalized DDL hashes and statement counts)
  - File naming and minimum required fields are defined in `ddl-generator-testing.md` (“Artifacts and fixtures (normative)”).

## SQL Text Canonicalization (Determinism Contract)

This redesign requires deterministic SQL text output for:

- repeatable schema provisioning (golden-file DDL diffs),
- stable AOT mapping pack contents (compiled SQL plans are serialized as strings), and
- stable plan-cache keys and diagnostics.

Therefore, the DDL generator (and the plan compiler used for AOT packs) MUST apply **SQL text canonicalization**:

- **Stable whitespace/formatting**: emit `\n` line endings, avoid tabs, avoid trailing whitespace, and use stable indentation and keyword casing conventions per dialect.
- **Stable naming**: all generated identifiers (schemas/tables/columns/constraints/indexes/views/triggers) and all generated aliases must be derived deterministically from the compiled model (no random suffixes, no hash-map iteration order).
- **Stable parameter naming**: any parameterized SQL emitted as an artifact (e.g., compiled read/write/projection SQL in mapping packs) must use parameter names derived deterministically from the model/bindings.
- **Stable ordering**: emit objects and clauses in a deterministic order (see “Deterministic output ordering (DDL + packs)” below).

Implementation guidance:

- Prefer a single dialect-specific SQL writer/formatter shared by:
  - DDL generation (this document), and
  - compiled plan generation (`flattening-reconstitution.md`),
  so canonicalization rules cannot drift across layers.

Acceptance: emitted SQL text artifacts are byte-for-byte stable for a fixed artifact
identity as defined below.

## Determinism Scope (Artifacts)

Determinism requirements differ by artifact:

- **`EffectiveSchemaHash`**: byte-for-byte stable lowercase hex output for a fixed effective schema set and relational mapping version (see [data-model.md](data-model.md)).
- **DDL scripts**: byte-for-byte stable SQL text output for a fixed `(ApiSchema.json set,
  dialect, relational mapping version)` on PostgreSQL. SQL Server also includes its
  physical schema version in that identity. The same logical schema is compatible with
  distinct SQL Server DDL artifacts for legacy `v1` and native `v2`.
- **SQL Server diagnostics** use `mssql_physical_schema_version` to record `v2` on the SQL
  Server entry in `ddl.manifest.json` and at the root of
  `relational-model.mssql.manifest.json`. Live provisioned-schema output reports the
  observed version alongside catalog types, tables and constraints. The field is
  limited to SQL Server diagnostics.
- **AOT mapping packs (`.mpack`)**: semantic equivalence is required (not byte-for-byte file identity).
  - Definition: two packs are equivalent if their keying fields match (effective schema hash, dialect, relational mapping version, pack format version) and their decoded payloads (models/plans/resource keys) are semantically identical after decompression and protobuf parse.
  - Rationale: pack envelopes may include producer metadata and compression may not be byte-for-byte stable even when payload semantics are unchanged.

## Generated SQL is the source of truth

SQL snippets in design documents are explanatory and may omit dialect details (e.g., always-quoted identifiers) for readability.

The DDL generator is the authoritative source of dialect-specific SQL text for provisioning, including:

- schemas/tables/sequences/constraints/indexes,
- abstract identity tables and union views,
- trigger/function definitions (update tracking stamping, change tracking, and abstract identity maintenance),
- deterministic seeding and schema-fingerprint recording.

Any SQL called out as “sketch” in design documents must be implemented as generator output and covered by DDL text snapshots and/or golden tests.

## DDL Object Inventory (v1)

This inventory is the explicit “what exists in the database” contract that the DDL generator produces for a given `EffectiveSchemaHash`.

### 1) Schemas

- `dms` (core tables shared across all projects/resources)
- `auth` (authorization companion objects; see [auth.md](auth.md))
- One physical schema per project, derived from `projectSchema.projectEndpointName`:
  - e.g., `ed-fi` → `edfi`
  - extension projects (e.g., `tpdm`, `sample`) each have their own physical schema

### 2) Core objects (`dms` schema)

**Tables**

- `dms.ResourceKey`
- `dms.Document`
- `dms.Descriptor`
  - Native independent `int DescriptorId` primary key, unique non-null `bigint DocumentId`
    document association, and `smallint ResourceKeyId` constrained to the catalog and checked
    against the owning document by the stamping trigger.
  - No live descriptor discriminator or physically stored URI; see the reconstructed-URI
    index and runtime-session contract below.
- `dms.DataStoreIdentity` (singleton source identity stable during ordinary operation)
- `dms.DocumentCache` (always present; optionally populated/read)
- `dms.DocumentProjectionWork` (always-present coalesced durable projection work)
- `dms.DocumentCacheState` (singleton constrained lifecycle plus durable cache-ahead latch)
- `dms.MssqlPhysicalSchema` (SQL Server-only singleton physical baseline marker)
- `dms.EffectiveSchema` (singleton current state)
- `dms.SchemaComponent` (keyed by `EffectiveSchemaHash`)
- Update tracking / Change Queries:
  - `GetMaxChangeVersion` function (`"dms"."GetMaxChangeVersion"()` in PostgreSQL, `[dms].[GetMaxChangeVersion]` in SQL Server; created after `dms.ChangeVersionSequence`)

**Sequence**

- `dms.ChangeVersionSequence`
- `dms.CollectionItemIdSequence`
- PostgreSQL creates separate native backing sequences for the `dms.Document.DocumentId`
  and `dms.Descriptor.DescriptorId` identity columns. SQL Server gives each table its own
  identity allocator. The descriptor key is never narrowed from the global document key.

**Triggers (required)**

- `TR_DocumentCache_ValidateDocumentUuid` on `dms.DocumentCache`; PostgreSQL also emits
  its stable trigger function `TF_DocumentCache_ValidateDocumentUuid`. The trigger rejects
  an insert or update whose denormalized `DocumentUuid` differs from the canonical
  `dms.Document` row for the same `DocumentId`. Both dialects' DDL snapshots MUST include
  the stable trigger name (and the PostgreSQL function name), and provider DB-apply tests
  MUST prove matching UUIDs are accepted while mismatched inserts and updates are rejected.
- PostgreSQL emits `TR_Document_EnqueueProjectionInsert` /
  `TF_Document_EnqueueProjectionInsert` and
  `TR_Document_EnqueueProjectionUpdate` /
  `TF_Document_EnqueueProjectionUpdate`. These are separate statement triggers with
  transition relations for INSERT and UPDATE.
- SQL Server emits one set-based `TR_Document_EnqueueProjectionWork`
  `AFTER INSERT, UPDATE` trigger over `inserted` and `deleted`.
- Provider snapshots, manifests, introspection, and DB-apply tests MUST prove these stable
  names/counts, multi-row behavior, unchanged-`ContentVersion` filtering and timestamp
  preservation, lifecycle gating, missing-singleton failure, and error rollback. Enqueue
  triggers MUST read exactly the `StateId = 1` lifecycle row and MUST NOT interpret a
  missing or unreadable/invalid lifecycle as `Disabled`. SQL Server generated `*_Stamp`
  triggers do not read `sys.configurations`; the nested-trigger prerequisite is validated
  when a target execution context is initialized and before activation from `Disabled`.
- Stamping and change-tracking triggers are emitted at the per-project / per-resource layer
  (see §3); the shared `dms.Descriptor` table receives a `*_Stamp` trigger as part of that
  pass.

**Indexes**

- All PK/UK indexes implied by constraints
- Additional explicit indexes called out in the design docs (e.g., `IX_Descriptor_ResourceKeyId_DocumentId`)
- `IX_DocumentProjectionWork_FirstEnqueuedAt_DocumentId`; no source content-version
  projector-discovery index is emitted
- Supporting indexes for all FKs (see “FK index policy” below)

### Descriptor storage and runtime session options

Descriptor whole-URI uniqueness uses `UX_Descriptor_UriLowered_ResourceKeyId`, the only
descriptor URI index:

```sql
-- PostgreSQL: no Uri or UriLowered column in the base table.
CREATE UNIQUE INDEX "UX_Descriptor_UriLowered_ResourceKeyId"
    ON "dms"."Descriptor" (lower(("Namespace" || '#' || "CodeValue") COLLATE "pg_c_utf8"), "ResourceKeyId");

-- SQL Server: the table defines non-persisted
--   Uri AS ([Namespace] + N'#' + [CodeValue]) and
--   UriLowered AS LOWER(([Namespace] + N'#' + [CodeValue]) COLLATE SQL_Latin1_General_CP1_CI_AS).
CREATE UNIQUE INDEX [UX_Descriptor_UriLowered_ResourceKeyId]
    ON [dms].[Descriptor] ([UriLowered], [ResourceKeyId]);
```

The index compares the lowered whole URI, and case folding is engine-owned: PostgreSQL pins
`pg_c_utf8` rather than following the database default, and SQL Server computes `UriLowered` from
the stored components, never from `Uri`. On SQL Server, `Namespace` and `CodeValue` carry the DMS
identity collation (`SQL_Latin1_General_CP1_CI_AS`), and the non-persisted `Uri` reconstructs the
whole URI without an index; PostgreSQL uses the database-default collation for the components.
The index introduces no lowered component columns or component-wise uniqueness. Descriptor discriminator
storage and its obsolete content-version index are removed. Abstract identity discriminator
columns, literals, union-view output and authorization remain unchanged.

SQL Server requires `ANSI_NULLS`, `ANSI_PADDING`, `ANSI_WARNINGS`, `ARITHABORT`,
`CONCAT_NULL_YIELDS_NULL`, `QUOTED_IDENTIFIER` effectively ON and `NUMERIC_ROUNDABORT` OFF
both when creating this computed-column index and when maintaining it. Generated DDL sets
these in the provisioner's session and captures trigger settings. Ordinary fresh/reused
`Microsoft.Data.SqlClient` pools satisfy the effective options independently without an
initializer: at compatibility level 90 or above, `ANSI_WARNINGS ON` implies effective
`ARITHABORT ON` for this purpose. Direct clients must supply the required options too;
provisioning-only settings do not survive onto runtime connections.

DMS DDL emits no `dms.ReferentialIdentity` table, no referential-identity triggers or functions,
no `dms.uuidv5()` function on either engine and no PostgreSQL `pgcrypto` extension. Resource
POST upsert existence detection uses the own-natural-key capture, descriptor writes use the
lowered-URI probe, and reference resolution and descriptor filters use the lowered-URI probes
described in
[natural-key-resolution.md](natural-key-resolution.md).

`IX_Descriptor_ResourceKeyId_DocumentId` remains core-owned;
`IX_Descriptor_ResourceKeyId_ContentVersion_DocumentId` remains derived for live change
windows. Shared descriptor history uses `ResourceKeyId` and
`IX_Descriptor_ResourceKeyId_ChangeVersion`, with old/new namespace/code snapshots and owning
document/UUID/version values, without a live-owner FK.

### Descriptor manifests and catalog verification

With complete `resource_details`, each shared-descriptor resource's
`shared_descriptor_table` reports `DescriptorId` as its `Int32` physical row identity and
`DocumentId` as its `Int64` root locator and unique constraint, plus the non-null `Int16`
`ResourceKeyId` and the composite `FK_Descriptor_DocumentResourceKey (DocumentId, ResourceKeyId)`
with `RESTRICT` on PostgreSQL and `NO ACTION` on SQL Server.
Its per-resource `tables` list is empty. Core DDL supplies the native allocator, mirror fields
and whole-URI indexes; the SQL-free shared
table model is not an inventory of every fixed core column. Derived indexes and tracked-change
columns remain in their manifest inventories.

The [authoritative DS 5.2 artifacts](../../../../src/dms/backend/Fixtures/authoritative/ds-5.2/expected)
and [Sample artifacts](../../../../src/dms/backend/Fixtures/authoritative/sample/expected)
are the provider comparison baselines. Pass the reviewed exact-schema, exact-dialect manifest
with all resource details to the [reusable catalog assertions](../../../../eng/DatabaseTemplates/Compact-Descriptor.md)
through `ExpectedModelManifestPath`. They inspect native identity, key/constraint, writable
descriptor-column and full composite/index metadata on fresh databases. Expectations never
adapt to the features found in an older source or restore. Counts describe schema coverage,
not measured storage or performance improvements.

### 2b) Authorization objects (`auth` schema)

Authorization is enforced at the SQL layer using companion tables/views in the `auth` schema (see [auth.md](auth.md)).

**Schema + tables/views**

- `auth.EducationOrganizationIdToEducationOrganizationId` (table)
- Baseline relationship-based authorization views (hard-coded definitions; output person `DocumentId`s):
  - `auth.EducationOrganizationIdToStudentDocumentId`
  - `auth.EducationOrganizationIdToContactDocumentId`
  - `auth.EducationOrganizationIdToStaffDocumentId`
  - `auth.EducationOrganizationIdToStudentDocumentIdThroughResponsibility`

**Indexes**

- Provision the indexes required for authorization query performance, including:
  - `dms.Document.CreatedByOwnershipTokenId`,
  - `auth.EducationOrganizationIdToEducationOrganizationId` source/target lookup indexes, and
  - per-resource indexes on `Namespace`, EducationOrganizationId columns, and join columns used to reach person `DocumentId`s (see `auth.md`).

**Triggers / functions**

- EdOrg hierarchy maintenance is provisioned as database logic (initially triggers, aligned with ODS) to keep `auth.EducationOrganizationIdToEducationOrganizationId` current.
- Dialect-specific helper constructs used by batched authorization checks (e.g., a PostgreSQL `throw_error` function) are provisioned as part of schema setup.

**SQL Server user-defined table types (TVPs)**
The authorization design relies on filtering by caller-provided lists (EdOrgIds, authorized page `DocumentId`s, namespace prefixes, ownership tokens, etc.). To avoid SQL Server parameter-count limits, the DDL generator provisions user-defined table types used by authorization queries (see `auth.md` for the rules/thresholds). Natural-key reference resolution does not use TVPs.

### 3) Project objects (per project schema)

For each concrete resource in the effective schema (core + extensions):

- Root table `{schema}.{Resource}` (one row per `DocumentId`)
- Child tables for each JSON array scope under the resource (including nested collections)
- Tables for `_ext` sites (in extension project schemas), aligned to the base scope keys (see [extensions.md](extensions.md))

For each abstract resource in `projectSchema.abstractResources`:

- Identity table `{schema}.{AbstractResource}Identity` maintained from participating concrete root tables (see [data-model.md](data-model.md))
- Union view `{schema}.{AbstractResource}_View` for diagnostics/integrations (emitted for every abstract resource; not required for API correctness)

**Reference constraints (required)**

The DDL generator must emit document-reference columns and constraints that enable identity propagation:

- For every document reference site, persist:
  - `..._DocumentId` (stored/writable), and
  - `{RefBaseName}_{IdentityPart}` per-site identity-part **binding columns** (API-bound path columns).
    - Under key unification, binding columns MAY be persisted/stored generated aliases of canonical storage columns (see “Key unification” below).
- Enforce “all-or-none” for the reference group via a CHECK constraint (to avoid null-bypassing of composite FKs).
  - All-or-none constraints are defined over:
    - the reference group’s `..._DocumentId`, and
    - the per-site identity-part binding columns (even when those columns are generated aliases).
- Enforce a composite FK over **storage columns only**:
  - Local FK columns:
    - the identity-part **storage** columns, derived by mapping each identity-part binding column through `DbColumnModel.Storage`, and
    - the reference group’s `..._DocumentId` (identity storage columns first, `DocumentId` last).
  - Target columns:
    - the target identity **storage** columns, derived by mapping each target identity binding column through `DbColumnModel.Storage`, and
    - `DocumentId` (identity storage columns first, `DocumentId` last).
  - PostgreSQL uses `ON UPDATE CASCADE` for abstract or transitively mutable concrete targets (otherwise `ON UPDATE NO ACTION`).
    SQL Server assigns the final action under [sql-server-pruning.md](sql-server-pruning.md). Both providers use `ON DELETE NO ACTION`.
- Emit the required referenced-key UNIQUE constraint on the target table so the composite FK is legal (typically a redundant UNIQUE over `(<IdentityParts...>, DocumentId)` because `DocumentId` is already unique).
  - Under key unification, the UNIQUE must be defined over the target’s identity **storage** columns (never over generated aliases).

**Link injection and DDL (V1 note)**

V1 link injection adds no per-reference DDL and no new metadata tables. It reuses the existing
`..._DocumentId` columns for reference target resolution; concrete target type is resolved at
read time from `dms.Document.ResourceKeyId` using the runtime's validated
`MappingSet.ResourceKeyById` lookup plus the already-loaded project schema. No read-path join to
`dms.ResourceKey` is required. See
[link-injection.md](link-injection.md).

**Descriptor foreign keys (required)**

Descriptor references are stored as `Int32` `DescriptorFk` columns (`..._DescriptorId`)
referencing `dms.Descriptor(DescriptorId)` with existing `NO ACTION` deletion protection.
This applies to copied document-reference identities, composite keys, extension/collection
tables and canonical unified columns. Generated aliases and abstract/union projections inherit
compatible `Int32` values; constraints still anchor only on writable storage columns. Document
FKs, collection row IDs and change versions keep their existing types.

- Descriptor FK constraints MUST be anchored on the column’s **storage** column (after mapping through `DbColumnModel.Storage`), and MUST NOT reference `UnifiedAlias` columns directly.
- If multiple descriptor binding columns map to the same storage column on the same table (because they are unified), emit exactly one descriptor FK constraint for that `(table, storage column)` pair (de-duplication).

**Key unification note (overlapping reference identity fields)**

ApiSchema supports “key unification” via `resourceSchema.equalityConstraints`: the same logical natural-key field can appear in multiple reference objects (e.g., `studentUniqueId` appears in both `studentEducationOrganizationAssociationReference` and `studentSchoolAssociationReference` on `StudentAssessmentRegistration` in Ed-Fi DS 5.2).

Under this redesign, equality-constrained identity values on the same table row scope have a **single physical source of truth**:

- A single canonical stored column is created for the unification class (writable; participates in composite FKs and cascades).
- Existing per-site / per-path columns remain in the table shape, but become persisted/stored generated **aliases** of the canonical column (read-only).
  - For reference-site identity-part aliases, the alias is presence-gated using the reference group’s `..._DocumentId` column so an absent site yields `NULL` for its identity parts.
  - For optional non-reference unified endpoints, aliases are presence-gated using a synthetic `..._Present` flag column (stored nullable `bool`/`bit`) to preserve “absent path implies NULL at the binding column” semantics.
- Composite reference FKs and descriptor FKs are emitted over **storage columns** only (canonical stored columns) and MUST NOT reference alias columns.
- The DDL generator MUST NOT attempt to enforce equality by emitting `CHECK (colA = colB)` across two independently-writable columns; key unification removes that unsafe pattern by construction.

See [key-unification.md](key-unification.md) for the normative rules and dialect-specific DDL syntax for persisted/stored generated aliases and synthetic presence flags.

**Triggers (required)**

Emit per-table triggers derived from ApiSchema that:

- advance `dms.Document.ContentVersion` and maintain root/descriptor stamps on writes to resource root/child/extension tables (see [update-tracking.md](update-tracking.md)),
- maintain `{schema}.{AbstractResource}Identity` tables from participating concrete root tables.

The DDL generator emits only the surviving derived-maintenance objects: document stamping and abstract identity maintenance. Reference resolution and POST upsert detection use the compiled natural-key probe metadata described in [natural-key-resolution.md](natural-key-resolution.md).

**Indexes**

- All PK/UK indexes implied by constraints
- Supporting indexes for all FKs (no query indexes derived from `queryFieldMapping`)
- Authorization-required indexes derived from `securableElements` and hard-coded authorization companion objects (see [auth.md](auth.md))

### 4) Seed data (required deterministic inserts)

The emitted SQL must include deterministic DML that establishes the runtime contract:

1. `dms.ResourceKey` seed inserts with explicit `ResourceKeyId` values (deterministic ordering), using **insert-if-missing** semantics.
   - After inserts, validate that the table contents match the expected seed set exactly; fail on mismatch.
2. Insert-if-missing of the singleton `dms.EffectiveSchema` row (`EffectiveSchemaSingletonId=1`) including:
   - `ApiSchemaFormatVersion`, `EffectiveSchemaHash`, `ResourceKeyCount`, `ResourceKeySeedHash`
   - (`AppliedAt` is omitted from the INSERT column list; it is populated automatically by the column DEFAULT constraint `DF_EffectiveSchema_AppliedAt`, which uses the dialect-appropriate current-timestamp expression.)
   - If the singleton row already exists with a **different** `EffectiveSchemaHash`, fail fast (this utility is not a migration tool).
3. `dms.SchemaComponent` inserts for the current `EffectiveSchemaHash`, using insert-if-missing semantics.
   - Validate that the recorded components match the expected project list (exact match); fail on mismatch.
4. Insert-if-missing of `dms.DocumentCacheState(StateId = 1)` as `Disabled` with a clear
   latch. If it already exists, validate its constrained shape but preserve lifecycle,
   latch, cache, and pending work exactly.

## FK index policy (v1)

In addition to the explicit indexes called out in the design docs, the DDL generator must ensure every foreign key has a supporting index on the referencing columns (to avoid accidental table scans on deletes, joins, and existence checks).

Rule:

- For each FK, derive its support-index key using the root-leading rule below (otherwise retain FK column order). Create a non-unique index on that derived key unless an existing PK/UK/index already has the derived key as a **leftmost prefix**, subject to the narrow `(DocumentId, ResourceKeyId)` invariant exception below.

This policy applies to:

- parent/child table FKs (including composite key FKs),
- document-reference FKs (`..._DocumentId`),
- descriptor-reference FKs (`..._DescriptorId`),
- core-table FKs (e.g., `dms.Document(ResourceKeyId) → dms.ResourceKey`).

### Root-leading key for nested and collection-aligned FKs (DMS-1722)

The columns of a FK support index are normally the FK's columns in FK order. For a table whose
`IdentityMetadata.RootScopeLocatorColumns` are all part of the FK, the support index instead uses the
locator columns first, in metadata order, followed by the remaining FK columns in their original relative
order:

- nested collection FK `(ParentCollectionItemId, School_DocumentId)` → index key `(School_DocumentId, ParentCollectionItemId)`;
- collection-aligned extension scope FK `(BaseCollectionItemId, Contact_DocumentId)` → index key `(Contact_DocumentId, BaseCollectionItemId)`.

Single-document hydration filters every table by its root locator column alone, so the index must lead
with it. The rule changes only the support index: the FK constraint keeps its original column order,
target, and actions, and no primary key, unique constraint, or semantic identity changes. The FK keeps
its full column set in the index, so parent-row deletes and root cascades still address the child rows
through an index with full FK equality (or through another index that leads with the parent key, with
the remaining FK columns applied as a residual filter).

The existing coverage rules apply to the new key, not the original FK order: a support index is
suppressed only when its **new** key is a leftmost prefix of an existing PK, UK, or earlier support index,
and the narrow `(DocumentId, ResourceKeyId)` invariant exception and root-level collection coverage are
unchanged. When a parent-first unique key previously covered an aligned extension scope FK, that unique
key is kept and exactly one root-leading nonunique support index is added. Longer FKs are processed
first so an overlapping shorter FK is covered by the longer index.

Naming and shortening are unchanged: the index name is built from the new column order, then shortened
for the dialect. For example, in the DS 5.2 schema:

| Dialect | Previous index | Current index |
| --- | --- | --- |
| PostgreSQL | `"IX_SchoolAddressPeriod_ParentCollectionItemId_School_DocumentId"` | `"IX_SchoolAddressPeriod_School_DocumentId_ParentCollectionItemId"` |
| SQL Server | `[IX_SchoolAddressPeriod_ParentCollectionItemId_School_DocumentId]` | None; the clustered `[UX_SchoolAddressPeriod_Ordinal_ParentCollectionItemId]` starts with both columns |

On PostgreSQL the expected authoritative change is 35 reordered indexes (DS 5.2), 38 (DS 5.2 plus TPDM)
and 41 reordered plus 3 added (sample extension). On SQL Server the same 35, 38 and 41 previous indexes
are dropped without a replacement, because the clustered key of each collection table is
`(<root>_DocumentId, <parent>, Ordinal)`, and the same 3 are added. See
[Root-leading FK support indexes](../../../../docs/RELATIONAL-BACKEND.md#root-leading-fk-support-indexes-811)
for how existing databases adopt the new index.

Exception: the descriptor and abstract identity document/resource invariant FKs
`(DocumentId, ResourceKeyId) → dms.Document(DocumentId, ResourceKeyId)` do not get duplicate
child-side helper indexes when the child table already has `DocumentId` as its primary key. That
primary key is the narrower seek path for parent-row deletes and invariant checks; the composite
parent key exists only to make the invariant declarative.

## High-level workflow

1. Load the configured core + extension `ApiSchema.json` set.
2. Compute `EffectiveSchemaHash` (as defined in [data-model.md](data-model.md)).
3. Derive the relational model set (`DerivedRelationalModelSet`) and naming (as defined in [flattening-reconstitution.md](flattening-reconstitution.md), [compiled-mapping-set.md](compiled-mapping-set.md), and [data-model.md](data-model.md)).
4. Generate “desired state” DDL for all required objects (schemas, tables, sequences, FKs, unique constraints, indexes, views, triggers).
   - Derive the `dms.ResourceKey` seed set from the effective schema and emit deterministic `INSERT` statements with explicit `ResourceKeyId` values.
5. Generate insert-if-absent singleton initialization for `dms.DataStoreIdentity` and
   `dms.DocumentCacheState`. The emitted SQL is deterministic; the database generates the
   random `SourceIdentity` when it first applies the script. Reruns preserve source
   identity, lifecycle, `CacheAheadRecoveryRequired`, cache rows, and pending work.
6. Generate the schema-fingerprint recording statements (`dms.EffectiveSchema` singleton row and `dms.SchemaComponent` keyed by `EffectiveSchemaHash`).
7. Emit SQL and (optionally) provision it.

## Provision semantics (create-only, no migrations)

The DDL generation utility is a **provisioning** tool, not a schema migration engine. Provision behavior is defined as follows:

### Create-only (no migrations / upgrades)

- Ordinary `ddl provision` targets **new/empty** databases and same-hash reruns.
- Ordinary provisioning has **no upgrade/migration** capability and cannot evolve an already-provisioned database from one `EffectiveSchemaHash` to another. The separate, bounded `ddl re-stamp` metadata operation described below records an independently completed physical migration.
- Ordinary provisioning is not required to compute diffs/reconcile drift for previously provisioned databases; same-hash reruns retain the preservation safeguards defined in this design.

DMS-1404 kept the 8.1.0 `RelationalMappingVersion` at `v3`, following the once-per-release
cadence; 8.1.1 uses [`v4`](../../../../docs/RELATIONAL-BACKEND.md#mapping-version-v4-811).
`EffectiveSchemaHash` excludes generated DDL and mapping-set output, so a mapping-only
change can retain the hash without physical compatibility. Deliberately provision fresh compact
schemas on supported engines; a matching hash or a provisioning rerun cannot convert old tables.
The [PostgreSQL carry-forward workflow](../../../../eng/northridge/README.md#copy-legacy-data-into-the-current-compact-schema)
uses source-shaped staging, independent allocation and stored-reference remapping, qualified
history type-key conversion without live owners, and allocator validation. Both Copy and
Checkpoint require a reviewed exact-schema `ExpectedModelManifestPath`; documents and stamps
remain intact, legacy RI rows are skipped, and abstract identity rows take `ResourceKeyId` from
their owning document. An unchanged legacy dump restore is not the conversion.

The [DMS-1404 handoff](../../../../docs/RELATIONAL-BACKEND.md#descriptor-catalog-checks-and-template-handoff)
historically retained authoritative `dms.Document.ContentVersion` and `ContentLastModifiedAt`
and their root/descriptor mirrors. The combined DMS-1401 schema retains only the document
version and makes the root/descriptor timestamp authoritative. DMS-1401 also owns the combined
Minimal/Populated source/restore matrix on both engines for supported template Data Standards,
plus affected prerelease consumer pins. Reuse the descriptor catalog assertions before API
probes and alongside timestamp checks. DMS-1404 closes after its own implementation, fixtures,
fresh-schema checks, tooling and documentation; shared package gates precede DMS-1401 closure.
Use the combined current DDL until compatible rebuilt templates pass verification and defer
template-backed deployment. Final release production/publication, promotion and deployment
pins remain in the v8.1 release workflow. No version upgrade or benchmark is required here.

This design **does** require provisioning to be robust and operationally repeatable:

- The emitted SQL should be safe to re-run to completion on an empty database, and resilient to partial/failed runs (guardrails).
- If the target database is already provisioned for a *different* effective schema hash, the tool must fail fast rather than attempting “in-place change”.

### Preflight: fail fast on schema-hash mismatch

Before provisioning any schema-dependent objects, the utility must perform a lightweight preflight check:

- If `dms.EffectiveSchema` does not exist yet, proceed (this is a new/empty database).
- If `dms.EffectiveSchema` exists and the singleton row is present:
  - if `EffectiveSchemaHash` matches the computed hash: proceed (but still validate seed fingerprints),
  - if `EffectiveSchemaHash` differs: fail fast with a clear error (“database is provisioned for hash X; generator expected hash Y”).

### SQL Server physical baseline preflight

Native cache provisioning requires SQL Server 2025 (engine major version 17) or later.
SchemaTools checks the engine before optional database creation and preflights the
target before applying DDL. The emitted SQL checks the same boundary in phase zero.
When applying `mssql.sql` manually, use an abort-on-error client such as
`sqlcmd -b -i mssql.sql` so an error stops later batches.

| Observed target | Provisioning action |
|---|---|
| No completed logical metadata and no object at the cache, marker, state, or work inventory names | Allow fresh apply or an early retry that passes the other guards, such as a schema-plus-sequence retry. |
| No marker object and `DocumentCache.DocumentJson` is built-in `nvarchar(max)` | Reject legacy `v1` with fresh reprovisioning guidance, including when the effective schema hash matches. |
| `DocumentCache.DocumentJson` is non-null built-in `json` with its object-only check enforced, and the marker contains exactly `(1, 'v2')` with a primary key on `SingletonId` and an enforced `CHECK (SingletonId = 1)` | Continue with the existing logical, inventory and lifecycle checks. |
| Any other physical shape or evidence that cannot be verified | Reject before DDL. A partial physical boundary requires deliberate reprovisioning. |

A fresh apply or early retry requires an effective `dbo` context to prove absence.
Object-level denials can hide a boundary object from catalog queries even when the
principal has database-level `VIEW DEFINITION`. The preflight also requires an
effective `dbo` context to identify legacy `v1` by the absence of the marker. For an
existing `v2` target, a principal with sufficient catalog and marker read permissions
can verify the baseline through positive evidence.

A marker uses an exact version token and only qualifies in combination with the actual
catalog type and the generated `ISJSON(DocumentJson, OBJECT) = 1` constraint.
The check is also part of managed inspection-only reuse. The CLI's
transactional apply runs the phase-zero checks before changing database objects.

### Existence-check patterns everywhere

Even though the tool is create-only, the generated SQL uses existence-check patterns for *all* database objects to make provisioning robust against partial/failed runs:

- PostgreSQL:
  - use `IF NOT EXISTS` syntax where supported (`CREATE SCHEMA IF NOT EXISTS`, `CREATE TABLE IF NOT EXISTS`, `CREATE INDEX IF NOT EXISTS` where supported, `CREATE OR REPLACE VIEW`),
  - use catalog-based existence checks (e.g., `pg_catalog`) for object types that do not support `IF NOT EXISTS` (notably cross-table constraints/FKs),
  - for generated trigger-backed features, prefer idempotent patterns:
    - `CREATE OR REPLACE FUNCTION ...`,
    - `DROP TRIGGER IF EXISTS ... ON ...` then `CREATE TRIGGER ...`.
- SQL Server:
  - use `IF NOT EXISTS (...) CREATE ...` patterns for schemas/tables/indexes/constraints where needed,
  - use `CREATE OR ALTER` forms where available for generated programmable objects (views and triggers).

This is not a migration story; it is a guardrail to avoid brittle provisioning scripts.
Existence checks do not imply an exhaustive catalog preflight or a supported schema-drift
reconciler. Feature-specific phase-zero checks remain bounded to safety-critical
fingerprints, singleton preservation, known incompatible legacy artifacts, required
provisioning security prerequisites, and the SQL Server physical baseline. Other
incompatible existing objects may fail through ordinary provider DDL execution inside
the provisioning transaction.

An operator may use the separate `api-schema-tools ddl re-stamp` command after an
independently designed and validated physical migration to update a compatible fingerprint
transition. This bounded metadata operation validates the existing singleton, resource-key
seed, and schema-component rows and atomically updates the effective hash and child hash
associations. It does not execute physical DDL, certify physical schema shape or CDC
continuity, or change ordinary provisioning: `ddl provision` continues to reject a different
hash unless the explicit re-stamp operation has already recorded the validated target. The
operator must stop services and other writers, run the physical migration, re-stamp, run
ordinary provisioning separately, and restart services. Fresh provisioning remains the
normal path; this is not a named-release upgrade recipe or automatic rollback guarantee.

### Seed data semantics

- Deterministic seed data MUST be safe with foreign keys.
- `dms.ResourceKey` seeding uses **insert-if-missing + validate** semantics (not `TRUNCATE`):
  - `TRUNCATE` is not compatible with FK references in SQL Server, and `TRUNCATE ... CASCADE` is not acceptable.
  - After seeding, validate the full `dms.ResourceKey` contents against the expected seed set; fail on mismatch.
- All deterministic inserts always provide explicit deterministic ids (e.g., `ResourceKeyId`) so the mapping remains stable for a given `EffectiveSchemaHash`.

### `dms.EffectiveSchema` / `dms.SchemaComponent` immutability

- `dms.EffectiveSchema` is a **singleton current-state** record of the database’s provisioned schema fingerprint.
  - Provisioning writes the singleton row once (no append-only “provisioning history”).
  - Generated SQL uses insert-if-missing semantics (no “new row per run” behavior).
- `dms.SchemaComponent` rows are keyed by `EffectiveSchemaHash` and are treated as immutable for that fingerprint.

### Transaction boundary

- Provisioning runs in a **single transaction**:
  - all schemas/tables/views/sequences/triggers,
  - insert-if-absent `dms.DataStoreIdentity` and `dms.DocumentCacheState` initialization,
  - fresh-apply initialization of the SQL Server physical baseline marker,
  - all deterministic seeds (`dms.ResourceKey`, schema fingerprint rows),
  - all required supporting indexes.
- Deterministic object dependencies create `dms.Document` and
  `dms.DocumentCacheState` before `dms.DocumentProjectionWork`, add its parent foreign
  key after both tables exist, and create enqueue functions/triggers and grants only after
  their referenced objects exist.
- Any failure rolls back the transaction and the database is left unprovisioned.

### Optional database creation

- Provisioning can optionally create the target database if it does not exist.
- Database creation is treated as a **pre-step** (performed before the main transaction) because PostgreSQL `CREATE DATABASE` cannot run inside a transaction block.
- After the database exists, the utility connects to the target database and runs the main provisioning transaction as described above.
- A separate writable database created from a template, clone, or copied backup must
  replace the copied `dms.DataStoreIdentity.SourceIdentity` with a new UUID before the
  target becomes available. Provider replication/failover retains the existing UUID.

### Concurrency

- Provisioning runs are assumed to be operationally serialized (no explicit provisioning lock is required by this design).

## Deterministic `dms.ResourceKey` seeding

Because `ResourceKeyId` is persisted in core tables and indexes, `ResourceKeyId` assignments must be deterministic for a given `EffectiveSchemaHash`.

Recommended derivation:

- Build the set of `(ProjectName, ResourceName)` pairs from the effective schema (core + extensions):
  - include all concrete `resourceSchemas[*].resourceName` where `isResourceExtension` is not `true` (including descriptors and non-extension resources from extension projects),
  - exclude `isResourceExtension: true` resource-extension overlays because they compile into `_ext` extension tables on the owning base resource rather than standalone document/resource-key rows,
  - include all `abstractResources[*]` names (used by abstract identity tables, union views, and natural-key resolver compatibility checks).
- Sort pairs by `(ProjectName, ResourceName)` using **ordinal** (culture-invariant) string ordering.
- Assign `ResourceKeyId` sequentially from 1..N and emit seed inserts (deriving `ResourceVersion` from the owning `projectSchema.projectVersion`):
  - `INSERT INTO dms.ResourceKey(ResourceKeyId, ProjectName, ResourceName, ResourceVersion) VALUES ...`
- Fail fast if `N` exceeds the maximum representable `ResourceKeyId` (`smallint`).

Recommended additional fingerprinting:

- Compute `ResourceKeySeedHash` as raw `SHA-256` bytes (32 bytes) over a canonical UTF-8 manifest derived from the same ordered seed list (include a version header like `resource-key-seed-hash:v1` and one line per row as `ResourceKeyId|ProjectName|ResourceName|ResourceVersion`).
- Record `ResourceKeyCount=N` and `ResourceKeySeedHash` alongside `EffectiveSchemaHash` in `dms.EffectiveSchema` so DMS can validate the `ResourceKeyId` mapping with a single-row read (full table diff only on mismatch). `ResourceKeyCount` uses the same `smallint` ceiling as `ResourceKeyId`, so the generator must reject `N > 32767` before writing the singleton row.

DMS runtime should validate and cache this mapping per database (fail fast on mismatch) as part of the schema fingerprint check.

## Deterministic output ordering (DDL + packs)

To make DDL generation (and optional mapping pack compilation) reproducible, the derived relational model and all emitted artifacts must be ordered deterministically and must not depend on JSON file ordering, JSON property ordering, or dictionary iteration order.

Rules:

- All ordering comparisons use `StringComparer.Ordinal` semantics (culture-invariant, case-sensitive).
- When emitting a multi-phase DDL script, use a stable phase order to avoid dependency/topological sorting differences across dialects:
  1. Create schemas
  2. Create sequences (e.g., `dms.ChangeVersionSequence`, `dms.CollectionItemIdSequence`) required by table defaults/triggers
  3. Create tables (PK/UNIQUE/CHECK only; omit cross-table FKs)
  4. Add foreign keys (all `ALTER TABLE ... ADD CONSTRAINT ... FOREIGN KEY ...`)
  5. Create indexes
  6. Create/alter views
  7. Create programmable functions and triggers in deterministic table/name order,
     including the two PostgreSQL or one SQL Server projection-enqueue trigger
  8. Apply deterministic least-privilege ownership and grants. PostgreSQL revokes public
     function/work-table mutation rights and assigns the hardened security-definer owner;
     SQL Server applies the same-owner ownership-chain contract without `EXECUTE AS`.
     These objects protect trigger execution but do not separate DMS application
     capabilities: one deployment-supplied production DMS credential has the union of
     canonical, projection, and projection-administration permissions, and no generated
     runtime grant matrix is emitted. E19 owns the separate CDC credential and ensures it
     receives no work-table access.
  9. Initialize provisioning data: insert `dms.DataStoreIdentity` and
     `dms.DocumentCacheState` only when absent, then seed deterministic data
     (`dms.ResourceKey`, `dms.EffectiveSchema`, `dms.SchemaComponent`, etc.)

Within each phase:

- **Schemas**: order by schema name (ordinal).
- **Projects**: order by `ProjectName` (ordinal).
- **Resources within a project**: order by `ResourceName` (ordinal).
- **Tables within a resource**:
  - order by `JsonScope` depth (`$` root first, then child arrays, then nested arrays),
  - then by `JsonScope` string (ordinal),
  - then by physical table name as a final tie-breaker.
- **Columns within a table**:
  1. key columns in key order (`DocumentId` for root tables, `CollectionItemId` for collection tables)
  2. key-unification support columns (when present), ordered by column name:
     - canonical storage columns for unification classes, and
     - synthetic `..._Present` presence-flag columns used for presence-gated unified aliases
  3. document reference groups (by reference base name):
     - `..._DocumentId`
     - `{RefBaseName}_{IdentityPart}` per-site identity-part binding columns in the referenced identity path order
  4. descriptor FKs (`..._DescriptorId`) by column name
  5. scalar columns by column name
- **Constraints**: group by kind in fixed order `PK → UNIQUE → FK → CHECK`, then order by constraint name (ordinal).
- **Indexes**: order by table name, then index name (ordinal).
- **Views**: order by view name (ordinal).
  - For abstract union views (`{schema}.{AbstractResource}_View`), order `UNION ALL` arms by concrete `ResourceName` (ordinal), then by `ProjectName` (ordinal) as a tie-breaker, and use a fixed select-list order: `DocumentId`, abstract identity fields in `identityJsonPaths` order, concrete-member `ResourceKeyId`, then `Discriminator`. Each arm projects `ResourceKeyId` from the same compile-time concrete-member metadata used to populate the abstract identity table; it is not derived from `Discriminator`.
- **Triggers**: order by table name, then trigger name (ordinal).
- **Functions and grants**: order by schema-qualified object name, then principal and
  permission (ordinal).
- **Seed data**:
  - `dms.ResourceKey` inserts ordered by `ResourceKeyId` ascending (where ids are assigned from the seed list sorted by `(ProjectName, ResourceName)` ordinal).
  - `dms.SchemaComponent` rows ordered by `ProjectEndpointName` ordinal.

## Integration points (implementation-facing)

The DDL generation utility should reuse the same compilation pipeline as runtime:

- Effective schema loading/merging (core + extensions) and `EffectiveSchemaHash` calculation (including canonicalization rules) as defined in `data-model.md`.
- Relational model derivation (resource → tables/columns/constraints).
- Dialect-specific DDL generation (`ISqlDialect`-style boundary).
- Abstract identity table generation and union-view generation.
- Identifier rules (schema/table/column naming, quoting, truncation, and constraint/index naming): see `data-model.md` (“Naming Rules (Deterministic, Cross-DB Safe)”).
- Scalar type mapping rules (ApiSchema → SQL): see `data-model.md` (“Type Mapping Defaults (Deterministic, Cross-DB Safe)”) and `flattening-reconstitution.md` (“Scalar type mapping (dialect defaults)”).
- SQL text canonicalization shared with the compiled-plan layer (`flattening-reconstitution.md`), ideally via a single dialect-specific SQL writer/formatter.
- (Optional) mapping pack output for the same derived models/plans (see [aot-compilation.md](aot-compilation.md)).
  - If emitting packs, use the PackFormatVersion=1 `.proto` contracts as defined in `mpack-format-v1.md` (recommended: via a contracts project shared by producer/consumer).

DMS runtime should remain “validate-only”:

- Schema creation/update is the DDL generation utility’s responsibility, not the server’s.
- On first use of a given database connection string, DMS reads the database’s recorded `EffectiveSchemaHash` and selects the matching compiled mapping set (or rejects the request if none is available).

## Deliverables

- A single CLI that supports both DDL and packs via subcommands:
  - `api-schema-tools ddl emit` (emit normalized SQL to stdout/files)
  - `api-schema-tools ddl provision` (provision a database; includes preflight hash mismatch check)
  - `api-schema-tools pack build` (emit `.mpack` keyed by `EffectiveSchemaHash`)
  - `api-schema-tools pack manifest` (emit a stable JSON/text manifest for testing/diagnostics; avoids brittle `.mpack` byte comparisons)
- A shared “artifact emitter” library used by both CLI and tests to produce normalized SQL + manifests for fixture comparisons (see `ddl-generator-testing.md`).
- Manifests and introspection include projection-work table/columns/constraints/indexes,
  lifecycle constraint values, state singleton defaults, and trigger/function names and
  counts. Focused provider catalog assertions cover PostgreSQL function
  owner/security/search path/grants and SQL Server's absence of `EXECUTE AS`; the generic
  structural manifest does not become a principal or permission model. DB-apply reruns
  prove mutable lifecycle/latch/work state is not reset.
- A test harness that runs the DDL generation utility against empty PostgreSQL and SQL Server instances and verifies:
  - stable naming,
  - DDL success,
  - `EffectiveSchemaHash` recording,
  - basic introspection/diff correctness.
