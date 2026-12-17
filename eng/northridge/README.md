<!--
SPDX-License-Identifier: Apache-2.0
Licensed to the Ed-Fi Alliance under one or more agreements.
The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
See the LICENSE and NOTICES files in the project root for more information.
-->

# Northridge dataset workflow

Tooling and recipes for producing and consuming the published Northridge DMS datasets.

Northridge is a ~10.58M document dataset used for performance and storage work at realistic
volume. There are two published artifacts, one per engine, and they are only useful as a matched
pair: comparing DMS on PostgreSQL against DMS on SQL Server is meaningful only when both datasets
hold the same documents on the same effective schema.

There is **no in-place migration path for the DMS document store**. Provisioning is create-only:
`ddl provision` emits full DDL, journaled versioned deploy scripts exist only for the Configuration
Service, and `dms.EffectiveSchema` is a deployment invariant that returns 503 on mismatch. Bringing a
published dataset onto a newer schema therefore means deploying a fresh database at the current schema
and copying the data across -- never patching the published artifact.

The v81 and v811 artifacts (see *Artifact identities*) are the recorded exceptions to that route, and
no published artifact was modified to make them: each was produced by restoring its published
predecessor and applying a separately designed, data-preserving physical migration -- v80 to DMS
revision `efc9079a0` for v81, v81 to DMS revision `c9c7e90a2` for v811 -- validated against a fresh
deployment of the same revision before publication. For v81 that is the bounded administrative
exception described in
[RELATIONAL-BACKEND.md](../../docs/RELATIONAL-BACKEND.md#re-stamping-after-a-validated-physical-migration);
v811 needed no re-stamp, because the effective schema hash is the same at both revisions and only the
physical shape under it moved. The migration scripts and their checks are not in this repository; the
Record for each artifact names them and what they verified.

## Contents

| Script | Purpose |
| --- | --- |
| [`Copy-NorthridgeDataForward.ps1`](./Copy-NorthridgeDataForward.ps1) | Copy dataset tables from a published dump into a freshly provisioned database, allocate compact descriptor keys, remap stored references/history, and assert the post-copy and checkpoint invariants |
| [`Compare-DmsSchemaSnapshot.ps1`](./Compare-DmsSchemaSnapshot.ps1) | Capture a normalized catalog snapshot of a database -- structure, trigger state, ownership, privileges and routine security attributes -- and diff two snapshots |
| [`Get-DmsResourceCount.ps1`](./Get-DmsResourceCount.ps1) | Per-resource document counts for PostgreSQL or SQL Server, and the both-direction reconciliation between two count sets |
| [`Add-NorthridgeGapDocument.ps1`](./Add-NorthridgeGapDocument.ps1) | POST documents through the DMS API from a manifest and verify each with a GET-by-id |

The database-oriented scripts run PostgreSQL and SQL Server client tools **inside containers**, so no
host `psql`, `pg_restore`, `pg_dump`, or `sqlcmd` installation is required.
`Add-NorthridgeGapDocument.ps1`, `Compare-DmsSchemaSnapshot.ps1` and `Copy-NorthridgeDataForward.ps1`
support `-WhatIf` and print their plan without contacting a database. `Get-DmsResourceCount.ps1` does
not: it has no `-WhatIf`, and never writes to a database -- only to its own output file.

[`tests/SchemaSnapshotSecurity.Tests.ps1`](./tests/SchemaSnapshotSecurity.Tests.ps1) covers the part of
`Compare-DmsSchemaSnapshot.ps1` that a restore can silently break, and the recipe step that puts it
back. `pg_restore --no-owner --no-privileges` drops object ownership and every `GRANT`, and the DMS
enqueue functions are `SECURITY DEFINER` owned by a dedicated role with `EXECUTE` revoked from
`PUBLIC` -- `pg_get_functiondef` carries none of that, so a definition-only snapshot would report a
restored database equivalent after it had lost the privilege boundary. Step 5b of the recipe
re-applies the DDL's security block, and the suite checks that block statement by statement against
the emitter's authoritative fixture, so a change to the DDL's grants fails a pull request before it
can fail a restore. Its query-map and recipe coverage runs in the DMS pull-request Pester lane. Its
live scenarios build and drop their own databases, dump and restore one of them with the recipe's
flags to prove the compare fails before step 5b, passes after it and still fails a real constraint
change, and use cluster roles, so they
run only when `DMS_NORTHRIDGE_PG_FIXTURE_CONTAINER` names a **disposable** PostgreSQL container
(with `DMS_NORTHRIDGE_PG_FIXTURE_USER` if its superuser is not `postgres`), and self-skip otherwise.
The stack's own `dms-postgresql` is not that container: the fixtures create and drop databases and
cluster roles, and the `edfi_dms_enqueue_owner` role a bootstrapped stack owns objects through is
exactly what they must not borrow. Start a throwaway one from the stack's own image instead, wait
for it to accept connections, and remove it afterwards:

```powershell
docker run --rm -d --name nr-pg-fixture -e POSTGRES_PASSWORD=fixture postgres:18.6-alpine
$deadline = (Get-Date).AddSeconds(60)
while ($(docker exec nr-pg-fixture pg_isready -q -h localhost -U postgres 2>$null; $LASTEXITCODE) -ne 0) {
    if ((Get-Date) -gt $deadline) { throw "nr-pg-fixture did not accept connections within 60 s" }
    Start-Sleep -Seconds 1
}
$env:DMS_NORTHRIDGE_PG_FIXTURE_CONTAINER = "nr-pg-fixture"
Invoke-Pester -Path ./tests/SchemaSnapshotSecurity.Tests.ps1 -Output Detailed
docker rm -f nr-pg-fixture
```

[`tests/NorthridgeFailClosedGuards.Tests.ps1`](./tests/NorthridgeFailClosedGuards.Tests.ps1) holds
the four scripts and the recipe to the guards that stop a run from passing on nothing: two database
names that differ only in case cannot collapse to one snapshot, one count file cannot be reconciled
against itself, a `dms` base table on none of the copy tool's lists stops the copy before it loads, a
target cannot be its own source or reference, a measured checkpoint value cannot lack an
expectation, a deferred read is recorded with its final status, a date-time field is compared rather
than thrown on, a count row that does not parse stops the count instead of being skipped, two
projects' resources of one name stay two resources, the descriptor load re-points only the COPY header
and only inside the container, the recipe reads the service ports from the containers and bounds
every wait, a failed restore is recovered from without touching the reference deployment, every
secret and token the recipe sends travels as one process's environment rather than as an argument,
and the client DMS uses to call the Configuration Service is deleted and recreated in the one database the Configuration Service
reads. It needs no database and runs in the same pull-request lane.

## Why the client tools run in containers

The published restore recipe has to work for a consumer who has Docker and a checkout and nothing
else. Assuming a host PostgreSQL client installation is the most common reason a documented recipe
fails for its reader, so the scripts and the recipe below use the same containerized invocation.

## Copy legacy data into the current compact schema

Provision a fresh target and a separate reference database from the current DDL for the exact
core/extension schema set. Restore the legacy dump into a third database as the source for counts
and column-shape checks. Stop writers throughout the copy. Existing databases need deliberate
reprovisioning: `RelationalMappingVersion` remains `v3` for the 8.1 release, and matching
`EffectiveSchemaHash` values do not prove that an older physical descriptor schema is compatible.

Both Copy and Checkpoint require `-ExpectedModelManifestPath`. Use the reviewed regenerated
`relational-model.pgsql.manifest.json` for the target's exact schema set, with complete
`resource_details`. The authoritative core DS 5.2 baseline is
`src/dms/backend/Fixtures/authoritative/ds-5.2/expected/relational-model.pgsql.manifest.json`;
core plus Sample uses `Fixtures/authoritative/sample/expected/relational-model.pgsql.manifest.json`,
and core plus TPDM uses `Fixtures/authoritative/ds-5.2-tpdm/expected/relational-model.pgsql.manifest.json`.
Use outputs regenerated from the current implementation when package inputs change. A focused
synthetic manifest cannot verify a production dataset. The copy and
[`Assert-CompactDescriptor.ps1`](../DatabaseTemplates/Assert-CompactDescriptor.ps1) use the same
[`inventory reader`](../DatabaseTemplates/Compact-Descriptor.psm1), selecting each canonical stored
descriptor column once across roots, collections, extensions, copied identities and abstract
projections. Generated aliases are excluded from writes.

```powershell
$baseline = './src/dms/backend/Fixtures/authoritative/ds-5.2/expected/relational-model.pgsql.manifest.json'
./eng/northridge/Copy-NorthridgeDataForward.ps1 -Mode Copy -DumpPath /w/nr.dump `
    -SourceDatabase nr_source -TargetDatabase nr_target -ReferenceDatabase nr_reference `
    -ExpectedDocumentCount 10576794 -ExpectedModelManifestPath $baseline `
    -OutputDirectory /tmp/nr-copy -Container dms-postgresql -WhatIf
# Remove -WhatIf after reviewing the plan to run the conversion.
./eng/northridge/Copy-NorthridgeDataForward.ps1 -Mode Checkpoint -CheckpointName C2 `
    -TargetDatabase nr_target -ReferenceDatabase nr_reference -ExpectedDocumentCount 10576794 `
    -ExpectedModelManifestPath $baseline -ExpectedSourceIdentity '<source identity from C1>' `
    -OutputDirectory /tmp/nr-copy -Container dms-postgresql
```

The copied schemas include every resource and tracked-history schema in the baseline, plus `auth`.
The preflight verifies the compact target against that baseline, complete source/target table
coverage, exact column shapes for descriptor conversion and directly restored tables, and unchanged
resource-key seeds. The one exception to exact shapes is an owner's `ContentCreatedAt` (DMS-1656),
which legacy dumps predate: a target-only `ContentCreatedAt` is admitted. No source the copy
accepts has the column, because it postdates compact descriptors, which the copy refuses.
`dms.Document` retains its staging rules: source-only columns are omitted from
the target insert, and target columns absent from the source must be nullable, defaulted, identity
or generated. Source descriptor keys and stored descriptor references must be legacy bigint
document keys. Descriptor rows keep their bigint `DocumentId`
and receive native independent int `DescriptorId` values. The exact mapping is saved as
`descriptor-key-map.<target>.tsv` beside the copy evidence. Descriptor-bearing tables load through
source-shaped staging and are remapped before target insertion; a non-null reference with no
mapping stops the copy. Legacy `Uri` and `Discriminator` remain in staging only. History replaces
`Discriminator` with the qualified catalog `ResourceKeyId` without joining live owners. Exact
`ProjectName:ResourceName` and `ProjectName.ResourceName` values remain distinct across projects;
old unqualified resource names are accepted in history only if exactly one descriptor type has
that name. Unknown or ambiguous history types stop the copy and require resolving the source
type identity before retrying. Live rows accept those same qualified forms or an unqualified
resource name matching the owning document's type; their `ResourceKeyId` comes from that document.

Document IDs/UUIDs, content stamps and history IDs/versions remain intact. `dms.ReferentialIdentity`
is retired: an archive that still carries it has that entry skipped and logged, never restored or
reconciled, and a target that still has the table stops the copy. Abstract identity tables load
through the same staged path as descriptor-bearing tables, once each, and take `ResourceKeyId`
from their owning `dms.Document`; a row with no owning document stops the copy. The current combined target omits both `dms.Document.ContentLastModifiedAt` and
`dms.Document.CreatedAt`; legacy source-shaped staging can still contain them, but the target
insert omits them as source-only. The document `ContentVersion` check remains. Authoritative
descriptor and sampled stamp-bearing root rows retain their exact timestamps and versions, checked
using deterministic `DocumentId`-ordered stamp-tuple checksums as well as distributions; swapping
timestamps while preserving min/max must fail. The sampled-root scope is unchanged. Owners'
`ContentCreatedAt` is not carried: the load runs with triggers disabled and leaves it to its
default, the copy time, which is later than the carried `ContentLastModifiedAt` (see
[RELATIONAL-BACKEND.md](../../docs/RELATIONAL-BACKEND.md#reprovisioning-and-legacy-data-carry-forward)). The tool retains
row-count, FK, trigger-state, fingerprint, singleton and source-identity checks. It initializes the
native descriptor backing sequence from allocated compact keys. Copy
and Checkpoint resolve that sequence from catalog ownership and check `last_value`, `is_called`
and increment against `MAX(DescriptorId)` without calling `nextval`. Document, collection and
change-version sequences retain their existing checks.

`-WhatIf` opens neither databases nor the baseline file. Failed copies clean their temporary files
and staging schema but may leave a partially loaded target; discard and reprovision it before
retrying. A pre-existing staging schema is refused. The conversion is within this copy tool; it
introduces no in-place migration. The restore recipe and the Records below describe the published
artifacts at their recorded revisions; the v81 and v811 artifacts' own routes are stated in their Records.
Shared template rebuilds and restore verification for the combined DMS-1404/DMS-1401 schema belong
to DMS-1401; a full Northridge reload or dataset republication is not a prerequisite for either
physical change. See the
[combined template/deployment requirements](../../docs/RELATIONAL-BACKEND.md#descriptor-catalog-checks-and-template-handoff).

The live regression runs the actual custom-dump conversion on PostgreSQL 18.6, with descriptor
document keys above `Int32.MaxValue`, unequal native target keys, exact root/nested/extension/
composite remaps, deleted-row history, retained stamps, skipped legacy `dms.ReferentialIdentity`
rows, abstract identity `ResourceKeyId` from the owning document and a successful next ordinary insert.
Run it with the disposable-container environment variables described above:

```powershell
$env:DMS_NORTHRIDGE_PG_FIXTURE_CONTAINER = 'nr-pg-fixture'
Invoke-Pester -Path ./eng/northridge/tests/CompactDescriptorCarryForward.Tests.ps1 -CI -Output Detailed
```

## Artifact identities

| Item | Value |
| --- | --- |
| PostgreSQL artifact | `EdFi_DMS_Northridge_v811_20261216_PG.7z`, 501,771,734 bytes, sha256 `03838cd9444351d27c79c0b6c794ebe8cd4811dd474a9a222e3521220652497e` |
| — published at | <https://odsassets.blob.core.windows.net/public/Northridge/EdFi_DMS_Northridge_v811_20261216_PG.7z> |
| — as served | `Content-Length: 501771734`, `Content-Type: application/x-compressed`, access tier `not reported in the response headers` |
| — inner dump | `EdFi_DMS_Northridge_v811_20261216_PG.dump`, 517,169,438 bytes, sha256 `844404a2ad53659cdfa46c158fdf1dbedc83b9229471ea32f8e9a3eecbc18d25`; `pg_dump` 18.0 custom format, archive format 1.16; restore with `pg_restore` 18 or later, the major that wrote it (the compose image qualifies) |
| — contents | 10,576,801 documents across 210 resources; `dms` 10 tables, `edfi` 467, `tracked_changes_edfi` 139, `dmscs` 32, `auth` 1, `public` 1 |
| SQL Server artifact | `EdFi_DMS_Northridge_v811_20261216_MSSQL.7z`, 1,218,411,086 bytes, sha256 `e20e67117a59d722cde0e24e5ec7557f0b4ebafb39b5204764ef8ecb282e9d94` |
| — published at | <https://odsassets.blob.core.windows.net/public/Northridge/EdFi_DMS_Northridge_v811_20261216_MSSQL.7z> |
| — as served | `Content-Length: 1218411086`, `Content-Type: application/x-compressed`, access tier `not reported in the response headers` |
| — inner backup | `EdFi_DMS_Northridge_v811_20261216_MSSQL.bak`, 1,480,769,536 bytes, sha256 `9fdfd8021f22b5347076dbb45f07d55cc47088f53ac713db5a5018e1d2cb55ba`; SQL Server 2025 compressed full backup with checksums (database version 998, so SQL Server 2025 or later) |
| — contents | the same 10,576,801 documents across 210 resources; `dms` 11 tables (the ten of PostgreSQL plus `dms.MssqlPhysicalSchema`), `edfi` 467, `tracked_changes_edfi` 139, `dmscs` 32, `auth` 1 |
| Superseded | `EdFi_DMS_Northridge_v81_20261104_PG.7z` (501,783,114 bytes, sha256 `0e3616380b3c667e1404854b916d0fbe3b424029e837e0c26c9514549b2a4f6b`; inner dump sha256 `c51033e9357ad71a6ec20b89a2b3be5ba37e6b35c364648f487cfe595a7d97bf`) and `EdFi_DMS_Northridge_v81_20261104_MSSQL.7z` (1,219,819,198 bytes, sha256 `21a24f61858d8a564349230e947c9cf42daf9856c742c83ccaf4519d0b2f2786`; inner backup sha256 `38b071b1205d83ac671c2e8a7ed1c508e67fe8361de5ee1f5014764df8958049`), the DMS 8.1.0 pair at revision `efc9079a0`, both left in place at the same prefix (an anonymous `HEAD` after the v811 upload answered 200 at their sizes, recorded in the DMS-1735 evidence set); their Records below still describe them. Before them, `EdFi_DMS_Northridge_v80_20260819_PG.7z` (sha256 `49129363581eab342146e8dd9a4da95dd6f7b035f0c39ee39c9691176cd856a0`) and `EdFi_DMS_Northridge_v80_20260808_MSSQL.7z` (sha256 `2b7f1318bdbd5bcead90e6b74bfc3918ff12d31391a88f35f46f3199b6171d71`), also left in place (an anonymous `HEAD` after the v81 upload answered 200 at their original sizes, recorded in the DMS-1634 evidence set); the v80 Record below still describes them |
| Source ODS | `EdFi_Ods_Northridge_v73_20241230_PG13.7z`, sha256 `b5e1acf0ea82f226ea44a7ce6bc2c97bc2cd78342ebdd6923a98b54bc34f137e` |
| ApiSchema | `EdFi.DataStandard52.ApiSchema` v1.0.335, **core only, no TPDM** |
| Effective schema hash | `a0d39468ef30d3e99273065256bfffa42b799404ca5fbc09a8648f349d9217e1` — identical on both engines |

> The repository default for Data Standard 5.2 stages core **and** TPDM, which computes a different
> `EffectiveSchemaHash` and makes DMS answer 503 for every request. Pinning to core only is required,
> not advisory — see step 3 of the recipe for the path that actually works, and why editing
> `SCHEMA_PACKAGES` or setting it in the shell does not.

## Restore recipe -- PostgreSQL

Two different things are on record about this recipe, and they must not be read as one. The text
below is the v811 text: the v81 recipe with the pins of the `EdFi_DMS_Northridge_v811_20261216_PG`
artifact -- its name, the two checksums, the dump size and the DMS revision the step 3 guard reads --
and two wording changes that stop naming v81: the message the step 3 guard prints when it stops, and a
SQL comment in step 6. No command changed, and the step 6 inventory is the same for both artifacts.
Whether it has been executed end to end, from which text of this file and from what starting state, is
stated only in the *Recipe execution record* at the end of this document; nothing in the steps claims a
run. The superseded v81 artifact is restored with the recipe text of its own publication (this file at
commit `0fd5300f0`), from a checkout at the revision its Record names; the checksum gate of this text's
step 1 stops on it. For history: the
v80 recipe text **as it stood at that publication** -- eleven steps, branch head
`b303450ab5fd689526696cb088a76a90b7ef6c14`, recorded unchanged in
`a0eecb58a5e4051730f82ec4c12288a443307250`: no step 5b, no step 5c, and DMS started as its step 10 --
was executed from a clean slate on 2026-08-19, on a stack deliberately configured with a non-default
PostgreSQL password, a non-default `CONFIGURATION_SERVICE_DATABASE_ENCRYPTION_KEY` and a non-default
`CONFIGURATION_SERVICE_IDENTITY_ENCRYPTION_KEY`, so that nothing could pass by sharing a default with
the machine that produced the artifact. The review hardening added after that publication -- steps 5b
and 5c, the fail-closed status checks, the bounded waits, the in-memory secret handling and the
recovery helper -- is covered piecewise by the two suites named above.

The three producer-identity and data-model steps called out on DMS-1406 are mandatory rather than
conditional on your configuration differing from the producer's:

1. pinning the schema set to core only (step 3),
2. installing your own OpenIddict signing key (step 7),
3. rotating `dms.DataStoreIdentity.SourceIdentity` for a new writable restore (step 8).

The checklist below includes the other required restore gates, including the producer-local
Configuration Service rows that must be recreated before DMS can serve the restored database, and
step 5b, which is mandatory for every consumer: the restore flags that let the archive land on your
stack also drop the ownership and privilege metadata the DMS DDL sets on purpose, and step 5c is the
proof that it was put back.

> **Run this recipe from the DMS revision the artifact records** -- *DMS revision built*,
> `c9c7e90a2b715eb4cb8c495bc016d4aff84ba206` in its Record below -- or from a
> checkout whose `src/` matches it. The hash step 3 expects and the DDL step 5c compares against both
> come from `src/` at that revision; step 3 checks this and stops otherwise.
> `Copy-NorthridgeDataForward.ps1` is not a route for this artifact: it converts a legacy dump, and its
> preflight rejects v811 as it rejects v81, which already have the compact `dms.Descriptor.DescriptorId`
> and `ResourceKeyId` on the abstract identity tables. Its source is the retained v80 dump
> (`EdFi_DMS_Northridge_v80_20260819_PG`, see *Superseded* above; 10,576,801 documents), as described
> under *Copy legacy data into the current compact schema*.

```shell
DC=~/src/Data-Management-Service/eng/docker-compose   # your checkout
ART=~/northridge-artifact                             # scratch dir, needs ~12 GB
ARTIFACT=EdFi_DMS_Northridge_v811_20261216_PG

# 1. Download and verify. A checksum mismatch means stop -- do not restore a partial download.
mkdir -p "$ART" && cd "$ART"
curl -O "https://odsassets.blob.core.windows.net/public/Northridge/${ARTIFACT}.7z"
#    The status is checked rather than printed. This recipe carries no `set -e`, so on its own
#    sha256sum reports FAILED and a pasted run carries straight on into the extraction and the
#    restore with a partial, wrong, or left-over-from-last-time archive.
echo "03838cd9444351d27c79c0b6c794ebe8cd4811dd474a9a222e3521220652497e  ${ARTIFACT}.7z" | sha256sum -c - || \
  { echo "archive checksum failed -- delete ${ARTIFACT}.7z and download it again; do NOT continue"; exit 1; }

# 2. Extract, in a container so no host 7-Zip is needed. The inner dump is 517,169,438 bytes.
docker run --rm -v "$PWD:/w" alpine sh -c \
  "apk add --no-cache p7zip >/dev/null 2>&1 && cd /w && 7z x -y ${ARTIFACT}.7z >/dev/null"
#    Checked for the same reason as the archive, and because this is the file the restore
#    actually reads: a failed extraction leaves whatever dump was already in $ART, and a stale
#    one satisfies every later step while restoring the wrong dataset.
echo "844404a2ad53659cdfa46c158fdf1dbedc83b9229471ea32f8e9a3eecbc18d25  ${ARTIFACT}.dump" | sha256sum -c - || \
  { echo "extracted dump checksum failed -- delete ${ARTIFACT}.dump and extract it again; do NOT continue"; exit 1; }
DUMP="$ART/${ARTIFACT}.dump"

# 3. REQUIRED: stage the schema set as CORE ONLY, before bootstrap.
#    The artifact is provisioned for EdFi.DataStandard52.ApiSchema 1.0.335, core only, effective
#    schema hash a0d39468ef30d3e99273065256bfffa42b799404ca5fbc09a8648f349d9217e1. The repository
#    default for Data Standard 5.2 stages core PLUS TPDM, which computes a different hash and makes
#    DMS answer 503 for every request.
#
cd "$DC"
#    The recipe is for the DMS revision the artifact records: the hash below and the DDL step 5c
#    compares against both come from src/ at that revision. Compared by content, commit to commit, so
#    an equivalent commit passes; uncommitted src/ edits are not seen, and the commit has to be in the
#    clone. A path that git cannot find compares as unchanged, hence the directory test in front.
ARTIFACT_DMS_REV=c9c7e90a2b715eb4cb8c495bc016d4aff84ba206   # DMS revision built, from the Record
git cat-file -e "${ARTIFACT_DMS_REV}^{commit}" 2>/dev/null || \
  { echo "commit ${ARTIFACT_DMS_REV} is not in this clone -- fetch the full history (git fetch --unshallow) and retry; do NOT continue"; exit 1; }
test -d ../../src && git diff --quiet "$ARTIFACT_DMS_REV" HEAD -- ../../src || \
  { echo "this checkout's src/ differs from the DMS revision the artifact records -- for this recipe check out $ARTIFACT_DMS_REV, or a checkout whose src/ matches it; Copy-NorthridgeDataForward.ps1 is not a way out for this artifact: it converts the legacy v80 dump only and rejects this artifact; do NOT continue"; exit 1; }
APISCHEMA_VER=1.0.335       # the version THIS artifact was provisioned from

#    Materialize the core package. The repo pins it centrally and references it with
#    GeneratePathProperty, so restoring the project that consumes it puts the package in the NuGet
#    global-packages folder at a path you can compute.
dotnet restore ../../src/dms/core/EdFi.DataManagementService.Core.Tests.Unit
PKGROOT=$(dotnet nuget locals global-packages --list | sed 's/^[^:]*: *//' | tr -d '\r')
CORE_DIR="${PKGROOT}/edfi.datastandard52.apischema/${APISCHEMA_VER}/contentFiles/any/any/ApiSchema"
test -f "$CORE_DIR/ApiSchema.json" || { echo "core ApiSchema ${APISCHEMA_VER} is not in the package cache -- check out the
  DMS commit this artifact was produced from, whose src/Directory.Packages.props pins that version"; exit 1; }
test -f "$CORE_DIR/discovery-spec.json" || { echo "core ApiSchema ${APISCHEMA_VER} is missing discovery-spec.json"; exit 1; }
test -d "$CORE_DIR/xsd" || { echo "core ApiSchema ${APISCHEMA_VER} is missing xsd/"; exit 1; }

#    Copy the whole core package ApiSchema asset directory, ALONE as the only project in the staging
#    directory. ApiSchema.json determines the effective schema hash; discovery-spec.json and xsd/ are
#    the metadata assets DMS serves from the same manifest-backed workspace.
mkdir -p "$ART/apischema-core-only"
cp -R "$CORE_DIR/." "$ART/apischema-core-only/"

dotnet publish ../../src/dms/clis/EdFi.DataManagementService.SchemaTools \
  -c Release -p:UseAppHost=true -o .bootstrap/tools/api-schema-tools
#    No DMS_SCHEMA_TOOL_PATH is needed: `.bootstrap/tools/api-schema-tools` is the documented publish
#    location and is probed first, with the platform executable suffix handled for you.
pwsh -NoProfile -File ./prepare-dms-schema.ps1 -ApiSchemaPath "$ART/apischema-core-only"
#    Expect: "Effective schema hash: a0d39468ef30d3e99273065256bfffa42b799404ca5fbc09a8648f349d9217e1"
#    If that hash differs, STOP: the restored database will answer 503 and no later step will fix it.
#
#    -ApiSchemaPath (expert mode) is required here, and the tempting shortcuts do not work:
#      * Running prepare-dms-schema.ps1 with no arguments does stage catalog-pinned core-only, and
#        it prints the right hash -- but step 4 then refuses to start, because the wrapper compares
#        the staged package identity against the effective env's SCHEMA_PACKAGES and reports
#        "staged packages [core] vs effective packages [core, TPDM]". Expert workspaces are exempt
#        from that comparison and are reused as-is, which is why this recipe uses one.
#      * Editing SCHEMA_PACKAGES in your own env file does not survive, because the DS 5.2 overlay
#        is composed on top of it; setting it in your shell does nothing at all, because it is read
#        from the environment FILE rather than the ambient environment.
#
#    Staging must run against a clean workspace: prepare-dms-schema.ps1 refuses to overwrite one
#    staged from different inputs, failing with "workspace fingerprint mismatch". If you have staged
#    before, clear it first:  pwsh -NoProfile -File ./bootstrap-local-dms.ps1 -d -v

# 4. Bootstrap a normal PostgreSQL stack. The staged core-only workspace is reused as-is.
#    Guarded like everything else here: with no `set -e`, a bootstrap that failed part-way would be
#    followed by step 5 setting the incomplete deployment aside as the reference step 5c compares to.
pwsh -NoProfile -File ./bootstrap-local-dms.ps1 -DatabaseEngine postgresql -IdentityProvider self-contained || \
  { echo "bootstrap failed -- the reference deployment may be incomplete; fix the cause and re-run step 4; do NOT run step 5"; exit 1; }

# 5. Stop the applications, set the deployment aside, then restore. Nothing may hold a connection
#    during the rename or the restore.
#    Read the live values rather than assuming defaults. The superuser name is one of them:
#    postgresql.compose.yml sets POSTGRES_USER: ${POSTGRES_USER:-postgres}, so the container accepts an
#    override, and this recipe reads whatever the running container was given rather than adding a
#    hard-coded copy of its own -- here, and in the connection string built in step 9, where a
#    wrong name registers a data store that saves cleanly and cannot connect. This is not a claim
#    that the stack supports another superuser end to end: .env.example and the compose defaults
#    still build the DMS and Configuration Service connection strings with `username=postgres`, so the bootstrap in
#    step 4 works only with the default today. Reading the value keeps this recipe correct for the
#    stack it actually finds, and keeps it from becoming one more place that has to change.
DB=$(docker exec dms-postgresql printenv POSTGRES_DB_NAME)
DBUSER=$(docker exec dms-postgresql printenv POSTGRES_USER)
test -n "$DB" -a -n "$DBUSER" || \
  { echo "could not read the database name and superuser from the dms-postgresql container"; exit 1; }
docker stop ed-fi-api ed-fi-api-config-service

#    Keep the database step 4 deployed, under another name, rather than dropping it. Step 5c compares
#    the restored artifact against it: the bootstrap deployed the current DDL as $DBUSER on this
#    cluster, so it is the reference a restore has to match -- structure, trigger state, ownership,
#    privileges and routine security attributes -- and a rename keeps every one of those attributes
#    exactly as the deployment left them, which a dump and restore of it would not. The compare is
#    meaningful only when the checkout is at the DMS revision the artifact records (see the Record
#    below): a newer DDL differs on purpose, and the answer to that is the copy-forward, not a
#    restore.
#
#    No database name is pasted into SQL text: a supported POSTGRES_DB_NAME is not required to be a
#    well-behaved SQL identifier. dropdb and createdb take the name as a command argument, with `--`
#    protecting one that begins with a dash -- the pattern the repository's own
#    eng/docker-compose/postgresql-init.sh uses to create this database, for the same reason. There
#    is no client tool for ALTER DATABASE, so the rename is generated server-side: :'db' and :'ref'
#    are psql variables read as string literals, format('%I') quotes each as an identifier, and
#    \gexec runs the statement it produced. A reference left by an earlier attempt is refused, not
#    dropped: if $REF exists, that attempt set the deployment aside and did not finish, and $REF IS
#    the intact deployment -- see the recovery helper below.
REF="${DB}_reference"
#    PostgreSQL truncates an identifier longer than 63 bytes with a NOTICE, not an error, so a long
#    POSTGRES_DB_NAME would have the deployment renamed to a name that no later lookup of $REF finds --
#    the recovery would then report that the deployment was never set aside. Refused here, before the
#    rename, by byte length: ${#REF} counts characters, and printf rather than echo so a name is never
#    interpreted as options or escapes.
test "$(printf '%s' "$REF" | wc -c | tr -d ' ')" -le 63 || \
  { echo "$REF is longer than PostgreSQL's 63-byte identifier limit, so the deployment cannot be set aside under that name; nothing was changed"; exit 1; }

#    Recovery. A failure anywhere from createdb below through step 6 leaves $DB holding an empty,
#    partial or unproven restore and the deployment intact as $REF. Do NOT go back to step 4: the
#    bootstrap does not reset volumes, so that $DB survives it, and a second pass through this step
#    would set it aside as $REF -- over the intact deployment, which is the reference step 5c compares
#    against and cannot be rebuilt short of a wipe. Every failure guard from createdb to the end of
#    step 6 therefore runs RECOVER_FROM_REF itself before it stops -- all but one: the 5b apply, which
#    psql rolled back whole, is re-run in place, and its message says when to run the helper instead.
#    The helper refuses to touch anything unless $REF exists, drops the $DB the attempt left, renames
#    $REF back to $DB and reports what it did -- so by the time the shell stops, the cluster is as
#    step 4 left it and the next attempt resumes at step 5. The evidence of the failure outlives the
#    recovery: restore.log, the 5c diff file and the printed step 6 mismatches are all outside the
#    database that is dropped.
#    The helper reads the database name and superuser from the container rather than from this
#    shell, so the same text works pasted alone into a fresh shell -- which is what "Recovery after a
#    failed restore", after the recipe, is for: the helper itself reported a failure (a connection
#    still held), or the run was interrupted before a guard could call it. $REF is dropped only once
#    step 6 has passed, because step 6 is the last gate that needs it. The helper returns rather than
#    exits, so it never ends the shell it is pasted into.
RECOVER_FROM_REF() { # puts the deployment back under its own name after a failed restore; reads its inputs from the container
  _db=$(docker exec dms-postgresql printenv POSTGRES_DB_NAME)
  _dbuser=$(docker exec dms-postgresql printenv POSTGRES_USER)
  _ref="${_db}_reference"
  test -n "$_db" -a -n "$_dbuser" || \
    { echo "recovery: could not read the database name and superuser from dms-postgresql; nothing was changed"; return 1; }
  _ref_exists=$(docker exec -i dms-postgresql psql -U "$_dbuser" -d postgres -v ON_ERROR_STOP=1 -tA -v ref="$_ref" -f - <<'SQL'
SELECT 1 FROM pg_database WHERE datname = :'ref';
SQL
  ) || { echo "recovery: could not ask the cluster whether $_ref exists; nothing was changed"; return 1; }
  test -n "$_ref_exists" || \
    { echo "recovery: there is no $_ref, so the deployment was never set aside and $_db is still the deployment; nothing was changed"; return 1; }
  docker exec dms-postgresql dropdb -U "$_dbuser" --maintenance-db=postgres --if-exists -- "$_db" || \
    { echo "recovery: could not drop $_db -- something still holds a connection to it; the deployment is intact as $_ref; close that connection and run the recovery again (see Recovery after a failed restore)"; return 1; }
  docker exec -i dms-postgresql psql -U "$_dbuser" -d postgres -v ON_ERROR_STOP=1 -q \
    -v ref="$_ref" -v db="$_db" -f - <<'SQL' || \
    { echo "recovery: could not rename $_ref back to $_db; the deployment is intact as $_ref -- run the recovery again (see Recovery after a failed restore)"; return 1; }
SELECT format('ALTER DATABASE %I RENAME TO %I', :'ref', :'db') \gexec
SQL
  echo "recovery: the deployment is back as $_db; fix the cause, then resume at step 5"
}

#    An existing $REF is the deployment an earlier attempt set aside and did not put back. It is
#    refused, never dropped: use the paste-alone "Recovery after a failed restore" block below if you
#    mean to redo the restore, then resume at step 5.
_ref_exists=$(docker exec -i dms-postgresql psql -U "$DBUSER" -d postgres -v ON_ERROR_STOP=1 -tA -v ref="$REF" -f - <<'SQL'
SELECT 1 FROM pg_database WHERE datname = :'ref';
SQL
) || { echo "could not ask the cluster whether $REF exists; nothing was changed"; exit 1; }
test -z "$_ref_exists" || \
  { echo "$REF already exists: an earlier attempt set the deployment aside and did not put it back. Use the \"Recovery after a failed restore\" block below if you mean to redo the restore, then resume at step 5. Do NOT drop $REF -- it is the intact deployment"; exit 1; }
docker exec -i dms-postgresql psql -U "$DBUSER" -d postgres -v ON_ERROR_STOP=1 -q \
  -v db="$DB" -v ref="$REF" -f - <<'SQL' || \
  { echo "could not rename $DB to $REF -- something still holds a connection to it; nothing was restored"; exit 1; }
SELECT format('ALTER DATABASE %I RENAME TO %I', :'db', :'ref') \gexec
SQL
docker exec dms-postgresql createdb -U "$DBUSER" --maintenance-db=postgres -- "$DB" || \
  { echo "could not create database $DB; putting the deployment back under its own name"; RECOVER_FROM_REF; exit 1; }

docker cp "$DUMP" dms-postgresql:/tmp/nr.dump || \
  { echo "could not copy the dump into the container; nothing was restored, but $DB already exists empty -- putting the deployment back under its own name"; RECOVER_FROM_REF; exit 1; }

#    --exit-on-error stops at the first failed archive entry. Without it pg_restore skips the entry,
#    carries on to the end of the archive, and summarises what it swallowed as
#    "errors ignored on restore: N" -- leaving a database that is missing tables you never saw named.
docker exec dms-postgresql pg_restore -U "$DBUSER" -d "$DB" --no-owner --no-privileges \
  --exit-on-error /tmp/nr.dump > "$ART/restore.log" 2>&1
RC=$?
docker exec -u 0 dms-postgresql rm -f /tmp/nr.dump

#    Both signals are checked, because neither is sufficient alone: a non-zero status means the
#    database holds a partial restore, and an "errors ignored" line names entries that were skipped.
if [ "$RC" -ne 0 ]; then
  tail -20 "$ART/restore.log"
  echo "pg_restore exited $RC. $DB holds a PARTIAL restore -- putting the deployment back under its own name; the log is $ART/restore.log"
  RECOVER_FROM_REF; exit 1
fi
if grep -Eiq 'errors ignored on restore|pg_restore: error' "$ART/restore.log"; then
  grep -Ei 'errors ignored on restore|pg_restore: error' "$ART/restore.log"
  echo "pg_restore reported errors, so entries were skipped -- putting the deployment back under its own name; the log is $ART/restore.log"
  RECOVER_FROM_REF; exit 1
fi
echo "pg_restore finished with no reported errors"

# 5b. REQUIRED: repair the PostgreSQL security metadata that --no-owner --no-privileges dropped.
#     Those two flags are what let the archive land on YOUR stack: without --no-owner pg_restore
#     issues ALTER ... OWNER TO the producer's superuser for every object, and without
#     --no-privileges it replays the producer cluster's GRANT and REVOKE statements -- both name
#     roles your cluster need not have, and under --exit-on-error either stops the restore. Every
#     table, sequence, view and routine therefore comes back owned by $DBUSER with default
#     privileges -- which is exactly what a fresh deployment by $DBUSER produces, for every object
#     but the ones the DDL locks down on purpose. The document-projection enqueue functions are
#     SECURITY DEFINER, owned by the dedicated edfi_dms_enqueue_owner role, with EXECUTE revoked
#     from PUBLIC and from the deploying user; that role holds USAGE (not CREATE) on the dms schema,
#     SELECT on dms."DocumentCacheState" and SELECT, INSERT, UPDATE on dms."DocumentProjectionWork".
#     After a bare restore the same functions run as SECURITY DEFINER *as the superuser*, and every
#     role in the cluster may execute them. That is a privilege boundary lost, and it is invisible
#     to everything but the schema compare in 5c, which reads exactly these attributes.
#
#     The statements are Phase 9 ("Security and Grants") of the DMS PostgreSQL DDL, as emitted by
#     CoreDdlEmitter.EmitPgsqlDocumentProjectionEnqueueSecurity, in the same order and run the same
#     way -- the REVOKEs execute as the owner role, so the recorded grantor matches a fresh
#     deployment byte for byte. The role is cluster-level, so the rename and the new database above
#     leave it in place: the bootstrap in step 4 created it, and the guard refuses to run if it is
#     missing rather than create a differently shaped one. tests/SchemaSnapshotSecurity.Tests.ps1
#     checks this block statement by statement against the emitter's authoritative fixture on every
#     pull request, and runs dump -> bare restore -> this block -> compare live, so a change to the
#     DDL's security block fails there before it can fail here. Written to a file so the statement
#     that applies it runs the block from disk as one transaction, and a re-run after a fix applies
#     the same text. Guarded like every other write here: a file that could not be written must not
#     leave a stale one from an earlier attempt to be applied in its place -- and, like the guards
#     around it, the failure puts the deployment back under its own name before it stops.
cat > "$ART/repair.sql" <<'REPAIR_SQL' || { echo "could not write $ART/repair.sql, so step 5b did not run -- putting the deployment back under its own name"; RECOVER_FROM_REF; exit 1; }
DO $$
BEGIN
    IF pg_catalog.to_regrole('edfi_dms_enqueue_owner') IS NULL THEN
        RAISE EXCEPTION 'role edfi_dms_enqueue_owner does not exist in this cluster, so step 4 never deployed to it -- tear the stack down with volumes (./bootstrap-local-dms.ps1 -d -v) and start over from step 3; do not re-run step 4 over a database that holds a restore';
    END IF;
END $$;
GRANT CREATE ON SCHEMA "dms" TO "edfi_dms_enqueue_owner";
ALTER FUNCTION "dms"."TF_Document_EnqueueProjectionInsert"() OWNER TO "edfi_dms_enqueue_owner";
ALTER FUNCTION "dms"."TF_Document_EnqueueProjectionUpdate"() OWNER TO "edfi_dms_enqueue_owner";
REVOKE CREATE ON SCHEMA "dms" FROM "edfi_dms_enqueue_owner";
GRANT USAGE ON SCHEMA "dms" TO "edfi_dms_enqueue_owner";
SET ROLE "edfi_dms_enqueue_owner";
REVOKE EXECUTE ON FUNCTION "dms"."TF_Document_EnqueueProjectionInsert"() FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION "dms"."TF_Document_EnqueueProjectionUpdate"() FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION "dms"."TF_Document_EnqueueProjectionInsert"() FROM SESSION_USER;
REVOKE EXECUTE ON FUNCTION "dms"."TF_Document_EnqueueProjectionUpdate"() FROM SESSION_USER;
RESET ROLE;
REVOKE INSERT, UPDATE, DELETE ON TABLE "dms"."DocumentProjectionWork" FROM PUBLIC;
GRANT SELECT ON TABLE "dms"."DocumentCacheState" TO "edfi_dms_enqueue_owner";
GRANT SELECT, INSERT, UPDATE ON TABLE "dms"."DocumentProjectionWork" TO "edfi_dms_enqueue_owner";
REPAIR_SQL
#     -1 runs the file as one transaction and ON_ERROR_STOP aborts it at the first error, so a
#     failure applies nothing and a re-run after a fix starts from the same state -- which is why a
#     failure here is re-run in place, and only a cause that cannot be fixed sends you to the recovery.
docker exec -i dms-postgresql psql -U "$DBUSER" -d "$DB" -v ON_ERROR_STOP=1 -q -1 -f - < "$ART/repair.sql" || \
  { echo "step 5b failed: the security metadata was not repaired, so this database is NOT the deployed schema -- fix the cause and re-run step 5b; if it cannot be fixed, run RECOVER_FROM_REF (here, or the Recovery block after the recipe from a fresh shell) and resume at step 5"; exit 1; }
echo "security metadata repaired"

# 5c. Prove it. A restore of this artifact must be indistinguishable from the same-revision deployment
#     it stands in for, ownership and privileges included. The reference is the database step 4
#     deployed, kept as $REF by the rename in step 5 -- the actual fresh deployment, not a dump of it
#     restored beside the artifact -- and the compare runs the script's two-database mode against
#     both live databases. A restored copy would have made a weaker reference: put through the same
#     flags it needs the same repair, so a repair block incomplete in the same way on both sides
#     would have passed. Against the deployment itself, an artifact restore without 5b cannot pass:
#     the compare fails in sections 10, 14, 15 and 16 and names the objects. One thing is
#     normalized, and only one. pg_dump writes a CHECK constraint as pg_get_constraintdef renders
#     it, and PostgreSQL re-parses (ARRAY[...])::text[] as ARRAY[(...)::text, ...] -- the same
#     predicate, spelled differently -- so dms.CK_DocumentCacheState_Lifecycle reads as the second
#     form in the restored artifact and as the first in the deployment. Compare-DmsSchemaSnapshot.ps1
#     rewrites the second spelling to the first when, and only when, every element carries the same
#     cast; a different value list, element count, cast type or column still fails, and
#     tests/SchemaSnapshotSecurity.Tests.ps1 holds it to that with a negative control on every pull
#     request. Runs before the content checks in step 6: a database holding every published row on
#     a schema that is not the deployed one is still not a restore of this artifact.
#     The names travel as environment variables, never pasted into the PowerShell command text --
#     the same handoff step 9 uses, for the same reason. A failing compare writes
#     $ART/schema/schema-diff.<db>-vs-<db>_reference.txt and names the section of every difference.
if ! DB="$DB" REF="$REF" DBUSER="$DBUSER" ART="$ART" pwsh -NoProfile -Command \
     '& ../northridge/Compare-DmsSchemaSnapshot.ps1 -Database $env:DB, $env:REF -OutputDirectory "$env:ART/schema" -PostgresUser $env:DBUSER'; then
  echo "step 5c failed: the restored artifact is not the deployed schema -- see the diff named above; putting the deployment back under its own name"
  RECOVER_FROM_REF; exit 1
fi
echo "schema compare PASS: the restored artifact is the deployed schema, ownership and privileges included"
#     $REF stays until step 6 has passed: a content failure there is recovered from through
#     RECOVER_FROM_REF like every failure before it, and that needs the deployment to still exist.

# 6. Verify the restore by content as well as by status. A clean exit says the archive was applied;
#    it does not say the database holds the published dataset. This block compares 22 values across
#    eight dms tables and the catalog, the three sequences the copied data draws from -- with the CollectionItemId
#    high-water mark taken over every collection table that holds the column -- the table inventory
#    of all four DMS-owned schemas and the referential closure, and raises on the first
#    disagreement, so it either passes or stops the recipe. A value that is missing rather than wrong
#    reads as NULL and is reported as a mismatch, not skipped, and the count of checks that ran is
#    itself asserted.
#
#    The table counts are what catch a restore that dropped a projection table: every other value
#    here can be right while one of the 467 edfi tables is simply absent.
#
#    Foreign keys are not re-checked here on purpose. This is a full restore: pg_restore adds the
#    foreign keys after the table data, and PostgreSQL validates the existing rows as each one is
#    created, so --exit-on-error above already refused a load that violated any of them. That is not
#    true of the producer-side copy-forward, which loads with --disable-triggers and therefore has to
#    validate every constraint itself.
#
#    Run this BEFORE step 8. The source identity assertion checks the value the artifact ships with,
#    and step 8 exists to replace it.
#    The status is checked explicitly. ON_ERROR_STOP=1 turns the RAISE below into a non-zero psql
#    exit (3), but this recipe carries no `set -e`, so nothing stops on its own: without the check a
#    failed content verification prints its ERROR and a pasted recipe carries straight on into step 7,
#    which is the one outcome this block exists to prevent.
if ! docker exec -i dms-postgresql psql -U "$DBUSER" -d "$DB" -v ON_ERROR_STOP=1 -q <<'SQL'
DO $$
DECLARE
    checked        int;
    mismatch       text;
    collection_sql text;
    collection_max bigint;
BEGIN
    -- Every projection collection table draws CollectionItemId from one sequence, so its high-water
    -- mark is the maximum over all of them. The table list is read from the catalog rather than
    -- written here, with the same predicate Copy-NorthridgeDataForward.ps1 uses, so the two cannot
    -- disagree on which tables count; format('%I') quotes each name as an identifier.
    SELECT string_agg(format('SELECT COALESCE(MAX(%I), 0) AS v FROM %I.%I', column_name, table_schema, table_name), ' UNION ALL ')
      INTO collection_sql
      FROM information_schema.columns
     WHERE column_name = 'CollectionItemId' AND table_schema IN ('edfi', 'tracked_changes_edfi');
    IF collection_sql IS NULL THEN
        RAISE EXCEPTION 'no CollectionItemId columns were found, so CollectionItemIdSequence cannot be checked; this is not the published schema';
    END IF;
    EXECUTE format('SELECT COALESCE(MAX(v), 0) FROM (%s) AS m', collection_sql) INTO collection_max;

    SELECT COUNT(*),
           string_agg(format('%s: expected %s, found %s', item, want, got), E'\n  ' ORDER BY item)
               FILTER (WHERE got IS DISTINCT FROM want)
      INTO checked, mismatch
      FROM (
        SELECT 'dms."Document" rows' AS item, '10576801' AS want,
               (SELECT COUNT(*)::text FROM dms."Document") AS got
        UNION ALL SELECT 'dms."ResourceKey" rows', '351',
               (SELECT COUNT(*)::text FROM dms."ResourceKey")
        UNION ALL SELECT 'dms."EffectiveSchema"."ResourceKeyCount"', '351',
               (SELECT "ResourceKeyCount"::text FROM dms."EffectiveSchema" WHERE "EffectiveSchemaSingletonId" = 1)
        UNION ALL SELECT 'dms."EffectiveSchema"."EffectiveSchemaHash"',
               'a0d39468ef30d3e99273065256bfffa42b799404ca5fbc09a8648f349d9217e1',
               (SELECT "EffectiveSchemaHash" FROM dms."EffectiveSchema" WHERE "EffectiveSchemaSingletonId" = 1)
        UNION ALL SELECT 'dms."DataStoreIdentity"."SourceIdentity" as shipped',
               '8b962de6-b979-49aa-bce0-ca59e0a1ad51',
               (SELECT "SourceIdentity"::text FROM dms."DataStoreIdentity" WHERE "DataStoreIdentitySingletonId" = 1)
        UNION ALL SELECT 'dms."DocumentProjectionWork" rows', '0',
               (SELECT COUNT(*)::text FROM dms."DocumentProjectionWork")
        UNION ALL SELECT 'dms."DocumentCache" rows', '0',
               (SELECT COUNT(*)::text FROM dms."DocumentCache")
        -- The projection lifecycle singleton, at the values provisioning seeds and the copy tool
        -- asserts at every checkpoint: exactly one row, Disabled, with no cache-ahead recovery
        -- pending. Empty queues above say nothing about it, and a restore carrying a producer
        -- mid-rebuild, or a hand-edited state, would pass every row count and start DMS into a
        -- projection it must not run.
        UNION ALL SELECT 'dms."DocumentCacheState" rows', '1',
               (SELECT COUNT(*)::text FROM dms."DocumentCacheState")
        UNION ALL SELECT 'dms."DocumentCacheState"."ProjectionLifecycleState"', 'Disabled',
               (SELECT "ProjectionLifecycleState" FROM dms."DocumentCacheState" WHERE "StateId" = 1)
        UNION ALL SELECT 'dms."DocumentCacheState"."CacheAheadRecoveryRequired"', 'false',
               (SELECT "CacheAheadRecoveryRequired"::text FROM dms."DocumentCacheState" WHERE "StateId" = 1)
        UNION ALL SELECT 'dms."Descriptor" rows', '2968',
               (SELECT COUNT(*)::text FROM dms."Descriptor")
        UNION ALL SELECT 'dms base tables', '10',
               (SELECT COUNT(*)::text FROM information_schema.tables
                 WHERE table_type = 'BASE TABLE' AND table_schema = 'dms')
        UNION ALL SELECT 'edfi base tables', '467',
               (SELECT COUNT(*)::text FROM information_schema.tables
                 WHERE table_type = 'BASE TABLE' AND table_schema = 'edfi')
        UNION ALL SELECT 'tracked_changes_edfi base tables', '139',
               (SELECT COUNT(*)::text FROM information_schema.tables
                 WHERE table_type = 'BASE TABLE' AND table_schema = 'tracked_changes_edfi')
        UNION ALL SELECT 'auth base tables', '1',
               (SELECT COUNT(*)::text FROM information_schema.tables
                 WHERE table_type = 'BASE TABLE' AND table_schema = 'auth')
        UNION ALL SELECT 'documents with no resource key', '0',
               (SELECT COUNT(*)::text FROM dms."Document" d
                 WHERE NOT EXISTS (SELECT 1 FROM dms."ResourceKey" k WHERE k."ResourceKeyId" = d."ResourceKeyId"))
        UNION ALL SELECT 'descriptors with no document', '0',
               (SELECT COUNT(*)::text FROM dms."Descriptor" x
                 WHERE NOT EXISTS (SELECT 1 FROM dms."Document" d WHERE d."DocumentId" = x."DocumentId"))
        UNION ALL SELECT 'descriptors whose ResourceKeyId disagrees with their document', '0',
               (SELECT COUNT(*)::text FROM dms."Descriptor" x
                  JOIN dms."Document" d ON d."DocumentId" = x."DocumentId"
                 WHERE x."ResourceKeyId" <> d."ResourceKeyId")
        -- DMS-1456 retired dms."ReferentialIdentity"; this artifact carries no referential-identity
        -- table or rows, and a restore that has one is an older artifact on the wrong recipe. The
        -- catalog is asked, not the table: the table is expected not to exist.
        UNION ALL SELECT 'dms."ReferentialIdentity" present', '0',
               (SELECT COUNT(*)::text FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                 WHERE n.nspname = 'dms' AND c.relname = 'ReferentialIdentity')
        -- The value the next write would receive, not the recorded position: nextval() returns
        -- last_value + increment once is_called is true and last_value itself while it is false, so a
        -- sequence sitting exactly on the maximum with is_called false reports a position that looks
        -- high enough and still hands the first writer a value the data already holds. is_called is on
        -- the sequence relation and nowhere else; the increment is in pg_sequence. Nothing here calls
        -- nextval(), which would move the sequence being checked.
        --
        -- The maximum spans dms."Descriptor" as well as dms."Document", matching the copy script.
        -- The descriptor stamping trigger draws from this same sequence, so a descriptor
        -- ContentVersion above every document version is on its own enough to make the next value
        -- collide, and a Document-only maximum would report exactly that case as safe.
        UNION ALL SELECT 'ChangeVersionSequence next value beyond the restored data', 'true',
               (SELECT ((s.last_value + CASE WHEN s.is_called THEN q.seqincrement ELSE 0 END)
                        > GREATEST(
                              COALESCE((SELECT MAX("ContentVersion") FROM dms."Document"), 0),
                              COALESCE((SELECT MAX("ContentVersion") FROM dms."Descriptor"), 0)
                          ))::text
                  FROM dms."ChangeVersionSequence" s, pg_sequence q
                 WHERE q.seqrelid = 'dms."ChangeVersionSequence"'::regclass)
        -- The other two sequences the copy tool restores from the archive and asserts, read the same
        -- way: the identity sequence behind dms."Document"."DocumentId", and the sequence every
        -- collection table's CollectionItemId draws from, measured against the maximum gathered
        -- above. A sequence left at its fresh-database position is invisible to every row count in
        -- this block and surfaces as a primary-key collision on the first write.
        UNION ALL SELECT 'Document_DocumentId_seq next value beyond the restored data', 'true',
               (SELECT ((s.last_value + CASE WHEN s.is_called THEN q.seqincrement ELSE 0 END)
                        > COALESCE((SELECT MAX("DocumentId") FROM dms."Document"), 0))::text
                  FROM dms."Document_DocumentId_seq" s, pg_sequence q
                 WHERE q.seqrelid = 'dms."Document_DocumentId_seq"'::regclass)
        UNION ALL SELECT 'CollectionItemIdSequence next value beyond the restored data', 'true',
               (SELECT ((s.last_value + CASE WHEN s.is_called THEN q.seqincrement ELSE 0 END)
                        > collection_max)::text
                  FROM dms."CollectionItemIdSequence" s, pg_sequence q
                 WHERE q.seqrelid = 'dms."CollectionItemIdSequence"'::regclass)
      ) t;

    IF checked <> 22 THEN
        RAISE EXCEPTION 'only % of 22 checks ran, so this proves nothing; the block itself is broken', checked;
    END IF;

    IF mismatch IS NOT NULL THEN
        RAISE EXCEPTION E'the restored database does not match the published artifact:\n  %', mismatch;
    END IF;

    RAISE NOTICE 'restore verified: all 22 published values and invariants match';
END $$;
SQL
then
  echo "step 6 failed: the restored database is not the published dataset -- putting the deployment back under its own name"
  RECOVER_FROM_REF; exit 1
fi
#    Expect: NOTICE: restore verified: all 22 published values and invariants match

#    Step 6 was the last gate whose failure recovers through RECOVER_FROM_REF, so the reference is
#    scratch from here on and is dropped now rather than in 5c, where a step 6 failure would have found
#    it gone.
#    Nothing after this point is recovered by re-restoring; steps 7 to 12 each say how they are re-run.
docker exec dms-postgresql dropdb -U "$DBUSER" --maintenance-db=postgres -- "$REF" || \
  { echo "could not drop the reference database $REF; every restore gate passed, so drop it by hand before continuing"; exit 1; }
echo "reference database $REF dropped"

# 7. REQUIRED: install your own OpenIddict signing key.
#    The artifact carries the producer's dmscs."OpenIddictKey" row, whose private key is encrypted
#    with the PRODUCER's CONFIGURATION_SERVICE_IDENTITY_ENCRYPTION_KEY. Yours differs, so the Configuration Service cannot decrypt it
#    and POST /connect/token answers 500 with "No active private key or key id found". Without a
#    token no Configuration Service API call succeeds, so step 9 becomes impossible -- this step must precede it.
#
#    The key is replaced in the Configuration Service database: the Configuration Service mints tokens from the dmscs."OpenIddictKey" row of
#    the database it reads its dmscs rows from, taken from the running Configuration Service rather
#    than assumed to be $DB -- CONFIGURATION_SERVICE_DATABASE_NAME is a supported override, and local-config.compose.yml
#    builds the Configuration Service connection string from it -- so a key replaced anywhere else leaves the Configuration Service reading
#    the producer's. The rule for the rest of the recipe: dmscs operations target $CMSDB (step 10
#    reuses this value), dms data-store operations target $DB. The connection string carries the
#    database password, so it travels to pwsh as CMSCS in that one process's environment, the channel
#    step 9 uses, and DbConnectionStringBuilder reads the database keyword back by the rules Npgsql
#    parses rather than by a pattern over the text. ENVOF is `docker inspect`, which reads the
#    stopped container.
ENVOF() { docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "$1"; }
CMSCS=$(ENVOF ed-fi-api-config-service | sed -n 's/^DatabaseSettings__DatabaseConnection=//p')
CMSDB=$(CMSCS="$CMSCS" pwsh -NoProfile -Command '
  $csb = [System.Data.Common.DbConnectionStringBuilder]::new()
  $csb.PSBase.ConnectionString = $env:CMSCS
  [Console]::Out.Write([string]$csb["database"])
')
unset CMSCS
test -n "$CMSDB" || \
  { echo "could not read the database name from the Configuration Service connection string; nothing was changed"; exit 1; }

#    Note this is a DIFFERENT key from CONFIGURATION_SERVICE_DATABASE_ENCRYPTION_KEY, which protects the data
#    store connection string in step 9. The two are configured separately and both matter here.
#    Read the key with `docker inspect`, not `docker exec`: the Configuration Service container is stopped at this
#    point in the recipe and `docker exec` refuses a stopped container.
IDK=$(docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' ed-fi-api-config-service |
      sed -n 's/^IdentitySettings__EncryptionKey=//p')
test -n "$IDK" || { echo "could not read the Configuration Service identity encryption key"; exit 1; }

#    Deactivating the producer's key and inserting yours are one operation or none. Run as two
#    statements, a failed insert leaves NO active key, and a failed deactivate leaves the producer's
#    key active and trusted beside yours -- and neither shows until step 9 asks for a token. So the
#    generator's INSERT is assembled between the deactivate and an assertion into one stream, and
#    that stream runs under -1 (one transaction) and ON_ERROR_STOP: a failure anywhere, the
#    assertion included, rolls the whole thing back and the recipe stops here. The token check in
#    step 9 stays as a second proof, not the only one. Every command is guarded because this recipe
#    carries no `set -e`.
#    The key material never touches disk or an argument list. The identity encryption key reaches the
#    generator as IDK in that one pwsh process's environment -- the channel the client secrets use in
#    step 9 -- not as an argument, which every process on the host could read for as long as the
#    generator ran. The generated INSERT carries the private key and the encryption key in clear, so
#    it is held in this shell's memory as KEY_SQL and fed to psql through a pipe, and both variables
#    are unset on every path out of this step. Nothing is written under $ART, so there is nothing to
#    remove and nothing left behind under the scratch directory's permissions.
KEY_SQL=$(IDK="$IDK" pwsh -NoProfile -Command '& ./Generate-OpenIddictKey-Insert.ps1 -EncryptionKey $env:IDK') || \
  { unset KEY_SQL IDK; echo "could not generate the OpenIddict key; nothing was changed"; exit 1; }
printf '%s\n' "$KEY_SQL" | grep -q '^INSERT INTO "dmscs"."OpenIddictKey" ' || \
  { unset KEY_SQL IDK; echo "the generator wrote no INSERT for dmscs.OpenIddictKey; nothing was changed"; exit 1; }
{
  echo 'UPDATE dmscs."OpenIddictKey" SET "IsActive" = FALSE;'
  printf '%s\n' "$KEY_SQL"
  cat <<'KEY_ASSERT_SQL'
DO $$
DECLARE
    active int;
BEGIN
    SELECT COUNT(*) INTO active FROM dmscs."OpenIddictKey" WHERE "IsActive";
    IF active <> 1 THEN
        RAISE EXCEPTION 'expected exactly one active dmscs."OpenIddictKey" row after the replacement, found %', active;
    END IF;
END $$;
KEY_ASSERT_SQL
} | docker exec -i dms-postgresql psql -U "$DBUSER" -d "$CMSDB" -v ON_ERROR_STOP=1 -q -1 -f - || \
  { unset KEY_SQL IDK; echo "step 7 failed: the key replacement was rolled back, so the producer's key is still the active one -- fix the cause and re-run step 7"; exit 1; }
unset KEY_SQL IDK
echo "OpenIddict signing key replaced: exactly one active key, and it is yours"

# 8. REQUIRED: rotate dms.DataStoreIdentity.SourceIdentity.
#    Restoring this artifact creates an independent writable data store from a copied backup, and the
#    data-model contract assigns a new source identity in exactly that case, before the data store
#    becomes available. Rotation is never part of DDL rerun or DMS startup, so it must happen here.
#
#    If you are REPLACING an existing CDC-enabled source rather than standing up a new one, do NOT
#    use this UPDATE. Rotate through the CDC recovery workflow instead, which also requires a new
#    binding generation, topics and consumer state namespace.
SHIPPED_SOURCE_ID=8b962de6-b979-49aa-bce0-ca59e0a1ad51
NEW_SOURCE_ID=$(docker exec dms-postgresql psql -U "$DBUSER" -d "$DB" -v ON_ERROR_STOP=1 -tAc \
  'UPDATE dms."DataStoreIdentity" SET "SourceIdentity" = gen_random_uuid()
   WHERE "DataStoreIdentitySingletonId" = 1
   RETURNING "SourceIdentity";')
ROTATE_STATUS=$?
if [ "$ROTATE_STATUS" -ne 0 ] || [ -z "$NEW_SOURCE_ID" ] || \
   [ "$NEW_SOURCE_ID" = "$SHIPPED_SOURCE_ID" ] || \
   [ "$NEW_SOURCE_ID" = "00000000-0000-0000-0000-000000000000" ]; then
  echo "SourceIdentity rotation failed; got '$NEW_SOURCE_ID'"
  exit 1
fi
echo "SourceIdentity rotated to $NEW_SOURCE_ID"

# 9. Start the Configuration Service ONLY, then re-save the data store.
#    The local PostgreSQL stack is single-database, so the artifact carries dmscs.* alongside dms.*.
#    The restored dmscs rows are PRODUCER-LOCAL: the stored DataStore.ConnectionString describes the
#    machine that produced the artifact and is encrypted with that machine's
#    CONFIGURATION_SERVICE_DATABASE_ENCRYPTION_KEY. Re-saving re-encrypts it with yours. The restore also
#    replaced dmscs.OpenIddict*, so register the admin client AFTER the restore, not before.
#    Skip this and DMS restart-loops with "Failed to decrypt the connection string".
#
#    The ports are read from the containers, not assumed. local-config.compose.yml and local-dms.compose.yml set each
#    container's ASPNETCORE_HTTP_PORTS from CONFIGURATION_SERVICE_ASPNETCORE_HTTP_PORTS and DMS_HTTP_PORTS
#    respectively and publish that same number on 127.0.0.1, so the value inside the container is the
#    host port -- the same two overrides eng/docker-compose/env-utility.psm1 resolves in
#    Resolve-CmsBaseUrl and Resolve-DockerLocalDmsBaseUrl. A stack on other ports would otherwise meet
#    a hard-coded 8081 here and wait on it forever. `docker inspect` (ENVOF, from step 7) reads a
#    stopped container, which both still are.
CMS_PORT=$(ENVOF ed-fi-api-config-service | sed -n 's/^ASPNETCORE_HTTP_PORTS=//p')
DMS_PORT=$(ENVOF ed-fi-api | sed -n 's/^ASPNETCORE_HTTP_PORTS=//p')
case "$CMS_PORT" in ''|*[!0-9]*) echo "could not read one numeric ASPNETCORE_HTTP_PORTS from ed-fi-api-config-service (got '$CMS_PORT')"; exit 1;; esac
case "$DMS_PORT" in ''|*[!0-9]*) echo "could not read one numeric ASPNETCORE_HTTP_PORTS from ed-fi-api (got '$DMS_PORT')"; exit 1;; esac
CMS="http://localhost:$CMS_PORT"
DMS="http://localhost:$DMS_PORT"

#    Every wait in this recipe is bounded. An open-ended `until` against a wrong port, a container that
#    exited, or a service that never becomes healthy hangs a pasted recipe with nothing on the screen;
#    this gives up after the stated number of seconds, shows the container's last log lines and stops.
#    Each probe is capped as well (2 s to connect, 5 s in total), so a port that accepts the connection
#    and never answers cannot hold one curl open past the counter.
WAIT200() { # WAIT200 <url> <seconds> <container>
  _waited=0
  until [ "$(curl -s --connect-timeout 2 --max-time 5 -o /dev/null -w '%{http_code}' "$1")" = "200" ]; do
    if [ "$_waited" -ge "$2" ]; then
      echo "$3 did not answer 200 at $1 within $2 s -- check the port above and the container's logs:"
      docker logs --tail 20 "$3"
      return 1
    fi
    sleep 3; _waited=$((_waited + 3))
  done
}
docker start ed-fi-api-config-service
WAIT200 "$CMS/health" 300 ed-fi-api-config-service || exit 1
echo "Configuration Service healthy at $CMS"

#    `restore-admin` is registered against YOUR Configuration Service, so its secret has to satisfy that instance's
#    IdentitySettings:ClientSecretValidation bounds -- which are configurable, so no literal secret
#    written here can be known to fit. Reuse the Configuration Service identity client secret instead: the Configuration Service validates
#    that secret against those same bounds itself, so whatever they are, it is in range. The bounds
#    are read here as well; step 10 hands them to setup-openiddict.ps1, which otherwise falls back to
#    its own 32/128 defaults and would reject a secret a differently configured stack accepts.
CMSENV=$(docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' ed-fi-api-config-service)
ADMIN_SECRET=$(printf '%s\n' "$CMSENV" | sed -n 's/^IdentitySettings__ClientSecret=//p')
CLIENT_SECRET_MIN=$(printf '%s\n' "$CMSENV" | sed -n 's/^IdentitySettings__ClientSecretValidation__MinimumLength=//p')
CLIENT_SECRET_MAX=$(printf '%s\n' "$CMSENV" | sed -n 's/^IdentitySettings__ClientSecretValidation__MaximumLength=//p')
test -n "$ADMIN_SECRET" -a -n "$CLIENT_SECRET_MIN" -a -n "$CLIENT_SECRET_MAX" || \
  { echo "could not read the Configuration Service client secret and its validation bounds from ed-fi-api-config-service"; exit 1; }

#    The registration and every token request carry a client secret. A curl argument list is visible
#    to every process on the host for as long as curl runs, so those calls are made by pwsh instead:
#    the secret travels in the environment of that one process, under CMS_SECRET, and
#    Invoke-WebRequest encodes the form itself. Both helpers assert the status -- registration
#    answers 200 with a title, a token request 200 with access_token -- and print the status and
#    body to stderr on anything else, so a failed registration is reported as one instead of
#    surfacing a step later as a token that never came. Each request is capped at 60 s, so a service
#    that accepts the connection and never answers stops the recipe rather than hanging it. The token
#    is written without a trailing newline so a Windows shell cannot hand the header a stray carriage
#    return.
CMS_REGISTER() { # CMS_REGISTER <client-id> <display-name>; the secret is read from CMS_SECRET
  CMS="$CMS" CLIENT_ID="$1" DISPLAY_NAME="$2" CMS_SECRET="$CMS_SECRET" pwsh -NoProfile -Command '
    $response = Invoke-WebRequest -Method Post -Uri "$env:CMS/connect/register" -SkipHttpErrorCheck -TimeoutSec 60 `
      -ContentType "application/x-www-form-urlencoded" `
      -Body @{ ClientId = $env:CLIENT_ID; ClientSecret = $env:CMS_SECRET; DisplayName = $env:DISPLAY_NAME }
    if ([int]$response.StatusCode -ne 200) {
      [Console]::Error.WriteLine("registering $env:CLIENT_ID answered HTTP $([int]$response.StatusCode): $($response.Content)")
      exit 1
    }
  '
}
CMS_TOKEN() { # CMS_TOKEN <client-id> <scope>; the secret is read from CMS_SECRET; prints the token
  CMS="$CMS" CLIENT_ID="$1" SCOPE="$2" CMS_SECRET="$CMS_SECRET" pwsh -NoProfile -Command '
    $response = Invoke-WebRequest -Method Post -Uri "$env:CMS/connect/token" -SkipHttpErrorCheck -TimeoutSec 60 `
      -ContentType "application/x-www-form-urlencoded" `
      -Body @{ grant_type = "client_credentials"; client_id = $env:CLIENT_ID; client_secret = $env:CMS_SECRET; scope = $env:SCOPE }
    $token = if ([int]$response.StatusCode -eq 200) { ($response.Content | ConvertFrom-Json).access_token } else { "" }
    if ([string]::IsNullOrWhiteSpace($token)) {
      [Console]::Error.WriteLine("token for $env:CLIENT_ID answered HTTP $([int]$response.StatusCode): $($response.Content)")
      exit 1
    }
    [Console]::Out.Write($token)
  '
}
#    The bearer tokens those requests mint are under the same rule. Every call that carries one -- the
#    data store re-save below, and the vendor creation and lookup, application creation and smoke read in step 12
#    -- goes through AUTH_HTTP, which reads the token from TOKEN and the JSON body, if any, from BODY
#    in its own environment, so neither is ever an argument. It prints the status on its first line
#    and the body after it, and writes the response headers to the file named, so every caller keeps
#    the status check and the body diagnostics it had; a request that could not be made at all exits
#    non-zero, which each caller guards.
AUTH_HTTP() { # AUTH_HTTP <method> <url> <headers-file>; token from TOKEN, JSON body (if any) from BODY; prints the status, then the body
  METHOD="$1" URL="$2" HEADERS_FILE="$3" TOKEN="$TOKEN" BODY="${BODY:-}" pwsh -NoProfile -Command '
    $request = @{ Method = $env:METHOD; Uri = $env:URL; Headers = @{ Authorization = "Bearer $env:TOKEN" }; SkipHttpErrorCheck = $true; TimeoutSec = 60 }
    if (-not [string]::IsNullOrEmpty($env:BODY)) { $request.ContentType = "application/json"; $request.Body = $env:BODY }
    $response = Invoke-WebRequest @request
    $headerLine = foreach ($header in $response.Headers.GetEnumerator()) { "$($header.Key): $($header.Value -join ", ")" }
    Set-Content -Path $env:HEADERS_FILE -Encoding utf8NoBOM -Value ($headerLine -join "`n")
    [Console]::Out.WriteLine([int]$response.StatusCode)
    # A problem-details body (application/problem+json) arrives as a byte array on current PowerShell, and
    # [string] renders that as decimal byte values; decode it so the callers below can read the message.
    $content = if ($response.Content -is [byte[]]) { [Text.Encoding]::UTF8.GetString($response.Content) } else { [string]$response.Content }
    [Console]::Out.Write($content)
  '
}
CMS_SECRET="$ADMIN_SECRET"
CMS_REGISTER restore-admin "Restore Admin" || { echo "restore-admin was not registered, so nothing else in step 9 can succeed"; exit 1; }
T=$(CMS_TOKEN restore-admin edfi_admin_api/full_access) || \
  { echo "no token for restore-admin -- an HTTP 500 naming the private key above means step 7 did not take effect"; exit 1; }

PW=$(docker exec dms-postgresql printenv POSTGRES_PASSWORD)
test -n "$PW" -a -n "$DB" -a -n "$DBUSER" || { echo "could not read the database password, name and user from the container"; exit 1; }

#    None of these three values is pasted into the request by hand. All come from the running
#    container and may hold characters that are special in JSON (") or in a connection string
#    (; ' " =) -- POSTGRES_USER no less than the password, since it is an override like the others. Raw
#    interpolation either breaks the JSON outright or -- worse -- produces a connection string that
#    the Configuration Service stores happily and Npgsql then reads differently, which is a data store that saves cleanly
#    and cannot connect. So DbConnectionStringBuilder assembles the connection string, applying the
#    same quoting rules Npgsql parses; ConvertTo-Json writes the body; and the assembled string is
#    re-parsed and compared to its inputs before anything is sent.
#
#    `.PSBase` is required when SETTING ConnectionString: without it PowerShell's dictionary adapter
#    stores a keyword literally named ConnectionString instead of parsing the string, and the check
#    below would pass on an empty builder.
DS_BODY=$(PW="$PW" DB="$DB" DBUSER="$DBUSER" pwsh -NoProfile -Command '
  $csb = [System.Data.Common.DbConnectionStringBuilder]::new()
  $csb.Add("host", "dms-postgresql")
  $csb.Add("port", "5432")
  $csb.Add("username", $env:DBUSER)
  $csb.Add("password", $env:PW)
  $csb.Add("database", $env:DB)
  $connectionString = $csb.PSBase.ConnectionString

  $check = [System.Data.Common.DbConnectionStringBuilder]::new()
  $check.PSBase.ConnectionString = $connectionString
  if ($check["password"] -cne $env:PW -or $check["database"] -cne $env:DB -or
      $check["username"] -cne $env:DBUSER) {
      throw "the assembled connection string does not read back as the values it was built from"
  }

  $body = [ordered]@{
      id               = 1
      dataStoreType    = "Development"
      name             = "Local Development Data Store"
      connectionString = $connectionString
  }
  [Console]::Out.Write(($body | ConvertTo-Json -Compress))
') || { echo "the data store request body could not be built; nothing was sent"; exit 1; }

#    The status is asserted rather than printed. The Configuration Service answers this PUT with 204 No Content on success;
#    on anything else the stored connection string is still the producer's, and DMS restart-loops on
#    it in step 11 rather than failing here where you can see why. The body carries the database
#    password, so it travels to AUTH_HTTP as BODY in that process's environment and is never written
#    to disk; the token travels the same way as TOKEN.
TOKEN="$T"
BODY="$DS_BODY"
DS_RESPONSE=$(AUTH_HTTP PUT "$CMS/v3/dataStores/1" "$ART/datastore-put.headers") || \
  { unset BODY DS_BODY; echo "the data store re-save request could not be made"; exit 1; }
unset BODY DS_BODY
DS=$(printf '%s\n' "$DS_RESPONSE" | sed -n 1p)
if [ "$DS" != "204" ]; then
  echo "the data store re-save answered HTTP ${DS:-none}, expected 204"
  printf '%s\n' "$DS_RESPONSE" | sed 1d
  exit 1
fi
echo "data store re-saved -> HTTP 204"

# 10. REQUIRED: recreate the client DMS uses to reach the Configuration Service.
#     Registering `restore-admin` above is not this step. DMS authenticates to the Configuration Service as its own client,
#     `CMSReadOnlyAccess` by default, and the restore replaced `dmscs.OpenIddict*` with the PRODUCER's
#     rows -- so the `CMSReadOnlyAccess` row now in the database stores a hash of the producer's
#     secret, which is not published. DMS presents your `DMS_CONFIGURATION_SERVICE_CLIENT_SECRET` on every call
#     to the Configuration Service, so unless your secret is byte-identical to one you have never seen, the Configuration Service rejects DMS's token request and
#     DMS cannot read claim sets or authorization metadata. There is no way to check whether you got
#     lucky, so this step is unconditional.
#
#     Read the credentials from the DMS container rather than from your env file: what has to exist in
#     the Configuration Service is what DMS will actually send. `docker inspect` (ENVOF, from step 7) rather than
#     `docker exec`, for the same reason as step 7 -- ed-fi-api is stopped until step 11.
CID=$(ENVOF ed-fi-api | sed -n 's/^ConfigurationServiceSettings__ClientId=//p')
CSEC=$(ENVOF ed-fi-api | sed -n 's/^ConfigurationServiceSettings__ClientSecret=//p')
CSCOPE=$(ENVOF ed-fi-api | sed -n 's/^ConfigurationServiceSettings__Scope=//p')
test -n "$CID" -a -n "$CSEC" -a -n "$CSCOPE" || \
  { echo "could not read DMS's Configuration Service client id, secret and scope from ed-fi-api"; exit 1; }

#     The two role names are read as well, and from the Configuration Service rather than from DMS, because the Configuration Service is the side
#     that enforces them: its service policy requires the presented token to carry
#     IdentitySettings:ConfigServiceRole. Both are supported overrides -- local-config.compose.yml sets them
#     from CONFIGURATION_SERVICE_IDENTITY_SERVICE_ROLE and CONFIGURATION_SERVICE_IDENTITY_CLIENT_ROLE -- and left unpassed,
#     setup-openiddict.ps1 falls back to its own cms-client/dms-client defaults and grants a role your
#     Configuration Service does not require. The token check below would still pass, because minting a token does not
#     exercise the role; the failure would surface in step 11 as DMS unable to read claim sets.
CMSROLE=$(ENVOF ed-fi-api-config-service | sed -n 's/^IdentitySettings__ConfigServiceRole=//p')
DMSROLE=$(ENVOF ed-fi-api-config-service | sed -n 's/^IdentitySettings__ClientRole=//p')
test -n "$CMSROLE" -a -n "$DMSROLE" || \
  { echo "could not read the identity role names from ed-fi-api-config-service"; exit 1; }

#     Both commands below run against $CMSDB, the database the running Configuration Service reads its
#     dmscs rows from, resolved once in step 7 and reused here rather than resolved again (a fresh
#     shell re-runs that resolution first): the DELETE and the insert after it must target the same
#     database, or the delete clears one while the insert skips the producer's row in the other.

#     Delete before recreating. setup-openiddict.ps1 inserts ON CONFLICT DO NOTHING, so on its own it
#     leaves the producer's secret hash exactly where it is and reports success. The two dependent
#     tables, OpenIddictApplicationScope and OpenIddictClientRole, are ON DELETE CASCADE.
#     The client id is a configured value as well, so it reaches psql as a variable and the
#     statement quotes it with :'cid' rather than having it pasted into the SQL text. Guarded, like
#     step 7: a delete that fails leaves the producer's row for the insert below to skip.
docker exec -i dms-postgresql psql -U "$DBUSER" -d "$CMSDB" -v ON_ERROR_STOP=1 -v cid="$CID" -f - <<'SQL' || \
  { echo "could not remove the producer's client row for $CID; DMS's Configuration Service client was not recreated"; exit 1; }
DELETE FROM dmscs."OpenIddictApplication" WHERE "ClientId" = :'cid';
SQL
#     Nothing below has to be escaped for SQL. Every value passed here is a configured one, and
#     setup-openiddict.ps1 builds each PostgreSQL literal with the shared quoting helper, so a client
#     id, scope or role name containing a single quote is inserted as data rather than ending the
#     statement -- the same property the DELETE above gets from :'cid'.
#     The secret is the one value here that must not be an argument: setup-openiddict.ps1 is a new
#     process, and its argument list is readable by every process on the host while it runs. So the
#     secret travels as CSEC in that one process's environment, and -NewClientSecretEnvironmentVariable
#     names the variable; the script reads it with the same Compose-precedence resolver its ENV:
#     parameters use, the ambient environment first. -NewClientSecret is always a literal -- a secret
#     may itself begin with "ENV:" -- which is why the variable has a parameter of its own.
#     -DbName is the same $CMSDB the DELETE above targeted, passed as a literal rather than as an ENV:
#     indirection the script would resolve on its own, so the two cannot name different databases.
CSEC="$CSEC" pwsh -NoProfile -File ./setup-openiddict.ps1 -InsertData \
  -NewClientId "$CID" -NewClientName "CMS ReadOnly Access" -ClientScopeName "$CSCOPE" \
  -NewClientSecretEnvironmentVariable CSEC -ConfigServiceRole "$CMSROLE" -DmsClientRole "$DMSROLE" \
  -EnvironmentFile ./.env -DbName "$CMSDB" -DbUser "$DBUSER" \
  -ClientSecretMinimumLength "$CLIENT_SECRET_MIN" -ClientSecretMaximumLength "$CLIENT_SECRET_MAX" || \
  { echo "setup-openiddict.ps1 failed; DMS's Configuration Service client was not recreated"; exit 1; }
#     Those are the arguments the bootstrap uses for this client, with the role names taken from the
#     running Configuration Service rather than left to defaults, so the roles, scope, permissions and
#     namespace claim come back identical rather than approximately.

#     Prove it before starting DMS: the credentials DMS will present must actually mint a token.
CMS_SECRET="$CSEC"
CT=$(CMS_TOKEN "$CID" "$CSCOPE") || \
  { echo "DMS's Configuration Service client cannot mint a token; DMS would start and fail to read claim sets"; exit 1; }
echo "DMS's Configuration Service client '$CID' recreated with your secret and verified"

# 11. Now start DMS. A cached first-use validation failure is NOT cleared by re-provisioning, so if
#     DMS was started too early, restart the container rather than re-running any provisioning step.
docker start ed-fi-api
WAIT200 "$DMS/health" 300 ed-fi-api || exit 1
echo "DMS healthy at $DMS"

# 12. Create your own DMS API client before reading data.
#     A healthy DMS is not yet a readable one. The artifact carries the PRODUCER's vendor,
#     application and client rows in dmscs, whose secrets you do not have, so create your own.
#     `EdFiAPIPublisherWriter` is the claim set to ask for: API Publisher loaded this dataset
#     originally, so that claim set already covers every resource present.
#     POST /v3/vendors answers 201 with an EMPTY body, so read the new id from the Location header,
#     which AUTH_HTTP writes to the headers file named. Every Configuration Service call carries the admin token as TOKEN.
#     Each status is asserted before the response is trusted, as the data store PUT's is: a 4xx or
#     5xx comes with no Location and no credentials, and unasserted it would surface one line later
#     as "no Location" or "no credentials" with the cause gone. POST /v3/vendors is create-only: a
#     new company answers 201, and a company the Configuration Service already holds answers 400 with "A vendor with this
#     company name already exists." and changes nothing, which is what a re-run of this step meets.
#     That 400, and no other, continues: the existing vendor's id is looked up by company name, and
#     the lookup must answer 200 with an id. Nothing else may continue.
TOKEN="$T"
BODY='{"company":"Local Consumer","contactName":"Consumer","contactEmailAddress":"consumer@example.com","namespacePrefixes":"uri://ed-fi.org"}'
VENDOR_RESPONSE=$(AUTH_HTTP POST "$CMS/v3/vendors" "$ART/vendor-post.headers") || \
  { echo "the vendor request could not be made"; exit 1; }
VS=$(printf '%s\n' "$VENDOR_RESPONSE" | sed -n 1p)
case "$VS" in
  201) echo "vendor created -> HTTP 201" ;;
  400) echo "vendor not created -> HTTP 400; a re-run meets this when 'Local Consumer' already exists" ;;
  *) echo "the vendor was not created: HTTP ${VS:-none}, expected 201"; printf '%s\n' "$VENDOR_RESPONSE" | sed 1d; exit 1 ;;
esac
if [ "$VS" = "201" ]; then
  VID=$(sed -n 's|^[Ll]ocation:.*/v3/vendors/\([0-9]*\).*|\1|p' "$ART/vendor-post.headers" | tr -d '\r')
else
  printf '%s\n' "$VENDOR_RESPONSE" | sed 1d | grep -q 'A vendor with this company name already exists' || \
    { echo "the vendor was not created: HTTP 400, and not because 'Local Consumer' already exists"; printf '%s\n' "$VENDOR_RESPONSE" | sed 1d; exit 1; }
  BODY=
  LOOKUP_RESPONSE=$(AUTH_HTTP GET "$CMS/v3/vendors?company=Local%20Consumer" "$ART/vendor-get.headers") || \
    { echo "the vendor lookup could not be made"; exit 1; }
  LS=$(printf '%s\n' "$LOOKUP_RESPONSE" | sed -n 1p)
  if [ "$LS" != "200" ]; then
    echo "the vendor lookup failed: HTTP ${LS:-none}, expected 200"
    printf '%s\n' "$LOOKUP_RESPONSE" | sed 1d
    exit 1
  fi
  VID=$(printf '%s\n' "$LOOKUP_RESPONSE" | sed 1d | sed -n 's/^\[{"id"[[:space:]]*:[[:space:]]*\([0-9][0-9]*\)[,}].*/\1/p')
fi
test -n "$VID" || \
  { echo "HTTP $VS, but neither the Location header nor the lookup names the vendor id"; cat "$ART/vendor-post.headers"; exit 1; }

#     POST /v3/applications is create-only as well: a re-run of this step, with the application from an
#     earlier run still registered under this vendor, answers 400 with "Application 'Local Consumer Read'
#     already exists for vendor." and stops below. That earlier application's secret was shown once, at its
#     creation, so there is nothing to look up: remove it first, in two requests with the restore-admin
#     token (GET $CMS/v3/applications lists the ids). A DELETE alone answers 500 on this restored database
#     (DMS-1690) for as long as the application has education organizations, so empty them, then delete:
#       PUT $CMS/v3/applications/<id> with the body below changed in two places: "id":<id> added, and
#         "educationOrganizationIds":[]. It answers 204 -- or, when a DELETE was already tried, 502 with
#         "The Application change is saved, but 1 API client is still pending synchronization"; the
#         change is saved either way.
#       DELETE $CMS/v3/applications/<id>, which then answers 204.
BODY="{\"applicationName\":\"Local Consumer Read\",\"vendorId\":${VID},\"claimSetName\":\"EdFiAPIPublisherWriter\",\"educationOrganizationIds\":[255901],\"dataStoreIds\":[1]}"
APP_RESPONSE=$(AUTH_HTTP POST "$CMS/v3/applications" "$ART/application-post.headers") || \
  { echo "the application request could not be made"; exit 1; }
unset BODY
#     POST /v3/applications answers 201 with the credentials as its body (ApplicationModule), and that
#     response is the only place the secret is ever shown -- keep it if you want the client again.
AS=$(printf '%s\n' "$APP_RESPONSE" | sed -n 1p)
if [ "$AS" != "201" ]; then
  echo "the application was not created: HTTP ${AS:-none}, expected 201"
  printf '%s\n' "$APP_RESPONSE" | sed 1d
  exit 1
fi
APP=$(printf '%s\n' "$APP_RESPONSE" | sed 1d)
KEY=$(printf '%s\n' "$APP" | sed -n 's/.*"key"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p')
SEC=$(printf '%s\n' "$APP" | sed -n 's/.*"secret"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p')
test -n "$KEY" -a -n "$SEC" || { echo "HTTP 201, but no key and secret in the body: $APP"; exit 1; }

CMS_SECRET="$SEC"
#     The scope is the application's claim set, not the admin scope used for restore-admin above: the
#     Configuration Service grants an application client only the scopes it holds -- its claim set name,
#     EdFiAPIPublisherWriter here -- narrows a requested scope to that set, and answers invalid_scope
#     (HTTP 400) when nothing is left, so a request for edfi_admin_api/full_access mints no token at all.
DT=$(CMS_TOKEN "$KEY" EdFiAPIPublisherWriter) || { echo "no DMS token minted"; exit 1; }

#     The read that proves the dataset is being served. Send a real token: an absent or malformed
#     one answers 401, which tells you nothing about the data.
#     A 401, 403, 500 or 503 all match "HTTP/" and every one of them leaves the dataset unproven, so
#     the status and the count are captured and compared to exact values rather than grepped for.
#     BODY is cleared first: a GET must not inherit the application body above.
TOKEN="$DT"
BODY=
SMOKE_RESPONSE=$(AUTH_HTTP GET "$DMS/data/ed-fi/students?limit=1&totalCount=true" "$ART/smoke-headers.txt") || \
  { echo "the smoke read could not be made"; exit 1; }
SC=$(printf '%s\n' "$SMOKE_RESPONSE" | sed -n 1p)
printf '%s\n' "$SMOKE_RESPONSE" | sed 1d > "$ART/smoke-body.json"
TC=$(grep -i '^total-count:' "$ART/smoke-headers.txt" | tail -1 | tr -d '\r' |
     sed 's/^[^:]*:[[:space:]]*//')
if [ "$SC" != "200" ] || [ "$TC" != "21628" ]; then
  echo "DMS did not serve the restored dataset: HTTP ${SC:-none}, Total-Count ${TC:-absent}, expected 200 and 21628"
  cat "$ART/smoke-headers.txt"
  head -c 2000 "$ART/smoke-body.json"; echo
  exit 1
fi
echo "DMS served the restored dataset: HTTP 200, Total-Count 21628"
```

> **Do not drop and recreate the database part-way through this recipe and expect a Configuration Service restart to
> recover.** The Configuration Service deploys the `dmscs` schema on startup but does not seed an OpenIddict signing key, so
> a recreated database leaves `dmscs."OpenIddictKey"` empty, `POST /connect/token` answers 500, and no
> Configuration Service API call can succeed. Recovering means re-running step 7. Before step 6 has passed, a failed
> attempt puts the deployment back under its own name itself -- its guards run `RECOVER_FROM_REF`, and
> *Recovery after a failed restore* below covers a helper that could not -- and the next attempt
> resumes at step 5; to start over after that, tear the stack down with volumes
> (`./bootstrap-local-dms.ps1 -d -v`) and begin again at step 3 -- never at step 4 over a database that
> already holds a restore, which is how a partial restore ends up set aside as the reference.

### Recovery after a failed restore

Every failure guard from `createdb` in step 5 through step 6 runs `RECOVER_FROM_REF` before it stops --
all but the 5b apply, which psql rolled back whole and which is re-run in place -- so in the normal case
the deployment is already back under its own name when the shell exits, and the next attempt simply
resumes at step 5. The block below is for the cases where that did not happen: the helper itself
reported a failure (a connection was still held on one of the databases), the run was interrupted
before a guard could call it, or a 5b apply failed for a cause that cannot be fixed in place. It is the
same function as in step 5 -- the pull-request lane holds the two copies to be identical -- and it
reads everything it needs from the running container, so it can be pasted into a fresh shell on its
own. It returns rather than exits.

```shell
RECOVER_FROM_REF() { # puts the deployment back under its own name after a failed restore; reads its inputs from the container
  _db=$(docker exec dms-postgresql printenv POSTGRES_DB_NAME)
  _dbuser=$(docker exec dms-postgresql printenv POSTGRES_USER)
  _ref="${_db}_reference"
  test -n "$_db" -a -n "$_dbuser" || \
    { echo "recovery: could not read the database name and superuser from dms-postgresql; nothing was changed"; return 1; }
  _ref_exists=$(docker exec -i dms-postgresql psql -U "$_dbuser" -d postgres -v ON_ERROR_STOP=1 -tA -v ref="$_ref" -f - <<'SQL'
SELECT 1 FROM pg_database WHERE datname = :'ref';
SQL
  ) || { echo "recovery: could not ask the cluster whether $_ref exists; nothing was changed"; return 1; }
  test -n "$_ref_exists" || \
    { echo "recovery: there is no $_ref, so the deployment was never set aside and $_db is still the deployment; nothing was changed"; return 1; }
  docker exec dms-postgresql dropdb -U "$_dbuser" --maintenance-db=postgres --if-exists -- "$_db" || \
    { echo "recovery: could not drop $_db -- something still holds a connection to it; the deployment is intact as $_ref; close that connection and run the recovery again (see Recovery after a failed restore)"; return 1; }
  docker exec -i dms-postgresql psql -U "$_dbuser" -d postgres -v ON_ERROR_STOP=1 -q \
    -v ref="$_ref" -v db="$_db" -f - <<'SQL' || \
    { echo "recovery: could not rename $_ref back to $_db; the deployment is intact as $_ref -- run the recovery again (see Recovery after a failed restore)"; return 1; }
SELECT format('ALTER DATABASE %I RENAME TO %I', :'ref', :'db') \gexec
SQL
  echo "recovery: the deployment is back as $_db; fix the cause, then resume at step 5"
}
RECOVER_FROM_REF
```

Then resume at step 5. In a fresh shell, first re-run the three assignments at the top of the recipe,
`DUMP="$ART/${ARTIFACT}.dump"` from step 2, and `cd "$DC"`.

### Consumer checklist

| Step | Required for | Why |
| --- | --- | --- |
| Stage core-only ApiSchema (step 3) | everyone | a different schema set computes a different `EffectiveSchemaHash`, and DMS answers 503 |
| Repair the security metadata (step 5b) | everyone | `--no-owner --no-privileges` leaves the enqueue functions owned by the superuser and executable by `PUBLIC`; the DDL's ownership, `REVOKE`s and `GRANT`s are re-applied |
| Compare the restored schema (step 5c) | everyone | proves the restored artifact is indistinguishable from the same-revision deployment step 4 made, ownership and privileges included; a restore without step 5b fails it |
| Verify the restore (step 6) | everyone | `--exit-on-error` and the status check prove the archive applied; only the content check proves it is the published dataset |
| Install your own OpenIddict key (step 7) | everyone | the shipped private key is encrypted with the producer's identity key; without this no token mints |
| Rotate `SourceIdentity` (step 8) | everyone standing up a new data store | a restored copied backup is an independent writable data store and must not share a source identity with the producer |
| Register admin client, re-save data store (step 9) | everyone | the shipped `dmscs` connection string is producer-local and encrypted with the producer's database key |
| Recreate DMS's Configuration Service client (step 10) | everyone | the shipped `CMSReadOnlyAccess` row hashes the producer's secret, so the Configuration Service rejects DMS's token request with yours |
| Create your own DMS API client (step 12) | everyone who reads data | the shipped vendor/application/client rows are the producer's and their secrets are not published |
| Restart DMS rather than re-provisioning | anyone who saw a 503 | first-use validation failures are cached for the process lifetime |

## Provenance record

Every published artifact records the following, on its ticket and in this directory's history:

1. **The artifact** -- URL, file name, `.7z` and inner `.dump` sizes and sha256, document count,
   resource count, engine image, ApiSchema package and version, schema set, `EffectiveSchemaHash`,
   `ResourceKeyCount`, `ResourceKeySeedHash`, and the `SourceIdentity` the artifact ships with, so a
   consumer can prove rotation happened.
2. **Provenance** -- source artifact names and checksums, source ODS artifact, the DMS commit as a
   full immutable SHA rather than a branch name, the branch, date produced, and what changed relative
   to the artifact it supersedes.
3. **Restore recipe** -- the text above with placeholders filled, validated by execution from a clean
   slate against non-default credentials, recorded with the date of the run and the commit whose text
   was run. Text changed after that run is not covered by it: the record has to name the revision
   that was executed and say that later revisions were not, until a run of the later text is
   recorded the same way.
4. **Validation evidence** -- schema compare result, effective schema hash agreement, DMS smoke
   results, the full resource-by-resource reconciliation with both-direction diff counts, per-table
   row-count reconciliation, sequence-position assertions, and the invariant checkpoint table. The
   reconciliation is recorded as named script outputs and captured transcripts, not only as a summary
   sentence: a summary cannot be re-read to find which resource moved.
5. **Known limitations** -- that the shipped Configuration Service state is producer-local, and anything deferred.

The v81 and v80 Records further down are unchanged from commit `0fd5300f0`. In them "this text", "this
commit", "this checkout", "this revision" and "the recipe above" mean those of the artifact's own
publication (for v81: this file at commit `0fd5300f0` and DMS `efc9079a0`), not the v811 recipe above.

### Record for `EdFi_DMS_Northridge_v811_20261216_PG`

| | |
| --- | --- |
| Published | 2026-12-16, to `odsassets` / container `public` / prefix `Northridge/` (blob `Last-Modified: Wed, 16 Dec 2026 22:29:44 GMT`) |
| Supersedes | `EdFi_DMS_Northridge_v81_20261104_PG` -- the same 10,576,801 documents on the DMS `efc9079a0` physical schema, which is the 8.1.0 one for this schema set. **Left in place, not deleted or renamed** |
| What changed | the dataset brought to the DMS `c9c7e90a2` physical schema, so that it restores beside, and is served by, the 8.1.1 line. The logical schema did not move: ApiSchema 1.0.335 core only, `EffectiveSchemaHash` `a0d39468…`, `ResourceKeyCount` 351 and `ResourceKeySeedHash` are as in v81. Under it, DMS-1722 reordered 35 nested-collection support indexes to lead with the root document id (each was `ParentCollectionItemId, <Root>_DocumentId`), and DMS-1723 changed the bodies of 1,119 trigger functions; no table, column, constraint, trigger, sequence or grant differs between the two `ddl emit` outputs. Configuration Service: `dmscs` moved from DbUp journal 0038 to 0042 (five scripts, applied by the product's own deployer and journaled): `DataStore.NameComparisonKey` and its uniqueness, the `DataStoreManage`, `EducationOrganizationSnapshot` and `EducationOrganizationSnapshotTarget` tables, and one resource claim (430 rows, was 429) with its place in the claims hierarchy. No document was added, removed or re-stamped, and no row of `dms`, `edfi`, `auth` or `tracked_changes_edfi` changed: `DocumentId`, `DocumentUuid`, `ContentVersion`, every stamp and every sequence position are as in v81 |
| Route | **not** the copy-forward, and not the 8.1.0 to 8.1.1 offline upgrade utility, whose pilot covers two schema sets that both include extensions ([UPGRADE-8.1.1.md](../../docs/UPGRADE-8.1.1.md#pilot-eligibility)); this dataset is Data Standard 5.2 core only. The published v81 archive was restored on native PostgreSQL 18.0 (Windows) and migrated in place by one generated single-transaction script, `migrate-v81-to-main-c9c7e90a2.pgsql.sql`: gated on the effective schema hash and on the complete source or target index set, every statement taken verbatim from the `ddl emit` output of `c9c7e90a2`, generated from the difference between that output and the `efc9079a0` one by a generator that refuses a difference it does not handle. A second run is accepted (its index statements are `IF EXISTS` / `IF NOT EXISTS` and its functions are replaced by the same bodies), and every check below was taken after it. The Configuration Service scripts were then applied by `DatabaseDeploy` from the `c9c7e90a2` build, `ddl re-stamp` reported `Already stamped; no changes`, and `ddl provision` from that build ran over the migrated database with exit 0. Checked before the dump was taken: the catalog fingerprint of `dms`, `edfi`, `auth` and `tracked_changes_edfi` (19,803 lines) against a fresh `c9c7e90a2` provision differs in six lines, the three CHECK constraints `pg_restore` respells (`CK_DocumentCacheState_Lifecycle`, `CK_RepresentationRestampOperation_Mode`, `_State`; same predicates, and step 5c of the recipe compares the restored artifact against a deployment and passes); `dmscs` against a fresh Configuration Service deployment of that build differs only in the position of `DataStore.Provider`, a column the journal adds to an existing table and creates in place on a new one, and in the same kind of respelling on `dmscs.Job`; per-table row count and row hash over every column against an untouched restore of the v81 archive: 617 tables of `dms`, `edfi`, `auth` and `tracked_changes_edfi`, 21,555,126 rows, 0 differences, with `dmscs` differing exactly where the five scripts write. The dump is `pg_dump -Fc` of that database; restored again, it matches the migrated database in every column of all 650 tables (21,555,684 rows). The script, its generator, the DDL difference and these outputs are not in this repository; they are on DMS-1735 in the evidence set's `migration/` (the materials also packed as `DMS-1735-migration-materials.7z`, sha256 `e5e6030dc366e27db4d859f6ac43fdf098b070fb3a5fbc3bcc0aed10e5339912`) |
| Sourced from | the published v81 artifact named above (see its Record for the chain back to the Northridge ODS artifact). The dataset of record for this republication is `EdFi_DMS_Northridge_v81_20261104_PG` |
| DMS revision built | `c9c7e90a2b715eb4cb8c495bc016d4aff84ba206` -- `main` on 2026-12-16 (tag `dms-pre-8.1.1-alpha.0.66`): the revision whose `ddl emit` output the migration recreates, whose `src/` step 3 guards against, and whose compose stack restores the archive. The dump was taken from the migrated database on 2026-12-16 |
| Branch head at publication | the `DMS-1735` branch carrying this text, based on `main` after `c9c7e90a2`; its changes are confined to `eng/northridge/README.md`, so no DMS `src/` code changed on it. Its `main` base does carry `src/` changes after `c9c7e90a2` (DMS-1761 and later), which is why step 3 stops on this checkout and sends a consumer to `c9c7e90a2`, the revision the artifact records |
| Recipe text executed | the v811 text, on 2026-12-16, from a clean slate with non-default credentials, steps 1 to 12 as one script in one pass. The recipe's shell block is identified by content: the block of this commit (sha256 `e1abda4647faa34086ead1bef7c5812928383d8932a5587f88ba98c66099f8e1`) is the block that ran; it is on DMS-1735 as `recipe-v811.readme-block.e1abda46.sh` -- see *Recipe execution record* |
| `SourceIdentity` as shipped | `8b962de6-b979-49aa-bce0-ca59e0a1ad51` -- the same value as v81 and v80, because the in-place route keeps it; rotate it (step 8), and a consumer whose value still reads this has skipped the step |
| Engine image | none: the dump was taken with `pg_dump` 18.0 from PostgreSQL 18.0 on Windows, not inside the compose image. The archive header reads `Dumped from database version: 18.0` and `Dumped by pg_dump version: 18.0` (`pg_restore -l`), archive format 1.16, 8,181 entries. The compose stack at this revision pins `postgres:18.6-alpine`, which restores it |
| `ResourceKeySeedHash` | `fae376b7b81722efe1878226a49200d74ae68febac7d21f5121a0824236e981b` -- unchanged |
| `ResourceKey` rows | 351 |
| `dms."Descriptor"` rows | 2,968, `DescriptorId` 1 to 2968 |
| `ChangeVersionSequence` | 21,553,810, unchanged from v81 |
| Reconciliation evidence | on DMS-1735, not in this repository (see **Never commit**), as the files the scripts wrote plus the captured transcripts. Under `pg/`: `transcript.recipe-v811.txt` with the executed script and its diff against the README block, `schema/` (step 5c, PASS), `restore.log` (empty: `pg_restore --exit-on-error` writes nothing on success), `postrun-transcript.txt`, `schema-pristine-vs-ref2/` (a bare restore plus step 5b against a second `ddl provision` reference, PASS), `checkpoint.V811-PRE.nr_pristine.txt` and `checkpoint.V811-POST.edfi_datamanagementservice.txt` (`Copy-NorthridgeDataForward.ps1 -Mode Checkpoint`, both PASS), `resource-count.pg.v811.csv` (`Get-DmsResourceCount.ps1` count mode), `one-line-checks.txt`, `dms-startup-lines.txt`, `smoke-headers.txt`, `smoke-body.json` and `write-smoke-transcript.txt`. Under `mssql/`: the SQL Server set listed in that Record. At the top level: `reconcile.pg-vs-mssql.txt` (reconcile mode over the two count CSVs), `descriptor-set.pg-vs-mssql.txt`, the negative controls under `controls/`, the `migration/` set (materials and preservation results), the `baseline/` set (each v811 artifact against its v81 baseline on both engines: reconcile and document-presence outputs and the restore transcripts), and `hashes/` (the artifacts, and every file of the set) |

Validation, all on the restored artifact rather than on the database that produced it: the recipe's step 5c
compare of the restored archive against the bootstrap deployment passed (28,936 snapshot rows on each side,
ownership, privileges and routine security included) and step 6 reported `restore verified: all 22 published
values and invariants match`; a second compare of a bare restore plus step 5b against a reference provisioned
by `ddl provision --create-database` also passed; the startup-computed `EffectiveSchemaHash` logged by DMS
equals the stored value and the SQL Server artifact's; `Copy-NorthridgeDataForward.ps1 -Mode Checkpoint`
passed on a pristine restore (shipped `SourceIdentity`, reference database) and on the recipe's database after
steps 7 to 12 (rotated identity, explicit fingerprint); DMS served authenticated reads with HTTP 200 and
`Total-Count 21628` on both engines. A read runs none of what this migration replaced, so on each engine DMS
built from `c9c7e90a2` also wrote through the restored copy: a descriptor created, updated and deleted, an
existing student updated and put back, and a calendar with a child collection created, given a second child
row and deleted -- 34 expectations per engine, all met, `_lastModifiedDate` moving on each update and the
totals back where they started. `Get-DmsResourceCount.ps1` counted 210 resources and 10,576,801 documents on
each engine and its reconcile mode reported `PASS: zero differences in both directions` (left-only 0,
right-only 0, shared with differing counts 0, both totals asserted); the sorted set of the 2,968 descriptor
`Namespace#CodeValue` values is identical across the two engines and equal to the v81 set (sha256
`64f974ef…`). Against the v81 baselines: the v811 count set of each engine is byte-identical to the v81 one
recorded on DMS-1634 and reconciles with it (`PASS`, 210 resources and 10,576,801 documents); each published
v81 artifact was restored beside a restore of its v811 successor, and by `DocumentUuid` every document of the
v81 baseline is in v811 under the same resource, `DocumentId` and `ContentVersion`, and v811 holds no other
document (0 missing and 0 extra on each engine). Content rests on the row-hash parity named under *Route*,
which for this artifact covers the whole route, there being one hop. Each positive result was paired with a
negative control: a byte-flipped archive fails step 1's checksum gate and `7z t`; a truncated dump fails
step 2's checksum gate and `pg_restore --exit-on-error` stops with `could not read from input file: end of
file`; a restore without step 5b fails step 5c in exactly sections 10, 14, 15 and 16; a disabled trigger and
a dropped index fail it in 05-index, 07-trigger and 13-constraint-trigger; the SQL Server controls are in
that Record.

Known limitations: as for v81, the `dmscs` rows are producer-local throughout -- connection string, OpenIddict
signing key, the row for DMS's Configuration Service client, and vendor/application/client rows -- which is
what steps 7, 9, 10 and 12 exist to replace. `CreatedByOwnershipTokenId` is null on every document.
`tracked_changes_edfi` is present and empty by design. The `pgcrypto` extension (1.4, schema `public`) is
still in the dump. `ContentCreatedAt` equals `ContentLastModifiedAt` on every row, as in v81. Two differences
between the two engines' datasets are carried over unchanged from the v81 pair and are below what a
per-resource document count can see; neither was introduced, and neither was repaired, by this
republication. The two Staff documents added for v80 (see *The 7 added documents* in the v80 Record) each have
one row in `StaffElectronicMail`, `StaffIdentificationCode`, `StaffPersonalIdentificationDocument` and
`StaffRace` on SQL Server and none on PostgreSQL, so `edfi` holds 10,974,968 rows on SQL Server and
10,974,960 on PostgreSQL. And `SchoolYearType` holds the same 61 years on both engines (1990 to 2050,
so the 8.1.1 upgrade's 2038 to 2050 range is already present), with 2026 marked current on PostgreSQL and
2020 on SQL Server.

Publication was verified from the consumer's side, not the uploader's. After the upload, an anonymous `HEAD`
reported `Content-Length: 501771734`, `Content-Type: application/x-compressed` and access tier `not reported in the response headers`;
the blob was then re-downloaded from the public URL into an empty directory and hashed to
`03838cd9444351d27c79c0b6c794ebe8cd4811dd474a9a222e3521220652497e`, and `cmp` confirmed it byte-for-byte
identical to the file that was uploaded rather than merely equal in digest. Finally, **step 1 of the recipe
above was executed verbatim against the published URL** -- `curl -O` followed by `sha256sum -c` -- and reported
`EdFi_DMS_Northridge_v811_20261216_PG.7z: OK`. The SQL Server archive was checked the same way (`HEAD`,
re-download, sha256 `e20e67117a59d722cde0e24e5ec7557f0b4ebafb39b5204764ef8ecb282e9d94`, `cmp` identical), and
the four superseded archives still answered 200 at their recorded sizes. The output is on DMS-1735 as
`hashes/publication-verification.txt`.

### Record for `EdFi_DMS_Northridge_v811_20261216_MSSQL`

| | |
| --- | --- |
| Published | 2026-12-16, same container and prefix as the PostgreSQL artifact (blob `Last-Modified: Wed, 16 Dec 2026 22:28:30 GMT`; as served `Content-Length: 1218411086`, `Content-Type: application/x-compressed`, access tier `not reported in the response headers`; re-downloaded and `cmp`-identical to the uploaded file) |
| Supersedes | `EdFi_DMS_Northridge_v81_20261104_MSSQL.7z` (sha256 `21a24f61…`). **Left in place** |
| What changed | the same index and Configuration Service changes as the PostgreSQL Record (the journal is 43 scripts on SQL Server, 0038 to 0042 by the same five), and on this engine: DMS-1328 made `dms.DocumentCache.DocumentJson` a native `json` column with an object-only CHECK (it was `nvarchar(max)`; the cache ships empty, so no value was converted) and added `dms.MssqlPhysicalSchema` with its marker row `(1, 'v2')`; DMS-1723 and DMS-1017 changed 466 of the 510 stamp triggers. No row of `dms`, `edfi`, `auth` or `tracked_changes_edfi` changed, and identity and sequence positions are as in v81 |
| Route | the published v81 backup restored on SQL Server 2025 Developer (17.0.1155.3, Windows) and migrated in place by `migrate-v81-to-main-c9c7e90a2.sql`, generated like its PostgreSQL twin: gated, every step guarded so that a second run is accepted (it reports the column `already json` and the same end state; the checks below were taken after it), the trigger and index statements verbatim from the `ddl emit` output of `c9c7e90a2`. Then `DatabaseDeploy` from that build for `dmscs`, `ddl re-stamp` (`Already stamped; no changes`) and `ddl provision` over the migrated database (exit 0). Checked before the backup was taken: `Compare-MssqlCatalog.ps1` against a database deployed the way the bootstrap deploys one -- catalog identical (11,542 lines), security differing only in `broker_enabled`; `dmscs` against a fresh Configuration Service deployment differing only in the position of `DataStore.Provider` and in the text of the claims hierarchy, which is equal as parsed JSON; per-table `COUNT` and `CHECKSUM_AGG` over every column both sides have with the same type, against an untouched restore of the v81 backup: 617 tables, 21,555,134 rows, 0 mismatches (`dms.MssqlPhysicalSchema` is new; `DocumentJson` changed type and has no rows), `dmscs` differing exactly where the five scripts write; `DBCC CHECKDB` clean. `BACKUP DATABASE … WITH COMPRESSION, CHECKSUM` on 2026-12-16, `RESTORE VERIFYONLY WITH CHECKSUM` valid; restored again, the backup matches the migrated database in all 618 tables (21,555,135 rows) and in `dmscs` (32 tables). Script, generator and outputs are on DMS-1735 in `migration/` |
| DMS revision built | `c9c7e90a2b715eb4cb8c495bc016d4aff84ba206` |
| `SourceIdentity` as shipped | `A7CB1F03-EEBB-47A5-A0C1-65FCBF6BE5E0` -- unchanged from v81; rotate it before writes: `UPDATE dms.DataStoreIdentity SET SourceIdentity = NEWID()` |
| Logical files | `edfi_datamanagementservice` (19,528 MB allocated, about 9.3 GB in use) and `edfi_datamanagementservice_log` (1,160 MB), as in v81; restore `WITH CHECKSUM` and `MOVE` both files. Recovery model FULL as backed up (set SIMPLE for a scratch restore), compatibility level 170, read-committed snapshot off -- as a database the compose bootstrap deploys at this revision; a performance environment sets its own |
| Restore target | SQL Server 2025 or later; `mcr.microsoft.com/mssql/server:2025-latest` from `eng/docker-compose/mssql.compose.yml` works, and the `.bak` is coupled to that image line. This backup carries the `v2` physical marker the 8.1.1 line reads (`dms.MssqlPhysicalSchema`) and is the one for `c9c7e90a2` and later; the v81 backup, which has neither the marker nor the `json` column, remains the one for 8.1.0 |
| Restore verified | on 2026-12-16 in the compose stack at this revision (`mcr.microsoft.com/mssql/server:2025-latest`, SQL Server 17.0.5075.4 Developer), bootstrapped from a clean slate with a non-default SA password and Configuration Service keys (the SA password exported into the bootstrap's environment: over a `.env` that keeps the `.env.example` datastore settings, `-DatabaseEngine mssql` composes the tracked `.env.mssql` overlay, and the overlay sets `MSSQL_SA_PASSWORD`; the run stops unless the container holds the non-default value): the archive's and the extracted backup's sha256 as recorded; `RESTORE VERIFYONLY ... WITH CHECKSUM` valid, `RESTORE DATABASE ... WITH CHECKSUM, MOVE` beside the bootstrap database (1,185,826 pages); `Compare-MssqlCatalog.ps1` reported the catalog identical to the bootstrap deployment (11,542 lines) and, once Service Broker had been re-enabled (`SET ENABLE_BROKER`: a RESTORE leaves it off, a `CREATE DATABASE` deployment has it on; the owner was already `sa`, the login that restored), the security snapshot identical too (829 lines): PASS, with informational differences only in file paths and sizes and in identity and sequence positions; 40 one-line checks at their expected values; `Get-DmsResourceCount.ps1` count mode: 210 resources, 10,576,801 documents; `SourceIdentity` rotated, the database registered as a second DMS data store on that stack, DMS restarted and logged `Effective schema hash: a0d39468…` and `Relational mapping set ready` with no mismatch line, `GET /data/ed-fi/students?limit=1&totalCount=true` answered HTTP 200 with `Total-Count 21628`, and the write sequence described in the PostgreSQL Record met all 34 expectations |
| Negative controls | a byte-flipped archive fails the sha256 check and `7z t`; a byte-flipped backup fails the sha256 check, `RESTORE VERIFYONLY` with and without CHECKSUM (Msg 3203) and `RESTORE DATABASE ... WITH CHECKSUM` (Msg 11801, the RESTORING database dropped); a second restore, given the owner of the validated one and Service Broker enabled (`SET NEW_BROKER`: SQL Server refuses `ENABLE_BROKER`, Msg 9772, on a second restore of one backup on one instance), compares identical to the deployment, and once it has a disabled trigger, a dropped index and NOCHECK constraints it fails the catalog compare naming exactly those objects (14 difference lines, none about anything else) |
| Reconciliation evidence | on DMS-1735, together with the PostgreSQL set. Under `mssql/`: `bringup-transcript.txt` and `phase-transcript.txt`, `00-preconditions.txt`, `02-reference-facts.txt`, `06-restore.txt`, `resource-count.mssql.v811.csv`, `compare/`, `compare-after-authorization/` and `compare-after-broker/` (snapshots and diffs), `08-evidence-queries.txt`, `09-smoke-transcript.txt`, `10-dms-startup.log`, `11-smoke-headers.txt`, `11-smoke-body.json` and `write-smoke-transcript.txt`; at the top level the `mssql-*` files under `controls/`, the compare and smoke scripts themselves (`tools/`), the `migration/` set, the `baseline/` set (this artifact against `EdFi_DMS_Northridge_v81_20261104_MSSQL`: count reconciliation and document presence), and `superseded/` (a first run of this validation, half an hour earlier, which passed the same checks with the same figures and is not the run of record because its container had the repository-default SA password: the non-default value was only in `.env`) |

### Record for `EdFi_DMS_Northridge_v81_20261104_PG`

| | |
| --- | --- |
| Published | 2026-11-05, to `odsassets` / container `public` / prefix `Northridge/` (blob `Last-Modified: Thu, 05 Nov 2026 18:05:53 GMT`) |
| Supersedes | `EdFi_DMS_Northridge_v80_20260819_PG` -- the same 10,576,801 documents on the DMS `087eaa013` schema (effective schema hash `816fe17a…`). **Left in place, not deleted or renamed** |
| What changed | the dataset brought to the DMS `efc9079a0` schema. DMS-1456 removed `dms.ReferentialIdentity`, its triggers and functions, `dms.uuidv5` and `UX_Descriptor_ResourceKeyId_Uri`; DMS-1404 introduced compact descriptor keys (`dms.Descriptor.DescriptorId`, every stored descriptor reference rewritten to it); DMS-1401, DMS-1403 and DMS-1408 narrowed `dms.Document` to `DocumentId, DocumentUuid, ResourceKeyId, CreatedByOwnershipTokenId, ContentVersion`, with the authoritative stamps on the resource root tables and `dms.Descriptor`; DMS-1318 added `dms.RepresentationRestampOperation`; DMS-1656 and DMS-1657 added `ContentCreatedAt` to the 138 root tables, `dms.Descriptor` and `dms.DocumentCache`; the root and descriptor foreign keys to `dms.Document` are `ON DELETE RESTRICT`. Configuration Service: `dmscs` moved from DbUp journal 0027 to 0038 (the pending scripts applied verbatim and journaled), the claims hierarchy replaced by the DS 5.2 hierarchy shipped at `efc9079a0`, the six `E2E-*` claim sets removed. ApiSchema 1.0.333 → 1.0.335 core only; `EffectiveSchemaHash` `816fe17a…` → `a0d39468…`; `ResourceKeyCount` 351 and `ResourceKeySeedHash` unchanged. No document was added, removed or re-stamped: `DocumentId`, `DocumentUuid`, `ContentVersion`, `ContentLastModifiedAt` and `ChangeVersionSequence` are as in v80; `ContentCreatedAt` was backfilled per row from `ContentLastModifiedAt`, the value a never-updated row carries; `dms.ReferentialIdentity` rows were dropped, not carried; abstract identity rows carry their owning document's `ResourceKeyId` |
| Route | **not** the copy-forward. The published v80 archive was restored on native PostgreSQL 18.0 (Windows) and migrated in place by generated single-transaction scripts -- the bounded administrative exception for a separately validated physical migration in [RELATIONAL-BACKEND.md](../../docs/RELATIONAL-BACKEND.md#re-stamping-after-a-validated-physical-migration): `migrate-checkpoint-to-ce514ec21.pgsql.sql` (the DMS-1402 epic), `migrate-ce514ec21-to-main-efc9079a0.pgsql.sql` (DMS-1656/1657) and `migrate-cms-0027-to-main-efc9079a0.pgsql.sql` (`dmscs`). Each is generated from the `ddl emit` output of its target commit and ends in a verification block whose expected values come from a fresh provision of that commit (the final hop: 73 DMS checks and 21 Configuration Service checks, including a catalog fingerprint of `dms`, `edfi`, `auth` and `tracked_changes_edfi`), with per-table row-count and row-hash parity against the pre-migration state (470 tables, 0 mismatches at the final hop). The scripts, their generators and the check sets are not in this repository; they are on DMS-1634 in the evidence set's `migration/materials/pg/` (also packed, with the SQL Server materials, as `DMS-1634-migration-materials.7z`, sha256 `432d8ae6b0463a48ffa316468b5082172b93b4e74b52f9605d88c813c6bee1af`). The preservation outputs are in `migration/results/pg/`: the per-table count and row-hash capture of the producing database taken before and after the final hop (`parity-real.txt`, `parity-real-after.txt`: 470 tables, 21,554,729 rows, `diff` empty), the same capture on the rehearsal clone (identical), the rehearsal log with its 73-check report (`migrate-run3.log`), the 73 DMS and 21 Configuration Service checks of the migrated database equal to the expected sets, its catalog fingerprint equal to a fresh `efc9079a0` provision, the every-column parity of the migrated database against a restore of this dump (647 tables, 21,555,678 rows, identical), and the hop-1 rehearsal log. Row-hash parity covers the final hop only: the first hop rewrote descriptor references by design and is covered by its per-table counts, remapped-column checks and 64-check verification block |
| Sourced from | the published v80 artifact named above, itself produced from the Northridge ODS artifact (see the v80 Record). The dataset of record for this republication is `EdFi_DMS_Northridge_v80_20260819_PG` |
| DMS revision built | `efc9079a0d760d3c999d97fd5269a932dbaece16` -- `main` on 2026-11-04: the revision whose `ddl emit` output the final migration hop recreates, whose `src/` step 3 guards against, and whose compose stack restores the archive. The dump was taken from the migrated database on 2026-11-04 |
| Branch head at publication | the `DMS-1634` branch carrying this text, based on `main` after `efc9079a0`; its changes are confined to `eng/northridge/` (this file and two test files), so no DMS `src/` code changed on it. Its `main` base does carry `src/` changes after `efc9079a0` (DMS-1664 and later), which is why step 3 stops on this checkout and sends a consumer to `efc9079a0`, the revision the artifact records |
| Recipe text executed | the v81 text, on 2026-11-05, from a clean slate with non-default credentials. The recipe's shell block is identified by content: steps 1 to 11 ran from the first v81 block (sha256 `9aa86dfe6197572d1a1a7c666fc59860b5a52a4d324e87037b4d3a2b17b937ad`), step 12 from the last block of that day (sha256 `fe66803074e8d9cc0ac338b8d07c211d99feea1907907ce2b144724f6406ddd9`) after two text fixes that run surfaced; both blocks are on DMS-1634 as `recipe-v81.readme-block.*.sh`. The block of this commit (sha256 `0a3706b062c308d14f4b7677aea6a7cef2750c401813f296f82e3f479271dfaa`) differs from that last block in one message and one comment, reworded in review after the run -- see *Recipe execution record* |
| `SourceIdentity` as shipped | `8b962de6-b979-49aa-bce0-ca59e0a1ad51` -- the same value as v80, because the in-place route keeps it (the copy-forward would have minted a new one); rotate it (step 8), and a consumer whose value still reads this has skipped the step |
| Engine image | none: the dump was taken with `pg_dump` 18.0 from PostgreSQL 18.0 on Windows, not inside the compose image. The archive header reads `Dumped from database version: 18.0` and `Dumped by pg_dump version: 18.0` (`pg_restore -l`), archive format 1.16. The compose stack at this revision pins `postgres:18.6-alpine`, which restores it |
| `ResourceKeySeedHash` | `fae376b7b81722efe1878226a49200d74ae68febac7d21f5121a0824236e981b` -- unchanged from v80 |
| `ResourceKey` rows | 351 |
| `dms."Descriptor"` rows | 2,968, `DescriptorId` 1 to 2968 (compact keys allocated by the DMS-1404 migration hop) |
| `ChangeVersionSequence` | 21,553,810, unchanged from v80 |
| Reconciliation evidence | on DMS-1634, not in this repository (see **Never commit**), as the files the scripts wrote plus the captured transcripts. Under `pg/`: `resource-count.pg.v81.csv` (`Get-DmsResourceCount.ps1` count mode), `schema/schema-snapshot.edfi_datamanagementservice.txt` and `schema/schema-snapshot.edfi_datamanagementservice_reference.txt` (step 5c, PASS), `schema-pristine-vs-ref2/` (a bare restore plus step 5b against a second `ddl provision` reference, PASS), `checkpoint.V81-PRE.nr_pristine.txt` and `checkpoint.V81-POST.edfi_datamanagementservice.txt` (`Copy-NorthridgeDataForward.ps1 -Mode Checkpoint`, both PASS), `transcript.recipe-v81.txt` and `transcript.recipe-v81.step12-resume.txt` with the executed scripts and their diffs against the README block, `restore.log` (empty: `pg_restore --exit-on-error` writes nothing on success), `one-line-checks.txt`, `dms-startup-lines.txt`, `smoke-headers.txt` and `smoke-body.json`. Under `mssql/`: `resource-count.mssql.v81.csv`, `compare/`, `08-evidence-queries.txt`, `09-smoke-transcript.txt`, `10-dms-startup.log`, `11-smoke-headers.txt` and `11-smoke-body.json`. At the top level: `reconcile.pg-vs-mssql.txt` (reconcile mode over the two count CSVs), the negative controls under `controls/`, `hashes/sha256.txt`, `hashes/publication-verification.txt`, the `migration/` set (materials and preservation results, listed in `hashes/migration.sha256.txt`), and the `baseline/` set (each v81 artifact against its v80 baseline on both engines: the v80 count sets, the reconcile and document-presence outputs and the restore transcripts, listed in `hashes/baseline.sha256.txt`) |

Validation, all on the restored artifact rather than on the database that produced it: the recipe's step 5c
compare of the restored archive against the bootstrap deployment passed (16 sections, ownership, privileges and
routine security included) and step 6 reported `restore verified: all 22 published values and invariants match`;
a second compare of a bare restore plus step 5b against a reference provisioned by `ddl provision --create-database`
also passed; the startup-computed `EffectiveSchemaHash` logged by DMS equals the stored value and the SQL Server
artifact's; `Copy-NorthridgeDataForward.ps1 -Mode Checkpoint` passed on a pristine restore (shipped
`SourceIdentity`, reference database) and on the recipe's database after steps 7 to 12 (rotated identity,
explicit fingerprint); DMS served authenticated reads with HTTP 200 and `Total-Count 21628` on both engines;
`Get-DmsResourceCount.ps1` counted 210 resources and 10,576,801 documents on each engine and its reconcile mode
reported `PASS: zero differences in both directions` (left-only 0, right-only 0, shared with differing
counts 0, both totals asserted); the sorted set of the 2,968 descriptor `Namespace#CodeValue` values is
identical across the two engines (sha256 `64f974ef…` on each). Against the v80 preservation baselines, on
2026-11-13: each published v80 artifact was restored beside its v81 successor, and
`Get-DmsResourceCount.ps1` reconciled the v80 count set with the v81 one on each engine (`PASS: zero
differences in both directions`, 210 resources and 10,576,801 documents; the four count sets are
byte-identical); by `DocumentUuid`, every document of each v80 baseline is in the v81 artifact of its engine
under the same resource and `DocumentId`, and v81 holds no other document (0 missing and 0 extra on each
engine). That comparison covers presence and identity, not content, which rests on the migration checks
named under *Route*. Each positive result was paired with a
negative control: a byte-flipped archive fails
step 1's checksum gate and `7z t`; a truncated dump fails step 2's checksum gate and `pg_restore --exit-on-error`
stops with `could not read from input file: end of file`; a restore without step 5b fails step 5c in exactly
sections 10, 14, 15 and 16; a disabled trigger and a dropped index fail it in 05-index, 07-trigger and
13-constraint-trigger; on SQL Server a byte-flipped backup fails the sha256 check, `RESTORE VERIFYONLY` with
and without CHECKSUM (Msg 3203) and `RESTORE DATABASE ... WITH CHECKSUM` (Msg 11801, the RESTORING database
dropped); a byte-flipped archive fails the sha256 check and `7z t`; a second restore, given the owner and
Service Broker settings of the validated one, compares identical to the deployment, and once it has a
disabled trigger, a dropped index and NOCHECK constraints it fails the catalog compare naming exactly those
objects (14 difference lines, none about anything else). That last control is the rerun of
2026-11-14 00:46Z: in the run of 2026-11-05 the second restore had Service Broker left disabled, so its
first compare failed on `broker_enabled` and its second one listed those two lines beside the same fourteen.

