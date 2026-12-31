# Update Tracking: Representation `_etag/_lastModifiedDate` + Change Queries `ChangeVersion`

## Status

Draft. This document is the normative design for:

- serving `_etag` / `_lastModifiedDate` as resource-state-sensitive metadata, and
- enabling Ed-Fi Change Query APIs by stamping the global monotonic `ChangeVersion` that those APIs filter on (the API endpoints themselves are defined in [change-queries.md](change-queries.md)).

## Motivation

The backend redesign needs resource-state-sensitive metadata:

- `_lastModifiedDate` and `ChangeVersion` MUST change when the full resource-state representation
  changes, including when referenced identity values change.
- `_etag` MUST change whenever the served byte-representation changes. It is derived from
  `ContentVersion` (which tracks resource-state change) **and** a `variantKey` that distinguishes
  the byte-affecting representation selectors (response format/media type, active readable profile,
  `link` mode, and response content coding). Unlike `_lastModifiedDate`/`ChangeVersion`, `_etag` is therefore
  representation-sensitive: two representations of the same stored state that differ in served bytes
  (e.g. different readable profiles, links on vs. off, or identity vs. gzip coding) MUST carry different `_etag` values, as
  required for RFC 9110 §8.8.1 strong validators.
  Descriptor writes keep the stored identity components (stored wins), so an unchanged identity,
  including a casing-only change, never stamps. Accepted descriptive changes receive normal
  stamps; unchanged descriptor bodies preserve stamps and ETags.
- Ed-Fi Change Query APIs depend on a global monotonic `ChangeVersion`.

This redesign accomplishes indirect-update semantics without a reverse-edge table by:

- persisting referenced identity values as local columns alongside every `..._DocumentId` reference, and
- using provider-specific full-composite FK actions: PostgreSQL uses `ON UPDATE CASCADE` for abstract or transitively
  mutable concrete targets (otherwise `ON UPDATE NO ACTION`); SQL Server retains native cascades and applies safe
  full-composite `ON UPDATE NO ACTION` convergence cuts under [sql-server-pruning.md](sql-server-pruning.md).

Those referrer updates naturally trigger the same stamping rules as “direct” writes.

## Requirements and non-goals

### Requirements

1. **Correctness**: `_lastModifiedDate` and `ChangeVersion` MUST change when the full
   resource-state representation changes. `_etag` MUST change whenever the served byte-representation
   changes — i.e. on resource-state change **and** on any change to the representation selectors
   (format, readable profile, `link` mode, content coding).
2. **RFC 9110 validator semantics**: `_etag` is served as a strong validator (RFC 9110 §8.8.1),
   unquoted in the `_etag` body field, quoted as an entity-tag in the `ETag` header (RFC 9110
   §8.8.3), and never `W/`-prefixed. `If-Match` uses strong comparison and `If-None-Match` uses weak
   comparison (RFC 9110 §8.8.3.2). Write-side comparisons use the tag's **state-significant
   projection** — `ContentVersion` and `schemaEpoch`; the `format`, `profileCode`, `linkFlag`, and
   `contentCoding` components are excluded (see "ETag preconditions"). Weak validators cannot satisfy `If-Match`
   and are not emitted.
3. **Change Queries alignment**: `ChangeVersion` MUST be a global, monotonically increasing `bigint`.
4. **Cross-engine**: must work on PostgreSQL and SQL Server.
5. **Optimistic concurrency**: `If-Match` must be resource-state-sensitive.
6. **ODS watermark-only compatibility**: `ChangeVersion` MUST be unique per representation change so clients can safely persist only the max `ChangeVersion` as their watermark.

### Non-goals

- **As-of snapshots**: Change Queries return current representations whose `ChangeVersion` falls in the requested window (matching ODS behavior), not historical representations.
- **Lossless event sourcing**: this design does not attempt to return every intermediate update for a document within a window.

## Core concepts

### Representation tracking metadata

Each persisted document maintains two representation stamps in the same transaction:

