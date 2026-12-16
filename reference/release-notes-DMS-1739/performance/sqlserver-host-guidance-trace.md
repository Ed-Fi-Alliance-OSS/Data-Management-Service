# SQL Server host section of the 8.1.1 changelog: statement trace (draft)

This record traces each statement in "SQL Server hosts: what 8.1.1 changes and what to compare"
(`docs/changelog/8.1.1.md`, line 685) to its source.

**Decision D4 (2026-12-15).** The SQL Server deliverable for 8.1.1 is this short host section. It
lists the verified changes by workload and says what a host should compare. A broader SQL Server
tuning guide is not part of this release's notes, and neither is the optional changelog
reconciliation (spec step 4.1).

Rules:
- Every change is merged to `main` and is an ancestor of this branch. It is described only as its
  changelog entry or documentation already describes it.
- The section gives no figures. Measured results wait for the published DMS-1738 report, and further
  database testing waits for the joint final-package rehearsal (step 2.5).
- The sources were read on 2026-12-15 on the merged source (`origin/main` at `ff4f4e68e` merged in).

## Opening and physical layout

| Statement | Source |
| --- | --- |
| No figures; measured results come from the DMS-1738 report | DMS-1738 is Open, with no report (evidence inventory row N3; [publication](../publication.md), P5) |
| The stamp triggers, root-leading indexes and native cache reach an existing database only through generated DDL; verify the installed layout before comparing | Changelog line 498 (old triggers stay until reprovisioning or a DDL rerun); line 471 (the indexes need an operator step); `RELATIONAL-BACKEND.md:716` (the pilot utility converts the cache). `CANONICAL-WRITE-TELEMETRY.md:87`: the trigger rollout is a generated-DDL change that a matching hash does not establish |
| The runbook's catalog checks compare triggers and indexes with a fresh 8.1.1 database | `docs/UPGRADE-8.1.1.md`, "Catalog checks" (line 668: a reference that the release's SchemaTools provisioned fresh) |
| A native cache has the marker row `(1, 'v2')` in `dms.MssqlPhysicalSchema`, and its `DocumentJson` column has the type `json` | `RELATIONAL-BACKEND.md:711–713`: "The marker row `(1, 'v2')` in `dms.MssqlPhysicalSchema` and the catalog type together identify the baseline" |

## Native document cache

| Statement | Source |
| --- | --- |
| The native cache baseline stores `DocumentJson` as built-in `json` and requires SQL Server 2025 (engine major version 17) or later | `RELATIONAL-BACKEND.md:711` (the `v2` baseline); `:194–195` (SQL Server 2025 or later; the native cache preflight checks the engine). DMS-1328, `13dde338f` |
| For the 8.1.0 to 8.1.1 pilot, the utility converts an eligible 8.1.0 cache in place on SQL Server 2025 or later; the final package's behavior is pending qualification | `RELATIONAL-BACKEND.md:715–717`, which describes the pilot ("For the **8.1.0 to 8.1.1 prerelease pilot**…"). Final-package qualification is spec step 2.5 |
| Compare the conversion time and the change in data-file size in the rehearsal | Runbook "Optional outage and space measurements" (line 77) |

## Runtime changes

The release comparison uses measurements that SQL Server provides on both versions, such as Query
Store or the plan cache, under the same workload and data. The section makes no claim about how a
host configures them.

| Row | Change and commit on `main` | Source |
| --- | --- | --- |
| POST, PUT and DELETE: fewer plan variants from parameter size or precision; compare compilations, plan variants and logical reads | Parameters declared from their columns. DMS-1721, `dbaf5b536` | Changelog line 416: different string lengths, decimal scales, or optional values present or absent "no longer compiles a new plan each time". The UTF-16 behavior change is at line 424 |
| POST with a reference or descriptor in the natural key: compare logical reads of the existing-document lookup at the same table size, not the whole POST | Existing-document check by index seek. DMS-1724, `ba06fb21f` | Changelog line 482; "Its page reads now rise only when an index gains a level" at line 486, which describes the check alone. A full POST also authorizes, resolves references and writes (review, 2026-12-15) |
| Writes that change collection or extension tables: compare durations and logical reads; compare the version count with isolated rehearsal writes to one document that do not change its identity | One `ContentVersion` per document per transaction, normally, with the 8.1.1 triggers installed. DMS-1723, `0717e6c45` | Changelog line 490. `dms.ChangeVersionSequence` exists in both versions (`ds-5.2/expected/mssql.sql`, at `v8.1.0` and now). Changelog lines 493–495 list the cases that still allocate more than one version, including a transaction that changes an identity or touches several documents; an identity change can stamp several documents through a cascade (`CANONICAL-WRITE-TELEMETRY.md`, "wide identity cascade"). Hence one document, no identity change, no other writers. Runbook step 2.5 item 4 uses the same measure |
| Single-document reads with nested collections: compare logical reads and index use | Root-leading support indexes, both engines, after the operator step. DMS-1722, `583a09b9c` | Changelog line 456 ("on both PostgreSQL and SQL Server"); line 471 (operator step) |

The GET-many row of the first draft was removed (2026-12-15 review). SQL Server still uses a temporary
table for page ids (changelog line 682), but that fact alone supports no sizing conclusion.

## New 8.1.1 diagnostics

| Statement | Source |
| --- | --- |
| Canonical write telemetry is new in 8.1.1; 8.1.0 has no such meter | DMS-1017, `88dd3e4a7`, is not an ancestor of `v8.1.0`, and `v8.1.0` contains no `EdFi.DataManagementService.CanonicalWrite` meter (`git grep`) |
| Meter name; durations by resource and operation; stamp and history counts of committed writes | `CANONICAL-WRITE-TELEMETRY.md:7` (meter); `:11`–`:14` (instruments and labels); the counters are emitted only after an acknowledged commit ("Measurement boundaries") |
| Set up collection as "Collection" describes | `CANONICAL-WRITE-TELEMETRY.md:89` onward: the host publishes instruments but configures no exporter, and collectors subscribe to the exact meter name (line 91) |
| On SQL Server, row counts need the 8.1.1 triggers and a principal that can read their definitions | `:56` (counts come from the generated triggers' informational messages); `:60` (the runtime principal must read `sys.sql_modules.definition`) |
| The overhead of enabled row observation has not been measured by a benchmark | `:95`: "Enabled-observation overhead has not been qualified by a provider benchmark" |

## Not in the section

- DMS-1565 (`bef28de1b`, root updates omit unchanged identity columns) and DMS-1359 (`f5bfde806`,
  descriptor `/deletes` probes pinned to the lowered-URI identity index) are merged SQL Server changes
  that no repository document describes yet. They stay out, with the optional changelog
  reconciliation (step 4.1), which D4 leaves off this path.