Known limitations: as for v80, the `dmscs` rows are producer-local throughout -- connection string, OpenIddict
signing key, the row for DMS's Configuration Service client, and vendor/application/client rows -- which is
what steps 7, 9, 10 and 12 exist to replace. `CreatedByOwnershipTokenId` is null on every document.
`tracked_changes_edfi` is present and empty by design. The `pgcrypto` extension (1.4, schema `public`) is
still in the dump: DMS no longer creates it, the Configuration Service's DbUp script 0020 does, and the v80
dump carried it too. `ContentCreatedAt` equals `ContentLastModifiedAt` on every row by the backfill rule
above, which is not what the copy-forward would have produced (the copy time).

Publication was verified from the consumer's side, not the uploader's. After the upload, an anonymous `HEAD`
reported `Content-Length: 501783114`, `Content-Type: application/x-compressed` and access tier `not reported in the response headers`;
the blob was then re-downloaded from the public URL into an empty directory and hashed to
`0e3616380b3c667e1404854b916d0fbe3b424029e837e0c26c9514549b2a4f6b`, and `cmp` confirmed it byte-for-byte
identical to the file that was uploaded rather than merely equal in digest. Finally, **step 1 of the recipe
above was executed verbatim against the published URL** -- `curl -O` followed by `sha256sum -c` -- and reported
`EdFi_DMS_Northridge_v81_20261104_PG.7z: OK`. The SQL Server archive was checked the same way (`HEAD`,
re-download, sha256 `21a24f61858d8a564349230e947c9cf42daf9856c742c83ccaf4519d0b2f2786`, `cmp` identical).

