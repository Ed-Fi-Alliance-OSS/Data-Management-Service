# DMS-1724: Resolve natural-key references before the POST target lookup on SQL Server

## Summary

On a POST, DMS looks for an existing document by natural key in one statement that nests a subquery for every
reference and descriptor in the key. SQL Server is free to combine them in any order. On a populated table it
chooses plans that seek on a prefix of the natural-key index, or read the root table twice and hash-join the
results, and the cost of every POST then grows with the table. Make SQL Server resolve each reference and
descriptor first and then search the root table with one seek on every key column, and keep the lookup
reading one snapshot as it does today.

- **Engines:** SQL Server. PostgreSQL evaluates the subqueries first already and is not changed.
- **Kind of change:** runtime SQL of the write path. No DDL, no `RelationalMappingVersion` bump.
- **Evidence:** [DMS-1575 findings, defect C](stamp-trigger-findings.md#defect-c-unstable-natural-key-lookup-plan).
  With a prototype that assigns the lookups to variables, loading a million attendance events went from
  2,083-2,226 to 2,936-3,117 requests/s and stopped slowing as the table grew; the lookup went from 0.5-0.7
  ms to 0.04 ms per POST. Resources whose plan was already good did not change. Timed in SQL on the same
  table, one statement with a forced join order costs less than the prototype's statements.
- **Relation to the design:** `natural-key-resolution.md` keeps the inline-subselect predicate as the baseline
  and lists a contingency ladder. This story keeps the baseline predicate and its contract and changes only
  how SQL Server is given it, so it sits below rung 2. Rung 2 (capture through the resource's own `RefKey`)
  would need a new unique index on never-referenced resources, which the attendance events are.

## Scope

**In scope**

- `NaturalKeyCapturePredicateBuilder` and the SQL Server captured-target statement: SQL Server evaluates
  every reference and descriptor lookup of the resource's own natural key, including a descriptor inside a
  reference's key, before it reads the root table, and reads the root table through one seek that uses every
  key column.
- The capture stays one logical statement: one result set, the same ordinal, no extra round trip, on the
  composite path and on the ordered-segments path.
- Consistency between the lookups and the search of the root table. Today they are one statement and read
  one snapshot. The change must not alter what a POST does when the identity of a document or descriptor it
  references changes at the same time. Lookups run as statements of their own read different snapshots
  under read committed snapshot isolation and do alter it (see the guidance).
- Unit tests and database tests that assert or embed the SQL Server predicate text.
- The design-document edits below.

**Out of scope**

- Two cases `main` has already; both stay as they are. When an identity change is still uncommitted as the
  capture statement starts, the statement reads its snapshot, waits for the document lock and returns a
  document whose key has changed. When a change commits between the capture and the reference resolution
  later in the same command, the request can end with an identity conflict (409).
- The PostgreSQL statement text, and any key made of scalars only (both stay byte-identical).
- PUT and DELETE, which find their target by document id.
- The reference-resolution statement later in the same command, which repeats these lookups.
- Rungs 2 and 3 of the contingency ladder.

## Design documents to update

| Document | Section | Edit |
| --- | --- | --- |
| `natural-key-resolution.md` | POST upsert detection | Describe the SQL Server form: how the lookups are made to run first, and the single seek on the root table. State that the contract (miss, more than one match, statement order, one snapshot) is unchanged and where this sits against the contingency ladder |
| `natural-key-resolution.md` | Performance validation | Add that the inline form was measured on a populated table and why it is not used on SQL Server |

## Acceptance criteria

1. On SQL Server, for a resource whose natural key holds a reference or a descriptor, the POST capture reads
   the root table through one seek on `UX_<R>_NK` that uses every key column. Every lookup of a referenced
   table or descriptor is a seek too, including a lookup that another lookup depends on (a descriptor inside
   a reference's key).
2. The capture's logical reads do not grow with the number of rows in the root table.
3. A lookup that matches more than one row fails the request. It never picks a row.
4. A reference or descriptor that does not exist yields no target, and the request reports it as before.
5. POST of a new document answers 201. POST of an existing document answers 200 with the stored document's
   id, on a small table and on a populated one.
6. Two concurrent POSTs of the same new natural key end as before: one document, and the existing conflict
   handling for the other request.
7. The change adds no outcome and no window. Whenever a concurrent identity change commits (of a referenced
   document or, in direct SQL, of a descriptor), the POST selects the same target and ends the same way as
   `main` does when the change commits at that moment. In particular:
   - it selects no document whose natural key differs from the request's, apart from the case `main` has
     (see Out of scope);
   - when the requested key has moved to another referenced document that already has a dependent with
     the request's key, and the move committed before the capture started, the POST updates that
     dependent and answers 200. It does not take the create path and answer 409.
8. Every logical statement still returns exactly one result set, and a POST create stays at two commands.
9. SQL for PostgreSQL, and for keys of scalars only on both engines, is byte-identical to before.

## Test requirements

- **Unit** (`Backend.Tests.Unit`): the SQL text for a key with a concrete reference, an abstract reference,
  a descriptor, a descriptor inside a reference's key, key-unified columns, scalars only (unchanged), and a
  value no stored row can hold (no lookups emitted). The composite command: one result set, command-count
  pins unchanged.
- **Database** (`Backend.Mssql.Tests.Integration`, `NaturalKeyLookupDatabaseTests`): adapt the tests that embed
  the predicate. Add one that loads enough rows to make a prefix seek visible and asserts flat logical reads
  for the capture; it fails when the change is reverted. Add one that reads the cached plan of a key with a
  descriptor inside a reference and asserts a seek on the root table and on every lookup table. Add the
  more-than-one-match and the missing-reference cases against real tables.
- **Concurrency** (`Backend.Mssql.Tests.Integration`), for criterion 7: two sessions, ordered by explicit
  signals. Each case asserts the selected target and the response.
  - Session 2 moves the requested key from the referenced document to another one that has a dependent
    with the request's key, and commits before session 1's capture starts. Session 1 must update that
    dependent (200). If the lookups are statements of their own, place the commit between them and the
    capture: that is where the prototype answers 409, with and without its re-check.
  - The same with a descriptor's code value changed in direct SQL.
  - As a pin of today's behavior: the change still uncommitted when the capture starts.
- **API integration** (`Tests.Integration`, both engines): full suites pass.

## Implementation guidance (non-binding)

The spike tried two forms. The first meets criterion 7 and was timed in SQL only. The second is the
attached prototype: it was measured through the API and does not meet criterion 7.

**One statement with a forced join order.** Each lookup is a one-row derived table, the root table is joined
to them, and `OPTION (FORCE ORDER)` keeps that order:

```sql
SELECT ... FROM (SELECT (<descriptor lookup>) AS c1) k1
CROSS APPLY (SELECT (<reference lookup, which may use k1.c1>) AS c2) k2
INNER JOIN <root> root ON root.<key column> = k1.c1 AND root.<key column> = k2.c2 AND root.<scalar> = @p
INNER JOIN dms.Document d WITH (UPDLOCK, ROWLOCK) ON d.DocumentId = root.DocumentId
WHERE d.ResourceKeyId = @resourceKeyId
OPTION (FORCE ORDER)
```

- It is one statement and reads one snapshot. In the four two-session cases the spike ran with it, on
  stand-in tables, it selected the same target and ended the same way as `main`. All four move the
  requested key to another referenced document.
- Timed in SQL on `StudentSchoolAttendanceEvent` at a million rows, in a loop of 20,000 lookups and nothing
  else: 11-12 microseconds and 11 page reads per lookup over three runs with all lookups in one derived
  table, and 13 microseconds in one run of the chained form shown above. In the same loop the prototype's
  statements took 15-17 microseconds and today's statement 676 microseconds and 35 page reads. The plan
  is a chain of nested loops over seeks, ending in one seek on `UX_<R>_NK` with every key column.
- Rewritten by script for seven other resources (keys with an abstract reference, a descriptor, a
  descriptor inside a reference's key, two references), every statement compiled and sought the
  natural-key index on every key column. Chain the lookups with `CROSS APPLY` as above: with a dependent
  lookup nested inside the lookup that uses it, one referenced table was scanned.
- A scalar subquery keeps the more-than-one-row error. The reference resolver already uses
  `OPTION (FORCE ORDER)` on SQL Server.
- Not done: it is not built into the API, so no suite and no load ran with it. The seven resources were
  compiled on empty or nearly empty tables; only the attendance table was loaded.

**The attached prototype: lookups assigned to variables** (`create-lookup-hoisted-references.patch`, five
files, about 130 lines, and `create-lookup-key-recheck.patch` on top of it, two files). It produced the
figures under Evidence and passed the SQL Server API integration suite. It updated no unit test; four that
pin the SQL text fail with it.

- The predicate builder returns `SET @v = (SELECT ...)` statements in front of the predicate, separated by a
  marker comment. `CompositeRelationalWriteFirstPhase` (in `RelationalWriteFirstPhase.cs`) renames the
  parameters over the whole text, then splits it, and the SQL Server carrier emits the statements ahead of
  the capture `SELECT`.
- The first patch alone can select a document whose key is no longer the request's, when a referenced
  document's identity change commits between a lookup and the capture.
- The second patch repeats each reference's key comparison inside the capture, by primary key, as
  `EXISTS (SELECT 1 FROM <target> WHERE DocumentId = @v AND <key columns> = <parameters>)`. It then selects
  no such document. But when the key has moved to another referenced document that has the dependent, it
  finds no target, takes the create path and answers 409. `main` answers 409 for that move only when it
  commits later, between the capture and the reference resolution.
- The re-check added 1-3 microseconds per create and about 5 per POST of an existing document on
  million-row tables. Its plan, captured on one attendance resource, is one seek on `UX_<R>_NK` with every
  key column, then one primary-key seek per re-checked reference, run only when a document was found.
- It re-checks document references only. The API never changes a descriptor's `Namespace` or `CodeValue`,
  but nothing in the database prevents it and the descriptor stamp trigger handles such a change, so
  criterion 7 covers descriptors. The prototype's switch re-checks them too (`DMS1575_NK_RECHECK=all`); in
  one block on each of two resources that cost up to 2 microseconds more per create and 4-8 more per POST
  of an existing document.
- To meet criterion 7 this form would also have to keep the looked-up rows from changing until the capture,
  for example with locks, and every POST would then lock the documents it references.

Two alternatives fail on today's statement: `FORCESEEK` naming three or more key columns is rejected (error
8622), and `OPTION (LOOP JOIN)` made the lookup slower.

## Release and deployment

- No schema change and no reprovisioning. The change takes effect when the service is deployed.
- Add an entry to the changelog of the release this ships in.
