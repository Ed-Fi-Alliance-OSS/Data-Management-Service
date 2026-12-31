# Backend Redesign: Flattening & Reconstitution (Metadata-Driven Relational Mapping)

## Status

Draft.

This document is the flattening/reconstitution deep dive for `overview.md`.

- Overview: [overview.md](overview.md)
- Data model: [data-model.md](data-model.md)
- Authentication & authorization: [auth.md](auth.md)
- Extensions: [extensions.md](extensions.md)
- Transactions, concurrency, and cascades: [transactions-and-concurrency.md](transactions-and-concurrency.md)
- DDL Generation: [ddl-generation.md](ddl-generation.md)
- AOT compilation (optional mapping pack distribution): [aot-compilation.md](aot-compilation.md)
- Strengths and risks: [strengths-risks.md](strengths-risks.md)

This section describes how DMS flattens JSON documents into relational tables on POST/PUT, and how it reconstitutes JSON from those tables on GET/query without code-generating per-resource code.

It also defines the minimal `ApiSchema.json` metadata needed (beyond what already exists) and proposes concrete C# shapes for implementing a high-performance, schema-driven flattener/reconstituter with good batching characteristics (no N+1 insert/query patterns).

References resolve through the natural-key resolver in
[natural-key-resolution.md](natural-key-resolution.md), and resource POST upsert detection uses the
compiled own-natural-key capture. On SQL Server, identity values equal under the identity comparer
(`OrdinalIgnoreCase`) match and keep their stored casing. Descriptor writes detect their target
through the lowered-URI descriptor probe and keep the stored descriptor identity on both engines.
The illustrative C# shapes below describe plan roles rather than replacing the production contracts.

## Table of Contents