### Record for `EdFi_DMS_Northridge_v81_20261104_MSSQL`

| | |
| --- | --- |
| Published | 2026-11-05, same container and prefix as the PostgreSQL artifact (blob `Last-Modified: Thu, 05 Nov 2026 18:11:07 GMT`; as served `Content-Length: 1219819198`, `Content-Type: application/x-compressed`, access tier `not reported in the response headers`; re-downloaded and `cmp`-identical to the uploaded file) |
| Supersedes | `EdFi_DMS_Northridge_v80_20260808_MSSQL.7z` (sha256 `2b7f1318…`), the DMS-1302 artifact. **Left in place** |
| What changed | the same schema and Configuration Service changes as the PostgreSQL Record, plus DMS-1624 (the four `*_RefKey` foreign keys on `StudentAssessmentRegistration` and `StudentSectionAssociation` swap `ON UPDATE CASCADE` and `NO ACTION`); the root and descriptor foreign keys to `dms.Document` are `ON DELETE NO ACTION` on SQL Server |
| Route | the published v80 backup restored on SQL Server 2025 Developer (17.0.1135.8, Windows) and migrated in place by `migrate-checkpoint-to-main-c51602d56.sql`, `migrate-main-c51602d56-to-ce514ec21.sql`, `migrate-ce514ec21-to-main-efc9079a0.sql` and `migrate-cms-0027-to-main-efc9079a0.sql`, each verified against a fresh provision of its target commit (catalog dump identical; per-table count and `CHECKSUM_AGG` parity: 617 tables, 21,555,134 rows, 0 mismatches at the final hop); `BACKUP DATABASE … WITH COMPRESSION, CHECKSUM` on 2026-11-04, `RESTORE VERIFYONLY WITH CHECKSUM` valid, test restore and `DBCC CHECKDB` clean. Scripts, generators and check sets are on DMS-1634 in `migration/materials/mssql/` (in `DMS-1634-migration-materials.7z`, sha256 `432d8ae6b0463a48ffa316468b5082172b93b4e74b52f9605d88c813c6bee1af`); the preservation outputs are in `migration/results/mssql/`: the final-hop rehearsal reports on a restored copy of the dataset and on a fresh `ce514ec21` provision (36/36), the per-table `COUNT` + `CHECKSUM_AGG` parity of the rehearsal (617 tables, 21,555,134 rows on both sides, 0 mismatches; the run printed it to the console only, so it is kept as a labelled transcript excerpt), the normalised catalog dumps of the rehearsal, a fresh `efc9079a0` provision, the migrated database and a restore of this backup (all four byte-identical, 11,538 lines), and the post-run totals and stamp checks of the migrated database. Row-hash parity covers the final hop only; hops 1 and 2 are covered by their in-script per-table counts, remapped-column checks and verification blocks, whose console output was not kept, and the chain as run on the backed-up database was verified afterwards by catalog and totals, not by captured console output |
| DMS revision built | `efc9079a0d760d3c999d97fd5269a932dbaece16` |
| `SourceIdentity` as shipped | `A7CB1F03-EEBB-47A5-A0C1-65FCBF6BE5E0` -- the DMS-1302 producer instance's value; rotate it before writes: `UPDATE dms.DataStoreIdentity SET SourceIdentity = NEWID()` |
| Logical files | `edfi_datamanagementservice` (19,528 MB allocated, about 9.3 GB in use) and `edfi_datamanagementservice_log` (1,160 MB); restore `WITH CHECKSUM` and `MOVE` both files. Recovery model FULL as backed up (set SIMPLE for a scratch restore), compatibility level 170, read-committed snapshot off |
| Restore target | SQL Server 2025 or later; `mcr.microsoft.com/mssql/server:2025-latest` from `eng/docker-compose/mssql.compose.yml` works, and the `.bak` is coupled to that image line |
| Restore verified | on 2026-11-05 in the compose stack at this revision (`mcr.microsoft.com/mssql/server:2025-latest`, SQL Server 17.0.5005.3 Developer), bootstrapped from a clean slate with a non-default SA password and Configuration Service keys: `RESTORE VERIFYONLY ... WITH CHECKSUM` valid, `RESTORE DATABASE ... WITH CHECKSUM, MOVE` beside the bootstrap database (1,185,594 pages); `Compare-MssqlCatalog.ps1` (structure from `catalog-dump.sql`; owners, principals, permissions, role members, module security, constraint and index state and database options from `security-dump.sql`) reported the catalog identical to the bootstrap deployment (11,538 lines) and, once the two attributes a RESTORE leaves different from a `CREATE DATABASE` deployment had been re-applied (`ALTER AUTHORIZATION ... TO sa`, `SET ENABLE_BROKER`), the security snapshot identical too (829 lines): PASS, with informational differences only in file paths and sizes and in identity and sequence positions; `Get-DmsResourceCount.ps1` count mode: 210 resources, 10,576,801 documents; registered as a second DMS data store on that stack, DMS restarted and logged `Effective schema hash: a0d39468…` and `Relational mapping set ready` with no mismatch line, and `GET /data/ed-fi/students?limit=1&totalCount=true` answered HTTP 200 with `Total-Count 21628` |
| Reconciliation evidence | on DMS-1634, together with the PostgreSQL set. Under `mssql/`: `resource-count.mssql.v81.csv`, `02-reference-facts.txt`, `06-restore.txt`, `compare/`, `compare-after-authorization/` and `compare-after-broker/` (snapshots and diffs), `08-evidence-queries.txt`, `09-smoke-transcript.txt`, `10-dms-startup.log`, `11-smoke-headers.txt` and `11-smoke-body.json`; at the top level the `mssql-neg-*` files under `controls/` (the schema-drift control is `mssql-neg-schema-rerun/`, which supersedes `mssql-neg-schema-baseline/` and `mssql-neg-schema-drift/`), the compare scripts themselves (`tools/mssql-verify/`, listed in `hashes/tools.sha256.txt`), the `migration/` set, and the `baseline/` set (this artifact against `EdFi_DMS_Northridge_v80_20260808_MSSQL`: count reconciliation and document presence) |

