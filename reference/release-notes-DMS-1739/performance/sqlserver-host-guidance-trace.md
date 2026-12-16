# SQL Server host section of the 8.1.1 changelog: statement trace (draft)

This record traces each statement in "SQL Server hosts: what 8.1.1 changes and what to compare"
(`docs/changelog/8.1.1.md`, line 685) to its source. The section is a **draft**, written as the
short SQL Server host guidance after the step 2.7 review (2026-12-15). It is not the SQL Server
tuning guide of decision D4, which stays a separate decision.

Rules:
- Every change is merged to `main` and is an ancestor of this branch. It is described only as its
  changelog entry or documentation already describes it.
- The section gives no figures. Measured results wait for the published DMS-1738 report, and further
  database testing waits for the joint final-package rehearsal (step 2.5).
- The sources were read on 2026-12-15 on the merged source (`origin/main` at `ff4f4e68e` merged in).

## Opening paragraphs

| Statement | Source |
| --- | --- |
| No figures; measured results come from the DMS-1738 report | DMS-1738 is Open, with no report (evidence inventory row N3; [publication](../publication.md), P5) |
| The stamp triggers, indexes and document cache reach an existing database only through generated DDL; compare on an upgraded or fresh 8.1.1 database | Changelog line 498 (old triggers stay until reprovisioning or a DDL rerun); line 471 (the index needs an operator step); `RELATIONAL-BACKEND.md:716` (the upgrade converts the cache) |

## Table rows

| Row | Change and commit on `main` | Source |
| --- | --- | --- |
| All requests | SQL Server 2025 floor; native `json` document cache, converted in place by the upgrade. DMS-1328, `13dde338f` | `RELATIONAL-BACKEND.md:194` ("SQL Server provisioning requires SQL Server 2025 (engine major version 17) or later"); `:711` (the `v2` baseline is built-in `json NOT NULL`); `:716` (the utility converts each eligible `v1` cache in place on SQL Server 2025 or later). The comparison points come from the runbook's [optional measurements](../../../docs/UPGRADE-8.1.1.md#optional-outage-and-space-measurements) (line 77) |
| POST, PUT and DELETE | Parameters declared from their columns. DMS-1721, `dbaf5b536` | Changelog line 416; the UTF-16 behavior change at line 424 ("It now always fails with `500`") |
| POST with a reference or descriptor in the natural key | Existing-document check by index seek. DMS-1724, `ba06fb21f` | Changelog line 482; "Its page reads now rise only when an index gains a level" at line 486 |
| Writes that change collection or extension tables | One `ContentVersion` per document per transaction, normally. DMS-1723, `0717e6c45` | Changelog line 490. Telemetry: `CANONICAL-WRITE-TELEMETRY.md:7` (meter), `:14` (`stamp_updates_per_transaction`). On SQL Server, counts come from informational messages of the generated triggers (`:56`); the runtime principal must read the trigger definitions (`:60`); the trigger rollout is a generated-DDL change that a matching hash does not establish (`:87`) |
| Single-document reads with nested collections | Root-leading support indexes, both engines. DMS-1722, `583a09b9c` | Changelog line 456 ("on both PostgreSQL and SQL Server"); line 471 (operator step for existing databases) |
| GET-many pages | Unchanged on SQL Server. DMS-1694, `dd6b325c7` | Changelog line 682: "SQL Server still uses a temporary table for the page ids" |
| Write durations | Canonical write telemetry. DMS-1017, `88dd3e4a7` | `CANONICAL-WRITE-TELEMETRY.md:11` (`transaction.duration`, labelled by `resource` and `operation`) |

Query Store and the plan cache are standard SQL Server tools for the plan and read comparisons. The
section names them, but this record makes no claim about their settings on a host.

## Open items

- **SQL Server changes with no 8.1.1 changelog entry.** These are merged to `main` and ancestors of
  this branch, but the section does not describe them, because no repository document does yet:
  - DMS-1565, `bef28de1b`: "Omit unchanged identity columns from root updates";
  - DMS-1359, `f5bfde806`: "Pin SQL Server descriptor /deletes probes to the lowered-URI identity
    index".

  DMS-1328 and DMS-1017 are described in `RELATIONAL-BACKEND.md` and `CANONICAL-WRITE-TELEMETRY.md`,
  but they also have no changelog entry. Adding entries is the optional changelog reconciliation
  (spec step 4.1).
- **Decision D4.** Whether a fuller SQL Server tuning guide is a deliverable is still open. This
  section only lists verified changes and what to compare.
