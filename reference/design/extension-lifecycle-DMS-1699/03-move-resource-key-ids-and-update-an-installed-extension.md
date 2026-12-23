---
jira: not filed
source_spike: DMS-1699
points: 2 (suggested)
depends_on: story 02
---

# Story: Move Resource Key Ids and Update an Installed Extension

## TL;DR

After story 02, an operator can add an extension, but cannot update one that is already installed.
This story lets the same command apply an update that only adds things, and renumber resources when the update needs it.

## Description

A new resource in an extension often changes the ids of resources that sort after it.
These ids are stored with every document, so the command must rewrite them.
With story 01, this touches only documents of extension resources.

This story adds to `ddl extend`:

- the id move
- `--current-schema`, which lists the packages that the database has now
- the schema file check, which compares the old and new version of each extension

**Version 8.2 needs this story, not only story 02.**
A standard Data Standard 5.2 database contains TPDM, and adding most extensions to it moves the ids of TPDM.

**Not in this story:** an update that is not additive. It is refused, and story 04 adds the migration script for it.

The design is in [design.md](./design.md):
[Check 1](./design.md#check-1-schema-files),
[Transaction Steps](./design.md#transaction-steps-d3) and
[Moving Resource Key Ids](./design.md#moving-resource-key-ids-d4).

## Acceptance Criteria

**Update**

- An additive update of an installed extension is applied in place, also when its version number changes.
- `--current-schema` is needed only when an installed extension changed. Its hash must equal the stored one.
- The schema file check follows the rules of the design. A field that it does not know is a difference, and is refused.
- A new optional collection is allowed, with its new entry in `arrayUniquenessConstraints`. A new entry on an existing array is refused.
- On SQL Server, a new optional reference can change the `ON UPDATE` action of an existing reference key. The update is applied: the old key is dropped and created again.
- A change to the core package is refused.

**Id move**

- Every row still names the same resource after the move, in `dms.Document`, `dms.Descriptor`, `tracked_changes_edfi.Descriptor` and every abstract identity table.
- No `ContentVersion` changes, and nothing is added to the change history.
- Triggers and foreign keys are enabled and valid afterward.
- On PostgreSQL, an administrator that is not a superuser can run it.
- If no id moves but a `ResourceVersion` changed, only that column is updated.
- Homograph can be added to a database that already has Sample.
- Sample can be added to a Data Standard 5.2 database that has the core and TPDM.

**Tests**

- Unit: one test for each rule of the schema file check, for allowed and refused changes. Include a removed descriptor, a property that becomes required while its column stays nullable, a higher `minItems`, a changed endpoint name, a new collection, a new uniqueness entry on an existing array, and an unknown field.
- Integration on both engines:
    - Rows in every table that stores an id, including deleted descriptors.
    - Old and new ids overlap, and descriptors of different types share a URI.
    - Sample is added to Data Standard 5.2 core and TPDM, with TPDM documents in the database.
    - The update from the prototype, with an optional column, an optional reference with its foreign key, and a new resource.
    - An update that adds a nested collection to an existing one, for example `telephones[*].notes[*]` in `BusRoute`. The existing table gets a new unique constraint.
    - An update that is refused leaves the database as it was.
- Integration on SQL Server: an update that adds an optional `EducationOrganization` reference to `BusRoute`. The key to `StaffEducationOrganizationAssignmentAssociation` changes from `CASCADE` to `NO ACTION`, and `ddl provision` then accepts the database.
- API integration on both engines: after an update that moves ids, DMS reads and updates the old documents, and accepts the new resource. The prototype proved this only in the database.
- On a populated database, record the duration, the growth of the transaction log and the rollback time.

**Documentation**

- The operator guide and the tool README describe additive updates and `--current-schema`.

## Tasks

1. Add `--current-schema` and the schema file check.
2. Add the id move, with two passes on `dms.Descriptor`.
3. Replace the refusals of story 02 for changed extensions and moved ids.
4. Add the tests, and record the measurements.
5. Update the documents.
