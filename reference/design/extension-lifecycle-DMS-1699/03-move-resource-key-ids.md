---
jira: not filed
source_spike: DMS-1699
points: 2 (suggested)
depends_on: story 02
---

# Story: Move Resource Key Ids

## TL;DR

After story 02, an operator can add an extension only when no resource number changes, and on Data Standard 5.2 most extensions change some.
This story lets the same command renumber the resources, so that the extension can be added and the data stays.

## Description

A new extension often changes the ids of resources that sort after it.
These ids are stored with every document, so the command must rewrite them.
With story 01, this touches only documents of extension resources.

**Version 8.2 needs this story, not only story 02.**
A standard Data Standard 5.2 database contains TPDM, and adding most extensions to it moves the ids of TPDM.

**Not in this story:** a change to an installed extension. It is still refused, and story 04 adds it.

The design is in [design.md](./design.md):
[Transaction Steps](./design.md#transaction-steps-d3) (steps 3 and 4) and
[Moving Resource Key Ids](./design.md#moving-resource-key-ids-d4).

## Acceptance Criteria

**Id move**

- Homograph can be added to a database that already has Sample.
- Sample can be added to a Data Standard 5.2 database that has the core and TPDM.
- Every row still names the same resource after the move, in `dms.Document`, `dms.Descriptor`, `tracked_changes_edfi.Descriptor` and every abstract identity table.
- No `ContentVersion` changes, and nothing is added to the change history.
- Triggers and foreign keys are enabled and valid afterward.
- On PostgreSQL, an administrator that is not a superuser can run it.
- `--dry-run` prints how many ids move, and how many rows that affects.

**Tests**

- Integration on both engines:
    - Rows in every table that stores an id, including deleted descriptors.
    - Old and new ids overlap, and descriptors of different types share a URI.
    - Sample is added to Data Standard 5.2 core and TPDM, with TPDM documents in the database. This replaces the test of story 02 that expects a refusal.
- API integration on both engines: after Sample is added to Data Standard 5.2 core and TPDM, DMS reads and updates the old TPDM documents, and accepts a new Sample resource. The prototype proved moved ids only in the database.
- On a populated database, record the duration, the growth of the transaction log and the rollback time.

**Documentation**

- The operator guide and the tool README say that adding an extension can move ids, and that the dry run shows how many.

## Tasks

1. Add the id move, with two passes on `dms.Descriptor`.
2. Replace the refusal of story 02 for moved ids.
3. Add the counts to `--dry-run`.
4. Add the tests, and record the measurements.
5. Update the documents.
