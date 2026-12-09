# Ed-Fi API 8.1.1 pilot upgrade qualification

## Operator handoff

Use `upgrade811-pilot.tar.gz` for the offline upgrade from 8.1.0. The archive SHA-256 is `3fb6fc60209fc54647e38f831366e72bee75440944431d2d0a749d5e41bf0107`. The published `EdFi.DmsConfigurationService.Upgrade811.dll` SHA-256 is `fe87d0b5bffd0e9b79f0cd6d51e680387bde137a72b1d5eb3a46c954ed989f75`. Qualification ran the DLL extracted from this archive. All 196 extracted files matched the published directory.

The archive and its companion checksum are in `artifacts/` in the pilot worktree. From the delivery directory, verify the checksum, extract the archive and check for the .NET 10 and ASP.NET Core 10 runtimes. The qualification host used both runtimes at 10.0.2.

```sh
sha256sum --check upgrade811-pilot.tar.gz.sha256
tar -xzf upgrade811-pilot.tar.gz
dotnet --list-runtimes
```

Start with `upgrade811-pilot/UPGRADE-8.1.1.md` and rehearse on your own test copies. The archive includes `settings.example.json`, the DLL and embedded-script digests in `package-inventory.json`, and the CMS and DMS release inventories under `ReleaseData/`. The two SQL Server fixtures had CDC disabled. For an established feed, follow the publication hold and worker qualification instructions in the runbook. [Operator runbook](UPGRADE-8.1.1.md)

## Release inputs

The API, SchemaTools and CMS source packages were 8.1.0 at `59937bba526a39526649b0071ceb3342ab359387`. The API, SchemaTools and CMS packages for both ends of the upgrade matched the release inventory digests. The published CMS providers matched the release SQL content for all 45 PostgreSQL scripts and all 43 SQL Server scripts. [DMS build and engine digests](../src/config/clis/EdFi.DmsConfigurationService.Upgrade811/ReleaseData/Dms/references.json) · [CMS package and script digests](../src/config/clis/EdFi.DmsConfigurationService.Upgrade811/ReleaseData/Cms/inventory.json)

| Target package | Version | NuGet SHA-256 |
| --- | --- | --- |
| EdFi.Api | 8.1.1-alpha.0.52 | `f7d001ab5c3ab0f30de5c010d0fd99f5dc11370be878017ffc87cd3fc5983e0b` |
| EdFi.Api.SchemaTools | 8.1.1-alpha.0.52 | `bb7b2b052c689464ad070f9901048e3198bd03d202ec132995fbe0830ed1e793` |
| EdFi.Api.ConfigurationService | 8.1.1-alpha.0.43 | `74473c26566e7d6b80896d76f321f018315d9e3341c5f6f346974bf74306d4d6` |

The API and SchemaTools target commit was `583a09b9c93ef353fff0f342e9323c2845bbe5b8`. The CMS target commit was `5d6481323551fb992c73cfc4206e6a5639edb0e3`. The 5.2.0 set included TPDM 1.1.0, Sample 1.0.0 and Homograph 1.0.0. The 6.1.0 set included Sample 1.0.0 and Homograph 1.0.0. All seven ApiSchema packages and their staged schema payloads matched build 1.0.335.

## Populated upgrade results

The qualification ran on 9 December 2026 UTC. Each case started with a new 8.1.0 CMS and primary. The source API populated the primary after empty-cache activation, and the projector caught up before shutdown. Each offline comparison used a separate, empty alpha.0.52 primary for its exact set and engine and a fresh alpha.0.43 CMS for its engine. [Source fixture](../src/config/clis/EdFi.DmsConfigurationService.Upgrade811.Tests.Integration/Fixtures/populated/README.md) · [Rehearsal procedure](../src/config/clis/EdFi.DmsConfigurationService.Upgrade811.Tests.Integration/Fixtures/populated/REHEARSAL.md)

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

## Recovery results

- On PostgreSQL 5.2 a lock on the CMS claim table stopped the deployer after the name-key 0039 script was journaled at entry 41. The primary retained its source indexes and cache. The next whole-selection dry-run listed the remaining four CMS scripts and the pending primary. Retry completed and the CMS journal reached 45 entries.
- On each 6.1 primary a test DDL trigger rejected the 65th of the 66 target index creations. Apply named the failed index and reported the CMS complete. After rollback, all 63 obsolete indexes retained their original keys, the target indexes were absent and the six cache rows matched their original text and ETag bytes. SQL Server also retained its legacy `nvarchar` column. With the test trigger removed, whole-selection dry-run reported the CMS at target and the complete primary migration pending. Retry, target-only rerun, fresh catalog comparison and authenticated API replay passed on each engine.
