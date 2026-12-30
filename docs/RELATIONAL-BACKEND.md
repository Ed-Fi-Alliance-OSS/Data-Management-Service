# Relational Backend Developer Guide

This is a developer runbook for the **relational backend** — the tables-per-resource
storage model for the Ed-Fi API (DMS). It explains how to provision a database for a
given effective schema, how DMS validates that schema on first use, how to debug the
write/read paths and update tracking, and how to run the relevant tests locally.

It is a hub: the deep design rationale lives under
[`reference/design/backend-redesign/design-docs/`](../reference/design/backend-redesign/design-docs/overview.md),
and command/option details live in the
[`api-schema-tools` CLI README](../src/dms/clis/EdFi.DataManagementService.SchemaTools/README.md).
This guide ties those together for day-to-day work and links to them rather than
restating them.

## Contents

- [1. Overview](#1-overview)
- [2. Provisioning a database for an effective schema](#2-provisioning-a-database-for-an-effective-schema)
- [3. Schema-fingerprint validation — how DMS validates schema on first use](#3-schema-fingerprint-validation--how-dms-validates-schema-on-first-use)
- [4. Debugging the write/read paths and update tracking (stored stamps)](#4-debugging-the-writeread-paths-and-update-tracking-stored-stamps)
- [5. Mapping packs (optional)](#5-mapping-packs-optional)
- [6. Running the relevant tests locally](#6-running-the-relevant-tests-locally)
- [7. E2E setup/teardown and the "no hot reload" rule](#7-e2e-setupteardown-and-the-no-hot-reload-rule)

## 1. Overview

The **relational backend** is the DMS storage model. It derives a dedicated set of tables,
views, constraints, and triggers **per resource** from the effective schema (the normalized
combination of the core `ApiSchema.json` plus any extension schemas).

For the design rationale, start with these:

- [`overview.md`](../reference/design/backend-redesign/design-docs/overview.md) — the redesign at a glance
- [`data-model.md`](../reference/design/backend-redesign/design-docs/data-model.md) — the relational schema (`dms.*` core tables, per-resource tables, descriptor projections)
- [`ddl-generation.md`](../reference/design/backend-redesign/design-docs/ddl-generation.md) — deterministic DDL and create-only provisioning semantics
- [`cdc-streaming.md`](../reference/design/backend-redesign/design-docs/cdc/cdc-streaming.md) — DocumentCache configuration, projection, readiness, CDC admission, and operations
- [`new-startup-flow.md`](../reference/design/backend-redesign/design-docs/new-startup-flow.md) — how the service starts up against a provisioned database

### Compact descriptor storage (DMS-1404)

Descriptors have two independent keys:

| Key | Storage and use |
|---|---|
| `DescriptorId` | Native `int` primary key on `dms.Descriptor`; PostgreSQL `GENERATED ALWAYS AS IDENTITY` with its own backing sequence, SQL Server `IDENTITY(1,1)`. Every stored descriptor reference is `Int32` and targets this key, including collections, extensions, copied reference identities, and composite keys. |
| `DocumentId` | Unique, non-null `bigint` association to `dms.Document`; used for UUID lookup, locks, concurrency, paging, cache/projection work, and representation restamping. Updates preserve both keys. |

`ResourceKeyId` (`smallint`) identifies the qualified descriptor type. The composite
`FK_Descriptor_DocumentResourceKey (DocumentId, ResourceKeyId)` references the owning document's
`(DocumentId, ResourceKeyId)`, so the database rejects a type key that differs from the
document's. It uses `RESTRICT` on PostgreSQL and `NO ACTION` on SQL Server. Live descriptors
have no `Discriminator` and no physically stored `Uri`.

On SQL Server, `Namespace` and `CodeValue` carry the DMS identity collation
(`SQL_Latin1_General_CP1_CI_AS`) independent of the database default. SQL Server also defines a
non-persisted, non-indexed `Uri AS ([Namespace] + N'#' + [CodeValue])` that reconstructs the
whole URI. PostgreSQL components use the database-default collation.

`UX_Descriptor_UriLowered_ResourceKeyId` enforces uniqueness over the lowered whole
`Namespace + '#' + CodeValue` within a type, so case variants of one URI cannot coexist on either
engine. It is the only descriptor URI index, and it introduces no component-wise uniqueness:

- PostgreSQL indexes `(lower(("Namespace" || '#' || "CodeValue") COLLATE "pg_c_utf8"), "ResourceKeyId")`,
  pinning the folding collation instead of following the database default. It adds no column.
- SQL Server defines non-persisted
  `UriLowered AS LOWER(([Namespace] + N'#' + [CodeValue]) COLLATE SQL_Latin1_General_CP1_CI_AS)`
  and indexes `(UriLowered, ResourceKeyId)`.

Descriptor writes, descriptor references and descriptor-valued query filters whose values contain
the NUL character are rejected with HTTP 400 keyed by the offending field path.

For resource and descriptor POST and PUT requests, malformed JSON syntax or invalid UTF-8 bytes
take precedence over a duplicate property. For syntactically valid JSON encoded as valid UTF-8,
DMS scans sibling property names before decoding string values. At the first exact or case-only
repeat, DMS returns HTTP 400 with the path of the second occurrence, using its submitted spelling
(for example, `$.SchoolId` when `SchoolId` follows `schoolId`). This applies even if a string
value or a later property name contains an unpaired-surrogate escape such as `\uD800`.

If the scan encounters such an escape in a property name before finding a duplicate, the
malformed-body 400 message names the containing object's path. If the scan finishes without a
duplicate and decoding a string value encounters the escape, the message names the value's path.

Reference resolution and descriptor-valued query filters use the lowered-URI natural-key probes,
which return both IDs in one lookup and fold case in SQL; original-case responses reconstruct
the whole string. Resource POST target detection
uses the natural-key columns of the resource, and descriptor POST detects its target with the
same lowered-URI probe; descriptor PUT addresses its target by document UUID and uses the probe
only for its identity verdict. Core computes no UUIDv5 referential ids, and DMS DDL creates no
`dms.ReferentialIdentity` table, no referential-identity triggers, no `dms.uuidv5` function and
no PostgreSQL `pgcrypto` extension. DMS never drops `pgcrypto`; the Configuration Service creates
its own. On SQL
Server, a resource's own identity values, including the values of the references that are part
of it, and the string values that identify collection items keep their stored casing on POST and
PUT when they are equal under the identity comparer (`OrdinalIgnoreCase`). Values inside other
references, including the references that identify collection items, are stored as sent.
Descriptor POST and PUT keep the stored `Namespace` and `CodeValue` on both engines when the
database treats the request's identity as the stored one: a case variant on either engine, and
on SQL Server also a collation alias such as `ß`/`ss`. A casing-only descriptor re-POST is a
no-op, and a PUT that changes only the identity's casing returns 204 without changes. Abstract
identity discriminators and union-view discriminator outputs remain unchanged.

**Rollback boundary.** From DMS-1454 on, descriptor writes write no RI rows, so descriptor RI
rows in a database written by DMS-1454 or later are absent or stale. From DMS-1456 on, the
database has no `dms.ReferentialIdentity` table at all. Every earlier build, including the
DMS-1451 to DMS-1453 checkpoints and 8.0.x, matches descriptor POSTs through RI, and builds before
DMS-1456 maintain resource RI rows through triggers. Running any of them against a database
written by DMS-1454 or later, including one provisioned by DMS-1456 or later, requires
reprovisioning it with that build or a designed RI backfill.

The regenerated [DS 5.2 artifacts](../src/dms/backend/Fixtures/authoritative/ds-5.2/expected)
cover 595 stored descriptor columns and 879 indexes containing such columns. These are schema
coverage counts, not measured storage savings or evidence of faster joins; benchmarks and
database-version upgrades are not DMS-1404 completion requirements.

## 2. Provisioning a database for an effective schema

For canonical API transaction duration and stamp/history row metrics, see
[Canonical Write Telemetry](CANONICAL-WRITE-TELEMETRY.md). SQL Server telemetry requires a
compatible trigger refresh and DMS host restart before counts are trusted; PostgreSQL DDL is
unchanged by the observation mechanism.

Provisioning is done with the **`api-schema-tools`** CLI
([project](../src/dms/clis/EdFi.DataManagementService.SchemaTools),
[README](../src/dms/clis/EdFi.DataManagementService.SchemaTools/README.md)). The CLI is
deterministic and does not require a database for artifact generation — only `ddl provision`
connects to one. See the CLI README for the full option tables; the essentials follow.

Under the current MetaEd and API Schema contract, a resource-extension entry
(`isResourceExtension: true`) can extend a concrete resource in the core project. A standalone
resource defined in an extension project is modeled independently and is ineligible as a
resource-extension base. If both projects define the same resource name, the extension attaches
to the core resource. When the name matches only a standalone extension-project resource,
relational model building reports the unsupported base, including during SchemaTools `ddl emit`
and `ddl provision`.
When an extension has no matching core resource, API startup reports the same distinction
between unsupported standalone bases and missing bases.

### Compute the effective schema hash

A provisioned database is keyed to one effective schema, identified by its hash. To see
that hash for a set of inputs:

```bash
api-schema-tools hash core/ApiSchema.json [extensions/.../ApiSchema.json ...]
```

The first path is the core schema; any additional paths are extensions.

### Inspect the generated artifacts (`ddl emit`)

`ddl emit` writes the DDL and manifests to a directory without touching a database —
useful for review, diffing, and golden-file testing:

```bash
api-schema-tools ddl emit --schema core/ApiSchema.json --output ./ddl-output --dialect both
```

| Output file | When | Contents |
|---|---|---|
| `pgsql.sql` / `mssql.sql` | per selected dialect | the full DDL script for that engine, without a built-in transaction wrapper |
| `effective-schema.manifest.json` | always | the schema fingerprint, components, and resource-key seed summary |
| `relational-model.{dialect}.manifest.json` | per selected dialect | derived inventory, including each descriptor resource's `resource_details[].shared_descriptor_table` with physical `DescriptorId` identity and `DocumentId` root locator/unique association. Fixed core DDL adds type keys, mirrors, native allocation, and URI indexes. The SQL Server manifest includes `mssql_physical_schema_version`. |
| `ddl.manifest.json` | only with `--ddl-manifest` | normalized-SQL hash and statement count per dialect, plus `mssql_physical_schema_version` on the SQL Server entry |

`--dialect` accepts `pgsql`, `mssql`, or `both` (default `both`). All output uses Unix
line endings so the same inputs produce byte-for-byte identical files. Scripts produced
by `ddl emit` are intentionally standalone DDL, not `BEGIN`/`COMMIT` wrapped artifacts;
the caller owns any all-or-nothing wrapper when applying emitted SQL manually.

### Apply the DDL to a database (`ddl provision`)

`ddl provision` generates the DDL for one dialect and executes it against a target
database in a single transaction:

```bash
# PostgreSQL (create the database if it does not exist)
api-schema-tools ddl provision \
  --schema core/ApiSchema.json \
  --connection-string "Host=localhost;Port=5432;Database=edfi_dms;Username=postgres;Password=secret" \
  --dialect pgsql --create-database

# SQL Server (targets an existing database; --create-database works for either dialect)
api-schema-tools ddl provision \
  --schema core/ApiSchema.json \
  --connection-string "Server=localhost;Initial Catalog=edfi_dms;User Id=sa;Password=secret;TrustServerCertificate=true" \
  --dialect mssql
```

`--dialect` here is `pgsql` or `mssql` (not `both` — provision one database at a time).
`--create-database` creates the target if missing; `--timeout` (default `300` seconds)
bounds DDL execution. For SQL Server, provisioning configures Read Committed Snapshot
Isolation (and `ALLOW_SNAPSHOT_ISOLATION`) on newly created databases.

SQL Server provisioning requires SQL Server 2025 (engine major version 17) or later.
The native cache preflight checks the engine before creating a database. Use an
effective `dbo` context for fresh or early-retry provisioning so the check can prove
that the physical boundary is absent. To apply `mssql.sql` manually, use an error-stop
runner such as `sqlcmd -b -i mssql.sql`.

`IX_Document_CreatedByOwnershipTokenId` is a filtered index and `UX_Descriptor_UriLowered_ResourceKeyId` indexes a computed column, so SQL Server requires the indexed-view SET option set (`ANSI_NULLS`, `ANSI_PADDING`, `ANSI_WARNINGS`, `ARITHABORT`, `CONCAT_NULL_YIELDS_NULL`, `QUOTED_IDENTIFIER` ON; `NUMERIC_ROUNDABORT` OFF) for index creation and for writes to `dms.Document` or `dms.Descriptor`. It captures `QUOTED_IDENTIFIER` and `ANSI_NULLS` into each stamp trigger the script creates.
The generated SQL Server script therefore opens with one `SET` batch that puts the session in that state, so applying it with any client, including ODBC `sqlcmd` without `-I`, provisions the index and bakes the right settings into the triggers.
The filter applies to newly provisioned databases only: both engines guard index creation by name, so a database provisioned before this change keeps its unfiltered index, with no startup-validation signal (generated DDL is not an input to the effective schema hash), until it is deliberately reprovisioned.
Sessions that write `dms.Document` directly still need `QUOTED_IDENTIFIER` ON: `Microsoft.Data.SqlClient` and go-sqlcmd default it ON, ODBC `sqlcmd` needs `-I`, and a write without it fails with `Msg 1934` while a read raises nothing and silently stops using the index.
(`ARITHABORT` needs no attention: at compatibility level 90 or above `ANSI_WARNINGS` ON implies it for this purpose, which is why `SqlClient` sessions, which open with it OFF, are fine.)
Fresh and reused ordinary `SqlClient` pools satisfy the effective options for descriptor DML
without a runtime initializer. Provisioning settings belong to that session and do not carry
over to pooled runtime connections; direct SQL clients must supply the effective options too.

### RelationalMappingVersion release cadence

`SchemaHashConstants.RelationalMappingVersion` tracks releases: bump at most once per release when mapping
changes, and never lower it. A patch release counts as a release.

| Release | Mapping version |
| --- | --- |
| 8.0 | `v1` |
| 8.1.0 | `v3` |
| 8.1.1 | `v4` |

The 8.1.0 cycle bumped twice (`v1` -> `v2` -> `v3`), exceeding the once-per-release convention.
[DMS-1746](https://edfi.atlassian.net/browse/DMS-1746) made the one bump of the 8.1.1 cycle, so keep `v4`
until 8.1.1 ships. The next eligible bump is `v5` for the first qualifying mapping change after that.
See [mapping version `v4`](#mapping-version-v4-811) for what it changes. Do not infer the release line from `src/dms/Directory.Build.props`, which is not kept in
step with releases. Inspect the constant's change history from the repository root:

```shell
git log --oneline --date=short --format="%h %cd %s" -G "public const string RelationalMappingVersion" -- src/dms/core/EdFi.DataManagementService.Core/Utilities/SchemaHashConstants.cs
```

`EffectiveSchemaHashProvider` includes the constant in the hashed manifest. Each bump changes
`EffectiveSchemaHash` for every dialect, causing databases provisioned against the previous
hash to fail startup validation in `ValidateStartupInstancesTask` and receive HTTP 503 at
request time until reprovisioned. Each additional bump forces another reprovisioning cycle.

### Reprovisioning and legacy data carry-forward

Existing databases require deliberate reprovisioning before using the runtime with compact
descriptors, authoritative root/descriptor timestamps and no referential-identity objects. A
database from 8.1.0 already has these; for 8.1.1 it needs the
[`v4` changes](#mapping-version-v4-811).

`EffectiveSchemaHash` includes that constant and normalized ApiSchema inputs, but excludes
generated DDL and mapping-set output. Consequently, this mapping-only physical change can
leave the hash unchanged. Hash equality and successful first-use validation cannot prove
that an older database or template has compact descriptor columns or the current timestamp
ownership (no `dms.Document.ContentLastModifiedAt`, authoritative root/descriptor timestamps), or
that it no longer carries `dms.ReferentialIdentity` and its triggers. Rerunning create-only
provisioning against it does not convert its schema.

Provision a fresh target from current DDL for its exact core/extension schema set, or use a
compatible rebuilt template verified against that baseline. For PostgreSQL legacy dumps,
the supported carry-forward route is
[`Copy-NorthridgeDataForward.ps1`](../eng/northridge/Copy-NorthridgeDataForward.ps1), following
the [current conversion recipe](../eng/northridge/README.md#copy-legacy-data-into-the-current-compact-schema):

1. Stop writers. Provision fresh target and reference databases; restore the legacy dump
   into a separate source database for counts and source-shape checks.
2. Supply `-ExpectedModelManifestPath` in both Copy and Checkpoint modes. Use the reviewed
   `relational-model.pgsql.manifest.json` for that exact schema set with complete
   `resource_details`; the synthetic compact fixture is not a production baseline.
3. The tool stages source-shaped tables, allocates native independent descriptor IDs,
   saves `descriptor-key-map.<target>.tsv`, and remaps every canonical stored descriptor
   reference before insertion. Generated aliases remain read-only; legacy URI and
   discriminator columns remain in staging only.
4. Descriptor history translates source type strings through the qualified resource-key
   catalog to `ResourceKeyId`, including tombstones without live document/descriptor rows.
   Unknown or ambiguous types and unmapped non-null references stop the copy.
5. Validate preserved document IDs/UUIDs, stamps, history, FK integrity, counts,
   fingerprints, trigger state, and source identity. A legacy dump's `dms.ReferentialIdentity`
   rows are skipped, never restored, and abstract identity rows take `ResourceKeyId` from their
   owning document. Copy and Checkpoint also validate the
   independent descriptor allocator against allocated compact keys without consuming an ID.

This conversion loads legacy data into a fresh schema; an unchanged legacy dump restore
and an in-place schema upgrade do not produce the required target. Discard and reprovision
a partially loaded target after failure. The tool omits both legacy document timestamps
(`ContentLastModifiedAt` and `CreatedAt`) from target inserts and retains the document
`ContentVersion` check. It verifies authoritative descriptor and sampled root stamps with
deterministic, `DocumentId`-ordered tuple checksums, so redistributed stamps with unchanged
minima/maxima fail validation. The sampled-root scope is unchanged. A full Northridge reload or
dataset republication is not a prerequisite for this schema change.

**`dms.Document.CreatedAt` removal (DMS-1403).** Freshly provisioned schemas no longer have
`dms.Document.CreatedAt` on either engine. The DMS API data path did not use this column;
removing it does not change API fields, ETags, change queries, or authorization decisions. It
is not replaced on `dms.Document`; resource creation time is stored on the owner as
`ContentCreatedAt` (see DMS-1656 below). This change kept `RelationalMappingVersion` at `v3`, and
generated DDL is not a hash input, so `EffectiveSchemaHash` did not change. A matching `v3` hash and
successful 8.1.0 startup validation therefore cannot prove that a database no longer has the column.
Verify the catalog instead. The first query must return at least one row, which proves the table exists.
The second must return no rows:

```sql
-- PostgreSQL
SELECT column_name FROM information_schema.columns
WHERE table_schema = 'dms' AND table_name = 'Document' ORDER BY ordinal_position;
SELECT column_name FROM information_schema.columns
WHERE table_schema = 'dms' AND table_name = 'Document' AND column_name = 'CreatedAt';

-- SQL Server
SELECT c.name FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dms.Document') ORDER BY c.column_id;
SELECT c.name FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dms.Document') AND c.name = N'CreatedAt';
```

The DMS API reads and writes correctly whether or not the column is present. Existing databases
keep it, and the storage saving exists only after you deliberately reprovision them from current
DDL. No in-place `ALTER TABLE … DROP COLUMN` is provided, and rerunning create-only provisioning
does not remove it. To get the saving on a PostgreSQL store without CDC, use the carry-forward
route above. On SQL Server, reprovision and reload.

CDC setup and validation compare the live `dms.Document` columns with the expected inventory
and fail closed on any difference. This covers initial enablement, `cdc-validate`, and the
guarded start, restart, and resume pre-checks. Fresh provisioning followed by eligible initial
CDC enablement is supported. **Established CDC deployments have no supported upgrade or cutover
path to the new `dms.Document` shape in this release.** With the new runtime, validation and
the guarded pre-checks fail closed on such a binding while its database still has the column;
the DMS API keeps serving. The CDC design
[defers physical-source replacement](../reference/design/backend-redesign/design-docs/cdc/cdc-streaming.md#v1-physical-source-replacement-deferral),
and no documented sequence moves an established binding onto a reprovisioned database. Do not
treat carry-forward or generation retirement as one. Resolving this is a separate release
coordination item.

Database template packages built before this change still have the column. An 8.1.0 build restores
and serves them, but they do not deliver the saving; 8.1.1 refuses every `v3` package. Replace them
with packages built from DDL that includes this change. `eng/DatabaseTemplates/verify-template-restore.ps1` rejects them: it fails
when the source database (before the restore) or the restored database (before the API probe)
has no `dms.Document` table, still has `CreatedAt`, or cannot be queried.

**Owner `ContentCreatedAt` (DMS-1656).** Freshly provisioned schemas store each resource's
creation time as a non-null `ContentCreatedAt` column on the root table of every resource
(core and extension-project) and on `dms.Descriptor`: PostgreSQL `timestamp with time zone`,
SQL Server `datetime2(7)`, both UTC. It is not on `dms.Document`, child/collection tables or
`_ext` tables, and it has no index. A direct database reader gets a
resource's creation time from its own row, without joining `dms.Document`. The column is
backend-owned: inserting the owner row sets it from the same database timestamp as the initial
`ContentLastModifiedAt`, and no later write, cascade, no-op or restamp changes it. Deleting and
recreating a resource starts a new lifetime with a new value. It is not client-writable, does not
appear in API JSON, and never allocates a `ContentVersion` or a tracked-change row; see
[update-tracking.md](../reference/design/backend-redesign/design-docs/update-tracking.md#creation-time-normative).
Rows loaded by the [carry-forward route](#reprovisioning-and-legacy-data-carry-forward) are the
exception: the copy runs with triggers disabled and keeps each row's source `ContentLastModifiedAt`,
so `ContentCreatedAt` takes its default, the copy time, which is later than the carried
`ContentLastModifiedAt`.

This change kept `RelationalMappingVersion` at `v3`, and generated DDL is not a hash input, so a
database provisioned before it passes the startup validation of 8.1.0 but lacks the column until it
is deliberately reprovisioned. 8.1.1 refuses that database because its hash is a `v3` hash. Verify
the catalog. The first query must return at least one row
(the owner tables). The second lists owners without the column and must return no rows:

```sql
-- PostgreSQL
SELECT table_schema, table_name FROM information_schema.columns
WHERE column_name = 'ContentLastModifiedAt' ORDER BY table_schema, table_name;
SELECT o.table_schema, o.table_name FROM information_schema.columns o
WHERE o.column_name = 'ContentLastModifiedAt'
  AND NOT EXISTS (SELECT 1 FROM information_schema.columns c
                  WHERE c.table_schema = o.table_schema AND c.table_name = o.table_name
                    AND c.column_name = 'ContentCreatedAt');

-- SQL Server
SELECT OBJECT_SCHEMA_NAME(o.object_id), OBJECT_NAME(o.object_id) FROM sys.columns o
WHERE o.name = N'ContentLastModifiedAt' ORDER BY 1, 2;
SELECT OBJECT_SCHEMA_NAME(o.object_id), OBJECT_NAME(o.object_id) FROM sys.columns o
WHERE o.name = N'ContentLastModifiedAt'
  AND NOT EXISTS (SELECT 1 FROM sys.columns c
                  WHERE c.object_id = o.object_id AND c.name = N'ContentCreatedAt');
```

Do not rerun `ddl provision` against such a database to add the column. The 8.1.1 tool refuses to
run, because the hashes differ. With the 8.1.0 tool on PostgreSQL the rerun
succeeds: it keeps the existing tables but replaces the stamping trigger functions, so every later
INSERT into a resource root table or `dms.Descriptor` fails (`record "new" has no field
"ContentCreatedAt"`), while updates keep working. On SQL Server the rerun fails at the first
trigger that names the column and rolls back. Drop and recreate the database from current DDL and
reload its data instead; a PostgreSQL database that has already been rerun needs the same. The
carry-forward route does not apply: it accepts only legacy dumps, and these databases already have
compact descriptors.

Database template packages built before this change lack the column. 8.1.1 refuses them, because they
are `v3` packages, and they cannot serve it either: a create names the column in the root's `INSERT`
and fails. `Assert-TemplateSchema.ps1` checks only `ContentLastModifiedAt` on each owner, so it does
not reject them. Run the two queries above on the source and restored catalogs of every rebuilt
package.

**Cached `ContentCreatedAt` (DMS-1657).** `dms.DocumentCache.ContentCreatedAt` (non-null, same
types as the owner column) carries a copy of each resource owner's `ContentCreatedAt`. The cache
materializer writes it on every projection, direct fill and rebuild, never a cache-side default,
so a rebuild recovers it from the owner. CDC publishes the cached value as the envelope's
`documentCreatedAt` (DMS-1658). A database provisioned before DMS-1657 fails the
DocumentCache inventory check (`ContentCreatedAt` column missing), so its cache target stays
unavailable. CDC setup, `cdc-validate` and the guarded start, restart and resume pre-checks also
fail closed on it; as with the `dms.Document` shape change above, established CDC deployments have
no supported upgrade or cutover path. Rerunning `ddl provision` does not add the column, because
provisioning is create-only. Drop and recreate the database from current DDL. Canonical reads and
writes are unaffected.

Database template packages built before DMS-1657 lack the cache column, and the two queries
above do not detect it. On the source and restored catalogs of every rebuilt package, also confirm
that this returns one row:

```sql
-- PostgreSQL
SELECT 1 FROM information_schema.columns
WHERE table_schema = 'dms' AND table_name = 'DocumentCache' AND column_name = 'ContentCreatedAt';

-- SQL Server
SELECT 1 FROM sys.columns
WHERE object_id = OBJECT_ID(N'dms.DocumentCache') AND name = N'ContentCreatedAt';
```

### Mapping version `v4` (8.1.1)

Release 8.1.1 raises `RelationalMappingVersion` from `v3` to `v4`
([DMS-1746](https://edfi.atlassian.net/browse/DMS-1746)), so `EffectiveSchemaHash` changes for every
schema set. DMS answers HTTP 503 for requests to a database that 8.1.0 or an earlier 8.1.1 prerelease
provisioned, `ddl provision` refuses to run against it, and a `v3` template package cannot be
restored for 8.1.1.

The hash has to change because the new write path depends on the new triggers. It stamps the documents
that the API creates and announces them, and the triggers leave those rows alone. The 8.1.0 triggers
do not know the announcement: when a create also stores collection or extension rows, they stamp the
document again, and the response carries an older `_etag` than the stored version.

| Generated objects | PostgreSQL | SQL Server |
| --- | --- | --- |
| Stamping triggers | Skip the documents that the write path announces | Same |
| People authorization views | Join from the association that holds the person | Same |
| Person authorization indexes | Some also include the education organization or the other person | Same |
| [Foreign-key support indexes of nested collections](#root-leading-fk-support-indexes-811) | Lead with the document | Dropped where the clustered key covers them |
| Collection tables | Unchanged | Clustered by document, parent row and `Ordinal`; nonclustered primary key |
| [`dms.DocumentCache.DocumentJson`](#sql-server-native-documentcache-rollout) | Unchanged | Native `json` |

A schema set with extensions can also have
[changed extension tables](#extension-tables-for-inlined-objects-and-required-extension-members-811).

Create-only provisioning makes none of these changes to an existing database. Choose one of these:

1. **Fresh database or rebuilt template (preferred).** Provision a database from the 8.1.1 DDL, or
   restore a template built for 8.1.1, and carry the data forward.
2. **In-place migration.** Make all of the changes, compare the catalog with the `ddl emit` output of
   the 8.1.1 tool, and only then record the new hash with
   [`ddl re-stamp --migration-completed`](#re-stamping-after-a-validated-physical-migration). The
   command changes metadata only. DMS ships no script for this migration, and the
   [offline upgrade pilot](UPGRADE-8.1.1.md#pilot-eligibility) targets a `v3` prerelease and does not
   make these changes.

**Do not re-stamp an 8.1.0 database that you have not migrated.** The re-stamp ends the HTTP 503, but the
database does not work with 8.1.1:

- With the 8.1.0 triggers, creates can return the older `_etag` described above.
- With the 8.1.0 keys and indexes on SQL Server, reads of resources with nested collections, such as
  School, fail with error 8622 ("Query processor could not produce a query plan because of the hints
  defined in this query"), even when the resource stores no nested rows. The read plans require an index
  that starts with the document.

#### ETags and the document cache after the upgrade

An ETag contains the first eight characters of `EffectiveSchemaHash`, and `If-Match` compares them. The
change to `v4` therefore invalidates every ETag that a client obtained before the upgrade, on a rebuilt
and on a migrated database, even for resources that did not change:

- A write with `If-Match` and an old ETag returns HTTP 412. The response says that another user modified
  the item, although it may be unchanged.
- A GET with `If-None-Match` and an old ETag returns HTTP 200 with the resource instead of HTTP 304.

Tell API clients to read the resource again after the upgrade, compare it with their pending change, and
then write with the new ETag. A client that puts the new ETag on its old request body can overwrite a
change that another client made in the meantime.

An in-place migration also keeps the rows of `dms.DocumentCache`. Their `StreamEtag` holds the characters
of the old hash, so DMS does not serve them: it reads the resource tables instead and reports a target
invariant diagnostic. Responses are correct, but cached reads lose their speed. DMS replaces such a row only
when its document gets a higher `ContentVersion`. CDC consumers likewise keep the old `document._etag` of
a document until its next change, and cannot use that value in `If-Match`.

To refresh the rows without waiting for changes, run the offline
[representation restamp](../src/dms/clis/EdFi.DataManagementService.DocumentCacheAdmin/README.md#representation-restamp)
for each resource and descriptor, after `ddl re-stamp` and `ddl provision` and before you restart the
services. It gives every document a new `ContentVersion`, so Change Queries and CDC report all of them as
changed. Do not use `rebuild-online` instead: it writes a different ETag at the same `ContentVersion`, which the
[stream contract](../reference/design/backend-redesign/design-docs/cdc/0002-kafka-topic-and-message-contract.md#v1-compatibility-and-corrective-republishes)
prohibits. If the cache lifecycle is `Disabled`, there are no rows to refresh.

#### SQL Server permission for creates

On SQL Server, a create takes its change version with `NEXT VALUE FOR [dms].[ChangeVersionSequence]` in
the write itself. In 8.1.0 only the column default and the triggers did, and they need no grant of their
own. The DMS login therefore needs `UPDATE` on that sequence. Members of `db_datawriter` and logins with
`UPDATE` on the `dms` schema have it. For a login with only table-level grants, creates fail with error
229 until you run:

```sql
GRANT UPDATE ON OBJECT::dms.ChangeVersionSequence TO <dms_user>;
```

Such a login already needs the same grant on `dms.CollectionItemIdSequence` to write collections.

#### Reclustering SQL Server collection tables

In 8.1.0 the primary key of a collection table is its clustered index, and SQL Server allows only one. The
`Ordinal` unique constraint keeps its name in 8.1.1, but it becomes the clustered index and, for nested
collections, gains the document column. An in-place migration therefore has to drop both constraints and add
them again:

```sql
SET XACT_ABORT ON;
BEGIN TRANSACTION;
ALTER TABLE [edfi].[SchoolAddressPeriod]
    DROP CONSTRAINT [UX_SchoolAddressPeriod_Ordinal_ParentCollectionItemId];
ALTER TABLE [edfi].[SchoolAddressPeriod]
    DROP CONSTRAINT [PK_SchoolAddressPeriod];
ALTER TABLE [edfi].[SchoolAddressPeriod]
    ADD CONSTRAINT [UX_SchoolAddressPeriod_Ordinal_ParentCollectionItemId]
    UNIQUE CLUSTERED ([School_DocumentId], [ParentCollectionItemId], [Ordinal]);
ALTER TABLE [edfi].[SchoolAddressPeriod]
    ADD CONSTRAINT [PK_SchoolAddressPeriod] PRIMARY KEY NONCLUSTERED ([CollectionItemId]);
COMMIT;
```

Do this, with DMS and every other writer stopped, for each table that has a `UNIQUE CLUSTERED` constraint in
the `ddl emit` output of the 8.1.1 tool (327 tables for Data Standard 5.2), and take the names and columns
from that output. In the Data Standard 5.2 and Sample extension schemas no foreign key references either
constraint; if SQL Server reports one for a custom extension, drop that foreign key first and add it again
afterwards. Each table and all of its indexes are rebuilt, so plan time, log space and disk space for the
largest collection tables.

### Root-leading FK support indexes (8.1.1)

Release 8.1.1 changes the generated foreign-key support index of nested collection tables and
collection-aligned extension scope tables so it leads with the owning document's root locator
column (see [FK index policy](../reference/design/backend-redesign/design-docs/ddl-generation.md#fk-index-policy-v1)).
Single-document reads filter those tables by the root locator alone. Leading with that locator
enables one direct lookup without repeated searches across parent keys. PostgreSQL 18 can use
a skip scan with the previous parent-first order when there are few distinct parent keys
(see [multicolumn indexes](https://www.postgresql.org/docs/18/indexes-multicolumn.html)).
The index keeps the same column set, and the foreign keys do not change. On SQL Server, 8.1.1 also
clusters the collection tables by document, parent row and `Ordinal`. That key starts with the columns of
the index, so the DDL emits no separate index for those tables.

| Dialect | Previous index (8.1.0) | Current index (8.1.1) |
| --- | --- | --- |
| PostgreSQL | `"IX_SchoolAddressPeriod_ParentCollectionItemId_School_DocumentId"` on `("ParentCollectionItemId", "School_DocumentId")` | `"IX_SchoolAddressPeriod_School_DocumentId_ParentCollectionItemId"` on `("School_DocumentId", "ParentCollectionItemId")` |
| SQL Server | `[IX_SchoolAddressPeriod_ParentCollectionItemId_School_DocumentId]` | None; the clustered `[UX_SchoolAddressPeriod_Ordinal_ParentCollectionItemId]` on `([School_DocumentId], [ParentCollectionItemId], [Ordinal])` covers the foreign key |

On PostgreSQL, authoritative schemas change by 35 reordered indexes (DS 5.2), 38 (DS 5.2 plus TPDM)
and 41 reordered plus 3 added (sample extension: `ContactExtensionAddress`,
`StudentEducationOrganizationAssociationExtensionAddress` and
`StudentEducationOrganizationAssociationExtensionStudentCharacteristic`). On SQL Server the same 35, 38
and 41 previous indexes are gone without a replacement, and the 3 are added: those tables have no
`Ordinal`, so they are not clustered this way. The three added indexes have no previous index to drop,
because a parent-first unique key stood in for them; they add index storage and maintenance work to
writes on those tables. Long PostgreSQL names are shortened with a hash suffix, so take exact old and
new names from generated output rather than composing them by hand.

**Replacing these indexes does not make an 8.1.0 database usable with 8.1.1.** They are one part of
[mapping version `v4`](#mapping-version-v4-811), and DMS answers HTTP 503 for the database until it has
all of the changes and the new hash. Generated DDL is not a hash input, so a matching hash does not prove
the index order either: verify the catalog.

Before manually replacing any index on a populated 8.1.0 primary, check whether the
deployment qualifies for the offline upgrade pilot. The utility expects either the
complete source set or the complete target set of affected indexes on each primary.
A mix of old and new indexes blocks preflight for the whole selection. Eligible
operators should run the utility's `dry-run` before changing indexes. The pilot upgrades to a `v3`
prerelease, not to `v4`. [Pilot eligibility](UPGRADE-8.1.1.md#pilot-eligibility)

For deployments outside the pilot, choose one of the following paths.

1. **Fresh database or rebuilt template (preferred).** Provision a new database from the 8.1.1
   DDL, or restore a Minimal or Populated template built for 8.1.1. Do not reuse an 8.1.0
   template, and do not infer index freshness from a matching hash.
2. **In-place replacement, as one step of an in-place migration to `v4`.** On SQL Server, first
   [recluster the collection tables](#reclustering-sql-server-collection-tables). That step drops and
   recreates two constraints per table; the steps below drop indexes only.
   1. Run `ddl emit` for the database's exact core and extension schema set with the 8.1.1 tool
      and with the build that provisioned it, and compare the `CREATE INDEX` statements. On
      PostgreSQL each reordered index appears as a removed statement and an added one over the same
      table and the same column set; on SQL Server it appears only as a removed statement. The three
      additions appear only as added statements.
   2. Create the new indexes (the emitted `CREATE INDEX IF NOT EXISTS` on PostgreSQL or the
      guarded `CREATE INDEX` on SQL Server). On a live PostgreSQL database use
      `CREATE INDEX CONCURRENTLY IF NOT EXISTS` with the same name and columns to avoid blocking
      writes; on SQL Server add `WITH (ONLINE = ON)` where the edition supports it. Building an
      index scans the table, takes locks as described by your engine for the chosen option, and
      needs temporary space, so schedule it for a low-traffic period. PostgreSQL concurrent index
      creation and dropping must run outside a transaction block; `ddl provision` runs in a
      transaction and cannot execute these concurrent statements.
   3. Verify the new index exists with the expected key order (catalog queries below). On
      PostgreSQL, also require `indisvalid` to be true. A failed concurrent build can leave an
      invalid index that `IF NOT EXISTS` skips; drop that invalid index and recreate it before
      proceeding. On SQL Server, require `sys.indexes.is_disabled = 0`. A disabled index retains
      its catalog definition, so the name guard skips creation and its key order can still match;
      rebuild the disabled replacement and verify it is enabled before proceeding. The replacement of a
      reordered SQL Server index is the clustered unique key of its table.
   4. Drop each superseded index only after its replacement is verified. PostgreSQL:
      `DROP INDEX CONCURRENTLY IF EXISTS "edfi"."IX_SchoolAddressPeriod_ParentCollectionItemId_School_DocumentId";`
      SQL Server:
      `DROP INDEX [IX_SchoolAddressPeriod_ParentCollectionItemId_School_DocumentId] ON [edfi].[SchoolAddressPeriod];`
      In this step, never drop a primary key or unique constraint, and do not drop anything for the
      three added indexes.

   Validate this sequence on a copy first; the statements are standard engine syntax and are not
   run by DMS.

Verify key order in the catalog. PostgreSQL:

```sql
SELECT i.relname AS index_name,
       ix.indisvalid,
       string_agg(a.attname, ', ' ORDER BY k.ord) AS key_columns
FROM pg_index ix
JOIN pg_class i ON i.oid = ix.indexrelid
JOIN pg_class t ON t.oid = ix.indrelid
JOIN pg_namespace n ON n.oid = t.relnamespace
CROSS JOIN LATERAL unnest(ix.indkey) WITH ORDINALITY AS k(attnum, ord)
JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = k.attnum
WHERE n.nspname = 'edfi' AND t.relname = 'SchoolAddressPeriod'
GROUP BY i.relname, ix.indisvalid;
```

SQL Server:

```sql
SELECT i.name AS index_name,
       i.type_desc,
       i.is_disabled,
       STRING_AGG(c.name, ', ') WITHIN GROUP (ORDER BY ic.key_ordinal) AS key_columns
FROM sys.indexes i
JOIN sys.tables t ON t.object_id = i.object_id
JOIN sys.schemas s ON s.schema_id = t.schema_id
JOIN sys.index_columns ic
  ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
WHERE s.name = 'edfi' AND t.name = 'SchoolAddressPeriod'
GROUP BY i.name, i.type_desc, i.is_disabled;
```

The root-leading index on PostgreSQL, or the `CLUSTERED` key on SQL Server, must list the root locator
(`School_DocumentId`) first and be valid (`indisvalid = true` on PostgreSQL) or enabled
(`is_disabled = 0` on SQL Server) before step 4.
The superseded parent-first index should be absent once step 4 is complete.

#### Template release handoff

The [DMS-1722](https://edfi.atlassian.net/browse/DMS-1722) assignee owns completion of the
template rebuild and consumer-pin update before story/release closure. A successful PR template
build does not complete this step: those builds do not publish packages. If
[DMS-1723](https://edfi.atlassian.net/browse/DMS-1723) ships in the same release, the stories
allow a shared rebuild, but that allocation must be recorded explicitly in both delivery
handoffs. Until then, this remains a DMS-1722 release dependency. The rebuild must come from a revision
that includes the [`v4` changes](#mapping-version-v4-811); 8.1.1 refuses any earlier package.

Complete the following against the final release revision:

1. Build, restore-verify and publish Minimal and Populated packages for PostgreSQL and SQL
   Server for every supported Data Standard. For a shared rebuild, the revision must include
   both stories' DDL changes. Record the revision, package IDs, published versions and SHA-256
   values from the actual packages.
2. In both PostgreSQL provisioning jobs in
   [on-config-pullrequest.yml](../.github/workflows/on-config-pullrequest.yml), update
   `POSTGRESQL_TEMPLATE_PACKAGE_VERSION` together with the shared download step's checksum map
   for `EdFi.Api.Minimal.Template.PostgreSql.5.2.0` and
   `EdFi.Api.Populated.Template.PostgreSql.5.2.0`. These consumers currently select 8.1.0;
   retain those valid pins until the replacement packages are published. Change the expected hash of
   these packages with the pins (`DMS_EXPECTED_EFFECTIVE_SCHEMA_HASH` in the PostgreSQL job,
   `DMS_EXPECTED_EFFECTIVE_SCHEMA_HASH_POSTGRESQL` in the cross-engine job). Update other release
   consumers to the corresponding rebuilt packages as well.
3. Restore the selected packages and verify the root-leading key order and index validity
   with the catalog checks above, using each package's generated schema. Require the affected
   PostgreSQL-only and cross-engine provisioning CI lanes to pass with the new version/checksum
   selections. A matching schema hash alone does not verify this physical layout.

### Extension tables for inlined objects and required extension members (8.1.1)

Release 8.1.1 changes two extension mappings
([DMS-1726](https://edfi.atlassian.net/browse/DMS-1726)).

When several extension sites of one project share a base table, each site inside an inlined
object gets its own table that adds the object's name. Student Transcript, for example, stores
`$.classRanking._ext.samplestudenttranscript` in
`samplestudenttranscript.StudentAcademicRecordExtensionClassRanking`, beside
`StudentAcademicRecordExtension`. A site that is alone at its base table keeps its 8.1.0 table and
child table names.

An extension column's requiredness now comes from `jsonSchemaForInsert` within its extension row,
as reference columns already did. A member counts as required only when the `required` list of
its extension project object (`_ext.{project}`), or of an object inside it, names the member. A
required scalar or descriptor member is `NOT NULL`, and an optional `_ext`, project object or
enclosing object only decides whether the row exists. Optional and `x-nullable` members, and
members of an optional or `x-nullable` object inside the row, stay nullable. In the Sample
extension, `OnBusRoute` becomes `NOT NULL` in `sample.ContactExtensionAddress` and
`sample.StudentEducationOrganizationAssociationExtensionAddress`, because the address's
`_ext.sample` object lists it as required.

A `required` list outside the extension project object does not make a column `NOT NULL`. MetaEd
lists the required properties that an extension adds directly to a resource in the root
`required` list of the extension's `jsonSchemaForInsert`, not in the `_ext.{project}` object that
holds them, so the database does not enforce them. In the Sample extension, `Contact` requires
`isSportsFan`, yet `sample.ContactExtension.IsSportsFan` stays nullable on both engines. Required
members of custom extensions become `NOT NULL` only where their own project object, or an object
inside it, lists them.

The hash check does not report these changes separately: 8.1.1 refuses an older database because of
[mapping version `v4`](#mapping-version-v4-811), and `ddl re-stamp` compares no table definitions.
[Create-only](#create-only-guardrails-and-reruns) provisioning leaves the tables unchanged. To
find what differs, run `ddl emit` for the database's engine and exact core and extension schema
set with the 8.1.1 tool and with the build that provisioned the database. Then compare the
`CREATE TABLE` statements of the extension tables. Two kinds of difference can appear:

- **Nullability only.** A column is `NULL` in the old output and `NOT NULL` in the 8.1.1 output,
  and is otherwise unchanged. The 8.1.1 runtime reads and writes it correctly, but the database
  does not enforce the constraint. Check those columns for NULLs before carrying data forward.
- **A removed presence flag.** A required member that shares storage with another member of its
  row through an equality constraint is a computed alias of a shared canonical column. Before
  8.1.1, an optional ancestor made the member nullable, so the old output has a synthetic
  `<Member>_Present` column and gates the alias on it:
  `CASE WHEN <Member>_Present IS NULL THEN NULL ELSE <Canonical> END`. The 8.1.1 output has no
  `_Present` column for the member, its alias selects the canonical column directly, and the
  canonical column can also change from `NULL` to `NOT NULL`. The 8.1.1 runtime does not write the
  old flag. On the old database, every extension row it inserts leaves
  the flag NULL, the alias returns NULL, and GET responses omit the required value without an
  error.

Do not run the 8.1.1 runtime against a database with a removed presence flag. Before upgrading,
provision a fresh database from the 8.1.1 DDL, or restore a template rebuilt for 8.1.1 and
verified against that DDL, and carry the data forward into it (see
[reprovisioning](#reprovisioning-and-legacy-data-carry-forward)). For nullability-only
differences, reprovision the same way to enforce the constraints. The bundled Sample extension
has only nullability differences.

### Descriptor catalog checks and template handoff

Use the reusable [compact descriptor catalog assertions](../eng/DatabaseTemplates/Compact-Descriptor.md)
and their shared manifest inventory reader to check native allocation, the unique document
association, compact stored FKs and composite keys/indexes, URI storage/index shape, and
`ResourceKeyId` history. Expectations come from a reviewed implementation baseline, never
from detecting what an older source or restored database happens to contain.

DMS-1404's handoff to [DMS-1401](../reference/design/backend-redesign/epics/21-storage-reduction/16-drop-document-content-last-modified-at.md)
was the working RI runtime on fresh schemas on both engines, regenerated fixtures, reusable
catalog assertions, working fixture/performance loaders and legacy conversion, and passing
unequal-ID metadata, stamping, restamping, and cache regressions. At that historical checkpoint,
`dms.Document.ContentVersion` and `dms.Document.ContentLastModifiedAt` were authoritative, with
both mirrored to roots/descriptors. The combined DMS-1401 schema removes the document timestamp:
only `ContentVersion` is mirrored; the root/descriptor timestamp is authoritative.

[DMS-1404](../reference/design/backend-redesign/epics/21-storage-reduction/15-compact-descriptor-id-and-storage-optimizations.md)
may close after its implementation, fixture, fresh-schema behavior/catalog, tooling, and
reprovisioning-documentation checks pass. In the planned sequence, DMS-1401 owns the shared
Minimal and Populated template builds and source/restore verification on PostgreSQL and
SQL Server for supported template Data Standards `5.2.0` and `6.1.0` (eight legs), plus affected
repository consumer pins to verified prereleases. Run the descriptor assertions on both
source and restored catalogs before API probes, alongside DMS-1401's timestamp checks;
retain `RequirePopulatedData` for Populated verification. These package gates are required
before DMS-1401 closes and are deferred from DMS-1404 closure.

Until compatible rebuilds are verified, use databases freshly provisioned from the combined current DDL
and defer template-backed deployment. If templates are needed earlier, build and verify
compatible packages first. Retaining `v3` does not make old physical schemas or packages
compatible. Final v8.1 template production/publication, release-view promotion, and deployment
pins remain release-workflow responsibilities; verify the final release schema against both
stories' physical expectations when both changes are included.

For the combined closure gate, build Minimal and Populated packages on both PostgreSQL and
SQL Server for DS `5.2.0` core + TPDM and DS `6.1.0` core: eight artifacts from the same reviewed
combined implementation commit. Use the existing engine-specific template workflows with
`publish_package: false`, fresh sources provisioned from changed DDL and fresh restoration
targets. Each leg emits its complete provider relational-model manifest with SchemaTools
`ddl emit` using the exact ordered ApiSchema inputs used for provisioning; review it and pass
it as `ExpectedModelManifestPath`. Both source and restored catalogs must pass
`Assert-TemplateSchema.ps1` before API registration/probes: timestamp-free Document with its
version, authoritative non-null timestamps on every expected root/descriptor, and all compact
ID/FK/type/URI assertions. Keep schema/data/serveability checks and `RequirePopulatedData`.
A matching `v3` fingerprint or a successful API read alone is insufficient.

Retain per-leg producing commit, build run, engine image, package id/version/SHA-256, exact-schema
manifest/hash, and source/restored catalog, data and authenticated API results. Update affected
fixed repository consumer pins to those verified prereleases before story closure. Preserve
`DATABASE_TEMPLATE_PACKAGE` ids and their Data Standard suffixes. Publish any retained verified
prereleases needed by those consumers unchanged via the existing `build-dms.ps1 Push` path and
EdFi Azure Artifacts feed, then download the exact versions from the configured feed, verify their
hashes and smoke-test resolution/restoration.

Final stable v8.1 production, publication, release-view promotion and deployment pin changes
remain in the release workflow. Rebuild from the final release commit/schema and repeat all
eight source/restore gates before publication. Deploy compatible rebuilt Minimal and Populated
packages on both engines, discard cached older artifacts, update fixed deployment pins to the
verified release versions, and deliberately reprovision affected databases before serving traffic.
No benchmark, full dataset run, engine upgrade, RI removal or bootstrap template restore
is a prerequisite for this story.

The expected saving is roughly eight bytes of raw timestamp payload per document, about half
of the raw payload of the two former document stamp columns, not half of table/database storage.
Alignment and page layout affect actual savings. Document-version updates and owner stamp
maintenance remain necessary; throughput improvement and negligible read overhead are unmeasured
hypotheses.

### Always-provisioned DocumentCache inventory

Full relational provisioning always creates the fixed `dms` inventory needed by the
DocumentCache and CDC design:

- [`dms.DataStoreIdentity`](../reference/design/backend-redesign/design-docs/data-model.md#3-dmsdatastoreidentity)
- [`dms.DocumentCache`](../reference/design/backend-redesign/design-docs/data-model.md#5-dmsdocumentcache-always-provisioned-optional-projection)
- [`dms.DocumentProjectionWork`](../reference/design/backend-redesign/design-docs/data-model.md#5a-dmsdocumentprojectionwork-always-provisioned-durable-projection-work)
- [`dms.DocumentCacheState`](../reference/design/backend-redesign/design-docs/data-model.md#6-dmsdocumentcachestate-singleton-projection-state)
- [`dms.MssqlPhysicalSchema`](../reference/design/backend-redesign/design-docs/data-model.md#6a-dmsmssqlphysicalschema-sql-server-physical-baseline) on SQL Server

These objects are physical schema and durable state. Runtime projection, projection
administration, projection health/readiness, cache-backed reads, and complete target
eligibility validation are configured and operated explicitly; the authoritative behavior
lives in the DocumentCache/CDC design. This guide links to the design owners instead of
restating their contracts: the
[`data-model.md`](../reference/design/backend-redesign/design-docs/data-model.md) table
sections define the physical shape; the
[`Cached Document Contract`](../reference/design/backend-redesign/design-docs/cdc/0001-relational-cdc-projector-and-sources.md#cached-document-contract)
and
[`Transactional Enqueue`](../reference/design/backend-redesign/design-docs/cdc/0001-relational-cdc-projector-and-sources.md#transactional-enqueue)
sections define cache and work semantics; DDL behavior is in
[`ddl-generation.md`](../reference/design/backend-redesign/design-docs/ddl-generation.md#provision-semantics-create-only-no-migrations);
schema/query integration is in
[`cdc-streaming.md`](../reference/design/backend-redesign/design-docs/cdc/cdc-streaming.md#schema-and-query-integration);
cache-backed read behavior is in
[`05-cache-backed-read-path.md`](../reference/design/backend-redesign/epics/18-document-cache/05-cache-backed-read-path.md);
runtime configuration is summarized in
[`docs/CONFIGURATION.md`](./CONFIGURATION.md#datamanagementdocumentcache);
operator workflows are in
[`reference/document-cache-documentation/operations-runbook.md`](../reference/document-cache-documentation/operations-runbook.md);
and the `CDC-INV-02` / `CDC-INV-03` traceability rows live under
[`Contract-to-Evidence Traceability`](../reference/design/backend-redesign/design-docs/cdc/cdc-streaming.md#contract-to-evidence-traceability).

Relational connector registration is available through the explicit managed opt-in in
the [CDC operator reference](../reference/cdc-documentation/README.md). Use its
[PostgreSQL](../reference/cdc-documentation/operations-runbook.md#postgresql-setup)
or [SQL Server](../reference/cdc-documentation/operations-runbook.md#sql-server-setup)
procedure and [SchemaTools command/configuration catalog](../src/dms/clis/EdFi.DataManagementService.SchemaTools/README.md#cdc-deployment-commands).
Provisioning the fixed tables alone is not CDC admission; the
[enablement owner](../reference/design/backend-redesign/design-docs/cdc/cdc-streaming.md#enablement-and-initial-readiness-sequence)
defines the managed setup boundary. Existing deployments use
[state preservation](../reference/cdc-documentation/operations-runbook.md#deployment-state)
and [managed lifecycle](../reference/cdc-documentation/operations-runbook.md#managed-lifecycle),
governed by the [state-continuity contract](../reference/design/backend-redesign/design-docs/cdc/cdc-streaming.md#v1-deployment-state-continuity-and-adoption-deferral).

### SQL Server native DocumentCache rollout

The SQL Server `v2` baseline provisions `dms.DocumentCache.DocumentJson` as built-in
`json NOT NULL` with an object-only check. The marker row `(1, 'v2')` in
`dms.MssqlPhysicalSchema` and the catalog type together identify the baseline. The
same `v3` `EffectiveSchemaHash` can identify a legacy `v1` database with `nvarchar(max)`.
For the **8.1.0 to 8.1.1 prerelease pilot**, the offline utility validates the
legacy cache rows and converts each eligible SQL Server `v1` cache to native
`v2` in place on SQL Server 2025 or later. The offline utility also applies
the shipped DMS-1722 index changes and inserts missing Ed-Fi `SchoolYearType`
resources for `2038`–`2050` on both engines. PostgreSQL retains its `jsonb`
cache. SQL Server applies any pending index, school-year and cache changes
in the same transaction. Both engines retain the physical source. Follow the
[8.1.1 offline upgrade runbook](UPGRADE-8.1.1.md#pilot-eligibility), including its publication
hold for established or uncertain CDC.

Cache rollout requires a qualified native-v2 runtime. CDC rollout also requires the
worker image that the same DMS release pins, because older workers cannot read the native
column. Template-backed rollout requires a matching, verified `v2` package and compatible
restore tools.
The [adoption record](../reference/design/backend-redesign/epics/17-mssql-gap-closure/03-sql-server-2025-and-native-json.md#dms-1328-adoption-scope)
tracks these boundaries.

For an established SQL Server CDC deployment on physical `v1`, retain its matching
DMS, SchemaTools and qualified worker for managed validation and operation until
cutover. The native-baseline tools require `v2` for managed validation, including
operations against existing bindings. Verify the retained deployment with the original
toolchain using the [established validation procedure](../reference/cdc-documentation/operations-runbook.md#established-validation)
and a representative managed lifecycle operation before replacing any component.
Record the tool, worker and SQL Server versions with that release evidence.

SQL Server templates publish from `main` and version tags exactly like the PostgreSQL ones.
A push to `main` publishes the latest prerelease packages, and a version-tag push publishes the tagged packages.
Each publishing run builds and verifies its own package bytes, then pushes them through the protected publishing environment.
Stable release events promote the already published tag version independently of main's current revision.

Before a SQL Server template cutover, verify the Minimal and Populated packages for Data Standard `5.2.0` and `6.1.0` from the same reviewed release.
Inspect the exact packages and require their contents to include a restore manifest reporting format 2, `documentJsonColumnType: "json"`, and `mssqlPhysicalSchemaVersion: "v2"`; verify source and restored catalogs and the authenticated descriptor probe for both template kinds, plus the populated schools probe.
Use the matching SchemaTools and CMS restore consumers for every verification.
The restore preflight rejects a selected SQL Server SchemaTools manifest without the physical-v2 discriminator before Docker work, and CMS rejects packages that do not satisfy the format-2 contract.
Bootstrap reads `mssql_physical_schema_version` from the `mssql` entry in `ddl.manifest.json`, emitted by the selected SchemaTools with `ddl emit --ddl-manifest` and the staged schema inputs.
The [DMS-1271](https://edfi.atlassian.net/browse/DMS-1271) prepared schema manifest supplies the logical fingerprint.

The `verify-template-restore.ps1` results of each publishing run establish source and restored catalog checks and authenticated API probes for the exact package bytes, but do not exercise the guarded bootstrap or CMS package-restore consumers.
The `run-dms-provisioning-integration-tests-mssql` job in `on-config-pullrequest.yml` separately builds Data Standard `5.2.0` packages for its own tests; its results do not qualify the four published packages or Data Standard `6.1.0`.

Complete the restore-consumer gate against the four published packages before switching consumers:

1. Download each published `.nupkg` from the feed, and the verification evidence of the run that published it.
   Check its SHA-256 against that leg's `verification.json`, and retain the reviewed commit, package ID/version and digest.
2. For each package, follow [bootstrap restore](../eng/docker-compose/README.md#restoring-the-datastore-from-a-database-template-bootstrap-restore) with `-DatabaseEngine mssql`, the matching `-DataStandardVersion 5.2` or `6.1`, `-RestoreTemplate Minimal` or `Populated`, and `-PackageDirectory` pointing to a directory that holds only that `.nupkg`.
   Use a disposable target and the matching reviewed SchemaTools; retain the scratch-validation and completed restore results.
3. For CMS, place the unchanged Minimal and Populated `.nupkg` pair for **one** Data Standard in `DMS_TEMPLATE_PACKAGE_DIRECTORY`.
   Follow the [SQL Server provisioning setup](RUNNING-LOCALLY.md#cms-dms-template-provisioning-integration-tests), set `DMS_EXPECTED_EFFECTIVE_SCHEMA_HASH` to that pair's reviewed hash, and run the MSSQL integration project's `MssqlRealPackageTests` with `--filter "FullyQualifiedName~MssqlRealPackageTests&Category!=DmsProvisioningCrossEngine"`.
   These fixtures copy the supplied bytes without repacking them, then exercise the real CMS catalog and restore engine.
   Require no failures or skips.
   Repeat with the other Data Standard's pair in a separate directory; placing both standards together is ambiguous because package selection is by engine and template kind.

Record the publishing run URLs, commit, package versions, SHA-256 digests, physical catalog checks, authenticated probe results and both restore-consumer results for all four packages in the release record.
Switch consumers only after all four packages pass these gates.
Coordinate the restore-job package and allowlist updates with deployment of the matching DMS, SchemaTools and CMS consumers.
Review scheduled and deployment jobs for legacy-pinned template packages or restore-tool images that only support format 1.
Outside the qualified 8.1.0 to 8.1.1 upgrade above, moving a legacy SQL Server database to `v2` requires fresh provisioning on SQL Server 2025 or later.
Plan the data carry-forward and verify the physical catalog.
Moving an established CDC feed to that replacement requires a separate cutover under the CDC state-continuity procedure.

### Cache-backed read acceleration

Cache-backed reads are optional. DMS considers `dms.DocumentCache` only for external
resource and descriptor GET-by-id and GET-many response-body assembly when
`DataManagement:DocumentCache:ReadAcceleration:Enabled` is `true` and the selected
tenant/data-store pair matches an explicit `DocumentCache:Targets` entry. Other endpoints,
internal stored-document reads, mutations, change-query endpoints, discovery, OpenAPI, and
administrative commands continue on their existing paths.

The relational read path remains the correctness path. Fresh cache rows may supply only the
body for candidates that the relational flow already selected and authorized; misses,
stale rows, lifecycle fences, target ineligibility, expected cache-read availability
failures, invalid cached JSON, and direct-fill failures fall back to relational reads
without exposing whether cache was used. Optional direct fill after fallback is
best-effort, bounded by `ReadAcceleration:DirectFillTimeout`, and uses the shared
DocumentCache materializer/writer rather than the shaped API response. Snapshot and
read-replica requests skip direct fill when derivative routing is available because those
requests remain read-only.

If a document exceeds a SQL Server native JSON storage limit, the cache writer rolls back
that write and leaves its durable projection work pending. Projection can continue with
other documents, and API reads for the affected document use the relational source.
An administrative drain reports the affected document and keeps its work pending. Update
or remove the source document before resuming the command. An online rebuild stays in
`Rebuilding` until it drains all durable work to completion.

### Create-only guardrails and reruns

Provisioning is still create-only: it does not migrate an older DocumentCache shape,
reconcile arbitrary drift, or classify every partial database state. Phase-zero checks are
bounded to the effective-schema hash, required singleton safety for
`dms.DataStoreIdentity` and `dms.DocumentCacheState`, known legacy DocumentCache artifacts
(`DocumentCache.Etag`, `UX_DocumentCache_DocumentUuid`, and
`IX_DocumentCache_ProjectName_ResourceName_LastModifiedAt`), PostgreSQL enqueue-owner
prerequisites, and the [SQL Server physical baseline](../reference/design/backend-redesign/design-docs/ddl-generation.md#sql-server-physical-baseline-preflight).
Other incompatible objects are allowed to fail through ordinary provider DDL execution.

On a completed same-hash database, provisioning preserves `SourceIdentity`, projection
lifecycle, `CacheAheadRecoveryRequired`, cache rows, pending work, existing enqueue
timestamps, and the SQL Server physical marker where applicable. Compatible reruns use
the normal existence-check and replaceable function/trigger patterns to finish or
refresh generated definitions. If a known legacy
cache artifact is present, drop and recreate the database rather than expecting in-place
repair.

`ddl provision` executes generated statements in one transaction after any optional
database-creation pre-step; a failure rolls that transaction back. `ddl emit` writes
transaction-free SQL for review/manual use.

### Provider trigger security

PostgreSQL provisioning creates or safely reuses a locked-down `NOLOGIN`
`edfi_dms_enqueue_owner` role and gives the authenticated provisioning principal only the
direct membership needed to own and refresh the enqueue functions. That owner is not a
runtime DMS credential; production still uses the deployment-supplied data-store
credential. Separate CDC principals and grants belong to the
[provider setup contract](../reference/design/backend-redesign/design-docs/cdc/cdc-streaming.md#connector-topology-and-provider-setup);
see the [security checklist](../reference/cdc-documentation/operations-runbook.md#security-consumer-evidence).

SQL Server uses the existing same-owner ownership chain for the enqueue trigger and
referenced `dms` tables. The generated trigger has no `EXECUTE AS`, enqueue user, or
enqueue role.

### Scripted local provisioning

For the local Docker E2E stack, the helper
[`provision-e2e-database.ps1`](../eng/docker-compose/provision-e2e-database.ps1)
wraps the above; see [`eng/docker-compose/README.md`](../eng/docker-compose/README.md).

## 3. Schema-fingerprint validation — how DMS validates schema on first use

The relational backend records a **fingerprint** of the effective schema in the database
at provisioning time, then verifies it before serving traffic. This guarantees the
running service and the database agree on exactly one effective schema input fingerprint.
It does not verify every physical mapping feature; same-hash mapping changes require the
deliberate reprovisioning and catalog checks described above.

### Where the fingerprint lives

The fingerprint is a single row in the `dms.EffectiveSchema` singleton table (column names in
[`EffectiveSchemaTableDefinition.cs`](../src/dms/backend/EdFi.DataManagementService.Backend.External/EffectiveSchemaTableDefinition.cs);
the table DDL and the singleton `CHECK` constraint are emitted by
[`CoreDdlEmitter.cs`](../src/dms/backend/EdFi.DataManagementService.Backend.Ddl/CoreDdlEmitter.cs)):

| Column | Meaning |
|---|---|
| `EffectiveSchemaSingletonId` | always `1` (a `CHECK` constraint enforces the single row) |
| `ApiSchemaFormatVersion` | the ApiSchema format version |
| `EffectiveSchemaHash` | 64-char lowercase hex SHA-256 of the effective schema |
| `ResourceKeyCount` | number of resource keys |
| `ResourceKeySeedHash` | 32-byte SHA-256 over the resource-key seed |
| `AppliedAt` | when the row was written |

The hash algorithm versions are pinned in
[`SchemaHashConstants.cs`](../src/dms/core/EdFi.DataManagementService.Core/Utilities/SchemaHashConstants.cs).
Bumping `HashVersion` or `RelationalMappingVersion` deliberately forces a new
`EffectiveSchemaHash` even for identical schema content; bumping `ResourceKeySeedHashVersion`
forces a new `ResourceKeySeedHash` (the separate resource-key seed hash), not the
`EffectiveSchemaHash`.

### Guards baked into the DDL (provision time)

The generated DDL ([`SeedDmlEmitter.cs`](../src/dms/backend/EdFi.DataManagementService.Backend.Ddl/SeedDmlEmitter.cs),
assembled by [`FullDdlEmitter.cs`](../src/dms/backend/EdFi.DataManagementService.Backend.Ddl/FullDdlEmitter.cs))
protects the database in two places:

- **Preflight** (search the script for the full `-- Phase 0: Bounded Provisioning Guards` header). Before any DDL runs,
  if `dms.EffectiveSchema` already exists with a *different* hash, the script raises an error and
  aborts. You cannot accidentally re-provision an existing database for a different effective schema.
  The same phase performs only the bounded DocumentCache safety checks described above; it
  is not a full schema-drift validator.
- **Seed insert-if-missing + validate** (search for the full `-- Phase 10: Seed Data (insert-if-missing
  + validation)` header). The fingerprint row is inserted only if absent
  (`ON CONFLICT DO NOTHING` / `IF NOT EXISTS`), then the stored `ApiSchemaFormatVersion`,
  `ResourceKeyCount`, and `ResourceKeySeedHash` are validated against the expected values and
  the script fails on any mismatch.

### The runtime first-use check

When DMS starts, it reads the stored fingerprint
([`DatabaseFingerprintReaderSupport.cs`](../src/dms/backend/EdFi.DataManagementService.Backend/DatabaseFingerprintReaderSupport.cs),
with PostgreSQL/SQL Server reader implementations in the respective backend projects) and
compares it to the effective schema it loaded. The check runs in
[`ValidateDatabaseFingerprintMiddleware`](../src/dms/core/EdFi.DataManagementService.Core/Middleware/ValidateDatabaseFingerprintMiddleware.cs):

- If `dms.EffectiveSchema` (or its singleton row) does not exist, the database is treated as not yet
  provisioned and requests receive **HTTP 503** (`ForDatabaseNotProvisioned`); run `ddl provision` to
  initialize the schema. Like the mismatch cases below, this result is cached for the process lifetime —
  if you provision after the service has already tried to use the database, restart it.
- If the stored hash does **not** match the loaded effective schema, requests receive **HTTP 503**
  with a detail explaining that the database was provisioned for a different effective schema and
  that it **must be reprovisioned with `ddl provision` against a fresh database and the service
  restarted** to clear the cached validation state.
  Fresh reprovisioning is the default remediation. An independently validated,
  metadata-compatible physical migration may instead use the bounded
  [re-stamp procedure](#re-stamping-after-a-validated-physical-migration) below;
  ordinary provisioning and runtime never update a mismatched stamp automatically.

Immediately after the fingerprint check, each routed resource pipeline runs a second first-use check,
[`ValidateResourceKeySeedMiddleware`](../src/dms/core/EdFi.DataManagementService.Core/Middleware/ValidateResourceKeySeedMiddleware.cs)
(pipeline order in [`ApiService.cs`](../src/dms/core/EdFi.DataManagementService.Core/ApiService.cs)), which
compares the stored `ResourceKeyCount` and `ResourceKeySeedHash` against the loaded effective schema.
A resource-key-seed mismatch also returns **HTTP 503** with the same remediation — reprovision against
a fresh database and restart the service. (The available-change-versions endpoint runs only the
fingerprint check, not this seed check.)

> [!IMPORTANT]
> All first-use validation failures — not-provisioned, hash mismatch, and resource-key-seed
> mismatch — are cached for the process lifetime. Reprovisioning alone does not clear
> a 503 — you must also restart the DMS process. See
> [§7, "no hot reload"](#7-e2e-setupteardown-and-the-no-hot-reload-rule).

## 4. Debugging the write/read paths and update tracking (stored stamps)

### Write and read at a glance

On **write**, a document's JSON is *flattened* into the per-resource relational tables; on
**read**, the rows are *reconstituted* back into JSON. The mapping rules and their rationale
are in the design docs:

- [`flattening-reconstitution.md`](../reference/design/backend-redesign/design-docs/flattening-reconstitution.md)
- [`update-tracking.md`](../reference/design/backend-redesign/design-docs/update-tracking.md)
- [`change-queries.md`](../reference/design/backend-redesign/design-docs/change-queries.md)

### Write design

The write path stamps the documents it creates; the triggers stamp every update and delete. A create
allocates the version with the `dms.Document` row and inserts the resource root with `ContentVersion`,
`ContentLastModifiedAt` and `ContentCreatedAt` set. In an update the write path leaves out the tables that do
not change, but only the triggers decide whether the document changed, because they compare the values as the
columns store them.

Before a create touches a resource table, the write path announces the document together with the id of the
transaction: in the transaction-local settings `dms.writer_transaction` and `dms.writer_document` on
PostgreSQL, and in the session context keys `dms.WriterTransactionId`, `dms.WriterDatabaseId` and
`dms.WriterDocumentId` on SQL Server. A stamping trigger that fires for added rows leaves right away when they
all belong to that document. The triggers stamp everything else: updates, deletes, SQL that people run
directly, and the rows of other documents that an identity cascade updates. `dms.Descriptor` is written rarely
and its trigger always does the work.

SQL that changes the tables directly does not have to set any stamp, and must not set the names above.
The rules for it are in
[`update-tracking.md`](../reference/design/backend-redesign/design-docs/update-tracking.md).

The foreign keys, their delete actions and the rules for stamps are the same on both databases. SQL Server
differs in these points:

- **Triggers.** Every table has one stamping trigger, `TR_<table>_Stamp`, while PostgreSQL has three per child
  table, one for each operation. The triggers of the resource tables use no table variables, because SQL
  Server sets those up whenever a trigger fires, also when it leaves right away, as it does in a create. A
  statement that changes rows of one document, as nearly all do, stamps that document by its id; only a
  statement over several documents runs the set-based form, which sorts. While the
  [canonical write counters](CANONICAL-WRITE-TELEMETRY.md) observe a create, the write path does not
  announce it, so that the triggers do the work the counters count.
- **Creates.** The first command of a write looks for an existing document and then checks and reads it. When
  there is none, SQL Server skips those checks and reads. PostgreSQL cannot branch in a plain command: it
  runs them and they find no row.
- **Natural-key lookups.** A lookup of one key binds its values as parameters, a lookup of several binds them
  as one JSON list.
- **Plans.** Natural-key lookups and single-record authorization checks use `KEEPFIXED PLAN`, so a
  statistics change under load does not recompile them. A kept plan can come from an empty database,
  so the statements leave the optimizer no choice that depends on the table sizes: they fix the join
  order, and the lookups also name their index and all of its key columns.
- **Child tables** are clustered by document and `Ordinal`; their primary key is nonclustered.

### Stored stamps and tracked-change tables

The write path sets the stamps of the documents it creates, and the triggers described here do the
rest; see [Write design](#write-design).

Each document has a `ContentVersion` on `dms.Document` (allocated from the global sequence) and
an authoritative `ContentLastModifiedAt` on its resource root or `dms.Descriptor`. The owner also
mirrors `ContentVersion`. **Stamping triggers** maintain those stamps in one transaction, including
child/extension and identity-cascade changes; `dms.Document` has no last-modified timestamp.
No-op writes preserve stamps. Document insertion allocates the initial version and owner insertion
copies it while generating its timestamp. Owner insertion also sets `ContentCreatedAt` from that
same timestamp; it is not a stamp, and every later write preserves it. Every stamp the stamping
triggers write in one transaction uses one timestamp on both engines (PostgreSQL's `now()`; on SQL
Server, the first trigger stamp's `sysutcdatetime()` reading, kept in the session context for that transaction), so a
trigger stamp that follows another in the creating transaction leaves the two values equal. Document locks, optimistic concurrency and projection
enqueueing remain version-only. Those triggers
also populate per-resource **tracked-change tables** that live under a per-project schema named
`tracked_changes_<projectSchema>` (for example the `tracked_changes_edfi` schema), recording the
old/new identity and securable values plus a `ChangeVersion`. Descriptors share
`tracked_changes_edfi.Descriptor`, routed by `ResourceKeyId`, with old/new namespace/code
snapshots and retained owning `DocumentId`, UUID `Id`, version and creation time. It has no
descriptor discriminator or FK requiring a live owner; history survives deletion. Resource
history snapshots dereference stored `int` values through `dms.Descriptor.DescriptorId`.

The triggers stamp a document once for the consecutive statements of a transaction that touch
only it, so a write that changes several tables of one document allocates one `ContentVersion`.
The first stamp records a marker, and later firings for the same document return without
stamping. When a stamp looks missing or doubled, read the marker inside the transaction that made
the change:

- PostgreSQL: the transaction-local settings `dms.stamped_transaction`, `dms.stamped_document`
  and `dms.stamped_version`, for example `SELECT current_setting('dms.stamped_document', true)`.
- SQL Server: the session-context keys `dms.MarkerTransactionId`, `dms.MarkerDatabaseId`,
  `dms.MarkerDocumentId` and `dms.MarkerContentVersion`.

The triggers own these names; nothing else should write them. A document is stamped again in one
transaction by a root delete, by an identity change of a root that tracks key changes, after
another document was stamped in between, and by a statement that changes rows of several
documents. On PostgreSQL a statement over several roots may leave out the root that holds the
marker, because the root trigger fires per row. See the
[stamp marker contract](../reference/design/backend-redesign/design-docs/change-queries.md#concrete-resource-version-mirror-and-authoritative-timestamp).

A database provisioned by 8.1.0 has triggers that stamp once per statement and do not know the
documents that the write path announces, so a create can report an older version than the stored one. DMS
8.1.1 refuses that database because its hash is a `v3` hash. Do not re-stamp the hash before the triggers
are replaced; see [mapping version `v4`](#mapping-version-v4-811). In the generated DDL the triggers are
`CREATE OR ALTER TRIGGER` statements on SQL Server, and `CREATE OR REPLACE FUNCTION` followed by
`DROP TRIGGER IF EXISTS` and `CREATE TRIGGER` on PostgreSQL.

A database template package built before this change restores a database with the old triggers.
Replace it with a package built for 8.1.1. `Assert-TemplateSchema.ps1`
does not read trigger bodies, so it does not tell the two apart.

Direct SQL that creates a document must insert the `dms.Document` row and its resource root in one
transaction. A root inserted for a document row that an earlier transaction committed keeps that
row's old `ContentVersion`, and a client that filters by change version may never receive the
document. SQL that cannot use one transaction must set `dms.Document.ContentVersion` to the next
`dms.ChangeVersionSequence` value in the transaction that inserts the root, before the insert. See
[Initialization on insert](../reference/design/backend-redesign/design-docs/update-tracking.md#initialization-on-insert-normative).

When debugging a stamp or a
tracked-change row, these are the sources of truth:

- [`RelationalModelDdlEmitter.cs`](../src/dms/backend/EdFi.DataManagementService.Backend.Ddl/RelationalModelDdlEmitter.cs) (per-resource root tables) and [`CoreDdlEmitter.cs`](../src/dms/backend/EdFi.DataManagementService.Backend.Ddl/CoreDdlEmitter.cs) (descriptors) — the stamping-trigger bodies that write the `ContentVersion` / `ContentLastModifiedAt` stamps and initialize `ContentCreatedAt` on insert
- [`TrackedChangeTriggerBodyEmitter.cs`](../src/dms/backend/EdFi.DataManagementService.Backend.Ddl/TrackedChangeTriggerBodyEmitter.cs) — the trigger bodies that write the tracked-change rows (they read the already-stamped `ContentVersion`)
- [`DeriveTrackedChangeInventoryPass.cs`](../src/dms/backend/EdFi.DataManagementService.Backend.RelationalModel/SetPasses/DeriveTrackedChangeInventoryPass.cs) — how the tracked-change table inventory and columns are derived

Inspect the relevant per-resource table under that schema (for example
`tracked_changes_edfi.<resourceTable>`) directly to see the `OldX`/`NewX` value columns, the
document `Id`, and the `ChangeVersion` for a given write. Only the separator after the `Old` or
`New` prefix is removed; source-name underscores are preserved, for example
`OldStudent_DocumentId`.

#### Read metadata (`_etag`, `_lastModifiedDate`)

On read, `_lastModifiedDate` uses the authoritative root/descriptor `ContentLastModifiedAt`,
formatted as UTC `yyyy-MM-ddTHH:mm:ssZ` (fractional seconds discarded without rounding). `_etag` is
composed from `ContentVersion` plus the active representation `variantKey`; the materialized
content is not hashed to build `_etag`. When a served `_etag` or `_lastModifiedDate` looks wrong,
start here:

- [`RelationalReadMaterializer.cs`](../src/dms/backend/EdFi.DataManagementService.Backend/RelationalReadMaterializer.cs) — composes `_etag` and serves `_lastModifiedDate` for resources
- [`DescriptorDocumentMaterializer.cs`](../src/dms/backend/EdFi.DataManagementService.Backend/DescriptorDocumentMaterializer.cs) — the same for descriptors

Ordinary GET-by-id/page metadata SELECTs join the compiled root by `DocumentId` inside the
existing hydration batch. Descriptor metadata reads join its owning `DocumentId`; compact
`DescriptorId` remains the stored-reference key. PUT and descriptor delete-target UUID lookups
remain document-only when they need identity/version, preserving wrong-resource behavior without
a new timestamp-only query. Standalone hydration appends a document-only version fence and
retries the whole acquisition on drift/disappearance, up to three attempts. Cache source reads
and final rereads likewise use owner timestamps and reject incoherent candidates or stable
missing owners. See the [read/cache contracts](../reference/design/backend-redesign/design-docs/transactions-and-concurrency.md#authoritative-response-metadata).

Representation restamping allocates document versions, updates the mapped root/descriptor by
`DocumentId` and captures its persisted timestamp in the same transaction. Missing owners roll
back the page and any enqueued work. Body, identity and tracked history remain unchanged; the
existing document-version trigger drives projection work when the lifecycle enables it.

#### Change-version filtering (`minChangeVersion` / `maxChangeVersion`)

Root and descriptor tables carry a **mirrored** `ContentVersion`, an **authoritative**
`ContentLastModifiedAt` and a creation-time `ContentCreatedAt` (`ColumnKind.MirroredContentVersion` /
`ColumnKind.AuthoritativeContentLastModifiedAt` / `ColumnKind.AuthoritativeContentCreatedAt`).
The query-time change-version filter ranges over `ContentVersion`. Descriptor live windows use
`IX_Descriptor_ResourceKeyId_ContentVersion_DocumentId`; history windows use
`IX_Descriptor_ResourceKeyId_ChangeVersion` on the shared history table.

- [`DeriveContentVersionMirrorPass.cs`](../src/dms/backend/EdFi.DataManagementService.Backend.RelationalModel/SetPasses/DeriveContentVersionMirrorPass.cs) — derives the version mirror, authoritative timestamp and creation time on root resource tables (the core DDL pass owns those columns on `dms.Descriptor`)
- [`RelationalQueryPageKeysetPlanner.cs`](../src/dms/backend/EdFi.DataManagementService.Backend/RelationalQueryPageKeysetPlanner.cs) — the change-version range predicate (`ChangeVersionFilterConstants`, `AppendChangeVersionPredicates`)

The relational `/deletes` and `/keyChanges` paths use
[`TrackedChangeQueryPlanner.cs`](../src/dms/backend/EdFi.DataManagementService.Backend/ChangeQueries/TrackedChangeQueryPlanner.cs)
and retained old identity/securable values. Descriptor routes bind the compile-time qualified
`ResourceKeyId`. Descriptor recreation checks and custom-view descriptor seeks compare the lowered
whole URI plus `ResourceKeyId`, the same descriptor identity the write path uses; namespace
authorization is unchanged. See [change-queries.md](../reference/design/backend-redesign/design-docs/change-queries.md)
for the endpoint contract.

`newestChangeVersion` is the current value reported by the provider's change-version sequence, not
`MAX(ContentVersion)` over `dms.Document`. After identity stamp columns were removed from
`dms.Document`, document inserts and identity-changing root updates allocate one sequence value
instead of two: they formerly wrote both a content stamp and an identity stamp. Child scopes and
content-only root updates already allocated only one value. The reported watermark therefore no
longer appears one value ahead of the stored `ContentVersion` for document inserts and
identity-changing root updates. Database sequences can still have ordinary gaps, for example from
rolled-back transactions; SQL Server sequence-cache recovery after a restart can also leave
`current_value` ahead of every stored `ContentVersion`.

Compatibility note: change-version filters use inclusive bounds. A client that stores the previous
`newestChangeVersion` and later resumes by passing it as `minChangeVersion` can receive the boundary
item again. Incremental extraction clients should treat change-query windows as idempotent and
deduplicate by the appropriate resource identity and change version, or advance their lower bound
according to their own resume policy.

### SQL Server string filter parameters (DMS-1563)

SqlClient sizes an unsized string parameter from its current value, so one filtered query was
declared `nvarchar(4)`, `nvarchar(6)`, `nvarchar(7)`, and so on, and SQL Server compiled a plan for
each declaration. Filtered reads therefore declare every string parameter from its plan contract,
never from its value:

- A resource property filter carries its mapped column length, and a descriptor endpoint filter
  carries the `dms.Descriptor` column length (`DescriptorStringColumnLengths`). The planners attach
  that `QuerySqlStringContract` to the predicate, and it travels through the page, total-count,
  partition-boundary and hydration parameter inventories.
- `PlannedQueryParameterBinder` declares the parameter `nvarchar(n)` for a contract of up to 4,000
  characters and `nvarchar(max)` for a longer or unbounded one. A null value takes the same
  declaration.
- SQL Server namespace authorization prefix patterns are claim data, lengthened by escaping and
  the appended wildcard, so they have no bounded contract and are declared `nvarchar(max)`.
- A value wider than its contract, in UTF-16 code units, is refused with an exception rather than
  silently truncated by `SqlParameter.Size`, including for a bounded contract declared `max`.
  Client filters never reach that: they are rejected with HTTP 400 beforehand (see
  [Data strictness](DATA-STRICTNESS.md#query-filter-values-longer-than-the-fields-maxlength)).
- PostgreSQL parameters, structured table-valued parameters and the selected-page JSON parameter
  are configured exactly as before.

### SQL Server write parameters (DMS-1721)

POST, PUT and DELETE commands follow the same rule, implemented once in `MssqlParameterDeclarations`
and shared with the filter binder above. Every write parameter is declared from the column or
contract it is bound to, so a short value, a long value and a null declare the same type and each
write batch keeps one cached plan:

- Row inserts and updates declare each parameter from its column's scalar type. The POST
  target-capture `@nk` operands use the key column's type, the `dms.Descriptor` fields use
  `DescriptorStringColumnLengths` and `date`, and proposed relationship subjects use the root
  column they are read from.
- A decimal is declared `decimal(p,s)` and bound as a `SqlDecimal` rounded to the column's scale,
  half away from zero, which is how SQL Server's own assignment rounds. A value with more integer
  digits than the column holds is refused before execution.
- A date-time is declared `datetime2(7)`, the column's type, not the legacy `datetime` SqlClient
  infers, so values before 1753 store.
- The capture predicate compares rather than stores, so a decimal key value that is not exact at
  its column's scale is a definite miss instead of rounding into a match.
- The descriptor identity probe declares its URI `nvarchar(max)` and refuses no URI, so SQL Server
  still decides a collation alias wider than 4,000 UTF-16 code units. Capture and reference
  resolution keep their 4,000-unit limit and miss beyond it.
- Namespace prefix patterns and `@proposedNamespace` are declared `nvarchar(max)` only when
  `NamespaceAuthorizationExecutionRequest.IsWrite` is set; every write and delete caller sets it,
  and GET-by-ID keeps its inferred declarations.
- A refused value stops its command before any statement runs, and the write answers the
  `urn:ed-fi:api:system` 500 that SQL Server's own rejection of the value produced. Lookups that
  run before the request's verdict therefore treat such a value as a miss and never bind it, and
  a DML command that carries proposed authorization runs those checks as commands of their own
  first when one of its values would be refused, so the caller still sees the denial.
- PostgreSQL command text, parameter types and binding are unchanged.

## 5. Mapping packs (optional)

A "mapping pack" (`.mpack`) is a planned ahead-of-time-compiled artifact that would let DMS load
precompiled mapping sets instead of compiling them at runtime.

**Current behavior:** with the default settings (`Enabled=false`), mapping sets are
**compiled at runtime** from the effective schema. Mapping packs are **not available yet** —
the pack store is a no-op and pack decoding is not implemented, so there is no `pack build`
workflow to run today. The configuration surface, however, already exists and is bound and
validated. Note that mapping-set resolution runs eagerly at startup: if you set `Enabled=true`
with no pack present, the no-op pack store returns nothing and DMS **fails to start** when
`Required=true` or `AllowRuntimeCompileFallback=false` (with the defaults — `Required=false`,
`AllowRuntimeCompileFallback=true` — it falls back to runtime compilation).

The `MappingPacks` configuration section
([`appsettings.json`](../src/dms/frontend/EdFi.DataManagementService.Frontend.AspNetCore/appsettings.json),
bound to [`MappingSetProviderOptions`](../src/dms/backend/EdFi.DataManagementService.Backend.External/MappingSetProviderOptions.cs)):

| Key | Default | Meaning |
|---|---|---|
| `Enabled` | `false` | Load mapping packs. When `false`, runtime compilation is used directly. |
| `Required` | `false` | Fail fast if a pack is missing/invalid (only meaningful when `Enabled=true`). |
| `RootPath` | `null` | Filesystem root for `.mpack` files (used only when `Enabled=true`). |
| `AllowRuntimeCompileFallback` | `true` | Allow runtime compilation when a pack is enabled but not found. |
| `FailureCooldownSeconds` | `0` | Seconds a faulted cache entry is retained; `0` evicts immediately. |
| `CacheMode` | `InMemory` | Cache strategy (currently only `InMemory`). |

Validation rule: `Required` cannot be `true` while `Enabled` is `false`
([`MappingSetProviderOptionsValidator`](../src/dms/backend/EdFi.DataManagementService.Backend.Plans/MappingSetProviderOptionsValidator.cs)).

For the planned format and compilation model, see
[`aot-compilation.md`](../reference/design/backend-redesign/design-docs/aot-compilation.md) and
[`mpack-format-v1.md`](../reference/design/backend-redesign/design-docs/mpack-format-v1.md).

## 6. Running the relevant tests locally

### Unit tests

The DDL generator has extensive deterministic / golden-file unit coverage (the
`EdFi.DataManagementService.Backend.Ddl.Tests.Unit` project and related relational-model
tests). Run them with the standard `dotnet test` against the project.

### Integration tests (real databases, in-process)

- **`api-schema-tools` CLI integration** —
  [`EdFi.DataManagementService.SchemaTools.Tests.Integration`](../src/dms/clis/EdFi.DataManagementService.SchemaTools/README.md#integration-tests).
  PostgreSQL is **required** (tests fail if it is unreachable, by design). SQL Server tests
  also **run by default**: the test project's committed `appsettings.json` supplies an
  `MssqlAdmin` connection string pointing at `localhost`, and the skip guard only checks that
  `MssqlAdmin` is set (no connectivity probe), so they fail on connection errors if no SQL
  Server is reachable there. They report as skipped only if `MssqlAdmin` is removed from the
  committed config; point them at a different server via `appsettings.Test.json` or the
  `ConnectionStrings__MssqlAdmin` environment variable.
- **Backend integration** — `EdFi.DataManagementService.Backend.Postgresql.Tests.Integration` and
  `EdFi.DataManagementService.Backend.Mssql.Tests.Integration` provision a fresh database from the
  generated DDL, run against it, and drop it on teardown.
- **API-level integration** —
  [`EdFi.DataManagementService.Tests.Integration`](../src/dms/tests/EdFi.DataManagementService.Tests.Integration/README.md)
  exercises an in-process DMS against real databases (not the Docker stack).

### End-to-end (E2E) tests

E2E runs against the Docker stack. The full setup is documented in
[`eng/docker-compose/README.md`](../eng/docker-compose/README.md); the suite itself is described in
[`src/dms/tests/EdFi.DataManagementService.Tests.E2E/README.md`](../src/dms/tests/EdFi.DataManagementService.Tests.E2E/README.md).
A typical shard run from the repo root:

```powershell
./build-dms.ps1 E2ETest -EnvironmentFile ./.env.e2e -TestFilter "(Category=@e2e-ci-shard-3)&(Category!=@MssqlOnly)"
```

The `@MssqlOnly` exclusion keeps SQL Server-only scenario variants out of a PostgreSQL run.

The environment file lives at [`eng/docker-compose/.env.e2e`](../eng/docker-compose/.env.e2e);
`build-dms.ps1` resolves the `./.env.e2e` argument to that location automatically.

> [!NOTE]
> The setup/teardown helpers
> [`setup-local-dms.ps1`](../src/dms/tests/EdFi.DataManagementService.Tests.E2E/setup-local-dms.ps1)
> and `teardown-local-dms.ps1` start and stop the local stack.

## 7. E2E setup/teardown and the "no hot reload" rule

The loaded effective schema has **no hot reload**. Ordinary provisioning does not
perform in-place migrations; the bounded administrative exception below records
an independently validated physical migration. Changing any `ApiSchema.json` input changes the effective schema hash, and
a DMS instance running against a database provisioned for the old hash will fail the first-use
fingerprint check and return **HTTP 503** (see [§3](#3-schema-fingerprint-validation--how-dms-validates-schema-on-first-use)).

So, after **any** schema change, the developer loop is:

1. **Re-provision a fresh database** for the new effective schema (`api-schema-tools ddl provision`
   against a clean database, or the scripted helper).
2. **Restart the DMS process** so it reloads the schema and clears the cached fingerprint
   validation state.

This is exactly what the test infrastructure does: integration fixtures create a fresh database
from the generated DDL per run and drop it on teardown, and the E2E setup tears down stale state
(including removing a stale `.bootstrap` workspace) before starting. Because each run provisions
cleanly, ordinary fixtures do not update an already-provisioned database in place.
The dedicated schema re-stamp migration fixture exercises the explicit exception.

> [!WARNING]
> If you change a schema and only restart the service (without reprovisioning), or only
> reprovision (without restarting), you will still see 503s. Both steps are required.

### Re-stamping after a validated physical migration

Fresh provisioning remains the normal development, test, and deployment path.
For a separately designed and validated data-preserving physical migration,
`api-schema-tools ddl re-stamp` provides a bounded administrative exception for
updating the database's fingerprint metadata. The command validates the current
singleton, resource-key seeds, and schema components, then atomically changes
only the effective hash and its component associations. It preserves
`AppliedAt`, resource keys, and the other singleton values. A valid target
fingerprint is a read-only success; missing or corrupt metadata is an error.

The operator owns the migration recipe, backup/recovery boundary, physical DDL,
and post-migration validation. Stop DMS, workers, and other metadata writers;
apply and validate the physical change; run the command with the target core and
extension schemas and `--migration-completed`; run ordinary `ddl provision`
separately; complete any required representation correction described below;
then restart services and verify runtime admission and affected API
operations. Provisioning's ordinary hash mismatch guard remains in force. A
successful provision pass does not verify every existing physical object and
can miss an omitted migration, such as a missing column on an existing table.
Independently validate physical shape before re-stamping and verify affected
API operations before reopening traffic. A failed provision pass does not undo
the committed re-stamp: keep services stopped and follow the migration's
recovery procedure. A successful metadata update does not certify physical
shape, promise automatic rollback, or certify CDC continuity. If commit transport fails, treat the result
as uncertain, inspect the database, and retry with identical inputs while
services remain stopped. A valid target stamp is a no-op on retry.

The re-stamp role requires `SELECT` on all three metadata tables, `UPDATE` on
`dms.EffectiveSchema`, and `DELETE`/`INSERT` on `dms.SchemaComponent`, plus
database/schema access. On PostgreSQL, all three tables are locked in
`SHARE ROW EXCLUSIVE` mode; ownership or `MAINTAIN`, `UPDATE`, `DELETE`, or
`TRUNCATE` privilege is required on each table, even `dms.ResourceKey` and even
for an unconfirmed or matching invocation. Prefer `MAINTAIN` on `ResourceKey`
where available to avoid granting data mutation. Retain the locks to exclude
concurrent metadata writers. Physical migration and provisioning require their
own privileges; see the linked command reference for details.

The command preserves stored `dms.DocumentCache` entries and document versions. A new hash still changes
the ETag of every resource and makes the stored cache entries unusable; see
[ETags and the document cache after the upgrade](#etags-and-the-document-cache-after-the-upgrade).
If the migration changes API document representations, plan and complete the
supported offline [DocumentCacheAdmin representation-restamp procedure](../src/dms/clis/EdFi.DataManagementService.DocumentCacheAdmin/README.md#representation-restamp)
before reopening traffic and validate affected reads afterward. A process
restart does not invalidate stored cache entries, and a cache rebuild alone
does not carry out the document-version/publication changes required by a
representation correction. Cache lifecycle and CDC compatibility remain separate
migration responsibilities.

This exception does not change the fresh-database developer loop above, hot
reload behavior, the release cadence for `RelationalMappingVersion`, or the
reprovisioning requirements for changes that are not compatible fingerprint
transitions. See the [schema tools command reference](../src/dms/clis/EdFi.DataManagementService.SchemaTools/README.md#ddl-re-stamp--record-a-validated-physical-schema-migration).

For compatible metadata transitions, this command replaces the manual
EffectiveSchema/SchemaComponent re-key in [PR #1121's historical migration procedure](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/pull/1121).
Use `api-schema-tools` from the same release/build as the target DMS, together
with that deployment's exact core and extension schema inputs. The computed
hash depends on the tool's compiled relational mapping version as well as the
schema files. Both changed and matching invocations print the target effective
schema hash; compare it with the expected hash in the target DMS preflight
error before restarting. If they differ, keep services stopped and correct the
tool build or inputs. An older tool can report a successful no-op against an
old stamp while the target DMS still rejects it.

The ApiSchema format, resource-key seed fingerprint, ResourceKey ID/name/version
mappings, and component endpoint/name/version/extension flags must remain identical.
Keep any independently applicable physical migration DDL and validate it before
re-stamping. The historical procedure's mapping-version references and physical
DDL do not constitute a complete upgrade to today's schema, which has
`RelationalMappingVersion = "v4"`. A same-hash no-op cannot
repair a stale physical database or template.
