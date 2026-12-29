---
jira: DMS-1357
jira_url: https://edfi.atlassian.net/browse/DMS-1357
---

# DMS-1357 Feasibility Pilot, 2026-12-28

## Executive Summary

**The full benchmark for the five tracked PrimaryAssociation (PA) indexes is deferred until a design review resolves two problems.** A pilot at full data size found them. It produced no gate result, and no index is selected or rejected.

1. **PostgreSQL reads may not finish.** The pilot cancelled seven executions of five distinct district `/deletes` statements after about 240 seconds. All five were cancelled on the baseline, which has none of the new indexes, so a comparison may have no baseline time. The harness limit is 600 seconds. No statement was observed to reach it.
2. **Inserts may cost too much.** Bulk tombstone inserts into the one table tried took about three times as long with the PA index on both providers. The ceilings are 1.85 on PostgreSQL and 2.00 on SQL Server. A confirmed failure would block the PA category whatever the reads show, and DMS-1358 does not address insert cost.

The review needs to decide whether insert cost is tested on all configurations before any long read, and how the evaluation treats a required statement whose baseline cannot finish. [Decision needed](#decision-needed) has the details.

## Status of Phase 1

| Part | Status |
| --- | --- |
| Harness, pinned baseline and overlay, gates, packaging, offline verification | Done |
| Mandatory matrix on PostgreSQL and SQL Server 160 and 170, evidence package, PA disposition | Deferred |
| Index emission and verification of the generated DDL | Depends on the disposition |
| `DeriveIndexInventoryPass` move, pass-order tests, `key-unification.md` update | Open, required whatever the disposition |

Product code, the DDL that DMS generates and the golden files are unchanged. The PA index DDL exists only as a benchmark overlay in the harness.

DMS-1404 superseded the shared-descriptor category, so it was not a candidate. Its shipped index was in both variants.

## What Was Run

| | PostgreSQL | SQL Server |
| --- | --- | --- |
| Version | 18.6, arm64 image | 2025 (17.0.5005.3), amd64 image under emulation |
| Compatibility level | n/a | 170 (level 160 has had small smoke runs only) |
| Container memory | 5 GB | 7 GB, `MSSQL_MEMORY_LIMIT_MB=5120` |
| Changed settings | `shared_buffers=2GB`, `effective_cache_size=4GB`, `max_wal_size=8GB`, `max_locks_per_transaction=256` | none |
| Image digest | `sha256:77f585114c32…` | `sha256:2b5b58162112…` |
| Statement limit | 240 s, set for the pilot | 600 s, the harness limit |

- **Host.** Apple M5 Max with 18 cores and 64 GB. Docker had 18 CPUs and about 16 GB. The providers ran one after the other. Because of the emulation, SQL Server times cannot be compared with PostgreSQL times.
- **Data.** Seven tracked tables of 10 million rows each, for six resources and the shared descriptors, generated with seed 1357. The district claim resolves to 78,122 students, 78,122 staff and 159,366 contacts.
- **Variants.** The baseline is the current DDL, including the shipped `IX_Descriptor_ResourceKeyId_ChangeVersion`. The candidate is a copy with the five pinned PA indexes added.
- **Code.** Harness commit `60ae080a1`, "Restore the same physical state before every paired write", driven by a temporary test that was not committed. The pilot cannot be repeated exactly. Its logs and plans are not checked in.
- **Samples.** One to three per statement and variant, without the paired protocol.

## Observations

### PostgreSQL reads

These are the seven cancelled executions and the candidate times of the same statements. All use the district claim.

| `/deletes` statement | Baseline | Candidate |
| --- | --- | --- |
| Contact, narrow window, page | cancelled at 242 s | 0.38 s |
| Contact, full window, count | cancelled at 241 s | cancelled at 244 s |
| StaffEducationOrganizationAssignmentAssociation, full window, count | cancelled at 245 s | cancelled at 245 s |
| StudentContactAssociation, full window, count | cancelled at 244 s | 8.6 s |
| StudentEducationOrganizationResponsibilityAssociation, full window, count | cancelled at 240 s | 1.1 s |

The full-window StudentSchoolAssociation count finished. It took 92.9 and 90.8 s on the baseline and 0.37 and 0.33 s on the candidate. Its baseline plan shows the cause.

```text
Nested Loop Semi Join                        estimated 1 row, actual 84,377
  Join Filter: c."OldStudent_DocumentId" = ssa."Student_DocumentId"
  Rows Removed by Join Filter: 3,292,397,385
  -> Gather                                  estimated 1 row, actual 84,377
       -> Hash Left Join, live."DocumentId" IS NULL
            (deleted rows that do not exist again)
  -> HashAggregate, read 84,377 times        estimated 146,533 rows
       (authorized students)
```

PostgreSQL expects one deleted row to remain after the check for recreated rows, which makes a comparison with every authorized student look cheap. In this run 84,377 rows remained.

### Inserts

`Tombstone-StudentSchoolAssociation` inserts 100,000 rows in one statement. Each execution used a fresh copy of the 10-million-row table.

| | Baseline ms | Candidate ms | Ratios | Protocol ceiling |
| --- | --- | --- | --- | --- |
| PostgreSQL | 90.6, 76.0 | 253.2, 237.9 | 2.8, 3.1 | 1.85 |
| SQL Server 170 | 155.7, 163.1 | 506.3, 551.4 | 3.3, 3.4 | 2.00 |

Buffer reads rose from 206,020 to 508,669 on PostgreSQL. Logical reads rose from 35,921 to 379,196 on SQL Server. No other table was tried, and no key-change insert. The spike measured a ratio of 1.69 on PostgreSQL, and the difference is unexplained.

### SQL Server reads

All 19 statements tried finished. The three slowest were baseline statements with the full window and the district claim.

| Statement | Baseline | Candidate |
| --- | --- | --- |
| StudentSchoolAssociation `/keyChanges` page | 61.9 and 56.6 s | 3.8 and 3.0 s |
| StudentSchoolAssociation `/deletes` page | 28.6 and 28.0 s | 0.31 and 0.14 s |
| StaffEducationOrganizationAssignmentAssociation `/deletes` count | 27.0 and 26.6 s | 0.66 and 0.28 s |

### Storage and setup

The data met every workload floor. Peak disk use covers the time up to the end of the inserts.

| | PostgreSQL | SQL Server 170 |
| --- | --- | --- |
| Added index size relative to its table | 17% to 27% | 11% to 22% |
| Protocol ceiling | 40% | 50% |
| Time to load and copy | 813 s | 1,115 s |
| Peak disk use | 44.5 GB | 82.8 GB |

## Plan Risk

The estimated PostgreSQL plans of all 268 statements were saved for both variants. The table counts the district `/deletes` statements over the four wide windows, page and count, that compare deleted rows with authorized people pair by pair.

| Of 8 statements each | Baseline | Candidate |
| --- | --- | --- |
| Contact | 8 | 8 |
| StaffEducationOrganizationAssignmentAssociation | 8 | 8 |
| StaffEducationOrganizationEmploymentAssociation | 8 | 8 |
| StudentSchoolAssociation | 8 | 0 |
| StudentContactAssociation | 7 | 0 |
| StudentEducationOrganizationResponsibilityAssociation | 1 | 0 |
| **Total** | **40** | **24** |

The narrow Contact page has the same join on the baseline. Without StudentSchoolAssociation, whose two full-window statements finished, **33 baseline statements are at risk of exceeding 600 seconds**. Five of them were run and cancelled. The risk of the other 28 is read from estimated plans.

## Extrapolation

### Contact count

The full-window Contact count is the largest case examined. Its time was estimated in three steps.

1. The data has 9,750,001 deleted contacts that do not exist again and 159,366 authorized contacts. The upper bound is 9,750,001 × 159,366 ≈ 1.55 trillion comparisons. The semi-join stops at the first match, so the actual number is lower.
2. The StudentSchoolAssociation count serves as a proxy for speed. Its replay plan shows 3.29 billion comparisons and its timed execution took about 91 s, which gives about 36 million per second.
3. 1.55 trillion comparisons at that speed take **about 12 hours**.

This is an order of magnitude and does not bound the elapsed time in either direction. The proxy reads the authorized students from a hash table. The estimated Contact and staff plans read a sorted and merged list (`Unique` over `Merge Append`) without a `Materialize` step, and PostgreSQL may have to rebuild parts of it for each deleted row.

### Cost of a full run

These figures exclude the reruns that noisy results require.

| | PostgreSQL | SQL Server, per level |
| --- | --- | --- |
| Reads, 8 wide district `/deletes` of StudentSchoolAssociation | about 12 h | included below |
| Reads, the 33 statements at risk | unknown | included below |
| Reads, all others | 3 to 4 h | 5 to 14 h for all 268 |
| Data written by the write resets | about 0.8 TB | about 1.3 TB |

- **StudentSchoolAssociation.** The 12 hours here are a separate aggregate and unrelated to the Contact estimate. A baseline sample of the full window took about 290 s, of which the replay that records the plan took about 200 s. Each statement runs 25 times per variant. Four statements at 290 s and four half-size windows at an assumed half of that add up to about 12 hours.
- **SQL Server.** The range rests on 19 statements, and the three slowest make up most of it.

### SQL Server write resets

During the pilot the harness backed up its write template before SQL Server had freed the pages of emptied tables. Each reset restored 2,497,872 pages, about 20 GB, in 11 to 13 s.

Commit `f774c8457` waits for those pages and checks the size of the backup. Integration tests cover the fix at levels 160 and 170 on small databases. At full size, a settled backup restored by hand had 179,554 pages, took 1.5 to 1.7 s and wrote 2.6 GB. The estimate of 1.3 TB uses that figure. The full-size write test has not been repeated with the fix.

## Relation to the Known PostgreSQL Regression

The design already records one PostgreSQL regression, the narrow-window `/deletes` flip. The district problem is separate.

| | Known narrow-window flip | District problem |
| --- | --- | --- |
| Join affected | Anti-join that checks for recreated rows | Semi-join that checks authorization |
| Misestimate | Authorized people | Deleted rows left after the anti-join |
| Appears | With the PA indexes | On the baseline and, for 24 statements, on the candidate |
| Rule in the story | PA is blocked, not rejected | None |

The known flip did not appear in the saved plans or in the narrow statements that ran. Only the full matrix can clear it. If it is the only failure, DMS-1358 has to change the query shape and pass its rerun with the pinned candidate overlay, and a dedicated PA re-evaluation follows.

DMS-1358 is planned to change how `/deletes` and `/keyChanges` apply authorization, which may affect the district problem. The story does not name this case, and the pilot covered only the current query. A confirmed insert failure is independent of DMS-1358 and returns the design for review.

## Decision Needed

1. **Scheduling of the inserts.** A run already measures its ten inserts before its reads. The proposal is to complete the inserts of all three configurations before any long read starts. If a table exceeds its ceiling, the PA design goes to review, which also decides how much of the read matrix is still useful.
2. **Baselines that cannot finish.** A timeout is neither a pass nor a completed comparison, and it currently ends the run. The options are to measure after DMS-1358 on its query shape, to change the query first in separate work, or to revise the evidence protocol. No timeout exception has been granted.

The work then continues in this order.

1. Adapt the harness to the decision. It has no mode for inserts alone and no recorded outcome for a timeout.
2. Run the agreed matrix on PostgreSQL and SQL Server 160 and 170, and check in the evidence with its verdict.
3. Record the disposition under the rules of the story.
4. Whatever the disposition, move `DeriveIndexInventoryPass` after the pass that derives the tracked tables. Pass-order tests have to show that the move alone leaves the index inventory byte-for-byte unchanged, and `key-unification.md` is updated with it.
5. Only if the PA category is selected, emit its indexes, check that the generated DDL matches the pinned overlay, and rerun the applicable matrix against that DDL.

## Running the Harness

The [benchmark README](../../../../../src/dms/tests/EdFi.DataManagementService.Performance.TrackedIndex/README.md) describes the containers, settings and commands.

- [Tracked-index runs](../../../../../src/dms/tests/EdFi.DataManagementService.Performance.TrackedIndex/README.md#tracked-index-runs) collects the evidence of one configuration. `PERF_TRACKED_INDEX_SCALE=smoke` tries it on little data. **A `full` run has to wait for the decision above.**
- [Diagnosing slow statements](../../../../../src/dms/tests/EdFi.DataManagementService.Performance.TrackedIndex/README.md#diagnosing-slow-statements) saves the plans of chosen statements on full data, without the inserts and without a gate result. It does not have to wait for the decision.
- [Verifying tracked-index runs](../../../../../src/dms/tests/EdFi.DataManagementService.Performance.TrackedIndex/README.md#verifying-tracked-index-runs) checks finished runs without a database and prints the PA disposition of three full ones.

```powershell
# After setting the variables the README lists
dotnet test -c Release src/dms/tests/EdFi.DataManagementService.Performance.TrackedIndex `
  --filter "FullyQualifiedName~Given_TrackedIndexRun" --logger "console;verbosity=normal"
```

Smoke runs have passed on PostgreSQL and on SQL Server at both levels. No full run has been made. The gates are defined in the [tracked-index evidence protocol](22-spike-findings.md#tracked-index-evidence-protocol).
