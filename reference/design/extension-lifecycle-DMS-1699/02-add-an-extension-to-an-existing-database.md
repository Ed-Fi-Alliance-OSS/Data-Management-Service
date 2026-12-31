---
jira: not filed
source_spike: DMS-1699
points: 2 (suggested)
depends_on: story 01
---

# Story: Add an Extension to an Existing Database

## TL;DR

Today an operator who adds an extension must create a new database and load all the data again.
This story adds a command that adds the extension's tables to the existing database and keeps the data, as the ODS/API does.

## Description

This story adds `api-schema-tools ddl extend`.
The command changes one database, in one transaction, and refuses any change that it cannot prove safe.

**In this story:** new extensions only, when no existing id moves.
This is enough for DMS-1711, if Sample and Homograph are added in the same run.

**Not in this story:** a change to an installed extension, and any change that moves ids.
The command refuses both. Story 03 adds the id move, and stories 04 and 05 add updates.
The rules of the table model check that only an update can trigger are in story 04.
For example, it refuses Homograph on a database that already has Sample, because that moves 7 ids.

**On Data Standard 5.2, this story is not enough.**
The default deployment and the published templates contain TPDM, so adding an extension whose name starts with `A` to `S` moves the 33 ids of TPDM and is refused.
Version 8.2 therefore needs story 03 too.

