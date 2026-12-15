# Ed-Fi API 8.1.1 pilot upgrade qualification

## Revised pilot archive from `44f620c`

The 10 December 2026 UTC qualification used `upgrade811-pilot-44f620c.tar.gz`, published from `44f620cdb06e4968515eb3419379cbe82e80fec2`. The archive and its SHA-256 sidecar are in the pilot worktree’s `artifacts/` directory. Run the following commands from that directory to verify and extract the tested package. The operator procedure and settings example are inside `upgrade811-pilot-44f620c/`. [Pilot eligibility and procedure](UPGRADE-8.1.1.md)

```sh
sha256sum --check upgrade811-pilot-44f620c.tar.gz.sha256
tar -xzf upgrade811-pilot-44f620c.tar.gz
```

| Qualified file | SHA-256 |
| --- | --- |
| `upgrade811-pilot-44f620c.tar.gz` | `0c07d99660d6a39810109228b43daf0a279235151ffe948b4db2cfe3922d7218` |
| `EdFi.DmsConfigurationService.Upgrade811.dll` | `918b086b3589942fb8cddec33703177775c0645a7d3f54fbfb04dbe2bcb21359` |
| `package-inventory.json` | `92a0089f87438d2e0c5dc892679c574739884da4689d01600390df8033579561` |
| `UPGRADE-8.1.1.md` | `a19f94810fcaafbf37fd599434e6ac3875dbb6c563e1ab5d0ff8fe74533a1efd` |
| `EdFi.DmsConfigurationService.Backend.Postgresql.dll` | `fe5561255ef030c820092f3b9698e17308855a4e814e82bd5f4f988976cac4ba` |
| `EdFi.DmsConfigurationService.Backend.Mssql.dll` | `6bc8e09ddd3a7e6487cede0ee2c9528511b86f122fa168dad4aefaaad6b07d87` |

### Release inputs and package verification

The source API, CMS, SchemaTools and DocumentCacheAdmin came from 8.1.0 (`59937bba526a39526649b0071ceb3342ab359387`). The source cache admin package digest was `b500a93f143106920edddc4dee856e5f94349a9532da85885f70661fe6a68612`. The target API and SchemaTools were `8.1.1-alpha.0.52` (`583a09b9c93ef353fff0f342e9323c2845bbe5b8`). Target CMS was `8.1.1-alpha.0.43` (`5d6481323551fb992c73cfc4206e6a5639edb0e3`). The source and target package hashes, both SchemaTools DLLs and all seven ApiSchema 1.0.335 packages and schema payloads matched the release inventories. [DMS package and engine digests](../src/config/clis/EdFi.DmsConfigurationService.Upgrade811/ReleaseData/Dms/references.json) · [CMS package and deployer digests](../src/config/clis/EdFi.DmsConfigurationService.Upgrade811/ReleaseData/Cms/inventory.json)

The CMS solution built in Release with .NET SDK 10.0.102 and zero warnings or errors. `Verify-PilotPackage.ps1` verified the clean publish against both pinned target packages, including the two CMS release deployers and their 45 PostgreSQL and 43 SQL Server scripts. It also verified the embedded SQL Server cache query, index inventories and CDC worker manifest. The sidecar check passed. All 84 files in a fresh extraction matched the publish byte-for-byte and all 65 DLLs matched `package-inventory.json`. Every rehearsal invoked the extracted utility with .NET and ASP.NET Core 10.0.2. [Package verification script](../src/config/clis/EdFi.DmsConfigurationService.Upgrade811.Tests.Integration/Fixtures/Verify-PilotPackage.ps1)

The disposable engines used PostgreSQL 18.6 (Alpine, x86-64, image digest `sha256:9ba53c7d41ea093baf5c1ba635ba5434c4f979880527d49bb7d9237d3193085b`) and SQL Server 2025 RTM-CU11 (17.0.5065.9, x64, image digest `sha256:05644dad1266ca3d445d1e8f6d2ebb9a6a03df9a39376e0f7b48917356dca9d9`). The independent references used the DMS-1633 school-year bootstrap from `32b36e037227cf1927585ca9039c7142f286c8c2`, script SHA-256 `29862d6dfdf33e03e9114b017f56f3304b6936e94746e55e032f3e7ad1865994`. [DMS-1633 bootstrap](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/blob/32b36e037227cf1927585ca9039c7142f286c8c2/eng/docker-compose/load-dms-seed-data.ps1)

