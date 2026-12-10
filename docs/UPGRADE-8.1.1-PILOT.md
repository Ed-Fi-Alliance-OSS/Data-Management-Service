# Ed-Fi API 8.1.1 pilot upgrade qualification

## Revised school-year upgrade package (current pilot delivery)

### Operator handoff

Use `upgrade811-pilot-school-years.tar.gz` for the offline upgrade from 8.1.0, including the DMS-1633 offline Ed-Fi school-year migration (2038–2050), SQL Server cache conversion prerequisites, CMS foreign-key prerequisites, and PostgreSQL session option guidance.

| Delivery artifact | SHA-256 |
| --- | --- |
| `upgrade811-pilot-school-years.tar.gz` | `462161c69a2bf3ffa5c1fef0f60517a08ecda5bfb329b3f3da1668aff0e950e2` |
| `EdFi.DmsConfigurationService.Upgrade811.dll` | `9d444abdd132710bf7b55900d8a0e19be31986a6bfb614bb19cbf8a6b10ff33f` |
| `UPGRADE-8.1.1.md` (packaged operator runbook) | `8264d6dc358d167d7521a8cc1c3e103217bf8c4369a1ef4f2ca2b466bab7897b` |
| `EdFi.DmsConfigurationService.Backend.Postgresql.dll` | `35155a794f94492278efbf78b967f89bfcd312215a494b2d38714a6db944f180` |
| `EdFi.DmsConfigurationService.Backend.Mssql.dll` | `eca12407005e5b7307d1288cdf6bd62fa6754b2b8ac0679514ee080a9fd631ab` |

Qualification ran the DLL extracted from `upgrade811-pilot-school-years.tar.gz`. All 197 extracted files (including 170 assemblies listed in `package-inventory.json`) matched the published directory byte-for-byte, and `Fixtures/Verify-PilotPackage.ps1` passed before archiving.

The archive and its companion checksum (`upgrade811-pilot-school-years.tar.gz.sha256`) are in `artifacts/` in the pilot worktree. From the delivery directory, verify the checksum, extract the archive and check for the .NET 10 and ASP.NET Core 10 runtimes. Qualification built with SDK 10.0.102 and ran with both runtimes at 10.0.2.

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

### Populated upgrade results

The revised qualification ran on 10 December 2026 UTC. Each case started with a new 8.1.0 CMS and primary, activated the empty cache, seeded three descriptors (including `TermDescriptor`), school years `2022` and custom current `2041` (leaving gaps before 2038 and 2050 absent), a school and two class periods (one renamed, one deleted), and waited for projector catch-up before quiescing. [Source fixture](../src/config/clis/EdFi.DmsConfigurationService.Upgrade811.Tests.Integration/Fixtures/populated/README.md) · [Rehearsal procedure](../src/config/clis/EdFi.DmsConfigurationService.Upgrade811.Tests.Integration/Fixtures/populated/REHEARSAL.md)

| Settings schema set | Engine build | Missing school years added | Obsolete / target indexes | Indexes / triggers compared with fresh target | Cache verified | Outcome |
| --- | --- | ---: | --- | ---: | --- | --- |
| `ds-5.2-tpdm-sample-homograph` | PostgreSQL 18.6 | 12 (`2038`–`2040`, `2042`–`2050`) | 44 / 47 | 3,307 / 1,450 | jsonb | Passed |
| `ds-5.2-tpdm-sample-homograph` | SQL Server 17.0.5065.9 | 12 (`2038`–`2040`, `2042`–`2050`) | 44 / 47 | 3,308 / 623 | Native JSON v2 | Passed |
| `ds-6.1-sample-homograph` | PostgreSQL 18.6 | 12 (`2038`–`2040`, `2042`–`2050`) | 63 / 66 | 3,967 / 1,660 | jsonb | Passed |
| `ds-6.1-sample-homograph` | SQL Server 17.0.5065.9 | 12 (`2038`–`2040`, `2042`–`2050`) | 63 / 66 | 3,968 / 719 | Native JSON v2 | Passed |

- **Preflight and offline apply:** On all four pairs, `dry-run` reported pending CMS scripts, pending indexes, the exact 12 missing Ed-Fi school years (`2038, 2039, 2040, 2042, 2043, 2044, 2045, 2046, 2047, 2048, 2049, 2050`) and (on SQL Server) pending v1-to-native cache conversion, with zero writes verified afterward. First `apply` completed five CMS scripts, migrated indexes, converted SQL Server caches to native `json` with the trusted object check and `v2` marker, and inserted exactly the 12 missing school years as non-current (`currentSchoolYear = false`) with null `CreatedByOwnershipTokenId`.
- **Preservation, DMS-1633 seed match and idempotency:** Offline `capture-upgraded` confirmed on all four pairs that the `2022` row, earlier gaps, custom current `2041` row, all 28 original source cache rows (7 per pair: DocumentIds, UUIDs, versions, semantic JSON and exact ETag bytes), resource references, timestamps, CMS registrations, clients, assignments and encrypted connection values were preserved unchanged; all 12 added year numbers and descriptions matched the independently seeded DMS-1633 reference targets; and `dms.DocumentProjectionWork` held exactly the 12 newly inserted documents at their canonical versions. Target-only `dry-run` and second `apply` reported only `[Target]` with zero missing school years, and `compare-upgraded` verified relational rows, projection queue entries (including enqueue timestamps) and cached JSON/ETag bytes were identical to the post-first-apply snapshot.
- **Fresh-target catalog and distinct-database comparison:** `Given_a_populated_rehearsal_and_its_fresh_target.It_matches_the_fresh_target_catalogs` passed 4/4 times, confirming four distinct physical databases and distinct `dms.DataStoreIdentity` fingerprints per pair (while allowing the fresh reference CMS registration required for API seeding), matching SchemaTools manifests, all 398 resource keys for 5.2 and 488 for 6.1, shipped index keys/includes/usability and trigger enabled states.
- **Restart, projector catch-up, Session 2050 and Change Query replay:** After restarting `8.1.1-alpha.0.43` CMS and `8.1.1-alpha.0.52` Ed-Fi API on the same upgraded databases, the projector resolved the saved physical datastore fingerprint and caught up with an empty queue, projecting all 19 canonical documents per pair (7 original + 12 new school years) at their canonical versions. The original authorized client replayed its saved bounded Change Query delete and key-change window, read the newly added `2050` `SchoolYearType` (`2049-2050`, `currentSchoolYear = false`) via query and by UUID, created a `Session` referencing the fixture school, `TermDescriptor` and `schoolYearTypeReference.schoolYear = 2050` (HTTP 201) and read it back by UUID, and created/read a new `ClassPeriod` in a subsequent change window.
- **Automated integration suite:** The Release build of `src/config/EdFi.DmsConfigurationService.sln` passed with 0 warnings and 0 errors. `EdFi.DmsConfigurationService.Upgrade811.Tests.Integration` passed 400/400 regular Release tests (0 failed, 0 skipped), including the four new distinct-database checks in `PopulatedRehearsalTests`, in addition to the 4/4 explicit fresh-target catalog comparison runs.

### Recovery results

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