### Record for `EdFi_DMS_Northridge_v80_20260819_PG`

| | |
| --- | --- |
| Published | 2026-08-20, to `odsassets` / container `public` / prefix `Northridge/` |
| Supersedes | `EdFi_DMS_Northridge_07_20260708.7z` — 10,576,794 documents on the DMS-1221 schema. **Left in place, not deleted or renamed**; it is superseded, so prefer this artifact for any PostgreSQL-versus-SQL-Server comparison |
| What changed | brought to the current schema by fresh deployment plus copy-forward (the document store has no migration path, so the old database was never patched in place); added the 7 documents the old artifact was missing |
| The 7 added documents | Staff +2 (Krystal Redd, Lorraine Chen), StaffEducationOrganizationEmploymentAssociation +2, StaffEducationOrganizationAssignmentAssociation +2, AccountabilityRating +1 (EdOrg 255901, 2018, "Accountability Rating", "Recognized") |
| Sourced from | the Northridge ODS artifact named above, added through the DMS API with GET-by-id verification of every field on every document — not via API Publisher, whose exit code can be 0 after silently dropping documents on 4xx |
| DMS revision built | `087eaa013df22a88d0046ac6f0e211bf47ec79e4` — the branch's merge base with `main` at publication. At the publication head `b303450ab5fd689526696cb088a76a90b7ef6c14` the branch's changes were confined to `eng/northridge/` (`git diff --name-only 087eaa013df22a88d0046ac6f0e211bf47ec79e4...b303450ab5fd689526696cb088a76a90b7ef6c14`), so the DMS that produced and served the dataset carried exactly that revision's `src/` source. Review hardening after publication added restore and OpenIddict tooling changes under `eng/docker-compose/`, but no DMS production `src/` code changed on this branch (`git diff --name-only origin/main...DMS-1406 -- src` is empty) |
| Branch head at publication | `b303450ab5fd689526696cb088a76a90b7ef6c14` on `DMS-1406` — the workflow tooling and restore recipe as they stood when the artifact was uploaded |
| Recipe text executed | the eleven-step text at `b303450ab5fd689526696cb088a76a90b7ef6c14` (no 5b, no 5c, DMS started as step 10), from a clean slate with non-default credentials on 2026-08-19. The current fourteen-step text has **not** been executed end to end against the published artifact — see *Recipe execution record* below |
| `SourceIdentity` as shipped | `8b962de6-b979-49aa-bce0-ca59e0a1ad51` — rotate it (step 8); a consumer whose value still reads this has skipped the step |
| Engine image | `postgres:16.8-alpine@sha256:951d0626662c85a25e1ba0a89e64f314a2b99abced2c85b4423506249c2d82b0` — `eng/docker-compose/postgresql.compose.yml` at the DMS revision built, unchanged at the publication head; the archive header reads `Dumped from database version: 16.8` and `Dumped by pg_dump version: 16.8` (`pg_restore -l`) |
| `ResourceKeySeedHash` | `fae376b7b81722efe1878226a49200d74ae68febac7d21f5121a0824236e981b` — `dms."EffectiveSchema"` of the restored artifact and of the fresh same-revision deployment step 5c compares it against (section `11-fingerprint` of both snapshots), and asserted against the reference in every checkpoint record |
| `ResourceKey` rows | 351 |
| `dms."Descriptor"` rows | 2,968 |
| `ChangeVersionSequence` | 21,553,810, equal to `MAX("IdentityVersion")` |
| Reconciliation evidence | The full per-resource output is **not** summarised in this file, and is not committed (see **Never commit**). The evidence set is the files written by the scripts plus the transcripts captured by the run: the two per-resource count CSVs from `Get-DmsResourceCount.ps1` count mode, one per engine; the captured transcript from that script's reconcile mode; the gap-document CSV passed to `Add-NorthridgeGapDocument.ps1 -OutputPath`; `rowcount.<source>-vs-<target>.tsv`; `restore-list.<target>.txt`; `restore-list.descriptor.txt`; `restore-output.<target>.txt`; the `checkpoint.<name>.<target>.txt` records for C1 through C4 -- C5, the checkpoint taken on the consumer-side restore, was measured inside the captured clean-slate transcript, `phase12-g12-clean-slate.txt`, and exists there rather than as a `checkpoint.C5.*` file, so that transcript is part of this set; and `schema-snapshot.<database>.txt` -- or `schema-snapshot.<position>.<database>.txt`, the form `Compare-DmsSchemaSnapshot.ps1` writes when the two compared names differ only in case, so the files stay distinct on a case-insensitive file system. `schema-diff.<left>-vs-<right>.txt` exists only for a failing schema compare; a passing compare is represented by the PASS transcript and matching snapshots. That set belongs with the ticket as attachments rather than in this repository. DMS-1406 carries the summary comment for this artifact; the file set named here is what has to accompany it, and a reader who cannot find these files has not been given the reconciliation |