### Populated upgrades and recovery

All four populated 8.1.0 pairs passed with the extracted `upgrade811-pilot-44f620c.tar.gz`. Each pair had its own independently provisioned target CMS and primary. The DMS-1633 bootstrap created 60 reference years (1991–2050) through the target API with the reference cache disabled. [Source fixture](../src/config/clis/EdFi.DmsConfigurationService.Upgrade811.Tests.Integration/Fixtures/populated/README.md) · [Rehearsal and interruption procedures](../src/config/clis/EdFi.DmsConfigurationService.Upgrade811.Tests.Integration/Fixtures/populated/REHEARSAL.md)

| Populated schema set | Engine | Interruption before retry | Obsolete / new indexes | Indexes / triggers matched to fresh target |
| --- | --- | --- | ---: | ---: |
| `ds-5.2-tpdm-sample-homograph` | PostgreSQL 18.6 | CMS stopped after the name-key 0039 script | 44 / 47 | 3,307 / 1,450 |
| `ds-5.2-tpdm-sample-homograph` | SQL Server 17.0.5065.9 | Cache conversion session interrupted during the original-row copy | 44 / 47 | 3,308 / 623 |
| `ds-6.1-sample-homograph` | PostgreSQL 18.6 | Primary rolled back at target index 65 of 66 | 63 / 66 | 3,967 / 1,660 |
| `ds-6.1-sample-homograph` | SQL Server 17.0.5065.9 | Primary rolled back at target index 65 of 66 | 63 / 66 | 3,968 / 719 |

**Read-only preflight.** Each initial dry-run reported five pending CMS scripts, the source indexes and 12 missing years (2038–2040 and 2042–2050). SQL Server also reported a pending native JSON conversion and confirmed that CDC was disabled. All four source snapshots matched after dry-run, including the CMS journal, registrations and assignments, index definitions, document rows, empty projection queues and the exact cache text and ETag bytes.

**Recovery.** In the PostgreSQL rehearsal with the 5.2 schema set, the deployer stopped at the locked projection-claim 0039 script. Only the name-key 0039 script had joined the journal (entry 41). After releasing the lock, preflight listed the four remaining scripts and all primary work. In the SQL Server rehearsal with the same set, the CMS completed before the test interrupted the session blocked copying `dms.DocumentCache`. On both 6.1 primaries, the test trigger rejected the penultimate index only after all 13 years in the extension range and 12 projection-work rows were visible inside the transaction. On SQL Server it also required the v2 marker. Both apply runs named the failed index on `sample.StudentDirectoryExtensionAddressTerm` and reported the stop before commit.

A separate connection verified each primary’s original documents, two school years, empty projection queue, indexes and seven cache rows after interruption. Both SQL Server databases retained the original `nvarchar(max)` column and had no v2 marker. Whole-selection dry-run identified the committed CMS work and all pending primary work on each pair. Retry reached 45 journal entries on PostgreSQL and 43 on SQL Server.

**Data, catalogs and restart.** Each retry inserted exactly the 12 missing years as non-current, preserved the custom current 2041 row and earlier gaps, and matched the added descriptions to the independently seeded reference. Only the 12 new documents entered the projection queue. All 28 source cache rows retained their semantic JSON values and exact ETag bytes. PostgreSQL retained `jsonb`. SQL Server reached native `json` with the trusted object check and v2 marker. The next dry-run and apply classified both databases as target in every case. Comparing snapshots across the second apply found identical relational, queue and cache state.

The explicit fresh-catalog comparison passed for each pair, including 398 resource keys for 5.2 and 488 for 6.1. After restart, all 19 documents on each upgraded primary projected at their canonical versions. The original client replayed the saved delete and key change, read the 2050 school year by UUID, created a Session referencing it (HTTP 201) and read the Session back. A new class-period write also appeared in a later Change Query window.

**Integration suite.** All 458 regular Upgrade811 integration tests passed in Release. The four explicit fresh-catalog comparisons and the explicit PostgreSQL maintenance-CONNECT case also passed. An earlier run with SQL Server Agent enabled stopped after a CDC capture job kept the fixture database open during teardown (SQL Server error 3702). The successful run used a fresh SQL Server instance with the repository’s default Agent setting.

## Historical school-year archive from `4407094`

### Historical operator handoff