- `dms.Document.ContentVersion` (`bigint`, globally monotonic), the version used for locks,
  optimistic concurrency and projection enqueueing, mirrored to the resource root or descriptor
- `<root>.ContentLastModifiedAt` (or `dms.Descriptor.ContentLastModifiedAt`), the authoritative
  UTC timestamp, whose provider precision is retained in storage and whose whole-second UTC
  formatting supplies `_lastModifiedDate`. `dms.Document` does not store this timestamp.

The same owner also stores `<root>.ContentCreatedAt` (or `dms.Descriptor.ContentCreatedAt`), the
UTC creation time of the current resource lifetime. It is owner metadata, not a representation
stamp: it is set once when the owner row is inserted and follows the rules in "Creation time
(normative)" below. Child/collection tables, `_ext` tables and `dms.Document` do not store it.

Note: `dms.Document` also carries metadata used by other subsystems (e.g., `CreatedByOwnershipTokenId` for ownership-based authorization; see `auth.md`). Update-tracking rules defined in this document are unchanged by those additional columns.

These are the source of truth for:

- API `_lastModifiedDate`
- per-item `ChangeVersion` (for Change Queries)

API `_etag` is derived from `dms.Document.ContentVersion` and the response `variantKey`, as
specified in "Serving API metadata (normative)" below. It is **not** a hash of the resource-state
JSON.

### Content stamps and identity-projection changes

There is no separate document-level stamp for identity projection changes. When those changes
alter the stored representation, including changes caused by cascaded updates to
identity-component reference identity storage columns (see [key-unification.md](key-unification.md)),
the same `ContentVersion` and `ContentLastModifiedAt` stamps are updated.

### Compact descriptor keys and stamp ownership (DMS-1404)

`dms.Descriptor.DescriptorId` is a native independently generated `int` primary key.
`DocumentId` is its unique non-null `bigint` association to the owning document. Stored
resource descriptor FKs and URI projection joins use the compact key; document stamps,
UUID lookup, locks, cache/projection work and representation restamping use `DocumentId`.
Updating or restamping an existing descriptor preserves both IDs and touches the correct
descriptor stamp owner through its document association even when the values differ.

`dms.Document.ContentVersion` remains authoritative for version checks. On insert, the
owner document allocates the version; the descriptor trigger copies that version and generates
`dms.Descriptor.ContentLastModifiedAt`. Changed stored representation fields advance the document
version and update the descriptor's version mirror and authoritative timestamp in one transaction.
SQL Server pairs descriptor `inserted`/`deleted` rows by `DescriptorId` while locating the document
and stamp owner through `DocumentId`. The composite `FK_Descriptor_DocumentResourceKey
(DocumentId, ResourceKeyId)` rejects descriptor `ResourceKeyId` drift from the document and is
the safety-net FK, with `RESTRICT` on PostgreSQL and `NO ACTION` on SQL Server. Delete the
descriptor before its owning document in the same transaction so stamping and tombstone
capture can read the document metadata before it is removed.

There is no live descriptor discriminator or physically stored URI. URI consumers reconstruct
the whole `Namespace + '#' + CodeValue`; SQL Server's non-persisted computed `Uri` and `UriLowered`
exist for indexing. A POST matched by the lowered-URI descriptor probe, and a PUT whose identity
the database treats as unchanged (casing, SQL Server collation aliases, re-split components),
keep the stored `Namespace` and `CodeValue`. An unchanged identity therefore produces no stamp,
ETag change or tracked change; descriptive and date changes stamp normally. A PUT with a
different identity returns 400 without stamping.

Cache materialization reconstructs original-case URI content while source metadata and work
remain document-keyed. Resource-scope and UUID-scope representation restamps likewise retain
document ownership. Unequal-ID regressions cover exact document/descriptor stamps and work
for both engines under the combined schema.

