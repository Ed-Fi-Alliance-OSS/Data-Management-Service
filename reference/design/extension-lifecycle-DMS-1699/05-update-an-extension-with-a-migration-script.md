---
jira: not filed
source_spike: DMS-1699
points: 2 (suggested)
depends_on: story 04
---

# Story: Update an Extension With a Migration Script

## TL;DR

Some extension updates cannot be applied automatically, for example when an optional field becomes required.
This story lets the operator supply a script for those changes and keep the database, as in the ODS/API, and undoes everything if the result is wrong.

## Description

This story adds `--migration-script <file>` to `ddl extend`.
The script covers only the changes that the tool refuses. The tool still makes the additive ones.
The script, the id move and the final check are in one transaction.

**Not in this story:** a renamed resource, which needs a fresh database, and a change to the core package.
A new required reference or descriptor whose type is also new is not supported in one update either, when existing rows need a value. The operator makes two updates.
DMS-1711 does not need this story.

The design is in [design.md, Migration Script](./design.md#migration-script-d10).

## Acceptance Criteria

**Script**

- The script runs after the starting-schema check and before the ids move, with the triggers enabled. Before it, the tool runs the DDL of the starting schema, so these are the triggers of this release.
- SQL Server scripts can use `GO`.
- The refusal message for an update that is not additive names `--migration-script` and the fresh database.
- `--dry-run` lists the changes that the script must cover. It names a new required reference or descriptor whose type is also new, and says that it needs two updates when existing rows need a value.
- With a script, the command is refused when the document cache is `Resetting` or `Rebuilding`, or when its recovery flag is set, because the restamp would be refused after the commit. The dry run checks this too, and the real run checks it again under the locks. A database that already has the target schema is not refused for this.

**Result**

- The real tables must match the target schema at the end, or everything rolls back.
- After a script, `auth.EducationOrganizationIdToEducationOrganizationId` and the abstract identity tables have the same rows as after a fresh load of the same data. The tool corrects them, not the script, and it does so before it adds the new foreign keys.
- After a script, the tables that stay have no trigger of the starting schema that the target schema does not have. The tool drops these triggers, not the script.
- The output lists the differences that no table can prove, such as a higher `minItems`.
- The output names each resource where check 1 or 2 refuses a difference, because its old documents can need the representation restamp. There are two exceptions: a validation rule that keeps the type, such as a higher `minItems`, and an existing optional property that becomes required. The output also says that the operator must add each resource where the script fills a new optional column or a new child table.
- That list has only concrete resources of the target schema. For `_ext` data, also when the update removes the whole extension of a core resource, it names the core resource. A removed resource is shown with the changes, but not in this list, because the restamp refuses it.
- If the database already has the target schema, the command succeeds and does not run the script. The output still names the resources that need the restamp.
- If a row still uses the id of a removed resource, the command refuses, and names the resource and the number of rows.
- If the script leaves the tables of a removed resource, or its table in `tracked_changes_*`, everything rolls back.
- The tool deletes the `dms.ResourceKey` row of a removed resource, also when no other id moves.
- A changed core package and a CDC database are refused, with or without a script.

**The script cannot end the transaction**

- On both engines, a script with a `COMMIT` or `ROLLBACK` that would end the tool's transaction is refused, and nothing is kept.

**Tests**

- Unit: a core package change and a CDC database are refused with a script.
- Unit: the output lists the differences that the tables cannot prove.
- Unit: the dry run names a new required descriptor whose type is also new.
- Integration on both engines:
    - An optional property becomes required. The script fills the empty values and changes the column. The ids, the other documents and their `ContentVersion` do not change.
    - Each of these rolls back everything: a script that fails, a script that leaves a table different from the target, a script that creates a check constraint with the right name and a wrong condition, a script that creates a resource table with an identity `DocumentId`, a script with `COMMIT`, and a script with `ROLLBACK`. Compare the schema, the rows, the `ContentVersion` values, the change history and the stored hash. Do not compare the change-version sequence, because a rollback does not give its values back.
    - A stamp trigger has the right name, but does not look at an optional column that becomes required. The script fills that column. Each document that it changed gets a new `ContentVersion`, and a Change Queries read that starts before the update returns it, without a restamp.
    - A script moves a value to a new column. After the restamp, the document has a new `ContentVersion`.
    - A script adds a new required property, fills it on existing rows and changes no other column. The output names the resource, also when the command runs again. After the restamp, a Change Queries read that starts before the update returns the document.
    - A property is renamed, once with a renamed column and once with the same column (`relational.nameOverrides`). The output names the resource. After the restamp, a Change Queries read that starts before the update returns the document with the new name.
    - After a successful update, the same command runs again with the same script and the old `--current-schema`. It succeeds, the script does not run again, and the output still names the resources that need the restamp.
    - A removed resource is refused while its documents exist, and accepted after the script deletes them and drops the resource's tables, including the one in `tracked_changes_*`. Test it also with the resource that has the highest id, because then no id moves.
    - One update removes an unused descriptor, removes the extension of a core resource, and adds a new required property to another resource, which the script fills. The restamp list has the core resource and the resource with the new property, and not the descriptor. It is the same when the command runs again with the same inputs. The restamp accepts each name in the list.
    - An education organization type gets its first parent reference, a type loses its last parent reference, an installed type becomes an education organization type, and another one stops being one. Each type has another organization below it. The hierarchy and the abstract identity tables have the same rows as after a fresh load. Include two organizations that are each other's parent. Then update an unrelated field of each type and create a new row of each type. Every write succeeds, and the rows are still the same as after a fresh load.
    - In one update, an installed type becomes an education organization type, and an installed resource gets a new required reference to it, which the script fills. The update succeeds, and the new foreign key is valid.
    - The document cache is `Resetting`, `Rebuilding`, or has its recovery flag set. The dry run and the real run are refused, and nothing is written. `Disabled` and `Tracking` are accepted. A repeated run on a database that has the target schema succeeds in every state.
- Integration on SQL Server: a batch with `TRY`/`CATCH` and `IF @@TRANCOUNT > 0 ROLLBACK`, followed by a write, rolls back everything.
- API integration on both engines: DMS starts on the migrated database, and the old documents can be read and updated.
- API integration on both engines: after an update that adds a parent reference, a client of the new parent can read the organization and the one below it. After an update that removes the reference, that client gets 403 for both.

**Documentation**

- The operator guide has the procedure, with one example script for each engine.
- `docs/RELATIONAL-BACKEND.md` says when to use `ddl extend` and when to use `ddl re-stamp`.
- NFR-OPS-2 gets the part about the migration script and its limits, as in [PRD Change](./design.md#prd-change).

## Tasks

1. Add the option. Run the DDL of the starting schema and then the script, on each engine so that the script cannot end the transaction.
2. Make checks 1 and 2 report instead of refusing when there is a script.
3. Add the check for rows of removed resources, and the check of the document cache state.
4. Before the target DDL, drop the old triggers, and correct the hierarchy and the abstract identity tables.
5. Add the tests.
6. Update the documents.