The `upgrade811-pilot-school-years.tar.gz` package was qualified for the offline upgrade from 8.1.0, including the DMS-1633 Ed-Fi school-year migration (2038–2050). The utility was published from `4407094999340f8b17fb99d37367b807d9904da8`. This build inspects DMS indexes when cache inspection reports a blocker, limits SQL Server cache row retries to native JSON conversion errors and blocks obsolete index drops when a referencing module is unreadable. The packaged runbook includes the updated CMS target message.

| Delivery artifact | SHA-256 |
| --- | --- |
| `upgrade811-pilot-school-years.tar.gz` | `a7b36671d13434329c6c31feec59d2b40fa994f27a480158c2036a4a47b766ee` |
| `EdFi.DmsConfigurationService.Upgrade811.dll` | `4391db0cf73818d30189c3ca214b503d533951700d30e24ceff243c8499e7281` |
| `UPGRADE-8.1.1.md` (packaged operator runbook) | `5ab6bf354796aef7953cea948ae5f609e97ce99ef675c57c785a98957fce1ac5` |
| `EdFi.DmsConfigurationService.Backend.Postgresql.dll` | `81911f96ff58a1e214dcf1823d3a036f665235c54231a52537753786e61b7d12` |
| `EdFi.DmsConfigurationService.Backend.Mssql.dll` | `263e9b1f79d7d475819a05b8347bc6b135d8034c0b1abf87184a9faf9a7dc1eb` |

Qualification ran the DLL extracted from `upgrade811-pilot-school-years.tar.gz`. All 197 extracted files (including 170 assemblies listed in `package-inventory.json`) matched the published directory byte-for-byte, and `Fixtures/Verify-PilotPackage.ps1` passed before archiving.

This archive and its companion checksum (`upgrade811-pilot-school-years.tar.gz.sha256`) are retained in `artifacts/` in the pilot worktree. The verification commands below refer to this historical build. Qualification built with SDK 10.0.102 and ran with both runtimes at 10.0.2.

```sh
sha256sum --check upgrade811-pilot-school-years.tar.gz.sha256
tar -xzf upgrade811-pilot-school-years.tar.gz
dotnet --list-runtimes
```

Start with `upgrade811-pilot-school-years/UPGRADE-8.1.1.md` and rehearse on your own test copies. The archive includes `settings.example.json`, the DLL and embedded-script digests in `package-inventory.json`, and the CMS and DMS release inventories under `ReleaseData/`. Include `Options=-c quote_all_identifiers=off` on PostgreSQL upgrade connections as documented in the runbook. The two SQL Server fixtures had CDC disabled; for an established feed, follow the publication hold and worker qualification instructions in the runbook. [Operator runbook](UPGRADE-8.1.1.md)

### Release inputs and DMS-1633 seed reference

The API, SchemaTools, CMS and DocumentCacheAdmin source packages were 8.1.0 at `59937bba526a39526649b0071ceb3342ab359387`. The source and target packages, SchemaTools DLLs and all seven ApiSchema `1.0.335` packages and payloads matched the release inventories. The published CMS providers matched the release SQL content for all 45 PostgreSQL scripts and all 43 SQL Server scripts. [DMS build and engine digests](../src/config/clis/EdFi.DmsConfigurationService.Upgrade811/ReleaseData/Dms/references.json) · [CMS package and script digests](../src/config/clis/EdFi.DmsConfigurationService.Upgrade811/ReleaseData/Cms/inventory.json)

| Release input | Version / revision | SHA-256 |
| --- | --- | --- |
| `EdFi.Api` (target) | `8.1.1-alpha.0.52` (`583a09b9c93ef353fff0f342e9323c2845bbe5b8`) | `f7d001ab5c3ab0f30de5c010d0fd99f5dc11370be878017ffc87cd3fc5983e0b` |
| `EdFi.Api.SchemaTools` (target) | `8.1.1-alpha.0.52` (`583a09b9c93ef353fff0f342e9323c2845bbe5b8`) | `bb7b2b052c689464ad070f9901048e3198bd03d202ec132995fbe0830ed1e793` |
| `EdFi.Api.ConfigurationService` (target) | `8.1.1-alpha.0.43` (`5d6481323551fb992c73cfc4206e6a5639edb0e3`) | `74473c26566e7d6b80896d76f321f018315d9e3341c5f6f346974bf74306d4d6` |
| DMS-1633 `load-dms-seed-data.ps1` | `origin/DMS-1633` (`32b36e037227cf1927585ca9039c7142f286c8c2`, script commit `334811430`) | `29862d6dfdf33e03e9114b017f56f3304b6936e94746e55e032f3e7ad1865994` |