Validation, all on the restored artifact rather than on the database that produced it: the
startup-computed `EffectiveSchemaHash` equals the value stored in `dms.EffectiveSchema` and equals the
SQL Server artifact's; DMS served authenticated reads with no 503 and no restarts; the
resource-by-resource reconciliation against SQL Server reported zero differences in both directions
across 210 resources and 10,576,801 documents. The schema compare is a gate of the recipe itself
(step 5c) rather than a result recorded once here: a database restored with the recipe's flags is not
equivalent to a deployment until step 5b has re-applied the ownership and privileges those flags
drop, and the snapshot -- ownership, routine security attributes and ACLs included -- reports exactly
that drift when the step is skipped. Each positive result was paired with a negative control run at the same
time, because a `pg_restore` run without `--exit-on-error` skips a failed `COPY` and keeps going to
the end of the archive, `RESTORE VERIFYONLY` passes an unreadable file, and a restore that never
starts reports zero errors — success-shaped signals that mean nothing on their own.

Known limitations: the `dmscs` rows in the artifact are producer-local throughout — connection string,
OpenIddict signing key, the row for DMS's Configuration Service client, and vendor/application/client rows — which is what
steps 7, 9, 10 and 12 exist to replace. Ownership-token stamping is not implemented at this revision,
so `CreatedByOwnershipTokenId` is null on every document. `tracked_changes_edfi` is present and empty
by design. A restored database's catalog respells exactly one row of the deployment's: PostgreSQL
re-parses the dumped `CK_DocumentCacheState_Lifecycle` expression `(ARRAY[...])::text[]` as
`ARRAY[(...)::text, ...]`, the same predicate spelled differently. `Compare-DmsSchemaSnapshot.ps1`
rewrites the second spelling to the first -- only when every element carries the same cast, so a
changed predicate still fails -- which is what lets step 5c compare the restored artifact against
the deployment itself rather than against a restored copy of it. During production a manifest
re-POST was issued against the live database to exercise the field comparison; DMS treated it as an
idempotent upsert, creating no duplicates, and no `ContentVersion` moved on any of the 10,576,794
copied documents.