- [1. Requirements & Constraints](#1-requirements--constraints)
- [2. Why “Derived Mapping” Can Be Enough (vs Full Flattening Metadata)](#2-why-derived-mapping-can-be-enough-vs-full-flattening-metadata)
- [3. Minimal `ApiSchema.json` Additions (Relational Block)](#3-minimal-apischemajson-additions-relational-block)
- [4. Derived Relational Resource Model (Runtime Compilation or AOT Pack)](#4-derived-relational-resource-model-runtime-compilation-or-aot-pack)
- [5. Flattening (POST/PUT) Design](#5-flattening-postput-design)
- [6. Reconstitution (GET by id / GET by query) Design](#6-reconstitution-get-by-id--get-by-query-design)
- [7. Concrete C# Shapes (No Per-Resource Codegen)](#7-concrete-c-shapes-no-per-resource-codegen)

---

## 1. Requirements & Constraints

- No code generation of per-resource classes or per-resource SQL artifacts checked into source.
- Must be driven by `ApiSchema.json` metadata; avoid hard-coding resource shapes in C#.
- Must support nested collections and preserve array ordering.
- Must avoid N+1 inserts/queries and minimize DB round-trips/network traffic.
- Must remain implementable for both PostgreSQL and SQL Server (dialect differences isolated).

---

## 2. Why “Derived Mapping” Can Be Enough (vs Full Flattening Metadata)

The “full flattening metadata” design (see `reference/design/flattening-metadata-design.md`) explicitly enumerates every table and column. That is maximally explicit, but it has costs:

- It’s large and duplicative of information already present in `jsonSchemaForInsert` and `documentPathsMapping`.
- It couples DMS behavior to a concrete pre-flattening that is harder to evolve without regenerating metadata.

For Ed-Fi resource documents, DMS can derive a complete relational mapping *deterministically* because:

1. **Shape and types** are in `jsonSchemaForInsert` (properties, arrays, item schemas, required-ness, string lengths,
   formats, numeric precision rules). `jsonSchemaForInsert` is fully dereferenced/expanded (no `$ref`,
   `oneOf`/`anyOf`/`allOf`, or `enum`).
2. **References vs scalars** are in `documentPathsMapping`:
   - document reference identities and their JSON paths (`referenceJsonPaths`)
   - descriptor paths (`path`)
3. **Identity + uniqueness** is in `identityJsonPaths`, `arrayUniquenessConstraints`, and
   `documentPathsMapping.referenceJsonPaths` for the reference-backed persisted collection scopes that use the
   reference-derived semantic-identity rule.

So the only metadata that truly must be added is:
- deterministic naming overrides (collisions/length/reserved words)
- optional naming tweaks for deeply nested collections/objects

Everything else can be derived and compiled once per schema version into a resource-specific plan (either at runtime with caching, or ahead-of-time into a mapping pack; see [aot-compilation.md](aot-compilation.md)).

---

## 3. Minimal `ApiSchema.json` Additions (Relational Block)

### 3.1 Goals of the block

- Keep `ApiSchema.json` authoritative but not bloated.
- Provide stable physical naming and a small escape hatch for “bad cases”.
- Avoid enumerating tables/columns explicitly.

Normative physical identifier rules (schema/table/column naming, quoting, truncation, and constraint/index naming) are defined in:
- `reference/design/backend-redesign/design-docs/data-model.md` (`Naming Rules (Deterministic, Cross-DB Safe)`)

### 3.2 Proposed shape

Add an optional `relational` section to each `resourceSchema`:

```json
{
  "relational": {
    "rootTableNameOverride": "Student",

    "nameOverrides": {
      "$.someVeryLongPropertyName...": "ShortColumnName",
      "$.schoolReference": "School",
      "$.schoolReference.schoolId": "CampusId",
      "$.indicators[*]": "Indicator",
      "$.addresses[*].periods[*]": "AddressPeriod"
    }
  }
}
```

Semantics:
- `rootTableNameOverride`: optional physical root table name override.
- `nameOverrides`: maps a **JSONPath** (property/array path) to a stable physical base name (column or table suffix).
  - `$.x.y` targets a column base name (before suffixes like `_DocumentId`/`_DescriptorId`).
  - `$.arr[*]` targets a child-table base name.
  - Reference paths support two forms:
    - reference object path (e.g., `$.schoolReference`) renames the reference bundle base name
    - reference identity path inside the reference object (e.g., `$.schoolReference.schoolId`) renames that reference-identity binding column base name

### 3.3 Strict rules for `nameOverrides`

To keep the mapping deterministic, portable, and validatable, `nameOverrides` must follow these rules:

1. **JSONPath grammar is restricted**:
   - Must start at `$`
   - Only property segments (`.propertyName`) and array wildcards (`[*]`) are allowed
   - No numeric indexes (`[0]`), no filters (`[?()]`), no recursive descent (`..`), and no bracket property quoting

2. **Keys must match a derived mapping element**:
   - The key must match a derived column path or collection path for the resource.
   - Unknown keys are an error (startup schema validation fails fast) to prevent “silent typos”.

3. **Meaning depends on whether the key ends with `[*]`**:
   - If the key **ends with `[*]`**, it overrides the **collection table base name** for that array path (e.g., `$.addresses[*].periods[*]` → `SchoolAddressPeriod`).
     - The override value is interpreted as the collection segment/base name.
     - Nested collection overrides do **not** need to start with the parent suffix, and ancestor overrides do **not** require descendant overrides.
     - For compatibility, override values may be segment-only (`AddressPeriod`) or fully-qualified (`StudentAddressAddressPeriod`); if fully-qualified, deterministically strip already-implied root/ancestor prefixes to derive the effective segment/base name.
   - Otherwise, it overrides the **column base name** at that JSONPath (before suffixes like `_DocumentId` / `_DescriptorId`).
     - For **document references**, two forms are supported:
       - reference object path (e.g., `$.schoolReference`) renames the reference bundle (FK `..._DocumentId`, reference-identity binding columns, and any naming tokens derived from that base name)
       - reference identity path (e.g., `$.schoolReference.schoolId`) renames the reference-identity binding column base name for that identity component
     - Any other key inside a reference object (e.g., `$.schoolReference.link`) is invalid.

4. **Overrides cannot create collisions**:
   - After applying overrides and the standard identifier normalization/truncation rules, table/column names must still be unique.
   - Collisions are a compile-time error (startup schema validation fails) and must be resolved by adjusting overrides.

---

## 4. Derived Relational Resource Model (Runtime Compilation or AOT Pack)

For a given `EffectiveSchemaHash` that DMS serves, DMS builds (or loads from an AOT mapping pack) a fully explicit internal model:

- Root table name + full column list (scalars + FK columns)
- Child tables for each array path (and nested arrays)
- Column types/nullability/constraints
- Document-reference binding plan: JSON reference paths → FK columns + reference-identity binding columns → referenced resource
- Descriptor edge source plan: descriptor JSON paths → `int DescriptorId` FK columns,
  resolved by the batched natural-key resolver with the owning `bigint DocumentId`, and expected qualified descriptor type
- JSON reconstitution plan: table+column → JSON property path writer instructions
- Reference reconstitution plan (local columns): reference-object writers populated from reference-identity binding columns (per `DocumentReferenceBinding`)
- Abstract identity tables for polymorphic reference targets (from `abstractResources`)
- Key unification metadata: per-column `DbColumnModel.Storage` and per-table `DbTableModel.KeyUnificationClasses` (see `key-unification.md`)

This is not code generation; it is compiled (or deserialized) metadata cached by `(DataStoreId, EffectiveSchemaHash, ProjectName, ResourceName)`.

The same derived model is also built by the DDL generation utility to generate dialect-specific DDL and provision database schemas (see [ddl-generation.md](ddl-generation.md)).

Determinism requirement:
- The derived model and compiled plans must be reproducible for a given effective schema and mapping version.
- Do not depend on JSON file order, JSON property order, or dictionary iteration order when building `RelationalResourceModel` or compiling SQL/plans.
- Use the deterministic ordering rules defined in [ddl-generation.md](ddl-generation.md) (“Deterministic output ordering (DDL + packs)”) for tables, columns, constraints, indexes, and views.

### 4.0 `dms.ResourceKey` validation and `ResourceKeyId` mapping (AOT pack)

Core tables store resource type as `ResourceKeyId` (see `dms.ResourceKey` in [data-model.md](data-model.md)), while compiled plans are keyed by `QualifiedResourceName(ProjectName, ResourceName)`.

In AOT mode, the mapping pack **embeds** the deterministic `dms.ResourceKey` seed list for that `EffectiveSchemaHash` (ordered `(ResourceKeyId, ProjectName, ResourceName, ResourceVersion)`), and DDL provisioning records a matching `ResourceKeySeedHash` in `dms.EffectiveSchema` for fast runtime validation (`ResourceKeySeedHash` is raw SHA-256 bytes, 32 bytes).

On first use of a database (after reading its recorded `EffectiveSchemaHash` and selecting/loading the mapping pack), DMS must:
1. Read `ResourceKeyCount` and `ResourceKeySeedHash` from the singleton `dms.EffectiveSchema` row.
2. Compare to the expected fingerprint from the mapping set (derived from the embedded seed list), byte-for-byte.
3. If the fingerprint matches, accept without reading `dms.ResourceKey` (fast path).
4. If the fingerprint mismatches (or the columns are missing), fall back to reading `dms.ResourceKey` ordered by `ResourceKeyId` and diffing against the embedded list for diagnostics, then fail fast.
5. Cache bidirectional maps for the lifetime of the mapping set:
   - `QualifiedResourceName -> ResourceKeyId` (writes, change-query parameters)
   - `ResourceKeyId -> (QualifiedResourceName, ResourceVersion)` (background tasks, diagnostics, denormalized metadata materialization)

Fail fast if the table does not match the pack (schema mismatch / mis-provisioned database).

Operational mitigation (recommended):
- Treat `dms.ResourceKey` and the singleton `dms.EffectiveSchema` row as immutable seed artifacts.
- Provision with a privileged role, and run DMS with a runtime database principal that has read-only access to these tables. This prevents post-provisioning drift that the `ResourceKeySeedHash` fast-path check cannot detect without a full `dms.ResourceKey` diff.

### 4.1 Derivation algorithm (high-level)

Inputs:
- `resourceSchema.jsonSchemaForInsert` (and update variant if needed)
- `resourceSchema.documentPathsMapping` (references/descriptors)
- `resourceSchema.identityJsonPaths`
- `resourceSchema.decimalPropertyValidationInfos`
- `resourceSchema.arrayUniquenessConstraints`
- `projectSchema.abstractResources` (abstract identity fields for polymorphic targets)
- extension shape under `_ext` in the effective JSON schema (see [extensions.md](extensions.md))
- optional `resourceSchema.relational` overrides

Important note on `additionalProperties`:
- DMS Core prunes overposted data during request validation (properties reported under JSON Schema `additionalProperties`), then re-validates the pruned body.
- As a result, `jsonSchemaForInsert.additionalProperties=true` is treated as “allow overposting, then ignore it” rather than “persist arbitrary dynamic properties”.
- In relational mode, the derived mapping therefore treats schemas as effectively **closed-world** (persist only known properties); dictionary/map semantics via `additionalProperties` are not supported.

#### Algorithm sketch

Note: C# types referenced below are defined in [7.3 Relational resource model](#73-relational-resource-model)

1. Validate `jsonSchemaForInsert` is fully dereferenced and expanded (no `$ref`, `oneOf`/`anyOf`/`allOf`, or `enum`).
   If any appear, treat them as invalid schema input.
2. Walk the schema tree starting at `$`:
   - Each **array** node creates a **child table** with:
     - parent key columns
     - `Ordinal` (order preservation)
     - derived element columns
   - Each **object** node is **inlined** (except `_ext`): its scalar descendant properties become columns on the current table (with a deterministic prefix).
     - `_ext` handling: treat each `_ext.{project}` subtree as belonging to that extension project’s schema and derive extension tables using the extension naming patterns (e.g., `{Resource}Extension`, `{Resource}Extension{Suffix}`) aligned to the owning scope’s stable identity (`DocumentId` for root scope, `CollectionItemId` for collection/common-type scopes; see [extensions.md](extensions.md)).
   - Each **scalar** node becomes a typed column on the current table.

3. Apply `documentPathsMapping`:
   - For each reference object path (`referenceJsonPaths`):
     - create a `..._DocumentId` FK column at the table scope that owns that path and will represent the entire reference object as a single `..._DocumentId` foreign key
     - derive scalar columns for the reference object’s **identity fields** (one per referenced identity component) using the `{ReferenceBaseName}_{IdentityFieldBaseName}` naming rule
     - suppress scalar-column derivation for the reference object’s `link` internals (if present); link values are not persisted
     - record a `DocumentReferenceBinding` (used for write-time FK population and for query compilation/reconstitution of reference-identity fields; identity-part binding columns may be `UnifiedAlias`)
       - compute and persist `DocumentReferenceBinding.IsIdentityComponent` as `true` when any `identityJsonPaths` element is sourced from this reference object (i.e., when any `referenceJsonPaths[*].referenceJsonPath` is present in `identityJsonPaths`)
   - For each descriptor path:
     - create an `Int32 ..._DescriptorId` FK column targeting `dms.Descriptor(DescriptorId)` at the table scope that owns that path
     - suppress the raw descriptor string scalar column at that JSON path; reconstitute the string from `dms.Descriptor` during reads.
     - record a `DescriptorEdgeSource` (expected descriptor resource type, used for resolution/validation and read-time descriptor reconstitution)
       - compute and persist `DescriptorEdgeSource.IsIdentityComponent` as `true` when the descriptor value path is present in `identityJsonPaths`

4. Apply `identityJsonPaths`:
   - derive a deterministic natural-key UNIQUE constraint on the root table:
     - scalar identity elements map to scalar columns
     - identity elements that come from document references map to the corresponding `..._DocumentId` FK columns
   - POST upsert detection finds the existing `DocumentId` with the own-natural-key capture predicate
     over the root natural-key columns (served by `UX_<R>_NK`), described in
     [natural-key-resolution.md](natural-key-resolution.md#post-upsert-detection), not through RI.

5. Apply collection semantic-identity inputs:
   - resolve `arrayUniquenessConstraints` into scope-relative bindings for persisted multi-item collection scopes
   - if a persisted multi-item collection/common-type/extension-collection scope is still empty after that step and is
     reference-backed, compile semantic identity from exactly one qualifying scope-local `DocumentReferenceBinding`
     using `documentPathsMapping.referenceJsonPaths` order and bind every emitted member to the reference
     `..._DocumentId` FK column rather than to propagated identity columns
   - derive child-table API-semantic UNIQUE constraints from the compiled semantic identity rather than from raw
     `arrayUniquenessConstraints` entries alone
   - DMS does not synthesize collection identity from `Ordinal`, `CollectionItemId`, or a parent-only locator when
     neither schema source yields a non-empty compiled identity
   - raw `arrayUniquenessConstraints` metadata may be empty only when no non-reference persisted multi-item collection
     scope in the effective schema requires semantic matching
   - the supported DMS boundary is valid MetaEd-generated models with the relevant validator set applied; for example,
     common-backed collections rely on validators such as `CommonPropertyCollectionTargetMustContainIdentity` to
     ensure the target common exposes identity members
   - if any persisted multi-item collection scope still cannot produce a non-empty semantic identity after both schema
     sources are considered, validation/compilation MUST fail before runtime merge execution

6. Apply naming rules + `nameOverrides`:
   - resolve all table and column names deterministically
   - validate no collisions and fail fast if any occur

7. Apply `abstractResources` (polymorphic identity tables; optional views):
   - For each abstract resource `A`, create a physical identity table `{schema}.{A}Identity` with:
     - `DocumentId` (PK; paired with `ResourceKeyId` in the composite FK to `dms.Document(DocumentId, ResourceKeyId)` ON DELETE CASCADE),
     - abstract identity fields (from `abstractResources[A].identityJsonPaths` order),
     - `ResourceKeyId` (NOT NULL; paired with `DocumentId` in the composite FK to `dms.Document(DocumentId, ResourceKeyId)`; concrete member resource key projected for abstract reference compatibility checks),
     - `Discriminator` (NOT NULL; concrete member discriminator literal; last).
   - Maintain `{schema}.{A}Identity` via triggers on each participating concrete root table (upsert
     on insert/update of identity columns), populating `ResourceKeyId` from the trigger's typed
     compile-time concrete-member key literal and `Discriminator` from its diagnostic literal.
     Root DELETE does not get a separate abstract-identity trigger; delete parity is delegated to
     `FK_<AbstractResource>Identity_DocumentResourceKey ... ON DELETE CASCADE` when the write path
     deletes the owning `dms.Document` row in the same transaction after the concrete root row.
   - Use `{schema}.{A}Identity` as the composite-FK target for abstract reference sites; FKs use `ON UPDATE CASCADE` (identity tables are trigger-maintained) to propagate identity changes and enforce membership/type at the DB level.
   - (Optional) also emit `{schema}.{A}_View` as a narrow `UNION ALL` projection for diagnostics/ad-hoc querying.

8. Derive SQL Server identity-collation metadata:
   - For each `DbColumnModel` whose `ScalarType.Kind` is `String`, set
     `UsesSqlServerIdentityCollation = true` when the column stores or copies an identity value:
     canonical root natural-key strings, flattened `RefKey` string copies, abstract-identity string
     columns, and local string identity members used by child/common/extension collection uniqueness.
   - Under key unification, this flag follows storage: if any identity-bearing binding aliases a
     canonical string storage column, the canonical stored column must carry the flag, and any
     generated alias expression must not downgrade the resulting collation.
   - Equivalent DDL metadata is required for generated descriptor identity string columns and
     tracked-change old/new string copies whose origin includes identity, even when those columns are
     produced outside the per-resource `DbColumnModel` inventory.
   - Leave ordinary non-identity scalar payload strings false so they inherit the database default
     unless another explicit contract applies.

### 4.2 Recommended child-table keys (stable internal collection identity)

To preserve stable row identity across profile-scoped merges, nested descendants, and extension scopes, use:

- Root table PK: `(DocumentId)`
- Collection table PK: `(CollectionItemId)`
- Root document scope on every collection table: `<Root>_DocumentId`
- Nested collection parent scope: `ParentCollectionItemId`
- Nested parent/root consistency: `(ParentCollectionItemId, <Root>_DocumentId)` → parent `(CollectionItemId, <Root>_DocumentId)`
- Sibling order: unique `(ParentScope, Ordinal)`
- Semantic match identity: unique `(ParentScope, <compiled collection identity...>)`; `<compiled collection identity...>` is the non-empty ordered member set compiled from either the applicable scope-resolved `arrayUniquenessConstraints` entry or, for supported reference-backed scopes whose AUC-derived identity is empty, exactly one scope-local reference binding in `documentPathsMapping.referenceJsonPaths` order. Reference-derived members bind to the reference `..._DocumentId` FK column, and DMS does not fall back to `Ordinal`, `CollectionItemId`, or parent-only matching when neither source yields identity.

Example:

```sql
CREATE TABLE IF NOT EXISTS edfi.SchoolAddress (
    CollectionItemId bigint NOT NULL DEFAULT nextval('dms.CollectionItemIdSequence'),
    School_DocumentId bigint NOT NULL,
    Ordinal int NOT NULL,

    AddressTypeDescriptor_DescriptorId int NOT NULL
                      REFERENCES dms.Descriptor(DescriptorId),

    StreetNumberName varchar(150) NULL,

    CONSTRAINT PK_SchoolAddress PRIMARY KEY (CollectionItemId),
    CONSTRAINT UX_SchoolAddress_Ordinal UNIQUE (School_DocumentId, Ordinal),
    CONSTRAINT UX_SchoolAddress_CollectionItemRoot UNIQUE (CollectionItemId, School_DocumentId),
    CONSTRAINT UX_SchoolAddress UNIQUE (School_DocumentId, AddressTypeDescriptor_DescriptorId)
);

CREATE TABLE IF NOT EXISTS edfi.SchoolAddressPeriod (
    CollectionItemId bigint NOT NULL DEFAULT nextval('dms.CollectionItemIdSequence'),
    School_DocumentId bigint NOT NULL,
    ParentCollectionItemId bigint NOT NULL,
    Ordinal int NOT NULL,

    BeginDate date NOT NULL,
    EndDate date NULL,

    CONSTRAINT PK_SchoolAddressPeriod PRIMARY KEY (CollectionItemId),
    CONSTRAINT FK_SchoolAddressPeriod_SchoolAddress FOREIGN KEY (ParentCollectionItemId, School_DocumentId)
        REFERENCES edfi.SchoolAddress (CollectionItemId, School_DocumentId) ON DELETE CASCADE,
    CONSTRAINT UX_SchoolAddressPeriod_Ordinal UNIQUE (ParentCollectionItemId, Ordinal),
    CONSTRAINT UX_SchoolAddressPeriod UNIQUE (ParentCollectionItemId, BeginDate)
);
```

---

## 5. Flattening (POST/PUT) Design

### 5.1 Inputs

For a given request, backend already has:
- `ResourceInfo` (project/resource/version)
- validated/coerced JSON body (`JsonNode` / `JsonElement`) after Core canonicalization and writable-profile filtering when applicable:
  - overposted fields (JSON Schema `additionalProperties`) removed
  - null-valued properties removed
  - empty arrays (and arrays of empty objects) removed
  - selected top-level descriptor strings trimmed (`codeValue`, `shortDescription`)
- `DocumentInfo`:
  - resource `DocumentIdentity`
  - descriptor references (with concrete JSON paths, including indices); Core carries the raw
    whole URI after validating it as well-formed without NUL, and never lowercases it
  - document references (target identities + concrete reference-object JSON paths, including indices; grouped by wildcard path; requires addition of `DocumentReference.Path` as described below)
- optional `ProfileAppliedWriteRequest` for profile-constrained writes:
  - `WritableRequestBody`: the request body after Core applies writable profile semantics and normal canonicalization
  - `RootResourceCreatable`: Core-owned create/no-create decision for a new root instance under the active writable profile
  - `RequestScopeStates`: structured request-side non-collection scope metadata keyed to compiled `JsonScope`, using the canonical visibility states `VisiblePresent`, `VisibleAbsent`, and `Hidden`
  - `VisibleRequestCollectionItems`: structured request-side collection/common-type/extension item metadata keyed to compiled `JsonScope`, including `VisibleRequestCollectionItem.Creatable`
- optional `ProfileAppliedWriteContext`, assembled inside the backend write pipeline after current-state load for profile-constrained update/upsert flows:
  - `VisibleStoredBody`: the current stored document after Core applies the same writable profile semantics used for `WritableRequestBody`
  - `StoredScopeStates`: structured stored-side non-collection scope metadata keyed to compiled `JsonScope`, using the same `VisiblePresent`, `VisibleAbsent`, and `Hidden` states
  - `VisibleStoredCollectionRows`: structured stored-side collection/common-type/extension row metadata keyed to compiled `JsonScope`, including `HiddenMemberPaths`

### 5.2 Reference & descriptor resolution (bulk)

Before writing resource tables:

- Resolve all **document references**:
  - the batched natural-key resolver probes each target's compiled natural-key index in one command
    and maps rows back by explicit ordinal; document references return `bigint DocumentId`
  - abstract targets return the concrete `ResourceKeyId` for the compatibility check; discriminator
    contracts remain unchanged
- Resolve all **descriptor references**:
  - the same command probes `UX_Descriptor_UriLowered_ResourceKeyId`, folding the raw URI in SQL,
    and returns both independent `int DescriptorId` and owning `bigint DocumentId`, without another
    round trip
  - resource writes and filters bind `DescriptorId`; metadata, locks and authorization-view
    membership use the owning `DocumentId`
  - descriptor-valued identity parts of a target join `dms.Descriptor` inline on the lowered URI and
    the descriptor type's compile-time `ResourceKeyId`

Memoization and flattening URI maps key the raw validated URI and compare it ordinally; C# performs
no case folding. Case variants of one descriptor are separate keys that the engine resolves to the
same `DescriptorId`. Do not split incoming URIs on `#`, trim components, or add Unicode
normalization: a space before `#` stays inside the string. Hydration emits the original stored
casing. See [transactions-and-concurrency.md](transactions-and-concurrency.md#descriptor-uri-validation-boundary).

For an unequal-ID trace, let a TermDescriptor have `DescriptorId = 42`, `DocumentId = 5000000042`,
and a StudentAcademicRecord that identifies itself using that descriptor have `DocumentId = 9001`.
The resolver's descriptor result is `(42, 5000000042)`; the StudentAcademicRecord reference result is `9001`.
A direct term binding and a copied `studentAcademicRecordReference.termDescriptor` binding each
store `int 42`, while `StudentAcademicRecord_DocumentId` stores `bigint 9001`. A unified alias also projects `Int32`.
Hydration joins the two compact bindings to `dms.Descriptor.DescriptorId = 42`.
Namespace authorization reads that row's `Namespace`; a descriptor custom view tests its
`DocumentId = 5000000042`. Resource history captures the old/new namespace/code snapshots through
the compact join, then serves them after deletion without requiring that live row. Descriptor history
routes by the qualified type's `ResourceKeyId` and retains its document ID/UUID. No stage narrows or
substitutes either document ID for `42`.

### 5.2.1 Document references inside nested collections

When a document reference appears inside a collection (or nested collection), its FK is ultimately stored in a child-table row keyed by `CollectionItemId`. During request traversal, however, the flattener still reaches the incoming collection item by its concrete array location. To set the correct FK column without per-row JSONPath evaluation or per-row database lookup, we need a stable way to answer:

> For this `DocumentReferenceBinding`, and for this row’s **ordinal path**, what is the referenced `DocumentId`?

DMS uses a single required approach: Core emits each reference instance *with its concrete JSON location (indices)* so the backend can address it by ordinal path.

- Keeps natural-key extraction centralized in Core; flattening becomes pure lookup; incoming collection traversal still works naturally even though stored row identity is `CollectionItemId`.
- Requires enhancing Core’s extracted reference model to carry location; backend builds a small per-request index.
- For baseline non-profile relational writes, this is the required Core extraction-model change in this redesign.
- Profile-constrained collection merges additionally require the request/body-shaping and visibility-projection contract described in section 5.2.3.

**What Core must provide (minimal enhancement)**

Core changes:
- Add `JsonPath Path` to `Core.External.Model.DocumentReference` representing the **concrete reference-object path including indices**, e.g. `$.addresses[2].periods[0].calendarReference`.
- Continue emitting the **wildcard reference-object path** via `DocumentReferenceArray.arrayPath`, e.g. `$.addresses[*].periods[*].calendarReference`.
- Keep the ordered `DocumentIdentity` values on each `DocumentReference` for natural-key resolution.

This is the same pattern already used for descriptor extraction (`DescriptorReference.Path`).

**ReferenceExtractor implementation guidance (Core)**

Update Core’s `ReferenceExtractor` to populate `DocumentReference.Path` by using Json.Path location information (avoid the current “parallel value slice” approach):

1. For each `DocumentPath` with `isReference=true` and `isDescriptor=false`, and for each `referenceJsonPaths[*]` entry:
   - evaluate the `referenceJsonPath` using `SelectNodesAndLocationFromArrayPathCoerceToStrings(...)` (already available in `JsonHelpers`)
   - for each match, take the match’s concrete scalar path (e.g. `$.addresses[2].periods[0].calendarReference.calendarCode`) and derive the **reference-object path** by stripping the final segment (→ `$.addresses[2].periods[0].calendarReference`)
2. Group extracted identity values by concrete reference-object path.
3. For each concrete reference-object path group:
   - build `DocumentIdentity` using the `referenceJsonPaths[*]` order (identity json paths + values)
   - emit `DocumentReference(Path=..., DocumentIdentity=...)`
4. Emit `DocumentReferenceArray` for the reference site using the wildcard reference-object path (as today), but with `DocumentReferences` ordered by concrete path/document order.

**How backend uses it**

Backend turns extracted references + bulk DB resolution into a per-request index:

`(ReferenceObjectPath, OrdinalPath[]) → ReferencedDocumentId`

Where `OrdinalPath[]` is the vector of array ordinals along the wildcard path:
- Root scope: `[]`
- `$.addresses[*]`: `[addressOrdinal]`
- `$.addresses[*].periods[*]`: `[addressOrdinal, periodOrdinal]`

During row materialization, the flattener already knows the current row’s `OrdinalPath` because it is enumerating the arrays. It performs an O(1) lookup to populate each FK column (no per-row hashing).

### 5.2.2 Authorization integration (pre-write checks)

Authorization is enforced before any write statements that would materialize unauthorized state. The authorization design (strategies, SQL patterns, batching, and required `auth.*` companion objects) is defined in [auth.md](auth.md).

Write-path ordering (high level):
1. Resolve document references to `bigint DocumentId` and descriptors to both `int DescriptorId` and
   owning `bigint DocumentId`. Descriptor namespace checks use compact joins; custom views bridge
   to document membership (see [auth.md](auth.md)).
2. Execute authorization checks:
   - For POST-create, authorize request-body values before inserting `dms.Document` + resource tables.
   - For PUT/DELETE, authorize against stored values early (before reconstitution) and, when identifying values change, also authorize the requested new values.
   - For POST-upsert that resolves to an existing document, treat it as an inline PUT (authorize stored + requested values).
3. Proceed with write materialization and execution.

Ownership-based authorization integration:
- On create, stamp `dms.Document.CreatedByOwnershipTokenId` from the authenticated client context (not from request JSON) as described in `auth.md`.

### 5.2.3 Profile write request and context assembly

Profile semantics stay in Core. Backend MUST NOT evaluate profile member filters, value filters, or profile media-type rules while matching/deleting collection rows.

For writes constrained by a profile, Core supplies request-scoped write shaping, and backend assembles the current-state-dependent visibility context after it loads the stored document. The backend-facing contract MUST be semantically equivalent to the contract defined in `profiles.md`:

```csharp
public enum ProfileVisibilityKind
{
    VisiblePresent,
    VisibleAbsent,
    Hidden
}

public sealed record ScopeInstanceAddress(
    string JsonScope,
    ImmutableArray<AncestorCollectionInstance> AncestorCollectionInstances
);

public sealed record AncestorCollectionInstance(
    string JsonScope,
    ImmutableArray<SemanticIdentityPart> SemanticIdentityInOrder
);

public sealed record CollectionRowAddress(
    string JsonScope,
    ScopeInstanceAddress ParentAddress,
    ImmutableArray<SemanticIdentityPart> SemanticIdentityInOrder
);

public sealed record SemanticIdentityPart(string RelativePath, JsonNode? Value, bool IsPresent);

public sealed record RequestScopeState(
    ScopeInstanceAddress Address,
    ProfileVisibilityKind Visibility,
    bool Creatable
);

public sealed record VisibleRequestCollectionItem(
    CollectionRowAddress Address,
    bool Creatable
);

public sealed record StoredScopeState(
    ScopeInstanceAddress Address,
    ProfileVisibilityKind Visibility,
    ImmutableArray<string> HiddenMemberPaths
);

public sealed record VisibleStoredCollectionRow(
    CollectionRowAddress Address,
    ImmutableArray<string> HiddenMemberPaths
);

public sealed record ProfileAppliedWriteRequest(
    JsonNode WritableRequestBody,
    bool RootResourceCreatable,
    ImmutableArray<RequestScopeState> RequestScopeStates,
    ImmutableArray<VisibleRequestCollectionItem> VisibleRequestCollectionItems
);

public sealed record ProfileAppliedWriteContext(
    ProfileAppliedWriteRequest Request,
    JsonNode VisibleStoredBody,
    ImmutableArray<StoredScopeState> StoredScopeStates,
    ImmutableArray<VisibleStoredCollectionRow> VisibleStoredCollectionRows
);
```

Contract:

- `ProfileAppliedWriteRequest.WritableRequestBody` is the request after Core applies the writable profile shape and the normal canonicalization rules.
- `ProfileAppliedWriteRequest.RootResourceCreatable` is the Core-owned create/no-create decision backend must consult before creating `dms.Document` or root rows for a profile-constrained create.
- Core MUST reject any writable profile definition that excludes a field required to compute the compiled semantic identity of a persisted multi-item collection scope.
- Backend continues to own loading the current stored document as part of the normal update flow.
- Backend MUST also provide Core with the mapping-set-scoped compiled-scope catalog or equivalent adapter described in `profiles.md`; Core does not inspect raw `TableWritePlan` / `CollectionMergePlan` types directly.
- After that load, backend invokes a Core-owned projector/pure function with the current stored JSON plus that shared adapter to apply the same writable profile semantics and produce `VisibleStoredBody`, `StoredScopeStates`, and `VisibleStoredCollectionRows`.
- Every `JsonScope` in the structured profile contract MUST align to the compiled `DbTableModel.JsonScope` / `TableWritePlan.TableModel.JsonScope` used by the executor.
- `ScopeInstanceAddress` and `CollectionRowAddress` MUST be derived from the shared compiled-scope adapter plus JSON data using the normative algorithm in `profiles.md`; backend MUST NOT rewrite them from request ordinals or ad hoc JSON traversal.
- `VisibleStoredCollectionRows` identifies visible persisted rows by compiled semantic identity in compiled member order. Backend MUST use that structured metadata, not array ordinals, to line up stored rows with request candidates.
- Backend MUST fail fast on contract mismatches such as unknown `JsonScope`, mismatched ancestor collection ancestry, or stored-side profile metadata that cannot be lined up to the compiled current-state shape.
- `HiddenMemberPaths` identifies stored row/scope members that backend must preserve on matched rows/scopes, including hidden inlined members and extension members, and uses the canonical scope-relative member-path vocabulary published by the shared adapter.
- Hidden-member preservation uses a compiled-binding overlay model: for any matched stored row/scope that survives the write, backend overlays visible request-derived values onto current stored row values and keeps any binding governed by `HiddenMemberPaths`.
- Hidden-vs-visible-absent for inlined common-type members comes from `StoredScopeStates` / `RequestScopeStates`, not from JSON object presence in `WritableRequestBody` or `VisibleStoredBody`.
- `_ext` scopes follow the same model; because the redesign stores `_ext` in separate extension tables, scope visibility governs row delete/preserve decisions while `HiddenMemberPaths` governs column preservation within matched visible extension rows.
- `VisibleStoredBody` remains the projected JSON view of currently visible stored state, but it is not by itself the executable merge contract for hidden-vs-absent or row-identity decisions.
- This is an internal backend/Core contract only and MUST NOT change the public API surface.
- When no profile-specific filtering applies, `ProfileAppliedWriteRequest` / `ProfileAppliedWriteContext` may be omitted and backend treats all current rows in each scope as visible.

### 5.3 Row materialization (in-memory)

Using the compiled `ResourceWritePlan`, materialize:

- one root row buffer
- incoming collection-item candidates per collection scope
- extension row buffers (root + scope tables) for each extension project present in the document (see [extensions.md](extensions.md))

Important: request traversal still walks each JSON array exactly once and uses `OrdinalPath` only to address the incoming payload instance. `OrdinalPath` is not the persisted child-row identity.

Materialization is a two-phase process:

1. Traverse the incoming JSON and build logical collection-item candidates:
   - each candidate records its `JsonScope`, `OrdinalPath`, requested sibling order, scalar values, resolved FK values, and any extension subtrees
   - for each persisted multi-item collection scope, compute the candidate’s semantic key from the compiled paths
   - candidates for the same stable parent scope instance MUST first be unique by Core's request-local semantic key; ordinary duplicate submitted candidates remain request-validation failures
   - after reference and descriptor IDs have been populated, backend runs the existing
     `RelationalWriteFlattener` semantic-identity dedupe before storage binding, no-op synthesis,
     or collection-table DML; later natural-key equality changes build on this boundary
   - that check uses resolved `bigint DocumentId` / `int DescriptorId` members and converted local
     scalars under the existing comparison rules
   - duplicates found by either layer are request-validation failures, not merge tie-breakers, and must not be left to collection-table unique constraints for routine client-visible behavior
2. After loading the current document graph for update flows, bind each candidate to storage:
   - determine the visible persisted rows for each collection scope from `ProfileAppliedWriteContext.VisibleStoredCollectionRows` when present, keyed by compiled `JsonScope` plus stable parent address; otherwise treat all current rows in that scope as visible
   - match to an existing visible row by semantic key
   - allow insert of an unmatched visible request candidate only when the matching `VisibleRequestCollectionItem` is marked creatable
   - matched rows keep their existing `CollectionItemId`
   - unmatched rows receive `CollectionItemId`s reserved in one batch from `dms.CollectionItemIdSequence` before DML generation

The resulting write set is keyed by stable `CollectionItemId`s plus parent-scope locators (`..._DocumentId` on every collection table, and `ParentCollectionItemId` for nested collections).

### 5.4 Write execution (single transaction, no N+1)

This generic flatten-and-write algorithm applies to concrete resources with
`StorageKind = RelationalTables`. Descriptor resources stored in the shared
`dms.Descriptor` table use the separate descriptor write handler and its lowered-URI probe,
preserving both IDs and keeping the stored identity components on a matched POST or an
identity-equal PUT. See [transactions-and-concurrency.md](transactions-and-concurrency.md#descriptor-references-_descriptorid).

Within a single transaction:

1. Resolve insert vs update through the own-natural-key capture for the relational-table resource, then insert/update `dms.Document`
2. Write the resource root row (`INSERT` or `UPDATE`)
3. For each non-root 1:1 scope:
   - `InsertSql` when the scope is visible and present, the row is newly present, and Core marked the scope creatable
   - `UpdateSql` when the scope is visible and present and the scope already exists; build the final row by overlaying visible request/resolved values onto the stored row using compiled bindings plus `HiddenMemberPaths`. An object stored in the row that the request omits keeps what its schema requires when hidden data keeps it, as for an inlined scope below, decided per scope instance
   - `DeleteByParentSql` when the scope is visible and absent and nothing hidden is stored under the row; when hidden data is stored under it, `UpdateSql` keeps the row instead and clears its visible bindings, except that a member the schema requires of an object surviving in the kept row keeps its stored value and a required child collection keeps its rows (see the separate-table `VisibleAbsent` outcome in [profiles.md](profiles.md))
   - when the scope is inlined into the parent/root row and is visible and absent, clear only the visible compiled bindings for that scope and preserve bindings governed by `HiddenMemberPaths`; when hidden data (a hidden binding, a stored hidden key-unified member, or hidden rows in a collection under the object) keeps the omitted object in storage, the members the schema requires of that object, key-unified ones included, keep their stored values and the collections it requires keep their rows (see the inlined `VisibleAbsent` outcome in [profiles.md](profiles.md)). The same applies to an object inlined into a matched collection row, decided per item (step 4), and to one inlined into the row of a separate-table scope the request supplies, decided per scope instance
   - preserve the scoped row or inlined stored values when the scope is hidden
4. For each collection scope (depth-first, parent before child descendants):
   - load the current sibling set
   - determine the visible stored rows for that scope from `ProfileAppliedWriteContext.VisibleStoredCollectionRows` when present, keyed by compiled `JsonScope` and stable parent address; otherwise treat the full sibling set as visible
   - match incoming candidates using the compiled semantic collection identity
   - for profile-constrained merges, rely on semantic-key matching; Core must reject writable profiles that would hide fields required for that match
   - insert unmatched visible request candidates only when Core marked the corresponding request collection item creatable
   - reserve any needed `CollectionItemId`s from `dms.CollectionItemIdSequence` using the table's `CollectionKeyPreallocationPlan`
   - update matched rows in place using `CollectionMergePlan.UpdateByStableRowIdentitySql`, with `CollectionMergePlan.StableRowIdentityBindingIndex` targeting the matched row and the same compiled-binding overlay model preserving bindings governed by `HiddenMemberPaths`; an object the request item omits that hidden data keeps in the stored item keeps the members the schema requires of it
   - delete omitted visible rows using `CollectionMergePlan.DeleteByStableRowIdentitySql`, except that a child collection the schema requires keeps its stored rows under a separate-table row, or an inlined object, that hidden data keeps although the request omits it (see the `VisibleAbsent` outcomes in [profiles.md](profiles.md))
   - bulk insert newly created rows
   - recompute `Ordinal` for the stored sibling set using the deterministic post-merge sibling-order rule below and `CollectionMergePlan.OrdinalBindingIndex`
   - project hydrated current rows for guarded no-op detection using `CollectionMergePlan.CompareBindingIndexesInOrder` rather than SQL parsing or column-name re-derivation
5. Write extension tables using the same stable-identity rules:
   - root extension rows keyed by `DocumentId`
   - collection/common-type extension scope rows keyed by the owning base row identity
   - extension child collections using the same merge strategy as core collections
6. No derived reverse-edge maintenance is required:
   - identity impacts propagate through composite reference FKs anchored on canonical storage columns (binding/path columns may be generated aliases); PostgreSQL uses `ON UPDATE CASCADE` for abstract or transitively mutable concrete targets, while SQL Server actions are selected under [sql-server-pruning.md](sql-server-pruning.md), and
   - row-local triggers maintain abstract identity tables and update-tracking stamps in the same transaction.

Bulk insert options (non-codegen):
- **Multi-row INSERT** with parameters (good default)
- **PostgreSQL**: `COPY` via `NpgsqlBinaryImporter` for large collections
- **SQL Server**: `SqlBulkCopy` for large collections

### 5.5 Update behavior for collections (merge strategy)

Collection writes use merge semantics, not blanket delete-and-reinsert:

- Every persisted multi-item collection scope MUST have a compiled semantic key; match by
  `(ParentScope, SemanticKey)`. Document-reference members use resolved `bigint DocumentId` and
  descriptor members use resolved `int DescriptorId`. On SQL Server, local string semantic-key
  members compare with the identity comparer (`OrdinalIgnoreCase`), and a matched row's CI-equal
  members are rebound to the stored values before no-op/DML; PostgreSQL compares ordinally. See
  [natural-key-resolution.md](natural-key-resolution.md#how-the-write-path-will-preserve-stored-casing-sql-server).
- Submitted request siblings that collide on `(ParentScope, SemanticKey)` under Core's request-local comparison are invalid input and MUST fail request validation before merge/no-op/DML.
- Backend also rejects siblings that collide only after storage resolution. `RelationalWriteFlattener` already dedupes each scope's siblings on their materialized semantic identity (resolved `DocumentId`/`DescriptorId` values plus local scalars) with a path-attributed 400; under `natural-key-resolution.md` its comparison of local string identity members uses the backend schema comparer (`OrdinalIgnoreCase` under the SQL Server identity collation, `Ordinal` on PostgreSQL) instead of ordinal equality, and its message follows Core's duplicate-item wording. Relational unique constraints on collection tables remain defense in depth for races/corruption, not the primary client-visible behavior for duplicate submitted items.
- For profile-constrained writes, visible stored rows are the rows enumerated in `ProfileAppliedWriteContext.VisibleStoredCollectionRows` for that collection scope and parent scope instance, in caller-visible order.
- Core MUST reject any writable profile definition that excludes a field required to compute the semantic key of a persisted multi-item collection scope.
- Hidden profile-scoped rows are current persisted rows for that collection scope instance that are not enumerated in `ProfileAppliedWriteContext.VisibleStoredCollectionRows`; they are never deleted or updated.
- Hidden columns on matched rows are preserved by overlaying visible request-derived values onto the stored row while matched rows keep their existing `CollectionItemId`.
- A change to a semantic-key value (one the schema comparer does not consider equal) is treated as `delete old row + insert new row`, not as an in-place rename; a comparer-equal casing variant is a match, not a change.

Order rules:

- For semantic-key scopes, full-surface writes may reorder the full sibling set to the request order.
- For semantic-key profile-scoped writes, start from the current full sibling sequence for that scope instance, identify the visible-row subsequence from `ProfileAppliedWriteContext.VisibleStoredCollectionRows`, replace that visible subsequence with the merged visible rows in request order, preserve hidden rows in their existing relative gaps, append any extra visible inserts after the last previously visible row for that scope instance (or at the end when there was no previously visible row), and then renumber `Ordinal` contiguously.
- Hidden rows keep their relative order when profile filtering applies.
- The same deterministic post-merge sibling-order rule MUST be used by both write execution and whole-document no-op detection.

Worked examples:

1. Semantic-key full-surface write:

```text
Stored siblings:  [A1(id=10), A2(id=11)]
Request siblings: [A2(city=updated), A3(city=new)]
Match mode:       SemanticKey
Result:           delete id=10, update id=11 in place, insert A3 with new id=20
Stored order:     [A2(id=11), A3(id=20)]
```

2. Semantic-key profile-scoped write with no previously visible row:

```text
Stored siblings:  [A1(hidden,id=10), A2(hidden,id=11)]
Request siblings: [A3(city=new), A4(city=new)]
Visible subset:   []
Match mode:       SemanticKey
Result:           insert A3 with new id=20, insert A4 with new id=21
Stored order:     [A1(hidden,id=10), A2(hidden,id=11), A3(visible,id=20), A4(visible,id=21)]
```

3. Semantic-key profile-scoped write deleting all previously visible rows:

```text
Stored siblings:  [A1(hidden,id=10), A2(visible,id=11), A3(hidden,id=12), A4(visible,id=13)]
Request siblings: []
Visible subset:   [id=11, id=13]
Match mode:       SemanticKey
Result:           delete visible id=11 and id=13
Stored order:     [A1(hidden,id=10), A3(hidden,id=12)]
```

4. Semantic-key profile-scoped write with visible updates plus inserts and hidden rows interleaved:

```text
Stored siblings:  [A1(hidden,id=10), A2(visible,id=11), A3(hidden,id=12), A4(visible,id=13)]
Request siblings: [A4(city=updated), A2(city=updated), A5(city=new)]
Visible subset:   [id=11, id=13]
Match mode:       SemanticKey
Result:           update visible id=13 and id=11 in place, insert A5 with new id=20
Stored order:     [A1(hidden,id=10), A4(visible,id=13), A3(hidden,id=12), A2(visible,id=11), A5(visible,id=20)]
```

5. Semantic-key profile-scoped write for a nested collection scope:

```text
Scope instance:   $.sections[*].meetings[*] under ParentCollectionItemId=50
Stored siblings:  [M1(hidden,id=100), M2(visible,id=101), M3(hidden,id=102)]
Request siblings: [M2(room=updated), M4(room=new)]
Visible subset:   [id=101]
Match mode:       SemanticKey
Result:           update visible id=101 in place, insert M4 with new id=110
Stored order:     [M1(hidden,id=100), M2(visible,id=101), M4(visible,id=110), M3(hidden,id=102)]
```

6. Semantic-key profile-scoped write for an extension child collection scope:

```text
Scope instance:   $._ext.project.interventions[*].services[*] under ParentCollectionItemId=300
Stored siblings:  [S1(hidden,id=401), S2(visible,id=402), S3(hidden,id=403)]
Request siblings: [S2(code=updated), S4(code=new)]
Visible subset:   [id=402]
Match mode:       SemanticKey
Result:           update visible id=402 in place, insert S4 with new id=450
Stored order:     [S1(hidden,id=401), S2(visible,id=402), S4(visible,id=450), S3(hidden,id=403)]
```

### 5.6 Whole-document no-op detection (update fast path)

For `PUT`, and for `POST` when upsert resolves to an existing document, the write path SHOULD add a
whole-document no-op detection step before issuing DML. This is intentionally narrower than “API-surface partial updates”:
if anything changed, the executor still uses the same merge semantics described above.

High-level flow:
- flatten the incoming request into logical collection-item candidates after reference/descriptor resolution,
- materialize the current persisted rows for the existing `DocumentId`,
- simulate the normal collection merge rules to produce the post-write relational rowset, and
- compare the current rowset to that post-merge rowset table-by-table using ordered stored/writable column values, and
- if all comparable rows are equal, treat the request as a successful no-op and skip data-modifying SQL.

Implementation rule:
- whole-document no-op detection MUST reuse the same merge-ordering and post-merge rowset-synthesis logic as the real executor, either directly or through a shared helper built from the same executor-facing `TableWritePlan` / `CollectionMergePlan` metadata. Do not add a separate profile-specific compare-only merge implementation.

Comparison rules:
- Compare in **storage space**, not by raw JSON text. The comparison should use resolved `..._DocumentId` /
  `..._DescriptorId` values, canonical storage columns under key unification, row presence/absence for 1:1 scopes,
  and collection ordinals after merge.
- Exclude generated/read-only aliases and derived artifacts (update-tracking stamps, abstract identity tables,
  `tracked_changes_*` rows) from the equality comparison. If the stored/writable rows are equal, those derived artifacts must
  remain unchanged as well.
- If any comparable row differs, fall back to the normal write execution path unchanged: root update/insert plus
  merge semantics for scoped child data.

Performance note:
- The current-state read used for comparison should piggyback on the update flow’s existing “load current document”
  roundtrip (used for auth/reconstitution). Do not add a dedicated “did anything change?” roundtrip by default; the
  purpose of this optimization is to reduce write amplification without paying for an extra read roundtrip.

Concurrency note:
- A no-op decision computed before the write batch can become stale. The guarded execution rules are defined in
  `transactions-and-concurrency.md`; in short, the write fast path must validate that the observed `ContentVersion`
  is still current before short-circuiting.

### 5.7 Parameter limits and batching

Avoid huge single commands:
- SQL Server parameter limit (~2100) means multi-row INSERT must be chunked.
- PostgreSQL also benefits from chunking to reduce packet sizes.

WritePlan should expose a `BatchSizer` that, given the table’s column count, yields safe batch sizes.

---

## 6. Reconstitution (GET by id / GET by query) Design

Reconstitution should be written to support both:
- **single document** (GET by id)
- **page of documents** (query results)

The page case must not become “GET by id repeated N times”.

### 6.1 Fetch strategy (keyset-first, batched hydration)

- **GET by id**: resolve `DocumentUuid → DocumentId`, then the keyset is a single `DocumentId`.
  A single-document keyset is **not** materialized; see [Single-document fast path](#single-document-fast-path-no-page-keyset).
- **GET by query**: compile a parameterized SQL over the **resource root table** that selects the `DocumentId`s in the requested page (filters + `ORDER BY r.DocumentId` + paging).

Authorization integration:
- Authorization MUST be applied before hydration/reconstitution, and should be applied at the keyset-selection step so only authorized `DocumentId`s enter the page (avoid reconstituting unauthorized rows).
- For **GET by id**, authorize against stored values after `DocumentUuid → DocumentId` resolution and before hydration.
- For **GET by query**, incorporate authorization filters into `<PageDocumentIdSql>` (or use an authorization-prefiltered `DocumentId` set) using the strategy patterns defined in [auth.md](auth.md). Ownership-based checks typically require joining the root table to `dms.Document` to filter on `CreatedByOwnershipTokenId`.

Example (sketch): query + authorization combined in `<PageDocumentIdSql>` for `Course`

```sql
SELECT r.DocumentId
FROM edfi.Course r
JOIN dms.Document d ON d.DocumentId = r.DocumentId
WHERE
  d.CreatedByOwnershipTokenId IN (/* @OwnershipTokens */)
  AND (
    r.EducationOrganizationId IN (
      SELECT TargetEducationOrganizationId
      FROM auth.EducationOrganizationIdToEducationOrganizationId
      WHERE SourceEducationOrganizationId IN (/* @TokenEdOrgIds */)
    )
    OR r.EducationOrganizationId IN (
      SELECT SourceEducationOrganizationId
      FROM auth.EducationOrganizationIdToEducationOrganizationId
      WHERE TargetEducationOrganizationId IN (/* @TokenEdOrgIds */)
    )
  )
  AND r.CourseCode = @CourseCode
ORDER BY r.DocumentId
OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY;
```

All subsequent reads “hydrate” root + child tables by joining to that keyset.
Extension tables (in extension project schemas) are hydrated the same way: select by the page keyset and attach by the same stable base-scope identities plus `Ordinal` ordering where applicable (see [extensions.md](extensions.md)).

#### Query predicates for reference identity fields (local columns)

`ApiSchema.queryFieldMapping` can expose query parameters that correspond to identity fields inside a **reference object** (e.g., `studentUniqueId` mapped from `$.studentReference.studentUniqueId`).

In this redesign, identity fields inside reference objects are persisted as local columns alongside the FK:

- `..._DocumentId` (stable FK), plus
- `{ReferenceBaseName}_{IdentityFieldBaseName}` columns for the referenced identity fields,
  kept consistent via provider-specific composite FK actions: PostgreSQL uses `ON UPDATE CASCADE` for abstract or
  transitively mutable concrete targets; SQL Server actions are selected under [sql-server-pruning.md](sql-server-pruning.md).

Therefore the query compiler can translate reference-identity query fields into simple predicates on the querying table, without subqueries:

- Complete or partial referenced identities compile to conjunctions over the provided identity-part columns.

Example (conceptual): query `StudentAssessmentRegistration` by `studentUniqueId`:

```sql
SELECT r.DocumentId
FROM edfi.StudentAssessmentRegistration r
WHERE r.Student_StudentUniqueId = @StudentUniqueId
ORDER BY r.DocumentId
OFFSET @Offset
LIMIT @Limit;
```

#### Single round-trip: select the page keyset, then hydrate by join

Build one command that:
1) for a query keyset (resource GET-many and read-acceleration candidate metadata), runs page selection
   once and returns the selected keys as the batch's **first** result set, then
2) returns the remaining result sets by joining each table to the page keyset relation.

The read-acceleration selected-page fallback receives its ids from the caller. It has no selecting
statement and returns no selected-key result set and no count. In standalone hydration its first result
set is the leading version fence; the examples below omit both fences and start at the metadata SELECT.

Every path below is one command and one round trip. The page keyset relation exposes a `bigint`
`DocumentId` column and a nullable `int` `Ordinal` column. Its form depends on the dialect and the
path, and `KeysetTableContract.Table` (a `SqlRelationRef`) names it:

| Path | PostgreSQL | SQL Server |
| --- | --- | --- |
| Resource GET-many (`PageKeysetSpec.Query`) | Transaction-local carrier `dms.page_keyset`, read through a derived table; no DDL | `#page` temp table |
| Read-acceleration candidate metadata | The same selecting statement and relation as resource GET-many | JSON batch variable `@page_keyset`; no temp table and no table variable |
| Read-acceleration selected-page fallback (`PageKeysetSpec.SelectedPage`) | One bound `bigint[]` parameter, `@page_document_ids`, in caller order; no DDL | `#page` temp table, filled from `@selectedDocumentIdsJson` |

Descriptor GET-many builds its own page keyset and is not covered by this section.

PostgreSQL, `PageKeysetSpec.Query`: the selecting statement is the batch's first statement.

```sql
WITH page_ids AS (
  -- Provided by DMS query compilation (ApiSchema-driven):
  -- GET by query: SELECT r.DocumentId FROM <schema>.<ResourceRoot> r WHERE ... ORDER BY r.DocumentId OFFSET/FETCH ...
  -- A single known DocumentId does not come through here; see "Single-document fast path" below.
  <PageDocumentIdSql>
)
SELECT u."DocumentId"
FROM (SELECT set_config('dms.page_keyset', COALESCE(string_agg(CAST(p."DocumentId" AS text), ',' ORDER BY p."DocumentId"), ''), true) AS keyset FROM page_ids p) c
CROSS JOIN LATERAL unnest(CAST(string_to_array(c.keyset, ',') AS bigint[])) AS u("DocumentId");
```

Every later PostgreSQL keyset reader joins this relation as `<page keyset>` (emitted on one line). The
optional total-count query, emitted after the selecting statement when a total count is requested, runs
its own count SQL independently of the carrier: it neither reads nor sets it.

```sql
(SELECT u."DocumentId",
        CASE WHEN CAST(@page_document_ids AS bigint[]) IS NULL THEN NULL ELSE CAST(u."Ordinal" - 1 AS int) END AS "Ordinal"
 FROM unnest(COALESCE(CAST(@page_document_ids AS bigint[]),
                      CAST(string_to_array(current_setting('dms.page_keyset', true), ',') AS bigint[])))
      WITH ORDINALITY AS u("DocumentId", "Ordinal"))
```

- **Query keyset**: `@page_document_ids` is bound as a typed `bigint[]` NULL, so the relation reads the
  carrier and its `Ordinal` is NULL; the metadata SELECT then orders by `DocumentId`.
- **Selected page**: `@page_document_ids` holds the candidate ids in caller order and `Ordinal` is their
  0-based position. The batch has no selecting statement and never reads the carrier. An empty array
  yields zero rows.
- **Carrier lifetime**: the first statement sets the carrier, and only later statements of the same
  transaction read it: an explicit transaction, or the implicit transaction of one Npgsql batch.
  `set_config(…, true)` reverts at commit or rollback, so a pooled connection carries no ids into
  another request. A carrier never set reads as NULL and a reverted one as `''`; both yield zero rows.
- **Zero-size page**: only the `page_ids` body changes. For an unanchored page it becomes
  `SELECT CAST(NULL AS bigint) AS "DocumentId" WHERE 1 = 0`; an anchored page also selects
  `CAST(NULL AS bigint) AS "ContentVersion"`, so the typed `ContentVersion` column is preserved. The
  statement still runs, clears the carrier to `''`, and returns an empty first result set.
- **No DDL**: no statement creates, fills, or drops a table, so all three batches can run in a
  read-only transaction. Production routing is narrower: a GET-many routed to a read replica or
  snapshot bypasses read acceleration, so only resource GET-many runs there.

SQL Server, resource GET-many and the selected-page fallback: `#page` is kept, unchanged. The only
measured replacement that kept these paths' single-session latency and their throughput at every
concurrency level, `memtablevar`, is unvalidated and needs provisioning (see
[Retained fallback](../../../spikes/DMS-1521/keyset-temp-table-findings.md#retained-fallback)).
For production paging, `#page` is created only when all three hold: the dialect is SQL Server; the
batch hydrates a page through `HydrationBatchBuilder` with `PageKeysetSpec.Query` or
`PageKeysetSpec.SelectedPage`; and the request is not single-document (every production
single-document caller takes the fast path below). It does not depend on page size, offset, cursor
mode, filters, or authorization strategy. Outside paging, the guarded single-document fallback, used
only when the fast path is declined or disabled, also creates `#page`; see
[Single-document fast path](#single-document-fast-path-no-page-keyset).

```sql
IF OBJECT_ID('tempdb..[#page]') IS NOT NULL
    DROP TABLE [#page];
CREATE TABLE [#page] ([DocumentId] bigint PRIMARY KEY, [Ordinal] int NULL);

-- Resource GET-many: the insert returns the selected keys as the first result set.
WITH page_ids AS (
  <PageDocumentIdSql>
)
INSERT INTO [#page] ([DocumentId])
OUTPUT INSERTED.[DocumentId]
SELECT [DocumentId] FROM page_ids;

-- Selected-page fallback: inserts ([DocumentId], [Ordinal]) from OPENJSON(@selectedDocumentIdsJson)
-- instead, and returns no selected-key result set.
```

SQL Server, read-acceleration candidate metadata: selection is stored in a JSON batch variable. The
`DECLARE` and the assignment return no result set, so the keys read back from the variable are still the
first result set.

```sql
DECLARE @page_keyset nvarchar(max);
WITH page_ids AS (
  <PageDocumentIdSql>
)
SELECT @page_keyset = (SELECT [DocumentId] FROM page_ids FOR JSON PATH);
SELECT k.[DocumentId] FROM OPENJSON(@page_keyset) WITH ([DocumentId] bigint '$.DocumentId') k;

-- The metadata SELECT joins this relation as <page keyset>:
-- (SELECT kj.[DocumentId], CAST(NULL AS int) AS [Ordinal] FROM OPENJSON(@page_keyset) WITH ([DocumentId] bigint '$.DocumentId') kj)
```

For this batch shape, the SQL Server integration tests observed that `FOR JSON PATH` over an empty or
zero-size page left `@page_keyset` NULL. That is an observation for the tested shape, not a documented
`FOR JSON` guarantee. The batch does not depend on it: `OPENJSON` returns zero rows for both NULL and
`'[]'`.

Under a `ContentVersion` anchor, every selecting statement also returns the anchor beside the ids; see
[partitioned-cursor-paging.md](partitioned-cursor-paging.md#carrying-the-selected-keyset-boundary).

The remaining result sets are the same on both engines. Read-acceleration candidate metadata ends after
the metadata SELECT; the root and child table result sets belong to full hydration (resource GET-many
and the selected-page fallback):

```sql
-- Optional (if totalCount=true): add a result set that uses the same filters without paging.
-- SELECT COUNT(*) AS TotalCount FROM ... WHERE ...;

SELECT
  d.DocumentId,
  d.DocumentUuid,
  d.ContentVersion,
  r.ContentLastModifiedAt,
  d.ResourceKeyId
FROM dms.Document d
JOIN <schema>.<ResourceRoot> r ON r.DocumentId = d.DocumentId
JOIN <page keyset> k ON k.DocumentId = d.DocumentId
ORDER BY COALESCE(k.Ordinal, d.DocumentId), d.DocumentId;

-- Full hydration only: root table rows
SELECT r.*
FROM <schema>.<ResourceRoot> r
JOIN <page keyset> k ON k.DocumentId = r.DocumentId
ORDER BY r.DocumentId;

-- Full hydration only: child table rows (one result set per child table)
SELECT c.*
FROM <schema>.<ChildTable> c
JOIN <page keyset> k ON k.DocumentId = c.<RootDocumentIdColumn>
ORDER BY c.<RootDocumentIdColumn>, c.<ParentScopeColumn>, c.Ordinal;
```

The metadata SELECT joins the compiled root once for the whole page; there is no timestamp
query per document. Standalone provider hydration adds a document-only version SELECT (a version
fence) twice: a leading fence after the selected keys and count when present, before the metadata
SELECT, and a trailing fence after the last representation query. It retries the complete
acquisition on version drift or disappearance (at most three attempts). This prevents serving old
metadata with newly acquired content under concurrent writes/restamps. Session-scoped write
hydration retains its existing transaction contract. Descriptor reads acquire body and owner
timestamp together; candidate-based rereads return the selected row's current metadata with its
representation. The SQL examples show the hydration result sets and omit both fences.

#### Single-document fast path: no page keyset

The shape above selects a page keyset because a page is a set of ids the database has to compute or receive.
When the caller already knows the one `DocumentId` it wants, there is nothing to select, and the keyset is pure overhead.
On SQL Server it is the `#page` temp table, which costs a `CREATE`, an `INSERT`, and a `DROP` against catalog tables on every request.
PostgreSQL creates no keyset table; there the fast path saves the keyset relation.
On both engines it also saves a join per result set.

So a single-document hydration skips it and filters each result set directly on the id:

```sql
-- Document metadata
SELECT
  d.DocumentId,
  d.DocumentUuid,
  d.ContentVersion,
  r.ContentLastModifiedAt,
  d.ResourceKeyId
FROM dms.Document d
JOIN <schema>.<ResourceRoot> r ON r.DocumentId = d.DocumentId
WHERE d.DocumentId = @DocumentId
ORDER BY d.DocumentId;

-- Root table rows
SELECT r.*
FROM <schema>.<ResourceRoot> r
WHERE r.DocumentId = @DocumentId
ORDER BY r.DocumentId;

-- Child table rows (one result set per child table)
SELECT c.*
FROM <schema>.<ChildTable> c
WHERE c.<RootDocumentIdColumn> = @DocumentId
ORDER BY c.<RootDocumentIdColumn>, c.<ParentScopeColumn>, c.Ordinal;
```

The result-set order, column order, and ordering guarantees are identical to the keyset shape, so the reader consuming them does not branch.
The batch is pure `SELECT`s, so it can be co-batched into a composite write command, where the write path substitutes its captured-target id for `@DocumentId`; of the keyset shapes, only the guarded single-document fallback below is built for that.
An absent captured target compares as `= NULL` and yields zero rows from every statement, which is the same outcome as an empty page keyset.

This applies to both engines and to every caller that hydrates one known document: GET by id, current-state loads during a write, and document-cache materialization.
It is a per-dialect capability rather than an assumption, because a dialect could exist that cannot express it.
A dialect that declines it, or a caller that disables it (`UseSingleDocumentFastPath: false`), gets the guarded single-document fallback (`HydrationBatchBuilder.BuildGuardedSingleDocumentBatch`): the keyset shape above with a guard predicate, so a composite write can still co-batch it and substitute its captured-target id for `@DocumentId`.
It has no selecting statement and no selected-key result set, so its result sets match the fast path's. No production caller uses it today.

- **SQL Server** keeps `#page` for this batch, as for resource GET-many and the selected-page fallback. It inserts the id only when the guard holds (`INSERT INTO [#page] ([DocumentId]) SELECT @DocumentId WHERE <guard>;`), so an absent captured target inserts no row.
- **PostgreSQL** creates no table, sets no carrier, and binds no array. Every page keyset relation in the batch is replaced by a guarded one-row relation over the substituted `DocumentId`: `(SELECT CAST(@DocumentId AS bigint) AS "DocumentId", CAST(NULL AS int) AS "Ordinal" WHERE <guard>)`. A false guard yields no row. The guard is written as supplied, including line breaks.

#### Example: what the multi-result response looks like

Conceptual example for `GET /ed-fi/schools?offset=0&limit=2&totalCount=true`, where page selection selects `DocumentId` 2001 and 2002 and the derived model has:
- root table: `edfi.School`
- child table: `edfi.SchoolAddress`
- nested child: `edfi.SchoolAddressPeriod`

The single DB command returns *multiple result sets* (read sequentially via `NextResult()`):

**Result set 1 (selected keys, from the selecting statement)**

```text
DocumentId
----------
2001
2002
```

This is always the first result set of a query keyset, including for an empty or zero-size page, where it has no rows.
When the keyset is `ContentVersion`-anchored, it carries the anchor as a second column, `ContentVersion`.

**Result set 2 (optional `totalCount`)**

```text
TotalCount
---------
57
```

**Result set 3 (`dms.Document` joined to the page keyset relation)**

```text
DocumentId | DocumentUuid                           | ContentVersion | ContentLastModifiedAt       | ResourceKeyId
---------- | -------------------------------------- | -------------- | --------------------------- | -------------
2001       | 7c5a4c7e-1b2c-4b3d-9f2e-6d0c8c0f8a11   | 14             | 2026-01-06T18:22:41Z        | 12
2002       | 1a2b3c4d-5e6f-7081-9201-aabbccddeeff   |  2             | 2026-01-05T09:10:00Z        | 12
```

**Result set 4 (root rows: `edfi.School`)**

```text
DocumentId | SchoolId | NameOfInstitution | SchoolTypeDescriptor_DescriptorId
---------- | -------- | ----------------- | --------------------------------
2001       | 255901   | Lincoln HS        | 90012
2002       | 255902   | Roosevelt MS      | 90012
```

**Result set 5 (child rows: `edfi.SchoolAddress`)**

```text
CollectionItemId | School_DocumentId | Ordinal | AddressTypeDescriptor_DescriptorId | StreetNumberName | City
---------------- | ----------------- | ------- | --------------------------------- | ---------------- | -----------
3001             | 2001              | 0       | 91001                             | 123 Main St      | Springfield
3002             | 2001              | 1       | 91002                             | 45 Oak Ave       | Springfield
3003             | 2002              | 0       | 91001                             | 9 Pine Rd        | Centerville
```

**Result set 6 (nested child rows: `edfi.SchoolAddressPeriod`)**

```text
CollectionItemId | School_DocumentId | ParentCollectionItemId | Ordinal | BeginDate   | EndDate
---------------- | ----------------- | ---------------------- | ------- | ----------- | ----------
4001             | 2001              | 3001                   | 0       | 2025-08-15  | NULL
4002             | 2001              | 3001                   | 1       | 2026-01-10  | NULL
4003             | 2002              | 3003                   | 0       | 2024-08-15  | 2025-06-30
```

Simplified: descriptor-projection and reference-lookup result sets, when requested, follow the table
rows. Standalone hydration also returns its leading version fence between result sets 2 and 3 and its
trailing fence last.

### 6.2 Assembly strategy (in-memory)

Reconstitution walks the derived table/tree model:

1. Read the root rows into a dictionary `DocumentId → RootRow`.
2. For each child table in dependency order (including extension scope/collection tables):
   - group child rows by their parent scope id (`DocumentId` for top-level collections, `CollectionItemId` for nested collections)
   - attach to the parent as a list, ordered by `Ordinal`
3. Once all rows are attached, write JSON using a streaming writer.

### 6.3 Reference expansion (local columns)

To reconstitute reference objects, DMS must output the referenced resource’s identity values (natural keys), not the referenced `DocumentId`.

In this redesign, identity fields inside reference objects are represented as local **binding columns** alongside the FK:

- `..._DocumentId` (the referenced `DocumentId`; also the reference-site presence gate), plus
- `{ReferenceBaseName}_{IdentityFieldBaseName}` binding columns used for query binding and reference reconstitution.

Under key unification, these binding columns may be persisted generated `UnifiedAlias` columns of a canonical stored identity column. As a result:
- composite reference FKs and cascades target canonical storage columns (binding columns are read-only when unified), and
- reference expansion during JSON writing reads the binding columns so optional reference sites remain absent when absent.

Composite FKs keep the values consistent: PostgreSQL uses `ON UPDATE CASCADE` for abstract or transitively mutable
concrete targets; SQL Server actions are selected under [sql-server-pruning.md](sql-server-pruning.md).

For polymorphic/abstract targets, referrers store the abstract identity fields (e.g., `EducationOrganizationId`) and enforce membership via a composite FK to `{schema}.{AbstractResource}Identity`.

### 6.4 JSON assembly (fast, shape-safe)

Use `Utf8JsonWriter` to avoid building large intermediate `JsonNode` graphs:
- write scalars from root/child rows using the compiled column→jsonPath writers
- write arrays in `Ordinal` order
- write references from reference-identity binding columns (per `DocumentReferenceBinding`)
- write descriptor strings by joining `int DescriptorId` to `dms.Descriptor.DescriptorId` and
  reconstructing `Namespace + '#' + CodeValue` in its original casing
- write `_ext` blocks from extension tables (only when at least one extension value is present at that scope)
- inject `id` from `dms.Document.DocumentUuid`
- serve `_lastModifiedDate` from the authoritative root/descriptor `ContentLastModifiedAt` projected in the metadata result set
- emit response properties in deterministic compiled-path order
- serve `_etag` as `"{ContentVersion}-{variantKey}"` (see `update-tracking.md`, "Serving API
  metadata"). `_etag` MUST NOT be computed by hashing the reconstituted document: it is composed
  from `dms.Document.ContentVersion` and the response `variantKey`, so reconstitution performs no
  per-document hashing.

Array presence rule (recommended):
- If the array has rows, write it.
- If the array has no rows:
  - write `[]` only if the JSON schema marks the property as required
  - otherwise omit the property (canonical “minimal JSON”)

---

## 7. Concrete C# Shapes (No Per-Resource Codegen)

This section defines the **concrete model and plan objects** that allow DMS to:

- derive a relational mapping from `ApiSchema.json` once (per schema version)
- compile SQL + bindings once (per schema version)
- execute POST/PUT/GET with **no per-resource code generation** and without N+1 inserts/queries

Think of these objects in **three layers**:

1. **Shape layer** (`RelationalResourceModel`): what tables/columns/keys exist for a resource and how they correspond to JSON paths.
2. **Plan layer** (`ResourceWritePlan`, `ResourceReadPlan`): compiled SQL plus precomputed details needed for efficient execution.
3. **Execution layer** (`IResourceFlattener`, `IBulkInserter`, `IResourceReconstituter`): runtime services that consume the plans.

These per-resource shapes are intended to be assembled into a single, shared mapping object graph:
- `DerivedRelationalModelSet` (dialect-aware, SQL-free inventory used by DDL emission and plan compilation; includes DDL intent like indexes/triggers)
- `MappingSet` (dialect-specific derived model set + compiled plans used at runtime and by mapping packs)

See: `reference/design/backend-redesign/design-docs/compiled-mapping-set.md`.

All three layers are cached by `(DataStoreId, EffectiveSchemaHash, ProjectName, ResourceName)` so the per-request cost is only: reference resolution + row materialization + SQL execution + JSON writing.

Note: when runtime work starts from `ResourceKeyId` (e.g., Change Query filters or background projection rebuild batches), DMS uses the cached `ResourceKeyId -> (QualifiedResourceName, ResourceVersion)` map (validated above) to locate the correct cached plans (via `QualifiedResourceName`) and to materialize denormalized metadata (via `ResourceVersion`).

### 7.1 Value and naming primitives

```csharp
/// <summary>
/// Identifies an API resource type in a way that matches ApiSchema.json semantics.
/// This is NOT a physical table name. It is used as the key for caching compiled models and plans.
/// </summary>
public readonly record struct QualifiedResourceName(string ProjectName, string ResourceName);

/// <summary>
/// Physical database schema name (e.g. "edfi", "tpdm", "dms").
/// </summary>
public readonly record struct DbSchemaName(string Value);

/// <summary>
/// Physical database table name (schema + local name).
/// </summary>
public readonly record struct DbTableName(DbSchemaName Schema, string Name)
{
    public override string ToString() => $"{Schema.Value}.{Name}";
}

/// <summary>
/// Physical database column name.
/// </summary>
public readonly record struct DbColumnName(string Value);

/// <summary>
/// The semantic role of a column within the relational mapping.
/// </summary>
public enum ColumnKind
{
    /// <summary>
    /// A scalar value copied from JSON into a typed relational column.
    /// </summary>
    Scalar,

    /// <summary>
    /// A stable internal collection-row identity column (stored as BIGINT).
    /// Column naming convention: CollectionItemId
    /// </summary>
    CollectionKey,

    /// <summary>
    /// A foreign key to a concrete resource row (stored as BIGINT DocumentId).
    /// Column naming convention: ..._DocumentId
    /// </summary>
    DocumentFk,

    /// <summary>
    /// An Int32 foreign key to dms.Descriptor.DescriptorId.
    /// The natural-key resolver returns this compact key together with the owning Int64 DocumentId.
    /// Column naming convention: ..._DescriptorId
    /// </summary>
    DescriptorFk,

    /// <summary>
    /// Array order value for the current collection level.
    /// Ordinal is required to preserve array ordering during reconstitution.
    /// </summary>
    Ordinal,

    /// <summary>
    /// A scope-locator column that identifies the owning parent scope (e.g. the root DocumentId for top-level
    /// collections, or ParentCollectionItemId for nested collections). These columns are not necessarily part of
    /// the table primary key.
    /// </summary>
    ParentKeyPart,

    /// <summary>
    /// Server-stamped bigint column that mirrors <c>dms.Document.ContentVersion</c> onto the concrete root
    /// resource table (and onto <c>dms.Descriptor</c>). Maintained by stamping triggers or explicit
    /// representation restamping from the document's allocated sequence value. Not client-writable;
    /// write planning excludes it from <c>TableWritePlan.ColumnBindings</c>. SourceJsonPath and TargetResource
    /// are null. See <c>change-queries.md</c> §"Concrete-resource version mirror and authoritative timestamp".
    /// </summary>
    MirroredContentVersion,

    /// <summary>
    /// Authoritative server-stamped UTC timestamp on the concrete root resource table (and on
    /// <c>dms.Descriptor</c>). Generated on the owner in the same transaction as the document version.
    /// Not client-writable; SourceJsonPath and TargetResource are null. See <c>change-queries.md</c>
    /// §"Concrete-resource version mirror and authoritative timestamp".
    /// </summary>
    AuthoritativeContentLastModifiedAt,

    /// <summary>
    /// Creation time of the current resource lifetime, on the concrete root resource table (and on
    /// <c>dms.Descriptor</c>). Set on insert, by the write path when the API creates the document and
    /// otherwise by the owner's stamping trigger, from the same timestamp as the initial
    /// <c>AuthoritativeContentLastModifiedAt</c>, and preserved by every later write.
    /// Not client-writable; excluded from reconstitution and from representation diffs.
    /// SourceJsonPath and TargetResource are null. See <c>update-tracking.md</c> §"Creation time".
    /// </summary>
    AuthoritativeContentCreatedAt
}

/// <summary>
/// Abstract scalar kinds supported by DMS relational mapping. These map to engine-specific SQL types.
/// </summary>
public enum ScalarKind
{
    String,
    Int32,
    Int64,
    Decimal,
    Boolean,
    Date,
    DateTime,
    Time,
    Int16
}

/// <summary>
/// The relational scalar type, including constraints that affect DDL and parameter binding.
/// SQL Server collation is intentionally not part of this scalar type because it is a column-role
/// contract, not a property of every string scalar.
/// </summary>
public sealed record RelationalScalarType(
    ScalarKind Kind,
    int? MaxLength = null,
    (int Precision, int Scale)? Decimal = null
);
```

#### Scalar type mapping (dialect defaults)

These mappings are a determinism contract for both:
- the DDL generation utility (DDL emitted/provisioned), and
- the runtime plan compiler (parameter types, casts, and view definitions).

Rules:
- A JSON-schema `type: "string"` may omit `maxLength` **only** for the MetaEd-valid omission cases below; any other missing `maxLength` is a schema compilation error.
- Distinguish JSON-schema `"string"` from `ScalarKind.String`: only non-descriptor, non-formatted string scalars with `maxLength` map to `ScalarKind.String`.
  - Descriptor URI strings are still JSON-schema strings but are never stored as strings; they are stored as `..._DescriptorId` FKs.
  - Allowed omission cases (canonical JSON path examples):
    - Format-based date/time strings: `type: "string", format: "date" | "date-time" | "time"` map to `ScalarKind.Date/DateTime/Time` (e.g., `$.birthDate`, `$.lastModifiedDateTime`, `$.sessionBeginTime`).
    - MetaEd `duration`/`enumeration` properties: emitted as plain `type: "string"` with no `format`/`maxLength`, allowed to map to `ScalarKind.String` with `MaxLength = null` (e.g., `$.eventDuration`, `$.deliveryMethodType`).
    - Descriptor URI strings, including descriptor collections and descriptor identity parts inside scalar references, are not stored as strings (e.g., `$.gradeLevelDescriptor`, `$.programDescriptors[*]`, `$.courseOfferingReference.termDescriptor`).
- `ScalarKind.Decimal` requires a matching entry in `decimalPropertyValidationInfos` (`totalDigits`, `decimalPlaces`); missing info is a schema compilation error.
- `ScalarKind.DateTime` uses SQL Server `datetime2(7)` (no timezone) to align with Ed-Fi ODS SQL Server conventions; any incoming offsets are normalized to a UTC instant at write time.
- The SQL Server string entries below are base types only. Column-role metadata
  (`DbColumnModel.UsesSqlServerIdentityCollation`) makes generated string columns that store or copy
  identity values emit `COLLATE SQL_Latin1_General_CP1_CI_AS` after the base `nvarchar(...)` type. This covers canonical
  natural-key string columns, flattened `RefKey` string copies, abstract-identity string columns,
  descriptor component/history string columns, tracked-change old/new string identity copies, and local
  string identity members used by child or extension collection uniqueness. Ordinary non-identity
  scalar payload strings inherit the database default unless another explicit contract applies.
  The SQL Server computed descriptor `Uri` inherits the collation of its `Namespace` and `CodeValue`
  components; compact descriptor copies are `Int32`, not string columns.

| `ScalarKind` | ApiSchema JSON schema source | PostgreSQL type | SQL Server base type |
| --- | --- | --- | --- |
| `String` | `type: "string"` (no `format`, `maxLength` required for scalar columns) | `varchar(n)` | `nvarchar(n)` |
| `Int32` | `type: "integer"`; compact descriptor FK bindings | `integer` | `int` |
| `Int64` | (not typical in Ed-Fi, reserved) | `bigint` | `bigint` |
| `Decimal` | `type: "number"` + `decimalPropertyValidationInfos` | `numeric(p,s)` | `decimal(p,s)` |
| `Boolean` | `type: "boolean"` | `boolean` | `bit` |
| `Date` | `type: "string", format: "date"` | `date` | `date` |
| `DateTime` | `type: "string", format: "date-time"` | `timestamp with time zone` | `datetime2(7)` |
| `Time` | `type: "string", format: "time"` | `time` | `time(7)` |
| `Int16` | none (model-only payload columns, e.g. abstract-identity `ResourceKeyId`) | `smallint` | `smallint` |

### 7.2 JSON path compilation (avoid parsing JSONPath per value)

ApiSchema JSONPath strings used by DMS are structurally simple:

- property navigation (e.g. `$.nameOfInstitution`)
- array wildcard selection (e.g. `$.addresses[*].streetNumberName`)

For flatten/reconstitution we should treat JSONPath as a **restricted DSL**, compile it once, and avoid calling a general JSONPath engine for each value.

Rules for the compiled path representation:
- The canonical form is **absolute** (starts with `$`) to match ApiSchema content.
- `[*]` indicates “for each element”; the *table* determines the element context (via `JsonScope`), so per-column access can be compiled to a relative path at plan compile time.

```csharp
/// <summary>
/// A restricted JSON path segment used by the relational mapper.
/// Only property navigation and the "any array element" wildcard are required.
/// </summary>
public abstract record JsonPathSegment
{
    public sealed record Property(string Name) : JsonPathSegment;
    public sealed record AnyArrayElement : JsonPathSegment; // [*]
}

/// <summary>
/// A compiled representation of a JSON path used for:
/// - describing the scope (the JSON object/element represented by a table row)
/// - describing the source or destination location for a scalar/reference/descriptor value
///
/// Invariants:
/// - Canonical always starts with "$"
/// - Segments are normalized (no bracket quoting, no numeric indices)
/// </summary>
public readonly record struct JsonPathExpression(
    string Canonical,                  // canonical/normalized string form (no numeric indices)
    IReadOnlyList<JsonPathSegment> Segments
);
```

### 7.3 Relational resource model

The shape model is the output of the “derive from ApiSchema” step. It is:
- **resource-specific** (one per resource type)
- **fully explicit** (tables/columns/keys enumerated)
- **SQL-free** (no SQL strings inside; physical identifiers may be dialect-shortened)

```csharp
/// <summary>
/// Fully derived relational mapping for a single API resource type.
/// This is the canonical shape model used by:
/// - runtime plan compilation (SQL generation + bindings)
/// - runtime validation helpers (e.g. expected descriptor resource type)
/// </summary>
/// <param name="Resource">Logical resource identity (ApiSchema project/resource).</param>
/// <param name="PhysicalSchema">Physical DB schema where resource tables live (e.g. "edfi").</param>
/// <param name="Root">The root table model (one row per document; key includes DocumentId).</param>
/// <param name="TablesInDependencyOrder">
/// Tables ordered in dependency order (root first, then child tables, then nested child tables).
/// This order is used to emit SELECT result sets and to reconstitute efficiently without N+1 queries.
/// It is also used for writes (root first, then child tables in depth-first order).
/// </param>
/// <param name="DocumentReferenceBindings">
/// The set of document-reference bindings derived from documentPathsMapping.referenceJsonPaths.
/// Each binding declares: which JSON reference object it came from, which table stores the FK and reference-identity binding columns (which may be stored or <c>UnifiedAlias</c>), and how to populate/reconstitute the reference object from local columns.
/// </param>
/// <param name="DescriptorEdgeSources">
/// The set of descriptor-reference sources derived from documentPathsMapping (descriptor paths).
/// Each source declares: which JSON descriptor string path it came from, which table stores the FK, and which descriptor resource type is expected.
/// </param>
public sealed record RelationalResourceModel(
    QualifiedResourceName Resource,
    DbSchemaName PhysicalSchema,
    DbTableModel Root,
    IReadOnlyList<DbTableModel> TablesInDependencyOrder,
    IReadOnlyList<DocumentReferenceBinding> DocumentReferenceBindings,
    IReadOnlyList<DescriptorEdgeSource> DescriptorEdgeSources
);

/// <summary>
/// Shape model for a single relational table (root or child).
/// </summary>
/// <param name="Table">Physical table name.</param>
/// <param name="JsonScope">
/// The JSON scope represented by a single row:
/// - Root: "$"
/// - Child collection: "$.addresses[*]"
/// - Nested collection: "$.addresses[*].periods[*]"
/// The parent table is the table whose JsonScope is the longest proper prefix scope of this scope.
/// </param>
/// <param name="Key">
/// The primary key for the table.
/// Recommended scheme:
/// - Root: (DocumentId)
/// - Collection: (CollectionItemId)
/// - Collection/common-type extension scope: the owning base row identity
/// Parent-scope locator columns and Ordinal remain regular columns with UNIQUE constraints rather than forming the PK.
/// </param>
/// <param name="Columns">
/// All columns in the table, including:
/// - key columns (DocumentId or CollectionItemId)
/// - parent-scope locator columns
/// - Ordinal
/// - scalar columns (typed)
/// - document reference FK columns (..._DocumentId)
/// - descriptor FK columns (..._DescriptorId)
/// - key-unification canonical storage columns and synthetic presence-flag columns (when present)
/// Column order is significant: plan compilation uses it to define parameter ordering and row buffers.
/// </param>
/// <param name="Constraints">
/// Logical constraints derived from ApiSchema, used by DDL generation and for diagnostics:
/// - unique constraints (identityJsonPaths, arrayUniquenessConstraints)
/// - foreign keys (resource refs, descriptor refs, parent-child joins)
/// </param>
/// <param name="KeyUnificationClasses">
/// Per-table key-unification inventory used to compute canonical storage values during flattening and to map binding columns to storage columns.
/// Empty when no applied equality constraints exist for this table.
/// </param>
public sealed record DbTableModel(
    DbTableName Table,
    JsonPathExpression JsonScope,                 // "$" for root, "$.addresses[*]" for child, etc.
    TableKey Key,
    IReadOnlyList<DbColumnModel> Columns,
    IReadOnlyList<TableConstraint> Constraints,
    IReadOnlyList<KeyUnificationClass> KeyUnificationClasses
);

/// <summary>
/// A per-table inventory entry describing how equality-constrained member endpoints unify into a single canonical storage column.
/// </summary>
public sealed record KeyUnificationClass(
    DbColumnName CanonicalColumn,
    IReadOnlyList<DbColumnName> MemberPathColumns
);

/// <summary>
/// A primary key description. Key column kinds should be:
/// - Regular-resource root: a single ParentKeyPart column holding Int64 DocumentId
/// - Shared descriptor root: an independently generated Int32 DescriptorId; DocumentId is a unique FK/locator
/// - Collection: a single internal collection-row identity column
/// </summary>
public sealed record TableKey(IReadOnlyList<DbKeyColumn> Columns);

/// <summary>
/// A single key column. The ColumnKind describes its semantic meaning.
/// </summary>
public sealed record DbKeyColumn(DbColumnName ColumnName, ColumnKind Kind);

/// <summary>
/// Storage/writable semantics for a column.
/// Under key unification, API-bound binding columns can be stored (writable) or generated <c>UnifiedAlias</c> columns (read-only).
/// </summary>
public abstract record ColumnStorage
{
    public sealed record Stored : ColumnStorage;
    public sealed record UnifiedAlias(DbColumnName CanonicalColumn, DbColumnName? PresenceColumn) : ColumnStorage;
}

/// <summary>
/// A table column description used for both DDL and runtime binding.
/// </summary>
/// <param name="ColumnName">Physical column name.</param>
/// <param name="Kind">Semantic kind (Scalar, CollectionKey, DocumentFk, DescriptorFk, Ordinal, ParentKeyPart, MirroredContentVersion, AuthoritativeContentLastModifiedAt, AuthoritativeContentCreatedAt).</param>
/// <param name="ScalarType">Scalar type definition for Kind=Scalar; otherwise null.</param>
/// <param name="IsNullable">Whether the column can be null (DDL + parameter binding).</param>
/// <param name="SourceJsonPath">
/// The absolute JSON path to the value in the API document.
/// For columns in a collection table, this path is still absolute (e.g. "$.addresses[*].streetNumberName").
/// Plan compilation will turn this into a relative accessor for the per-row scope to avoid wildcard evaluation per value.
/// </param>
/// <param name="TargetResource">
/// For Kind=DocumentFk: the referenced resource type.
/// For Kind=DescriptorFk: the descriptor resource type (used to validate descriptor URI + ResourceKeyId resolution).
/// Null for scalar/ordinal/parent-key columns.
/// </param>
/// <param name="Storage">
/// Storage/writable semantics for this column. See: key-unification.md.
/// </param>
/// <param name="UsesSqlServerIdentityCollation">
/// True only for generated SQL Server string columns that store or copy identity values. When true,
/// DDL generation appends <c>COLLATE SQL_Latin1_General_CP1_CI_AS</c> to the base <c>nvarchar(...)</c>
/// type. Ordinary non-identity string payload columns leave this false and inherit the database
/// default collation unless another explicit contract applies.
/// </param>
public sealed record DbColumnModel(
    DbColumnName ColumnName,
    ColumnKind Kind,
    RelationalScalarType? ScalarType,
    bool IsNullable,
    JsonPathExpression? SourceJsonPath,            // null for derived columns (CollectionKey/ParentKey/Ordinal/MirroredContentVersion/AuthoritativeContentLastModifiedAt/AuthoritativeContentCreatedAt)
    QualifiedResourceName? TargetResource,         // for DocumentFk / DescriptorFk
    ColumnStorage Storage,
    bool UsesSqlServerIdentityCollation = false
);

/// <summary>
/// Logical constraints that map to physical database constraints.
/// Names are deterministic so that constraint-violation errors can be mapped back to API concepts.
/// </summary>
public abstract record TableConstraint
{
    public sealed record Unique(string Name, IReadOnlyList<DbColumnName> Columns) : TableConstraint;
    public sealed record ForeignKey(
        string Name,
        IReadOnlyList<DbColumnName> Columns,
        DbTableName TargetTable,
        IReadOnlyList<DbColumnName> TargetColumns
    ) : TableConstraint;
}

/// <summary>
/// Declares how a document reference object is stored and reconstituted.
/// </summary>
/// <param name="ReferenceObjectPath">
/// Path to the reference object itself in the JSON document (not to the individual identity fields).
/// Examples: "$.schoolReference", "$.students[*].studentReference".
/// This path is used to:
/// - locate the correct table scope (root vs a child table)
/// - reconstitute the nested reference object at the right location
/// </param>
/// <param name="Table">The table where the FK column is stored (root or child).</param>
/// <param name="FkColumn">The FK column holding the referenced DocumentId.</param>
/// <param name="TargetResource">The referenced resource type (project + resource).</param>
/// <param name="IdentityBindings">
/// The ordered identity field bindings derived from ApiSchema documentPathsMapping.referenceJsonPaths.
/// These bindings are used for:
/// - query compilation for reference-identity query fields (local predicates)
/// - read-time reference reconstitution from local binding columns
/// - write planning and FK derivation: binding columns may be stored or <c>UnifiedAlias</c>; writes and composite FKs target storage columns via <c>DbColumnModel.Storage</c>
/// Duplicate <c>ReferenceJsonPath</c> values are allowed only within one <c>DocumentReferenceBinding</c> when a
/// flattened reference field fans out to multiple upstream identity bindings. Consumers that materialize logical JSON
/// fields must group such duplicates by <c>ReferenceJsonPath</c>.
/// </param>
/// <param name="IsIdentityComponent">
/// True when this reference contributes to the parent document's identity (the referenced identity values are part of the parent's <c>identityJsonPaths</c>).
/// </param>
public sealed record DocumentReferenceBinding(
    bool IsIdentityComponent,
    JsonPathExpression ReferenceObjectPath,        // e.g. "$.schoolReference" or "$.students[*].studentReference"
    DbTableName Table,
    DbColumnName FkColumn,                         // e.g. "School_DocumentId"
    QualifiedResourceName TargetResource,
    IReadOnlyList<ReferenceIdentityBinding> IdentityBindings
);

/// <summary>
/// Maps one identity field inside the reference object to a physical column on the referencing table.
/// </summary>
/// <param name="ReferenceJsonPath">Absolute path to the identity field inside the reference object in the referencing document.</param>
/// <param name="Column">Binding column holding the identity value (may be <c>UnifiedAlias</c> under key unification).</param>
public sealed record ReferenceIdentityBinding(
    JsonPathExpression ReferenceJsonPath,
    DbColumnName Column
);

/// <summary>
/// Declares how a descriptor string (URI) is stored and later reconstituted.
/// </summary>
/// <param name="DescriptorValuePath">Absolute path to the descriptor URI string in the JSON document.</param>
/// <param name="Table">The table where the FK column is stored (root or child).</param>
/// <param name="FkColumn">
/// Binding column holding int DescriptorId. Under key unification this may be a generated <c>UnifiedAlias</c>; writes and descriptor FK constraints target the storage column via <c>DbColumnModel.Storage</c>.
/// </param>
/// <param name="DescriptorResource">
/// The descriptor resource type expected at this path (e.g. ("EdFi","GradeLevelDescriptor")).
/// This is used for:
/// - write-time validation (descriptor URI + ResourceKeyId must resolve through dms.Descriptor)
/// - query-time resolution (descriptor URI → int DescriptorId through the natural-key resolver)
/// </param>
/// <param name="IsIdentityComponent">
/// True when this descriptor value participates in the parent document's identity (the descriptor URI is part of the parent's <c>identityJsonPaths</c>).
/// Used when reconstructing whole-URI identity values from compact storage.
/// </param>
public sealed record DescriptorEdgeSource(
    bool IsIdentityComponent,
    JsonPathExpression DescriptorValuePath,        // path of the string descriptor URI in JSON
    DbTableName Table,
    DbColumnName FkColumn,                         // ..._DescriptorId
    QualifiedResourceName DescriptorResource        // e.g. ("EdFi","GradeLevelDescriptor")
);
```

Notes:
- `DocumentReferenceBinding.IdentityBindings` is derived from existing `documentPathsMapping.referenceJsonPaths`.
- Repeated `ReferenceIdentityBinding.ReferenceJsonPath` values are allowed only within one
  `DocumentReferenceBinding` and represent one flattened reference field mapped to multiple local columns.

### 7.4 Write and read plans (plan layer)

The plan layer is compiled from the shape model + SQL dialect + runtime conventions.

Plans contain:
- SQL strings (parameterized)
- binding rules (column order, batching limits, expected keyset shape)
- *no* per-resource code; only metadata + generic executors

#### SQL text canonicalization (required)

All SQL strings emitted into compiled plans (runtime caches and/or AOT mapping packs) MUST be **byte-for-byte stable** for a fixed `(EffectiveSchemaHash, dialect, relational mapping version)`:

- **Whitespace/formatting**: use `\n` line endings, stable indentation, no trailing whitespace, and stable keyword casing per dialect.
- **Clause ordering**: emit stable select-list order, stable join order, stable predicate order, and stable `IN (...)`/TVP/array patterns for the same logical query.
- **Alias naming**: generate stable table/column aliases deterministically from the plan/model (no randomized suffixes).
- **Parameter naming**: generate parameter names deterministically from the binding model (no GUIDs, no hash-map iteration order). When duplicates are possible, use a deterministic de-duplication scheme.

Implementation guidance:
- Use a single dialect-specific SQL writer/formatter shared by both:
  - the DDL generator (`ddl-generation.md`), and
  - the plan compiler (this document),
  so canonicalization rules cannot drift between “schema provisioning SQL” and “runtime/pack SQL”.
- Tests and manifests should compare **normalized SQL** (or stable hashes of normalized SQL), never “pretty printed” variants.

This is required to support golden-file tests for compiled SQL, stable AOT pack output, and reliable diagnostics.

```csharp
/// <summary>
/// Compiled write plan for a single resource type.
/// Used by POST and PUT to perform inserts/updates with merge-semantics for collections.
/// </summary>
public sealed record ResourceWritePlan(
    RelationalResourceModel Model,
    IReadOnlyList<TableWritePlan> TablePlansInDependencyOrder
);

/// <summary>
/// Compiled write plan for one table.
/// </summary>
/// <param name="TableModel">The shape model for the table.</param>
/// <param name="InsertSql">Parameterized insert SQL (multi-row insert is handled by IBulkInserter).</param>
/// <param name="UpdateSql">Optional update SQL for in-place row updates on root and non-root 1:1 scopes.</param>
/// <param name="DeleteByParentSql">Delete SQL used when a separate-table 1:1 scope is <c>VisibleAbsent</c>. Collection-row deletes are driven by the merge executor using stable row identities.</param>
/// <param name="CollectionMergePlan">
/// Optional binding-index-first merge metadata for persisted collection tables. Null for root and non-collection 1:1 scopes.
/// </param>
/// <param name="CollectionKeyPreallocationPlan">
/// Optional table-local metadata that binds reserved <c>CollectionItemId</c> values into <c>ColumnBindings</c> before insert DML executes.
/// </param>
/// <param name="BulkInsertBatching">
/// Deterministic bulk-insert batching metadata for this table plan.
/// </param>
/// <param name="ColumnBindings">
/// The ordered list of columns and their write-time value sources, including the authoritative parameter name for each binding.
/// </param>
/// <param name="KeyUnificationPlans">
/// Per-table inventory used to populate canonical storage columns and synthetic presence flags during row materialization.
/// Empty when <c>DbTableModel.KeyUnificationClasses</c> is empty.
/// </param>
public sealed record TableWritePlan(
    DbTableModel TableModel,
    string InsertSql,
    string? UpdateSql,
    string? DeleteByParentSql,
    CollectionMergePlan? CollectionMergePlan,
    CollectionKeyPreallocationPlan? CollectionKeyPreallocationPlan,
    BulkInsertBatchingInfo BulkInsertBatching,
    IReadOnlyList<WriteColumnBinding> ColumnBindings,
    IReadOnlyList<KeyUnificationWritePlan> KeyUnificationPlans
);

/// <summary>
/// Binding-index-first compiled merge metadata for one collection table.
/// </summary>
/// <param name="SemanticIdentityBindings">
/// Relative-path-to-binding-index entries used to compute the semantic collection identity from <c>TableWritePlan.ColumnBindings</c>.
/// </param>
/// <param name="StableRowIdentityBindingIndex">
/// Binding index for the stable persisted row identity (for example <c>CollectionItemId</c>).
/// </param>
/// <param name="UpdateByStableRowIdentitySql">
/// Parameterized SQL that updates one matched row in place by stable row identity.
/// </param>
/// <param name="DeleteByStableRowIdentitySql">
/// Parameterized SQL that deletes one omitted visible row by stable row identity.
/// </param>
/// <param name="OrdinalBindingIndex">
/// Binding index for the authoritative persisted ordering column.
/// </param>
/// <param name="CompareBindingIndexesInOrder">
/// Binding indexes used to project hydrated current rows into deterministic compare/no-op order.
/// </param>
public sealed record CollectionMergePlan(
    IReadOnlyList<CollectionMergeSemanticIdentityBinding> SemanticIdentityBindings,
    int StableRowIdentityBindingIndex,
    string UpdateByStableRowIdentitySql,
    string DeleteByStableRowIdentitySql,
    int OrdinalBindingIndex,
    IReadOnlyList<int> CompareBindingIndexesInOrder
);

/// <summary>
/// Maps one semantic-identity JSON path to the authoritative write binding that carries its value.
/// </summary>
public sealed record CollectionMergeSemanticIdentityBinding(
    JsonPathExpression RelativePath,
    int BindingIndex
);

/// <summary>
/// Table-local metadata for reserving and binding new stable collection-row identities before insert DML.
/// </summary>
public sealed record CollectionKeyPreallocationPlan(DbColumnName ColumnName, int BindingIndex);

/// <summary>
/// Binds a physical column to a write-time value source.
/// </summary>
/// <param name="Column">The column model being written.</param>
/// <param name="Source">Where the value comes from (preallocated collection id, parent scope, ordinal, scalar json value, reference resolution, ...).</param>
/// <param name="ParameterName">
/// The authoritative bare SQL parameter name used by the plan's SQL (without the <c>@</c> prefix).
/// Runtime binds by this name and never infers bindings by parsing SQL text.
/// </param>
public sealed record WriteColumnBinding(DbColumnModel Column, WriteValueSource Source, string ParameterName);

/// <summary>
/// Deterministic batching metadata used to chunk bulk insert commands.
/// </summary>
public sealed record BulkInsertBatchingInfo(
    int MaxRowsPerBatch,
    int ParametersPerRow,
    int MaxParametersPerCommand
);

/// <summary>
/// The source for a write-time column value.
/// Note: the plan compiler is free to further compile these into delegates for maximum performance.
/// </summary>
public abstract record WriteValueSource
{
    /// <summary>
    /// The root DocumentId for the resource being written.
    /// </summary>
    public sealed record DocumentId() : WriteValueSource;

    /// <summary>
    /// The column value is produced by a table-local precompute step (e.g., preallocated CollectionItemId or
    /// key-unification canonical coalescing).
    /// </summary>
    public sealed record Precomputed() : WriteValueSource;

    /// <summary>
    /// One component of the parent scope locator written to this row.
    /// For collection tables this is the root DocumentId for top-level collections or the ParentCollectionItemId for nested collections.
    /// </summary>
    public sealed record ParentKeyPart(int Index) : WriteValueSource;

    /// <summary>
    /// The ordinal of the current array element at this table’s JsonScope.
    /// </summary>
    public sealed record Ordinal() : WriteValueSource;

    /// <summary>
    /// A scalar value read from JSON, relative to the table scope node.
    /// The compiled plan should prefer relative paths here to avoid wildcard evaluation.
    /// </summary>
    public sealed record Scalar(JsonPathExpression RelativePath, RelationalScalarType Type) : WriteValueSource;

    /// <summary>
    /// A document reference FK value.
    ///
    /// With the concrete-path approach (section 5.2.1), Core emits the reference identity with concrete JSON location.
    /// The backend uses a per-request index keyed by:
    /// - binding inventory index (wildcard path resolved via `ResourceWritePlan.Model.DocumentReferenceBindings[bindingIndex]`)
    /// - the current row's OrdinalPath (array indices from root to the current scope)
    /// to return the referenced DocumentId without per-row database lookup.
    /// </summary>
    public sealed record DocumentReference(int BindingIndex) : WriteValueSource;

    /// <summary>
    /// A descriptor FK value resolved from descriptor metadata + a scope-relative path.
    /// </summary>
    public sealed record DescriptorReference(
        QualifiedResourceName DescriptorResource,
        JsonPathExpression RelativePath,
        JsonPathExpression? DescriptorValuePath = null
    )
        : WriteValueSource;
}

/// <summary>
/// A per-table plan for computing a key-unification class’s canonical storage value (and any synthetic presence flags) during row materialization.
/// </summary>
public sealed record KeyUnificationWritePlan(
    DbColumnName CanonicalColumn,
    int CanonicalBindingIndex,
    IReadOnlyList<KeyUnificationMemberWritePlan> MembersInOrder
);

/// <summary>
/// Member source metadata for a key-unification class.
/// </summary>
/// <param name="MemberPathColumn">The member-path binding column.</param>
/// <param name="RelativePath">Member value path relative to the table scope.</param>
/// <param name="PresenceColumn">
/// Optional presence gate column used to preserve absent-versus-null semantics.
/// </param>
/// <param name="PresenceBindingIndex">
/// Optional binding index in <see cref="TableWritePlan.ColumnBindings" /> for the presence column.
/// </param>
/// <param name="PresenceIsSynthetic">Indicates whether the presence column is synthetic.</param>
public abstract record KeyUnificationMemberWritePlan(
    DbColumnName MemberPathColumn,
    JsonPathExpression RelativePath,
    DbColumnName? PresenceColumn,
    int? PresenceBindingIndex,
    bool PresenceIsSynthetic
)
{
    /// <summary>
    /// Scalar member source metadata.
    /// </summary>
    /// <param name="MemberPathColumn">The member-path binding column.</param>
    /// <param name="RelativePath">Member value path relative to the table scope.</param>
    /// <param name="ScalarType">Scalar metadata for the member value extraction.</param>
    /// <param name="PresenceColumn">
    /// Optional presence gate column used to preserve absent-versus-null semantics.
    /// </param>
    /// <param name="PresenceBindingIndex">
    /// Optional binding index in <see cref="TableWritePlan.ColumnBindings" /> for the presence column.
    /// </param>
    /// <param name="PresenceIsSynthetic">Indicates whether the presence column is synthetic.</param>
    public sealed record ScalarMember(
        DbColumnName MemberPathColumn,
        JsonPathExpression RelativePath,
        RelationalScalarType ScalarType,
        DbColumnName? PresenceColumn,
        int? PresenceBindingIndex,
        bool PresenceIsSynthetic
    )
        : KeyUnificationMemberWritePlan(
            MemberPathColumn,
            RelativePath,
            PresenceColumn,
            PresenceBindingIndex,
            PresenceIsSynthetic
        );

    /// <summary>
    /// Descriptor member source metadata.
    /// </summary>
    /// <param name="MemberPathColumn">The member-path binding column.</param>
    /// <param name="RelativePath">Member value path relative to the table scope.</param>
    /// <param name="DescriptorResource">Descriptor resource expected at the member path.</param>
    /// <param name="PresenceColumn">
    /// Optional presence gate column used to preserve absent-versus-null semantics.
    /// </param>
    /// <param name="PresenceBindingIndex">
    /// Optional binding index in <see cref="TableWritePlan.ColumnBindings" /> for the presence column.
    /// </param>
    /// <param name="PresenceIsSynthetic">Indicates whether the presence column is synthetic.</param>
    public sealed record DescriptorMember(
        DbColumnName MemberPathColumn,
        JsonPathExpression RelativePath,
        QualifiedResourceName DescriptorResource,
        DbColumnName? PresenceColumn,
        int? PresenceBindingIndex,
        bool PresenceIsSynthetic
    )
        : KeyUnificationMemberWritePlan(
            MemberPathColumn,
            RelativePath,
            PresenceColumn,
            PresenceBindingIndex,
            PresenceIsSynthetic
        );
}

/// <summary>
/// Compiled read/reconstitution plan for a single resource type.
/// </summary>
public sealed record ResourceReadPlan(
    RelationalResourceModel Model,
    KeysetTableContract KeysetTable,
    IReadOnlyList<TableReadPlan> TablePlansInDependencyOrder
);

/// <summary>
/// Compiled hydration SQL for a single table, in both hydration shapes.
/// </summary>
/// <param name="SelectByKeysetSql">
/// A SELECT statement that returns all rows needed for the page, by joining to the page keyset relation
/// (KeysetTableContract.Table), which has a BIGINT column named "DocumentId".
/// The reconstituter is responsible for selecting the page keyset before running table SELECTs: on PostgreSQL
/// by setting the transaction-local carrier or binding the bigint[] parameter, on SQL Server by filling #page.
/// </param>
/// <param name="SelectBySingleDocumentSql">
/// A SELECT statement that returns the rows for one document by filtering on the document id directly,
/// materializing no keyset. Populated for dialects that support single-document hydration.
/// </param>
public sealed record TableReadPlan(
    DbTableModel TableModel,
    string SelectByKeysetSql,           // joins the page keyset relation (BIGINT `DocumentId` column)
    string? SelectBySingleDocumentSql   // expects a BIGINT `@DocumentId` parameter, no keyset
);

/// <summary>
/// Page keyset contract consumed by hydration SQL. The relation is per dialect: PostgreSQL uses
/// SqlRelationRef.PgsqlPageKeyset (carrier setting dms.page_keyset, bigint[] parameter page_document_ids);
/// SQL Server uses SqlRelationRef.TempTable ("#page"). SQL Server candidate metadata builds its own
/// JSON-variable relation per command.
/// </summary>
public sealed record KeysetTableContract(
    SqlRelationRef Table,
    DbColumnName DocumentIdColumnName
);
```

#### Key unification (required)

When `DbTableModel.KeyUnificationClasses` is non-empty:

- `TableWritePlan.ColumnBindings` (and emitted `INSERT`/`UPDATE` column lists) MUST include only stored/writable columns. Any column whose `DbColumnModel.Storage` is `UnifiedAlias(...)` MUST be excluded. Columns whose `Kind` is `MirroredContentVersion`, `AuthoritativeContentLastModifiedAt` or `AuthoritativeContentCreatedAt` MUST also be excluded from the bindings and from every `UPDATE` — they are server-stamped by the resource's `*_Stamp` trigger, never from a client-supplied value. The root `INSERT` names the three columns after the bound ones and sets them from the stamp the write path allocates for a create (see [update-tracking.md](update-tracking.md) §"Stamp updates").
- Canonical storage columns and synthetic `..._Present` presence-flag columns MUST be bound as `WriteValueSource.Precomputed`.
- `TableWritePlan.KeyUnificationPlans` MUST be emitted for every `KeyUnificationClass` to compute canonical values and synthetic presence flags during row materialization.
- Fail fast: the plan compiler MUST reject any plan that attempts to write a `UnifiedAlias` column, or that leaves a `Precomputed` binding without exactly one corresponding `KeyUnificationWritePlan`.

### 7.5 Reference reconstitution (local columns)

Reference objects are reconstituted from reference-identity binding columns on the referencing tables. Under key unification, these binding columns may be stored or generated `UnifiedAlias` columns; reconstitution reads binding columns to preserve per-site presence semantics.

The plan compiler uses `RelationalResourceModel.DocumentReferenceBindings` to:
- identify the JSON reference object location, and
- write identity fields from the bound physical columns (`ReferenceIdentityBinding.Column`),
without joining to referenced resource tables.

When one `DocumentReferenceBinding` contains duplicate `ReferenceIdentityBinding.ReferenceJsonPath` values, read
projection MUST treat them as one logical reference field:
- group the duplicated bindings by `ReferenceJsonPath` after storage resolution,
- require the grouped members to converge to one logical projected value, and
- emit one projected field for that path during reconstitution.

Arbitrary duplicate reference-field emission remains invalid.

### 7.6 Execution interfaces (execution layer)

These are the runtime services that use the compiled plans.

```csharp
public interface IRelationalModelCache
{
    RelationalResourceModel GetOrAdd(string effectiveSchemaHash, QualifiedResourceName resource, Func<RelationalResourceModel> build);
}

public interface IResourcePlanProvider
{
    ResourceWritePlan GetWritePlan(string effectiveSchemaHash, QualifiedResourceName resource);
    ResourceReadPlan GetReadPlan(string effectiveSchemaHash, QualifiedResourceName resource);
}

public interface IResourceFlattener
{
    FlattenedWriteSet Flatten(
        ResourceWritePlan plan,
        long documentId,
        System.Text.Json.Nodes.JsonNode document,
        IDocumentReferenceInstanceIndex documentReferences,
        ResolvedReferenceSet resolved);
}

/// <summary>
/// Per-request resolved lookups used during flattening to populate FK columns without per-row DB queries.
/// </summary>
/// <param name="DocumentReferences">
/// Resolves a referenced resource's structural natural-key lookup key to its DocumentId.
/// Derived from natural-key resolution and used for document references. The map owns
/// the memberwise comparer required for DocumentIdentity; callers must not provide a raw dictionary keyed
/// by ReferenceLookupKey.
/// </param>
/// <param name="DescriptorIdByKey">
/// Maps (raw validated whole URI, qualified descriptor type) to int DescriptorId.
/// This flattening convenience map is derived from resolver results carrying both IDs.
/// Keys compare ordinally; case variants are separate keys that resolve to the same DescriptorId.
/// Used to populate descriptor FK columns without per-row database work.
/// </param>
public sealed record ResolvedReferenceSet(
    IResolvedDocumentReferenceMap DocumentReferences,
    IReadOnlyDictionary<DescriptorKey, int> DescriptorIdByKey);

/// <summary>
/// Per-request document-reference lookup map.
/// Implementations own the structural memberwise comparer for reference identities because DocumentIdentity wraps arrays.
/// </summary>
public interface IResolvedDocumentReferenceMap
{
    bool TryGetDocumentId(
        QualifiedResourceName targetResource,
        DocumentIdentity documentIdentity,
        out long documentId);
}

/// <summary>
/// Factory for the resolved document-reference map. This is the only allowed construction path and installs
/// the structural ReferenceLookupKey comparer used by this illustrative map.
/// </summary>
public interface IResolvedDocumentReferenceMapFactory
{
    IResolvedDocumentReferenceMap Create(IEnumerable<ResolvedDocumentReference> references);
}

public sealed record ResolvedDocumentReference(
    QualifiedResourceName TargetResource,
    DocumentIdentity DocumentIdentity,
    long DocumentId);

/// <summary>
/// Internal structural document-reference lookup key used only by IResolvedDocumentReferenceMap implementations.
/// Default equality for this record struct is not authoritative; the backing dictionary must install the resolver's comparer.
/// </summary>
internal readonly record struct ReferenceLookupKey(
    QualifiedResourceName TargetResource,
    DocumentIdentity DocumentIdentity);

/// <summary>
/// Key used for retrieving compact descriptor IDs without per-row database work.
/// Keys the raw validated whole URI with no C# case folding; compare ordinally.
/// </summary>
public readonly record struct DescriptorKey(string Uri, QualifiedResourceName DescriptorResource);

/// <summary>
/// Resolves extracted document-reference instances to referenced DocumentIds for a single write request.
///
/// Key idea:
/// - Core extraction emits each reference instance with a concrete JSONPath including indices.
/// - Backend resolves target resource + DocumentIdentity → DocumentId in bulk once.
/// - This index maps the current row's OrdinalPath to the referenced DocumentId without per-row DB I/O.
///
/// OrdinalPath definition:
/// - The sequence of array indices from the root to the current table scope.
/// - Root scope: empty.
/// - Child scope "$.addresses[*]": [addressOrdinal]
/// - Nested "$.addresses[*].periods[*]": [addressOrdinal, periodOrdinal]
/// </summary>
public interface IDocumentReferenceInstanceIndex
{
    /// <summary>
    /// Returns the referenced DocumentId for the given reference binding at the given ordinal path, or null if the reference
    /// object is not present at that location (optional reference).
    /// </summary>
    long? GetReferencedDocumentId(DocumentReferenceBinding binding, ReadOnlySpan<int> ordinalPath);
}

/// <summary>
/// Default implementation of <see cref="IDocumentReferenceInstanceIndex"/> that builds a fast per-request lookup
/// from Core-extracted reference instances.
///
/// Implementation notes:
/// - This is intentionally independent of any ORM and does not require per-resource CLR types.
/// - Lookups must not allocate in the row materialization hot loop, so this uses:
///   hash(ordinalPath) → small bucket → ordinalPath sequence compare.
/// - Build cost is proportional to the number of references in the input document (not the number of rows written).
/// </summary>
public sealed class DocumentReferenceInstanceIndex : IDocumentReferenceInstanceIndex
{
    private readonly IReadOnlyDictionary<DocumentReferenceBinding, OrdinalPathMap<long>> _mapByBinding;

    private DocumentReferenceInstanceIndex(
        IReadOnlyDictionary<DocumentReferenceBinding, OrdinalPathMap<long>> mapByBinding
    )
    {
        _mapByBinding = mapByBinding;
    }

    public long? GetReferencedDocumentId(DocumentReferenceBinding binding, ReadOnlySpan<int> ordinalPath)
    {
        if (!_mapByBinding.TryGetValue(binding, out var map))
        {
            return null;
        }

        return map.TryGet(ordinalPath, out var documentId) ? documentId : null;
    }

    /// <summary>
    /// Builds the per-request index by combining:
    /// - the resource model bindings (to know which FK columns exist)
    /// - the Core-extracted reference instances (to know which reference occurs at which location)
    /// - the bulk-resolved mapping structural natural-key lookup key → DocumentId (to avoid any DB work here)
    ///
    /// Required Core enhancement:
    /// - each <c>DocumentReference</c> must carry a concrete JSONPath to the reference object instance (including indices),
    ///   e.g. <c>"$.addresses[2].periods[0].calendarReference"</c>.
    /// </summary>
    public static DocumentReferenceInstanceIndex Build(
        IReadOnlyList<DocumentReferenceBinding> bindings,
        EdFi.DataManagementService.Core.External.Model.DocumentReferenceArray[] extractedReferenceArrays,
        IResolvedDocumentReferenceMap resolvedDocumentReferences)
    {
        // Map wildcard reference-object path → binding for fast association.
        // The wildcard path is the DocumentReferenceBinding.ReferenceObjectPath (e.g. "$.addresses[*].periods[*].calendarReference").
        var bindingByPath = bindings.ToDictionary(s => s.ReferenceObjectPath.Canonical, s => s);

        var mapsByBinding = new Dictionary<DocumentReferenceBinding, OrdinalPathMap<long>>();

        foreach (var array in extractedReferenceArrays)
        {
            if (!bindingByPath.TryGetValue(array.arrayPath.Value, out var binding))
            {
                // If this happens, ApiSchema and extraction disagree. Treat as a startup/schema error.
                throw new InvalidOperationException(
                    $"No DocumentReferenceBinding found for extracted path '{array.arrayPath.Value}'."
                );
            }

            if (!mapsByBinding.TryGetValue(binding, out var map))
            {
                map = new OrdinalPathMap<long>();
                mapsByBinding.Add(binding, map);
            }

            foreach (var reference in array.DocumentReferences)
            {
                var ordinalPath = OrdinalPathParser.Parse(reference.Path.Value);
                if (
                    !resolvedDocumentReferences.TryGetDocumentId(
                        binding.TargetResource,
                        reference.DocumentIdentity,
                        out var documentId
                    )
                )
                {
                    throw new InvalidOperationException(
                        $"Document reference at '{reference.Path.Value}' was not resolved."
                    );
                }
                map.Add(ordinalPath, documentId);
            }
        }

        return new(mapsByBinding);
    }

    /// <summary>
    /// A small per-edge-source map from ordinal paths to values that supports allocation-free lookups using ReadOnlySpan.
    /// </summary>
    private sealed class OrdinalPathMap<TValue>
    {
        private readonly Dictionary<int, List<Entry>> _buckets = new();

        public void Add(int[] ordinalPath, TValue value)
        {
            var hash = OrdinalPathHash.Hash(ordinalPath);
            if (!_buckets.TryGetValue(hash, out var bucket))
            {
                bucket = [];
                _buckets.Add(hash, bucket);
            }
            bucket.Add(new Entry(ordinalPath, value));
        }

        public bool TryGet(ReadOnlySpan<int> ordinalPath, out TValue value)
        {
            var hash = OrdinalPathHash.Hash(ordinalPath);
            if (!_buckets.TryGetValue(hash, out var bucket))
            {
                value = default!;
                return false;
            }

            foreach (var entry in bucket)
            {
                if (ordinalPath.SequenceEqual(entry.OrdinalPath))
                {
                    value = entry.Value;
                    return true;
                }
            }

            value = default!;
            return false;
        }

        private readonly record struct Entry(int[] OrdinalPath, TValue Value);
    }

    private static class OrdinalPathHash
    {
        public static int Hash(ReadOnlySpan<int> ordinalPath)
        {
            var hc = new HashCode();
            hc.Add(ordinalPath.Length);
            for (var i = 0; i < ordinalPath.Length; i++)
            {
                hc.Add(ordinalPath[i]);
            }
            return hc.ToHashCode();
        }

        public static int Hash(int[] ordinalPath) => Hash(ordinalPath.AsSpan());
    }

    /// <summary>
    /// Parses a canonical JSONPath that contains numeric indices (e.g. "$.a[2].b[0].c") into an ordinal path [2,0].
    ///
    /// This is used only during index build (once per reference instance), not during the row materialization hot loop.
    /// </summary>
    private static class OrdinalPathParser
    {
        public static int[] Parse(string jsonPathWithIndices)
        {
            // Minimal parser: scan for [digits] segments.
            // Assumes paths have already been canonicalized by Core (JsonHelpers.ConvertPath → JsonPath.Parse → ToString()).
            var ordinals = new List<int>(capacity: 2);

            for (var i = 0; i < jsonPathWithIndices.Length; i++)
            {
                if (jsonPathWithIndices[i] != '[') continue;

                var value = 0;
                var j = i + 1;
                while (j < jsonPathWithIndices.Length && char.IsDigit(jsonPathWithIndices[j]))
                {
                    value = (value * 10) + (jsonPathWithIndices[j] - '0');
                    j++;
                }

                if (j < jsonPathWithIndices.Length && jsonPathWithIndices[j] == ']')
                {
                    ordinals.Add(value);
                    i = j;
                }
            }

            return ordinals.ToArray();
        }
    }
}

public sealed record FlattenedWriteSet(
    DbTableName RootTable,
    RowBuffer RootRow,
    IReadOnlyDictionary<DbTableName, IReadOnlyList<RowBuffer>> ChildRows
);

public sealed record RowBuffer(IReadOnlyList<object?> Values);

public interface IResourceReconstituter
{
    Task<ReconstitutedPage> ReconstituteAsync(ResourceReadPlan plan, PageKeysetSpec keyset, CancellationToken ct);
}

public abstract record PageKeysetSpec
{
    public sealed record Single(long DocumentId) : PageKeysetSpec;

    public sealed record Query(
        string PageDocumentIdSql,
        IReadOnlyDictionary<string, object?> Parameters,
        string? TotalCountSql = null)
        : PageKeysetSpec;
}

public sealed record ReconstitutedDocument(long DocumentId, byte[] Json);

public sealed record ReconstitutedPage(IReadOnlyList<ReconstitutedDocument> Items, long? TotalCount = null);
```

Database-specific execution (dialect + bulk):

```csharp
public interface ISqlDialect
{
    string Parameter(string name);               // "@x"
    string QuoteIdent(string ident);             // "\"Foo\"" or "[Foo]"
    string Paging(string orderBy, int offset, int limit);
}

public interface IBulkInserter
{
    Task InsertAsync(DbConnection connection, DbTransaction tx, DbTableModel table, IReadOnlyList<RowBuffer> rows, CancellationToken ct);
}
```

Dapper is optional:
- use it for `QueryMultiple` and basic row reads if desired
- avoid mapping to per-resource CLR types; materialize into `RowBuffer`/`DbDataReader`-backed structures

### 7.7 Example: Plan compilation and caching (runtime)

This shows how the shape model and plans are compiled and cached for runtime use when DMS is not loading ahead-of-time mapping packs. In AOT mode, the same compilation work is performed by the pack builder and DMS deserializes the resulting models/plans (see [aot-compilation.md](aot-compilation.md)).

```csharp
public sealed class RelationalPlanProvider(
    IRelationalModelCache modelCache,
    ISqlDialect dialect,
    IApiSchemaProvider apiSchemaProvider)
    : IResourcePlanProvider
{
    public ResourceWritePlan GetWritePlan(string effectiveSchemaHash, QualifiedResourceName resource)
    {
        var model = modelCache.GetOrAdd(
            effectiveSchemaHash,
            resource,
            build: () =>
            {
                var resourceSchema = apiSchemaProvider.GetResourceSchema(resource.ProjectName, resource.ResourceName);
                return RelationalResourceModelBuilder.Build(resourceSchema);
            });

        return RelationalPlanCompiler.CompileWritePlan(model, dialect);
    }

    public ResourceReadPlan GetReadPlan(string effectiveSchemaHash, QualifiedResourceName resource)
    {
        var model = modelCache.GetOrAdd(
            effectiveSchemaHash,
            resource,
            build: () =>
            {
                var resourceSchema = apiSchemaProvider.GetResourceSchema(resource.ProjectName, resource.ResourceName);
                return RelationalResourceModelBuilder.Build(resourceSchema);
            });

        return RelationalPlanCompiler.CompileReadPlan(model, dialect, apiSchemaProvider);
    }
}
```

Key points:
- `RelationalResourceModelBuilder.Build(...)` is where `jsonSchemaForInsert` + `documentPathsMapping` + `identityJsonPaths` are turned into explicit tables/columns/keys.
- `RelationalPlanCompiler` is where physical names are quoted, parameter styles are applied, batching limits are chosen, and read/write SQL plans are compiled from the derived model.

### 7.8 Example: POST/PUT execution (flatten + write)

This sketch follows the natural-key write path in [natural-key-resolution.md](natural-key-resolution.md):
reference resolution uses the natural-key resolver, POST upsert existence detection uses the
own-natural-key capture, and the schema equality rules and stored-identity rebind apply on SQL Server.
Descriptor writes use the lowered-URI descriptor probe and the stored-wins descriptor rules in
[transactions-and-concurrency.md](transactions-and-concurrency.md#descriptor-references-_descriptorid).
Assume `EffectiveSchemaHash` comes from the selected database's `dms.EffectiveSchema` fingerprint.
The main branch is for `StorageKind = RelationalTables`; descriptors leave through their separate
handler before own-natural-key probing. Every descriptor binding in either design uses `int DescriptorId`.

```csharp
public async Task UpsertAsync(IUpsertRequest request, CancellationToken ct)
{
    var effectiveSchemaHash = _effectiveSchemaContext.EffectiveSchemaHash;
    var resource = new QualifiedResourceName(request.ResourceInfo.ProjectName.Value, request.ResourceInfo.ResourceName.Value);

    if (_resourceCatalog.GetStorageKind(effectiveSchemaHash, resource) == ResourceStorageKind.SharedDescriptorTable)
    {
        await _descriptorWriteHandler.UpsertAsync(request, ct);
        return;
    }

    // 1) Compile-or-get the write plan for this resource.
    var writePlan = _planProvider.GetWritePlan(effectiveSchemaHash, resource);

    await using var connection = await _dataSource.OpenConnectionAsync(ct);
    await using var tx = await connection.BeginTransactionAsync(ct);

    // 2) Resolve identity (insert vs update) with the compiled own-natural-key probe and obtain DocumentId.
    //    This branch is only for StorageKind=RelationalTables.
    //    (dms.Document writes are not shown here.)
    var documentId = await _documentIdAllocator.GetOrCreateDocumentIdAsync(request, connection, tx, ct);

    // 3) Resolve all FK ids in bulk.
    var resolved = await _referenceResolver.ResolveAsync(request.DocumentInfo, connection, tx, ct);

    // 3b) Build a per-request index that maps (binding + ordinalPath) → referenced DocumentId.
    //     This depends on Core emitting concrete JSON paths (including indices) for reference instances.
    var documentReferences = DocumentReferenceInstanceIndex.Build(
        writePlan.Model.DocumentReferenceBindings,
        request.DocumentInfo.DocumentReferenceArrays,
        resolved.DocumentReferences);

    // 4) Load the current persisted rows needed for auth/reconstitution/merge on update flows.
    var currentState = await _currentDocumentLoader.LoadForWriteAsync(
        writePlan,
        documentId,
        connection,
        tx,
        ct);

    // 4b) Core may provide profile-shaped write input for profile-constrained writes.
    var profileRequest = request.ProfileAppliedWriteRequest;
    var profileContext = profileRequest is null
        ? null
        : _profileWriteContextProjector.Project(
            currentState.StoredJson,
            profileRequest);
    var writableBody = profileRequest?.WritableRequestBody ?? request.EdfiDoc;

    // 5) Extract logical candidates from the writable request body.
    // 6) While extracting, the flattener rejects collection duplicates that only become visible
    //    after storage resolution (no separate validator).
    //    See natural-key-resolution.md#collection-duplicate-detection.
    var candidateSet = _flattener.ExtractCandidates(
        writePlan,
        documentId,
        writableBody,
        documentReferences,
        resolved);

    // 7) Bind candidates against current sibling sets, reserve any needed CollectionItemIds,
    //    and produce the post-merge write set.
    var writeSet = _mergeBinder.Bind(
        writePlan,
        documentId,
        candidateSet,
        currentState,
        profileContext,
        connection,
        tx,
        ct);

    // 8) Rebind identity values equal under the identity comparer to their stored values before
    //    proposed-value authorization/no-op detection (SQL Server; a no-op on PostgreSQL).
    //    Descriptor stored-wins binding happens in the separate descriptor handler.
    //    See natural-key-resolution.md#how-the-write-path-will-preserve-stored-casing-sql-server.
    var proposedWriteSet = _storedIdentityRebinder.Rebind(writePlan, writeSet, currentState);

    // 9) Authorize against stored state plus the rebound proposed state before any DML.
    await _authorizationService.AuthorizeWriteAsync(request, currentState, proposedWriteSet, connection, tx, ct);

    // 10) Apply the guarded no-op fast path using the same rebound rowset the writer would bind.
    if (await _noOpDetector.IsNoOpAsync(writePlan, documentId, currentState, proposedWriteSet, connection, tx, ct))
    {
        await tx.CommitAsync(ct);
        return;
    }

    // 11) Execute root + child table writes in plan order (set-based).
    await _writer.ExecuteAsync(writePlan, documentId, proposedWriteSet, connection, tx, ct);

    // Abstract identity maintenance and update tracking are handled in-transaction by generated database triggers
    // (abstract-identity rows + version stamping; identity propagation via provider-specific full-composite FK actions;
    // SQL Server pruning follows sql-server-pruning.md).

    await tx.CommitAsync(ct);
}
```

Notes:
- `_referenceResolver.ResolveAsync(...)` uses the generated natural-key probes from §5.2.
  Document results retain `bigint DocumentId`; descriptor results carry `int DescriptorId` plus
  owning `bigint DocumentId`.
- The flattener's duplicate check in step 6 is the backend-owned second duplicate boundary from `natural-key-resolution.md`: inside candidate extraction, after reference/descriptor resolution and before merge/no-op/DML, it compares resolved `DocumentId` / `DescriptorId` values and uses the schema-contract-derived comparer for local string identity members, so invalid input is a path-attributed 400 in Core's duplicate-item shape instead of an unmapped unique-constraint failure.
- `_storedIdentityRebinder.Rebind(...)` stands for the identity-stability rebind
  (`RelationalWriteIdentityStability`) that runs on the merged root row before proposed
  authorization, no-op detection and writer DML: root identity columns that differ only under the
  identity comparer take the stored value, and any other difference is a genuine identity change.
  The merge binder applies the same rebind to matched collection rows' semantic-key members.
  Descriptor stored-wins binding belongs to the separate descriptor handler: a probe-matched POST
  and an identity-equal PUT keep the stored components on both engines, and only a different
  identity on PUT is rejected.
- `_writer.ExecuteAsync(...)` uses the compiled `CollectionMergePlan`s, table-local `CollectionKeyPreallocationPlan`s, batched reservations from `dms.CollectionItemIdSequence`, and `IBulkInserter` to avoid N+1 inserts while preserving stable `CollectionItemId`s for matched rows.
- The sketch omits the explicit profile branches: profile-constrained creates consult `RootResourceCreatable`, non-collection scope behavior comes from `RequestScopeStates` / `StoredScopeStates` using `VisiblePresent`, `VisibleAbsent`, and `Hidden`, and collection merges consume `VisibleRequestCollectionItems` / `VisibleStoredCollectionRows` plus `HiddenMemberPaths`.
- For separate-table 1:1 scopes (including document-scope `_ext` tables), execution uses `InsertSql` when the scoped row is newly `VisiblePresent`, `UpdateSql` when it already exists, and `DeleteByParentSql` only when the scope state is `VisibleAbsent`; `Hidden` scopes are preserved, and inlined `VisibleAbsent` scopes clear only their visible compiled bindings.
- Persisted collection tables do not compile or execute `DeleteByParentSql`; they merge via `CollectionMergePlan` stable-row DML and compare-order metadata.

Flattening inner loop sketch (how `TableWritePlan.ColumnBindings` and `TableWritePlan.KeyUnificationPlans` get used):

```csharp
private static RowBuffer MaterializeRow(
    ResourceWritePlan resourcePlan,
    TableWritePlan tablePlan,
    long documentId,
    JsonNode scopeNode,
    IReadOnlyList<long> parentKeyParts, // e.g. [DocumentId] or [ParentCollectionItemId]
    int ordinal,
    ReadOnlySpan<int> ordinalPath, // e.g. [] (root), [2] (child), [2,0] (nested)
    IDocumentReferenceInstanceIndex documentReferences,
    ResolvedReferenceSet resolved)
{
    var values = new object?[tablePlan.ColumnBindings.Count];

    for (var i = 0; i < tablePlan.ColumnBindings.Count; i++)
    {
        values[i] = tablePlan.ColumnBindings[i].Source switch
        {
            WriteValueSource.DocumentId => documentId,
            WriteValueSource.Precomputed => null,
            WriteValueSource.ParentKeyPart(var index) => parentKeyParts[index],
            WriteValueSource.Ordinal => ordinal,
            WriteValueSource.Scalar(var relPath, var type) => JsonValueReader.Read(scopeNode, relPath, type),

            WriteValueSource.DescriptorReference(var edgeSource, var relPath)
                => ResolveDescriptorId(scopeNode, edgeSource.DescriptorResource, relPath, resolved),

            WriteValueSource.DocumentReference(var bindingIndex)
                => ResolveReferencedDocumentId(resourcePlan, bindingIndex, ordinalPath, documentReferences),

            _ => throw new InvalidOperationException("Unsupported write value source")
        };
    }

    if (tablePlan.KeyUnificationPlans.Count > 0)
    {
        ApplyKeyUnificationPlans(tablePlan, scopeNode, values, resolved);
    }

    return new(values);
}

private static int? ResolveDescriptorId(
    JsonNode scopeNode,
    QualifiedResourceName descriptorResource,
    JsonPathExpression relPath,
    ResolvedReferenceSet resolved)
{
    var uri = JsonValueReader.ReadString(scopeNode, relPath);
    if (uri is null)
    {
        return null;
    }

    // Look up the raw whole URI; do not fold case, split, or trim components.
    return resolved.DescriptorIdByKey[new DescriptorKey(uri, descriptorResource)];
}

private static void ApplyKeyUnificationPlans(
    TableWritePlan tablePlan,
    JsonNode scopeNode,
    object?[] values,
    ResolvedReferenceSet resolved)
{
    // See key-unification.md ("Flattener algorithm" + "Canonical value coalescing") for the normative rules.
    foreach (var plan in tablePlan.KeyUnificationPlans)
    {
        object? canonicalValue = null;
        var hasPresentCandidate = false;

        foreach (var member in plan.MembersInOrder)
        {
            var memberValue = member.Kind switch
            {
                ColumnKind.Scalar => JsonValueReader.Read(scopeNode, member.RelativePath, member.ScalarType!),
                ColumnKind.DescriptorFk => ResolveDescriptorId(scopeNode, member.DescriptorResource!, member.RelativePath, resolved),
                _ => throw new InvalidOperationException("Invalid unification member kind")
            };

            // Note: selected JSON null MUST be treated as absent for key-unification coalescing.
            var isPresent = memberValue is not null;

            // Synthetic presence flags are deterministically populated: absent -> NULL, present -> TRUE; FALSE is never written.
            if (member.PresenceIsSynthetic && member.PresenceBindingIndex is not null)
            {
                values[member.PresenceBindingIndex.Value] = isPresent ? true : null;
            }

            if (!isPresent)
            {
                continue;
            }

            if (!hasPresentCandidate)
            {
                canonicalValue = memberValue;
                hasPresentCandidate = true;
                continue;
            }

            // Conflict detection: if two present members disagree (after conversion/resolution), fail closed.
            if (!Equals(canonicalValue, memberValue))
            {
                throw new InvalidOperationException("Key unification conflict detected");
            }
        }

        values[plan.CanonicalBindingIndex] = canonicalValue;

        // Guardrails: presence-gated members imply canonical must be non-null when the presence gate is present.
        foreach (var member in plan.MembersInOrder)
        {
            if (member.PresenceBindingIndex is null)
            {
                continue;
            }

            if (values[member.PresenceBindingIndex.Value] is not null && values[plan.CanonicalBindingIndex] is null)
            {
                throw new InvalidOperationException("Presence-gated member present but canonical is null");
            }
        }

        // Guardrail: canonical nullability.
        if (!tablePlan.ColumnBindings[plan.CanonicalBindingIndex].Column.IsNullable && values[plan.CanonicalBindingIndex] is null)
        {
            throw new InvalidOperationException("Canonical column is required but was not populated");
        }
    }
}

private static long? ResolveReferencedDocumentId(
    ResourceWritePlan resourcePlan,
    int bindingIndex,
    ReadOnlySpan<int> ordinalPath,
    IDocumentReferenceInstanceIndex documentReferences)
{
    if ((uint)bindingIndex >= (uint)resourcePlan.Model.DocumentReferenceBindings.Count)
    {
        throw new ArgumentOutOfRangeException(
            nameof(bindingIndex),
            bindingIndex,
            "Document-reference binding index is out of range for ResourceWritePlan.Model.DocumentReferenceBindings.");
    }

    var binding = resourcePlan.Model.DocumentReferenceBindings[bindingIndex];
    return documentReferences.GetReferencedDocumentId(binding, ordinalPath);
}
```

### 7.9 Example: GET by id execution (keyset spec)

```csharp
public async Task<byte[]?> GetByIdAsync(Guid documentUuid, CancellationToken ct)
{
    var effectiveSchemaHash = _effectiveSchemaContext.EffectiveSchemaHash;
    var resource = new QualifiedResourceName("EdFi", "Student");
    var readPlan = _planProvider.GetReadPlan(effectiveSchemaHash, resource);

    // Resolve UUID → DocumentId (dms.Document)
    var documentId = await _documentLookup.ResolveDocumentIdAsync(documentUuid, ct);
    if (documentId is null) return null;

    var page = await _reconstituter.ReconstituteAsync(readPlan, new PageKeysetSpec.Single(documentId.Value), ct);
    return page.Items.Single().Json;
}
```

### 7.10 Example: GET by query execution (keyset spec + totalCount)

```csharp
public async Task<ReconstitutedPage> QueryAsync(IQueryRequest request, CancellationToken ct)
{
    var effectiveSchemaHash = _effectiveSchemaContext.EffectiveSchemaHash;
    var resource = new QualifiedResourceName(request.ResourceInfo.ProjectName.Value, request.ResourceInfo.ResourceName.Value);
    var readPlan = _planProvider.GetReadPlan(effectiveSchemaHash, resource);

    // Compile the page DocumentId SQL using ApiSchema queryFieldMapping → columns.
    var compiled = _querySqlCompiler.CompilePageDocumentIdSql(request);

    var keyset = new PageKeysetSpec.Query(
        PageDocumentIdSql: compiled.PageDocumentIdSql,
        Parameters: compiled.Parameters,
        TotalCountSql: request.PaginationParameters.TotalCount ? compiled.TotalCountSql : null);

    return await _reconstituter.ReconstituteAsync(readPlan, keyset, ct);
}
```

Notes:
- The query compiler is responsible for emitting stable ordering by the resource root table `DocumentId` (ascending).
- The reconstituter is responsible, for a page keyset such as this one, for:
  1) selecting the page keyset from `PageDocumentIdSql` and returning the selected keys as the first result set
     (PostgreSQL: the statement that sets the transaction-local carrier; SQL Server: the `#page` insert)
  2) running all `TableReadPlan.SelectByKeysetSql` statements (multi-resultset), each joined to the page keyset relation
  3) performing descriptor expansion in batched follow-ups (or as additional result sets)

  A single-document keyset skips steps 1 and 2 in favor of `TableReadPlan.SelectBySingleDocumentSql`.

Reconstitution inner loop sketch (single round-trip hydration with `NextResult()`):

```csharp
public async Task<ReconstitutedPage> ReconstituteAsync(
    ResourceReadPlan plan,
    PageKeysetSpec keyset,
    CancellationToken ct)
{
    await using var connection = await _dataSource.OpenConnectionAsync(ct);
    await using var cmd = connection.CreateCommand();

    // One command text contains, for a page keyset:
    // - for a query keyset, "select the page keyset" SQL that returns the selected keys, plus the
    //   ContentVersion anchor when the keyset is anchored, as the first result set
    // - for a query keyset with totalCount, the total count
    // - a SELECT for dms.Document joined to the page keyset relation
    // - one SELECT per TableReadPlan.SelectByKeysetSql
    //
    // Simplified: standalone hydration also adds a leading document-version fence before the
    // dms.Document SELECT and a trailing one after the last reader; neither is shown here.
    //
    // A single-document keyset returns no selected keys and no count. With the fast path, each
    // SELECT filters on the document id directly (one SELECT per
    // TableReadPlan.SelectBySingleDocumentSql); the guarded fallback joins a one-document keyset
    // instead. Both single-document forms return the same result sets, starting at dms.Document.
    // A query keyset starts with its selected keys and optional count, so the reader branches
    // only on PageKeysetSpec.Query.
    cmd.CommandText = SqlBatchBuilder.Build(plan, keyset);
    SqlBatchBuilder.AddParameters(cmd, keyset);

    await using var reader = await cmd.ExecuteReaderAsync(ct);

    long? highestSelectedAnchor = null;
    long? totalCount = null;

    if (keyset is PageKeysetSpec.Query query)
    {
        // From selection, not hydration: continuation holds even if every selected row is deleted.
        highestSelectedAnchor = ReadSelectedAnchorMaximum(reader); // DocumentId [, ContentVersion]
        await reader.NextResultAsync(ct);

        if (query.Plan.TotalCountSql is not null)
        {
            totalCount = ReadTotalCount(reader);
            await reader.NextResultAsync(ct);
        }
    }

    var documentMetadata = ReadDocumentRows(reader); // dms.Document JOIN page keyset relation

    foreach (var table in plan.Model.TablesInDependencyOrder)
    {
        await reader.NextResultAsync(ct);
        ReadTableRows(reader, table); // grouped by root document scope + immediate parent scope + Ordinal
    }

    // descriptor projection follow-ups can either be:
    // - additional result sets in this same command, or
    // - a second command (still batched, page-sized)
    return AssembleJson(
        plan,
        documentMetadata /* + tables + lookups */,
        totalCount,
        highestSelectedAnchor);
}
```
