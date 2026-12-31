# Backend Redesign: Relational Primary Store (Tables per Resource)

## Status

Draft. This is an initial design proposal for replacing the current three-table document store (`Document`/`Alias`/`Reference`) with a relational model using tables per resource, while keeping DMS behavior metadata-driven via `ApiSchema.json`.

The DMS-1404 storage baseline uses compact descriptor keys. Reference resolution, resource
POST matching and descriptor writes use the natural-key and lowered-URI probes linked below, and
Core computes no referential ids, and DMS no longer provisions `dms.ReferentialIdentity` or its
maintenance triggers.

## Table of Contents

- [Goals and Constraints](#goals-and-constraints)
- [Key Implications vs the Current Three-Table Design](#key-implications-vs-the-current-three-table-design)
- [High-Level Architecture](#high-level-architecture)
- [Deep Dives](#deep-dives)
- [Related Changes Implied by This Redesign](#related-changes-implied-by-this-redesign)
- [Risks / Open Questions](#risks--open-questions)

## Goals and Constraints

### Goals

1. **Relational-first storage**: Store resources in traditional relational tables (one root table per resource, plus child tables for collections).
2. **Metadata-driven behavior**: Continue to drive validation, identity/reference extraction, and query semantics using `ApiSchema.json` (no handwritten per-resource code).
3. **Low coupling to document shape**: Avoid hard-coding resource shapes in C#; schema awareness comes from metadata + conventions.
4. **Bounded cascades with stable FKs**: Store document relationships as stable `bigint DocumentId` keys and descriptor relationships as independent `int DescriptorId` keys for referential integrity, but also persist the referenced identity parts needed for query/reconstitution at the reference site (the `{RefBaseName}_{IdentityPart}` *binding* columns). These values stay consistent via full-composite FKs plus dialect-specific propagation: PostgreSQL uses `ON UPDATE CASCADE` for abstract targets and transitively mutable concrete targets (`ON UPDATE NO ACTION` otherwise); SQL Server retains native cascades where legal and safely prunes incoming edges at convergences. When `equalityConstraints` unify identity parts across sites/paths on the same row, those per-site/per-path bindings may be generated/persisted aliases of a canonical stored column (presence-gated when optional); see [key-unification.md](key-unification.md). [SQL Server foreign-key pruning](sql-server-pruning.md) is the normative SQL Server propagation contract and supersedes the earlier blanket `ON UPDATE NO ACTION` plus `MssqlIdentityPropagationTrigger` design.
5. **SQL Server + PostgreSQL parity**: The design must be implementable (DDL + CRUD + query) on both engines.
   - Target platforms: the latest generally-available (GA) non-cloud releases of PostgreSQL and SQL Server.

### Constraints / Explicit Decisions

- **ETag/LastModified are representation metadata (required)**: DMS updates stored `ContentVersion` / `ContentLastModifiedAt` when the full resource state changes, including due to identity cascades. It serves `_lastModifiedDate` from that timestamp and composes `_etag` from `ContentVersion` plus the request's representation `variantKey`, without hashing canonical JSON. Readable profile, link shaping, and content coding participate in the served tag through `profileCode`, `linkFlag`, and `contentCoding`, so byte-different variants have different ETags even though they share the same stored stamp. Descriptor writes keep the stored identity components: a probe-matched POST and a PUT whose identity the database treats as unchanged (including case-only URI changes) leave the identity and its stamps alone, while descriptive changes receive normal descriptor stamps. An unchanged representation preserves its stamps.
  - This redesign stores the version on `dms.Document` and the authoritative timestamp on the root/descriptor, updating them in the same transaction. Indirect state changes are realized as FK-cascade updates to canonical stored identity columns that back the local reference-identity bindings (which may be generated/persisted aliases under key unification), which then trigger normal stamping. See [update-tracking.md](update-tracking.md).
- **Schema updates are validated, not applied**: DMS does not perform in-place schema changes. On first use of a given database connection string (after instance routing), DMS reads the database’s recorded effective schema fingerprint (the singleton `dms.EffectiveSchema` row + `dms.SchemaComponent` rows keyed by `EffectiveSchemaHash`), caches it per connection string, and selects a matching compiled mapping set. Requests fail fast if no matching mapping is available. In-process schema reload/hot-reload is out of scope for this design.
- **Authentication & authorization**: request authentication (token validation) and authorization (data access decisions) are addressed in [auth.md](auth.md). This redesign assumes:
  - requests are authenticated before any schema-dependent work (mapping selection, queries, writes), and
  - authorization is applied in the backend at the SQL layer (page selection + CRUD checks) using `auth.*` companion objects and token-derived authorization context.
- **No code generation**: No generated per-resource C# or “checked-in generated SQL per resource” is required to compile/run DMS.
- **Polymorphic references use abstract identity tables and abstract union views**: For abstract reference targets (e.g., `EducationOrganization`), provision an `{AbstractResource}Identity` table (`DocumentId` + abstract identity fields + concrete-member `ResourceKeyId` (NOT NULL, paired with `DocumentId` in a composite FK to `dms.Document(DocumentId, ResourceKeyId)`) + diagnostic `Discriminator` (NOT NULL)) and reference it with composite FKs (including identity columns). Abstract natural-key probes project `DocumentId` plus `ResourceKeyId` so target-type compatibility checks do not parse or map `Discriminator`. PostgreSQL uses `ON UPDATE CASCADE`; SQL Server assigns native cascade or a safe `NO ACTION` cut under [SQL Server foreign-key pruning](sql-server-pruning.md). Also provision `{AbstractResource}_View` union views for query/diagnostics; they are no longer required for reference identity projection. See [data-model.md](data-model.md).

## Key Implications vs the Current Three-Table Design

- Today, the backend uses:
  - `dms.Document` as JSONB canonical storage,
  - `dms.Alias` as the legacy identity-alias lookup table,
  - `dms.Reference` (+ FK) for reference validation and reverse lookups,
  - plus JSON rewrite cascades (`UpdateCascadeHandler`) to keep embedded reference identity values consistent.
- In this redesign, canonical storage is relational (tables per resource). Document references use stable `DocumentId` FKs and descriptor references use compact `DescriptorId` FKs, so:
  - the database enforces referential integrity via FKs (no `dms.Reference` required), and
  - responses can reconstitute reference identity values directly from local reference-identity binding columns. Propagation to those columns is database-driven: PostgreSQL uses `ON UPDATE CASCADE` for eligible edges, and SQL Server uses retained native cascades plus safe full-composite `NO ACTION` cuts selected by [SQL Server foreign-key pruning](sql-server-pruning.md). Under key unification, those binding columns may be presence-gated aliases of canonical stored columns, preserving “absent optional reference ⇒ `NULL` at the binding columns”.
- Identity/URI changes do not rewrite stable `..._DocumentId` foreign keys, but **do** propagate into the local canonical stored identity columns that underpin reference-identity bindings through retained native cascades. Row-local maintenance keeps only the surviving derived artifacts aligned:
  - abstract identity tables are maintained transactionally for polymorphic reference targets, and
  - update tracking metadata is maintained by normal document-version and root/descriptor timestamp stamping (no read-time dependency derivation required); see [update-tracking.md](update-tracking.md).
- Reference resolution probes generated natural-key indexes; descriptor probes fold the raw URI
  in SQL and return both the compact key and owning document key without another round trip.
  Resource POST matching uses the own-natural-key capture and descriptor POST matching uses the
  lowered-URI probe. Relational unique constraints remain the integrity backstop.
- `dms.Descriptor` has native independent `int DescriptorId` allocation, a unique non-null
  `bigint DocumentId` FK, and `smallint ResourceKeyId` type identity checked against its owner
  by the stamping trigger and constrained to the resource-key catalog.
  Every stored descriptor FK targets `DescriptorId`, including copied reference identities,
  collections, extensions and unified keys. Document, UUID, locking, concurrency, cache,
  restamp and paging operations retain `DocumentId`.
- Descriptor uniqueness uses `(ResourceKeyId, Namespace + '#' + CodeValue)`: a PostgreSQL
  expression index under the database-default collation, and a SQL Server non-persisted computed
  `Uri` index that inherits the `SQL_Latin1_General_CP1_CI_AS` identity collation of its components. Live descriptor discriminator storage is removed; shared history routes
  by `ResourceKeyId`. Abstract identity discriminators and union-view outputs remain unchanged.
- Generated natural-key and lowered-URI probes are described in
  [natural-key-resolution.md](natural-key-resolution.md); resource POST capture and descriptor
  writes use them.

## High-Level Architecture

Keep DMS Core mostly intact:

- Core remains the home of API canonicalization, validation, and identity/reference extraction. It preserves document identities and ordered reference details for natural-key resolution; it computes no referential ids.
- For baseline non-profile relational writes, the required Core extraction-model change is to add concrete *JSON location* (with indices) to extracted document references (see “Document references inside nested collections” in [flattening-reconstitution.md](flattening-reconstitution.md)). Descriptors already carry location via `DescriptorReference.Path`.
- Profile-constrained collection merges add a second Core/backend contract: Core supplies an optional request-scoped `ProfileAppliedWriteRequest` with a `WritableRequestBody`; backend then loads the current stored document and invokes a Core-owned projector to derive `ProfileAppliedWriteContext` (`VisibleStoredBody`, `StoredScopeStates`, and `VisibleStoredCollectionRows`) so merge/delete decisions come from Core-projected stored state rather than backend-owned profile evaluation.
- Core MUST reject any writable profile definition that excludes a field required to compute the compiled semantic identity of a persisted multi-item collection scope.

- Core continues to produce `DocumentInfo` (document identity + extracted references/descriptors, including reference locations) and operates on JSON bodies. When profile-specific collection filtering applies, Core also provides the request-scoped write-shaping input described above.
- Backend repositories (`IDocumentStoreRepository`, `IQueryHandler`) become responsible for:
  1. **Flattening** incoming JSON into relational tables
  2. **Reference resolution** (natural-key probe → `DocumentId`, plus `DescriptorId` for descriptors)
  3. **Reconstitution** (relational → JSON) for GET/query responses

This keeps persistence-state loading in backend while keeping profile semantics centralized in Core; visibility comes from profile-shaped stored JSON, while row matching remains backend-owned via compiled semantic identities.

## Deep Dives

This redesign is split into focused docs in this directory:

- Data model (tables, constraints, naming, SQL Server parity notes): [data-model.md](data-model.md)
- Authentication & authorization (token-derived context, DB companion objects, query filtering/batching): [auth.md](auth.md)
- Key unification (canonical columns + generated aliases; presence-gated when optional): [key-unification.md](key-unification.md)
- Flattening & reconstitution (derived mapping, compiled plans, C# shapes): [flattening-reconstitution.md](flattening-reconstitution.md)
- Profiles (Core/backend contract for readable/writable filtering, hidden-data preservation, and profile-scoped merges): [profiles.md](profiles.md)
- Unified mapping models (shared in-memory shape for DDL/runtime/packs): [compiled-mapping-set.md](compiled-mapping-set.md)
- AOT compilation (optional mapping pack distribution keyed by `EffectiveSchemaHash`): [aot-compilation.md](aot-compilation.md)
- Mapping pack file format (normative `.mpack` schema): [mpack-format-v1.md](mpack-format-v1.md)
- Extensions (`_ext`, resource/common-type extensions, naming): [extensions.md](extensions.md)
- Transactions, concurrency, and cascades (reference validation, transactional cascades, runtime caching): [transactions-and-concurrency.md](transactions-and-concurrency.md)
- Natural-key reference resolution: [natural-key-resolution.md](natural-key-resolution.md)
- Update tracking (stored stamps for `_lastModifiedDate` / `ChangeVersion`, composed `_etag`): [update-tracking.md](update-tracking.md)
- Change Queries (`/deletes`, `/keyChanges`, `/availableChangeVersions`, `ContentVersion` mirror, `tracked_changes_*` tables): [change-queries.md](change-queries.md)
- Partitioned cursor paging (`pageToken`/`pageSize`, `Next-Page-Token`, `/partitions`, cursor token contract, range-seek page selection): [partitioned-cursor-paging.md](partitioned-cursor-paging.md)
- Identification-code collection queries (the one child-table query exception, correlated `EXISTS`, differences from the ODS/API): [identification-code-queries.md](identification-code-queries.md)
- DocumentCache projection and relational CDC (authoritative integration/deployment design):
  [Relational CDC and Document Projection](cdc/cdc-streaming.md). Completeness is
  transactionally tracked in always-provisioned `dms.DocumentProjectionWork`; startup,
  restart, operational health, and caught-up status do not scan the full canonical/cache
  relationship.
- CDC decisions (projector/source and topic/message): [cdc/](cdc/)
- DDL Generation (builds the relational model and emits/provisions DDL): [ddl-generation.md](ddl-generation.md)
- DDL generator verification harness (goldens, provision smoke, pack validation): [ddl-generator-testing.md](ddl-generator-testing.md)
- Strengths and risks (operational + correctness + performance): [strengths-risks.md](strengths-risks.md)

## Related Changes Implied by This Redesign

 - **Remove schema reload/hot-reload**: The current reload behavior exists primarily for testing convenience. With relational-first storage, DMS uses per-database schema fingerprint validation (`dms.EffectiveSchema`) instead of runtime schema toggles.
 - **Remove legacy SchemaGenerator**: the existing legacy `EdFi.DataManagementService.SchemaGenerator` toolchain is obsolete under the relational-primary-store redesign and will be removed; the DDL generation utility described in [ddl-generation.md](ddl-generation.md) (and its verification harness) is the replacement.
 - **E2E testing approach changes**: Instead of switching schemas in-place, E2E tests should provision separate databases/containers (or separate DMS instances) per schema/version under test.
 - **Fail-fast on schema mismatch**: DMS should verify on first use of a given database connection string that the database schema matches an available effective `ApiSchema.json` mapping set (see `dms.EffectiveSchema`) and reject requests for that database if it does not.

## Compact-schema deployment boundary

DMS-1404 requires deliberate reprovisioning on currently supported engines, with no
version upgrade or benchmark requirement. It kept the 8.1.0 mapping constant at
`v3` (8.1.1 uses `v4`); generated DDL and mapping-set output are not hash inputs, so the unchanged hash
cannot detect an older physical descriptor schema. Use fresh current DDL or verified
compatible templates. The [developer guide](../../../../docs/RELATIONAL-BACKEND.md#reprovisioning-and-legacy-data-carry-forward)
describes supported PostgreSQL legacy-dump staging, independent allocation, stored-reference
remapping, history type-key conversion and allocator checks.

DMS-1404 hands off fresh-schema RI behavior, regenerated fixtures, catalog assertions,
working loaders/copy conversion and unequal-ID metadata/stamp/restamp/cache regressions.
At that historical handoff both document stamp columns remained authoritative. The combined
DMS-1401 schema keeps the document version and makes root/descriptor timestamps authoritative.
DMS-1401 also owns the combined template
rebuild/restore matrix and consumer-pin updates. Those package gates precede DMS-1401
closure; DMS-1404 closes after its own checks. Defer template-backed deployment until
compatible packages pass the catalog expectations. See the
[handoff and release responsibilities](../../../../docs/RELATIONAL-BACKEND.md#descriptor-catalog-checks-and-template-handoff).

## Risks / Open Questions

1. **Cascade feasibility (SQL Server)**: SQL Server multiple-cascade-path and cycle restrictions require the focused selection and fail-fast rules in [SQL Server foreign-key pruning](sql-server-pruning.md).
2. **Operational fan-out**: an identity update on a “hub” document can synchronously update many referencing rows through native FK cascades, increasing deadlock and latency risk.
3. **Schema width/index pressure**: persisting referenced identity fields for all document reference sites increases table width and may require additional indexing for query performance.
4. **Schema change management**: this design assumes the database is already provisioned for the configured effective `ApiSchema.json`; DMS only validates mismatch via `dms.EffectiveSchema` (no in-place schema change behavior is defined here).