Publication was verified from the consumer's side, not the uploader's. After the upload, an anonymous
`HEAD` reported `Content-Length: 869019055`, `Content-Type: application/x-7z-compressed` and access
tier `Cool`; the blob was then re-downloaded from the public URL and hashed to
`49129363581eab342146e8dd9a4da95dd6f7b035f0c39ee39c9691176cd856a0`, and `cmp` confirmed it
byte-for-byte identical to the file that was uploaded rather than merely equal in digest. Finally,
**step 1 of the recipe above was executed verbatim against the published URL** — `curl -O` followed by
`sha256sum -c` — and reported `EdFi_DMS_Northridge_v80_20260819_PG.7z: OK`.

### Recipe execution record

**v811 text: executed end to end on 2026-12-16** (20:01:24Z to 20:08:06Z, exit 0), from a clean slate (no
`.bootstrap/`, no compose volume, `.env` seeded from `.env.example`) with a non-default PostgreSQL password,
a non-default `CONFIGURATION_SERVICE_DATABASE_ENCRYPTION_KEY` and a non-default
`CONFIGURATION_SERVICE_IDENTITY_ENCRYPTION_KEY`, on a Windows 11 workstation (Docker Engine 29.5.3,
pwsh 7.6.10, .NET SDK 10.0.401) from Git Bash with `MSYS_NO_PATHCONV=1` exported, against this checkout at
`c9c7e90a2` (`src/` identical). One deviation from a bare clean slate: images tagged for other work on that
machine were left in place and only the two `:latest` tags the compose files build were removed, so the
bootstrap built both images from this checkout. The shell block above (sha256
`e1abda4647faa34086ead1bef7c5812928383d8932a5587f88ba98c66099f8e1`) is the text that ran, steps 1 to 12 as
one script in one pass, with three operator substitutions only: `DC`, `ART`, and -- the archive not being
uploaded yet -- a local copy in place of step 1's `curl -O`, the checksum gate running verbatim. Every gate
passed: step 5c `PASS`, step 6 `restore verified: all 22 published values and invariants match`, and step 12
ended with `DMS served the restored dataset: HTTP 200, Total-Count 21628`. The block, the executed script,
its diff against the block and the transcript are on DMS-1735 as `recipe-v811.readme-block.e1abda46.sh`,
`recipe-v811.sh`, `recipe-v811.diff-vs-README.txt` and `transcript.recipe-v811.txt`. The prose around the
block (the Records and this record) was written after the run.

