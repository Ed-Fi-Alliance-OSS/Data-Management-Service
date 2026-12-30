# Backend Redesign: Data Model

## Status

Draft.

This document is the data-model deep dive for `overview.md`. Descriptor storage below
reflects the DMS-1404 compact baseline; reference resolution and descriptor filters use the
natural-key probes, resource POST upserts use the own-natural-key capture, and descriptor writes
use the lowered-URI descriptor probe with stored-wins identity. Later natural-key
proposals remain identified as future work and do not change this story's equality or platform
contract.

- Overview: [overview.md](overview.md)
- Flattening & reconstitution deep dive: [flattening-reconstitution.md](flattening-reconstitution.md)
- Key unification deep dive: [key-unification.md](key-unification.md)
- Extensions: [extensions.md](extensions.md)
- Transactions, concurrency, and cascades: [transactions-and-concurrency.md](transactions-and-concurrency.md)
- DDL Generation: [ddl-generation.md](ddl-generation.md)
- Natural-key reference resolution: [natural-key-resolution.md](natural-key-resolution.md)
- Strengths and risks: [strengths-risks.md](strengths-risks.md)

## Table of Contents

- [Proposed Database Model](#proposed-database-model)
- [Naming Rules (Deterministic, Cross-DB Safe)](#naming-rules-deterministic-cross-db-safe)
- [Type Mapping Defaults (Deterministic, Cross-DB Safe)](#type-mapping-defaults-deterministic-cross-db-safe)
- [Other Notes (Design Guardrails)](#other-notes-design-guardrails)

---

## Proposed Database Model

### Core tables (schema: `dms`)

##### 0) `dms.ResourceKey`

Lookup table mapping `(ProjectName, ResourceName)` to a small surrogate id (`ResourceKeyId`) used in high-churn core tables.

This reduces row width and index bloat while keeping names available via join when needed for diagnostics.

Population/seeding:

- This table is provisioned and **seeded deterministically** by the DDL generation utility from the effective `ApiSchema.json` set (core + extensions).
- `ResourceKeyId` assignments must be stable for a given `EffectiveSchemaHash` (the mapping is part of the relational mapping contract).
- DMS loads and caches the mapping per database and fails fast if it does not match the expected mapping for that `EffectiveSchemaHash`.
- `ResourceKeyId` uses `smallint` across engines (expected cardinality is far below 32k); schema provisioning should fail fast if the effective schema ever exceeds that bound.

**PostgreSQL**

```sql
CREATE TABLE dms.ResourceKey (
    ResourceKeyId smallint NOT NULL PRIMARY KEY,
    ProjectName varchar(256) NOT NULL,
    ResourceName varchar(256) NOT NULL,
    ResourceVersion varchar(32) NOT NULL,
    CONSTRAINT UX_ResourceKey_ProjectName_ResourceName UNIQUE (ProjectName, ResourceName)
);
```

**SQL Server**

```sql
CREATE TABLE dms.ResourceKey (
    ResourceKeyId smallint NOT NULL
        CONSTRAINT PK_ResourceKey PRIMARY KEY CLUSTERED,
    ProjectName nvarchar(256) NOT NULL,
    ResourceName nvarchar(256) NOT NULL,
    ResourceVersion nvarchar(32) NOT NULL,
    CONSTRAINT UX_ResourceKey_ProjectName_ResourceName UNIQUE (ProjectName, ResourceName)
);
```

##### 1) `dms.Document`

Canonical metadata per persisted resource instance. One row per document, regardless of resource type.

Update tracking note: `reference/design/backend-redesign/design-docs/update-tracking.md` defines representation-sensitive `_etag/_lastModifiedDate` (and Change Query support) using `ContentVersion` on `dms.Document` and authoritative `ContentLastModifiedAt` on the resource root or `dms.Descriptor`, updated in the same transaction. Indirect representation changes are realized via FK-cascade updates to reference-identity *storage* columns on referrers (the writable columns participating in composite reference FKs); under key unification, per-site identity-part binding columns may be generated/persisted aliases of those storage columns.

**PostgreSQL**

```sql
CREATE TABLE dms.Document (
    DocumentId bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    DocumentUuid uuid NOT NULL,
    ResourceKeyId smallint NOT NULL REFERENCES dms.ResourceKey (ResourceKeyId),

    -- Ownership-based authorization stamp (see reference/design/backend-redesign/design-docs/auth.md)
    CreatedByOwnershipTokenId smallint NULL,

    -- Update tracking tokens (see reference/design/backend-redesign/design-docs/update-tracking.md)
    -- Note: emitted DDL must create dms.ChangeVersionSequence before dms.Document.
    ContentVersion bigint NOT NULL DEFAULT nextval('dms.ChangeVersionSequence'),

    CONSTRAINT UX_Document_DocumentUuid UNIQUE (DocumentUuid),
    CONSTRAINT UX_Document_DocumentId_ResourceKeyId UNIQUE (DocumentId, ResourceKeyId)
);

CREATE INDEX IX_Document_CreatedByOwnershipTokenId
    ON dms.Document (CreatedByOwnershipTokenId) WHERE CreatedByOwnershipTokenId IS NOT NULL;
```

**SQL Server**

```sql
CREATE TABLE dms.Document (
    DocumentId bigint IDENTITY(1,1) NOT NULL
        CONSTRAINT PK_Document PRIMARY KEY CLUSTERED,

    DocumentUuid uniqueidentifier NOT NULL,

    ResourceKeyId smallint NOT NULL,

    -- Ownership-based authorization stamp (see reference/design/backend-redesign/design-docs/auth.md)
    CreatedByOwnershipTokenId smallint NULL,

    -- Update tracking tokens (see reference/design/backend-redesign/design-docs/update-tracking.md)
    -- Note: emitted DDL must create dms.ChangeVersionSequence before dms.Document.
    ContentVersion bigint NOT NULL CONSTRAINT DF_Document_ContentVersion DEFAULT (NEXT VALUE FOR dms.ChangeVersionSequence),

    CONSTRAINT UX_Document_DocumentUuid UNIQUE (DocumentUuid),
    CONSTRAINT UX_Document_DocumentId_ResourceKeyId UNIQUE (DocumentId, ResourceKeyId),
    CONSTRAINT FK_Document_ResourceKey FOREIGN KEY (ResourceKeyId)
        REFERENCES dms.ResourceKey (ResourceKeyId)
);

CREATE INDEX IX_Document_CreatedByOwnershipTokenId
    ON dms.Document (CreatedByOwnershipTokenId) WHERE CreatedByOwnershipTokenId IS NOT NULL;
```

Notes:

- `DocumentUuid` remains stable across identity updates. Resource POST matching uses the
  own-natural-key capture, and reference resolution uses the natural-key probes described in
  [natural-key-resolution.md](natural-key-resolution.md); descriptor POSTs match through the
  lowered-URI descriptor probe (§2).
- `ResourceKeyId` identifies the document’s concrete resource type; use `dms.ResourceKey` for `(ProjectName, ResourceName)` when needed (diagnostics, CDC metadata).
- `dms.Document` deliberately carries no `(ResourceKeyId, DocumentId)` resource-type scan index. Descriptor paging roots on `dms.Descriptor` via its denormalized `ResourceKeyId` (see §2), while document UUID probes retain their existing path. `FK_Descriptor_DocumentResourceKey` enforces descriptor document/type agreement through `UX_Document_DocumentId_ResourceKeyId`. `FK_Document_ResourceKey` needs no referencing-side index because resource-key seeds are immutable at runtime.
- `dms.Document` has no `(ContentVersion, DocumentId)` projector-discovery index. Durable
  projection work is paged through `dms.DocumentProjectionWork`; explicit baseline,
  rebuild, and scrub scans use the `DocumentId` primary-key order.
- `CreatedByOwnershipTokenId` is stamped from the authenticated client context on create and is used by the ownership-based authorization strategy; it is not client-writable (see [auth.md](auth.md)).
- Update tracking columns (brief semantics; see `reference/design/backend-redesign/design-docs/update-tracking.md` for the normative rules):
  - `dms.Document.ContentVersion` advances when the document's full resource-state representation changes (local write, or cascaded update to reference-identity storage columns and any dependent generated aliases). It remains the universal lock/concurrency and projection-enqueue authority.
  - The root resource table (or `dms.Descriptor`) mirrors `ContentVersion` and owns the authoritative `ContentLastModifiedAt`; `dms.Document` has no timestamp column of that name. Both stamps change in the same transaction. Document insertion allocates the initial version; owner insertion copies it and initializes the owner timestamp.
  - The same owner stores `ContentCreatedAt`, the creation time of the current resource lifetime. Owner insertion sets it from the same database timestamp as the initial `ContentLastModifiedAt`; later writes, cascades, no-ops and restamps preserve it, and it never allocates a version or tracked change. It is not client-writable and not in resource JSON. Delete and recreate starts a new lifetime with a new value.
  - Identity-projection changes that alter the stored representation are reflected through the same content stamps.
  - API `_lastModifiedDate` and per-item `ChangeVersion` are served from these stored stamps. `_lastModifiedDate` uses the existing DMS whole-second UTC `yyyy-MM-ddTHH:mm:ssZ` formatter, discarding fractional seconds without rounding. API `_etag` is composed from `ContentVersion` plus a representation `variantKey` (schema epoch, format, profile code, link flag, and content-coding code); the document body is not hashed for etag construction.
- `dms.Document` has no creation-time column. The former `CreatedAt` was removed (DMS-1403). The
  DMS API data path did not use this column; removing it does not change API fields, ETags,
  change queries, or authorization decisions. Resource creation time lives on the owner as
  `ContentCreatedAt` (the resource root or `dms.Descriptor`; see the update-tracking bullets above).
- Time semantics: store timestamps as UTC instants at provider precision. In PostgreSQL, use `timestamp with time zone`; in SQL Server, use `datetime2` with UTC writers (e.g., `sysutcdatetime()`). Public `_lastModifiedDate` formatting is the whole-second UTC representation defined above.
- Authorization is addressed separately in [auth.md](auth.md).

##### 1a) `dms.ChangeVersionSequence`

Global monotonic `bigint` sequence used to allocate update tracking stamps for `ContentVersion`. See `reference/design/backend-redesign/design-docs/update-tracking.md` for stamping rules.

**PostgreSQL**

```sql
CREATE SEQUENCE dms.ChangeVersionSequence AS bigint START WITH 1 INCREMENT BY 1;
```

**SQL Server**

```sql
CREATE SEQUENCE dms.ChangeVersionSequence
    AS bigint
    START WITH 1
    INCREMENT BY 1;
```

##### 1b) `dms.CollectionItemIdSequence`

Global monotonic `bigint` sequence used to allocate stable internal collection-row ids (`CollectionItemId`) for core and extension collection tables. Writers SHOULD reserve ids in batches per request after collection matching and before bulk insert generation so inserts never depend on `RETURNING`/`OUTPUT` key capture.

**PostgreSQL**

```sql
CREATE SEQUENCE dms.CollectionItemIdSequence AS bigint START WITH 1 INCREMENT BY 1;
```

**SQL Server**

```sql
CREATE SEQUENCE dms.CollectionItemIdSequence
    AS bigint
    START WITH 1
    INCREMENT BY 1;
```

##### 2) `dms.Descriptor` (unified)

Descriptors remain documents, with a shared table whose independently allocated `int`
`DescriptorId` is the physical primary key. Its unique, non-null `bigint` `DocumentId`
associates the row with its owning document. Resource descriptor FKs use the compact key;
UUIDs, locks, concurrency, paging, cache work, and restamping use the
owning document key. Neither allocator narrows or reuses the other's values, and an update
allocates neither key again.

**PostgreSQL**

```sql
CREATE TABLE "dms"."Descriptor" (
    "DescriptorId" int GENERATED ALWAYS AS IDENTITY NOT NULL,
    "DocumentId" bigint NOT NULL,
    "ResourceKeyId" smallint NOT NULL,
    "Namespace" varchar(255) NOT NULL,
    "CodeValue" varchar(50) NOT NULL,
    "ShortDescription" varchar(75) NOT NULL,
    "Description" varchar(1024) NULL,
    "EffectiveBeginDate" date NULL,
    "EffectiveEndDate" date NULL,
    "ContentVersion" bigint NOT NULL DEFAULT 0,
    "ContentLastModifiedAt" timestamp with time zone NOT NULL DEFAULT now(),
    "ContentCreatedAt" timestamp with time zone NOT NULL DEFAULT now(),
    CONSTRAINT "PK_Descriptor" PRIMARY KEY ("DescriptorId"),
    CONSTRAINT "UX_Descriptor_DocumentId" UNIQUE ("DocumentId"),
    CONSTRAINT "FK_Descriptor_DocumentResourceKey" FOREIGN KEY ("DocumentId", "ResourceKeyId")
        REFERENCES "dms"."Document" ("DocumentId", "ResourceKeyId") ON DELETE RESTRICT
);

CREATE UNIQUE INDEX "UX_Descriptor_UriLowered_ResourceKeyId"
    ON "dms"."Descriptor" (lower(("Namespace" || '#' || "CodeValue") COLLATE "pg_c_utf8"), "ResourceKeyId");

CREATE INDEX "IX_Descriptor_ResourceKeyId_DocumentId"
    ON "dms"."Descriptor" ("ResourceKeyId", "DocumentId");

CREATE INDEX "IX_Descriptor_ResourceKeyId_ContentVersion_DocumentId"
    ON "dms"."Descriptor" ("ResourceKeyId", "ContentVersion", "DocumentId");
```

PostgreSQL supplies a backing sequence owned by the native descriptor identity column,
independent of the document identity sequence. FKs are shown inline here for readability;
generated scripts create tables before adding cross-table constraints.

**SQL Server**

```sql
CREATE TABLE [dms].[Descriptor] (
    [DescriptorId] int IDENTITY(1,1) NOT NULL,
    [DocumentId] bigint NOT NULL,
    [ResourceKeyId] smallint NOT NULL,
    [Namespace] nvarchar(255) NOT NULL,
    [CodeValue] nvarchar(50) NOT NULL,
    [ShortDescription] nvarchar(75) NOT NULL,
    [Description] nvarchar(1024) NULL,
    [EffectiveBeginDate] date NULL,
    [EffectiveEndDate] date NULL,
    [Uri] AS ([Namespace] + N'#' + [CodeValue]),
    [UriLowered] AS LOWER(([Namespace] + N'#' + [CodeValue]) COLLATE SQL_Latin1_General_CP1_CI_AS),
    [ContentVersion] bigint NOT NULL DEFAULT 0,
    [ContentLastModifiedAt] datetime2(7) NOT NULL DEFAULT (sysutcdatetime()),
    [ContentCreatedAt] datetime2(7) NOT NULL DEFAULT (sysutcdatetime()),
    CONSTRAINT [PK_Descriptor] PRIMARY KEY CLUSTERED ([DescriptorId]),
    CONSTRAINT [UX_Descriptor_DocumentId] UNIQUE ([DocumentId]),
    CONSTRAINT [FK_Descriptor_DocumentResourceKey] FOREIGN KEY ([DocumentId], [ResourceKeyId])
        REFERENCES [dms].[Document] ([DocumentId], [ResourceKeyId]) ON DELETE NO ACTION
);

CREATE UNIQUE INDEX [UX_Descriptor_UriLowered_ResourceKeyId]
    ON [dms].[Descriptor] ([UriLowered], [ResourceKeyId]);
CREATE INDEX [IX_Descriptor_ResourceKeyId_DocumentId]
    ON [dms].[Descriptor] ([ResourceKeyId], [DocumentId]);
CREATE INDEX [IX_Descriptor_ResourceKeyId_ContentVersion_DocumentId]
    ON [dms].[Descriptor] ([ResourceKeyId], [ContentVersion], [DocumentId]);
```

Both providers reference the owning document through the composite
`FK_Descriptor_DocumentResourceKey (DocumentId, ResourceKeyId)`, with `RESTRICT` on PostgreSQL and
`NO ACTION` on SQL Server. It is the safety net for the descriptor-first delete order and rejects a
type key that differs from the owning document's. The computed URI columns are
non-persisted: the index holds the lowered URI without duplicating it in the base row, and the
unindexed `Uri` reconstructs the whole URI. On SQL Server the stored `Namespace` and `CodeValue`
carry the DMS identity collation (`SQL_Latin1_General_CP1_CI_AS`), which the computed URI inherits;
PostgreSQL keeps the database-default collation. `UX_Descriptor_UriLowered_ResourceKeyId`, the only
descriptor URI index, enforces lowered whole-URI uniqueness within `ResourceKeyId`, so neither case
variants nor distinct component pairs producing the same string can form separate identities; there
is no component-wise unique key.
Case folding is engine-owned: PostgreSQL folds under the pinned `pg_c_utf8` collation rather than
the database default, and SQL Server keys the non-persisted `UriLowered`, computed from the stored
components under the DMS identity collation. PostgreSQL has no `UriLowered` column. SQL Server
provisioning and runtime writes need the effective indexed-computation SET options described
in [ddl-generation.md](ddl-generation.md#descriptor-storage-and-runtime-session-options).

`ResourceKeyId` is denormalized from `dms.Document` in the insert transaction and remains
immutable. It is the descriptor-type authority, qualified by project/resource through
`dms.ResourceKey`; the same URI may belong to different types or projects. The composite
`FK_Descriptor_DocumentResourceKey` prevents drift. Descriptor paging roots on the descriptor-only
`(ResourceKeyId, DocumentId)` index; change-window paging uses
`(ResourceKeyId, ContentVersion, DocumentId)`. No descriptor discriminator column or
discriminator/content-version index remains. Abstract identity discriminators and union-view
discriminator output retain their existing columns and behavior.

The effective date columns remain part of the descriptor field contract, as in legacy ODS.
DMS uses one shared descriptor table without per-descriptor marker tables.

Descriptor references and identity resolution (natural-key resolution):

- Resource tables' stored `DescriptorFk` values are `Int32` and their FKs target
  `dms.Descriptor(DescriptorId)` with existing `NO ACTION` deletion protection. This includes
  copied document-reference identities, collections, extensions and canonical unified columns.
  Abstract identity/union projections retain compatible `Int32` values without adding new
  direct descriptor FK requirements to those projections.
- Resolution probes `UX_Descriptor_UriLowered_ResourceKeyId` with the raw URI folded in SQL and
  returns both `int DescriptorId` and `long DocumentId` in the same
  command. Stored descriptor joins and query parameters use the compact key; document
  operations use `DocumentId`.
- Descriptor POST detects its target with the same probe: the request's whole URI against
  `UX_Descriptor_UriLowered_ResourceKeyId` for the descriptor's own `ResourceKeyId`, projecting
  both keys and binding the owning `DocumentId`. PUT addresses its target by document UUID and
  uses the probe only for its identity verdict (below).
- C# never case-folds a descriptor URI. Original-case response URIs reconstruct
  `Namespace + '#' + CodeValue` from the stored components. Incoming references remain whole strings: they are not split on `#`,
  trimmed or Unicode-normalized. Descriptor identity components and reference values containing
  NUL or an unpaired surrogate are rejected with a path-attributed 400.

Descriptor update semantics (stored wins):

- A POST matched by the probe is an update of that descriptor. The stored `Namespace` and
  `CodeValue` are bound before the proposed-namespace authorization check and the DML, so a
  case-variant re-POST, a SQL Server collation alias (for example `ß`/`ss`) or a component
  re-split that reconstructs the same URI keeps the stored components. Both IDs are preserved.
- PUT follows the database's descriptor-identity verdict. An ordinally equal whole URI is
  unchanged without a probe; otherwise the probe decides, and the identity is unchanged only
  when it resolves to the locked document. An unchanged identity (casing, SQL Server collation
  aliases, re-split components) keeps the stored components; a different identity returns 400
  for immutable identity without changing stamps.
- Identity equality is that engine verdict. The descriptive fields (`shortDescription`,
  `description`, `effectiveBeginDate`, `effectiveEndDate`) compare ordinally. Descriptive and
  date changes receive normal stamps/ETags. An unchanged POST, including a casing-only re-POST,
  returns HTTP 200 and an unchanged PUT returns HTTP 204; both preserve IDs, ETag, content
  stamps, and change-query state. `ResourceKeyId` and both keys remain immutable.
- Descriptor endpoint query fields map to shared descriptor columns with root-table-only semantics, including `namespace`, `codeValue`, `shortDescription`, `description`, `effectiveBeginDate`, and `effectiveEndDate`.
- Stable compact FKs are not rewritten by descriptor metadata updates.

Descriptor history uses shared `tracked_changes_edfi.Descriptor` with `ResourceKeyId smallint`,
`Id` UUID, `ChangeVersion bigint` primary key, owning `DocumentId bigint`, `CreatedAt`, and
old/new namespace and code-value snapshots. `(ResourceKeyId, ChangeVersion)` indexes history
windows. There is no live-owner FK, so tombstones retain their type and identity after deletion.
Resource history joins descriptor-valued identities through the compact key before capturing
components. Recreation checks and custom-view descriptor comparisons use the lowered whole URI plus
`ResourceKeyId`, the descriptor identity the write path uses (see
[change-queries.md](change-queries.md)); namespace authorization is unchanged.

At the historical DMS-1404 handoff, both document stamp columns were authoritative and mirrored
onto descriptors. In the combined DMS-1401 schema, only `ContentVersion` is mirrored from
`dms.Document`; `dms.Descriptor.ContentLastModifiedAt` is authoritative. Document-oriented
reads and restamps join by `DocumentId`, even when it differs from `DescriptorId`. See the developer guide's
[reprovisioning](../../../../docs/RELATIONAL-BACKEND.md#reprovisioning-and-legacy-data-carry-forward)
and [template handoff](../../../../docs/RELATIONAL-BACKEND.md#descriptor-catalog-checks-and-template-handoff).

##### 3) `dms.DataStoreIdentity`

Always-provisioned singleton physical identity for the logical database source.
Provisioning inserts one random UUID only when the singleton row is absent; ordinary
provisioning reruns do not update it. CDC binding, replacement, and recovery semantics are
owned by
[`cdc-streaming.md`](cdc/cdc-streaming.md#deployment-owned-cdc-target-and-physical-source-binding).

**PostgreSQL**

```sql
CREATE TABLE dms.DataStoreIdentity (
    DataStoreIdentitySingletonId smallint NOT NULL PRIMARY KEY,
    SourceIdentity uuid NOT NULL,
    CONSTRAINT CK_DataStoreIdentity_Singleton
        CHECK (DataStoreIdentitySingletonId = 1)
);

INSERT INTO dms.DataStoreIdentity (DataStoreIdentitySingletonId, SourceIdentity)
VALUES (1, gen_random_uuid())
ON CONFLICT (DataStoreIdentitySingletonId) DO NOTHING;
```

**SQL Server**

```sql
CREATE TABLE dms.DataStoreIdentity (
    DataStoreIdentitySingletonId smallint NOT NULL
        CONSTRAINT PK_DataStoreIdentity PRIMARY KEY CLUSTERED,
    SourceIdentity uniqueidentifier NOT NULL,
    CONSTRAINT CK_DataStoreIdentity_Singleton
        CHECK (DataStoreIdentitySingletonId = 1)
);

IF NOT EXISTS (
    SELECT 1
    FROM dms.DataStoreIdentity
    WHERE DataStoreIdentitySingletonId = 1
)
BEGIN
    INSERT INTO dms.DataStoreIdentity (DataStoreIdentitySingletonId, SourceIdentity)
    VALUES (1, NEWID());
END;
```

The emitted SQL text remains deterministic even though the UUID is generated when the
script is applied.

##### 4) `dms.EffectiveSchema` + `dms.SchemaComponent`

Tracks which **effective schema** (core `ApiSchema.json` + extension `ApiSchema.json` files) the database schema is provisioned for, and records the **exact project versions** present in that effective schema. On first use of a given database connection string, DMS uses this to validate that it has a matching mapping set for the database’s recorded fingerprint (cached per connection string; see **EffectiveSchemaHash Calculation** below).

Design decision for this redesign:

- `dms.EffectiveSchema` is a **single-row current-state** table (not an append-only history table).
- `dms.SchemaComponent` rows are keyed by `EffectiveSchemaHash` to allow deterministic inserts without needing to look up a surrogate `EffectiveSchemaId`.
- `ResourceKeyCount` uses `smallint` for the same reason `ResourceKeyId` does: the supported effective-schema resource inventory is intentionally capped well below 32k. Provisioning/runtime validation should fail fast if the derived seed list would exceed 32,767 rows instead of relying on a later CLR narrowing conversion.

**PostgreSQL**

```sql
CREATE TABLE dms.EffectiveSchema (
    EffectiveSchemaSingletonId smallint NOT NULL PRIMARY KEY,
    ApiSchemaFormatVersion varchar(64) NOT NULL,
    EffectiveSchemaHash varchar(64) NOT NULL,
    ResourceKeyCount smallint NOT NULL,
    ResourceKeySeedHash bytea NOT NULL,
    AppliedAt timestamp with time zone NOT NULL DEFAULT now(),
    CONSTRAINT CK_EffectiveSchema_Singleton CHECK (EffectiveSchemaSingletonId = 1),
    CONSTRAINT UX_EffectiveSchema_EffectiveSchemaHash UNIQUE (EffectiveSchemaHash),
    CONSTRAINT CK_EffectiveSchema_ResourceKeySeedHash_Length CHECK (octet_length(ResourceKeySeedHash) = 32)
);

CREATE TABLE dms.SchemaComponent (
    EffectiveSchemaHash varchar(64) NOT NULL
        REFERENCES dms.EffectiveSchema (EffectiveSchemaHash) ON DELETE CASCADE,
    ProjectEndpointName varchar(128) NOT NULL,
    ProjectName varchar(256) NOT NULL,
    ProjectVersion varchar(32) NOT NULL,
    IsExtensionProject boolean NOT NULL,
    CONSTRAINT PK_SchemaComponent PRIMARY KEY (EffectiveSchemaHash, ProjectEndpointName)
);
```

**SQL Server**

```sql
CREATE TABLE dms.EffectiveSchema (
    EffectiveSchemaSingletonId smallint NOT NULL
        CONSTRAINT PK_EffectiveSchema PRIMARY KEY CLUSTERED,

    ApiSchemaFormatVersion nvarchar(64) NOT NULL,
    EffectiveSchemaHash nvarchar(64) NOT NULL,
    ResourceKeyCount smallint NOT NULL,
    ResourceKeySeedHash binary(32) NOT NULL,
    AppliedAt datetime2(7) NOT NULL CONSTRAINT DF_EffectiveSchema_AppliedAt DEFAULT (sysutcdatetime()),

    CONSTRAINT CK_EffectiveSchema_Singleton CHECK (EffectiveSchemaSingletonId = 1),
    CONSTRAINT UX_EffectiveSchema_EffectiveSchemaHash UNIQUE (EffectiveSchemaHash)
);

CREATE TABLE dms.SchemaComponent (
    EffectiveSchemaHash nvarchar(64) NOT NULL
        CONSTRAINT FK_SchemaComponent_EffectiveSchemaHash
        REFERENCES dms.EffectiveSchema (EffectiveSchemaHash) ON DELETE CASCADE,
    ProjectEndpointName nvarchar(128) NOT NULL,
    ProjectName nvarchar(256) NOT NULL,
    ProjectVersion nvarchar(32) NOT NULL,
    IsExtensionProject bit NOT NULL,
    CONSTRAINT PK_SchemaComponent PRIMARY KEY CLUSTERED (EffectiveSchemaHash, ProjectEndpointName)
);
```

##### EffectiveSchemaHash Calculation

`EffectiveSchemaHash` is a deterministic fingerprint of the configured schema set (core + extensions) as it affects relational mapping. It must be stable across file ordering, whitespace, and JSON property ordering.

Determinism contract:

- For a fixed effective schema set and relational mapping version, the computed `EffectiveSchemaHash` string (lowercase hex, 64 chars) is **byte-for-byte stable** across runs and environments.

Recommendations:

- Use `SHA-256` and store as lowercase hex (64 chars).
- Require a single `ApiSchemaFormatVersion` across core + extensions (fail fast if they differ).
- Validate that each configured `ApiSchema.json` file contributes exactly one `projectSchema` entry.
- Exclude OpenAPI payloads from hashing to avoid churn and reduce input size:
  - `projectSchema.openApiBaseDocuments`
  - `projectSchema.resourceSchemas[*].openApiFragments`
  - `projectSchema.abstractResources[*].openApiFragment`
- Keep arrays in-order (many arrays are semantically ordered), but sort objects by property name recursively.
- Include the DMS-controlled release-line constant **`RelationalMappingVersion`**. A bump
  forces a mismatch even if ApiSchema content is unchanged; generated DDL and mapping-set
  output themselves are not hashed.

Canonical JSON contract (normative for `canonicalizeJson(...)`):

- Parse JSON into a token tree and re-emit it as canonical UTF-8 bytes:
  - JSON objects: properties sorted recursively by property name using `StringComparer.Ordinal`.
  - JSON arrays: element order preserved (no sorting).
  - No insignificant whitespace in the canonical output (stable minified JSON).
- Canonicalization MUST NOT depend on:
  - JSON file ordering,
  - JSON object property ordering,
  - whitespace/indentation,
  - or platform line endings.
- `removeOpenApiPayloads(...)` MUST be applied before canonicalization.
- Implementation must be centralized: the DDL generator, mapping pack builder, and runtime compilation (when enabled) must use the same `EffectiveSchemaHashCalculator` implementation and the same canonicalization rules.

`RelationalMappingVersion` contract:

- `RelationalMappingVersion` is a single DMS-owned release-line constant: `v3` in 8.1.0 and `v4` in 8.1.1.
- The value used in the `EffectiveSchemaHash` manifest MUST match the value used for mapping pack selection (`relational_mapping_version` in `.mpack`).
- Bump at most once per release, only when relational mapping changes, and never lower it. A patch
  release counts as a release. DMS-1746 made the 8.1.1 bump to `v4`; further changes before 8.1.1
  ships keep it. The next eligible bump is `v5` at the first qualifying mapping change after that.
- Holding the version within a release means a mapping-only physical change can retain `EffectiveSchemaHash`. Startup
  validation cannot detect that older physical schema through this hash; deliberately
  reprovision affected databases and verify template catalogs against the implementation
  baseline. A same-hash provisioning rerun is not a schema conversion.

Algorithm (suggested):

1. Parse the configured core + extension ApiSchema files.
2. For each file, extract:
   - `ApiSchemaFormatVersion` (`apiSchemaVersion`)
   - the `projectSchema` entry (after removing OpenAPI payloads)
3. Sort projects by `ProjectEndpointName`.
4. Compute `ProjectHash = SHA-256(canonicalJson(projectSchema))` for each project.
5. Compute `EffectiveSchemaHash = SHA-256(manifestString)` where `manifestString` is:
   - a constant header (e.g., `dms-effective-schema-hash:v1`)
   - a constant mapping version (e.g., `relationalMappingVersion=v4`)
   - `ApiSchemaFormatVersion`
   - one line per project: `ProjectEndpointName|ProjectName|ProjectVersion|IsExtensionProject|ProjectHash`

Pseudocode:

```text
const HashVersion = "dms-effective-schema-hash:v1"
const RelationalMappingVersion = "v4"

projects = []
apiSchemaFormatVersion = null
for file in configuredApiSchemaFiles:
  json = parse(file)
  apiSchemaFormatVersion = apiSchemaFormatVersion ?? json.apiSchemaVersion
  assert(apiSchemaFormatVersion == json.apiSchemaVersion)
  projectSchema = json.projectSchema
  projectEndpointName = projectSchema.projectEndpointName
  projectSchema = removeOpenApiPayloads(projectSchema)
  projectHash = sha256hex(canonicalizeJson(projectSchema))
  projects.add({
    projectEndpointName,
    projectName: projectSchema.projectName,
    projectVersion: projectSchema.projectVersion,
    isExtensionProject: projectSchema.isExtensionProject,
    projectHash
  })

projects = sortBy(projects, p => p.projectEndpointName)

manifest =
  HashVersion + "\n" +
  "relationalMappingVersion=" + RelationalMappingVersion + "\n" +
  "apiSchemaFormatVersion=" + apiSchemaFormatVersion + "\n" +
  join(projects, "\n",
    p.projectEndpointName + "|" +
    p.projectName + "|" +
    p.projectVersion + "|" +
    p.isExtensionProject + "|" +
    p.projectHash)

effectiveSchemaHash = sha256hex(utf8(manifest))
```

Conformance tests (required):

- Provide small fixture schema sets with expected hash outputs to lock down:
  - stability across file ordering, whitespace, and JSON property ordering,
  - stable exclusion of OpenAPI payload sections,
  - and deterministic inclusion of `RelationalMappingVersion`.
- Any intentional change to canonicalization or the hashed schema surface must update fixtures in a controlled “bless” workflow (see `ddl-generator-testing.md`).

##### 5) `dms.DocumentCache` (always-provisioned optional projection)

This section is the sole owner of the table's physical row shape, column types, keys,
constraints, indexes, and triggers. It does not define projection or streaming behavior.
The [projector/source ADR](cdc/0001-relational-cdc-projector-and-sources.md#cached-document-contract)
owns cached-document semantics, freshness, reconciliation, and lifecycle. The
[topic/message ADR](cdc/0002-kafka-topic-and-message-contract.md) owns public stream
mapping and compatibility. [`cdc-streaming.md`](cdc/cdc-streaming.md) owns configuration,
deployment, readiness, and operations.

Denormalized resource naming:

- `ProjectName`/`ResourceName` are denormalized copies from `dms.ResourceKey`.
- `ResourceVersion` is the schema/project version (SemVer) from `ApiSchema.json`
  (`projectSchema.projectVersion`), stored canonically on `dms.ResourceKey` and
  denormalized here.

Denormalized owner timestamps:

- `ContentCreatedAt` is a copy of the resource owner's `ContentCreatedAt`. Only the
  materialized candidate writes it, so it has no clock default, unlike `ComputedAt`.

Denormalized document identity:

- `DocumentId` remains the compact cache primary key and the `ON DELETE CASCADE`
  foreign key to `dms.Document`. SQL Server keeps it as the clustered key.
- `DocumentUuid` is a non-indexed denormalized copy. `dms.DocumentCache` has no unique
  constraint or index on `DocumentUuid`.
- Provider-specific `DocumentCache` insert/update validation triggers join the incoming
  `DocumentId` to `dms.Document` through its existing primary key and reject the statement
  unless the incoming `DocumentUuid` exactly equals the canonical row's `DocumentUuid`.
  The existing foreign key remains responsible for rejecting a missing parent and fencing
  deletion.
- Canonical `dms.Document.DocumentUuid` is immutable after document creation. DMS update
  plans never assign it; identity changes do not change the public document UUID.

This implies one cache row per canonical `DocumentId`, with a UUID matching its canonical
parent, without adding a composite or UUID index to `dms.Document`. The canonical table's
existing `UX_Document_DocumentUuid` continues to own public-ID lookup and uniqueness.
Because every cache UUID is trigger-validated against that unique canonical value, another
cache UUID index would be redundant.

**PostgreSQL**

```sql
CREATE TABLE dms.DocumentCache (
    DocumentId bigint PRIMARY KEY
        REFERENCES dms.Document (DocumentId) ON DELETE CASCADE,
    DocumentUuid uuid NOT NULL,
    ProjectName varchar(256) NOT NULL,
    ResourceName varchar(256) NOT NULL,
    ResourceVersion varchar(32) NOT NULL,
    ContentVersion bigint NOT NULL,
    StreamEtag varchar(64) NOT NULL,
    LastModifiedAt timestamp with time zone NOT NULL,
    ContentCreatedAt timestamp with time zone NOT NULL,
    DocumentJson jsonb NOT NULL,
    ComputedAt timestamp with time zone NOT NULL DEFAULT now(),
    CONSTRAINT CK_DocumentCache_JsonObject CHECK (jsonb_typeof(DocumentJson) = 'object')
);
```

**SQL Server**

The SQL Server `v2` physical baseline uses native `json` for this column. The named
check restricts the root to a JSON object. SQL Server provisioning verifies the
[physical baseline marker](#6a-dmsmssqlphysicalschema-sql-server-physical-baseline)
and the actual column type together.

```sql
CREATE TABLE dms.DocumentCache (
    DocumentId bigint NOT NULL,
    DocumentUuid uniqueidentifier NOT NULL,
    ProjectName nvarchar(256) NOT NULL,
    ResourceName nvarchar(256) NOT NULL,
    ResourceVersion nvarchar(32) NOT NULL,
    ContentVersion bigint NOT NULL,
    StreamEtag varchar(64) NOT NULL,
    LastModifiedAt datetime2(7) NOT NULL,
    ContentCreatedAt datetime2(7) NOT NULL,
    DocumentJson json NOT NULL,
    ComputedAt datetime2(7) NOT NULL CONSTRAINT DF_DocumentCache_ComputedAt DEFAULT (sysutcdatetime()),
    CONSTRAINT PK_DocumentCache PRIMARY KEY CLUSTERED (DocumentId),
    CONSTRAINT FK_DocumentCache_Document FOREIGN KEY (DocumentId)
        REFERENCES dms.Document (DocumentId) ON DELETE CASCADE,
    CONSTRAINT CK_DocumentCache_IsJsonObject CHECK (ISJSON(DocumentJson, OBJECT) = 1)
);
```

The DDL emitter also creates the provider-equivalent identity validation trigger. The
stable trigger name is `TR_DocumentCache_ValidateDocumentUuid`; PostgreSQL uses the stable
function name `TF_DocumentCache_ValidateDocumentUuid`:

- PostgreSQL uses a `BEFORE INSERT OR UPDATE` trigger on `dms.DocumentCache`. It reads the
  canonical UUID by `NEW.DocumentId`, returns the row when they match, and raises an
  integrity error when they differ. The subsequent foreign-key check handles a missing
  canonical row.
- SQL Server uses one set-based `AFTER INSERT, UPDATE` trigger. It joins `inserted` to
  `dms.Document` by `DocumentId` and throws when any UUID differs, rolling back the
  statement. The foreign key is checked independently for a missing canonical row.

The trigger compares only fixed-width identity values and uses the existing canonical
`DocumentId` primary-key access path. It does not parse `DocumentJson`, add work to normal
canonical document writes, or require a `DocumentCache.DocumentUuid` index. Projector
writer behavior is owned by the projector/source ADR; this trigger is only its physical
database backstop.

##### 5a) `dms.DocumentProjectionWork` (always-provisioned durable projection work)

This table is the coalesced completeness inventory for optional `DocumentCache`
projection. Runtime enqueue, acknowledgement, fairness, rebuild, and scrub behavior is
owned by the
[projector/source ADR](cdc/0001-relational-cdc-projector-and-sources.md#durable-work-and-lifecycle).

**PostgreSQL**

```sql
CREATE TABLE dms.DocumentProjectionWork (
    DocumentId bigint NOT NULL,
    RequiredContentVersion bigint NOT NULL,
    FirstEnqueuedAt timestamp with time zone NOT NULL,
    LastEnqueuedAt timestamp with time zone NOT NULL,
    CONSTRAINT PK_DocumentProjectionWork PRIMARY KEY (DocumentId),
    CONSTRAINT FK_DocumentProjectionWork_Document FOREIGN KEY (DocumentId)
        REFERENCES dms.Document (DocumentId) ON DELETE CASCADE
);

CREATE INDEX IX_DocumentProjectionWork_FirstEnqueuedAt_DocumentId
    ON dms.DocumentProjectionWork (FirstEnqueuedAt, DocumentId);
```

**SQL Server**

```sql
CREATE TABLE dms.DocumentProjectionWork (
    DocumentId bigint NOT NULL,
    RequiredContentVersion bigint NOT NULL,
    FirstEnqueuedAt datetime2(7) NOT NULL,
    LastEnqueuedAt datetime2(7) NOT NULL,
    CONSTRAINT PK_DocumentProjectionWork PRIMARY KEY CLUSTERED (DocumentId),
    CONSTRAINT FK_DocumentProjectionWork_Document FOREIGN KEY (DocumentId)
        REFERENCES dms.Document (DocumentId) ON DELETE CASCADE
);

CREATE INDEX IX_DocumentProjectionWork_FirstEnqueuedAt_DocumentId
    ON dms.DocumentProjectionWork (FirstEnqueuedAt, DocumentId);
```

V1 deliberately defines no claim, lease, worker-owner, attempt-count, dead-letter, epoch,
or baseline-cursor columns.

The stable PostgreSQL trigger/function inventory is:

- `TR_Document_EnqueueProjectionInsert` using
  `TF_Document_EnqueueProjectionInsert`, an `AFTER INSERT` statement trigger with a
  `NEW TABLE` transition relation; and
- `TR_Document_EnqueueProjectionUpdate` using
  `TF_Document_EnqueueProjectionUpdate`, an `AFTER UPDATE` statement trigger with
  `OLD TABLE` and `NEW TABLE` transition relations that selects only rows whose
  `ContentVersion` changed.

The stable SQL Server inventory is one set-based
`TR_Document_EnqueueProjectionWork` `AFTER INSERT, UPDATE` trigger over `inserted` and
`deleted`. It enqueues every inserted row and, for updates, only rows whose
`inserted.ContentVersion` differs from `deleted.ContentVersion`; an update that leaves
`ContentVersion` unchanged performs no work-table DML and does not change either enqueue
timestamp. A SQL Server projection target requires server-level `nested triggers` with
`value_in_use = 1` so indirect resource `*_Stamp` trigger updates to `dms.Document` reach
this trigger.

Each implementation reads exactly the `StateId = 1` lifecycle row once per statement. A
missing row or unreadable/invalid lifecycle raises an enqueue error rather than being
treated as `Disabled`. In `Tracking`, `Resetting`, or `Rebuilding`, it upserts every
changed document, keeps the greater current or incoming `RequiredContentVersion`,
preserves `FirstEnqueuedAt` while work remains, and advances `LastEnqueuedAt` only when the
required version advances. In `Disabled`, it performs no work-table DML. Errors are not
suppressed: any enqueue failure rolls back the complete canonical statement and
transaction.

Runtime target initialization and activation from `Disabled` validate the SQL Server
nested-trigger prerequisite. Generated `*_Stamp` triggers do not read
`sys.configurations`. Runtime validation and the unsupported-change boundary are owned by
[`cdc-streaming.md`](cdc/cdc-streaming.md#configuration-and-projection-target-selection).

Trigger execution has a narrow encapsulation boundary without creating separate runtime
DMS database identities:

- PostgreSQL functions are hardened `SECURITY DEFINER` functions owned by a dedicated
  non-login projection-enqueue owner. They set a fixed safe `search_path` containing only
  `pg_catalog` and explicitly schema-qualify every DMS object. The owner receives only the
  state read and work-table DML needed by the trigger. `PUBLIC` receives no function
  execution or work-table mutation rights. Test-only restricted canonical-writer
  principals prove that ordinary DML on `dms.Document` can fire the trigger without a
  direct `INSERT`, `UPDATE`, or `DELETE` grant on `dms.DocumentProjectionWork`.
- SQL Server uses the same-owner ownership chain with static schema-qualified references
  and no `EXECUTE AS` principal. Test-only restricted canonical-writer principals prove
  the equivalent trigger-encapsulation property without direct work-table permission.
- Production uses one deployment-supplied DMS data-store credential with the union of
  canonical write, projection, and projection-administration permissions. DDL creates no
  separate runtime identities, role switching, connection strings, or grant matrix for
  those application capabilities; narrow application interfaces enforce their use.
  E19 owns the separate deployment-supplied CDC credential and ensures it receives no
  `DocumentProjectionWork` capture or DML access.

Provider DB-apply tests and introspection must prove trigger counts/names, set-based
multi-row behavior, lifecycle gating, complete-transaction rollback, direct-DML denial for
the test-only restricted writer, missing-singleton failure, and delete cascade. Runtime
and activation tests own the SQL Server nested-trigger prerequisite.

##### 6) `dms.DocumentCacheState` (singleton projection state)

Always-provisioned singleton physical state for the projection lifecycle and orthogonal
cache-ahead invariant. Its runtime meaning and legal transitions are owned by the
projector/source ADR.

**PostgreSQL**

```sql
CREATE TABLE dms.DocumentCacheState (
    StateId smallint NOT NULL,
    ProjectionLifecycleState varchar(16) NOT NULL,
    CacheAheadRecoveryRequired boolean NOT NULL,
    CONSTRAINT PK_DocumentCacheState PRIMARY KEY (StateId),
    CONSTRAINT CK_DocumentCacheState_Singleton CHECK (StateId = 1),
    CONSTRAINT CK_DocumentCacheState_Lifecycle CHECK (
        ProjectionLifecycleState IN ('Disabled', 'Resetting', 'Rebuilding', 'Tracking')
    )
);

INSERT INTO dms.DocumentCacheState
    (StateId, ProjectionLifecycleState, CacheAheadRecoveryRequired)
VALUES (1, 'Disabled', false)
ON CONFLICT (StateId) DO NOTHING;
```

**SQL Server**

```sql
CREATE TABLE dms.DocumentCacheState (
    StateId smallint NOT NULL,
    ProjectionLifecycleState varchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL,
    CacheAheadRecoveryRequired bit NOT NULL,
    CONSTRAINT PK_DocumentCacheState PRIMARY KEY CLUSTERED (StateId),
    CONSTRAINT CK_DocumentCacheState_Singleton CHECK (StateId = 1),
    CONSTRAINT CK_DocumentCacheState_Lifecycle CHECK (
        (ProjectionLifecycleState = 'Disabled' AND DATALENGTH(ProjectionLifecycleState) = 8)
        OR (ProjectionLifecycleState = 'Resetting' AND DATALENGTH(ProjectionLifecycleState) = 9)
        OR (ProjectionLifecycleState = 'Rebuilding' AND DATALENGTH(ProjectionLifecycleState) = 10)
        OR (ProjectionLifecycleState = 'Tracking' AND DATALENGTH(ProjectionLifecycleState) = 8)
    )
);

IF NOT EXISTS (SELECT 1 FROM dms.DocumentCacheState WHERE StateId = 1)
    INSERT INTO dms.DocumentCacheState
        (StateId, ProjectionLifecycleState, CacheAheadRecoveryRequired)
    VALUES (1, 'Disabled', 0);
```

Provisioning creates exactly the `StateId = 1` row in `Disabled` with the latch clear.
Ordinary provisioning reruns never change lifecycle, latch, cache, or pending work. The
binary SQL Server collation plus explicit byte lengths makes the four ASCII lifecycle
tokens exact even when the database default collation is case-insensitive or a comparison
would otherwise ignore trailing spaces. Provider constraint tests reject casing variants,
leading/trailing whitespace, empty strings, and every other unknown value. The check
constraint validates the stored token; it does not encode the transition graph, and no
database trigger changes lifecycle state autonomously. Serialized administrative commands
enforce and test the supported transition edges. The
[projector/source ADR](cdc/0001-relational-cdc-projector-and-sources.md#durable-work-and-lifecycle)
owns the supported transitions, shared/exclusive state-row locking, administrative mutex,
and recovery behavior.

##### 6a) `dms.MssqlPhysicalSchema` (SQL Server physical baseline)

This SQL Server-only core table records the physical baseline of `DocumentCache.DocumentJson`.

```sql
CREATE TABLE dms.MssqlPhysicalSchema (
    SingletonId smallint NOT NULL,
    MssqlPhysicalSchemaVersion varchar(2) NOT NULL,
    CONSTRAINT PK_MssqlPhysicalSchema PRIMARY KEY CLUSTERED (SingletonId),
    CONSTRAINT CK_MssqlPhysicalSchema_Singleton CHECK (SingletonId = 1)
);
```

Fresh provisioning inserts `(1, 'v2')` in the marker's table-creation branch. A compatible
rerun preserves the row after verifying its exact value and the built-in `json` column.
A database with no marker and the built-in `nvarchar(max)` cache column is legacy `v1`.
The [provisioning preflight](ddl-generation.md#sql-server-physical-baseline-preflight)
rejects legacy or incomplete baselines without repairing them. The marker belongs to
the DMS physical inventory. The CDC source inventory continues to cover the cache and
heartbeat tables.

##### 7) `dms.CdcHeartbeat` (opt-in CDC integration object)

Provider CDC setup provisions this singleton only when CDC is selected. It is not part of
ordinary relational provisioning.

**PostgreSQL**

```sql
CREATE TABLE dms.CdcHeartbeat (
    HeartbeatId smallint PRIMARY KEY,
    HeartbeatSequence bigint NOT NULL,
    HeartbeatAt timestamp with time zone NOT NULL,
    CONSTRAINT CK_CdcHeartbeat_Singleton CHECK (HeartbeatId = 1),
    CONSTRAINT CK_CdcHeartbeat_Sequence CHECK (HeartbeatSequence >= 0)
);

INSERT INTO dms.CdcHeartbeat (HeartbeatId, HeartbeatSequence, HeartbeatAt)
VALUES (1, 0, now())
ON CONFLICT (HeartbeatId) DO NOTHING;
```

**SQL Server**

```sql
CREATE TABLE dms.CdcHeartbeat (
    HeartbeatId smallint NOT NULL,
    HeartbeatSequence bigint NOT NULL,
    HeartbeatAt datetime2(7) NOT NULL,
    CONSTRAINT PK_CdcHeartbeat PRIMARY KEY CLUSTERED (HeartbeatId),
    CONSTRAINT CK_CdcHeartbeat_Singleton CHECK (HeartbeatId = 1),
    CONSTRAINT CK_CdcHeartbeat_Sequence CHECK (HeartbeatSequence >= 0)
);

IF NOT EXISTS (SELECT 1 FROM dms.CdcHeartbeat WHERE HeartbeatId = 1)
    INSERT INTO dms.CdcHeartbeat (HeartbeatId, HeartbeatSequence, HeartbeatAt)
    VALUES (1, 0, sysutcdatetime());
```

The integration design owns the provider action query, capture enablement, source-position
barrier, and operational use of this physical row; see
[`cdc-streaming.md`](cdc/cdc-streaming.md#provider-source-position-barrier).

### Authorization companion objects (schema: `auth`)

DMS authorization is enforced using a small set of companion tables/views, aligned with the ODS authorization strategy model and adapted for a relational primary store. See [auth.md](auth.md) for the normative behavior and query patterns.

Baseline objects:

- `auth.EducationOrganizationIdToEducationOrganizationId` (table): EdOrg hierarchy closure used by relationship-based authorization strategies.
- Relationship views that output **DocumentIds** for person types (hard-coded definitions; used by relationship-based strategies):
  - `auth.EducationOrganizationIdToStudentDocumentId`
  - `auth.EducationOrganizationIdToContactDocumentId`
  - `auth.EducationOrganizationIdToStaffDocumentId`
  - `auth.EducationOrganizationIdToStudentDocumentIdThroughResponsibility`

Custom, implementer-defined authorization views (for `{BasisResource}With{SomeDescription}` strategies) are also in the `auth` schema, but are not derived from `ApiSchema.json` and are not listed exhaustively here. In DMS, these custom views should output the basis resource’s `DocumentId` rather than natural keys (see [auth.md](auth.md)).

### Resource tables (schema per project)

Each project gets a schema derived from `ProjectEndpointName` (e.g., `ed-fi` → `edfi`, `tpdm` → `tpdm`). Core `dms.*` tables remain in `dms`.

For each resource `R`:

#### Root table: `{schema}.{R}`

One row per document; PK is `DocumentId` (shared surrogate key).

Typical structure:

- `DocumentId BIGINT` **PK/FK** → `dms.Document(DocumentId)` ON DELETE RESTRICT (PostgreSQL) / ON DELETE NO ACTION (SQL Server)
  - This foreign key is a referential-integrity safety net, not the primary deletion path. The DMS write path deletes the concrete resource row before deleting the corresponding `dms.Document` row (within the same transaction) so that the resource's `_Stamp` trigger can read `DocumentUuid` and `ContentVersion` from `dms.Document` before the parent row is removed. See [change-queries.md](change-queries.md) §"Cascade-ordering requirement for deletes" for the trigger-side rationale.
  - The delete action is the relational model's `ReferentialAction.Restrict` (manifest `on_delete: "Restrict"`), the single-probe check on both engines, and the same rule applies to `dms.Descriptor`. It replaced `ON DELETE CASCADE` (DMS-1268): because the root row is already gone, the cascade never had anything to delete, but SQL Server compiles every root table's cascade into the `dms.Document` DELETE plan (hundreds of tables, 16x slower on the volume test), and PostgreSQL's `NO ACTION` would re-check the parent key before probing each referencing table (two statements per foreign key per delete). With RESTRICT / NO ACTION a direct `DELETE FROM dms.Document` that still has a live root row fails instead of silently cascading. The cascade-maintained tables keep `ON DELETE CASCADE`: `dms.DocumentCache`, `dms.DocumentProjectionWork`, the abstract identity tables, and the child collection and extension tables.
  - The decision record [0001-document-safety-net-foreign-key-delete-action.md](data-model/0001-document-safety-net-foreign-key-delete-action.md) assesses the alternatives (dropping the keys, asynchronous purge, replica-role deletes, partitioning, hand-rolled RI), records the measurements, and states the condition under which the question is reopened.
- Natural key columns (from `identityJsonPaths`) → **API-semantic** unique constraint derived from the identity endpoint bindings.
  - Scalar identity elements map to scalar path/binding columns.
  - Descriptor identity elements map to resolved `..._DescriptorId` FK columns.
  - Identity elements that come from document reference objects map to the corresponding resolved `..._DocumentId` FK columns only; propagated per-site identity-part binding columns do not participate in `UX_<R>_NK`.
  - Under key unification, per-site identity-part binding columns may be generated/persisted aliases of canonical storage columns. Those columns preserve path semantics for FK/cascade consistency, query binding, and reconstitution, but root natural-key uniqueness for a reference-sourced part is by resolved `..._DocumentId`.
- Reference key columns → **FK- and probe-supporting** unique constraint over `(<StorageIdentityParts...>, DocumentId)` (the referenced key used by composite reference FKs and natural-key probes).
  - Emit `UX_<R>_RefKey` for every concrete resource root that some other resource in the effective schema references (the existing `EnsureTargetUnique` rule). Emission stays conditional: reference resolution can only target referenced resources, and never-referenced roots (dominated by high-volume leaf tables) do not carry a wide identity index they cannot be probed through. Change Query `/deletes` recreated-row detection uses the RefKey where present and otherwise keeps its `UX_<R>_NK`-based plan; see `natural-key-resolution.md` § "`/deletes` recreated-row detection on never-referenced resources".
  - Under key unification, `<StorageIdentityParts...>` uses canonical storage columns (never per-site `UnifiedAlias` binding columns); see `key-unification.md`.
- Scalar columns for top-level non-collection properties
- Reference columns (document references):
  - For each reference site, store:
    - `..._DocumentId BIGINT` (stable FK key part), and
    - one **binding/path** column per referenced identity field (e.g., `{RefBaseName}_{IdentityPart}`).
      - Under key unification, these per-site columns remain in the table shape but may be generated/persisted `UnifiedAlias` columns of canonical storage columns; see `key-unification.md`.
  - Enforce a composite reference FK using only stored/writable **storage** columns:
    - `FOREIGN KEY (<StorageIdentityParts...>, ..._DocumentId) REFERENCES <TargetRefKey>(<TargetStorageIdentityParts...>, DocumentId)`
      - For each referenced identity part, derive the referencing-side storage column by mapping the per-site binding column through `DbColumnModel.Storage` (i.e., when the binding column is a `UnifiedAlias`, use its canonical column).
      - FKs MUST NOT be defined over `UnifiedAlias` columns (generated columns are not cascade targets).
      - PostgreSQL:
        - abstract and transitively mutable concrete targets: `ON UPDATE CASCADE`
        - immutable concrete targets: `ON UPDATE NO ACTION`
      - SQL Server:
        - immutable concrete targets use `ON UPDATE NO ACTION`
        - abstract and transitively mutable concrete targets use native full-composite `ON UPDATE CASCADE` where
          permitted; [SQL Server foreign-key pruning](sql-server-pruning.md) deterministically retains safe cascades,
          changes only safe convergence cuts to `ON UPDATE NO ACTION`, and rejects unsupported topology
        - the pruning selector considers only `ON UPDATE` candidate cascades. SQL Server evaluates cascade trees
          initiated by `DELETE` and `UPDATE` statements separately; structural `ON DELETE CASCADE` paths remain
          governed by the existing delete model.
  - Add an all-or-none CHECK constraint per reference site:
    - if `..._DocumentId` is `NULL`, all identity-part binding columns for that reference site are `NULL`
    - if `..._DocumentId` is not `NULL`, all identity-part binding columns for that reference site are not `NULL`
    - Note: this is intentionally defined over the per-site binding/alias columns (not canonical storage columns) to preserve optional-reference presence semantics.
  - Descriptor references use `..._DescriptorId int` FKs to `dms.Descriptor(DescriptorId)`.
    Document-reference FKs and collection row IDs remain `bigint`. Descriptor metadata
    updates do not rewrite compact reference keys.

#### Child tables for collections

For each JSON array of objects under the resource:

`{schema}.{R}_{CollectionPath}` (name derived deterministically; see Naming Rules)

- `CollectionItemId BIGINT NOT NULL` (internal stable row identity; primary key; default sourced from `dms.CollectionItemIdSequence`)
- Parent scope columns:
  - every collection table stores `<RootResource>_DocumentId BIGINT`; for root-level arrays this is the direct FK → `{schema}.{R}(DocumentId)` ON DELETE CASCADE
  - nested arrays additionally store `ParentCollectionItemId BIGINT` FK → the immediate parent collection table’s `CollectionItemId`
  - nested arrays keep `<RootResource>_DocumentId` consistent with the parent chain via a composite FK `(ParentCollectionItemId, <RootResource>_DocumentId)` → parent `(CollectionItemId, <RootResource>_DocumentId)`; this avoids a second cascading root FK on SQL Server
- `Ordinal INT NOT NULL` (preserve array order for reconstitution)
- Primary key is `CollectionItemId`
- Scalar columns for the element object
- Reference/descriptor FK columns as above
- Unique constraint on `(ParentScope, Ordinal)` to preserve sibling ordering
  - On SQL Server this constraint also clusters the table, and the primary key is nonclustered. Its key starts
    with the document so that the rows of one document are stored together:
    `(<RootResource>_DocumentId, Ordinal)`, or `(<RootResource>_DocumentId, ParentCollectionItemId, Ordinal)`
    for a nested array.
- Unique constraints derived from the compiled collection semantic identity (separate from the PK). For a persisted
  multi-item collection scope, that identity is the non-empty ordered member set compiled from exactly one of two
  sources:
  - non-reference-backed scopes use the applicable scope-resolved `arrayUniquenessConstraints` entry, and
  - reference-backed scopes whose AUC-derived identity is still empty use exactly one qualifying scope-local
    `DocumentReferenceBinding` in `documentPathsMapping.referenceJsonPaths` order, with every compiled member bound
    to the reference `..._DocumentId` FK column rather than to propagated identity columns.
  Those API-semantic collection UNIQUE constraints derive from the compiled identity rather than from raw
  `arrayUniquenessConstraints` alone. DMS does not fall back to ordinals or hidden/internal row ids, and
  validation/compilation fails if a supported model cannot supply identity from either source.

Nested collections attach to the immediate parent collection row by `ParentCollectionItemId`, while extension/common-type scope tables under collections use the same stable collection row identity.

#### Abstract identity tables for polymorphic references

Some Ed-Fi references target **abstract resources** (polymorphic references), notably:

- `EducationOrganization` (e.g., `educationOrganizationReference`)
- `GeneralStudentProgramAssociation` (e.g., `generalStudentProgramAssociationReference`)

Abstract resources have **no physical root table**, but composite FKs (and any identity-update propagation) require a concrete FK target with the required identity columns.

This redesign provisions an **identity table per abstract resource**:

- Table name: `{schema}.{AbstractResource}Identity` (deterministic; provisioned with the rest of the schema).
- Columns:
  - `DocumentId` (PK; paired with `ResourceKeyId` in the composite FK to `dms.Document(DocumentId, ResourceKeyId)` ON DELETE CASCADE)
  - abstract identity fields in `abstractResources[A].identityJsonPaths` order
  - `ResourceKeyId` (NOT NULL; paired with `DocumentId` in the composite FK to `dms.Document(DocumentId, ResourceKeyId)`; concrete member resource key projected for abstract reference compatibility checks)
  - `Discriminator` (NOT NULL; concrete member discriminator literal in `ProjectName:ResourceName` format; useful for diagnostics)
- Unique constraints:
  - `UX_<AbstractResource>Identity_NK UNIQUE (<AbstractIdentityFields...>)`
    - columns are exactly the abstract identity fields in `abstractResources[A].identityJsonPaths` order
    - excludes `DocumentId`, `ResourceKeyId`, and `Discriminator`; these columns are payload or row identity, not abstract identity equality
    - enforces cross-subclass abstract identity uniqueness after `dms.ReferentialIdentity` is removed
  - `UX_<AbstractResource>Identity_RefKey UNIQUE (<AbstractIdentityFields...>, DocumentId)`
    - uses the same abstract identity-field order with `DocumentId` last
    - excludes `ResourceKeyId` and `Discriminator`; the resolver may project `ResourceKeyId` from the matched row, but it is not part of the key
    - serves as the composite FK target and natural-key probe target for abstract reference sites
- Document/resource FK:
  - `FK_<AbstractResource>Identity_DocumentResourceKey FOREIGN KEY (DocumentId, ResourceKeyId) REFERENCES dms.Document(DocumentId, ResourceKeyId) ON DELETE CASCADE`.
  - This constrains the authoritative abstract-reference compatibility key to the owning document's concrete resource key while keeping `ResourceKeyId` out of abstract identity equality. `dms.Document.ResourceKeyId` remains the FK-constrained path to the seeded `dms.ResourceKey` mapping.
- Maintenance:
  - triggers on each concrete member root table upsert the corresponding `{AbstractResource}Identity` row on insert/update of the concrete identity fields (including identity renames), populating `ResourceKeyId` from compile-time concrete-member metadata.
  - root deletes do not generate a separate abstract-identity delete trigger. The identity row is owned by
    `dms.Document` and is removed by `FK_<AbstractResource>Identity_DocumentResourceKey ... ON DELETE CASCADE`
    when the write path deletes the owning `dms.Document` row in the same transaction after deleting the concrete
    root row.
- FKs for abstract reference sites:
  - referencing tables use composite FKs to `{schema}.{AbstractResource}Identity(<AbstractIdentityFields...>, DocumentId)`, backed by `UX_<AbstractResource>Identity_RefKey`.
    - PostgreSQL: `ON UPDATE CASCADE`.
    - SQL Server: native full-composite `ON UPDATE CASCADE` where retained by
      [SQL Server foreign-key pruning](sql-server-pruning.md), otherwise a safe `ON UPDATE NO ACTION` cut.

Diagnostic/integration view: `{schema}.{AbstractResource}_View`

A union view may also be provisioned per abstract resource for diagnostics/ad-hoc querying:

- View name: `{schema}.{AbstractResource}_View`
- Columns: `DocumentId`, abstract identity fields in `identityJsonPaths` order, `ResourceKeyId`, `Discriminator` (NOT NULL; literal format `ProjectName:ResourceName`)
- Rows: `UNION ALL` over concrete member root tables, projecting `DocumentId`, the abstract identity fields (including identity renames), and compile-time concrete-member literals for `ResourceKeyId` and `Discriminator`; `ResourceKeyId` is not derived from `Discriminator`

Usage:

- Not required for abstract write-time reference resolution: the natural-key resolver probes the required `{AbstractResource}Identity` table by `UX_<AbstractResource>Identity_RefKey` and projects `DocumentId` plus concrete `ResourceKeyId`.
- Not required for read-time reference identity projection (reference identity fields are stored locally on the referrer and
  kept consistent via database propagation: PostgreSQL cascades and SQL Server native cascades/cuts governed by
  [SQL Server foreign-key pruning](sql-server-pruning.md)).
- Not required for membership/type validation (enforced by the composite FK to `{AbstractResource}Identity`).
- Not required for API correctness; implementations must not make successful writes or reference compatibility checks depend on this view.

DDL generation requirement when emitted:

- View SQL must be deterministic and canonicalized: stable `UNION ALL` arm ordering, stable select-list ordering from `identityJsonPaths` order, and explicit casts where needed for cross-engine union compatibility.
- `Discriminator` literals are emitted as `ProjectName:ResourceName`; derivation fails fast when any value exceeds 256 characters.

The examples below use `<...ResourceKeyId>` placeholders for the generated smallint literals assigned by `dms.ResourceKey`.

**PostgreSQL example: `EducationOrganization_View`**

```sql
CREATE OR REPLACE VIEW edfi.EducationOrganization_View AS
SELECT
    s.DocumentId,
    s.SchoolId AS EducationOrganizationId,
    CAST(<SchoolResourceKeyId> AS smallint) AS ResourceKeyId,
    'Ed-Fi:School'::varchar(256) AS Discriminator
FROM edfi.School s
UNION ALL
SELECT
    lea.DocumentId,
    lea.LocalEducationAgencyId AS EducationOrganizationId,
    CAST(<LocalEducationAgencyResourceKeyId> AS smallint) AS ResourceKeyId,
    'Ed-Fi:LocalEducationAgency'::varchar(256) AS Discriminator
FROM edfi.LocalEducationAgency lea
UNION ALL
SELECT
    sea.DocumentId,
    sea.StateEducationAgencyId AS EducationOrganizationId,
    CAST(<StateEducationAgencyResourceKeyId> AS smallint) AS ResourceKeyId,
    'Ed-Fi:StateEducationAgency'::varchar(256) AS Discriminator
FROM edfi.StateEducationAgency sea;
```

**SQL Server example: `EducationOrganization_View`**

```sql
CREATE OR ALTER VIEW edfi.EducationOrganization_View AS
SELECT
    s.DocumentId,
    s.SchoolId AS EducationOrganizationId,
    CAST(<SchoolResourceKeyId> AS smallint) AS ResourceKeyId,
    CAST('Ed-Fi:School' AS nvarchar(256)) AS Discriminator
FROM edfi.School s
UNION ALL
SELECT
    lea.DocumentId,
    lea.LocalEducationAgencyId AS EducationOrganizationId,
    CAST(<LocalEducationAgencyResourceKeyId> AS smallint) AS ResourceKeyId,
    CAST('Ed-Fi:LocalEducationAgency' AS nvarchar(256)) AS Discriminator
FROM edfi.LocalEducationAgency lea
UNION ALL
SELECT
    sea.DocumentId,
    sea.StateEducationAgencyId AS EducationOrganizationId,
    CAST(<StateEducationAgencyResourceKeyId> AS smallint) AS ResourceKeyId,
    CAST('Ed-Fi:StateEducationAgency' AS nvarchar(256)) AS Discriminator
FROM edfi.StateEducationAgency sea;
```

Operational note:

- Adding a new concrete subtype requires updating the view definition in the database (startup validation can fail fast if it does not match the effective schema).
- If view performance ever becomes a bottleneck, consider materialization (PostgreSQL materialized view; SQL Server indexed view) as a later, measured optimization.

#### PostgreSQL examples (Student, School, StudentSchoolAssociation)

```sql
CREATE SCHEMA IF NOT EXISTS edfi;

CREATE TABLE IF NOT EXISTS edfi.Student (
    DocumentId       bigint PRIMARY KEY
                     REFERENCES dms.Document(DocumentId) ON DELETE RESTRICT, -- NO ACTION on SQL Server

    StudentUniqueId  varchar(32)  NOT NULL,
    FirstName        varchar(75)  NOT NULL,
    LastSurname      varchar(75)  NOT NULL,
    BirthDate        date         NULL,

    CONSTRAINT UX_Student_NK UNIQUE (StudentUniqueId),
    CONSTRAINT UX_Student_RefKey UNIQUE (StudentUniqueId, DocumentId)
);

-- Descriptor references are stored as FKs directly to dms.Descriptor.
-- The expected descriptor type is validated via dms.Descriptor.ResourceKeyId
-- using the compile-time resource key (application-level, or triggers if desired).

CREATE TABLE IF NOT EXISTS edfi.School (
    DocumentId             bigint PRIMARY KEY
                           REFERENCES dms.Document(DocumentId) ON DELETE RESTRICT,

    SchoolId               int          NOT NULL,
    NameOfInstitution      varchar(255) NOT NULL,
    ShortNameOfInstitution varchar(75)  NULL,
    SchoolTypeDescriptor_DescriptorId int NULL
                           REFERENCES dms.Descriptor(DescriptorId),

    CONSTRAINT UX_School_NK UNIQUE (SchoolId),
    CONSTRAINT UX_School_RefKey UNIQUE (SchoolId, DocumentId)
);

-- Example collection table: School has a collection of GradeLevelDescriptor values
-- (e.g., 1st, 2nd, 3rd, ...) stored as rows. Ordinal preserves client order.
CREATE TABLE IF NOT EXISTS edfi.SchoolGradeLevel (
    CollectionItemId bigint PRIMARY KEY DEFAULT nextval('dms.CollectionItemIdSequence'),

    School_DocumentId bigint NOT NULL
                      REFERENCES edfi.School(DocumentId) ON DELETE CASCADE,

    Ordinal int NOT NULL,

    GradeLevelDescriptor_DescriptorId int NOT NULL
                      REFERENCES dms.Descriptor(DescriptorId),

    CONSTRAINT UX_SchoolGradeLevel_Ordinal UNIQUE (School_DocumentId, Ordinal),
    CONSTRAINT UX_SchoolGradeLevel UNIQUE (School_DocumentId, GradeLevelDescriptor_DescriptorId)
);

-- Example nested collection with stable internal child-row identities:
-- School -> addresses[*] -> periods[*]
CREATE TABLE IF NOT EXISTS edfi.SchoolAddress (
    CollectionItemId bigint PRIMARY KEY DEFAULT nextval('dms.CollectionItemIdSequence'),

    School_DocumentId bigint NOT NULL
                      REFERENCES edfi.School(DocumentId) ON DELETE CASCADE,

    Ordinal int NOT NULL,

    AddressTypeDescriptor_DescriptorId int NOT NULL
                      REFERENCES dms.Descriptor(DescriptorId),

    StreetNumberName varchar(150) NULL,
    City varchar(30) NULL,

    CONSTRAINT UX_SchoolAddress_Ordinal UNIQUE (School_DocumentId, Ordinal),
    CONSTRAINT UX_SchoolAddress_CollectionItemRoot UNIQUE (CollectionItemId, School_DocumentId),
    CONSTRAINT UX_SchoolAddress UNIQUE (School_DocumentId, AddressTypeDescriptor_DescriptorId)
);

CREATE TABLE IF NOT EXISTS edfi.SchoolAddressPeriod (
    CollectionItemId bigint PRIMARY KEY DEFAULT nextval('dms.CollectionItemIdSequence'),

    School_DocumentId bigint NOT NULL,
    ParentCollectionItemId bigint NOT NULL,
    Ordinal int NOT NULL,

    BeginDate date NOT NULL,
    EndDate date NULL,

    CONSTRAINT FK_SchoolAddressPeriod_SchoolAddress FOREIGN KEY (ParentCollectionItemId, School_DocumentId)
        REFERENCES edfi.SchoolAddress (CollectionItemId, School_DocumentId) ON DELETE CASCADE,
    CONSTRAINT UX_SchoolAddressPeriod_Ordinal UNIQUE (ParentCollectionItemId, Ordinal),
    CONSTRAINT UX_SchoolAddressPeriod UNIQUE (ParentCollectionItemId, BeginDate)
);

-- Support index for the nested FK (ParentCollectionItemId, School_DocumentId). It leads with the root locator
-- (School_DocumentId) so single-document hydration, which filters by the root alone, can seek it; the FK
-- constraint above keeps its own column order. Leading with the root locator enables one direct lookup
-- without repeated searches across parent keys (such as a PostgreSQL 18 skip scan).
CREATE INDEX IF NOT EXISTS IX_SchoolAddressPeriod_School_DocumentId_ParentCollectionItemId
    ON edfi.SchoolAddressPeriod (School_DocumentId, ParentCollectionItemId);

CREATE TABLE IF NOT EXISTS edfi.StudentSchoolAssociation (
    DocumentId         bigint PRIMARY KEY
                       REFERENCES dms.Document(DocumentId) ON DELETE RESTRICT,

    Student_DocumentId bigint NOT NULL,
    Student_StudentUniqueId varchar(32) NOT NULL,

    School_DocumentId  bigint NOT NULL,
    School_SchoolId int NOT NULL,

    EntryDate          date   NOT NULL,
    ExitWithdrawDate   date   NULL,

    CONSTRAINT FK_StudentSchoolAssociation_Student_RefKey FOREIGN KEY (Student_StudentUniqueId, Student_DocumentId)
        REFERENCES edfi.Student (StudentUniqueId, DocumentId),
    CONSTRAINT FK_StudentSchoolAssociation_School_RefKey FOREIGN KEY (School_SchoolId, School_DocumentId)
        REFERENCES edfi.School (SchoolId, DocumentId),
    CONSTRAINT UX_StudentSchoolAssociation_NK UNIQUE (Student_DocumentId, School_DocumentId, EntryDate),
    CONSTRAINT UX_StudentSchoolAssociation_RefKey UNIQUE (Student_StudentUniqueId, School_SchoolId, EntryDate, DocumentId)
);

CREATE INDEX IF NOT EXISTS IX_SSA_StudentDocumentId ON edfi.StudentSchoolAssociation(Student_DocumentId);
CREATE INDEX IF NOT EXISTS IX_SSA_SchoolDocumentId  ON edfi.StudentSchoolAssociation(School_DocumentId);
```

### Extensions

Extension projects and resource extensions should follow a consistent “separate schema, separate table hierarchy” pattern without merging extension columns into the core resource table:

- Extension tables live in the **extension project schema** (derived from `ProjectEndpointName`, e.g., `sample`, `tpdm`), not in the core project schema.
- Table-name patterns follow the old flattening design:
  - extension root table: `{ResourceName}Extension` (e.g., `sample.ContactExtension`)
  - extension collection tables: `{ResourceName}Extension{CollectionSuffix}` (e.g., `sample.ContactExtensionAddress`)
- For `isResourceExtension: true` resources (and other `_ext` sites), store extension fields in:
  - a 1:1 extension root row keyed by `DocumentId` (FK to the base resource root table), and
  - extension scope/collection tables keyed to the stable identity of the base scope they extend (`DocumentId` for root scope, `CollectionItemId` for collection/common-type scopes) so extension rows attach deterministically and cascade deletes cleanly.

See [extensions.md](extensions.md) for the normative mapping rules for `_ext` (resource + common-type extensions, nested collections, and multiple extension projects).

## Naming Rules (Deterministic, Cross-DB Safe)

To keep schema management tractable and avoid rename cascades, physical names must be deterministic:

- **PascalCase everywhere**: table/column/view/constraint/index names are PascalCase (with `_` separators where required by suffix conventions) across both PostgreSQL and SQL Server. Table names are **not pluralized**.

### 1) Schema names

- Fixed schemas:
  - `dms` (core tables)
  - `auth` (authorization companion objects; see [auth.md](auth.md))
- Project schemas (core + extensions): derived from `projectSchema.projectEndpointName`:
  - `lowercase`
  - remove all non-alphanumerics
  - if the result does not start with a letter, prefix with `p`
  - example: `ed-fi` → `edfi`
- Validation:
  - schema names must be unique after normalization; fail fast if two projects collapse to the same schema name

### 2) Identifier quoting (required for PostgreSQL PascalCase)

- PostgreSQL: always emit quoted identifiers (double quotes) so names are stored exactly as generated:
  - `"edfi"."School"`, `"StudentUniqueId"`, `"IX_SSA_StudentDocumentId"`
- SQL Server: always emit bracketed identifiers:
  - `[edfi].[School]`, `[StudentUniqueId]`, `[IX_SSA_StudentDocumentId]`

Always-quote is the simplest cross-engine rule:

- preserves PascalCase in PostgreSQL
- avoids reserved-word edge cases without maintaining a reserved-word list

Note: SQL examples in this directory may omit quoting for readability. The DDL generator and compiled SQL plans must follow the quoting rules above.

### 3) Table names (no pluralization)

- Root table:
  - base name: `resourceSchema.relational.rootTableNameOverride` when present, otherwise MetaEd `resourceName` (PascalCase)
  - physical: `{ProjectSchema}.{BaseName}`
- Child collection tables:
  - base name: `{RootBaseName}{CollectionSuffix}`
  - suffix derives from the array property path in JSON order (root to leaf), with one segment per collection:
    - default segment base name: PascalCase of the array property name after deterministic singularization:
      - if ends with `ies`, replace with `y` (`categories` → `category`)
      - else if ends with `ches`/`shes`/`xes`/`zes`/`ses`, remove the trailing `es` (`statuses` → `status`)
      - else if ends with `s` (but not `ss`), remove the trailing `s` (`addresses` → `address`)
      - else leave unchanged
      - irregular/ambiguous cases must use `nameOverrides` (below)
    - override: `resourceSchema.relational.nameOverrides["$.path.to.array[*]"]`
  - example: `School` + `addresses[*]` + `periods[*]` → `SchoolAddressPeriod`
- Extensions:
  - tables live in the **extension project schema** derived from that `_ext` key’s resolved `ProjectEndpointName`
  - naming follows `extensions.md`:
    - extension root table: `{ResourceBaseName}Extension`
    - extension collection tables: `{ResourceBaseName}Extension{CollectionSuffix}`
- Abstract identity artifacts:
  - `{ProjectSchema}.{AbstractResource}Identity` (tables; FK targets for polymorphic references)
  - `{ProjectSchema}.{AbstractResource}_View` (optional union views for diagnostics/ad-hoc querying)

### 4) Column names (PascalCase + stable suffixes)

**Primary keys**

- Root tables: `DocumentId` (PK + FK → `dms.Document(DocumentId)`)
- Collection tables: `CollectionItemId`
- Root-scope extension tables: `DocumentId`
- Collection/common-type extension scope tables: the owning base row’s collection item id (e.g., `BaseCollectionItemId`)

**Parent / scope locator columns**

- Root document scope on collection tables: `{RootBaseName}_DocumentId` (e.g., `School_DocumentId`); required on every collection table, including nested and extension child tables
- Nested collection parent scope: `ParentCollectionItemId`
- Collection/common-type extension scope parent: `BaseCollectionItemId`
- `Ordinal` remains the standard sibling-order column name on collection tables

**Reference and descriptor FK columns**

- Resource references: `{ReferenceBaseName}_DocumentId`
  - `ReferenceBaseName` comes from the reference-object JSON path (e.g., `$.studentReference` → `Student`)
  - override: `resourceSchema.relational.nameOverrides["$.studentReference"]`
- Reference identity-part binding columns (identity fields inside the reference object):
  - `{ReferenceBaseName}_{IdentityFieldBaseName}` (e.g., `Student_StudentUniqueId`, `School_SchoolId`)
  - Under key unification, these per-site binding columns may be generated/persisted aliases of canonical storage columns; see `key-unification.md` for normative binding-vs-storage behavior.
- Descriptor references: `{DescriptorBaseName}_DescriptorId`
  - `DescriptorBaseName` comes from the descriptor value JSON path (e.g., `$.schoolTypeDescriptor` → `SchoolTypeDescriptor`)
  - override: `resourceSchema.relational.nameOverrides["$.schoolTypeDescriptor"]`

**Key-unification storage columns (canonical + synthetic presence flags)**

Key unification introduces additional storage-only columns in a table scope:

- Canonical storage columns for unification classes:
  - scalar: `{Base}{Disambiguator}_Unified`
  - descriptor FK: `{Base}{Disambiguator}_Unified_DescriptorId`
- Synthetic presence-flag columns for optional non-reference unified endpoints:
  - `{PathColumnName}{Disambiguator}_Present`

See `key-unification.md` for the normative deterministic naming rules (including how `{Base}` is derived from
`SourceJsonPath` semantics, why canonical naming MUST NOT consult `nameOverrides`, and the `{Disambiguator}` hashing
rules).

**Scalar columns**

- Scalars are derived from JSON property names under the table’s JSON scope (PascalCase).
- Inlined objects contribute a stable prefix based on the object property path within the scope (PascalCase concatenation).
- `resourceSchema.relational.nameOverrides["$.path.to.property"]` can override the **base name** for a scalar column at that JSON path.

### 5) Constraint, index, and trigger names (stable)

Object names are deterministic and derived from the owning table plus purpose tokens:

- Primary key constraints: `PK_{TableName}`
- Unique constraints:
  - Natural key (API semantics; binding/path columns from `identityJsonPaths`): `UX_{TableName}_NK`
  - Reference key (FK/probe target; storage identity columns + `DocumentId`, using canonical columns under key unification): `UX_{TableName}_RefKey`
  - Array uniqueness: `UX_{TableName}_{Tokens}` where tokens are the constrained column names with shared
    prefixes collapsed (e.g., `Assessment_DocumentId_AssessmentIdentifier_Namespace`)
- Foreign keys: `FK_{TableName}_{Token}`, where `Token` is:
  - `Document` for single-column `(DocumentId)` FKs to `dms.Document`
  - `DocumentResourceKey` for composite `(DocumentId, ResourceKeyId)` FKs to
    `dms.Document(DocumentId, ResourceKeyId)` (current descriptors use separate document/catalog FKs and trigger validation)
  - `{DescriptorBaseName}` for descriptor FKs (no `_DescriptorId` suffix)
  - `{ReferenceBaseName}` for single-column reference FKs
  - `{ReferenceBaseName}_RefKey` for composite reference FKs (storage identity columns + document id; canonicalized under key unification)
  - `{ParentTableName}` for parent/extension table links
- All-or-none checks: `CK_{TableName}_{ReferenceBaseName}_AllNone`
- Indexes: `IX_{TableName}_{Column1}_{Column2}_...` (columns in index key order)
- Triggers: `TR_{TableName}_{Purpose}`
  - `Purpose` is a small stable token such as `Stamp`, `Journal`, `AbstractIdentity`
  - PostgreSQL trigger functions (when used): `TF_{TableName}_{Purpose}`

Uniqueness scope (dialect-specific):

- PostgreSQL: index names are schema-scoped; trigger names are table-scoped.
- SQL Server: index names are scoped to the owning table/view; DML trigger names are schema-scoped.

If a name exceeds the dialect identifier limit, apply truncation + hash as below.

### 6) Max identifier length handling (truncation + hash)

When an identifier exceeds the maximum for the target dialect:

- PostgreSQL: 63 **bytes** (UTF-8)
- SQL Server: 128 **characters**

Apply deterministic shortening:

1. Compute `hash = sha256hex(utf8(fullIdentifier))` (lowercase hex).
2. Replace the identifier with: `prefix + "_" + hash[0..10]`
   - `prefix` is the longest leading portion that allows the final name to fit within the dialect limit.
3. Validate uniqueness after shortening; if a collision still occurs, fail fast and require a `nameOverrides` fix.

For **constraint names**, the hash is computed from a canonical constraint signature
(kind + table + ordered local columns + target table/columns + referential actions) rather than the raw
identifier to keep shortening deterministic across renamed identifiers.

## Type Mapping Defaults (Deterministic, Cross-DB Safe)

The DDL generator derives physical scalar column types deterministically from:

- `resourceSchema.jsonSchemaForInsert` (types + formats + `maxLength`), and
- `resourceSchema.decimalPropertyValidationInfos` (precision/scale for `type: "number"`).

Alignment note:

- SQL Server scalar types intentionally match Ed-Fi ODS SQL Server conventions (authoritative DDL uses `NVARCHAR`, `DATETIME2(7)`, `TIME(7)`, and `DATE`).

Rules:

- Scalar strings should have `maxLength`. When `maxLength` is omitted, PostgreSQL emits `varchar` (unbounded) and SQL Server emits `nvarchar(max)`.
- SQL Server `nvarchar(n)` / `nvarchar(max)` are base storage types. Generated string identity
  columns add an identity-column overlay: `COLLATE SQL_Latin1_General_CP1_CI_AS`. This column-role overlay applies to canonical natural-key
  string columns on resource roots, flattened `RefKey` string copies, abstract-identity string columns,
  descriptor identity source/copy columns, tracked-change old/new string copies whose origin includes
  identity, and local string identity members used by child or extension collection uniqueness. Ordinary
  non-identity scalar payload strings continue to inherit the database default unless another explicit
  contract applies. The SQL Server computed descriptor `Uri`, and therefore its uniqueness index,
  inherits the overlay from its `Namespace` and `CodeValue` components.
- Decimals must have `(totalDigits, decimalPlaces)` from `decimalPropertyValidationInfos`; missing info is an error.
- `date-time` values are treated as UTC instants at the application boundary. SQL Server storage uses `datetime2(7)` (no offset), so any incoming offset is normalized to UTC at write time.

| ApiSchema JSON schema | PostgreSQL type | SQL Server base type |
| --- | --- | --- |
| `type: "string"` (no `format`, with `maxLength`) | `varchar(n)` | `nvarchar(n)` |
| `type: "string"` (no `format`, no `maxLength`) | `varchar` | `nvarchar(max)` |
| `type: "string", format: "date"` | `date` | `date` |
| `type: "string", format: "time"` | `time` | `time(7)` |
| `type: "string", format: "date-time"` | `timestamp with time zone` | `datetime2(7)` |
| `type: "integer"` | `integer` | `int` |
| `type: "number"` + `decimalPropertyValidationInfos` | `numeric(p,s)` | `decimal(p,s)` |
| `type: "boolean"` | `boolean` | `bit` |

## Other Notes (Design Guardrails)

- **MetaEd validation**: add a rule that caps the number of fields in any Domain Entity/Association (e.g., ~50) so relational root tables do not become unmanageably wide.
