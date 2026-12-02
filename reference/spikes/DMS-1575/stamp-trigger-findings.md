# DMS-1575 Stamp Trigger and Write-Cost Findings

Ticket: [DMS-1575](https://edfi.atlassian.net/browse/DMS-1575), "Optimize Stamp triggers without dropping
direct-DB support". Implementation stories:
[DMS-1721](DMS-1721-mssql-write-parameter-declarations.md),
[DMS-1722](DMS-1722-nested-collection-root-locator-index.md),
[DMS-1723](DMS-1723-stamp-once-per-transaction.md),
[DMS-1724](DMS-1724-mssql-post-target-lookup.md) and
[DMS-1727](DMS-1727-pgsql-reference-lookup-plan.md). Each file is its story's Jira description.

## Summary

The ticket asked how DMS can stamp `ContentVersion` once per API write and still stamp changes made directly
in SQL. **A change to the generated triggers alone does that for every create, and for every update that
keeps the document's key.** The stamp triggers record which document they already stamped in the current
transaction and skip later firings for it. The API's write path does not change, and the `StampToken` column
the ticket proposed is not needed.

What that does not cover, all of it detailed under
[stage 1](#stage-1-one-stamp-per-document-per-transaction) and in DMS-1723:

- **Two kinds of identity-changing PUT still allocate a second version.** One also removes collection rows
  (derived from the code, not run). The other, on PostgreSQL only, changes a key that cascades and also
  changes its own collection rows (measured).
- **Cascades.** A referencing document reached through one of its tables is stamped once, as on `main`. One
  reached through two of its tables, by statements that touch several documents, is still stamped twice.
- **Three ways the prototype can miss a stamp, all through direct SQL only.** On SQL Server its marker does
  not name the database (measured). On both engines a root row inserted for a document row that an earlier
  transaction committed makes later changes skip (derived, not run). DMS-1723 requires both to be fixed. On
  PostgreSQL, marker values that a session sets itself outlive the transaction, and values that name a
  document and its current version suppress that document's next stamp (measured). That one is part of
  open point 3.
- **Left to the story as decisions** (open points 2 to 5 of DMS-1723): when the version is allocated in a
  long transaction, what to do with PostgreSQL marker values that the triggers did not write, and whether
  to accept each of the two PUT cases above.

Measuring DMS against the ODS/API on the same machine found four defects outside the stamp triggers that are
worth a story: A, B, C and E in the table below. A, B and C each cost more than the repeated stamps do; E,
on PostgreSQL only, costs about as much. A fifth, [D](#defect-d-sequence-cache-on-sql-server), has no effect
on native storage and no story. Five changes are recommended, one story each:

| Change | Story | SQL Server, requests/s | PostgreSQL, requests/s |
| --- | --- | --- | --- |
| [A](#defect-a-write-parameter-declarations-on-sql-server). Declare SQL Server write parameters from the column, not the value | [DMS-1721](DMS-1721-mssql-write-parameter-declarations.md) | 146 -> about 1,350 when string lengths vary; no change when they do not | Not affected |
| [B](#defect-b-nested-collection-index-order). Lead the nested-collection support index with the root document id | [DMS-1722](DMS-1722-nested-collection-root-locator-index.md) | 685 -> 1,362 | 1,500 -> 1,755 |
| [Stage 1](#stage-1-one-stamp-per-document-per-transaction). Stop stamping a document once per statement | [DMS-1723](DMS-1723-stamp-once-per-transaction.md) | 611 -> 685 | 1,251 -> 1,500 |
| [C](#defect-c-unstable-natural-key-lookup-plan). Resolve natural-key references before the POST target lookup | [DMS-1724](DMS-1724-mssql-post-target-lookup.md) | 2,083-2,226 -> 2,936-3,117 loading a million attendance events; no change where the plan was already good | Not affected |
| [E](#defect-e-reference-lookup-planned-on-every-request-on-postgresql). Run the PostgreSQL reference lookup on a cached index-probe plan | [DMS-1727](DMS-1727-pgsql-reference-lookup-plan.md) | Not affected | 2,614-3,315 -> 3,246-3,690 loading a million rows of root-only resources |

The first three rows are for 8 concurrent workers writing one resource with 24 collection rows. Stage 1 was
measured on `main`, B on top of stage 1, and A on top of both. The row for C is for root-only resources
loaded to a million rows, on top of the other three. The row for E is for the same loads on PostgreSQL, on
top of the other four.

Where that leaves DMS against the ODS/API under the same load:

| 8 workers, requests/s | ODS/API | DMS `main` | DMS with stage 1 and B |
| --- | --- | --- | --- |
| SQL Server | 2,489 | 611 (75% behind) | 1,362 (45% behind) |
| PostgreSQL | 2,649 | 1,251 (53% behind) | 1,755 (34% behind) |

- These runs used payloads whose strings have near-constant lengths, which hides defect A. With varied
  lengths `main` does 171 requests/s on SQL Server, 14 times fewer than the ODS/API.
- One request at a time, DMS with the fixes is within a few tenths of a millisecond of the ODS/API on most
  scenarios and faster on some (see [DMS against the ODS/API](#dms-against-the-odsapi)).
- The rest of the gap under load is spread over many small costs. Nothing left is as large as A, B or
  stage 1 (see [What the remaining gap is made of](#what-the-remaining-gap-is-made-of)).
- [Reads](#reads), measured once on loaded tables: GET by id takes DMS about twice as long as the ODS/API.
  Pages and filters are as fast or faster on SQL Server. On PostgreSQL every page or filter request scans
  whole tables, up to 280 ms for one page of documents with collections. That problem is known and has its
  own stories (see [Page reads on PostgreSQL](#page-reads-on-postgresql-covered-by-dms-1521)).
- At 200,000 documents the gain from B is far larger than the table above shows: without it a GET by id of a
  document with nested collections takes 150-175 ms on either engine, with it 1.2 ms.

Measured and not recommended: the API stamping first, a leaner SQL Server trigger body, a cheaper
per-statement check, bringing back `dms.ReferentialIdentity`, and a schema redesign.

## Method

- One developer machine (8 cores, 16 threads) runs the load driver, the API and the database together. SQL
  Server 2025 and PostgreSQL 18 are installed natively.
- DMS is at `df7e23425` (`main`, 2026-11-20). The ODS/API is built from its `main` branch with change queries
  on. Both run Data Standard 5.2 as Kestrel processes with Server GC and take the same external load driver.
- The workload writes `StudentEducationOrganizationAssociation` documents with 24 collection rows, four of
  the collections nested. A block starts from a fresh database and API process. It runs seven scenarios one
  request at a time (medians reported), then 8 closed-loop workers alternating a create and an update for
  about 30 seconds (requests per second reported).
- The comparison tables come from campaigns of 5 alternating blocks per build and engine with no failed
  requests. Other results are single blocks or a few repeats, and are weaker.
- Defect C and the attendance results use a second kind of block: one root-only resource (the three
  attendance events, `Grade`, `StudentSectionAssociation`), 8 workers loading a million documents, then
  creates, updates, POSTs of existing documents and deletes against the loaded table. One block per cell.
- Every resource uses `NoFurtherAuthorizationRequired` on both systems unless stated.
- The driver, the builds and the raw results are attached to the ticket (see [Prototypes](#prototypes)).
- The ODS/API on PostgreSQL runs with the Npgsql settings that DMS forces in code (`NoResetOnClose=true`,
  `AutoPrepareMinUsages=3`, `MaxAutoPrepare=256`). As shipped it did 1,243-1,347 requests/s instead of 2,649.

Limits of this setup:

- Mostly writes; reads were measured once, on loaded tables (see [Reads](#reads)). The collection workload
  runs on a small database that starts empty; the largest table measured anywhere holds 1.1 million rows.
- PostgreSQL ran natively on Windows, while deployments run it on Linux or a cloud service. Two effects were
  seen on Windows only: the first deletes on a new connection (330 ms against 87 ms) and the first planning
  after an `ANALYZE` of a temporary table (4-5 ms against 0.14 ms). The prototype for defect E and the
  page-read measurements were repeated on Linux; the campaign tables were not. Nothing was run on Aurora.
- All tiers share one machine, so a round trip costs almost nothing. The ODS/API makes 12.5 round trips per
  request and DMS 4.5, which would count on separate machines.
- The ODS database runs with read committed snapshot isolation off and full recovery; the DMS database with
  it on and simple recovery.
- Differences under about 5% are not resolvable, and the machine's speed moved by 7-10% between sessions.
  Compare numbers within one table only.

## Stamp design

### Current behavior

Every table of a resource has a stamp trigger, and so has `dms.Descriptor`. A new `dms.Document` row gets
its first `ContentVersion` from a column default. What a trigger firing does on `main`:

| Table | Insert | Update | Delete |
| --- | --- | --- | --- |
| Root | Copies the version the document row already has and sets both timestamps. Allocates nothing | Allocates a version when a stored value changed. Writes a key-change row when an identity column changed | Allocates a version and writes the tombstone with it |
| Collection, nested collection, extension (`_ext`) | Allocates one version per owning document and copies it to the root | The same, for rows whose stored values changed. A row moved to another document stamps both | The same. Skipped when the root row is already gone |
| `dms.Descriptor` | As a root insert | Allocates a version when a stored value changed | Allocates a version and writes the tombstone |

- **PostgreSQL.** A root table has one row-level `BEFORE INSERT OR UPDATE OR DELETE` trigger, which sets the
  root's stamp columns in place. Every other resource table has three statement-level `AFTER` triggers
  (insert, update, delete) with transition tables, so a multi-row statement allocates once per owning
  document. `dms.Descriptor` has a row-level `AFTER` trigger.
- **SQL Server.** Every table has one `AFTER INSERT, UPDATE, DELETE` trigger. It collects the stamped
  documents in a table variable, `@stamped`, and updates the root's stamp columns from it.
- On both engines a collection or extension trigger's update of the root's stamp columns fires the root
  trigger again.

Guards in today's triggers:

- **No-op rule.** A null-safe comparison of every stored column. The three stamp columns are left out, so a
  stamp-only update of the root is not a change. SQL Server compares strings as `varbinary`, so a change of
  case or of trailing spaces counts.
- **`UPDATE(column)` pre-filter** (SQL Server, root and descriptor). The stamping statement is skipped
  outright on a pure insert and on a stamp-only re-firing, so that it takes no locks on `dms.Document`. The
  comparison stays authoritative. Collection and extension triggers have no such guard, because their
  inserts must stamp.
- **`@stamped` guard** (SQL Server). The root's stamp columns are updated only when `@stamped` has rows,
  which bounds recursion when `RECURSIVE_TRIGGERS` is on.
- **`FORCESEEK`** (SQL Server) on that update, so that a cached plan cannot scan the root or descriptor table
  and lock rows of other documents.
- **Root-existence check** (collection and extension triggers, both engines). No stamp when the root row is
  gone, so a cascaded delete cannot move the version past the root's tombstone.
- **Transaction clock** (SQL Server). The first stamp of a transaction stores its timestamp in the session
  context and later stamps reuse it. PostgreSQL's `now()` is the transaction start time already.

The workload's create therefore allocates 12 versions (one by the document row, 11 by its collection
statements) and fires stamp triggers 23 times. Its update allocates 6.

### The ticket's proposal

The ticket proposed a persisted `StampToken` column on `dms.Document`, written by the API before its DML and
compared by the triggers against the current transaction. It is not safe as written:

- `pg_current_xact_id()` and `CURRENT_TRANSACTION_ID()` are not durable identities. A persisted token can
  match a later, unrelated transaction.
- "Check the marker, then return" drops key-change and tombstone rows. The tracked-change tables have
  `ChangeVersion` as their only key column, so each of those rows needs its own version.
- It moves the no-op rule (a statement that changes nothing does not stamp) from the triggers into C#, which
  breaks invariants 1 and 3 of the concrete-resource version mirror in `change-queries.md`.

### Stage 1: one stamp per document per transaction

The triggers keep a marker in session state instead of a column: transaction-local settings on PostgreSQL,
session-context keys on SQL Server. The marker names one document and the version it was stamped with. A
firing skips when all its rows belong to that document and `dms.Document` still holds that version. A firing
that writes a tracked-change row always allocates a fresh version, and records it as the marker.
[DMS-1723](DMS-1723-stamp-once-per-transaction.md) holds the full contract and the points the prototype left
open.

Why the version is checked against `dms.Document`:

- **SQL Server.** Session context is not rolled back with a savepoint, so the marker can name a version that
  was rolled back. The check catches that.
- **PostgreSQL.** Transaction-local settings are rolled back with the savepoint (checked), so that case
  cannot arise there. The check is kept so that the marker is never trusted without the row agreeing.

**The prototype can miss a stamp on SQL Server.** Its marker does not name the database, and session
context belongs to the connection. One transaction changed the same document id in two identically built
databases; the document in the second already held the version the first was given, and its change was not
stamped. `main` stamps it. DMS-1723 requires the database in the marker. PostgreSQL is not affected,
because a session there has one database.

**On PostgreSQL the marker does not name its transaction.** The triggers write it transaction-local, so
their own marker ends with the transaction. A value that a session sets itself with `SET` does not. With
the two settings set to a school's document id and its current version, a change of the school's name in a
new transaction was not stamped (version 22 before and after; 31 without the session values). Only SQL that
writes these settings can cause it. DMS-1723 covers it in open point 3.

**The marker holds one document, so "once per transaction" holds only while a transaction's statements stay
on one document.** Every API create does, and every update that leaves the document's key alone. A
document is stamped again:

- when another document is stamped in between: changing A, B and A again allocates 3 versions, 2 of them
  for A;
- by every multi-document statement that touches it, which takes today's set-based path and records no
  marker. The statements of an identity cascade are of that kind when they reach several documents. One
  exception: on PostgreSQL the root trigger fires per row, so a statement over several roots leaves the
  marker of the last root, and that root's later changes are not stamped again (checked: two versions,
  then none for that root and one for the other; SQL Server two, one and one);
- by a delete of its own root after an earlier stamp, or an identity change of a root that tracks key
  changes, for the tracked-change row. An
  identity-changing PUT that also removes collection rows should be such a case, because the API deletes
  those rows first; that follows from the code and was not run;
- on PostgreSQL, by its next statement after its own key change has cascaded. The cascade's firings replace
  the marker when they reach another document through its root, or exactly one document through a
  collection. Through the API, a PUT that renames a session and adds a row to one of its collections
  allocates 3 versions for 2 documents there, as on `main`, and 2 on SQL Server.

Each of those stamps is one that `main` makes too, and the root's version equals the document's in every
case checked.

**Cascades.** The ticket asked for exactly one stamp per referencing document, through root and child
cascade paths. The results are the same on both engines (versions allocated / documents changed). The
first row is the API scenario; the six numbered rows are key changes made in direct SQL:

| Key change | `main` | Stage 1 |
| --- | --- | --- |
| A session with six dependent documents, each reached through its root (API) | 7 / 7 | 7 / 7 |
| 1. A class period held in the collection of one bell schedule | 2 / 2 | 2 / 2 |
| 2. A class period held in the collection of three bell schedules | 4 / 4 | 4 / 4 |
| 3. Two class periods in one statement, both held by one bell schedule | 5 / 5 | 5 / 5 |
| 4. A graduation plan that one association names in its root and in a collection | 3 / 2 | 2 / 2 |
| 5. A graduation plan that two associations name that way | 5 / 3 | 5 / 3 |
| 6. Both graduation plans in one statement | 8 / 5 | 8 / 5 |

- A cascade that reaches a document through one table, root or collection, stamps it once. That is so on
  `main` already.
- A cascade that reaches a document through two of its tables stamps it twice on `main`. Stage 1 removes
  the second stamp when the cascade statements touch only that document, and keeps it when they touch
  several. Of the 27 tables that Data Standard 5.2 cascades key changes from, 4 can reach one document
  through two of its tables: `GraduationPlan` directly (the case above), and `EducationOrganizationIdentity`,
  `Program` and `ProgramEvaluation` through a chain of cascades. That count follows each cascade column by
  column through the 105 cascading foreign keys of the provisioned database; the chains were not run.
- Stamping once there too would need a set of every document stamped in the transaction, kept in a
  temporary table or a growing session value on every write. That was not built.
- Stage 1 does not make a cascade faster. The session cascade takes 2.91 ms on `main` and 2.94 with stage 1
  on SQL Server, and 2.85-2.98 against 3.04-3.07 on PostgreSQL.

| 8 workers | `main` | Stage 1 |
| --- | --- | --- |
| Versions allocated per write | up to 12 | 1 |
| SQL Server requests/s | 611 | 685 |
| PostgreSQL requests/s | 1,251 | 1,500 |
| PostgreSQL WAL bytes per request | 19,627 | 8,207 |

Work per request for one create with collections and one update of several collections, from the first
campaign (Docker, 5 blocks per build; stage 2 and the disabled triggers are described below):

| Create / update | `main` | Stage 1 | Stage 2 | Stamp triggers disabled |
| --- | --- | --- | --- | --- |
| Versions allocated | 12 / 6 | 1 / 1 | 1 / 1 | 1 / 0 |
| Stamp-trigger executions | 23 / 11 | 12 / 6 | 12 / 7 | 0 / 0 |
| Projection-enqueue trigger executions | 12 / 6 | 1 / 1 | 1 / 1 | 1 / 0 |
| `dms.Document` updates (PostgreSQL) | 11 / 6 | 0 / 1 | 0 / 1 | 0 / 0 |
| WAL bytes (PostgreSQL) | 29,044 / 9,211 | 13,720 / 2,239 | 13,727 / 2,485 | 13,713 / 837 |

The first three rows are the same on both engines. The projection was disabled in every run, so the enqueue
trigger fired but queued no work.

SQL Server `tempdb` per request under load (native, 8 workers):

| Build | Log bytes | Transactions | Write transactions |
| --- | --- | --- | --- |
| `main` | 10,081 | 105-111 | 26-28 |
| Stage 1 | 824 | 27.5 | 2.0 |
| Stage 2 | 413 | 28.0 | 1.0 |
| Leaner trigger body (below) | 16 | 25.5 | 0.0 |
| Stamp triggers disabled | 1 | 4.0 | 0.0 |
| ODS/API | 0 | 0.5 | not recorded |

- `main`'s transaction counts come from two single blocks of builds without stage 1; the other rows are
  means of 3 to 5 blocks.
- The DMS-1236 campaign measured 1.09 KB of `tempdb` log per Volume request with the stamps on and 0.02 KB
  with them off. This workload writes 24 collection rows per document, so `main` logs about nine times more.
- Stage 1 removes 92% of the log. What is left is the table variable of the one remaining stamp.

Tests run with the prototype:

- **API integration suite, SQL Server:** passes (1,143 tests).
- **API integration suite, PostgreSQL:** a first run of the stage 1 build did not finish (824 passed, two
  teardown timeouts, then a hang) and was not investigated. Six later full runs on PostgreSQL for Linux, of
  builds whose trigger code is identical, completed with 1,157 tests each. Five had no failure; one had the
  unexplained failure described under
  [defect E](#defect-e-reference-lookup-planned-on-every-request-on-postgresql).
- **Two SQL Server backend integration tests fail by design.** One asserts that the collection and
  extension inserts of a creating transaction allocate a version each. The other asserts that a stamp-only
  re-firing of the root trigger evaluates the `UPDATE(column)` guard; with the marker that re-firing returns
  before the guard. They are the only two: the whole project ran with the prototype (1,729 passed, 14
  failed, 1 skipped), and the other 12 failures, in document-cache mutex and change-data-capture tests,
  fail on `main` too on this machine.
- **23 direct-SQL cases, SQL Server only:** no-op, collection insert, update and delete, two documents,
  multi-document statements, savepoint rollbacks, root delete, identity cascade. No extension table, no root
  insert and no projection work.
- **6 direct-SQL cascade cases, both engines, `main` and stage 1:** the numbered rows of the table above.
- **Key-change rows in a cascade, both engines, `main` and stage 1:** a session renamed in direct SQL, with
  three course offerings and two sections of one of them. Each of the six documents gets one key-change
  row, with the old key values, the new key values and the document's final version. That also holds when
  one course offering was stamped earlier in the transaction (7 versions, 6 rows). Stage 1 equals `main`.
- **A root that tracks no key changes, both engines, `main` and stage 1:** the `SchoolId` of a school
  changed in direct SQL. Neither build writes a tracked-change row. After a change of the school's name in
  the same transaction, `main` allocates a second version and stage 1 does not.
- **6 direct-SQL marker cases, both engines, `main` and stage 1:** the rename of a session with no, one and
  three course offerings, and of a class period held by no, one and three bell schedules, each followed
  by a change to a collection row of the renamed document.
- **Other direct-SQL cases:** one statement over two roots (both engines), one transaction over two
  databases (SQL Server), and marker values set by the session (PostgreSQL, stage 1 only).
- **Through the API, both engines:** a PUT that renames a session and adds a row to one of its collections,
  for a session with one course offering and with three.
- **PostgreSQL backend integration project**, stage 1 build on PostgreSQL for Linux: 1,495 tests passed,
  none failed, 31 were skipped. It has no counterpart of the two SQL Server tests that fail.

### Alternatives measured

**The API stamps first and sets the marker ("stage 2").** Not better: 1,284 and 1,301 requests/s against
1,325 and 1,370 for stage 1 on SQL Server. It saves about 0.2 ms of statement CPU per update and spends it
again on its own stamp block.

**A leaner SQL Server trigger body** (scalar variables instead of the table variables, one packed session
value). It removes the rest of the `tempdb` log (824 to 16 bytes per request). The throughput gain is at the
edge of the spread between blocks, and it adds a second code path to every trigger:

| 8 workers, on top of A and B | Requests/s | SQL Server CPU per request |
| --- | --- | --- |
| Stage 1 | 1,347 | 2.88 ms |
| Leaner trigger | 1,406 (+4%) | 2.59 ms |
| Stamp triggers disabled | 1,688 (+25%) | 1.94 ms |

**A cheaper per-statement check.** The best form saves about 4 microseconds per trigger firing, under 1% of
throughput. About half of the check's cost is the firing itself, which no design with a trigger per table
removes.

**The ceiling: every stamp trigger disabled.** Not a shippable state, because no change is stamped and no
tombstone is written. The first campaign measured it on both engines (Docker, where a slow log flush holds
throughput down; 5 blocks per build):

| 8 workers, requests/s | `main` | Stage 1 | Stage 2 | Stamp triggers disabled |
| --- | --- | --- | --- | --- |
| PostgreSQL | 499 | 540 | 528 | 578 |
| SQL Server | 258 | 318 | 323 | 342 |

- Stage 1 recovers 51% of what disabling the triggers gains on PostgreSQL and 72% on SQL Server; stage 2
  recovers 36% and 77%.
- Natively on SQL Server, on top of A and B, disabling the triggers gave +14-18% over stage 1 in one session
  and +25% in another. The native runs did not repeat the disabled-triggers build on PostgreSQL.

**The ODS shape** (stamp triggers on root tables only, with the API touching the root on every write) was
not built. The disabled-triggers build is its upper bound, since the ODS shape still stamps once per write.
It also stops stamping direct SQL changes to collection and extension rows, which the ticket rules out.

## DMS against the ODS/API

"Stage 1 + B" also contains the sequence-cache change (defect D), which has no effect on native storage.

| 8 workers, requests/s | ODS/API | `main` | Stage 1 | Stage 1 + B |
| --- | --- | --- | --- | --- |
| SQL Server | 2,489 | 611 | 685 | 1,362 |
| PostgreSQL | 2,649 | 1,251 | 1,500 | 1,755 |

| Database CPU per request under load | ODS/API | `main` | Stage 1 | Stage 1 + B |
| --- | --- | --- | --- | --- |
| SQL Server | 1.03 ms | 8.82 ms | 7.66 ms | 2.70 ms |
| PostgreSQL | 1.19 ms | 3.71 ms | 2.65 ms | 1.97 ms |

Latency in milliseconds, one request at a time, median / p95 over the five blocks:

| SQL Server | ODS/API | `main` | Stage 1 | Stage 1 + B |
| --- | --- | --- | --- | --- |
| Create, root only | 1.51 / 1.77 | 1.66 / 2.11 | 1.74 / 2.08 | 1.82 / 2.20 |
| Create with collections | 4.47 / 5.23 | 5.21 / 6.99 | 3.85 / 4.78 | 3.66 / 5.18 |
| Update, root only | 1.14 / 1.35 | 1.34 / 1.75 | 1.37 / 1.73 | 1.36 / 1.73 |
| Update, one collection | 1.89 / 2.45 | 2.57 / 3.17 | 2.54 / 3.11 | 2.11 / 2.76 |
| Update, many collections | 2.11 / 2.57 | 3.39 / 4.18 | 2.86 / 3.50 | 2.42 / 3.07 |
| Update replacing rows | 1.86 / 2.31 | 3.00 / 3.71 | 2.71 / 3.37 | 2.24 / 2.84 |
| Identity cascade | 3.73 / 11.63 | 2.91 / 6.98 | 2.94 / 3.97 | 2.94 / 3.78 |

| PostgreSQL | ODS/API | `main` | Stage 1 | Stage 1 + B |
| --- | --- | --- | --- | --- |
| Create, root only | 1.32 / 1.58 | 1.41 / 1.94 | 1.47 / 1.94 | 1.46 / 2.09 |
| Create with collections | 3.81 / 5.36 | 4.98 / 6.72 | 4.04 / 5.00 | 3.78 / 5.16 |
| Update, root only | 1.01 / 1.30 | 1.40 / 1.96 | 1.40 / 1.80 | 1.44 / 2.08 |
| Update, one collection | 2.29 / 2.90 | 2.78 / 3.83 | 2.86 / 3.58 | 2.33 / 3.05 |
| Update, many collections | 2.66 / 3.30 | 3.49 / 4.34 | 3.10 / 3.87 | 2.58 / 3.39 |
| Update replacing rows | 2.40 / 3.00 | 3.22 / 4.09 | 2.96 / 3.60 | 2.47 / 3.22 |
| Identity cascade | 3.42 / 56.0 | 2.98 / 55.2 | 3.07 / 47.4 | 3.23 / 50.2 |

Under load, 8 workers alternating a create with collections and an update of many collections, median / p95
in milliseconds:

| 8 workers | ODS/API | `main` | Stage 1 | Stage 1 + B |
| --- | --- | --- | --- | --- |
| SQL Server, create | 3.61 / 4.50 | 14.44 / 26.23 | 11.93 / 23.10 | 7.03 / 8.93 |
| SQL Server, update | 2.48 / 3.23 | 10.00 / 17.18 | 9.69 / 18.78 | 4.26 / 5.70 |
| PostgreSQL, create | 3.42 / 4.59 | 6.56 / 8.58 | 4.95 / 7.16 | 4.88 / 7.19 |
| PostgreSQL, update | 2.25 / 3.08 | 5.78 / 7.98 | 5.15 / 7.69 | 3.57 / 5.39 |

- One at a time, the fixed build equals the ODS/API on PostgreSQL except for root-only writes. On SQL Server
  it is faster on creates with collections and identity cascades, and 0.2-0.4 ms slower on updates and
  root-only creates.
- In a later session the ODS/API's one-at-a-time updates on SQL Server were 0.7-0.9 ms slower than in this
  table, and no cause was found. Treat differences under 1 ms on one-at-a-time updates as unresolved.
- Under load the fixed build's latency rises to nearly twice its one-at-a-time value on SQL Server and by
  30-40% on PostgreSQL. The ODS/API's stays within 20% of it, in either direction.
- The p95 of the identity cascade on PostgreSQL is about 50 ms on every system, the ODS/API included. That
  was not investigated.

## Defects found

### Defect A: write parameter declarations on SQL Server

The two write binding sites set only `Value` on each parameter, so `SqlClient` declares a string as
`nvarchar(<length of the value>)`. The parameter list is part of SQL Server's plan-cache key. Each new
combination of string lengths in a write therefore compiles the whole batch again: about 30 ms of CPU, for
plans of 5 to 26 MB.

The workload's payloads had near-constant string lengths, which hid this. Padding five non-key strings to
random lengths gave:

| SQL Server, 8 workers, requests/s | Uniform lengths | Varied lengths |
| --- | --- | --- |
| ODS/API | 2,489 | 2,468 |
| DMS `main` | 611 | 171 |
| DMS with stage 1 and B | 1,362 | 146 |
| DMS with stage 1, B and a fixed-size prototype | 1,301-1,370 | 1,339-1,373 |

- At 146 requests/s SQL Server compiled 1.08 times per request and spent 32 ms of CPU per request.
- PostgreSQL is unaffected.
- [DMS-1563](https://edfi.atlassian.net/browse/DMS-1563) fixed the same defect for filtered reads only, and
  is in the measured base.
- The DMS-1236 Query Store capture of 2026-10-28 shows the same signature on writes: `nvarchar(19)` and
  `nvarchar(20)` variants of one lookup, compiled hundreds of times.
- Not solved by the fix: every payload shape is its own multi-megabyte plan. The workload's shapes made
  about 250 plans and 600 MB of plan cache. Whether many resources times many shapes fits was not tested.

### Defect B: nested collection index order

A nested collection table's only support index for its parent foreign key is
`(ParentCollectionItemId, <Root>_DocumentId)`. Hydration filters these tables by `<Root>_DocumentId` alone,
so no index can seek and every hydration scans each nested table. The write path hydrates the current
document before every PUT. The scan cost 1.7 ms of CPU per statement at about 8,000 rows and grows with the
table.

Leading the index with the root-scope locator columns took SQL Server from 685 to 1,362 requests/s and
PostgreSQL from 1,500 to 1,755.

The prototype reorders the index on 35 tables of the DS 5.2 fixture, 38 with TPDM. In the sample fixture it
reorders 41 and adds an index on three collection-aligned extension tables, whose foreign key was covered
by a unique constraint and had no support index of its own.

At 200,000 documents the difference is far larger, on both engines and for reads as well:

| 200,000 documents with collections | SQL Server, `main` | With the fixes | PostgreSQL, `main` | With the fixes |
| --- | --- | --- | --- | --- |
| GET by id, ms | 175 | 1.19 | 149 | 1.17 |
| One create or update, ms | 141-143 | 2.5-3.5 | 175-181 | 2.8-3.2 |
| Loading the documents, requests/s | 69 (334 at the start, under 20 at the end) | 1,066 | 119 (1,272 at the start, under 20 at the end) | 1,594 |

### Defect C: unstable natural-key lookup plan

On a POST, DMS looks for an existing document by natural key in one statement that nests a subquery for every
reference and descriptor of the key: `WHERE root.A = (SELECT ...) AND root.B = (SELECT ...)`. SQL Server may
combine them in any order. PostgreSQL evaluates the subqueries first and seeks once, so it is not affected.

- **On the collection workload** it hit about 11 of 52 SQL Server blocks: a seek on the first key column of
  the natural-key index, then a filter over every row of that parent. Throughput was then 840-1,255
  requests/s instead of about 1,340.
- **On a populated table it is the normal case.** Loading a million attendance events, the lookup cost
  0.5-0.7 ms per POST with A, B and stage 1 in place, and up to 20 ms on `main`, where defect A gives each
  attendance category its own plan. The ODS/API's existence check costs 0.016 ms. The captured plan reads the
  event table twice (by student, and by category, date and school) and hash-joins the results.
- **It came with the removal of `dms.ReferentialIdentity`.** On the commit before the removal the same load ran
  at 2,607 requests/s and stayed flat; on the removal commit, 1,826 and falling.

A prototype assigns each reference and descriptor lookup to a batch-local variable first, and then searches
the root table with plain values on every key column. It passed the SQL Server API integration suite.

The prototype splits one statement into several, and under read committed snapshot isolation each statement
reads its own snapshot. A referenced document whose identity change commits between a lookup and the search
therefore makes the POST find a document whose natural key is no longer the request's. Checked with two
sessions on stand-in tables that use the capture's lock hints, not through the API:

| A referenced document is renamed | `main` | Prototype | Prototype with the key re-checked in the search |
| --- | --- | --- | --- |
| and committed before the POST | No document | No document | No document |
| and still uncommitted when the POST's statement starts | The renamed document | The renamed document | The renamed document |
| and committed between the lookup and the search | Cannot happen | The renamed document | No document |

`main` already has the middle case: its statement reads its snapshot, waits for the document lock and returns
the row. The prototype adds the last one, and the re-check removes it.

The re-check leaves a second case. When the requested key moves to another referenced document that
already has a dependent with the request's key, the correct target is that dependent. Same method, 15
cases, and 8 more for the corrected one-statement form beside `main`:

| The key moves to another referenced document, and the move commits | `main` | Prototype with the re-check | One statement, forced order |
| --- | --- | --- | --- |
| before the POST | Updates the dependent (200) | Updates the dependent (200) | Updates the dependent (200) |
| between the lookup and the search | Cannot happen | No target, then identity conflict (409) | Cannot happen |
| between the search and the reference resolution | No target, then 409 | No target, then 409 | No target, then 409 |

- With the re-check the POST finds no target, takes the create path, resolves the reference to the new
  holder of the key and fails on the natural-key constraint: a 409 for a key that exists. `main` gives that
  409 too, but only for a move that commits later, between its search and its reference resolution.
- So the prototype adds no outcome, but it adds a window: the gap between its lookups and its search.
- **One statement with a forced join order closes it.** The lookups become one-row derived tables, the root
  table follows as a scalar subquery, and `OPTION (FORCE ORDER)` keeps the lookups ahead of the root table
  and the root table ahead of `dms.Document`. With read committed
  snapshot isolation on, which every database here had, one statement reads one snapshot, as `main` does.
  It matched `main` in four cases run beside it.
- **The root table must not be joined to the lookups.** Joined, a natural key that matches two root rows
  is assigned without an error, where `main` fails with error 512 and an existing test pins that. The
  first one-statement form the spike timed had that fault. The figures below are for the corrected form.
- Timed in SQL on StudentSchoolAttendanceEvent at 1.1 million rows, in three runs of 20,000 lookups and
  nothing else, that statement takes 11 microseconds and 11 page reads. In the same runs the prototype's
  statements take 15 microseconds (through the API, 30-60) and today's statement about 615 microseconds
  and 34 page reads. Its plan seeks the natural-key index on every key column, also for the seven other
  resources it was compiled for.
- Adding the hint to today's statement instead does not work: `dms.Document` then comes first and is
  scanned, at 7.7-7.9 ms per lookup.
- It is not built into the API: no suite and no load ran with it. DMS-1724 requires one statement, so that
  the change adds no outcome and no window, describes both forms, and names the tests.

The re-check was built into the prototype and measured on SQL Server, on the five resources below at a
million rows and on the collection workload:

- It adds 1-3 microseconds of database CPU to the search on a create and about 5 on a POST of an existing
  document. The whole lookup stays at 30-60 microseconds on the loaded table, where the build without the
  prototype spent 370-1,040.
- Throughput is unchanged: 3,060 against 3,042 requests/s over eight million-row pairs, and 1,382 against
  1,349 over four pairs of the collection workload. Single pairs range from 8% lower to 14% higher; the
  three that differed most were repeated in the opposite order and then differed by under 1%.
- The search statement was compiled once per load on every resource. Its plan, captured on
  StudentSchoolAttendanceEvent, is one seek on the natural-key index with every key column, then one
  primary-key seek per re-checked reference, which runs only when a document was found. A create reads 2-3
  pages from the first rows to the millionth.
- The SQL Server API integration suite passes with it.
- The prototype re-checks document references only. The API never changes a descriptor's namespace or code
  value, but direct SQL can, so DMS-1724 covers descriptors too. Re-checking them as well cost up to 2
  microseconds more per create and 4-8 more per POST of an existing document, in one block on each of two
  resources.

| SQL Server, million-row load, requests/s | ODS/API | DMS with A, B and stage 1 | With the prototype | Lookup per POST, ms |
| --- | --- | --- | --- | --- |
| StudentSchoolAttendanceEvent | 5,988 | 2,200 | 2,936 | 0.71 -> 0.04 |
| StudentProgramAttendanceEvent | 6,209 | 2,083 | 3,012 | 0.72 -> 0.05 |
| StudentSectionAttendanceEvent | 5,857 | 2,226 | 3,117 | 0.52 -> 0.04 |
| Grade | 5,935 | 2,602 | 2,783 | 0.08 -> 0.05 |
| StudentSectionAssociation | 6,092 | 2,935 | 2,908 | 0.04 -> 0.03 |

- With the prototype the attendance loads no longer slow down as the table grows, and a POST of an existing
  document on the loaded table takes 1.6-1.8 ms instead of 2.1-2.5.
- Without the prototype the result is not stable from run to run. In a later campaign the same build loaded
  StudentSectionAttendanceEvent at 584 requests/s, with 6.4 ms per POST in the lookup.
- Nothing measured got slower: the two resources whose plan was already good, a nearly empty table
  (3,344 against 3,512 requests/s over three pairs), the collection workload under load (1,355 against 1,368
  over eight pairs) and PostgreSQL (unchanged SQL).
- Not settled: one "create with collections" request took 4.11 ms without and 4.21 ms with the prototype over
  eight pairs. Runs of both builds range from 3.8 to 4.5 ms, and the prototype's own statements add 0.012 ms.
- Two alternatives do not work. `FORCESEEK` naming three or more key columns is rejected for this statement,
  and `OPTION (LOOP JOIN)` made the lookup slower.
- What is left after the fix is the fixed cost per request: attendance is still about 50% behind the ODS/API,
  like the other root-only resources.

### Defect D: sequence cache on SQL Server

`CREATE SEQUENCE` is emitted without a cache size. With `CACHE 100000`, Docker Desktop went from 277 to 362
requests/s, because each cache refill waits for a slow log flush there. On native storage there is no
measurable effect, so no story is drafted.

### Defect E: reference lookup planned on every request on PostgreSQL

Story: [DMS-1727](DMS-1727-pgsql-reference-lookup-plan.md).

Every write that has references resolves them in one prepared statement that reads typed arrays through
`unnest(...)`. PostgreSQL costs an array of unknown length at 10 elements, so its cached plan looks dearer
than a plan for the actual one to five keys, and it plans the statement again on every execution: 0.32 ms of
planning for 0.05 ms of execution on a school attendance event, about 30% of that request's database
time. The lookup against `dms.ReferentialIdentity` that this statement replaced was planned every time too.
The design's performance validation used batches of 64 to 4,096 references, where the cached plan is used.

A prototype wraps the statement in `SET LOCAL` commands that force the cached plan and disable hash join,
merge join and sequential scan for that statement only. The second part matters: a plan cached while a
referenced table is small is a sequential scan, and it scans the whole table after the table has grown, until
the next `ANALYZE`. With the three settings off the only plan left is an index probe per key.

| PostgreSQL, million-row load, requests/s | ODS/API | DMS with A, B, C and stage 1 | With the prototype |
| --- | --- | --- | --- |
| StudentSchoolAttendanceEvent | 7,087 | 3,125 | 3,581 |
| StudentProgramAttendanceEvent | 7,040 | 2,946 | 3,492 |
| StudentSectionAttendanceEvent | 6,994 | 3,211 | 3,630 |
| StudentSectionAssociation | 7,048 | 3,315 | 3,690 |
| Grade | 6,590 | 2,614 | 3,246 |

- Database CPU per request falls from 0.94-1.40 ms to 0.68-0.81 ms. A create, an update or a POST of an
  existing document on the loaded table is 0.2-0.5 ms faster; deletes do not resolve references and do not
  change.
- The collection workload gains too, 1,757 against 1,853 requests/s over four pairs, although PostgreSQL
  already used a cached plan there: the pinned index-probe plan is cheaper than the one it chose.
- **A load that starts with a tiny referenced table.** With every event's student created just before it,
  today's behaviour falls from about 1,500 to about 1,000 events/s over the first 35 seconds and recovers
  when autovacuum analyzes the table. Forcing the cached plan without the three settings does the same. The
  prototype stays flat at about 1,950.
- **Repeated on PostgreSQL for Linux** (a container, with asynchronous commit so that throughput follows CPU,
  two runs per cell at 200,000 rows): `StudentSchoolAttendanceEvent` 1,767 against 2,002 requests/s and
  `Grade` 1,555 against 1,877, with database CPU per request 1.58 against 1.12 ms and 2.04 against 1.25 ms.
  Planning the statement costs 0.21-0.31 ms there, the cached plan 0.02 ms. The start-of-load slowdown
  appears on Linux too, and the prototype removes it.
- PostgreSQL sometimes keeps a cached plan for a resource by itself. In one earlier Linux run `Grade` did so
  and showed no difference; with the prototype the cost is the same in every run.
- The prototype passed the PostgreSQL API integration suite in two of three full runs. One run had one
  failure, a paged descriptor read that answered 500; it did not recur and is not explained.
- The prototype sets the four settings back with `TO DEFAULT`. That loses a value the session or the
  transaction had set before the lookup, for the rest of that transaction (checked in psql). DMS-1727
  requires the earlier values to be kept.
- Forcing the cached plan for the whole role was tried first: 4,311 against 3,694 requests/s in one block
  of school attendance writes. It was not taken further, because it changes how every statement on the
  connection is planned and leaves the stale plan.
- Not measured: a single document with hundreds of references to one small table, where a hash join could
  beat the pinned plan; and relationship-based authorization.

## Reads

Measured once, on loaded tables: `StudentSchoolAttendanceEvent` at a million rows and
`StudentEducationOrganizationAssociation` with its 24 collection rows at 200,000 documents. DMS has A, B, C,
E and stage 1; `dms.DocumentCache` is off, its default. Median milliseconds for one request, ODS/API then DMS:

| Read | Attendance, SQL Server | Attendance, PostgreSQL | Collections, SQL Server | Collections, PostgreSQL |
| --- | --- | --- | --- | --- |
| GET by id | 0.47 / 0.80 | 0.37 / 0.67 | 0.54 / 1.19 | 0.50 / 1.17 |
| Page of 25, first pages | 2.81 / 1.91 | 1.45 / 5.01 | 7.66 / 3.98 | 6.76 / 283 |
| Page of 500 | 26.5 / 8.6 | 13.2 / 11.5 | 45.9 / 40.8 | 41.5 / 311 |
| Page of 25 half-way into the table | 647 / 61 | 154 / 18.1 | 110 / 16.5 | 44.6 / 279 |
| Filter by student | 1.19 / 1.77 | 0.89 / 5.08 | 0.74 / 1.91 | 0.63 / 277 |
| Filter by the whole key, one document | 0.65 / 2.37 | 0.53 / 5.09 | 0.72 / 1.89 | 0.63 / 273 |

With 8 workers, requests per second, ODS/API then DMS:

| Load | Attendance, SQL Server | Attendance, PostgreSQL | Collections, SQL Server | Collections, PostgreSQL |
| --- | --- | --- | --- | --- |
| GET by id | 15,518 / 6,894 | 18,623 / 8,205 | 12,834 / 4,890 | 13,963 / 5,698 |
| Pages of 25 | 586 / 1,860 | 4,454 / 722 | 439 / 1,195 | 772 / 23 |

- **GET by id** takes DMS about twice as long. It sends 7 statements for a root-only document and 26 for one
  with collections; the ODS/API reads one row that holds the serialized document.
- **On SQL Server, pages and filters are as fast as the ODS/API's or faster.** Deep pages are 7 to 10 times
  faster, because the ODS/API pages over a random uuid. Filters are 0.6 to 1.7 ms slower.
- **On PostgreSQL, every page or filter request costs time proportional to the resource's total size**, even
  when it returns one document: 5 ms for the root-only resource, about 280 ms for the documents with
  collections. See [Page reads on PostgreSQL](#page-reads-on-postgresql-covered-by-dms-1521) below.
- SQL Server showed a similar scan only on small tables (27 ms for the descriptor projection at 16,000
  documents, 0.09 ms at 200,000). That was not investigated.
- None of the recommended changes slows a read. Defect B's fix is what makes the DMS numbers above possible
  for documents with nested collections (see [defect B](#defect-b-nested-collection-index-order)).
- Not measured: authorization, `dms.DocumentCache` switched on, change queries, total counts.

### Page reads on PostgreSQL: covered by DMS-1521

This is not a new defect, and no story follows from this spike.
[DMS-1521](../DMS-1521/keyset-temp-table-findings.md) found it and decided the fix. The temporary table that
holds a page's document ids has no statistics, so PostgreSQL assumes about two thousand ids and scans every
table joined to it. [DMS-1694](../DMS-1521/DMS-1694-resource-hydration-without-keyset-temp-table.md)
(resources) and [DMS-1695](../DMS-1521/DMS-1695-descriptor-get-many-without-keyset-temp-table.md)
(descriptors) remove the temporary table on PostgreSQL. DMS-1521 keeps an `ANALYZE` of the table in reserve
as an interim fix, to be filed only if DMS-1694 slips.

What the measurements here add:

- **Root-only resources are affected too**, while their tables are small enough for a scan to look cheap. A
  page of 25 attendance events takes 50 ms at 200,000 rows; at a million rows the planner already uses the
  index. DMS-1521 measured a resource with collections.
- **If the interim fix is ever needed, analyze only the table's `Ordinal` column.** That gives the planner
  the row count without a histogram of the ids. With the histogram it picks a merge join for pages near the
  start of a table, which is slower. Through the API on PostgreSQL for Linux, `ANALYZE "page" ("Ordinal")`
  took a page of 25 from 117 to 12 ms for documents with collections at 48,000 documents and from 50 to 6 ms
  for attendance events at 200,000 rows, and left it at 7.5-7.7 ms at a million rows.
- **PostgreSQL on Windows** spends 4-5 ms on the first planning after an `ANALYZE` of a temporary table,
  against 0.14 ms on Linux, so a page that was already fast gets slower there (5.2 to 8.9 ms).

## What the remaining gap is made of

SQL Server CPU per request, DMS with A, B and stage 1 against the ODS/API: 2.66 ms and 1.13 ms. The 1.53 ms
between them:

| Part | ms per request |
| --- | --- |
| Stamping | 0.63 |
| Reading the current document (19 collection SELECTs; the ODS/API reads one row holding the serialized aggregate) | 0.27 |
| Reference and descriptor resolution (the ODS/API caches these ids in the API) | 0.21 |
| The writes themselves | 0.20 |
| Compiles and statistics refreshes | 0.13-0.2 |
| Everything else | 0.08 |

- Three quarters of the difference in statement CPU is support work (reads and lookups), not writes.
  PostgreSQL has the same shape.
- A create's 24 collection rows make 43 index entries in the ODS and 109 in DMS, but matching the ODS's
  indexes exactly is worth at most 0.1-0.2 ms per write.
- DMS waits 0.64 ms per request on page latches and the ODS 0.03 ms, because DMS clusters collection rows on
  a sequential id. `OPTIMIZE_FOR_SEQUENTIAL_KEY` halved the waits and did not change throughput at 8 workers.
- In the API process, one sampled profile points at claim-set matching, JSON path parsing on every call,
  batch SQL text rebuilt per request, and separate round trips for `BEGIN TRANSACTION` and `COMMIT`.

Estimate, not measured: caching descriptor ids, JSON paths, the claim lookup and the batch text, and folding
`BEGIN` and `COMMIT` into the batches, is worth about 1,650-1,750 requests/s on SQL Server, and about 1,950
with no stamping cost at all. The ODS/API does 2,489. Parity under load on SQL Server is not reachable with
ticket-sized changes on this setup.

## Other questions answered

- **Bringing back `dms.ReferentialIdentity`: not needed.** On the collection workload, the commit that removed
  it (`4d0e65ef1`) and its parent gave 1,252 and 1,151 requests/s on PostgreSQL (1,228 without one outlier
  block) and 573 and 579 on SQL Server. The reference lookup is not cheaper with the table, identity cascades
  are 0.5-0.8 ms slower with it, and it costs 129-138 bytes per document. Its one benefit was a single-seek
  target lookup on POST. The lookup that replaced it is where defect C comes from, and on a populated SQL
  Server table that did cost speed; the fix for C gets it back without the table.
- **Other schema changes: small.** A stored aggregate like the ODS's `AggregateData` would save at most the
  0.27 ms of the current-state read. `dms.DocumentCache` is not that feature: it is off by default, filled
  after the write commits, and read only by GET responses, so enabling it can only add work to a write.
- **Relationship-based authorization: costs each system 4-7% and leaves the gap where it was.** With the same
  rules on both systems the ODS/API went from 2,485 to 2,386 requests/s on SQL Server and from 2,728 to 2,589
  on PostgreSQL. DMS with A, B and stage 1 went from 1,347 to 1,259 and from 1,964 to 1,880.
- **The DMS-1236 campaign showed a smaller gap because nothing there was saturated.** The cost per request is
  the same in both: SQL Server CPU per write was 3.21-3.56 ms for DMS against 1.65 ms for the ODS/API there,
  and 2.66 against 1.13 here. There throughput followed latency, a round trip cost about 0.5 ms and DMS makes
  fewer, and most documents were small.

## Ticket acceptance criteria

Where each criterion of DMS-1575 stands. "Not done" means the spike has no result for it.

1. **Baseline with the DMS-1019 harness and the Volume tests, both engines.** Not done as written. The spike
   measured with its own load driver on one machine ([Method](#method)); the Volume test was not rerun.
   Reported per scenario: versions allocated, stamp-trigger and enqueue-trigger executions, `dms.Document`
   updates and log bytes ([stage 1](#stage-1-one-stamp-per-document-per-transaction)), and median and p95
   latency ([DMS against the ODS/API](#dms-against-the-odsapi)). Not reported: p99, deadlock retries (no
   request failed) and dead tuples.
2. **A ceiling with the triggers disabled on both engines.** Done on SQL Server, natively and on Docker. On
   PostgreSQL on Docker only ([Alternatives measured](#alternatives-measured)).
3. **Current stamp behavior per table shape and dialect, with its guards.** Done:
   [Current behavior](#current-behavior).
4. **Marker prototype on both dialects, proven with integration coverage.** The prototype exists on both
   engines and was measured through the API. The spike wrote no integration test; DMS-1723 carries each
   proof as an acceptance criterion:
   - one version and one execution of the enqueue trigger per API write: measured for creates and for
     updates that keep the key, with the projection disabled. Two kinds of identity-changing PUT allocate
     two versions (DMS-1723, open points 4 and 5);
   - root version equal to the document version: the 23 direct-SQL cases on SQL Server, and every
     direct-SQL case that stage 1 lists for both engines;
   - a cascade stamps every referencing document exactly once: met for a document reached through one
     table, root or collection, as on `main`. **Not met** for a document reached through two of its tables
     by statements that touch several documents; see
     [stage 1](#stage-1-one-stamp-per-document-per-transaction);
   - a cascade writes the expected key-change rows with the old values: met in direct SQL on both engines,
     for a session whose rename changes the key of three course offerings and two sections. Not checked
     through the API;
   - direct SQL on root, collection and nested collection rows: checked on SQL Server. Extension rows were
     not checked, and on PostgreSQL only the cases that stage 1 lists for both engines were;
   - the representation-restamp utility: its existing backend tests pass with the prototype on both engines
     (22 tests each; one more on SQL Server fails on `main` too). A stamp-only update of the root's mirror
     columns was not tested on its own;
   - root-delete tombstone order: one root delete checked (one version, one tombstone); the order itself
     not tested;
   - the trailing `ContentVersion` read and its `DocumentCacheEnqueueOutcome`: not tested on its own. The
     API integration suites pass.
5. **SQL Server token source.** Decided: no persisted token. The marker lives in the session context and is
   keyed by `CURRENT_TRANSACTION_ID()`. Whether those ids repeat after a restart does not matter, because
   session context does not outlive the connection and a hit also needs the version check.
6. **Whether the no-op rule moves to C#.** It does not. The comparison stays in the triggers, and a firing
   that hits the marker skips it. The cases where the API's comparison and the database's differ (collation,
   trailing spaces, precision) were not listed, because nothing depends on the API's comparison.
7. **The marker check stays a primary-key seek on a new database and after statistics move.** Not captured
   (see [Not verified](#not-verified)). DMS-1723 requires it as a test.
8. **`tempdb` log bytes and transactions per SQL Server variant.** Done:
   [stage 1](#stage-1-one-stamp-per-document-per-transaction).
9. **Each secondary optimization measured on its own.** One of six was:
   - a one-column guard on the root re-firing: not measured. With stage 1 a create no longer re-fires the
     root trigger (23 to 12 stamp-trigger executions), and the re-firing left in an update returns early;
   - comparing values only after a marker miss: stage 1 does this in every trigger but the PostgreSQL root
     trigger, which compares first. Dropping the comparison, and the `EXCEPT` and `IS DISTINCT FROM` forms:
     not measured;
   - row-level instead of statement-level collection triggers on PostgreSQL: not measured;
   - skipping the document stamp on a root delete: not measured;
   - removing the table variables on SQL Server: measured as the
     [leaner trigger body](#alternatives-measured), +4%;
   - re-firing of the identity triggers: `dms.ReferentialIdentity` has since been removed; the
     abstract-identity triggers were not measured, and the workload's resource has none.

   After the ceiling and the leaner body showed that all remaining stamp work is worth 14-25% on SQL Server
   at most, the time went to defects A, B, C and E. The first three cost more than that; E costs 11-24% on
   PostgreSQL loads of root-only resources.
10. **Affected tests and design statements.** DMS-1723 lists the tests and passages that change, and those
    the ticket named that do not.
11. **Comparison with the ODS shape, with numbers.** Not built. Its upper bound is the disabled-triggers
    build ([Alternatives measured](#alternatives-measured)).
12. **Implementation tickets.** Five stories, listed at the top. C# write-path stamping and a token protocol
    need no ticket, because stage 1 changes only the triggers.

## Not verified

- No golden fixture or unit test was updated for any prototype, and no test suite was run for A or B alone.
  The prototype for C passed the SQL Server API integration suite on top of A, B and stage 1. In
  `Backend.Tests.Unit` the prototypes for C and E fail 4 and 12 tests that pin SQL text.
- Defect A, stage 2 and the trigger alternatives are single blocks or 2-3 repeats, not campaigns. The
  million-row results for defects C and E are one block per cell. The build with A, B and stage 1 together
  was not campaigned.
- For defect C: a referenced document changing identity during a POST was checked on stand-in tables only
  (see defect C). The re-check built into the prototype was measured and passed the integration suite, but
  was not put through the two-session check. What the API does after it has found a renamed document was
  read from the code, not run. The data is synthetic (every student has an event every day). The
  one-statement form was timed and compiled in SQL only: it is not built into the API, and the seven other
  resources it was compiled for had empty or nearly empty tables and NULL parameter values. Its
  two-session cases are key moves only, and nothing ran with read committed snapshot isolation off.
- For stage 1: no measurement ran with the projection enabled. No direct-SQL case covers an extension
  table. The 23 behaviour cases ran on SQL Server only; on PostgreSQL the direct-SQL cases are those that
  stage 1 lists for both engines. The plan of the marker's version check was not captured; it is one
  lookup by primary key and costs about 2 microseconds.
- The read results and the 200,000-document results for defect B are one block per cell. The two `main`
  blocks behind them ended with errors in one read phase after their measurements were taken.
- The `dms.ReferentialIdentity` comparison covers one resource type and a database that fits in memory.
- The ODS/API's correctness with DMS's Npgsql settings was checked only as zero failed requests.
- Not tested: API and database on separate machines, or a database larger than memory.

## Prototypes

No prototype code is in the repository. The stage 1 prototype and its 23-case behaviour check are attached
to [DMS-1723](https://edfi.atlassian.net/browse/DMS-1723). The prototypes for A and B are about 20 and 30
lines, and DMS-1721 and DMS-1722 describe them under "Implementation guidance". The prototype for C (five
files, about 130 lines) and the key re-check as a second patch (two files) are attached to
[DMS-1724](https://edfi.atlassian.net/browse/DMS-1724); its one-statement form exists only as SQL, in the
raw results. The prototype for E (one file, about 50 lines) is attached to
[DMS-1727](https://edfi.atlassian.net/browse/DMS-1727).

The load driver, the test harness and the raw results are not in the repository either. They are attached
to [DMS-1575](https://edfi.atlassian.net/browse/DMS-1575) as two archives that unpack into one folder:

- `DMS-1575-perf-tools.zip`: the load driver, the harness, the runner and analysis scripts, one patch per
  measured build with its base commit, and a README with the commands for every campaign and check.
- `DMS-1575-raw-results.zip`: the result of every block, with its log and analysis files, and the SQL
  experiments with their output.