One comment in that block describes the previous revision, and was left alone so that the block stays the
text that ran. Step 12's note on removing an earlier run's application says a plain
`DELETE $CMS/v3/applications/<id>` answers 500 on the restored database (DMS-1690) and gives two requests
instead. DMS-1690 was fixed in `7a683b665`, which `c9c7e90a2` includes and `efc9079a0` does not, so on the
Configuration Service this recipe builds the plain `DELETE` is expected to answer 204. Neither form was
exercised in this run, which registered its application once.

The v81 and v80 paragraphs below are unchanged from commit `0fd5300f0`. In the v81 paragraphs "the shell
block above", "this block" and "the block now" mean the v81 block of that commit, which the v811 block above
replaced, and "this checkout" and "this revision" mean `efc9079a0`.

**v81 text: executed end to end on 2026-11-05**, from a clean slate (no `.bootstrap/`, no compose volume,
no locally built image, `.env` seeded from `.env.example`) with a non-default PostgreSQL password, a
non-default `CONFIGURATION_SERVICE_DATABASE_ENCRYPTION_KEY` and a non-default
`CONFIGURATION_SERVICE_IDENTITY_ENCRYPTION_KEY`, on a Windows 11 workstation (Docker Desktop 4.79, pwsh 7.6,
.NET SDK 10.0.401) from Git Bash with `MSYS_NO_PATHCONV=1` exported, against this checkout at `efc9079a0`
(`src/` identical). The texts are identified by the sha256 of the recipe's shell block, because the working
commits of that day were squashed before publication; each block is on DMS-1634 as
`recipe-v81.readme-block.*.sh`. Steps 1 to 11 ran from the first v81 block (`9aa86dfe6197572d1a1a7c666fc59860b5a52a4d324e87037b4d3a2b17b937ad`) as
one script, with three operator substitutions only: `DC`, `ART`, and -- the archive not being uploaded yet --
a local copy in place of step 1's `curl -O`, the checksum gate running verbatim. Every gate passed. Step 12 of
that text stopped at `no DMS token minted`: the Configuration Service at this revision answers
`invalid_scope` to the admin scope for an application client (the step 12 scope is now the claim set). A
re-run of step 12 then met the vendor-exists 400 with its body rendered as bytes (`AUTH_HTTP` now decodes a
byte-array body) and the application-exists 400 (now documented at the application request; that
application, left by the first attempt, was removed by SQL because `DELETE /v3/applications/{id}` answered
500 on the restored database, `FK_ApiClientEducationOrganization_ApiClient`, DMS-1690). Step 12 was then executed from the
last block of that day (`fe66803074e8d9cc0ac338b8d07c211d99feea1907907ce2b144724f6406ddd9`) as a resumed block -- the variables, the step 7 and step 9
helpers and the admin token re-established; the one-time registration, the data store re-save and step 10
not repeated -- and ended with `DMS served the restored dataset: HTTP 200, Total-Count 21628`. The
transcripts, the executed scripts and their diffs against the README block are on DMS-1634.

