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
in SQL. **It can, with a change to the generated triggers alone.** The stamp triggers record which document
they already stamped in the current transaction and skip later firings for it. The API's write path does not
change, and the `StampToken` column the ticket proposed is not needed.

Measuring DMS against the ODS/API on the same machine found three defects that cost more than the stamps do.
Five changes are recommended, one story each:

| Change | Story | SQL Server, requests/s | PostgreSQL, requests/s |
| --- | --- | --- | --- |
| [A](#defect-a-write-parameter-declarations-on-sql-server). Declare SQL Server write parameters from the column, not the value | [DMS-1721](DMS-1721-mssql-write-parameter-declarations.md) | 146 -> about 1,350 when string lengths vary; no change when they do not | Not affected |
| [B](#defect-b-nested-collection-index-order). Lead the nested-collection support index with the root document id | [DMS-1722](DMS-1722-nested-collection-root-locator-index.md) | 685 -> 1,362 | 1,500 -> 1,755 |
| [Stage 1](#stage-1-one-stamp-per-document-per-transaction). Stamp a document at most once per transaction | [DMS-1723](DMS-1723-stamp-once-per-transaction.md) | 611 -> 685 | 1,251 -> 1,500 |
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
- DMS is at `df7e23425` (`main`, 2026-11-25). The ODS/API is built from its `main` branch with change queries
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

Today each statement that changes a root, collection or extension row fires that table's stamp trigger,
which allocates a version from `dms.ChangeVersionSequence`, updates `dms.Document` and rewrites the root's
stamps. The workload's create allocates 12 versions and its update 6.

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
session-context keys on SQL Server. A firing skips when the marker names its document and `dms.Document`
still holds the marker's version. Session state is not rolled back with a savepoint, and that version check
is what makes a rollback safe. A firing that writes a tracked-change row always allocates a fresh version.
[DMS-1723](DMS-1723-stamp-once-per-transaction.md) holds the full contract and the four points the prototype
left open.

| 8 workers | `main` | Stage 1 |
| --- | --- | --- |
| Versions allocated per write | up to 12 | 1 |
| SQL Server requests/s | 611 | 685 |
| PostgreSQL requests/s | 1,251 | 1,500 |
| PostgreSQL WAL bytes per request | 19,650 | 8,199 |

With the prototype the SQL Server API integration suite passes (1,143 tests). The PostgreSQL run did not
finish: 824 passed, two teardown timeouts, then a hang. Two SQL Server tests that assert one version per
statement fail by design. 23 direct-SQL cases were checked on SQL Server.

### Alternatives measured

**The API stamps first and sets the marker ("stage 2").** Not better: 1,284 and 1,301 requests/s against
1,325 and 1,370 for stage 1 on SQL Server. It saves about 0.2 ms of statement CPU per update and spends it
again on its own stamp block.

**A leaner SQL Server trigger body** (scalar variables, one packed session value). The gain is at the edge of
the spread between blocks, and it adds a second code path to every trigger:

| 8 workers, on top of A and B | Requests/s | SQL Server CPU per request |
| --- | --- | --- |
| Stage 1 | 1,347 | 2.88 ms |
| Leaner trigger | 1,406 (+4%) | 2.59 ms |
| Stamp triggers disabled | 1,688 (+25%) | 1.94 ms |

**A cheaper per-statement check.** The best form saves about 4 microseconds per trigger firing, under 1% of
throughput. About half of the check's cost is the firing itself, which no design with a trigger per table
removes.

Disabling every stamp trigger gave +14-18% in one session and +25% in another. That is the ceiling for
further stamp work on SQL Server, and it is not a shippable state. The ceiling was not measured on
PostgreSQL.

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

Median latency in milliseconds, one request at a time:

| SQL Server | ODS/API | `main` | Stage 1 | Stage 1 + B |
| --- | --- | --- | --- | --- |
| Create, root only | 1.51 | 1.66 | 1.74 | 1.82 |
| Create with collections | 4.47 | 5.21 | 3.85 | 3.66 |
| Update, root only | 1.14 | 1.34 | 1.37 | 1.36 |
| Update, one collection | 1.89 | 2.57 | 2.54 | 2.11 |
| Update, many collections | 2.11 | 3.39 | 2.86 | 2.42 |
| Update replacing rows | 1.86 | 3.00 | 2.71 | 2.24 |
| Identity cascade | 3.73 | 2.91 | 2.94 | 2.94 |

| PostgreSQL | ODS/API | `main` | Stage 1 | Stage 1 + B |
| --- | --- | --- | --- | --- |
| Create, root only | 1.32 | 1.41 | 1.47 | 1.46 |
| Create with collections | 3.81 | 4.98 | 4.04 | 3.78 |
| Update, root only | 1.01 | 1.40 | 1.40 | 1.44 |
| Update, one collection | 2.29 | 2.78 | 2.86 | 2.33 |
| Update, many collections | 2.66 | 3.49 | 3.10 | 2.58 |
| Update replacing rows | 2.40 | 3.22 | 2.96 | 2.47 |
| Identity cascade | 3.42 | 2.98 | 3.07 | 3.23 |

- One at a time, the fixed build equals the ODS/API on PostgreSQL except for root-only writes. On SQL Server
  it is faster on creates with collections and identity cascades, and 0.2-0.4 ms slower on updates and
  root-only creates.
- In a later session the ODS/API's one-at-a-time updates on SQL Server were 0.7-0.9 ms slower than in this
  table, and no cause was found. Treat differences under 1 ms on one-at-a-time updates as unresolved.
- Under load DMS latency doubles (7.03 ms for a create, 4.26 ms for an update on SQL Server) and the
  ODS/API's does not (3.61 and 2.48 ms).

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

| SQL Server, million-row load, requests/s | ODS/API | DMS with A, B and stage 1 | With the prototype | Lookup per POST, ms |
| --- | --- | --- | --- | --- |
| StudentSchoolAttendanceEvent | 5,988 | 2,200 | 2,936 | 0.71 -> 0.04 |
| StudentProgramAttendanceEvent | 6,209 | 2,083 | 3,012 | 0.72 -> 0.05 |
| StudentSectionAttendanceEvent | 5,857 | 2,226 | 3,117 | 0.52 -> 0.04 |
| Grade | 5,935 | 2,602 | 2,783 | 0.08 -> 0.05 |
| StudentSectionAssociation | 6,092 | 2,935 | 2,908 | 0.04 -> 0.03 |

- With the prototype the attendance loads no longer slow down as the table grows, and a POST of an existing
  document on the loaded table takes 1.6-1.8 ms instead of 2.1-2.5.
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

## Not verified

- No golden fixture or unit test was updated for any prototype, and no test suite was run for A or B alone.
  The prototype for C passed the SQL Server API integration suite on top of A, B and stage 1. In
  `Backend.Tests.Unit` the prototypes for C and E fail 4 and 12 tests that pin SQL text.
- Defect A, stage 2 and the trigger alternatives are single blocks or 2-3 repeats, not campaigns. The
  million-row results for defects C and E are one block per cell. The build with A, B and stage 1 together
  was not campaigned.
- For defect C: a referenced document changing identity between the variable assignments and the capture
  was not tested, and the data is synthetic (every student has an event every day).
- The read results and the 200,000-document results for defect B are one block per cell. The two `main`
  blocks behind them ended with errors in one read phase after their measurements were taken.
- The `dms.ReferentialIdentity` comparison covers one resource type and a database that fits in memory.
- The ODS/API's correctness with DMS's Npgsql settings was checked only as zero failed requests.
- Not tested: API and database on separate machines, or a database larger than memory.

## Prototypes

No prototype code is in the repository. The stage 1 prototype and its 23-case behaviour check are attached
to [DMS-1723](https://edfi.atlassian.net/browse/DMS-1723). The prototypes for A and B are about 20 and 30
lines, and DMS-1721 and DMS-1722 describe them under "Implementation guidance". The prototype for C (five
files, about 130 lines) is attached to [DMS-1724](https://edfi.atlassian.net/browse/DMS-1724). The prototype for E (one
file, about 50 lines) is attached to [DMS-1727](https://edfi.atlassian.net/browse/DMS-1727). The load driver, the test harness and the raw results are not in the
repository either.
