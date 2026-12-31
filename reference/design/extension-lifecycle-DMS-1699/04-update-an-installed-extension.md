---
jira: not filed
source_spike: DMS-1699
points: 2 (suggested)
depends_on: story 03
---

# Story: Update an Installed Extension

## TL;DR

After story 03, an operator can add an extension, but cannot update one that is already installed.
This story lets the same command apply an update that only adds things, and refuse any other update.

## Description

This story adds to `ddl extend`:

- `--current-schema`, which lists the packages that the database has now
- the schema file check, which compares the old and new version of each extension
- the rules of the table model check that only an update can trigger, and the changes to existing tables that they allow

It depends on story 03, because a new resource in an installed extension often moves ids.

**Not in this story:** an update that is not additive. It is refused, and story 05 adds the migration script for it.

The design is in [design.md](./design.md):
[Check 1](./design.md#check-1-schema-files),
[Check 2](./design.md#check-2-table-models) and
[Transaction Steps](./design.md#transaction-steps-d3) (steps 4 and 6).

## Acceptance Criteria

**Update**

- An additive update of an installed extension is applied in place, also when its version number changes.
- `--current-schema` is needed only when an installed extension changed. Its hash must equal the stored one, unless the database already has the target schema.
- If no id moves but a `ResourceVersion` changed, only that column of `dms.ResourceKey` is updated.
- A change to the core package is refused.
- When `ddl re-stamp` would accept an update that is not additive, the refusal also names that route, as in the [design's table](./design.md#refusals).

**Checks**

- The schema file check follows the rules of the design. A field that it does not know is a difference, and is refused.
- A new optional collection is allowed, with its new entry in `arrayUniquenessConstraints`. A new entry on an existing array is refused.
- The table model check also allows new nullable columns, check constraints over them, foreign keys that include them, and new triggers on existing tables.
- On SQL Server, a new optional reference can change the `ON UPDATE` action of an existing reference key. The update is applied: the old key is dropped and created again.

**Tests**

- Unit: one test for each rule of the schema file check, for allowed and refused changes. Include a removed descriptor, a property that becomes required while its column stays nullable, a higher `minItems`, a changed endpoint name, a new collection, a new uniqueness entry on an existing array, and an unknown field.
- Unit: one test for each rule that this story adds to the table model check. Include an education organization type that gains its first parent reference, and so a new trigger.
- Integration on both engines:
    - The update from the prototype, with an optional column, an optional reference with its foreign key, and a new resource.
    - An update that adds a nested collection to an existing one, for example `telephones[*].notes[*]` in `BusRoute`. The existing table gets a new unique constraint.
    - An update that is refused leaves the database as it was.
    - After a successful update, the same command runs again with the old `--current-schema`. It succeeds and changes nothing.
- Integration on SQL Server: an update that adds an optional `EducationOrganization` reference to `BusRoute`. The key to `StaffEducationOrganizationAssignmentAssociation` changes from `CASCADE` to `NO ACTION`, and `ddl provision` then accepts the database.
- API integration on both engines: after an update that moves ids, DMS reads and updates the old documents, and accepts the new resource. The prototype proved this only in the database.

**Documentation**

- The operator guide and the tool README describe additive updates and `--current-schema`.
- NFR-OPS-2 gets the part about additive updates, as in [PRD Change](./design.md#prd-change).

## Tasks

1. Add `--current-schema` and the schema file check.
2. Add the remaining rules of the table model check, and the changes to existing tables that they allow.
3. Replace the refusal of story 02 for changed extensions.
4. Add the tests.
5. Update the documents.
