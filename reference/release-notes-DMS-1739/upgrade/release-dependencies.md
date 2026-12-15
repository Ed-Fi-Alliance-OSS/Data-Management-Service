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
| [DMS-1017](https://edfi.atlassian.net/browse/DMS-1017) instrumentation | `88dd3e4a7` (in `194ab081c`, not in the pilot target) | Done; fix versions 8.1.1 and 8.2 | SQL Server only. It adds canonical-write observation statements (a `DMS1017` informational `RAISERROR` under the `edfi.dms.canonical_write` session context) to the SQL Server trigger bodies that stamp and track changes. That covers the resource stamp triggers, the tombstone and key-change tracked-change inserts written into them (`TrackedChangeTriggerBodyEmitter.EmitHistoryCapture` callers), and the `dms` descriptor stamping trigger. All 15 stamp triggers in the expected fixtures carry it; no PostgreSQL fixture changed. A database upgraded without these definitions differs from a fresh final target. | **Final-release reconciliation item:** not in DMS-1766's known items |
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