Engine builds used for all four qualification runs:

- **PostgreSQL:** `PostgreSQL 18.6 on x86_64-pc-linux-musl, compiled by gcc (Alpine 15.2.0) 15.2.0, 64-bit` (`postgres@sha256:9ba53c7d41ea093baf5c1ba635ba5434c4f979880527d49bb7d9237d3193085b`)
- **SQL Server:** `Microsoft SQL Server 2025 (RTM-CU11) (KB5129223) - 17.0.5065.9 (X64)` (`mcr.microsoft.com/mssql/server@sha256:05644dad1266ca3d445d1e8f6d2ebb9a6a03df9a39376e0f7b48917356dca9d9`)

Because SchemaTools provisioning creates an empty `edfi.SchoolYearType` table, each independently provisioned fresh `8.1.1-alpha.0.52` reference primary was registered in its fresh `8.1.1-alpha.0.43` reference CMS and seeded over the target API with DMS-1633 `Invoke-SchoolYearTypeRestPrecondition` (creating all 60 years `1991`–`2050` while keeping the reference primary's document cache disabled and empty).

### Populated upgrade results for the republished archive

The republished archive was tested on 10 December 2026 UTC. Each case started with a new 8.1.0 CMS and primary. The fixture activated the empty cache, seeded three descriptors including `TermDescriptor`, school years `2022` and custom current `2041`, a school and two class periods. It renamed one class period, deleted the other and waited for the projector to catch up before stopping the services. [Source fixture](../src/config/clis/EdFi.DmsConfigurationService.Upgrade811.Tests.Integration/Fixtures/populated/README.md) · [Rehearsal procedure](../src/config/clis/EdFi.DmsConfigurationService.Upgrade811.Tests.Integration/Fixtures/populated/REHEARSAL.md)

| Settings schema set | Engine build | Missing school years added | Obsolete / target indexes | Indexes / triggers compared with fresh target | Cache verified | Outcome |
| --- | --- | ---: | --- | ---: | --- | --- |
| `ds-5.2-tpdm-sample-homograph` | PostgreSQL 18.6 | 12 (`2038`–`2040`, `2042`–`2050`) | 44 / 47 | 3,307 / 1,450 | jsonb | Passed |
| `ds-5.2-tpdm-sample-homograph` | SQL Server 17.0.5065.9 | 12 (`2038`–`2040`, `2042`–`2050`) | 44 / 47 | 3,308 / 623 | Native JSON v2 | Passed |
| `ds-6.1-sample-homograph` | PostgreSQL 18.6 | 12 (`2038`–`2040`, `2042`–`2050`) | 63 / 66 | 3,967 / 1,660 | jsonb | Passed |
| `ds-6.1-sample-homograph` | SQL Server 17.0.5065.9 | 12 (`2038`–`2040`, `2042`–`2050`) | 63 / 66 | 3,968 / 719 | Native JSON v2 | Passed |

- **Offline upgrade.** The source snapshots matched before and after dry-run. On each pair, apply ran the five pending CMS scripts, replaced the indexes listed above and inserted the 12 missing years as non-current with null `CreatedByOwnershipTokenId`. Both SQL Server caches converted to native `json` with the trusted object check and the `v2` marker.
- **Data and idempotency.** `capture-upgraded` matched the new years and their descriptions to the independent DMS-1633 reference. It verified the original 2022 and current 2041 rows, earlier gaps, document identities, versions, timestamps, references, and CMS registrations and client assignments. All seven source cache rows per pair retained their JSON values and exact ETag bytes. Only the 12 new documents were queued for projection. The next dry-run and apply both reported only `[Target]`, and `compare-upgraded` found identical relational, queue and cache snapshots.
- **Fresh catalogs.** The explicit `It_matches_the_fresh_target_catalogs` test passed once per pair (4/4). It compared the migrated CMS and primary with independently provisioned databases, including the SchemaTools manifests, shipped index definitions and usability, enabled triggers and 398 resource keys for 5.2 or 488 for 6.1.
- **Restarted API.** On the upgraded pair, the target projector caught up on all 19 documents. The original client replayed the saved Change Query delete and key change, read the new 2050 school year by UUID, created a Session referencing 2050 (HTTP 201) and read it back. It also created and read a class period in a new change window.
- **Build and integration tests.** The CMS solution built in Release with 0 warnings and 0 errors. All 414 regular `EdFi.DmsConfigurationService.Upgrade811.Tests.Integration` tests passed (0 failed, 0 skipped), including 14 new cases covering index inspection, SQL Server dependencies and cache reads. The four explicit catalog comparisons above ran separately.

### Historical recovery results for the first school-year package

The first school-year qualification run exercised the interruptions below with `upgrade811-pilot-school-years.tar.gz` (SHA-256 `462161c69a2bf3ffa5c1fef0f60517a08ecda5bfb329b3f3da1668aff0e950e2`, utility DLL SHA-256 `9d444abdd132710bf7b55900d8a0e19be31986a6bfb614bb19cbf8a6b10ff33f`). That package passed all four populated rehearsals and 400 regular integration tests.

- **PostgreSQL 5.2 CMS 0039 boundary:** Locking `dmscs."ResourceClaim"` in `SHARE` mode stopped the deployer after `0039_Add_DataStore_NameComparisonKey.sql` was journaled at entry 41. `verify-rollback` confirmed the primary was untouched (original 7 documents, 2 school years, empty projection queue, source indexes and exact source cache text/ETags). Whole-selection `dry-run` listed the remaining four CMS scripts, pending indexes and 12 missing school years. Retry completed to 45 CMS journal entries and target primary state.
- **PostgreSQL 6.1 and SQL Server 6.1 combined rollback after school-year inserts:** On both engines, a test DDL trigger rejected the 65th of 66 target index creations (`sample.StudentDirectoryExtensionAddressTerm.IX_StudentDirectoryExtensionAddressTerm_StudentDirec_aa69fcf2ce` on PostgreSQL; `sample.StudentDirectoryExtensionAddressTerm.IX_StudentDirectoryExtensionAddressTerm_StudentDirectory_DocumentId_BaseCollectionItemId` on SQL Server) only after verifying inside the uncommitted transaction that all 13 extension-range school years (`2038`–`2050`) and 12 `dms.DocumentProjectionWork` entries (plus `dms.MssqlPhysicalSchema` `(1, 'v2')` on SQL Server) were already present. Apply named the failed index, reported `before commit` and reported the CMS complete. After removing the test trigger, a separate connection (`verify-rollback` and catalog checks) confirmed complete rollback of all 12 new documents, 12 new school-year rows, 12 projection-work entries, all 63 obsolete source indexes and all 7 original cache rows (including SQL Server's legacy `nvarchar` column and absent `v2` marker). Whole-selection `dry-run` reported CMS at `[Target]` and the full primary migration pending; retry, target-only rerun, fresh-target comparison and restarted API replay passed on both engines.

---

## Historical pilot qualification (alpha.0.52 package, predating school-year migration)

The following record is retained as historical evidence for the earlier `upgrade811-pilot.tar.gz` package, which predates the DMS-1633 offline school-year migration.

### Historical handoff

The earlier package was `upgrade811-pilot.tar.gz` with archive SHA-256 `3fb6fc60209fc54647e38f831366e72bee75440944431d2d0a749d5e41bf0107` and published `EdFi.DmsConfigurationService.Upgrade811.dll` SHA-256 `fe87d0b5bffd0e9b79f0cd6d51e680387bde137a72b1d5eb3a46c954ed989f75`. Qualification ran the DLL extracted from that archive (196 extracted files matching the published directory) with .NET 10.0.2 and ASP.NET Core 10.0.2.

### Historical release inputs

The API, SchemaTools and CMS source packages were 8.1.0 at `59937bba526a39526649b0071ceb3342ab359387`. The API, SchemaTools and CMS packages for both ends of the upgrade matched the release inventory digests. The published CMS providers matched the release SQL content for all 45 PostgreSQL scripts and all 43 SQL Server scripts. [DMS build and engine digests](../src/config/clis/EdFi.DmsConfigurationService.Upgrade811/ReleaseData/Dms/references.json) · [CMS package and script digests](../src/config/clis/EdFi.DmsConfigurationService.Upgrade811/ReleaseData/Cms/inventory.json)

| Target package | Version | NuGet SHA-256 |
| --- | --- | --- |
| EdFi.Api | 8.1.1-alpha.0.52 | `f7d001ab5c3ab0f30de5c010d0fd99f5dc11370be878017ffc87cd3fc5983e0b` |
| EdFi.Api.SchemaTools | 8.1.1-alpha.0.52 | `bb7b2b052c689464ad070f9901048e3198bd03d202ec132995fbe0830ed1e793` |
| EdFi.Api.ConfigurationService | 8.1.1-alpha.0.43 | `74473c26566e7d6b80896d76f321f018315d9e3341c5f6f346974bf74306d4d6` |

The API and SchemaTools target commit was `583a09b9c93ef353fff0f342e9323c2845bbe5b8`. The CMS target commit was `5d6481323551fb992c73cfc4206e6a5639edb0e3`. The 5.2.0 set included TPDM 1.1.0, Sample 1.0.0 and Homograph 1.0.0. The 6.1.0 set included Sample 1.0.0 and Homograph 1.0.0. All seven ApiSchema packages and their staged schema payloads matched build 1.0.335.

### Historical populated upgrade results

The earlier qualification ran on 9 December 2026 UTC. Each case started with a new 8.1.0 CMS and primary. The source API populated the primary after empty-cache activation, and the projector caught up before shutdown. Each offline comparison used a separate, empty alpha.0.52 primary for its exact set and engine and a fresh alpha.0.43 CMS for its engine. [Source fixture](../src/config/clis/EdFi.DmsConfigurationService.Upgrade811.Tests.Integration/Fixtures/populated/README.md) · [Rehearsal procedure](../src/config/clis/EdFi.DmsConfigurationService.Upgrade811.Tests.Integration/Fixtures/populated/REHEARSAL.md)

| Settings schema set | Engine build | Obsolete indexes removed | Target indexes created | Indexes / triggers compared with fresh target | Cache verified | Outcome |
| --- | --- | ---: | ---: | ---: | --- | --- |
| `ds-5.2-tpdm-sample-homograph` | PostgreSQL 18.6 | 44 | 47 | 3,307 / 1,450 | jsonb | Passed |
| `ds-5.2-tpdm-sample-homograph` | SQL Server 17.0.5065.9 | 44 | 47 | 3,308 / 623 | Native JSON v2 | Passed |
| `ds-6.1-sample-homograph` | PostgreSQL 18.6 | 63 | 66 | 3,967 / 1,660 | jsonb | Passed |
| `ds-6.1-sample-homograph` | SQL Server 17.0.5065.9 | 63 | 66 | 3,968 / 719 | Native JSON v2 | Passed |

On all four pairs, the published dry-run reported pending CMS and primary work. Apply completed with five new CMS journal entries. The subsequent dry-run and second apply reported only target databases. The comparisons checked all shipped index keys and includes, index usability, trigger state, and the absence of each obsolete index. The SchemaTools manifests and release-owned seeds matched the fresh targets, including all 398 resource keys for 5.2 and 488 for 6.1. Both SQL Server primaries had the trusted object check and the v2 marker.

All 24 source cache rows retained their DocumentIds, UUIDs, versions, JSON values and exact ETag bytes. Each pair also retained resource references and timestamps, CMS registrations, clients, assignments and encrypted connection values, and the school-year gap, custom description and current flag. After restart, the original client read the surviving resources and reproduced exactly one delete and one key change in its saved window. On each primary it created a new class period, read it by UUID and found it in a later change window. The target projector reported the original physical datastore fingerprint.

On SQL Server 6.1 the first API replay stopped before its test write because the restarted projector still reported an unresolved target. Once the projector returned the saved source fingerprint, the replay and write passed against the same upgraded databases.

The Release run of `EdFi.DmsConfigurationService.Upgrade811.Tests.Integration` passed all 345 regular tests against the disposable database engines. The explicit fresh-target comparison ran separately for each of the four populated pairs and passed four times.

### Historical recovery results

- On PostgreSQL 5.2 a lock on the CMS claim table stopped the deployer after the name-key 0039 script was journaled at entry 41. The primary retained its source indexes and cache. The next whole-selection dry-run listed the remaining four CMS scripts and the pending primary. Retry completed and the CMS journal reached 45 entries.
- On each 6.1 primary a test DDL trigger rejected the 65th of the 66 target index creations. Apply named the failed index and reported the CMS complete. After rollback, all 63 obsolete indexes retained their original keys, the target indexes were absent and the six cache rows matched their original text and ETag bytes. SQL Server also retained its legacy `nvarchar` column. With the test trigger removed, whole-selection dry-run reported the CMS at target and the complete primary migration pending. Retry, target-only rerun, fresh catalog comparison and authenticated API replay passed on each engine.