The shell block above is that executed text with two changes made in review after the run, neither to a
command. The message the step 3 guard prints when it stops no longer sends the reader to
`Copy-NorthridgeDataForward.ps1`, which does not take this artifact; the guard passed in the run, so the
message was never printed. The comment above the application request in step 12 no longer advises a plain
`DELETE` of an earlier run's application, the request that answered 500 in the run; it gives the two
requests that remove it. Those were run on 2026-11-13 through this block's `AUTH_HTTP`, against a
Configuration Service built at `efc9079a0` over the `dmscs` tables restored from the artifact: `PUT` 204
then `DELETE` 204, and after a plain `DELETE` (500) `PUT` 502 then `DELETE` 204, with the application
request answering 201 afterwards both times. The block now hashes to
`0a3706b062c308d14f4b7677aea6a7cef2750c401813f296f82e3f479271dfaa`; its diff against the executed block and
that transcript are on DMS-1634 as `recipe-v81.readme-block.review.diff` and
`review.application-cleanup.transcript.txt`. The prose around the block (the Records and this record) was
written after the run.

**v80 text (history).** The clean-slate, non-default-credential run of 2026-08-19 executed the
eleven-step recipe text of the v80 publication head, `b303450ab5fd689526696cb088a76a90b7ef6c14`,
recorded unchanged in `a0eecb58a5e4051730f82ec4c12288a443307250`: steps 1 to 11, with no step 5b, no
step 5c, and DMS started as step 10. Every change to the recipe text between then and the v81 edit was
post-publication review hardening (`git log a0eecb58a..efc9079a0 -- eng/northridge/README.md`), and
that fourteen-step text was never executed end to end against the v80 artifact; its added gates were
covered piecewise instead -- the repair block statement by statement against the emitter's fixture,
dump → bare restore → 5b → compare as a live scenario, and the fail-closed guards database-free -- by
the two suites named at the top of this document.

## Never commit

Dataset artifacts and their by-products do not belong in this repository: `*.7z`, `*.dump`, `*.bak`,
schema snapshots, count and reconciliation output, container logs, connection strings, passwords, SAS
tokens, and encryption keys. Point the scripts' `-OutputDirectory` at a scratch location outside the
repository.
