# DMS-1723: Stamp a document at most once per transaction

## Summary

Every table of a resource has a stamp trigger. Each statement that changes a row allocates a new version,
updates `dms.Document` and rewrites the root's stamps, so one API write allocates up to 12 versions. Make the
generated `*_Stamp` triggers stamp a document once per transaction: the first stamp records a marker, and
later firings in the same transaction that touch only that document return without stamping.

- **Engines:** PostgreSQL and SQL Server.
- **Kind of change:** generated DDL (triggers). No new column and no change to the C# write path. Writes made
  directly in SQL are still stamped.
- **Evidence:** [DMS-1575 findings, stage 1](stamp-trigger-findings.md#stage-1-one-stamp-per-document-per-transaction).
  Versions per write went from up to 12 to 1, and a write load from 611 to 685 requests/s on SQL Server and
  from 1,251 to 1,500 on PostgreSQL. The prototype is attached to
  [DMS-1723](https://edfi.atlassian.net/browse/DMS-1723) as `stamp-once-per-transaction.patch`.

## Design: a transaction-scoped marker

- **PostgreSQL.** Transaction-local settings `dms.stamped_document` and `dms.stamped_version`. A firing is
  already stamped when the marker names its document and `dms."Document"."ContentVersion"` still equals the
  marker version.
- **SQL Server.** Session-context keys `dms.MarkerTransactionId`, `dms.MarkerDocumentId` and
  `dms.MarkerContentVersion`, separate from the stamp clock's keys. A firing is already stamped when the
  transaction id equals `CURRENT_TRANSACTION_ID()`, every row of `inserted` and `deleted` belongs to the marker
  document, and a primary-key seek on `dms.Document` confirms the version.
- **The version check is required.** Session state survives a rollback to a savepoint; comparing against
  `dms.Document` is what makes that safe.
- **A firing that writes a tracked-change row always allocates a fresh version.** Tombstones and key changes
  are keyed by `ChangeVersion` alone.
- The marker holds one document. A statement that stamps several documents takes today's set-based path and
  records no marker.

## Scope

**In scope**

- Stamp-trigger rendering in `RelationalModelDdlEmitter` for both dialects: root, collection, nested
  collection and extension tables.
- Four points the prototype left open. Each needs a decision, an implementation and a test:
  1. **A root INSERT trusts an existing version.** If the `dms.Document` row was inserted in an earlier
     transaction, the root insert records that committed version as the marker and later child changes in the
     transaction are not stamped. Only manual or bulk SQL can do this. Record the marker only when the
     document row was created in the same transaction.
  2. **Version timing.** The version is allocated at the first stamp of the transaction, not at its last
     statement, so a long transaction commits a lower version later than today. Check this against the
     change-query watermark and snapshot reads with concurrent transactions, and document the result.
  3. **Malformed marker on PostgreSQL.** A non-numeric value in the settings makes every stamp trigger fail on
     a cast. Treat an unreadable marker as absent.
  4. **Roots without key-change tracking** (for example `School`) skip on a marker hit even when identity
     columns change. The contract allows it; confirm that it is wanted.
- Regenerated golden DDL for every authoritative fixture set, both dialects.
- The design-document edits below.

**Out of scope**

- The `dms.Descriptor` stamp trigger, unless the same rule applies with no further design.
- The C# write path, the alternatives the spike rejected, and any change to what counts as a representation
  change.

## Design documents to update

| Document | Section | Edit |
| --- | --- | --- |
| `change-queries.md` | Concrete-resource version mirror, invariants 3, 5 and 6 | Invariant 3 says one sequence value per affected document per trigger fire. Restate it per transaction for single-document firings and keep "never twice in one fire". Add the marker contract, the version check, the tracked-change exception, and the alternatives the spike rejected ([the ticket's proposal](stamp-trigger-findings.md#the-tickets-proposal) and [those measured](stamp-trigger-findings.md#alternatives-measured)) |
| `update-tracking.md` | Stamping rules, "Stamp updates" | One content stamp per document per transaction; when the version is allocated; the multi-document case |

## Acceptance criteria

1. A create or an update of one document through the API allocates exactly one `ContentVersion`, whatever the
   number of collection and extension tables it changes.
2. After commit, `<root>.ContentVersion` equals `dms.Document.ContentVersion` for every document, and every
   stamp in one transaction carries the same `ContentLastModifiedAt`.
3. A statement that changes no stored value allocates nothing and leaves the stamps unchanged.
4. A delete and an identity change each allocate a fresh version and write their tracked-change row with it,
   also when the document was already stamped in the transaction.
5. After `ROLLBACK` to a savepoint that contained a document's stamp, the next change to that document in the
   transaction is stamped again.
6. A statement that changes rows of several documents stamps each of them. Two documents changed alternately
   in one transaction both end with a mirror equal to their document version.
7. The marker never carries into another transaction on the same connection, including a pooled connection
   that is not reset.
8. The same rules hold for SQL issued directly against the tables, without the API.
9. The identity-cascade path allocates the same number of versions as on `main`.
10. Each of the four open points under Scope is decided, implemented and covered by a test.

## Test requirements

- **Golden fixtures**: regenerated; the diff is confined to stamp triggers.
- **Integration** (`Backend.Postgresql.Tests.Integration`, `Backend.Mssql.Tests.Integration`): one test per
  criterion 1 to 9, driven by direct SQL so that the triggers are tested without the API. The spike's 23
  cases are in `make-stamp-behaviour-check.py`, attached to the ticket (SQL Server only).
- **Two existing SQL Server tests encode the old behavior and fail under the prototype.** Rewrite them to the
  new contract; do not delete them:
  `MssqlChildStampingCardinalityTests.It_keeps_creation_and_last_modified_equal_when_a_creating_transaction_inserts_children`
  and
  `MssqlGeneratedDdlAuthoritativeSmokeTests.It_should_not_run_the_root_affected_docs_update_when_a_child_insert_re_fires_the_root_stamp_trigger`.
  Check `PostgresqlChildStampingCardinalityTests` for the same assumptions.
- **Concurrency**: the existing SQL Server deadlock and recursion coverage for stamp triggers stays green. The
  skip path must not scan or take update locks on `dms.Document` beyond the one seek.
- **API integration** (`Tests.Integration`, both engines): full suites pass. The spike's PostgreSQL run did
  not finish, so a complete PostgreSQL run is required here.
- **Change queries**: a test that reads `availableChangeVersions` and the change-query endpoints while a
  multi-statement transaction is open, for open point 2.

## Implementation guidance (non-binding)

The attached prototype applies to `main` at `b9b12be24`. It changes `RelationalModelDdlEmitter.cs` and adds
`MssqlDocumentStampMarker.cs` and `PgsqlDocumentStampMarker.cs`. It implements the marker contract on both
engines and was measured through the API. It updated no fixture and no test, and it has the four open points.

## Release and deployment

- Trigger DDL is emitted with `CREATE OR ALTER` and `CREATE OR REPLACE`, and no mapping-version bump is
  needed. A database with the old triggers stays correct and keeps stamping per statement; startup validation
  does not detect it. Say in the deployment notes how an existing database gets the new triggers:
  reprovisioning, or re-running the generated trigger DDL.
- PostgreSQL needs no server configuration: custom setting names with a prefix are accepted as placeholders,
  including on managed services.
- Rebuild the Minimal and Populated template packages on both engines and update consumer pins. Share that
  rebuild and the fixture regeneration with DMS-1722 if both land in the same release.
- Add an entry to the changelog of the release this ships in. `ContentVersion` values become sparser per
  write, and consumers must not assume one version per statement; say so.
