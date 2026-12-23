# Extension Lifecycle Design

## Status

**Draft, not approved.**
This is the design output of spike [DMS-1699](https://edfi.atlassian.net/browse/DMS-1699).
It must be approved before [DMS-1603](https://edfi.atlassian.net/browse/DMS-1603) is implemented, and it blocks [DMS-1711](https://edfi.atlassian.net/browse/DMS-1711), which adds Sample and Homograph to Preview.

The document is still being written.
It covers the problem, the evidence and the change rules (D1).
The database, claims and operations sections (D2 to D10) are not written yet.
"Story 01" to "story 04" are the four new stories that this design proposes. Their drafts are not written yet either.

**This design reverses a product requirement.**
NFR-OPS-2 says that provisioning is create-only and that an existing database cannot move to a new effective schema (`docs/PRD-Ed-Fi-API-v8.0.md:588-592`).
This design allows that move for extensions, because the ODS/API allows it.
The spike owner chose this direction on 2026-12-17.

**Citation convention.**
Paths without a repository name are relative to the root of this repository, at commit `dd926a3f9`.
ODS paths name their repository, and these are the commits:

| Repository | Commit | Contains |
| --- | --- | --- |
| [Ed-Fi-Databases](https://github.com/Ed-Fi-Alliance-OSS/Ed-Fi-Databases) | `0aa3efb75` | EdFi.Db.Deploy, the database deploy tool |
| [Ed-Fi-Extensions](https://github.com/Ed-Fi-Alliance-OSS/Ed-Fi-Extensions) | `420bf1d62` | The Sample, TPDM and Homograph extensions |
| [ODS-API-Upgrade-Scripts](https://github.com/Ed-Fi-Alliance-OSS/ODS-API-Upgrade-Scripts) | `be21ed28c` | The upgrade guides |
| [Ed-Fi-ODS-Implementation](https://github.com/Ed-Fi-Alliance-OSS/Ed-Fi-ODS-Implementation) | `04db2f3dc` | The scripts that call the deploy tool |

---

## Table of Contents

- [Problem Statement](#problem-statement)
- [Goals and Non-Goals](#goals-and-non-goals)
- [ODS Parity](#ods-parity)
  - [How ODS Does It](#how-ods-does-it)
  - [Parity Table](#parity-table)
- [Evidence](#evidence)
  - [Database Prototype](#database-prototype)
  - [End-to-End Test Through DMS](#end-to-end-test-through-dms)
  - [Not Proven](#not-proven)
  - [Facts That Shape the Design](#facts-that-shape-the-design)
- [Decisions at a Glance](#decisions-at-a-glance)
- [Change Rules (D1)](#change-rules-d1)
  - [Examples](#examples)
  - [Why Three Checks](#why-three-checks)
  - [Check 1: Schema Files](#check-1-schema-files)
  - [Check 2: Table Models](#check-2-table-models)
  - [Check 3: Real Database](#check-3-real-database)

---

## Problem Statement

**An operator cannot add an extension to a DMS deployment that already has data.**
The API accepts the new extension, but the database and the claims do not follow.

| Part | What happens today |
| --- | --- |
| API | Works. The operator adds the package to `SCHEMA_PACKAGES` and restarts. |
| Database | Refused. `ddl provision` rejects a different schema hash, and `ddl re-stamp` rejects a different resource-key count. DMS answers 503. |
| Configuration Service claims | Not loaded. Claims fragments are read only when the claims tables are empty (`src/config/backend/EdFi.DmsConfigurationService.Backend/ClaimsDataLoader/ClaimsDataLoader.cs:57-66`). |

An update to an installed extension has the same problem, because it also changes the schema hash.
So does a database that was restored from a template: the template contains only the packages that it was built with.

The only way forward today is a new database and a full reload.
`reference/design/backend-redesign/design-docs/ddl-generation.md:512-520` makes create-only provisioning a rule, and NFR-OPS-2 repeats it.

---

## Goals and Non-Goals

### Goals

- An operator can add an extension to an existing database and keep the data.
- An operator can update an installed extension and keep the data.
- Both work on a database that was restored from a template, and on PostgreSQL and SQL Server.
- The new extension's claims reach a Configuration Service that already has claims, and nothing that an administrator changed is lost.
- A change that is not safe is refused before anything is written, with a message that says what to do next.
- A failure leaves the database as it was.

### Non-Goals

- **Changing the core package.** A new Data Standard version, or any other change to the core package, is refused. ODS refuses it too.
- **Schema changes at DMS startup.** The runtime only validates the database (`ddl-generation.md:753-756`).
- **Removing an extension.** v8.2 gets documentation for this and no code.
- **Databases with CDC enabled.** They are refused in the first version (D6).

---

## ODS Parity

**DMS is the new version of ODS, so for extensions both must behave the same, or at least give the operator the same result.**
This rule comes first, even where it goes against NFR-OPS-2.
When two options are possible, this design takes the one closer to ODS.
Any difference that remains is in the [parity table](#parity-table), with its reason.

### How ODS Does It

This section is based on reading the ODS repositories on 2026-12-22 and 2026-12-23.
No ODS deployment was run.

**Adding an extension is done in place.**

- EdFi.Db.Deploy uses DbUp 6. It runs only the scripts that are missing from its journal table, `dbo.DeployJournal` on SQL Server and `public."DeployJournal"` on PostgreSQL (`Ed-Fi-Databases`).
- Existing databases are "not dropped if they already exists, but migrated instead" (`Ed-Fi-ODS-Implementation: logistics/scripts/modules/database/database-lifecycle.psm1:526-528`). The script calls the deploy tool through `Invoke-DbDeploy` (`Ed-Fi-ODS-Implementation: logistics/scripts/modules/tools/ToolsHelper.psm1:210`).
- An extension's own scripts are plain `CREATE TABLE` statements (`Ed-Fi-Extensions`).

**Upgrading the core is refused.**
The tool answers "Upgrades are not supported at this time" and "only supports feature scripts" (`Ed-Fi-Databases: src/EdFi.Db.Deploy/DatabaseCommands/DeployDatabaseFromPathCommand.cs:118-129`).

**Updating an extension is manual.**

- The guide says "we can't provide a universal migration script" (`ODS-API-Upgrade-Scripts: Extension-migration-guide.md:3`).
- The operator deploys the new version to a blank database, compares the schemas, writes and applies the migration, and copies the extension's `DeployJournal` rows by hand (`Extension-migration-guide.md`, steps 1 to 9).
- Each extension ships one complete folder for each version, `Versions/<version>/Standard/<standard>/`, with no upgrade scripts between versions (`Ed-Fi-Extensions`).

**Other differences that matter here:**

| Topic | ODS | DMS |
| --- | --- | --- |
| Runtime check | None. Startup checks only the connection and the plugin's metadata file. A missing table makes the request fail. | DMS answers 503 when the schema hash does not match. This is why DMS needs a tool that changes the hash. |
| Ids | Never move. `Discriminator` is text, `ResourceClaimId` is `IDENTITY`, and each table has its own aggregate-id sequence. | `ResourceKeyId` values depend on the installed schema, so they can move (D4). This is the main difference. |
| Security metadata | SQL scripts for each extension. `0020-Sample-ResourceClaims.sql` deletes and inserts again the default actions of the extension's claims, and the actions and overrides that a claim set has on them. This overwrites an administrator's edits. The journal makes the script run once (`Ed-Fi-Extensions`). | Existing claims never change (D7). |
| Change Queries | The extension scripts are idempotent (`IF NOT EXISTS`), and existing rows get `ChangeVersion = 0`. | Not comparable. ODS has no CDC. |

**What this design takes from ODS:**

- Adding an extension in place brings DMS back to what ODS already does. DMS adds one transaction, a list of refused changes and a final check, which ODS does not have.
- ODS uses hand-written migrations only to update an extension, not to add one. D10 does the same.

### Parity Table

What the operator gets in each case:

| Case | ODS | DMS with this design | Same result? |
| --- | --- | --- | --- |
| Add an extension | In place, data kept | In place, data kept | Yes |
| Add an extension's claims to an existing deployment | Yes, by script | Yes, when the Configuration Service starts | Yes. DMS also keeps an administrator's edits, which the ODS script overwrites. |
| Update an extension, additive change | In place, with a migration that the operator writes | In place, automatic | Yes, with less work |
| Update an extension, any other change | In place, with a migration that the operator writes | In place, with a migration that the operator writes (D10). A fresh database (D8) is the other choice. | Yes, except for a renamed resource, which needs a fresh database in the first version |
| Remove an extension from the API | Startup does not check the database, so the API should run and the tables stay. **This was not tested.** | The hash no longer matches, so DMS answers 503 | **No.** v8.2 only documents what to do: keep the extension's package loaded, and remove its claims to block access. |
| Change the core version with the extension tool | Refused | Refused | Yes |
| Start the API before the database has the extension's tables | Starts. Requests that need a missing table fail. | Starts. Every request to that data store gets 503. | Close. The 503 stays because DMS ids can move: without the check, DMS could save data under the wrong resource. |
| Add an extension to a database that uses CDC | ODS has no CDC | Refused in the first version (D6) | Not comparable |

---

## Evidence

All numbers come from throwaway prototypes.
None of that code is in the repository.

### Database Prototype

The prototype extended real databases on both engines.
It used the schema tool built from `dd81eb630` and the Data Standard 6.1 packages at 1.0.335.
Each run was one transaction.
"Ids moved" counts resource key ids, with the id order that ships today.

| Scenario | New tables | Changes to existing tables | Ids moved | PostgreSQL 18.6 | SQL Server 2025 |
| --- | --- | --- | --- | --- | --- |
| Core + Sample | 63 | 4 unique constraints | 0 | 3.6 s; 4.9 s with 1.5M documents | 51 s |
| Published Populated template + Sample + Homograph (104,567 documents) | 81 | 4 unique constraints | 0 | about 4 s | not run |
| Homograph added after Sample | 18 | none | 7 | 3.4 s | 61 s |
| Sample 1.0.0 to 1.1.0 (synthetic: optional column, optional reference, new resource) | 2 | 3 nullable columns, 1 check | 6 | 3.5 s | 61 s |
| Core + an extension named `Alpha` (synthetic) | 18 | none | 474 | 36.5 s with 1.5M documents | 77 s with 1.0M documents |

In every run:

- The catalog was compared with a freshly provisioned database, except for `Alpha` on SQL Server. At most one redundant index was left over. The restored template also showed equivalent check constraints that PostgreSQL prints differently after a dump and restore.
- The number of documents, descriptors and history rows for each resource did not change. The count, sum and maximum of `ContentVersion` did not change either.
- Where it was run, ordinary `ddl provision` then accepted the database.

### End-to-End Test Through DMS

This test ran on 2026-12-23 in the API integration harness, built from `dd926a3f9`.
It provisioned Data Standard 5.2 core, wrote 8 documents through DMS, extended the database with Sample in one transaction, and started DMS again with core and Sample.
It passed on PostgreSQL 18.6 and SQL Server 2025.

| Check | Result on both engines |
| --- | --- |
| New DMS on the old database, and old DMS on the extended database | 503 |
| Extend with Sample: 61 new tables, 4 unique constraints on existing tables, 1 redundant index left | 1.8 s on PostgreSQL, 43.7 s on SQL Server |
| Document count, and `ContentVersion` sum and maximum | Unchanged |
| `ddl provision` with core + Sample afterward | Accepted |
| The 8 old documents, read again | Same content; only `_etag` changed |
| `PUT` with an ETag saved before the change | 412 |
| `PUT` of an old contact with `_ext.sample` | 204, and the data is returned |
| `POST` of a `BusRoute` that references an old core document | 201 |
| The same `POST` with a missing reference | 409 |
| `DELETE` of the core document that the `BusRoute` uses | 409 |
| New core document | 201 |

### Not Proven

- **Moved ids and extension updates through DMS.** The end-to-end test covers only a new extension that moves no id. The other cases were tested in the database only, so story 03 must prove them through DMS.
- **Claims.** The end-to-end test bypassed authorization.
- **A restored SQL Server template.** None was tested. PR [#1534](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/pull/1534) reports that no SQL Server template with the current cache format has been published.

### Facts That Shape the Design

1. **Changing the stored hash and running the DDL again is not enough.**
   An extension can reference a core resource that nothing referenced before, and the core table then needs a new `*_RefKey` unique constraint.
   That constraint is written inside `CREATE TABLE IF NOT EXISTS` (`src/dms/backend/EdFi.DataManagementService.Backend.Ddl/RelationalModelDdlEmitter.cs:370`), which skips a table that exists.
   Both engines failed on the first foreign key that needed the constraint, and rolled back cleanly.

2. **Resource key ids can move.**
   They are assigned by sorting project and resource names (`src/dms/core/EdFi.DataManagementService.Core/Startup/ResourceKeySeedProvider.cs:67-71`).
   They are stored in `dms.Document`, `dms.Descriptor`, `tracked_changes_edfi.Descriptor` and every abstract identity table.
   A project that sorts before `Ed-Fi`, such as `Arizona`, moves all of them.
   A new resource in an installed extension often moves some.

3. **The starting schema can be proven without extra input.**
   For a new extension, the tool can drop the projects that the database does not list, hash the rest, and compare the result with the stored hash.
   This works on the published template: its stored hash equals the hash of the Data Standard 6.1 core package alone.

4. **The schema hash is part of every `_etag`** (`reference/adr-etag-from-content-version.md:182`).
   Changing it invalidates saved ETags.
   It also invalidates the ETag stored with each cached document (`src/dms/backend/EdFi.DataManagementService.Backend/DocumentCacheReadLookupContracts.cs:826-843`).

5. **DMS-1603 has three problems as written.**
   - It applies claims fragments to the stored hierarchy, but the composer is not made to run on its own output. In a test, that duplicated 16 claims. The composer appends children without checking whether they exist, and it never matches a claim by its full URI (`src/config/backend/EdFi.DmsConfigurationService.Claims/Claims/ClaimsFragmentComposer.cs:571-578` and `:931-939`).
   - "Never change grants on claims that already exist" conflicts with its first acceptance criterion. A new claim set that grants access to `ed-fi/student` would be registered without that grant.
   - That criterion checks `GET /management/current-claims`, which returns the claims composed from files, not the ones in the database (`src/config/frontend/EdFi.DmsConfigurationService.Frontend.AspNetCore/Modules/ClaimsManagementModule.cs:195`). It would pass with nothing fixed. `/v3/authorizationMetadata` reads the database.

6. **A restored PostgreSQL template needs [DMS-1715](https://edfi.atlassian.net/browse/DMS-1715) when the administrator is not a superuser.**
   Plain core provisioning failed there too, so the extension did not cause this.
   With function ownership corrected in the same way as DMS-1715, that administrator extended the template in 3.9 s.
   DMS-1715 is done: PR [#1539](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/pull/1539) merged on 2026-12-19.

---

## Decisions at a Glance

| # | Decision |
| --- | --- |
| D1 | Apply in place only the changes that are known to be safe, and prove it with three checks. |
| D2 | Add one command, `api-schema-tools ddl extend`. |
| D3 | Do everything in one transaction, then run the unchanged target DDL. |
| D4 | Move resource key ids to the values that a fresh database would have. |
| D5 | DMS must be stopped, and the operator confirms it. |
| D6 | Refuse databases with CDC enabled in the first version. |
| D7 | Claims: add only the fragment claims that the database does not have. Never change the existing ones. |
| D8 | A fresh database and a reload is the fallback for a change that is not additive. |
| D9 | The core project always gets the first resource key ids. |
| D10 | For an extension update that is not additive, the operator can supply a migration script and keep the database. |

---

## Change Rules (D1)

**The tool applies a change in place only when three checks pass: the schema files, the table models and the real database.**
Anything that the tool does not recognize is refused.
A refusal lists the differences and changes nothing.
For an extension update, D10 lets the operator supply a script for the refused differences.

### Examples

| Additive: applied in place | Not additive: refused |
| --- | --- |
| A new extension | A removed or renamed resource, descriptor, property or collection |
| A new resource or descriptor in an installed extension | A changed type or key |
| A new extension of another core resource | A new required property on an installed resource |
| A new optional property | An optional property that becomes required |
| A new optional reference that adds no equality rule | A stricter validation rule, such as a higher `minItems` |
| A new optional collection | A changed endpoint name or security setting |
| A new version number of an extension, with no other change or only additive ones | Any change to the core package |

**An optional property that becomes required is a real case, not a theoretical one.**
MetaEd 4.10 does this to existing extensions ([DMS-1779](https://edfi.atlassian.net/browse/DMS-1779)).
Existing rows can have no value there, so the change is not additive.

### Why Three Checks

No check is enough alone:

- **The schema files can look additive while a table changes.** The table name for an extension site inside an inlined object depends on how many sites share the base table (`docs/RELATIONAL-BACKEND.md:544-549`, DMS-1726). A new site can therefore rename an existing table. A column can also become a computed alias.
- **The table models can look unchanged while the API changes.** A removed descriptor has no table of its own, and a property can become required while its column stays nullable.
- **A matching hash does not prove that the real tables match.** The hash does not include the generated DDL, so a database from an earlier release can have the same hash and different tables (`docs/RELATIONAL-BACKEND.md:568-570`).

| Check | Compares | Delivered by |
| --- | --- | --- |
| 1. Schema files | The installed version of each project with its new version | Story 03 |
| 2. Table models | The table model of the starting schema with the one of the target schema | Story 02 |
| 3. Real database | The catalog with the expected schema, before the first write and before the commit | Story 02 |

Story 02 accepts only new extensions, so it does not need check 1.
Its starting-schema check already proves that the installed schemas did not change (fact 3).

### Check 1: Schema Files

**The old schema must be contained in the new one.**
Everything in the old version of a project must still be there with the same value.
Only additions are allowed, and only within these rules:

- **An existing object gains nothing that makes it stricter.**
  It gets no new entry in a `required` list, and no new or changed validation rule: `minItems`, `minLength`, `maxLength`, `pattern`, `minimum`, `maximum`, `type` or `format`.
  A new required property on an installed resource is refused by this rule.
- **These settings of an installed resource must be identical:** `identityJsonPaths`, `allowIdentityUpdates`, `securableElements`, `authorizationPathways`, `equalityConstraints`, `isDescriptor` and `isSubclass`.
  A new reference that adds an equality rule is therefore refused in the first version.
- **Existing entries in `arrayUniquenessConstraints` keep the same paths.**
  A new entry, including a nested one, is allowed only when the array that it constrains is also new.
  A new optional collection depends on this: a collection that is not based on a reference must have an entry, or the table model does not build (`src/dms/backend/EdFi.DataManagementService.Backend.RelationalModel/SetPasses/ValidateCollectionSemanticIdentityPass.cs`).
  A new entry on an existing array is refused, because existing documents can break it.
- **Endpoint names cannot change.**
  `projectEndpointName` and the existing entries in `resourceNameMapping` and `caseInsensitiveEndpointNameMapping` must be identical.
- **These are ignored:** descriptions, OpenAPI content, `domains`, `compatibleDsRange` and the order of properties.
  `projectVersion` may change.
- **An unknown field counts as a difference.**
  A field that a later MetaEd version adds is refused until someone adds a rule for it.

**Allowed additions:**

- a new resource or descriptor
- a new extension of another core resource
- a new optional property, reference or collection

Required members are allowed inside a new extension or a new optional object, because existing documents have no data there.

**Two cases are caught only by this check:**

- A removed descriptor. Descriptors share one table, so no table disappears (`src/dms/backend/EdFi.DataManagementService.Backend.RelationalModel/SetPasses/DescriptorResourceMappingPass.cs:74-83`).
- A property that becomes required while its column stays nullable, as `sample.ContactExtension.IsSportsFan` does (`docs/RELATIONAL-BACKEND.md:560-566`).

### Check 2: Table Models

**Every current table, column, key and constraint must be unchanged.**
Existing tables can gain only:

- Nullable columns.
- Unique constraints that end in the table's own `DocumentId` column. That column is already unique, so existing rows cannot break the constraint. A column such as `Student_DocumentId` does not qualify.
- Check constraints over new columns.
- Foreign keys that include a new nullable column, and their indexes. An optional reference always adds one (`src/dms/backend/EdFi.DataManagementService.Backend.RelationalModel/SetPasses/ReferenceConstraintPass.cs:252-260`). Existing rows satisfy it, because the new column is `NULL`.

**One loss is allowed:** an index that supports a foreign key, when a new unique constraint makes it redundant.
Sample does this to one index on `edfi.InterventionStudy`.
The tool keeps the index and reports it.

### Check 3: Real Database

The tool reads the database catalog twice:

- **Before it writes.** Every object that the starting schema expects must exist with the same shape. A database that missed a release change is refused here, even when its hash matches.
- **Before the commit.** Every object that the target schema expects must exist with the same shape. If one does not, the transaction rolls back.

**Rules for the comparison:**

- Column position is ignored, because `ALTER TABLE` adds columns at the end.
- Check constraints are compared by table and name, because PostgreSQL prints their text differently after a dump and restore.
- An extra object is reported, not refused. Databases from earlier releases can have harmless leftovers, such as `dms.Document.CreatedAt`.
- An extra object that can reject a write is refused. This means a `NOT NULL` column without a default, or an extra unique, check or foreign-key constraint.

The second read must see changes that are not committed yet.
`ISchemaIntrospector` opens its own connection today, so it needs an overload that uses the open transaction (`src/dms/clis/EdFi.DataManagementService.SchemaTools/Introspection/ISchemaIntrospector.cs`).
