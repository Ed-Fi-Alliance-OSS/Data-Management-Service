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
The command refuses both, and stories 03 and 04 add them.
For example, it refuses Homograph on a database that already has Sample, because that moves 7 ids.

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
- `--dry-run` prints the new tables, the changes to existing tables, the refused differences and the extra objects, and leaves the database as it was.
- It finds the starting schema by hash, and also compares the stored seed hash, the count, and the rows of `dms.ResourceKey` and `dms.SchemaComponent`.
- A database that already has the target schema is a success, and nothing is written.

**Transaction**

- All changes to the database are in one transaction, in the order of the design. Any error before the commit leaves the database as it was.
- The existing `dms.ResourceKey` rows stay. The target DDL inserts the new ones.
- New unique constraints on existing core tables are added before the target DDL runs.
- If the connection is lost during the commit, the message says that the result is unknown and that the same command can run again.

**Checks**

- The table model check allows only the changes that the design lists. Anything else is refused.
- The real database is compared with the starting schema before the first write, and with the target schema before the commit. The expected catalogs come from a reference database.
- The tool creates the reference database and drops it. If the tool stops before that, it prints the name.
- With `--reference-connection-string`, the tool uses that database, creates none, and leaves it empty. It refuses a database that is not empty.
- The comparison also reads computed-column expressions, foreign-key actions and state, index details, trigger state and column collation.
- The redundant index that the design allows, and harmless extra objects, are kept and reported.

**Refusals**

- Each refusal lists what was found and gives the next step from the table in the design.
- A CDC database is refused on both engines. The message says to defer the change, and does not suggest a fresh database.
- A changed or missing installed extension, a changed core package, and a change that moves ids are refused.

**DMS**

- The 503 messages for a schema-hash or resource-key mismatch name `ddl extend` as well as a fresh database.

**Tests**

- Unit: the starting-schema check, and one refusal for each case that this story does not support: a changed installed project, a missing one, a changed core package, and a change that moves ids.
- Unit: one test for each rule of the table model check.
- Unit: a CDC database is refused on each engine, with the right message.
- Unit: the command stops without the offline confirmation.
- Unit: the 503 messages.
- Integration on both engines:
    - An extended database equals a fresh one, except for column position and the redundant index.
    - Adding an extension named `Alpha` moves no id.
    - Damaged `dms.ResourceKey` rows are refused, not repaired.
    - A database with a missing constraint, a changed column, or a computed column with a different expression is refused before any write.
    - A database with a harmless extra column is accepted, and the column is reported.
    - `--dry-run` leaves the database as it was.
    - A failure halfway rolls back everything.
    - A second run does nothing.
    - With `--reference-connection-string`, an account that cannot create databases can extend a database.
- Integration on both engines: a restored template can be extended.
- API integration on both engines: a document written before the change reads the same after it, accepts `_ext` data, and can be referenced by a resource of the new extension.

**Documentation**

- The documents in the [design's table](./design.md#documentation-each-story-must-update) for story 02 are updated, including the new operator guide and NFR-OPS-2.

## Tasks

1. Add the command, the starting-schema check and the refusal messages.
2. Add the table model check.
3. Extend the introspector: the missing details, and an overload that uses an open transaction.
4. Add the reference database and the comparison.
5. Add the transaction, with the changes to existing tables before the target DDL.
6. Change the 503 messages.
7. Add the tests.
8. Update the documents, and write the operator guide.