[DMS-1401](../epics/21-storage-reduction/16-drop-document-content-last-modified-at.md)
removes the document timestamp and establishes root/descriptor timestamp authority. At the
historical DMS-1404 handoff, the working fresh-schema RI runtime, regenerated fixtures, reusable
descriptor catalog assertions and working load/copy tooling still had both document stamp columns.
The planned combined template rebuild/source-restore matrix and consumer-pin updates belong
to DMS-1401 and precede its closure; they are deferred from DMS-1404 closure. Both stories kept
the 8.1.0 mapping version `v3` (8.1.1 uses `v4`), so deliberately reprovision old physical schemas, and defer template-backed
deployment until compatible rebuilds pass catalog checks. See the
[reprovisioning and handoff guide](../../../../docs/RELATIONAL-BACKEND.md#descriptor-catalog-checks-and-template-handoff).

### Global sequence

All version stamps are allocated from a single global sequence:

- PostgreSQL: `nextval('dms.ChangeVersionSequence')`
- SQL Server: `NEXT VALUE FOR dms.ChangeVersionSequence`

See [data-model.md](data-model.md) for the sequence DDL.

## Stamping rules (normative)

### What counts as a representation change?

A document's full resource-state representation changes when any of the following occur:

- the document’s own persisted scalar/collection content changes (root/child/extension tables), or
- any referenced document’s identity values embedded in the representation change, which is realized as an FK cascade update to the document’s stored reference identity storage columns (canonical under key unification; see [key-unification.md](key-unification.md)).

A successful update request that results in **no persisted row changes** is **not** a representation change. In that
case, `ContentVersion` and `ContentLastModifiedAt` MUST remain unchanged. `ContentCreatedAt` never
changes on update (see "Creation time" below).

### What counts as an identity projection change?

A document’s identity/URI projection changes when any identity component changes, including:

- scalar identity columns on the root table, and
- reference identity values stored alongside identity-component references (because those values participate in the document’s identity projection; canonical under key unification; see [key-unification.md](key-unification.md)).

### Stamp updates

When a document’s **representation changes**, in the same transaction:

- set `dms.Document.ContentVersion = next ChangeVersionSequence value`
- copy that version to the resource root or `dms.Descriptor` by `DocumentId`
- generate authoritative `ContentLastModifiedAt` on that owner (`now()` on PostgreSQL,
  `SYSUTCDATETIME()` on SQL Server). No document timestamp is read or written.

A document is stamped once for the consecutive statements of a transaction that touch only it.
The first stamp records a marker (the transaction, the document and the version). A later trigger
firing whose rows all belong to that document returns without stamping while `dms.Document` still
holds that version. The version is therefore allocated at the first of those statements, not the
last. [change-queries.md](change-queries.md) §"Concrete-resource version mirror and authoritative
timestamp" holds the marker contract. A document is stamped again in the same transaction:

- by a firing that writes a tracked-change row (a root delete, or an identity change of a root that
  tracks key changes), which always takes a version of its own;
- after the transaction has stamped another document in between, because the marker holds one
  document;
- by a statement that changes rows of several documents. One exception: on PostgreSQL the root
  trigger fires once per row, so a statement over several roots does not stamp again the root that
  holds the marker when it reaches that root first.

The API's write path stamps the resource documents it creates. It allocates the version in the statement that
inserts `dms.Document` and sets the owner's stamps in the statement that inserts the owner row. Before it
touches a resource table it records a second marker. On PostgreSQL that marker is the transaction-local
settings `dms.writer_transaction` and `dms.writer_document`; a third one, `dms.writer_version`, only carries
the version to the statement that inserts the owner row. On SQL Server it is the session context keys
`dms.WriterTransactionId`, `dms.WriterDatabaseId` and `dms.WriterDocumentId`. A firing for added rows that all
belong to that document of that transaction (and database) returns at once. Any other firing does not match the
marker and stamps as described above, so direct SQL needs to know nothing about it. Direct SQL MUST NOT set
these names.

An UPDATE or DELETE never matches this marker, whoever sends it. For an update the write path compares the
request with the stored rows as well, but only to leave out statements that change nothing. The two
comparisons can disagree, for example about a decimal that the column rounds, and the trigger then decides on
the values the columns hold: an update that changes none of them leaves the stamps alone.

On SQL Server every table has one stamping trigger for all three operations. Those of the resource tables
declare no table variable, which SQL Server would set up on every firing, also one that returns at once.

Every owner timestamp a stamping trigger writes in one transaction uses one value. PostgreSQL's
`now()` is the transaction start time. SQL Server reads `SYSUTCDATETIME()` at the transaction's
first trigger stamp, stores it in the session context keyed by `CURRENT_TRANSACTION_ID()`, and every
later trigger stamp in that transaction reuses it; a new transaction never matches the stored key,
so it reads the clock again.

When a document’s **identity projection changes**, the change is stamped through the representation
rules above when it changes stored resource state. No additional `dms.Document` columns are written
for identity tracking.

### Initialization on insert (normative)

Inserting a new document is a representation change (and also an identity projection change).
The `dms.Document` default allocates one new `ChangeVersionSequence` value per inserted row; for a
resource document that the API creates, the write path allocates it in the same statement instead.
Inserting its resource root or descriptor copies that existing version without a second allocation
and initializes the authoritative owner timestamp in UTC. The same owner insertion sets
`ContentCreatedAt` and the initial `ContentLastModifiedAt` from one database timestamp, so the two
values are equal on a newly created owner. The two stored initial values MUST come from one clock
reading: column defaults only satisfy `NOT NULL`, and the insert stamp overwrites both. Both rows are created in one transaction. Child/extension inserts
change an existing representation; they never set the root's `ContentCreatedAt`. In the creating
transaction they find the marker the root insert or the write path recorded and allocate nothing, so
a resource created with child or `_ext` rows commits with the version its document row allocated. In a
later transaction they allocate a fresh version normally. When a trigger stamped the new root, a stamp
that does follow in the creating transaction, such as a key change, reuses the transaction's timestamp
(see "Stamp updates"), so the two values still commit equal on both engines. The write path sends no
such statement after a create.

Direct SQL MUST create both rows in one transaction too, or stamp the document itself. A resource
root inserted for a `dms.Document` row that an earlier transaction committed copies that row's
version as well, so the document keeps a version that Change Query clients may already have read
past. SQL that cannot create both rows in one transaction MUST set `dms.Document.ContentVersion` to
the next `ChangeVersionSequence` value in the transaction that inserts the root, before the insert.
A value set after the root insert does not reach the root's `ContentVersion`.

A constant default (e.g., `DEFAULT 1`) is not compatible with the uniqueness/monotonicity requirements for `ChangeVersion` and MUST NOT be treated as correct initialization.

Notes:

- Multiple updates to the same `DocumentId` in one transaction may allocate multiple sequence values; the only required property is that the final committed stamps are monotonic and correct. The stamp marker removes most of them (see "Stamp updates"). Through the API two cases remain: a PUT that changes the identity and also removes collection or extension rows allocates two versions, and on PostgreSQL a PUT whose identity change cascades to other documents and that also adds or changes its own collection rows allocates one version more than the documents it changes.
- FK-cascade updates to reference identity storage columns MUST cause stamping (the database update itself triggers the same table triggers as a direct UPDATE; under key unification, per-site binding aliases recompute automatically). A cascade firing allocates no further version only when the marker still names the document it reaches, the firing touches only that document, and it writes no key-change row. Otherwise it stamps as before.
- A successful no-op update path (request accepted, but no stored/writable row values changed) MUST NOT allocate new content stamps.
- For watermark-only compatibility, allocating stamps must be **per-document**, not “one stamp for the whole statement”:
  - when a trigger stamps N `dms.Document` rows, it MUST allocate N distinct `ChangeVersionSequence` values (one per affected `DocumentId`).
  - SQL Server: do **not** assign `NEXT VALUE FOR dms.ChangeVersionSequence` to a variable and reuse it; use `NEXT VALUE FOR dms.ChangeVersionSequence` directly in the `UPDATE` that stamps `dms.Document` (and dedupe `DocumentId`s so each document is updated once per trigger execution).

### Creation time (normative)

`ContentCreatedAt` on the resource root or `dms.Descriptor` records when the current resource
lifetime began:

- It is set only by owner insertion, as described in "Initialization on insert" above. A
  client-supplied or directly inserted value is overwritten by the stamping trigger.
- It never changes during the resource's lifetime. PUT, POST-as-update, root/child/extension
  changes, reference-identity cascades, no-op writes and representation restamping all preserve it.
- It takes no part in no-op or representation comparisons. A change to `ContentCreatedAt` alone is
  not a representation change: it allocates no `ContentVersion`, leaves `ContentLastModifiedAt`
  unchanged and writes no tracked-change row.
- It is not client-writable and does not appear in resource JSON, `_etag` or `_lastModifiedDate`.
- Deleting a resource ends its lifetime. Recreating the same natural key creates a new document and
  owner row with a new `ContentCreatedAt`.

### Projection work follows every committed content stamp

When `dms.DocumentCacheState.ProjectionLifecycleState` is `Tracking`, `Resetting`, or
`Rebuilding`, the provider `dms.Document` enqueue trigger records the inserted or changed
`ContentVersion` in `dms.DocumentProjectionWork` in the same transaction. It preserves one
coalesced current requirement per document. In `Disabled`, it records no projection work.
The trigger requires exactly the `StateId = 1` lifecycle row. A missing singleton or an
unreadable/invalid lifecycle fails the canonical transaction and is never interpreted as
`Disabled`.

This rule applies to every supported path that initializes or changes `ContentVersion`:

- direct root, child, and extension writes;
- set-based `*_Stamp` trigger updates;
- propagated reference-identity cascades;
- descriptor writes;
- out-of-band representation restamping; and
- multi-document/bulk stamping.

A no-op write that does not change `ContentVersion` does not enqueue. A canonical delete
cascades any pending work. In every enqueue-enabled lifecycle state, failure to insert or
advance the required work rolls back the complete transaction, including the content
stamp and all associated resource/derived changes. The application never retries only the
enqueue after commit; retryable provider failures replay the complete canonical
transaction.

On SQL Server, indirect `*_Stamp` updates depend on the server-level nested-trigger
setting. DMS validates `sys.configurations.value_in_use = 1` when initializing a target
execution context and before activation from `Disabled`; generated stamping triggers do
not recheck it. Changing the setting after successful validation while lifecycle is
enqueue-enabled is unsupported in v1 and can allow an indirect stamp to commit without its
required work. Validation and the unsupported-change boundary are owned by
[`cdc-streaming.md`](cdc/cdc-streaming.md#configuration-and-projection-target-selection).

Projection work is current-state materialization inventory. It is not Change Query
history, does not change `ChangeVersion` semantics, and is not returned by any Change
Queries endpoint.

## Serving API metadata (normative)

For a document `P`, `owner` is its compiled resource root or `dms.Descriptor`, joined by
`DocumentId`:

- `_lastModifiedDate(P) = formatUtcWholeSeconds(owner.ContentLastModifiedAt)` using
  the existing DMS `yyyy-MM-ddTHH:mm:ssZ` representation; fractional seconds are discarded
  without rounding
- `ChangeVersion(P) = dms.Document.ContentVersion`
- `_etag(P)` is composed, not hashed:

  ```
  _etag-value = ContentVersion(P) "-" variantKey
  ETag header = DQUOTE _etag-value DQUOTE      ; quotes are HTTP framing only
  ```

  - `ContentVersion(P) = dms.Document.ContentVersion`, serialized as an **opaque string** (never
    interpreted numerically by server or client).
  - `variantKey` is the deterministic representation token defined in "`variantKey` encoding"
    below. It makes `_etag` distinct per served byte-representation, satisfying RFC 9110 §8.8.1
    strong-validator semantics.
  - `_etag` MUST be computed with **no document hashing and no representation readback**: it is a
    string composition of the stored `ContentVersion` counter and precomputed representation tokens.
    Obtaining the counter itself may cost a single lightweight scalar `ContentVersion` read on the
    write path — read after every table mutation, in the persistence layer, because child-table stamp
    triggers can bump the root document's `ContentVersion` after its own INSERT (see the ContentVersion
    ADR's 2026-07-08 final-`ContentVersion`-read amendment). That scalar read is deliberately *not* the
    hydrate-materialize-hash readback of the document that this design eliminates.

This design does not compute `_etag` from the document body or from dependency scans at read time.
Representation-state change is tracked by stored `ContentVersion`; `ContentLastModifiedAt` supplies
the representation's `_lastModifiedDate` payload metadata. `_etag` additionally reflects the
representation selectors via `variantKey`.

When an API read uses `dms.DocumentCache`, it applies the same rule: compose the
request-specific validator from the cached `ContentVersion` and the active request
`variantKey`; API reads do not use `StreamEtag`. The fixed CDC representation and
`StreamEtag` materialization are owned by the
[projector/source ADR](cdc/0001-relational-cdc-projector-and-sources.md#cached-document-contract),
and stream compatibility, correction, and consumer behavior are owned by the
[topic/message ADR](cdc/0002-kafka-topic-and-message-contract.md#v1-compatibility-and-corrective-republishes).

### `variantKey` encoding (normative)

`variantKey` is a dot-delimited, fixed-order, lowercase ASCII token of five always-present
components. All characters are drawn from `[a-z0-9_]` plus the `.` separator — all valid `etagc`
characters (RFC 9110 §8.8.3); it contains no `"` or `\`.

```
variantKey = schemaEpoch "." format "." profileCode "." linkFlag "." contentCoding
```

1. **`schemaEpoch`** — the first 8 lowercase hex characters of the in-force `EffectiveSchemaHash`.
   Captures the schema's rendering inputs (resource field set/ordering). A schema change rotates this
   segment, correctly invalidating prior `_etag` values whose bytes are no longer reproducible.
2. **`format`** — a stable code for the response media type from a fixed server-side registry
   (`j` = `application/json` today; reserve e.g. `x` for XML). MUST NOT be derived from the raw
   media-type string at runtime.
3. **`profileCode`** — `_` when no readable profile applies; otherwise the first 8 lowercase hex
   characters of `SHA-256(UTF-8(profileName "\n" projectionRevision))` — a hash of the readable
   profile's *name* and the server's projection revision, never the document. The revision increments
   when a release changes what a profile leaves out of a response under an unchanged definition; it
   covers changes to the server's projection logic only. Editing a profile's definition in the
   Configuration Service under the same name changes neither `profileCode` nor `schemaEpoch`, so a tag
   served before the edit still matches. This hashes only the profile name and the revision number,
   never the representation, so it upholds the no-representation-hash rule; it is deterministic and
   stable across processes and engines, and needs no profile catalog to enumerate. (See the
   ContentVersion ADR's 2026-07-08 `profileCode`-hash and 2026-11-30 projection-revision amendments;
   the earlier "compile-time index" form was never implemented because a `MappingSet` exposes no
   enumerable profile catalog.)
4. **`linkFlag`** — `l` when `DataManagement:ResourceLinks:Enabled` is true, `n` when false.
5. **`contentCoding`** — a stable code for the selected HTTP response content coding: `i` =
   identity, `b` = Brotli (`br`), and `g` = gzip. Selection comes from the registered ASP.NET Core
   response-compression provider; any additional provider requires a registered stable code.

Examples: identity `_etag` body value `5-a1b2c3d4.j._.l.i`, header
`"5-a1b2c3d4.j._.l.i"`; gzip `_etag` body value `5-a1b2c3d4.j._.l.g`, header
`"5-a1b2c3d4.j._.l.g"`.

The server MUST recompute the full `_etag` deterministically from request context (negotiated
format, profile in effect, `link` mode, and content coding) plus the loaded schema at read response
and write response, with **no document hashing and no representation readback**. Write responses
use the identity-coding variant because they carry no encoded resource representation. The
only database access the tag requires is obtaining the stored `ContentVersion` counter it composes
over — already loaded with the row on the read path, a single lightweight scalar read in the
persistence layer on the write path (see "Serving API metadata"), and the locked-row read for a
write precondition — never a hydrate-materialize-hash readback of the document. Conditional-read
`If-None-Match` compares the full served tag; write-side `If-Match` compares only
the **state-significant projection** (`ContentVersion` and `schemaEpoch`; `format`, `profileCode`,
`linkFlag`, and `contentCoding` excluded) — see "ETag preconditions".

## Change Query candidate selection (cross-reference)

Change Query candidate selection is defined in [change-queries.md](change-queries.md). In summary:

- The per-resource `ContentVersion` mirror on each `StorageKind = RelationalTables` root and on `dms.Descriptor` is what resource and descriptor `?minChangeVersion=X&maxChangeVersion=Y` reads filter on.
- Per-resource `tracked_changes_<schema>.<resource>` tables and the shared `tracked_changes_edfi.Descriptor` back the `/deletes` and `/keyChanges` endpoints; they are populated by the same `*_Stamp` triggers that stamp `dms.Document` (extended with `DocumentStamping.ChangeTracking`).
- Shared descriptor history routes by compile-time qualified `ResourceKeyId` with
  `(ResourceKeyId, ChangeVersion)` indexing. It retains owning `DocumentId`, UUID and old/new
  namespace/code snapshots without a live-owner FK, so type and identity survive deletion.
  Resource history captures descriptor-valued identities by joining stored `Int32` values to
  `dms.Descriptor.DescriptorId`. Recreation checks and custom-view descriptor comparisons use the
  lowered whole URI plus `ResourceKeyId`; namespace authorization is unchanged.
- Abstract identity discriminator storage, union-view outputs and authorization are unchanged.
- `/availableChangeVersions` is served by `GetMaxChangeVersion` (`"dms"."GetMaxChangeVersion"()` in PostgreSQL, `[dms].[GetMaxChangeVersion]` in SQL Server).

`update-tracking.md` owns the document-version and authoritative owner-timestamp stamping contract and how `_etag` / `_lastModifiedDate` are derived. It does not own the SQL or storage shape of candidate selection.
The projection enqueue consequence of a stamp is described above; its table, trigger, and
acknowledgement contracts are owned by
[`data-model.md`](data-model.md#5a-dmsdocumentprojectionwork-always-provisioned-durable-projection-work)
and the
[projector/source ADR](cdc/0001-relational-cdc-projector-and-sources.md#transactional-enqueue).

## ETag preconditions (`If-Match` and `If-None-Match`)

With stored representation stamps:

Comparison basis summary:

| Surface | Comparison function | `ContentVersion` | `schemaEpoch` | `format` | `profileCode` | `linkFlag` | `contentCoding` | Failure / match result |
|---|---|---|---|---|---|---|---|---|
| Served `_etag` / `ETag` emission | N/A; compose full strong validator | Included | Included | Included | Included | Included | Included | Distinct tag per served byte-representation |
| Conditional GET `If-None-Match` | RFC weak comparison against full served tag | Significant | Significant | Significant | Significant | Significant | Significant | Any match returns `304` |
| Write `If-Match` | RFC strong comparison over state-significant projection | Significant | Significant | Ignored | Ignored | Ignored | Ignored | Mismatch returns `412` |
| Write `If-None-Match` (any value, including `*`; POST, PUT, DELETE) | Header ignored (DMS-1576) | Not compared | Not compared | Not compared | Not compared | Not compared | Not compared | No effect; the request proceeds as if the header were absent (POST upserts) |
| Bare `If-Match: *` | Existence precondition | Not compared | Not compared | Not compared | Not compared | Not compared | Not compared | Missing current representation returns `412` |

- GET returns `_etag` as `"{ContentVersion}-{variantKey}"` for the representation actually served
  (see "Serving API metadata"). It is a strong validator under RFC 9110 §8.8.1.
- Conditional GET evaluates `If-None-Match` only after authorization and other normal request checks
  would permit a successful response. It uses RFC 9110 §8.8.3.2 weak comparison against the **full
  served tag**, including `format`, `profileCode`, `linkFlag`, and `contentCoding`; any matching list
  member returns `304 Not Modified` with the current `ETag`, as specified by RFC 9110 §13.1.2.
  When response compression is enabled, ETag-bearing `200` and `304` responses include
  `Vary: Accept-Encoding`.
- PUT/DELETE validates `If-Match` using strong comparison over the tag's **state-significant
  projection**. The backend reads the current `ContentVersion` and composes the expected tag from
  the request's `variantKey`, then compares it to the client's `If-Match` while **ignoring the
  `format`, `profileCode`, `linkFlag`, and `contentCoding` components** — these encode only how the
  representation is rendered, filtered, or transferred, never resource state. The compared components
  are `ContentVersion` and `schemaEpoch`. `profileCode` is **not** significant (amended 2026-07-04):
  a profiled or cross-profile `If-Match` matches whenever `ContentVersion` and `schemaEpoch` agree,
  matching legacy ODS/API behavior — a readable profile filters the response body but does not alter
  the resource-state concurrency validator. A mismatch on any compared component returns `412`. (The
  served `ETag` still carries the full `variantKey`; only the write-time comparison is projected, so
  conditional-GET / `If-None-Match` caching stays byte-correct.) A client presents the `_etag` it
  obtained for the representation it is acting on.
- `If-None-Match` is a conditional-read (GET) validator only (DMS-1576). POST, PUT, and DELETE ignore
  it, whatever its value, and proceed as if it were absent; the handlers log the ignored header at
  `Debug` (method and trace id, not the value). This matches the legacy ODS/API, and it lets a client
  that sends `If-None-Match: *` on every POST upsert existing records. There is no write create-guard.
- A bare, unquoted `If-Match: *` is not an opaque tag but an RFC 9110 §13.1.1 wildcard existence
  precondition (amended 2026-07-05): it is satisfied whenever a current representation of the target
  exists (any `ContentVersion`, no projection comparison) and returns `412` when none exists. For
  PUT and DELETE this is the one case where a missing target returns `412` instead of `404`; a POST
  upsert that resolves to an insert (no current representation) likewise returns `412`. Only the
  bare, unquoted `*` is the wildcard — a quoted `"*"` is treated as an ordinary opaque tag.
- On GET, a bare, unquoted `If-None-Match: *` is the inverse RFC 9110 §13.1.2 existence precondition:
  it returns `304` when the target exists. A quoted `"*"` is an ordinary opaque tag. It has no effect
  on a write.
- On input the server accepts an unquoted `If-Match` value as equivalent to the same value quoted
  (amended 2026-07-05, for legacy ODS/API compatibility). Emitted `ETag` headers remain quoted and
  `W/` weak tags remain rejected by `If-Match`; conditional-GET `If-None-Match` accepts them for weak
  comparison.
- No dependency locking is required for correctness because indirect impacts are realized as local updates that bump the same representation stamp.

## Retention and `oldestChangeVersion`

`oldestChangeVersion` is a floor: a client requesting any window `[min, max]` with `min < oldestChangeVersion` is asking for change history that may no longer be complete and should resync.

**v1 behavior:** `oldestChangeVersion = 0`, matching ODS. DMS does not automate retention pruning of `tracked_changes_*` tables in v1; see [change-queries.md](change-queries.md) §"Operational considerations: tracked-change table volume" for the manual truncation guidance DMS inherits from ODS, and the trade-off (loss of visibility into deletes and key-changes that predate the truncation point).

The resource-table `ContentVersion` mirror is excluded from any retention concept by design. The mirror always reflects current state; there is no retention shape on it, and no `/deletes` / `/keyChanges` semantic it could fail to honor.
