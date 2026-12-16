# Ed-Fi API 8.1.1 upgrade: release dependencies for DMS-1766

DMS-1739 links the operator upgrade procedure from the 8.1.1 release notes. That procedure, the
final upgrade package and its qualification belong to
[DMS-1766](https://edfi.atlassian.net/browse/DMS-1766). On 2026-12-15, DMS-1766 was Open and
unassigned, with fix version Ed-Fi API v8.1.1 (release date 2027-01-15).

This record lists:

- what the interim package qualified;
- what changed after its target and still needs qualification against the final package;
- the evidence DMS-1739 needs before it links the procedure.

Facts are as of `194ab081c907ecc234801f09fe0ac8b4acd9dc60`, the base of this branch and the source of
the `alpha.0.63` pre-release. This record has not been posted to Jira, and it proposes no change to
the upgrade utility; both need separate approval.

## What the interim package qualified

The DMS-1729 pilot archive `upgrade811-pilot-44f620c.tar.gz` (SHA-256
`0c07d99660d6a39810109228b43daf0a279235151ffe948b4db2cfe3922d7218`) was qualified on
2026-12-10. The [pilot qualification record](../../../docs/UPGRADE-8.1.1-PILOT.md#revised-pilot-archive-from-44f620c)
gives the details.

| Item | Qualified value |
| --- | --- |
| Source | API, Configuration Service, SchemaTools and DocumentCacheAdmin 8.1.0 (`59937bba526a39526649b0071ceb3342ab359387`) |
| Target API and SchemaTools | `8.1.1-alpha.0.52` (`583a09b9c93ef353fff0f342e9323c2845bbe5b8`), pinned in [`references.json`](../../../src/config/clis/EdFi.DmsConfigurationService.Upgrade811/ReleaseData/Dms/references.json) |
| Target Configuration Service | `8.1.1-alpha.0.43` (`5d6481323551fb992c73cfc4206e6a5639edb0e3`), pinned in [`inventory.json`](../../../src/config/clis/EdFi.DmsConfigurationService.Upgrade811/ReleaseData/Cms/inventory.json) |
| Engines | PostgreSQL 18.6 (`sha256:9ba53c7d…085b`) and SQL Server 2025 RTM-CU11 17.0.5065.9 (`sha256:05644dad…d9d9`) |
| Schema sets | `ds-5.2-tpdm-sample-homograph` and `ds-6.1-sample-homograph`, ApiSchema packages `1.0.335` |
| Populated upgrades | Four 8.1.0 pairs, one per engine and schema set, each with an interruption and a retry |

The four pairs covered:

- **Configuration Service scripts:** 45 journaled scripts on PostgreSQL and 43 on SQL Server.
- **Indexes:** 44 obsolete removed and 47 created for 5.2; 63 removed and 66 created for 6.1. Unrelated
  operator indexes are carried forward.
- **SQL Server cache:** the native JSON conversion.
- **School years:** the missing Ed-Fi `SchoolYearType` years 2038–2050.
- **Repeat runs:** a second apply that changed nothing.
- **Catalog:** the explicit `It_matches_the_fresh_target_catalogs` test compared each migrated
  Configuration Service database and primary with independently provisioned target databases. It
  compared the SchemaTools manifests, shipped index definitions and their usability, enabled
  triggers, and resource keys. The index and trigger counts in the pilot record summarize that
  comparison; they are not the comparison itself.
- **Restart:** a restart with authenticated reads and writes, and replay of a saved delete and key
  change.

### Limits of the interim qualification

- The target `583a09b9c` predates the two generated-DDL changes below, so the trigger comparison
  could not show either of them.
- SQL Server change data capture (CDC) was disabled.
- No rollback by restore was rehearsed. The interruption cases rolled back one primary's transaction
  and retried.

## Changes after the interim target

`git log 583a09b9c..194ab081c` shows only two commits that change the DDL emitter
(`Backend.Ddl`), its expected fixtures or `src/shared`: DMS-1017 and DMS-1723.

| Item | Commit | Status at 2026-12-15 | Effect on an upgraded 8.1.0 database | Owner |
| --- | --- | --- | --- | --- |
| [DMS-1723](https://edfi.atlassian.net/browse/DMS-1723) stamp triggers | `0717e6c45` (in `194ab081c`, not in the pilot target) | Done | Changes the generated stamp triggers on both engines; 6 PostgreSQL and 6 SQL Server expected DDL fixtures changed. An existing database keeps the old per-statement triggers until it is reprovisioned or the generated trigger DDL is run again, and startup validation does not report it ([stored stamps](../../../docs/RELATIONAL-BACKEND.md#stored-stamps-and-tracked-change-tables); [changelog](../../../docs/changelog/8.1.1.md)). The upgrade utility contains no trigger DDL. | DMS-1766 (listed as a known item) |
| [DMS-1017](https://edfi.atlassian.net/browse/DMS-1017) instrumentation | `88dd3e4a7` (in `194ab081c`, not in the pilot target) | Done; fix versions 8.1.1 and 8.2 | SQL Server only. It adds canonical-write observation statements (a `DMS1017` informational `RAISERROR` under the `edfi.dms.canonical_write` session context) to the SQL Server trigger bodies that stamp and track changes. That covers the resource stamp triggers, the tombstone and key-change tracked-change inserts written into them (`TrackedChangeTriggerBodyEmitter.EmitHistoryCapture` callers), and the `dms` descriptor stamping trigger. No PostgreSQL fixture changed. A database upgraded without these definitions differs from a fresh final target. | **Final-release reconciliation item:** not in DMS-1766's known items |
| [DMS-1690](https://edfi.atlassian.net/browse/DMS-1690) Configuration Service deletes | `7a683b665` | Done | A code fix with no deploy script. The Configuration Service deploy scripts are unchanged since `5d6481323` (45 PostgreSQL, 43 SQL Server). DMS-1766 asks for the affected deletes to be verified on a restored test database. | DMS-1766 (known item) |
| [DMS-1677](https://edfi.atlassian.net/browse/DMS-1677) Data Standard 6.1 survey permissions | not merged | In QA | Existing deployments must receive the `EdFiAPIPublisherReader` Read and ReadChanges grants through the shipped upgrade mechanism. | DMS-1766 (known item) |
| [DMS-1764](https://edfi.atlassian.net/browse/DMS-1764) SQL Server CDC with native JSON | not merged | In Progress | Its result decides the runbook's CDC publication text: when a feed resumes and how continuity is verified. | DMS-1766 (known item) |
| [DMS-1695](https://edfi.atlassian.net/browse/DMS-1695) descriptor GET-many | not merged | In QA | Unknown until merged: any generated DDL it changes must be reconciled like DMS-1723. | Final-release reconciliation |

## What must be qualified against the final package

DMS-1766's acceptance criteria include pinning the final API, SchemaTools, Configuration Service
and ApiSchema artifacts, and reconciling the fix-version list against the shipped scripts, DDL,
claims and seed data. Qualification is one joint run with DMS-1766. It uses the exact published
package bytes and the matching service builds, and starts from populated 8.1.0 copies of both
schema sets on both engines. The checks DMS-1739 needs from that run:

1. **Bytes.**
   - The archive digest equals the published checksum.
   - The packaged `UPGRADE-8.1.1.md` digest equals the frozen runbook's.
   - The target API, SchemaTools and Configuration Service builds match the package's release
     inventory.
2. **Procedure as written.** The packaged runbook is followed step by step, including the backup
   set of the Configuration Service database and every primary.
3. **Indexes.**
   - Every shipped index matches the fresh final target's definition: key order, included columns
     and filter.
   - Every shipped index is usable (`indisvalid` and `indisready` on PostgreSQL;
     `is_disabled = 0` on SQL Server).
   - Every obsolete index is absent.
   - Unrelated operator indexes are left out of the comparison.
4. **Stamp triggers on both engines (DMS-1723).**
   - How the package installed the shipped trigger definitions is stated from the observed
     `dry-run` and `apply` output.
   - The comparison is scoped to the shipped triggers. Each shipped trigger, and on PostgreSQL its
     backing function, equals the fresh final target's definition. Each is in its expected enabled
     state (`tgenabled` on PostgreSQL; `is_disabled` on SQL Server).
   - After restart, one API write that changes several collection tables advances
     `dms.ChangeVersionSequence` by exactly one.
   - A matching effective schema hash is not accepted as evidence, because generated DDL is not an
     input to it.
5. **DMS-1017 on SQL Server.** The reconciliation covers the SQL Server stamp-trigger and
   tracked-change trigger bodies.
   - If the final release ships the instrumentation, the bodies on an upgraded database match the
     shipped definitions.
   - If the final release excludes it, the release inventory records that.
   - An unexplained mismatch leaves qualification open.
6. **Data.**
   - IDs, UUIDs, references, versions, timestamps, registrations and assignments are unchanged.
   - A second `apply` changes nothing.
   - A database already upgraded by the interim package receives only the remaining work.
7. **Restart.** Authenticated reads and writes work. The saved delete and key change replay over
   the original bounds, and a new write appears in a later Change Query window.
8. **Rollback, once per engine.** With client traffic and background writers still stopped:
   - take the restore decision;
   - restore the whole backup set;
   - confirm the restored databases match the pre-upgrade observations;
   - start the 8.1.0 builds and read a pre-upgrade resource by UUID.
9. **Other known items.**
   - DMS-1677 grants arrive through the shipped mechanism.
   - DMS-1690 deletes work on a restored database.
   - DMS-1764's CDC result is in the runbook.

Expected: four upgrade passes and two rollback passes.

## Evidence DMS-1739 needs before linking the procedure

The 8.1.1 release notes link the procedure only when all of these exist:

1. **The frozen runbook.**
   - The runbook is frozen in one commit on `main`, with that commit's SHA and the file's SHA-256
     recorded.
   - The package is built from a commit that contains it, and the package inventory pins that
     digest.

     > **Superseded (2026-12-15, spec step 2.4 clarification).** Qualification compares the SHA-256
     > of the packaged `UPGRADE-8.1.1.md` with the frozen digest. Recording that digest in the
     > package inventory remains a DMS-1766 proposal
     > ([qualification order](qualification-order.md#why-this-order)), not a requirement. The rest of
     > this record is kept as written at `194ab081c`.
2. **The published package.** The archive name, its SHA-256 and checksum file, and the release
   inventory.
3. **The qualification record.** It is run on those published bytes, with the results of the
   checklist above, engine builds and digests.
4. **How the stamp triggers were installed.** If the package does not install the shipped
   definitions, that gap goes to review as a release dependency. It is not worked around in the
   release notes.
5. **The DMS-1017 outcome:** either the instrumentation ships and upgraded databases match it, or
   the release inventory records that it is excluded.
6. **No superseded evidence.** If the runbook or utility changes after qualification, the freeze,
   build and qualification repeat. Evidence from superseded bytes is not reused.

## Changes between `194ab081c` and the merged source (step 5.2)

The sections above remain the record as of `194ab081c`. This section covers the source after the
merge of `origin/main` at `ff4f4e68e`, read on 2026-12-15. It is a candidate finding: the release
candidate is not tagged yet, so this check is repeated on the candidate commit.

### Method and result

- The 2.1 method over the merged source, `git log 194ab081c..HEAD` on the DDL emitter
  (`src/dms/backend/EdFi.DataManagementService.Backend.Ddl`), its expected fixtures
  (`src/dms/backend/Fixtures`) and `src/shared`, finds one commit: `c568ba85a`, DMS-1726.
- DMS-1726's mapping change lives in `Backend.RelationalModel`, which the 2.1 method does not name.
  The same log over that project also finds only `c568ba85a`, and none between `583a09b9c` and
  `194ab081c`.
- The other merged commit, `ff4f4e68e`, changes none of these paths.
- Under `src/config`, the merge changed only the `dotnet-stryker` version in
  `.config/dotnet-tools.json`, so the upgrade utility's source is unchanged from `194ab081c`.

| Item | Commit | Status at 2026-12-15 | Change | Owner |
| --- | --- | --- | --- | --- |
| [DMS-1726](https://edfi.atlassian.net/browse/DMS-1726) extension tables | `c568ba85a` (PR #1532) | Done | Two extension mappings change. Requiredness comes from the extension row's own `required` lists, so a required scalar or descriptor member becomes `NOT NULL`. Extension sites inside an inlined object that share a base table get a table each. Neither change alters `RelationalMappingVersion` (`v3`) or the effective schema hash for the same inputs, and create-only provisioning leaves existing tables unchanged ([extension tables for inlined objects](../../../docs/RELATIONAL-BACKEND.md#extension-tables-for-inlined-objects-and-required-extension-members-811)) | **Final-release reconciliation item:** not in DMS-1766's known items |

### Effect on the shipped schema sets

**What the expected fixtures show.** Between `194ab081c` and `HEAD`, the Sample authoritative
fixture changes in exactly two lines on each engine, both `OnBusRoute` going from `NULL` to `NOT NULL`:

| Table | PostgreSQL (`sample/expected/pgsql.sql`) | SQL Server (`sample/expected/mssql.sql`) |
| --- | --- | --- |
| `sample.ContactExtensionAddress` | line 2135, `"OnBusRoute" boolean NOT NULL` | line 2077, `[OnBusRoute] bit NOT NULL` |
| `sample.StudentEducationOrganizationAssociationExtensionAddress` | line 7439, `"OnBusRoute" boolean NOT NULL` | line 7709, `[OnBusRoute] bit NOT NULL` |

- The diff adds or removes no `CREATE TABLE`.
- Neither version of either file contains a `_Present` column.
- The `ds-5.2` and `ds-5.2-tpdm` fixtures are unchanged.

**Limits of the fixture evidence.**
- The fixture inputs are not the shipped package bytes:
  - Sample input SHA-256 `3e7bf2ca…`, against the pinned DS 5.2 Sample `ApiSchema.json`
    `0d88aba8…`;
  - TPDM input `bc0c0092…`, against the pinned TPDM `38b62d1b…`.
- No fixture covers Homograph, Data Standard 6.1, or either shipped set as a whole.

**What the shipped packages declare.** This is a reading of `jsonSchemaForInsert` in the ApiSchema
`1.0.335` packages, whose `ApiSchema.json` digests equal those pinned in
[`references.json`](../../../src/config/clis/EdFi.DmsConfigurationService.Upgrade811/ReleaseData/Dms/references.json).
It predicts which columns change. It does not replace `ddl emit` on the shipped bytes with the 8.1.0
and candidate tools (step 5.4) or the catalog comparison (step 2.5 item 8).

| Package | `_ext` sites | Collection-site `_ext.sample` objects whose `required` list names `onBusRoute` |
| --- | --- | --- |
| DS 5.2 Sample | 10 root, 3 in collections, 0 in inlined objects | `contacts` and `studentEducationOrganizationAssociations` `addresses[*]`, the same lists as the fixture input |
| DS 6.1 Sample | 12 root, 3 in collections, 0 in inlined objects | `contacts` and **`studentDirectories`** `addresses[*]` |
| DS 5.2 TPDM | 3 root | None. Its only `required` lists are inside references, whose columns DMS-1726 does not change |
| DS 5.2 and DS 6.1 Homograph | None | None |

- **Data Standard 6.1 differs.** In Data Standard 6.1, Sample extends the addresses of
  `studentDirectories`, not of `studentEducationOrganizationAssociations`. So for
  `ds-6.1-sample-homograph`, the second `OnBusRoute` column is expected on the Student Directory
  address extension table. Spec step 2.5 item 8 names the Student Education Organization
  Association table for both sets, which fits Data Standard 5.2 only. The exact Data Standard 6.1
  table name is owed by `ddl emit`.
- **No shipped package has an `_ext` site inside an inlined object,** so the table split does not
  apply to any shipped set.

### Nullability changes and incompatible custom-extension layouts

| Difference | Shipped sets | Custom extensions | Effect on an upgraded 8.1.0 database |
| --- | --- | --- | --- |
| **Nullability only:** a column is `NULL` in the 8.1.0 DDL and `NOT NULL` in 8.1.1, otherwise unchanged | Expected: the two `OnBusRoute` columns of each shipped set, on both engines | Possible wherever a required scalar or descriptor member sits under an optional ancestor | The 8.1.1 runtime reads and writes the column correctly, but the database does not enforce the constraint until it is reprovisioned. Existing NULLs need counting before data is carried forward. On its own, this does not make a deployment ineligible |
| **Removed presence flag:** a `<Member>_Present` column in the 8.1.0 DDL is gone in 8.1.1 | None expected: neither Sample fixture has one, and DMS-1726 states that the bundled Sample extension has only nullability differences | Possible where a required member shares storage with another member through an equality constraint | GET responses omit the required value of every extension row 8.1.1 inserts, without an error. DMS-1726: do not run 8.1.1 against such a database; provision a fresh database from the 8.1.1 DDL and carry the data forward |
| **Table split:** extension sites of one project inside inlined objects that share a base table | None: no shipped package has an inlined-object site | Possible, as in the Student Transcript example | The DMS-1726 changelog entry (`docs/changelog/8.1.1.md`, bug fixes) says that in 8.1.0 both Student Transcript sites derived the same table name, so provisioning failed. A working 8.1.0 database is therefore not expected to have this layout where the 8.1.0 names collided. `ddl emit` confirms it for each deployment |

**Custom extensions are outside the current in-place path.** In the current utility source and
release inventory, the utility accepts only the inventoried schema sets (`ds-5.2-tpdm-sample-homograph`
and `ds-6.1-sample-homograph`). A primary with a custom extension, or with any other set, fails its
schema-identity check (`DmsSchemaIdentity.cs` lines 77, 211 and 236 at `194ab081c`, unchanged on the
merged source). The extension-table cases above therefore reach an operator through step 2.7's
alternate path, not through the package. This describes the current source only. Which schema sets
the final package accepts still needs qualification against the published package (step 2.5).

### What DMS-1766 must reconcile against the final package

1. **The `OnBusRoute` columns on upgraded databases.** The current utility source contains no
   extension-column DDL; its only `ALTER TABLE` statements convert the SQL Server `dms.DocumentCache`.
   With that source, `apply` leaves the existing nullability of extension columns as it is, so the
   two `OnBusRoute` columns of each shipped set would stay nullable on both engines and differ from a
   fresh final target. The final package's behavior still needs qualification. DMS-1766 decides and
   records one of two outcomes:
   - the package applies the constraint after checking for NULLs, which is a utility change;
   - the runbook states that these columns remain nullable after an in-place upgrade, how to count
     NULLs, and that enforcing the constraint requires reprovisioning, as the DMS-1726 guidance says.

   Either way, step 2.5 item 8 confirms the outcome on the catalog of both engines.
2. **The catalog checks do not see it.** The runbook's catalog checks (step 2.3) compare indexes,
   triggers and functions, not columns, so a nullability difference passes them. Step 2.5 item 8 is
   where it is compared.
3. **The target digests in `references.json`.** The `ddlSha256` and `provisionedManifestSha256`
   targets for both sets and both engines describe the interim `alpha.0.52` target. DMS-1723, DMS-1017
   and now DMS-1726 change the target DDL of both shipped sets, so these values must be regenerated
   from the final target builds. Nothing in the repository reads them (`git grep`), so they record
   provenance, not a check.
4. **The exact columns for the shipped bytes.** `ddl emit` with the 8.1.0 and final SchemaTools, on
   the exact package inputs of each shipped set and on both engines, must:
   - establish the final table names of the two nullability changes per set. The expected tables
     differ by set:
     - `ds-5.2-tpdm-sample-homograph`: the Contact and Student Education Organization Association
       address extension tables;
     - `ds-6.1-sample-homograph`: the Contact and Student Directory address extension tables;
   - show that no presence flag is removed and no table is split.

   The live catalogs of the upgraded databases on both engines are then checked against those names
   (step 2.5 item 8).
5. **Custom-extension deployments.** In the current source and inventory these are outside the
   in-place path, and their path is step 2.7. The final package's eligibility still needs
   qualification. DMS-1766 confirms the path (decision D11).

Ownership of DMS-1766 and the final package's behavior remain **Pending**.
