# DMS-1723: Stop stamping a document once per statement

## Summary

Every table of a resource has a stamp trigger. Each statement that changes a collection or extension row
allocates a new version, updates `dms.Document` and rewrites the root's stamps, so one API write allocates up
to 12 versions. Make the generated `*_Stamp` triggers stamp a document once for the consecutive statements
of a transaction: the first stamp records a marker, and later firings in the same transaction that touch
only that document return without stamping.

- **Engines:** PostgreSQL and SQL Server.
- **Kind of change:** generated DDL (triggers). No new column and no change to the C# write path. Writes made
  directly in SQL are still stamped.
- **Evidence:** [DMS-1575 findings, stage 1](stamp-trigger-findings.md#stage-1-one-stamp-per-document-per-transaction).
  Versions per write went from up to 12 to 1, and a write load from 611 to 685 requests/s on SQL Server and
  from 1,251 to 1,500 on PostgreSQL. The prototype is attached to
  [DMS-1723](https://edfi.atlassian.net/browse/DMS-1723) as `stamp-once-per-transaction.patch`.
- **Limit:** the marker holds one document. Every API create is stamped once, and so is every update apart
  from two kinds of identity-changing PUT (open points 4 and 5). A transaction that alternates between
  documents, a multi-document statement and an identity cascade get no more stamps than today, and mostly
  the same number (see the design).

## Design: a transaction-scoped marker

- **PostgreSQL.** Transaction-local settings `dms.stamped_document` and `dms.stamped_version`. A firing is
  already stamped when the marker names its document and `dms."Document"."ContentVersion"` still equals the
  marker version.
- **SQL Server.** Session-context keys `dms.MarkerTransactionId`, `dms.MarkerDocumentId` and
  `dms.MarkerContentVersion`, separate from the stamp clock's keys. A firing is already stamped when the
  transaction id equals `CURRENT_TRANSACTION_ID()`, every row of `inserted` and `deleted` belongs to the marker
  document, and a primary-key seek on `dms.Document` confirms the version.
- **The SQL Server marker must also name its database.** Session context belongs to the connection, and one
  transaction can change two DMS databases. Add the database (`DB_ID()`) to the marker and require it for a
  hit. The prototype does not: with two identically built databases, a document changed in the second was
  not stamped, because the first database had left a marker with the same document id and the second
  document already held that version. PostgreSQL is not affected; a session there has one database.
- **The version check.** On SQL Server it is required: session context survives a rollback to a savepoint,
  and comparing against `dms.Document` is what makes that safe. PostgreSQL rolls transaction-local settings
  back with the savepoint, so that case cannot arise there. Keep the check on PostgreSQL as well, so that
  the marker is never trusted without the row agreeing.
- **A firing that writes a tracked-change row always allocates a fresh version.** Tombstones and key changes
  are keyed by `ChangeVersion` alone. Every root delete writes a tombstone. An identity change writes a
  key-change row only on a root that tracks key changes.
- **Roots that do not track key changes.** Of the 138 root tables of Data Standard 5.2, 19 write a tombstone
  on delete and nothing on an identity change, on both engines and on `main`: the subclasses of
  `EducationOrganization` and `GeneralStudentProgramAssociation`, for example `School`. The API does not
  change their identity; direct SQL can. No row needs a version of its own there, so such a change is
  stamped like a change of any other column: once per transaction, and not again on a marker hit. The
  prototype does this: with a school's name changed first, a change of its `SchoolId` in the same
  transaction allocated no second version on either engine, where `main` allocates one. Their tombstones
  stay as they are.
- **A firing that allocates a version for one document records it as the marker**, also when it allocated
  that version for a key-change row. Otherwise the statements after it would stamp again. A root delete
  records nothing.
- **The marker holds one document.** A firing that stamps several documents takes today's set-based path
  and records no marker. That is the case for a statement over collection rows of several documents on both
  engines, and for a statement over several roots on SQL Server. A document is therefore stamped again when
  another document is stamped in between (A, B, A allocates three versions), and by each multi-document
  statement that touches it. `main` makes every one of those stamps too. Exactly one stamp per document in
  those cases would need a set of all documents stamped in the transaction, which this story does not add.
- **A statement over several roots on PostgreSQL.** The root trigger there fires once per row, so the
  statement records a marker for each root in turn and leaves the marker of the last one. A later change of
  that root in the transaction is not stamped again; a later change of the other roots is. The spike ran
  it: two versions for two roots, then none for the root stamped last and one for the other. On SQL Server
  the same statements allocate two, one and one.
- **Identity cascades.** A document that a cascade reaches through one table, root or collection, is
  stamped once, as on `main`. A document reached through two of its tables is stamped once when the cascade
  statements touch only that document, and once per table when they touch several, as on `main`. The spike
  checked both on both engines (see the findings).

## Scope

**In scope**

- Stamp-trigger rendering in `RelationalModelDdlEmitter` for both dialects: root, collection, nested
  collection and extension tables.
- Five points the prototype left open. Each needs a decision, an implementation and a test:
  1. **A root INSERT trusts an existing version.** If the `dms.Document` row was inserted in an earlier
     transaction, the root insert records that committed version as the marker and later child changes in the
     transaction are not stamped. Only manual or bulk SQL can do this. Record the marker only when the
     document row was created in the same transaction.
  2. **Version timing.** The version is allocated at the first stamp of the transaction, not at its last
     statement, so a long transaction commits a lower version later than today. Check this against the
     change-query watermark and snapshot reads with concurrent transactions, and document the result.
  3. **PostgreSQL marker values that the triggers did not write.** The triggers write the two settings
     transaction-local; a value that a session sets itself with `SET` outlives its transaction. A
     non-numeric value makes every stamp trigger fail on a cast: treat an unreadable marker as absent. A
     value that names a document and that document's current version suppresses its next stamp. The spike
     ran that on the prototype: a school's version stayed at 22 through a change of its name, and went to
     31 without the session values. Only SQL that writes these settings can cause either. Decide whether a
     hit must also match the transaction, as on SQL Server, for example through a third setting that holds
     `pg_current_xact_id()`.
  4. **An identity-changing PUT that also removes collection rows allocates two versions.** The API deletes
     collection rows before it updates the root. The delete stamps the document, and the root update then
     allocates a second version for its key-change row. This follows from the statement order and the
     prototype's code and was not run. Accept it, or let a key-change firing reuse a version that no
     tracked-change row carries yet.
  5. **On PostgreSQL an identity cascade replaces the marker of the document being written.** The root
     trigger there fires before the row is updated and records the marker. The cascade then fires the stamp
     triggers of the referencing documents, and they record their own. That happens when the cascade
     reaches a document through its root, and when it reaches exactly one document through a collection
     table. A later statement of the same request on the renamed document is then stamped again. Through
     the API, a PUT that renames a session and adds a row to one of its collections allocates one version
     more than it changes documents (3 for 2, and 5 for 4), as on `main`. On SQL Server the renamed
     document still holds the marker after the cascade in the six marker cases the spike ran (see the
     test requirements), and the same PUT allocates one version per document. Accept it, or change the
     marker so that a cascade cannot replace it, for example by keeping the marker of the first document
     a transaction stamps. That was not built, and it would give up the saving for a document a cascade
     reaches through two of its tables.
- Regenerated golden DDL for every authoritative fixture set, both dialects.
- The design-document edits below.

**Out of scope**

- The `dms.Descriptor` stamp trigger, unless the same rule applies with no further design.
- The C# write path, the alternatives the spike rejected, and any change to what counts as a representation
  change.
- One stamp per document across multi-document statements and cascades.

## Design documents to update

| Document | Section | Edit |
| --- | --- | --- |
| `change-queries.md` | Concrete-resource version mirror, invariants 3, 5 and 6 | Invariant 3 says one sequence value per affected document per trigger fire. Restate it per transaction for single-document firings and keep "never twice in one fire". Add the marker contract, the version check, the tracked-change exception, and the alternatives the spike rejected ([the ticket's proposal](stamp-trigger-findings.md#the-tickets-proposal) and [those measured](stamp-trigger-findings.md#alternatives-measured)) |
| `change-queries.md` | Concrete-resource version mirror, the paragraph "The mirror `ContentVersion` default is a non-null sentinel" | It says that updates, deletes, child writes and `_ext` writes allocate a fresh version. Add the marker exception |
| `change-queries.md` | "Triggers that populate the `tracked_changes*` tables", the `TR_Grade_Stamp` excerpt | Its first comment says that child and `_ext` INSERT rows still flow through `affectedDocs`, and the invariant 6 guard is the first check it shows. Add the marker exit ahead of the guard and correct the comment: those rows stamp nothing in a transaction that has already stamped the document |
| `update-tracking.md` | Stamping rules, "Stamp updates" | One content stamp per document per transaction; when the version is allocated; the multi-document case |
| `change-queries.md` | Concrete-resource version mirror, the paragraph "Every SQL Server `*_Stamp` trigger owner stamp takes its timestamp from a transaction-stable clock" | It gives the restamps of a creating write's child and `_ext` inserts as the reason for the shared clock. Those restamps no longer happen. Keep the clock, and give the stamps that remain as its reason: a tracked-change row after an earlier stamp, and a document stamped again after another |
| `update-tracking.md` | "Initialization on insert" | It says that child and extension inserts allocate a fresh version, also in the creating transaction. In the creating transaction a statement that touches only the new document now allocates nothing. Its notes say that FK-cascade updates must cause stamping. That stays true for every document a cascade reaches; add the marker rule: a cascade firing allocates no further version only when the marker still names the document it reaches, the firing touches only that document, and it writes no key-change row. Otherwise it stamps as today |

Read and not affected:

- `09-change-version-mirror-model.md`: client DML still never sets the mirror columns.
- `transactions-and-concurrency.md` and `cdc/0001-relational-cdc-projector-and-sources.md`, "Transactional
  Enqueue": SQL Server still needs nested triggers, and the enqueue trigger still records every version
  change. It fires once per write instead of once per statement.
- `GetMaxChangeVersionTests` advances the sequence itself, and `Given_Mssql_DeadlockGraphSignatures` parses
  hand-written graphs. Neither depends on the trigger bodies.

## Acceptance criteria

1. A create or an update of one document through the API allocates exactly one `ContentVersion`, whatever the
   number of collection and extension tables it changes, and fires the projection-enqueue trigger once. This
   includes an identity-changing PUT: its root update allocates the version its key-change row carries, and
   no later statement allocates another. Open points 4 and 5 are the two exceptions, until they are
   decided.
2. After commit, `<root>.ContentVersion` equals `dms.Document.ContentVersion` for every document, and every
   stamp in one transaction carries the same `ContentLastModifiedAt`.
3. A statement that changes no stored value allocates nothing and leaves the stamps unchanged. That includes
   a stamp-only update of the root's mirror columns, and the representation-restamp utility works unchanged.
4. A firing that writes a tracked-change row allocates a fresh version and writes the row with it, also when
   the document was already stamped in the transaction. That is every root delete, and an identity change
   of a root that tracks key changes. An identity change of a root that does not track them writes no row,
   as on `main`, and is stamped like any other change (see the design). Every delete writes its tombstone,
   and the collection rows a root delete cascades to do not move the version past the root's tombstone.
5. After `ROLLBACK` to a savepoint that contained a document's stamp, the next change to that document in the
   transaction is stamped again.
6. A statement that changes rows of several documents stamps each of them once. Two documents changed
   alternately in one transaction (A, B, A) both end with a mirror equal to their document version, and the
   transaction allocates three versions. After a statement that changes several roots, a later change of
   any of those roots is stamped again, except, on PostgreSQL, a change of the root whose marker the
   statement left. After a statement that changes collection rows of several documents, a later change of
   any of those documents is stamped again on both engines.
7. The marker that the triggers record never carries into another transaction on the same connection,
   including a pooled connection that is not reset. Open point 3 covers values that a PostgreSQL session
   sets itself. On SQL Server the marker never carries into another database either: a transaction that
   changes the same document id in two DMS databases stamps the document in each, also when the second
   document already holds the version the first was given.
8. The same rules hold for SQL issued directly against a root, collection, nested collection or extension
   (`_ext`) table, without the API: the owning document is stamped once, its version change reaches the
   projection-enqueue trigger, and a root delete or identity change writes the tracked-change row that
   criterion 4 names for its root.
9. An identity cascade stamps a referencing document once when it reaches the document through one table,
   root or collection. When it reaches the document through two of its tables, it stamps the document once
   if the cascade statements touch only that document, and no more often than `main` otherwise. Every
   key-change row is written with the old values.
10. Through the API with the projection enabled, a write that changes several tables queues projection work
    once, and the trailing `ContentVersion` read in `RelationalWriteSecondCommandPhase` returns the final
    version and the correct `DocumentCacheEnqueueOutcome`.
11. On both engines the marker's version check reads `dms.Document` through a primary-key seek, on a newly
    provisioned database and on a loaded one.
12. Each of the five open points under Scope is decided, implemented and covered by a test.

## Test requirements

- **Golden fixtures**: regenerated; the diff is confined to stamp triggers.
- **Integration** (`Backend.Postgresql.Tests.Integration`, `Backend.Mssql.Tests.Integration`): one test per
  criterion 1 to 9 and 11, driven by direct SQL so that the triggers are tested without the API. The spike
  ran these cases in direct SQL; their scripts are in the archives attached to DMS-1575:
  - **23 behaviour cases**, SQL Server only (`make-stamp-behaviour-check.py`, also attached to this ticket).
    They have no extension-table, root-insert or projection case.
  - **Six cascade cases**, both engines, for the stamps of criterion 9: a class period held in the
    collection of one bell schedule, and of three; two class periods changed by one statement; a graduation
    plan that one student school association names in its root and in a collection, and one that two
    associations name that way; both plans changed by one statement.
  - **Two key-change cases**, both engines, for the key-change rows of criterion 9: the rename of a session
    that has three course offerings and two sections, alone and after one of the course offerings was
    stamped in the same transaction. Each document got one row with the old values, the new values and
    its final version.
  - **Six marker cases**, both engines, for open point 5: the rename of a session with no, one and three
    course offerings, and of a class period held by no, one and three bell schedules, each followed by a
    change to a collection row of the renamed document.
  - **Two cases on a root that tracks no key changes**, both engines, for criterion 4: the `SchoolId` of a
    school changed in direct SQL, alone and after a change of its name in the same transaction. With the
    prototype: no tracked-change row, and one version in each transaction.
  - **One statement over two roots**, both engines, for criterion 6, followed by a root change of each and
    a collection change of the root stamped last. The story's test also needs a collection change of the
    other root.
  - **Marker values set by the session**, PostgreSQL, for open point 3: both settings set with `SET` to a
    document's id and its current version, then a change of that document in a new transaction. With the
    prototype the change is not stamped.
  - **Two databases built alike**, SQL Server, for criterion 7: commit a change of one document in the
    second, then in one transaction change that document id in the first and in the second. It fails
    against the prototype.
- **Two existing SQL Server tests fail under the prototype.** Rewrite them; do not delete them:
  - `MssqlChildStampingCardinalityTests.It_keeps_creation_and_last_modified_equal_when_a_creating_transaction_inserts_children`
    asserts that the collection and extension inserts of a creating transaction allocate one version each.
    Under the new contract they allocate none.
  - `MssqlGeneratedDdlAuthoritativeSmokeTests.It_should_not_run_the_root_affected_docs_update_when_a_child_insert_re_fires_the_root_stamp_trigger`
    asserts that a stamp-only re-firing of the root trigger evaluates the `UPDATE(column)` guard of
    invariant 6 and does not run the stamping statement. With the marker, that re-firing returns before the
    guard. Keep both guard assertions for a re-firing without a marker hit, which a collection statement
    over two documents causes, and add an assertion for the marker exit.

  No other backend test is affected. With the prototype the whole SQL Server project has 12 more failures,
  in document-cache mutex and change-data-capture tests, and all 12 fail on `main` too on the spike's
  machine. The whole PostgreSQL project passes (1,495 passed, none failed, 31 skipped, on PostgreSQL for
  Linux). `PostgresqlChildStampingCardinalityTests` runs
  every statement in a transaction of its own, and the guard of invariant 6 is SQL Server only. Add the
  PostgreSQL counterpart of the first test above: collection and extension inserts in the transaction
  that creates the document allocate no version.
- **Concurrency**: the existing SQL Server deadlock and recursion coverage for stamp triggers stays green. The
  skip path must not scan or take update locks on `dms.Document` beyond the one seek.
- **API integration** (`Tests.Integration`, both engines): full suites pass, and one new case covers
  criterion 10. A second new case covers open point 5: a PUT that renames a document whose key cascades,
  and adds a row to one of that document's collections, asserting the versions allocated per document. The
  spike's first PostgreSQL run of the prototype hung after 824 tests and was not investigated; six later
  full runs of builds with the same trigger code completed. If a run hangs, capture the blocked sessions
  before stopping it.
- **Change queries**: a test that reads `availableChangeVersions` and the change-query endpoints while a
  multi-statement transaction is open, for open point 2.

## Implementation guidance (non-binding)

The attached prototype applies to `main` at `b9b12be24`. It changes `RelationalModelDdlEmitter.cs` and adds
`MssqlDocumentStampMarker.cs` and `PgsqlDocumentStampMarker.cs`. It implements the marker contract on both
engines and was measured through the API. It updated no fixture and no test, and it has the five open points.
Its SQL Server marker also lacks the database (see the design): that is a defect to fix, not a decision.
Its PostgreSQL marker trusts values that the triggers did not write (open point 3).

## Release and deployment

- Trigger DDL can be run again over an existing database: `CREATE OR ALTER TRIGGER` on SQL Server;
  `CREATE OR REPLACE FUNCTION`, then `DROP TRIGGER IF EXISTS` and `CREATE TRIGGER`, on PostgreSQL. No
  mapping-version bump is needed. A database with the old triggers stays correct and keeps stamping per
  statement; startup validation does not detect it. Say in the deployment notes how an existing database
  gets the new triggers: reprovisioning, or re-running the generated trigger DDL.
- PostgreSQL needs no server configuration: custom setting names with a prefix are accepted as placeholders,
  including on managed services.
- Rebuild the Minimal and Populated template packages on both engines and update consumer pins. Share that
  rebuild and the fixture regeneration with DMS-1722 if both land in the same release.
- Add an entry to the changelog of the release this ships in. Say in it that a write normally allocates one
  `ContentVersion` per document per transaction, and that consumers must not assume one per statement or
  per changed table.