The design is in [design.md](./design.md):
[Change Rules](./design.md#change-rules-d1) (checks 2 and 3),
[The Command](./design.md#the-command-d2),
[Transaction Steps](./design.md#transaction-steps-d3),
[DMS Must Be Stopped](./design.md#dms-must-be-stopped-d5),
[CDC](./design.md#cdc-d6) and
[Refusals](./design.md#refusals).

## Acceptance Criteria

**Command**

- `ddl extend` accepts `--schema`, `--connection-string`, `--dialect`, `--timeout`, `--dry-run`, `--reference-connection-string` and `--offline-writer-admission`.
- Without `--offline-writer-admission closedAndDrained`, it stops before it writes. `--dry-run` does not need the option.
- `--dry-run` prints the new tables, the changes to existing tables, the refused differences and the extra objects, and leaves the DMS database as it was. It uses the reference database, like a real run, but takes no locks.
- It finds the starting schema by hash, and then runs the preflight of `ddl provision` with it. The preflight compares the stored seed hash, the count, and the rows of `dms.ResourceKey` and `dms.SchemaComponent`, and requires the rows of `dms.DataStoreIdentity` and `dms.DocumentCacheState`.
- The tool looks for the target first. A database that already has the target schema is a success, and nothing is written. The same preflight and the comparison of the real tables run there too. If they do not match, the command refuses and lists the differences.

**Transaction**

- All changes to the database are in one transaction, in the order of the design. Any error before the commit leaves the database as it was.
- The existing `dms.ResourceKey` rows stay. The target DDL inserts the new ones.
- New unique constraints on existing core tables are added before the target DDL runs.
- If the connection is lost during the commit, the message says that the result is unknown and that the same command can run again.

**Checks**

- The table model check allows only what a new extension can change in existing tables: new unique constraints that contain the whole primary key, and the changes to foreign-key and authorization indexes that the design lists. Anything else is refused.
- The real database is compared with the starting schema before the first write, and with the target schema before the commit. The expected catalogs come from a reference database.
- The comparison reads only the schemas of the starting and target models. The `dmscs` schema of a shared database is ignored.
- The tool creates the reference database and drops it, also when the run fails. If the tool stops before that, it prints the name.
- With `--reference-connection-string`, the tool uses that database, creates none, and leaves it empty. It refuses a database that is not empty.
- On both engines, the comparison covers every property that the engine would script for a column, a constraint or an index, as in the [design's table](./design.md#check-3-real-database). This includes identity columns and the precision of date and time types. Only the differences that the design lists are accepted.
- The redundant index that the design allows, and harmless extra objects, are kept and reported.
- A column in the schema of an extension that is nullable in the database and `NOT NULL` in the expected schema is reported before the first write. In any other schema it is refused. A new difference of this kind before the commit rolls everything back.

**Refusals**

- Each refusal lists what was found and gives the next step from the table in the design.
- A CDC database is refused on both engines. The message says to defer the change, and does not suggest a fresh database.
- A missing installed extension, a package that does not match the stored hash, and a change that moves ids are refused.
- When a package does not match the stored hash, the message shows the stored and the computed hash, and says to pass the exact packages that the database has now. It also says that, if the packages are right, the database is from another release and must be upgraded first. It names a fresh database only for an operator who wants to update an installed extension, which this story does not support.

**DMS**

- For a primary database, the 503 message and the startup log message for a schema-hash mismatch name `ddl extend` as well as a fresh database. They also say to check that DMS loads the same packages.
- For a snapshot or read replica, the 503 message for a schema-hash mismatch says to create the snapshot again after the primary was extended. It also says to register a copy of the new database if the data store now uses another one.
- The messages for a resource-key mismatch do not change, because `ddl extend` refuses that database.

**Tests**

- Unit: the starting-schema check, and one refusal for each case that this story does not support: a package that does not match the stored hash, a missing installed project, and a change that moves ids.
- Unit: one test for each rule of the table model check that this story delivers, and one for a refused change, such as a new nullable column. Include the loss of a foreign-key index and of an authorization index.
- Unit: a CDC database is refused on each engine, with the right message.
- Unit: the command stops without the offline confirmation.
- Unit: a connection that is lost during the commit reports an unknown result. `ddl re-stamp` has a test to copy (`src/dms/clis/EdFi.DataManagementService.SchemaTools.Tests.Unit/SchemaRestamperCommandCleanupTests.cs:211`).
- Unit: the 503 messages and the startup log message, for a primary database and for a snapshot.
- Integration on both engines:
    - An extended database equals a fresh one, except for column position and the redundant index.
    - Adding an extension named `Alpha` to the core moves no id.
    - Adding Sample to Data Standard 5.2 core and TPDM is refused, because it moves ids. Story 03 changes this test.
    - Damaged `dms.ResourceKey` rows are refused, not repaired. A missing row in `dms.DataStoreIdentity` or `dms.DocumentCacheState` is refused too: on a first run before any write, on a second run, and with `--dry-run`.
    - A database with a missing constraint, a changed column, a computed column with a different expression, or a check constraint with the same name and a different expression is refused before any write. The same is true for a `DocumentId` that is an identity column by mistake, and for a date and time column with another precision, such as `datetime2(0)` or `timestamp(0)`.
    - A database with a harmless extra column, such as `dms.Document.CreatedAt`, is accepted, and the column is reported.
    - A database with a nullable `dms.DocumentCache.ComputedAt` is refused before any write, and so is one with an extra nullable column in `dms.DocumentCache`.
    - A database built from the 8.1.0 DDL with Sample, and then upgraded to this release, can be extended. Its nullable `OnBusRoute` columns are reported.
    - `--dry-run` leaves the database as it was, and a document can be created while it runs.
    - A database with `dms.CdcHeartbeat` is refused. On SQL Server, a database that has CDC enabled but no heartbeat table is refused too.
    - A failure halfway rolls back everything.
    - A second run does nothing. If a constraint is missing by then, the second run is refused.
    - An extension that adds an optional field to `contacts.electronicMails[*]` is accepted. The core table gets a unique constraint on `(CollectionItemId, Contact_DocumentId)`.
    - A database that also has the `dmscs` schema of the Configuration Service can be extended, and that schema does not change.
    - An extension that adds an authorization index to a core table, or an included column to an existing one, is accepted.
    - With `--reference-connection-string`, an account that cannot create databases can extend a database. On SQL Server, the account must be `dbo` in the reference database, for example its owner. The `db_owner` role is not enough.
    - `--reference-connection-string` with a database that is not empty is refused, and that database does not change.
    - After a run that fails, the reference database that the tool created is gone.
- Integration on both engines: a restored template can be extended.
- API integration on both engines: a document written before the change reads the same after it, accepts `_ext` data, and can be referenced by a resource of the new extension.
- On a populated database, record the total time of a run on both engines, including the reference database.

**Manual run of the fresh database procedure**

- [Procedure 5](./design.md#procedure-5-fresh-database-d8) is run once by hand on PostgreSQL, from start to finish, and the operator guide is corrected with what the run shows. An automated test of it is not part of this story.
- The old database has data and Sample, with rows in Sample's own resources and `_ext` data on core resources. The new one has the same packages and one more extension, for example Homograph.
- The run covers the descriptors, the school years, the claims and the resources that only the new database has.
- The data has a second namespace, in a descriptor and in a survey or an assessment. Before the outage, the access check of the procedure is run once without that prefix, and finds the missing data. The copy then runs with the prefix.
- The Publisher ends without an error. The document counts and the extension row counts are equal, and a sample of the `_ext` data is the same in both. After the switch, clients can read and write on the new database.
- The claims merge of step 4 fails once, for example because the new fragment has a grant to a claim set that does not exist. The check in that step finds it.
- After step 7 and before the access opens, the run goes back once, as [Going Back](./design.md#going-back) describes. The old deployment works, and `GET /v3/authorizationMetadata` gives the same access as before the run. Then the run is done again until the end.
- The story records how long clients had no access, the number of documents, and each correction to the guide.
- This does not need DMS-1603. If it is not ready, load both fragments into an empty Configuration Service database before the run, and record that the claims step, the failed merge and going back to the old claims were not tested.
- The story also records that the run does not cover a renamed resource or property, because adding an extension renames nothing.

The harness in `eng/verification/PublisherSnapshotInterop` can help, but it uses one DMS for both data stores. This run needs two, because each DMS loads only one set of packages.

**Documentation**

- The documents in the [design's table](./design.md#documentation-each-story-must-update) for story 02 are updated, including the new operator guide and the part of NFR-OPS-2 about adding an extension.

## Tasks

1. Add the command, the starting-schema check and the refusal messages.
2. Add the table model check, with the rules for unique constraints and indexes.
3. Extend the introspector with the missing details. Add an overload that uses an open transaction to the introspector and to the preflight of `ddl provision`.
4. Add the reference database and the comparison.
5. Add the transaction, with the unique constraints and the widened indexes of existing tables before the target DDL.
6. Change the messages for a schema-hash mismatch.
7. Add the tests.
8. Update the documents, and write the operator guide.
9. Run procedure 5 once by hand, and correct the guide.
