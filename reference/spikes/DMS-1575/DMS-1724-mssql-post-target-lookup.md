# DMS-1724: Resolve natural-key references before the POST target lookup on SQL Server

## Summary

On a POST, DMS looks for an existing document by natural key in one statement that nests a subquery for every
reference and descriptor in the key. SQL Server is free to combine them in any order. On a populated table it
chooses plans that seek on a prefix of the natural-key index, or read the root table twice and hash-join the
results, and the cost of every POST then grows with the table. Assign each reference and descriptor lookup to
a batch-local variable first, and search the root table with plain values on every key column.

- **Engines:** SQL Server. PostgreSQL evaluates the subqueries first already and is not changed.
- **Kind of change:** runtime SQL of the write path. No DDL, no `RelationalMappingVersion` bump.
- **Evidence:** [DMS-1575 findings, defect C](stamp-trigger-findings.md#defect-c-unstable-natural-key-lookup-plan).
  Loading a million attendance events went from 2,083-2,226 to 2,936-3,117 requests/s and stopped slowing as
  the table grew; the lookup went from 0.5-0.7 ms to 0.04 ms per POST. Resources whose plan was already good
  did not change.
- **Relation to the design:** `natural-key-resolution.md` keeps the inline-subselect predicate as the baseline
  and lists a contingency ladder. This story keeps the baseline predicate and its contract and changes only
  how SQL Server is given it, so it sits below rung 2. Rung 2 (capture through the resource's own `RefKey`)
  would need a new unique index on never-referenced resources, which the attendance events are.

## Scope

**In scope**

- `NaturalKeyCapturePredicateBuilder` and the SQL Server captured-target statement: every reference and
  descriptor lookup of the resource's own natural key, including a descriptor inside a reference's key, is
  assigned to a batch-local variable ahead of the capture statement. The root-table predicate then compares
  each key column with a parameter or one of those variables.
- The lookups stay inside the capture's logical statement: one result set, the same ordinal, no extra round
  trip, on the composite path and on the ordered-segments path.
- Consistency between the lookups and the capture. Today they are one statement and read one snapshot. As
  separate statements under read committed snapshot isolation they read different snapshots, so a
  referenced document's identity change can commit between them. This story must not add that case.
- Not in scope: `main` already returns a document whose key has changed when the identity change is still
  uncommitted as the capture statement starts. The statement reads its snapshot, waits for the document
  lock and returns the row. The requirement here is to be no worse than `main`.
- The variable names are reserved in the composite command like the carrier's own variables.
- Unit tests and database tests that assert or embed the SQL Server predicate text.
- The design-document edits below.

**Out of scope**

- The PostgreSQL statement text, and any key made of scalars only (both stay byte-identical).
- PUT and DELETE, which find their target by document id.
- The reference-resolution statement later in the same command, which repeats these lookups.
- Rungs 2 and 3 of the contingency ladder.

## Design documents to update

| Document | Section | Edit |
| --- | --- | --- |
| `natural-key-resolution.md` | POST upsert detection | Describe the SQL Server form: lookups assigned to batch-local variables, then the flat root predicate. State that the contract (miss, more than one match, statement order) is unchanged and where this sits against the contingency ladder |
| `natural-key-resolution.md` | Performance validation | Add that the inline form was measured on a populated table and why it is not used on SQL Server |

## Acceptance criteria

1. On SQL Server, for a resource whose natural key holds a reference or a descriptor, the POST capture
   statement compares every key column of the root table with a parameter or a variable, and reads the root
   table through one seek on `UX_<R>_NK` that uses every key column.
2. The capture statement's logical reads do not grow with the number of rows in the root table.
3. A lookup that matches more than one row fails the request. It never picks a row.
4. A reference or descriptor that does not exist yields no target, and the request reports it as before.
5. POST of a new document answers 201. POST of an existing document answers 200 with the stored document's
   id, on a small table and on a populated one.
6. Two concurrent POSTs of the same new natural key end as before: one document, and the existing conflict
   handling for the other request.
7. Splitting the lookups adds no case in which the capture returns a document whose natural key differs
   from the request's. When a referenced document's identity change commits after its variable was assigned
   and before the capture, the capture returns no target and the request continues as it does on `main`
   when no document matches. It cannot produce a duplicate either: `UX_<R>_NK` rejects it and the request
   follows the existing conflict handling.
8. Every logical statement still returns exactly one result set, and a POST create stays at two commands.
9. SQL for PostgreSQL, and for keys of scalars only on both engines, is byte-identical to before.

## Test requirements

- **Unit** (`Backend.Tests.Unit`): the predicate for a key with a concrete reference, an abstract reference,
  a descriptor, a descriptor inside a reference's key, key-unified columns, scalars only (unchanged), and a
  value no stored row can hold (no lookups emitted). The composite command: variable names reserved, one
  result set, command-count pins unchanged.
- **Database** (`Backend.Mssql.Tests.Integration`, `NaturalKeyLookupDatabaseTests`): adapt the tests that embed
  the predicate. Add one that loads enough rows to make a prefix seek visible and asserts flat logical reads
  for the capture statement; it fails when the change is reverted. Add the more-than-one-match and the
  missing-reference cases against real tables.
- **Concurrency** (`Backend.Mssql.Tests.Integration`), for criterion 7: two sessions, ordered by explicit
  signals. Session 1 runs the lookups. Session 2 changes the identity of a referenced document and commits;
  in a second case it also gives the old identity to another document. Session 1 then runs the capture and
  must get no target. The test fails against the prototype.
- **API integration** (`Tests.Integration`, both engines): full suites pass.

## Implementation guidance (non-binding)

The spike's prototype is attached to this ticket (`create-lookup-hoisted-references.patch`, five files, about
130 lines). It passed the SQL Server API integration suite and changed no unit test. A second patch on top of
it (`create-lookup-key-recheck.patch`, two files) adds the key re-check described below.

- The predicate builder returns `SET @v = (SELECT ...)` statements in front of the predicate, separated by a
  marker comment. `SET` with a scalar subquery keeps the more-than-one-row error; `SELECT @v = ...` would not.
- `CompositeRelationalWriteFirstPhase` (in `RelationalWriteFirstPhase.cs`) renames the parameters over the
  whole text, then splits it, and the SQL Server carrier emits the statements ahead of the capture `SELECT`.
- The first patch alone does not meet criterion 7. One way to meet it and keep the root predicate flat:
  repeat each reference's key comparison inside the capture statement, by primary key, as
  `EXISTS (SELECT 1 FROM <target> WHERE DocumentId = @v AND <key columns> = <parameters>)`. Holding locks
  on the referenced rows from the lookups would also work, but every POST would then lock the documents it
  references.
- That re-check was tried in two ways. On stand-in tables with the capture's lock hints it returned no
  target when the change committed in between, and behaved as `main` does when the change was still
  uncommitted. Built into the prototype (the second patch), it added 1-3 microseconds per create and about
  5 per POST of an existing document on million-row tables, and passed the SQL Server API integration
  suite. Its plan, captured on one attendance resource, still meets criteria 1 and 2: one seek on
  `UX_<R>_NK` with every key column, then one primary-key seek per re-checked reference, run only when a
  document was found. The built form was not raced with two sessions. Descriptor lookups need no re-check,
  because a descriptor's identity cannot change.
- Two alternatives fail: `FORCESEEK` naming three or more key columns is rejected for this statement (error
  8622), and `OPTION (LOOP JOIN)` made the lookup slower.

## Release and deployment

- No schema change and no reprovisioning. The change takes effect when the service is deployed.
- Add an entry to the changelog of the release this ships in.
