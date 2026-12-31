# Backend Redesign: Transactions, Concurrency, and Cascades

## Status

Draft.

This document is the transactions/concurrency deep dive for `overview.md`, focusing on:
- reference validation,
- write-time identity propagation and derived maintenance (abstract identity tables and update-tracking stamps),
- update tracking (document versions and authoritative root/descriptor timestamps), and
- operational caching patterns.

- Overview: [overview.md](overview.md)
- Update tracking: [update-tracking.md](update-tracking.md)
- Data model: [data-model.md](data-model.md)
- Authentication & authorization: [auth.md](auth.md)
- Flattening & reconstitution deep dive: [flattening-reconstitution.md](flattening-reconstitution.md)
- Key unification (canonical columns + generated aliases): [key-unification.md](key-unification.md)
- Extensions: [extensions.md](extensions.md)
- DDL Generation: [ddl-generation.md](ddl-generation.md)
- Future natural-key reference resolution: [natural-key-resolution.md](natural-key-resolution.md)
- AOT compilation (optional mapping pack distribution): [aot-compilation.md](aot-compilation.md)
- Strengths and risks: [strengths-risks.md](strengths-risks.md)

## Table of Contents

- [Reference Validation](#reference-validation)
- [How `ApiSchema.json` Drives This Design](#how-apischemajson-drives-this-design)
- [Write Path (POST Upsert / PUT by id)](#write-path-post-upsert--put-by-id)
- [Read Path (GET by id / GET query)](#read-path-get-by-id--get-query)
- [Caching (Low-Complexity Options)](#caching-low-complexity-options)
- [Optional Database Projection Behavior: `dms.DocumentCache`](#optional-database-projection-behavior-dmsdocumentcache)
- [Delete Path (DELETE by id)](#delete-path-delete-by-id)
- [Schema Validation (EffectiveSchema)](#schema-validation-effectiveschema)

---

## Reference Validation

Reference validation is provided by **two layers**:

### 1) Write-time validation (application-level)

During POST/PUT processing, the backend:
- Resolves each extracted reference through the batched natural-key resolver. Document references
  return `bigint DocumentId`; descriptor references return both independent `int DescriptorId`
  and owning `bigint DocumentId` from the same command.
- Fails the request if any referenced identity does not exist (same semantics as today: descriptor failures vs resource reference failures).

Relational tables store document references as `bigint DocumentId` FKs and descriptor references as
`int DescriptorId` FKs. Resolving both roles before flattening prevents accidental interchange.

#### Natural-key reference resolver

The resolver consumes Core-extracted `DocumentIdentity` values and probes the compiled natural-key
targets described in
[natural-key-resolution.md](natural-key-resolution.md#the-natural-key-reference-resolver).
Resource POST upsert existence detection uses the generated own-natural-key capture, and
descriptor writes detect their target through the lowered-URI descriptor probe.

It is used for:
- resolving extracted `DocumentReference` / `DescriptorReference` instances during writes, and
- query-time resolution when a filter targets a referenced identity but does not have a direct column mapping.

**Inputs**
- `QualifiedResourceName` of the target (from `DocumentReference.ResourceInfo` / `DescriptorReference.ResourceInfo`)
- `DocumentIdentity` (ordered `IdentityJsonPath → string value` pairs)
- optional “location” info for error reporting (e.g., concrete JSON path instance from Core extraction)

**Outputs**
- `bigint DocumentId` when found, plus `int DescriptorId` for descriptor targets
- concrete `ResourceKeyId` when the target can resolve polymorphically
- “not found” when no matching row exists (write-time: validation failure; query-time: empty-match behavior)

##### Resolution algorithm (bulk, request-scoped)

1. Dedupe and memoize extracted references by a structural key over the target resource and the
   ordered `DocumentIdentity` elements, comparing every value ordinally. A descriptor URI is a raw
   key member, so case variants stay separate entries that the engine resolves to one `DescriptorId`.
2. Convert identity strings to typed values with the write flattener's scalar-literal parser, group
   the references by target resource, and emit **one command** with one statement and one result set
   per group: PostgreSQL binds typed parallel arrays through `unnest`. SQL Server binds the values of a
   group with one entry as parameters and shreds one `OPENJSON` parameter for any other group, both with
   `OPTION (FORCE ORDER)`.
3. Concrete targets probe their `RefKey` index; abstract targets probe the abstract identity table
   and return the concrete `ResourceKeyId`, which is compared with the target's allowed concrete
   resource keys. Descriptor targets probe `UX_Descriptor_UriLowered_ResourceKeyId` with the
   descriptor type's `ResourceKeyId`, so a wrong-type URI is a miss, and project `DescriptorId` and
   the owning `DocumentId` in the same row. Descriptor-valued identity parts join `dms.Descriptor`
   inline on the lowered URI. Every probe folds the raw URI parameter in SQL under the engine's
   descriptor identity collation.
4. Map result rows to the original request locations by explicit ordinal (`Entries[ordinal-1]`,
   never row position); unmatched ordinals become the existing reference validation failures.
   Document and descriptor IDs remain separate in the result; a missing descriptor identity does
   not become a valid document-only hit.

##### Descriptor URI validation boundary

Descriptor references and descriptor-valued filters are whole URI strings. Core validates every
descriptor reference, and a descriptor resource's own `namespace` and `codeValue`, as well-formed
without NUL, and rejects a NUL with a path-attributed 400 before any lookup or write command. The
relational query preprocessor applies the same check to every filter whose compiled target is a
descriptor-id column, before any resolver call, so a NUL-bearing filter returns 400 instead of an
empty page; a valid URI that does not resolve still returns an empty page. C# never lowercases a
descriptor value: extraction, memoization, and flattening carry the raw validated URI and compare it
ordinally, and the probes fold it in SQL. Response materialization preserves stored casing; PUT
compares reconstructed whole-URI text ordinally. No path splits on `#`, adds delimiter restrictions,
trims individual components, or introduces Unicode normalization. A space immediately before `#`
remains part of the reference/filter value.

##### Caching

The resolver uses layered caching:
- **Per-request memoization** (always): avoids duplicate work within one request.
- Optional L1/L2 natural-key caches may be added later only if invalidation for identity updates is proven; otherwise keep them disabled or short-TTL.

### 2) Database enforcement (FKs + propagation)

Relational tables store references as foreign keys so the database enforces referential integrity.

Under key unification, a single logical identity value can appear at multiple JsonPaths within one document. The derived
relational model distinguishes:
- **Path/binding columns**: retain per-site/per-path column names and `SourceJsonPath`; may be stored or generated
  aliases.
- **Canonical/storage columns**: the single stored/writable source of truth for unified values; used for cascades,
  composite FKs, and propagation.

#### Document references (`..._DocumentId` + identity-part columns)

For each document reference site, the referencing table includes:
- the stable `..._DocumentId` (stored/writable), and
- the referenced resource’s identity natural-key fields as local per-site identity-part columns
  (`{RefBaseName}_{IdentityPart}`).

Under key unification, `{RefBaseName}_{IdentityPart}` columns are treated as **path/binding columns**. They may be
stored (baseline redesign) or generated/persisted aliases of canonical storage columns (unified redesign), preserving
the invariant that absent optional reference sites imply `NULL` at per-site binding columns.

DDL generator requirements (derived from ApiSchema):
- Enforce “all-or-none” nullability for the reference group via a CHECK constraint over:
  - `{RefBaseName}_DocumentId`, and
  - the per-site identity-part binding columns (aliases when unified).
  - Rationale: a composite FK does not enforce anything if *any* referencing column is `NULL`.
- Enforce a composite FK anchored on canonical/storage identity-part columns:
  - PostgreSQL:
    - concrete target: `{schema}.{TargetResource}(<CanonicalIdentityParts...>, DocumentId)` using `ON UPDATE CASCADE`
      when the target is transitively mutable (otherwise `ON UPDATE NO ACTION`).
    - abstract target: `{schema}.{AbstractResource}Identity(<CanonicalIdentityParts...>, DocumentId)` using
      `ON UPDATE CASCADE`.
  - SQL Server:
    - concrete and abstract targets use full-composite FKs whose `ON UPDATE` actions are selected by
      [sql-server-pruning.md](sql-server-pruning.md).
    - retained native cascades propagate eligible identity updates; safe convergence cuts use full-composite
      `ON UPDATE NO ACTION` and no `MssqlIdentityPropagationTrigger` is emitted.

The SQL Server rules above supersede this document's earlier blanket `ON UPDATE NO ACTION` plus
`MssqlIdentityPropagationTrigger` contract.

When a directly mutable referenced document’s identity changes (`allowIdentityUpdates=true` for concrete targets), the
database propagates updated identity values into all direct referrers' **canonical/storage columns** through retained
native FK cascades. Any per-site binding aliases recompute automatically while preserving optional-reference presence
semantics.

#### Descriptor references (`..._DescriptorId`)

Descriptor references are stored as `int ..._DescriptorId` FKs to
`dms.Descriptor(DescriptorId)` with `NO ACTION`, including copied reference identity parts,
unified storage, collections, and extensions. Both descriptor IDs remain stable on updates.
URI consumers reconstruct `Namespace + '#' + CodeValue` before their existing comparisons.

The current descriptor behavior on both providers is:

- Create allocates an independent compact identity and a document identity. POST detects an
  existing descriptor with the lowered-URI probe on `UX_Descriptor_UriLowered_ResourceKeyId`,
  which projects both keys and binds the owning `DocumentId`. A probe result that is stale by the
  time the row is locked fails closed to a retryable conflict, and a unique violation on a racing
  create remains a conflict.
- Stored wins. A POST matched by the probe binds the persisted `Namespace`/`CodeValue` before the
  proposed-namespace authorization check and the DML, preserving both IDs. A case-variant re-POST,
  a SQL Server collation alias (for example `ß`/`ss`) or a component re-split reconstructing the
  same URI therefore keeps the stored components.
- PUT by document UUID follows the database's descriptor-identity verdict: an ordinally equal
  whole URI is unchanged without a probe; otherwise the identity is unchanged only when the probe
  resolves to the locked document. An unchanged identity keeps the stored components; a different
  identity returns immutable-identity 400, leaving values and stamps unchanged.
- Identity equality is the engine verdict above; descriptive fields compare ordinally. An
  unchanged POST, including a casing-only re-POST, returns HTTP 200 and an unchanged PUT returns
  HTTP 204; both preserve IDs, ETag, content stamps, and change-query state.
  Stored/proposed authorization keeps its order and precedence (403 before 412 before 400).
- `dms.Document.ContentVersion` remains the concurrency authority. Descriptor triggers advance
  that version through the owning `DocumentId`, mirror the version and generate the authoritative
  `dms.Descriptor.ContentLastModifiedAt` in the same transaction.
  Representation restamping, cache work, and custom-view membership also retain `DocumentId`.

Abstract identity
discriminators and regular-resource identity-update behavior remain unchanged.

#### How polymorphic (abstract) references work end-to-end

Polymorphic references are stored as a single `BIGINT` `DocumentId` FK value, but the logical target is an *abstract* resource (e.g., `EducationOrganization`) with one abstract identity shape.

The pieces fit together like this:

1. **API payload uses abstract identity fields** (not a `DocumentId`):
   - e.g., an `educationOrganizationReference` carries `educationOrganizationId`.
2. **Write-time resolution uses `{AbstractResource}Identity`**:
   - DMS probes the abstract identity table by the abstract `RefKey` shape and resolves `DocumentId` plus concrete `ResourceKeyId`.
   - This works because each concrete subtype maintains one abstract identity row, so abstract references resolve without per-subtype SQL.
3. **Persist `..._DocumentId` plus abstract identity columns**:
   - The referencing row stores both the resolved `DocumentId` and the abstract identity column values provided in the payload.
4. **Database enforces membership + propagation via `{AbstractResource}Identity`**
   - The composite FK targets `{schema}.{AbstractResource}Identity`; PostgreSQL uses `ON UPDATE CASCADE`, while SQL Server
     assigns a native cascade or safe cut under [sql-server-pruning.md](sql-server-pruning.md). This ensures:
     - the reference is guaranteed to target a valid member of the hierarchy, and
     - the stored abstract identity columns are kept correct automatically.
5. **Read-time reference identity projection is local**
   - Reconstitution emits reference objects from the local per-site binding columns (stored or alias; no join required).
   - A `{schema}.{AbstractResource}_View` union view can still be emitted for diagnostics/integrations, but it is not required for API correctness.

### Delete conflicts

Deletes rely on the FK graph:
- If a document is referenced, `DELETE` fails with an FK violation; DMS maps that to a `409` conflict.
- Because FK names are deterministic, DMS can map the violated constraint back to a referencing resource/table to produce a conflict response.

Optional diagnostics:
- For “who references me?” tooling, generate deterministic inbound-reference queries from the compiled relational model (no runtime-maintained edge table).

---

## How `ApiSchema.json` Drives This Design

Deep dive on derived mapping and the minimal `ApiSchema.json` additions: [flattening-reconstitution.md](flattening-reconstitution.md) (sections 2–4).

### Existing ApiSchema inputs (already present)

- `jsonSchemaForInsert`: authoritative shape, types, formats, maxLength, required (fully dereferenced/expanded;
  no `$ref`, `oneOf`/`anyOf`/`allOf`, `enum`)
- `identityJsonPaths`: natural key extraction and uniqueness
- `documentPathsMapping`: identifies references vs scalars vs descriptor paths, plus reference identity mapping; for
  supported reference-backed persisted multi-item collection scopes, `referenceJsonPaths` also supplies the
  reference-derived semantic-identity member order when exactly one scope-local binding qualifies
- `decimalPropertyValidationInfos`: precision/scale for `decimal`
- `arrayUniquenessConstraints`: authoritative schema metadata for non-reference collection semantic identity and the
  first schema source considered for collection semantic-identity compilation / relational API-semantic unique
  constraints. For a persisted multi-item collection scope, the compiled identity is the non-empty ordered member set
  compiled from either scope-resolved `arrayUniquenessConstraints` or, for a supported reference-backed scope whose
  AUC-derived identity is still empty, exactly one scope-local `DocumentReferenceBinding` in
  `documentPathsMapping.referenceJsonPaths` order. Reference-derived members bind to the reference `..._DocumentId`
  FK column rather than to propagated identity columns. DMS does not fall back to ordinals, parent-only locators, or
  hidden/internal row ids, and supported models that cannot supply a non-empty compiled identity from either source
  must fail validation/compilation.
- `abstractResources`: abstract identity metadata for polymorphic reference targets (drives `{AbstractResource}Identity` tables and optional union views)
- `isSubclass` + superclass metadata: drives abstract identity row maintenance and concrete `ResourceKeyId` projection for polymorphic reference resolution
- `queryFieldMapping`: defines queryable fields and their JSON paths/types; may map to:
  - root scalar columns, or
  - reference-identity binding columns for reference-object identity fields (enabling no-subquery predicates)

### Optional ApiSchema additions

This redesign proposes a small, optional `resourceSchema.relational` block to support stable physical naming without enumerating full “flattening metadata”. See [flattening-reconstitution.md](flattening-reconstitution.md) (section 3) for the proposed shape and semantics.

---

## Write Path (POST Upsert / PUT by id)

Deep dive on flattening execution and write-planning: [flattening-reconstitution.md](flattening-reconstitution.md) (section 5).

### Common steps

1. Core validates JSON and extracts:
   - `DocumentIdentity`
   - document references with target resource, fully-flattened identity values, and request paths
   - descriptor references with target resource, concrete request paths, and the raw validated URI
   - for descriptor resource writes, the URI derived from canonicalized `namespace` + `#` +
     `codeValue`, under the existing validation rules
2. Backend resolves references in bulk:
   - Use the natural-key resolver for concrete, reference-bearing, and abstract targets.
   - Descriptor results carry `int DescriptorId` for stored bindings and owning `bigint DocumentId`
     for document operations; descriptor-valued identity parts join `dms.Descriptor` on the lowered URI.
3. Backend plans and writes within a single transaction:
   - For update flows, load the current document state needed for authorization, merge,
     and guarded no-op detection.
   - Materialize the request-derived candidate rows after reference and descriptor ids have been populated. While
     materializing, and so before storage binding, no-op synthesis, or collection-table DML, the flattener rejects
     sibling duplicates that collide only after storage resolution
     ([natural-key-resolution.md](natural-key-resolution.md#collection-duplicate-detection)).
   - Bind candidates against current rows to produce the post-merge rowset. On SQL Server, matched
     collection rows take the stored values of semantic-key members equal under the identity comparer.
   - On SQL Server regular-resource writes, rebind root identity values equal under the identity
     comparer to their stored values before authorization/no-op detection, as described in
     [natural-key-resolution.md](natural-key-resolution.md#how-the-write-path-will-preserve-stored-casing-sql-server).
     Descriptor writes bind the stored `Namespace`/`CodeValue` of the probe-matched row on both
     engines before proposed authorization and no-op detection, as described above.
   - Run authorization checks against stored values and the finalized proposed rowset before any data-modifying
     statements.
   - Compare the post-merge rowset to the current persisted rowset before issuing DML. If they are equal,
     treat the request as a successful no-op and skip data-modifying statements (see “No-op update detection” below).
   - Insert/update `dms.Document` (allocate `DocumentId`; persist `DocumentUuid` and `ResourceKeyId`).
   - Write resource root + child + extension tables (merge strategy for collections).
   - For each document reference site:
     - persist the stable `..._DocumentId`, and
     - populate canonical/storage identity-part columns deterministically (key-unified when required).
     - per-site identity-part binding columns (`{RefBaseName}_{IdentityPart}`) may be generated aliases and are not
       written directly.
   - If key unification introduces synthetic presence flags for optional non-reference paths, writers MUST set those
     flags deterministically (`NULL` when absent; true/1 when present). There is no “keep previous” behavior based on
     missing inputs.
   - Descriptor resources use their descriptor handler: insert omits the generated `DescriptorId`,
     and updates preserve both IDs; there is no stored Uri or live Discriminator payload.
4. Database enforces propagation and maintains derived artifacts (in-transaction):
   - Composite FK propagation is dialect-specific: PostgreSQL uses `ON UPDATE CASCADE` for eligible edges; SQL Server
     retains native cascades where legal and uses safe full-composite `NO ACTION` cuts under
     [sql-server-pruning.md](sql-server-pruning.md). Native propagation updates canonical/storage columns (binding aliases
     recompute).
   - Generated triggers maintain abstract identity tables on identity-projection value-diff changes.
     `DbTriggerInfo.IdentityProjectionColumns` are null-safe compare inputs, not `UPDATE(column)` gates.
   - The `*_Stamp` triggers advance `dms.Document.ContentVersion`, mirror that version and generate authoritative `ContentLastModifiedAt` on the resource root (or `dms.Descriptor`) via `StampTargetTable`, and append tombstone / key-change rows to the corresponding `tracked_changes_*` table when applicable (see [update-tracking.md](update-tracking.md) for stamping rules and [change-queries.md](change-queries.md) for the mirror and tracked-change tables).
   - The set-based `dms.Document` projection-enqueue trigger observes every insert and
     every real `ContentVersion` change. In lifecycle `Tracking`, `Resetting`, or
     `Rebuilding`, it inserts or advances the coalesced
     `dms.DocumentProjectionWork.RequiredContentVersion` in the same transaction.
     It requires exactly the `StateId = 1` lifecycle row; an absent or
     unreadable/invalid lifecycle fails the transaction rather than acting like
     `Disabled`.
   - Work recording is fail closed in every enqueue-enabled lifecycle state. Any enqueue
     error rolls back all canonical and derived changes in the complete transaction; no
     application path retries enqueueing after canonical commit.

### Authorization (CRUD checks)

Authorization is enforced for all writes and MUST be applied before executing any data-modifying statements that would materialize unauthorized state. The baseline redesign follows the ODS strategy model (relationship-based, namespace-based, ownership-based, custom view-based) but adapts it to `DocumentId`-centric storage; see [auth.md](auth.md).

Integration points:
- Authentication occurs before the write path begins and produces a token-derived authorization context (EdOrgIds, namespace prefixes, ownership tokens, and any claim-set-derived strategy configuration).
- Authorization checks run after reference resolution and final merge. Descriptor namespace checks
  dereference compact keys; custom views bridge to the owning `DocumentId`. Checks still precede DML.
- For update operations, authorization is evaluated against:
  - **stored values** (to authorize the current state), and
  - **new values** (to authorize the requested state) when identifying values change (see [auth.md](auth.md) for the execution order and error semantics).
- On create, `dms.Document.CreatedByOwnershipTokenId` is stamped from the authenticated client context (not from the request body) and is used by the ownership-based authorization strategy.

### Identity propagation and derived maintenance (DB-driven)

This redesign keeps relationships keyed by stable `..._DocumentId`, but also stores referenced identity natural-key
fields alongside every document reference. Composite-FK update behavior is dialect-specific:
- PostgreSQL: `ON UPDATE CASCADE` for abstract targets and transitively mutable concrete targets
  (`ON UPDATE NO ACTION` otherwise).
- SQL Server: full-composite reference FKs retain `ON UPDATE CASCADE` where legal and safe; selected convergence cuts use
  full-composite `ON UPDATE NO ACTION`. [sql-server-pruning.md](sql-server-pruning.md) is normative.

Key effects:
- **Indirect representation changes are materialized as row updates**: when a referenced identity changes, the database
  propagates updated identity values into all direct referrers’ canonical/storage columns; per-site/per-path binding
  aliases recompute and preserve presence semantics.
- **Transitive identity effects converge without application traversal**: cascades propagate through chains of references, and row-local triggers maintain abstract identity rows and update-tracking stamps where needed.

Engine considerations:
- PostgreSQL supports “cycles or multiple cascade paths” for FK cascades.
- SQL Server rejects cycles and duplicate cascade paths, so its focused selector prunes only eligible incoming edges at
  convergences and fails before DDL when no safe assignment exists.
- SQL Server emits no `MssqlIdentityPropagationTrigger`; retained native cascades update **canonical/storage columns**
  only (never binding aliases).

### Insert vs update detection

- **Upsert (POST)**: detect an existing document through the generated own-natural-key capture
  predicate over the root natural-key columns (served by `UX_<R>_NK`), described in
  [natural-key-resolution.md](natural-key-resolution.md). Descriptor POSTs detect through the
  lowered-URI descriptor probe.
  - The resource root table’s natural-key unique constraint is the identity-uniqueness enforcement and remains the race detector (unique violation → 409) if two writers attempt to create the same natural key concurrently.
- **Update by id (PUT)**: detect by `DocumentUuid`:
  - Find `DocumentId` from `dms.Document` by `DocumentUuid`.

### No-op update detection

For `PUT`, and for `POST` when upsert resolves to an existing document, the write path SHOULD support a
whole-document no-op fast path:

- Compare the finalized request-derived relational rowset to the current persisted rowset using the stored/writable columns
  that the normal write executor would bind, after applying the same collection merge rules and storage-resolved
  duplicate-validation boundary the write path would execute.
- Reuse the update flow’s existing “load current document” roundtrip for this comparison. Do not add a dedicated
  preflight query by default; the optimization is meant to reduce write amplification, not trade one write for an
  extra read roundtrip.
- If the rowsets are equal, the request succeeds without issuing DML for the resource tables, `dms.Document`, or other
  derived artifacts. No update-tracking stamps or `tracked_changes_*` rows are produced.
- If any row differs, execute the normal merge write path unchanged.

This is intentionally distinct from “API-surface partial updates”. The merge executor still implements full-document
PUT semantics; it just preserves stable child-row identities and hidden profile-scoped data while computing the new
stored state.

### Identity updates (`AllowIdentityUpdates`)

If identity changes on update:
- Keep abstract identity rows and update-tracking stamps transactionally aligned for the changed document and any documents whose identity projection changes due to cascaded identity-component updates.
- Relationships stored as `DocumentId` FKs remain valid; no rewrite of `..._DocumentId` columns is required.

Operational guidance:
- Identity updates can fan out broadly (cascaded updates + trigger work). Keep them rare; consider operational guardrails (rate limiting, maintenance window guidance, deadlock retry).

### Cascade scenarios (tables-per-resource)

Tables-per-resource storage removes the need for **relational** cascade rewrites when upstream natural keys change,
because relationships are stored as stable `DocumentId` FKs. Identity propagation still exists for
**canonical/storage identity-part columns** through retained native FK cascades and for **derived artifacts** (abstract
identity rows and stamps), and is handled in the database:

- **Identity/URI change on a document itself** (e.g., `StudentUniqueId` update)
  - Propagation updates canonical/storage identity columns in all direct referrers (identity-component and non-identity references).
  - Referrers’ `dms.Document.ContentVersion` stamps update because their full resource-state representation changes (the embedded reference identity changed).
  - For identity-component referrers, triggers also update any affected abstract identity rows (and this may cascade further).

- **Outgoing reference changes on a document** (`..._DocumentId` value changes)
  - Relational writes update the FK columns (`..._DocumentId`) and the canonical/storage identity-part columns (plus any
    synthetic presence flags required by key unification). Per-site binding aliases are not written directly.
  - Composite FK enforcement guarantees the canonical/storage identity-part values match the referenced target.

- **Representation update tracking (`_etag/_lastModifiedDate`, `ChangeVersion`)**
  - `_lastModifiedDate` is served from the authoritative root/descriptor timestamp and
    `ChangeVersion` from `dms.Document.ContentVersion`. `_etag`
    is composed as `"{ContentVersion}-{variantKey}"` (see `update-tracking.md`, "Serving API
    metadata") — a strong validator that is representation-sensitive, composed with no document
    hashing or representation readback (the write path does read the final scalar `ContentVersion` in
    the persistence layer; see `update-tracking.md`).
  - Because identity propagation is materialized as row updates, the same per-table stamping triggers cover indirect changes (no read-time dependency derivation).

### Concurrency (ETag preconditions)

With stored representation stamps:
- GET returns `_etag` as `"{ContentVersion}-{variantKey}"` for the served representation (see
  `update-tracking.md`). It is an RFC 9110 §8.8.1 strong validator, using the entity-tag grammar in
  §8.8.3: quoted in `ETag`, never `W/`.
- Conditional GET `If-None-Match` uses the RFC 9110 §8.8.3.2 weak comparison function against the
  full served tag, including all representation-selector components, after authorization and other
  normal request checks would permit `200`; any match returns `304` per RFC 9110 §13.1.2. Content
  coding is representation-significant, so identity, Brotli, and gzip tags differ. When response
  compression is enabled, ETag-bearing `200` and `304` responses include `Vary: Accept-Encoding`.
- PUT/DELETE `If-Match` validation is row-local and uses strong comparison over the tag's
  **state-significant projection**:
  - read the current `ContentVersion` for that `DocumentId` and compose the expected tag from the
    inbound request's representation context;
  - compare it to the request `_etag`, **excluding** the `format`, `profileCode`, `linkFlag`, and
    `contentCoding` components (representation encoding/filtering/transfer only) and **retaining** `ContentVersion` and
    `schemaEpoch` (amended 2026-07-04: `profileCode` is excluded, so a cross-profile `If-Match` no
    longer yields `412` on profile alone);
  - if mismatched on any retained component, return `412 Precondition Failed`.
- `If-None-Match` is a conditional-read (GET) validator only (DMS-1576). POST, PUT, and DELETE ignore
  it and proceed as if it were absent; the handlers log the ignored header at `Debug`. There is no
  write create-guard, matching the legacy ODS/API.
- A bare, unquoted `If-Match: *` is an RFC 9110 §13.1.1 wildcard existence precondition, not an opaque
  tag (amended 2026-07-05): it is satisfied whenever a current representation of the target
  `DocumentId` exists (any `ContentVersion`, no projection comparison) and returns `412` when it
  does not. For PUT and DELETE this is the one case where a missing target returns `412` instead of
  `404`; a POST upsert that resolves to an insert (no current representation) likewise returns
  `412`. A quoted `"*"` is treated as an ordinary opaque tag.
- On GET, a bare, unquoted `If-None-Match: *` is the inverse RFC 9110 §13.1.2 existence precondition
  (`304` when the target exists). A quoted `"*"` remains an ordinary opaque tag. It has no effect on a
  write.
- On input the server accepts an unquoted `If-Match` value as equivalent to the same value quoted
  (amended 2026-07-05, for legacy ODS/API compatibility); emitted `ETag`/`If-Match` headers stay
  quoted and `W/` weak tags remain rejected by `If-Match`. Conditional-GET `If-None-Match` accepts
  `W/` input for weak comparison.
- A no-op decision made before the write batch is only provisional. Before short-circuiting, the backend MUST verify
  that the `ContentVersion` observed during comparison is still current for that `DocumentId`.
  - If the observed `ContentVersion` is still current, the backend may commit a successful no-op without DML.
  - If the observed `ContentVersion` is no longer current and the request supplied a specific-tag
    `If-Match`, return `412 Precondition Failed`.
  - If the observed `ContentVersion` is no longer current under wildcard `If-Match` or no
    precondition, abandon the no-op fast path and retry / re-evaluate against current state.

Because FK cascades update referrers’ rows and triggers bump their representation stamps, indirect changes correctly cause `If-Match` failures on subsequently stale clients.

Collection-write note:
- For profile-constrained writes, backend loads/reconstitutes the current stored document and invokes the Core-owned projector with the same mapping-set-scoped compiled-scope catalog used for address derivation to derive `ProfileAppliedWriteContext`, including `VisibleStoredBody`, `StoredScopeStates`, and `VisibleStoredCollectionRows`.
- Backend determines the visible persisted rows for merge/delete from `StoredScopeStates` / `VisibleStoredCollectionRows` in that Core-projected stored-state contract, using the compiled semantic-identity values already supplied there. Backend MUST NOT evaluate writable-profile member filters or collection-item value predicates itself, and MUST NOT infer hidden-vs-visible-absent from `VisibleStoredBody` alone.
- Core MUST reject any writable profile definition that excludes a field required to compute the compiled semantic identity of a persisted multi-item collection scope.
- Every persisted multi-item collection scope MUST compile a non-empty semantic identity from either scope-resolved
  `arrayUniquenessConstraints` or, for a supported reference-backed scope whose AUC-derived identity is still empty,
  exactly one scope-local `DocumentReferenceBinding` in `documentPathsMapping.referenceJsonPaths` order. Collection
  semantic-identity UNIQUE constraints are derived from that compiled identity, and any supported model that still
  cannot produce it must fail before runtime merge execution.
- Correctness for accepted profile writes relies on the `If-Match` / `ContentVersion` guard
  described above. Different readable profiles yield different *served* `_etag` values (for
  conditional-GET cache correctness), but profile is **not** an input to that guard (amended
  2026-07-04): the `If-Match` comparison uses only `ContentVersion` and `schemaEpoch`, so a
  cross-profile `If-Match` matches when those agree. (`format`, `profileCode`, `linkFlag`, and
  `contentCoding` are all excluded from the `If-Match` comparison.) No new API surface is required.

### Deadlock + retry policy

Deadlocks are possible under contention, especially for identity updates with large
cascades and same-document projection acknowledgement. The correct response is to roll
back and retry the **entire** write transaction. Retrying only a projection trigger or
work-table upsert after canonical commit is invalid.

Recommended: bounded retry (e.g., 3 attempts) with jittered backoff. Treat these as retryable:
- PostgreSQL: `40P01` (deadlock detected)
- SQL Server: `1205` (deadlock victim), and optionally `1222` (lock request timeout, if configured)

If the provider policy treats a serialization failure or lock timeout as retryable, it
follows the same complete-transaction rule. Tests force an enqueue-related retry and prove
one canonical committed outcome with one current coalesced work requirement.

### SQL Server isolation defaults

To reduce reader/writer blocking and deadlocks under concurrent write load, strongly
recommend enabling MVCC reads for ordinary relational DMS operation:

- `READ_COMMITTED_SNAPSHOT ON` (recommended generally; required for any data store
  selected as a `DocumentCache` projection target)
- optionally `ALLOW_SNAPSHOT_ISOLATION ON` (if a snapshot isolation level is ever used explicitly)

The scoped projection requirement is a correctness prerequisite for coherent SQL Server
source/cache comparison and the durable cache-ahead latch; it does not make RCSI a global
requirement for unlisted relational-only data stores. Runtime DMS validates the option and
fails only projection/cache use for the affected target rather than executing
`ALTER DATABASE`. The authoritative details are in
[`cdc-streaming.md`](cdc/cdc-streaming.md#configuration-and-projection-target-selection).
The target additionally requires server-level `nested triggers` with
`sys.configurations.value_in_use = 1`; otherwise indirect `*_Stamp` updates do not invoke
the `dms.Document` enqueue trigger. DMS validates but never changes either prerequisite
when initializing a target execution context and before activation from `Disabled`.
Generated SQL Server `*_Stamp` triggers do not recheck the server setting. Changing either
prerequisite after successful validation while the target is active is unsupported in v1.
The linked integration design owns validation and the unsupported-change boundary.
Ordinary canonical API health/readiness remains independent from projection.

---

## Read Path (GET by id / GET query)

Deep dive on reconstitution execution and read-planning: [flattening-reconstitution.md](flattening-reconstitution.md) (section 6).

### GET by id

1. Resolve `DocumentUuid` → `DocumentId` via `dms.Document`.
2. Authorize the request against stored values (namespace/ownership/relationship/custom-view strategies as configured); see [auth.md](auth.md).
3. Reconstitute JSON from relational tables and return it.

The returned JSON representation must preserve:
- Array order (via `Ordinal`)
- Required vs optional properties
- The API surface properties (`id`, `_etag`, `_lastModifiedDate`)

### Query

Filter directly on **resource root table columns** and do not require subqueries for reference-identity fields that have
local per-site binding columns (stored or alias).

Authorization integration:
- Authorization MUST be applied at the SQL layer during page selection so only authorized `DocumentId`s enter the page keyset (avoid reconstituting unauthorized rows).
- The authorization filter shape depends on the configured strategies and the token-derived authorization context; see [auth.md](auth.md) for the query patterns and batching guidance.

Contract/clarification:
- `queryFieldMapping` is constrained in ApiSchema to **root-table** paths (no JSON paths that cross an array boundary like `[*]`). This constraint is enforced by **MetaEd**, so `queryFieldMapping` itself never needs child-table predicates.
- Backend model compilation should still fail fast if any `queryFieldMapping` path cannot be mapped to a root-table column.
- The one child-table exception is not part of `queryFieldMapping`: query fields over a resource's identification-code collection are derived from the resource schema and compile to one correlated `EXISTS (...)` per collection table. See [identification-code-queries.md](identification-code-queries.md).

Ordering/paging contract:
- Collection GET results are ordered by the **resource root table’s** `DocumentId` (ascending).
- Pagination applies to that ordering (`offset` skips N rows in `DocumentId` order; `limit` bounds the page size).

Query compilation patterns:
- **Scalar query fields**: `queryFieldMapping` JSON path → derived root-table column → `r.Column = @value`
- **Descriptor query fields**: apply the NUL check from the
  [descriptor URI validation boundary](#descriptor-uri-validation-boundary) (400), resolve the raw
  URI through the natural-key resolver, then bind `int DescriptorId` to
  `r.DescriptorIdColumn = @descriptorId`. This includes descriptor-valued document-reference
  identity fields. An unresolved URI keeps empty-match behavior; original-case output and spaces
  inside the whole URI retain their existing semantics.
- **Document reference identity query fields**: compile to predicates on local per-site identity binding columns (stored
  or alias), e.g.:
  - `r.Student_StudentUniqueId = @StudentUniqueId`
  - `r.School_SchoolId = @SchoolId`
- **Identification-code collection fields**: every supplied field on one collection table goes into a
  single `EXISTS (SELECT 1 FROM <collection> ci WHERE ci.<RootLocator> = r.DocumentId AND ...)`, so
  all of them must match the same element and a resource is selected once however many elements
  match. See [identification-code-queries.md](identification-code-queries.md).

Indexing:
- Ensure a supporting index exists for every foreign key (including composite parent/child FKs and composite reference
  FKs anchored on canonical/storage identity-part columns). See [ddl-generation.md](ddl-generation.md) (“FK index policy”).

---

## Caching (Low-Complexity Options)

### Recommended cache targets

1. **Derived relational mapping (from `ApiSchema`)**
   - Cache the derived mapping per `(EffectiveSchemaHash, ProjectName, ResourceName)`.
   - Invalidation: effective schema change + restart (natural).

2. **Authentication/authorization context** (request-scoped + cross-request)
   - Cache validated bearer token → authorization context:
     - caller EdOrgIds, namespace prefixes, ownership tokens, and any resolved claim-set-derived strategy configuration.
   - Invalidation:
     - token expiry (upper bound for cache TTL),
     - security configuration changes (best-effort evict on change; otherwise rely on short TTL),
     - avoid caching across tenants/instances (include `DataStoreId` in the cache key).

3. **Descriptor expansion lookups** (optional)
   - An optional expansion cache maps `int DescriptorId` to reconstructed original-case URI and
     qualified type/ResourceKeyId. Component changes require invalidation; there is no live descriptor
     Discriminator. This map is distinct from document-cache entries keyed by `bigint DocumentId`.

4. **`DocumentUuid → DocumentId`**
   - Cache GET/PUT/DELETE resolution.
   - Invalidation: add on insert, remove on delete (or rely on TTL).

### Cache keying strategy

- Always include `(DataStoreId)` and `EffectiveSchemaHash` in cache keys.
- For Redis, prefix keys with `dms:{DataStoreId}:{EffectiveSchemaHash}:...`.

### Local-only (per-node) option

Use an in-process `MemoryCache`:
- Lowest complexity; no network hop.
- Good for: derived mapping, compiled natural-key probe metadata, descriptor expansion.

### Redis (distributed) option

Add Redis as an optional L2 cache:
- cache-aside reads
- write-through updates after successful commit

Invalidation approaches:
- **TTL-only** (simplest): acceptable for non-critical caches.
- **Best-effort delete on writes**: on identity updates/deletes, delete known affected Redis keys after commit.
- Optional later: pub/sub “invalidate key” messages.

---

## Authoritative response metadata

GET-by-id target lookup is split in two. The uncached lookup reads `dms.Document` only (identity,
`ResourceKeyId`, and `ContentVersion`); the response timestamp comes from the hydrated metadata, so
this lookup never touches the owning root. Only cache-candidate selection needs the stamp before
hydration: its lookup left joins the compiled root by `DocumentId`, gated on the expected
`ResourceKeyId`, so a wrong-resource document row is still returned and the existing resource check
still returns 404. Descriptor GET-by-id does not use either lookup; it reads through the descriptor
read handler's own `dms.Descriptor` path (below). PUT version checks and descriptor delete-target
lookup select document identity/version only; they do not join or query an owner just to satisfy a
shared timestamp contract.

Ordinary hydration obtains owner timestamps in the existing metadata SELECT for the full keyset.
Standalone hydration captures document-only baseline versions after keyset selection and before
any owner metadata or content SELECT, then captures document-only versions again after all representation
queries. Baseline, joined metadata, and final versions must agree for every returned document; missing
boundary versions or drift retry the whole acquisition, up to three attempts. Both checks stay inside
the existing batch and share one version-select emitter. Exhaustion fails rather than serving mixed
metadata/content. The leading check is necessary under SQL Server locking `READ COMMITTED` with
`READ_COMMITTED_SNAPSHOT OFF`: the metadata join alone can observe an old owner timestamp and a new
document version across a committed write. A matching joined and final version does not bracket
acquisition of the owner timestamp. RCSI remains optional for relational-only reads. GET-by-id uses the hydrated metadata, not stale pre-hydration lookup stamps.
These rules apply to meaningful writes and representation restamps. Session-scoped write
hydration retains its existing transactional locking contract.

On PostgreSQL, resource GET-many and the read-acceleration batches (candidate metadata and the
selected-page fallback) issue no DDL: their page keyset is a transaction-local carrier or a bound
`bigint[]`, not a temp table, so all three can run in a read-only transaction. Production routing is
narrower: a GET-many routed to a read replica or snapshot bypasses read acceleration, so of these
batches only resource GET-many runs there. SQL Server resource GET-many and the selected-page fallback
still create `#page`. Descriptor GET-many issues no DDL either: on PostgreSQL its page selection is
carried in the same transaction-local setting, so it runs in a read-only transaction, and on SQL
Server it is carried in a batch variable, with no `#descriptor_page`. Both GET-many paths can
therefore be routed to a read replica or snapshot, where they bypass read acceleration.

Descriptor GET-by-id, query pages, cache candidate selection, and selected-page fallback use the
same three-attempt acquisition policy: document-only versions precede the joined descriptor
metadata/body projection and follow it. Leading, joined, and trailing versions must agree before
serving rows; a plain joined SELECT is insufficient under SQL Server locking READ COMMITTED.
Each page attempt selects its authorized DocumentId keyset once and carries it in the batch,
retaining selection-time continuation anchors, and batches both version checks over those same
IDs. Concurrent deletion retries acquisition; a stable document with missing owner fields remains an
invariant failure after the trailing check. The existing selected-page fallback reselects when its
candidates have changed.

Representation restamping first allocates document versions, then groups owners by mapped root
or descriptor table and updates them by `DocumentId` in the same transaction. PostgreSQL captures
persisted owner timestamps with `RETURNING`; SQL Server uses `OUTPUT INTO` for both updates so
triggers remain enabled. Missing-owner/row-count failures roll back the page, including projection
work. Normal no-op writes still preserve stamps; explicit restamping deliberately changes them
without changing body, identity or tracked history.

## Optional Database Projection Behavior: `dms.DocumentCache`

For descriptors, UUID resolution, cache keys, `DocumentProjectionWork`, and resource/UUID-scope
representation restamps use the owning `bigint DocumentId`, never the compact key. For example,
`DescriptorId = 42` with `DocumentId = 5000000042` materializes the row selected by its document
association, reconstructs original-case URI/body fields, and reads the document version with
the authoritative descriptor timestamp. Restamping document `5000000042` advances its version,
updates that descriptor's version mirror and timestamp, and enqueues work for `5000000042` when
projection is enabled. The compact value `42` remains the resource-FK and expansion-lookup key.

The `dms.DocumentCache` table is always provisioned. Populating and reading its
**materialized JSON projection** remain optional behaviors intended for:
- accelerating GET/query response assembly (skip reconstitution),
- CDC streaming (e.g., Debezium → Kafka), and
- downstream indexing and external integrations.

Its concurrency boundary is intentionally small: correctness and authorization do not
depend on projection. Completeness uses transactionally recorded
`dms.DocumentProjectionWork`, not a periodic source/cache scan. The authoritative
freshness, queue, lifecycle, read-fallback, and recovery behavior is defined in the
[projector/source ADR](cdc/0001-relational-cdc-projector-and-sources.md).

### Canonical enqueue and acknowledgement interaction

The canonical transaction and work requirement commit or roll back together. The
projector materializes outside its acknowledgement transaction and deliberately takes no
write-conflicting `dms.Document` lock as a commit-order fence. It then opens one short
cache-write/acknowledgement transaction that:

1. takes a provider-equivalent shared lock on the singleton `DocumentCacheState` row;
2. verifies lifecycle `Tracking` or `Rebuilding` and a clear cache-ahead latch;
3. classifies current source `S`, optional cache `C`, and optional work `W` in one
   provider-consistent statement snapshot;
4. conditionally performs the monotonic cache write; and
5. conditionally deletes matching work as the final DML operation.

Cache and acknowledgement commit atomically. The transaction does not lock the work row
before accessing cache or parent document rows required by UUID validation and foreign-key
enforcement. Materialization, failure backoff, cancellation, and external I/O hold no
work-row lock.

The classification statement selects an action but does not replace predicates on the
later DML. The cache write repeats the candidate/source/work version predicates, and the
final work delete repeats the work/source/cache version predicates. A concurrent canonical
commit therefore cannot be acknowledged from a stale classification.

The durable classification, not a worker-local candidate, controls behavior:

- current `S = C = W` acknowledges redundant work even if the candidate is stale;
- a stale candidate is never written;
- current `W = S` with cache missing or behind keeps work pending until a current
  candidate succeeds;
- current `C > S` performs no cache/acknowledgement DML and enters the short,
  exclusively-state-locked incident transaction that reclassifies before setting
  `CacheAheadRecoveryRequired`; and
- `W != S`, or missing work for a behind cache, is a work anomaly. Ordinary projection
  performs no cache write or acknowledgement and does not set the cache-ahead latch.

A standalone scrub is admitted only from lifecycle `Tracking` with a clear cache-ahead
latch; any other lifecycle or a latch already set rejects before its O(N) relationship
scan or mutation. Once admitted, it conditionally updates/inserts only current work
requirements so a concurrent newer canonical requirement wins. It may set the latch for
current cache-ahead state but never clears it. A `Rebuilding` coordinator uses the same
conditional work-only repair for mismatched rows in its current bounded source page under
its already-held administrative mutex without invoking the standalone scrub.

The enqueue/acknowledgement races are safe:

- acknowledgement of N before N+1 commit lets N+1 insert/recreate work;
- N+1 advancement before N acknowledgement makes N's conditional delete fail; and
- an uncommitted N+1 racing N acknowledgement serializes into one of those outcomes.

`DocumentProjectionWork` is therefore a short per-document serialization point without
becoming a source-row commit-order fence. Canonical writers may briefly wait on
same-document acknowledgement; projectors may briefly wait on same-document enqueue.
Provider lock-order tests cover update/delete, cache UUID validation, the work foreign
key, and complete-transaction retries.

### Lifecycle and administrative locking

Every cache-write/acknowledgement transaction holds the shared singleton-state lock
through commit. A transition into `Resetting` takes it exclusively, waits for prior cache
transactions, and fences later writes and acknowledgements. The exclusive lock is released
before bounded cache/work clearing begins.

Lifecycle-changing, baseline, rebuild, recovery, clearing, scrub, and
representation-restamp workflows also
use the one shared provider adapter and exact identity defined by the
[projector/source ADR](cdc/0001-relational-cdc-projector-and-sources.md#administrative-serialization-and-state-row-fencing).
PostgreSQL composes the fixed namespace `811646948` and current database OID into the
documented 64-bit advisory-lock key. SQL Server uses the fixed
`EdFi.DMS.DocumentProjection.Administration.v1` resource in the current database with
`@LockOwner = 'Session'` and `@DbPrincipal = 'public'`. Logical target identity,
connection aliases, database names, and mutable source identity never participate.

The dedicated connection holds the mutex across the complete multi-transaction workflow.
Every coordinator-issued lifecycle/latch, clear, seed, scrub, or restamp mutation uses that
same physical database session, with separate short transactions as needed. It does not
transparently reconnect and continue under presumed ownership.
Ordinary writers, projectors, reads, and health checks do not take it. Session loss aborts
the coordinator and rolls back any active transaction on that session; a replacement
reacquires the mutex and revalidates durable lifecycle before repeating or resuming the
explicitly requested operation. No dedicated connection returns to a general pool before
normal explicit release.

Provider implementations use equivalent concrete state-row locks:

- PostgreSQL reads `StateId = 1` with `FOR SHARE` in cache-write/acknowledgement
  transactions and with `FOR UPDATE` in lifecycle-transition or cache-ahead-latch
  transactions.
- SQL Server reads the singleton with an exact-key `HOLDLOCK` shared row lock in
  cache-write/acknowledgement transactions and an exact-key `XLOCK, HOLDLOCK` in
  lifecycle-transition or cache-ahead-latch transactions. These hints deliberately
  override RCSI only for the singleton fence; source/cache/work classification remains
  one locking-free `READ COMMITTED` statement under RCSI.

Both providers acquire the state-row lock first, classify current source/cache/work in one
statement, perform conditional cache DML second, and conditionally delete work last.
Canonical writers retain their existing resource/derived-update, `dms.Document` stamp,
then work-upsert order. Provider-specific integrity locks from cache UUID validation and
foreign keys remain permitted. A deadlock or serialization failure rolls back and retries
the applicable complete canonical or cache/acknowledgement transaction; no implementation
retries only its final work DML.

Optional direct fill uses the same shared state lock and conditional acknowledgement. It
remains best effort and never fails an otherwise successful relational response.

---

## Delete Path (DELETE by id)

1. Resolve `DocumentUuid` → `DocumentId`.
2. Delete the concrete resource row, or the `dms.Descriptor` row for descriptor resources. This fires the resource or descriptor `_Stamp` trigger while `dms.Document` is still present, so the Change Queries tombstone trigger can read `DocumentUuid` and the freshly bumped `ContentVersion`.
3. Delete the corresponding `dms.Document` row. Remaining `ON DELETE CASCADE` paths to
   `dms.DocumentCache` and `dms.DocumentProjectionWork` finalize relational cleanup. The CDC lifecycle consequence is
   defined in the
   [projector/source ADR](cdc/0001-relational-cdc-projector-and-sources.md#cache-backed-reads-and-domain-lifecycle).
4. Rely on FK constraints from referencing resource tables to prevent deleting referenced records.

Steps 2 and 3 execute in this order within the same transaction. The reverse order (deleting `dms.Document` first) is rejected by the resource row’s `ON DELETE RESTRICT` (`NO ACTION` on SQL Server) foreign key. When that key still cascaded, the reverse order silently lost `/deletes` tombstones because the resource row’s `AFTER DELETE` stamping trigger fired after `dms.Document` was already gone, causing its `INNER JOIN dms.Document` to match no rows. See `change-queries.md` §"Cascade-ordering requirement for deletes" and DMS-1180 (`epics/10-update-tracking-change-queries/17-delete-by-id-tombstone-ordering.md`) for the rationale.

Error reporting:
- SQL Server and PostgreSQL will report FK constraint violations. DMS should map the violated constraint name back to the referencing resource (deterministic FK naming) to produce a conflict response comparable to today’s `DeleteFailureReference`.
- Interim behavior: DMS-1010 ships a placeholder name (`"(referenced document)"` / `"(referenced descriptor)"`) in `DeleteFailureReference`; constraint-name-to-resource mapping is implemented by DMS-1011.

---

## Schema Validation (EffectiveSchema)

This redesign treats schema changes as an **operational concern outside DMS**. DMS does not define any in-place schema evolution behavior; instead it validates compatibility **per database** on **first use** of that database connection string:

- Schema provisioning is performed by a separate DDL generation utility that builds the same derived relational model as runtime and emits/provisions dialect-specific DDL (see [ddl-generation.md](ddl-generation.md)).
- Each provisioned database records its schema fingerprint in `dms.EffectiveSchema` + `dms.SchemaComponent`.
- `dms.EffectiveSchema` is a singleton current-state row; DMS reads `EffectiveSchemaHash` (and seed fingerprint columns) from that row.
- When a request is routed to a `DataStore`/connection string, DMS reads that database’s recorded fingerprint **once** (cached per connection string), and uses `EffectiveSchemaHash` to select the matching compiled mapping set.
- If no mapping set is available for that `EffectiveSchemaHash`, DMS rejects requests for that database (other databases can still be served).

This keeps schema mismatch a **fail-fast** condition while avoiding “one mis-provisioned instance prevents the server from starting” in multi-instance deployments.
