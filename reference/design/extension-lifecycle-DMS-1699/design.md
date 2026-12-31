# Extension Lifecycle Design

## Status

**Draft, not approved.**
This is the design output of spike [DMS-1699](https://edfi.atlassian.net/browse/DMS-1699).
It must be approved before [DMS-1603](https://edfi.atlassian.net/browse/DMS-1603) is implemented, and it blocks [DMS-1711](https://edfi.atlassian.net/browse/DMS-1711), which adds Sample and Homograph to Preview.
"Story 01" to "story 06" are the six new stories that this design proposes. [README.md](./README.md) lists them, with the approval status and the proposed ticket changes.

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
| [Ed-Fi-ODS](https://github.com/Ed-Fi-Alliance-OSS/Ed-Fi-ODS) | `d26a2552b` | The API |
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
- [Database Changes](#database-changes)
  - [The Command (D2)](#the-command-d2)
  - [Transaction Steps (D3)](#transaction-steps-d3)
  - [Moving Resource Key Ids (D4)](#moving-resource-key-ids-d4)
  - [Core Ids First (D9)](#core-ids-first-d9)
  - [Migration Script (D10)](#migration-script-d10)
  - [DMS Must Be Stopped (D5)](#dms-must-be-stopped-d5)
  - [CDC (D6)](#cdc-d6)
  - [Release Precondition](#release-precondition)
  - [Refusals](#refusals)
  - [Dry Run, Failure and Rerun](#dry-run-failure-and-rerun)
  - [Permissions](#permissions)
  - [DMS Runtime Changes](#dms-runtime-changes)
- [Claims Changes (D7)](#claims-changes-d7)
  - [Applied Once](#applied-once)
  - [What the Merge Changes](#what-the-merge-changes)
  - [No Wider Access](#no-wider-access)
  - [Saving the Merge](#saving-the-merge)
  - [Startup Behavior](#startup-behavior)
  - [Claims State and Failure Matrix](#claims-state-and-failure-matrix)
  - [What the Operator Must Know](#what-the-operator-must-know)
  - [Tenants and DMS-1757](#tenants-and-dms-1757)
- [Exclude an Extension (D11)](#exclude-an-extension-d11)
- [Operations](#operations)
  - [Before Any Procedure](#before-any-procedure)
  - [Procedure 1: Add an Extension](#procedure-1-add-an-extension)
  - [Procedure 2: Update an Extension, Additive Change](#procedure-2-update-an-extension-additive-change)
  - [Procedure 3: Extend a Database Restored From a Template](#procedure-3-extend-a-database-restored-from-a-template)
  - [Procedure 4: Update an Extension With a Migration Script (D10)](#procedure-4-update-an-extension-with-a-migration-script-d10)
  - [Procedure 5: Fresh Database (D8)](#procedure-5-fresh-database-d8)
  - [Stop Offering an Extension](#stop-offering-an-extension)
  - [Side Effects](#side-effects)
  - [PRD Change](#prd-change)
  - [Documentation Each Story Must Update](#documentation-each-story-must-update)
- [Rejected Alternatives](#rejected-alternatives)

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
- The new extension's claims reach a Configuration Service that already has claims. An administrator's edits stay, except on what a new fragment sets, as in ODS.
- A change that is not safe is refused before anything is written, with a message that says what to do next.
- A failure leaves the database as it was.

### Non-Goals

- **Changing the core package.** A new Data Standard version, or any other change to the core package, is refused. ODS refuses it too.
- **Schema changes at DMS startup.** The runtime only validates the database (`ddl-generation.md:753-756`).
- **Removing the tables of an extension.** ODS keeps them too. An operator can exclude the extension from the API instead (D11).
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
- The first step of the deploy tool creates the database if it does not exist (`Ed-Fi-Databases: src/EdFi.Db.Deploy/DatabaseCommands/SqlServerCreateDatabaseCommand.cs` and `PostgresCreateDatabaseCommand.cs`).

**An installed extension can be excluded from the API.**

- The setting `ApiSettings:ExcludedExtensions` lists extensions that the API must not load, even when their files are installed (`Ed-Fi-ODS: Application/EdFi.Ods.Api/Container/Modules/ExtensionsModule.cs`).
- The tables and their data stay. The database is not touched.
- If a request has `_ext` data for an extension that is not loaded, the API skips that data and does not return an error (`Ed-Fi-ODS: Application/EdFi.Ods.Common/Serialization/ExtensionsConverter.cs`).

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
| Security metadata | SQL scripts for each extension. `0020-Sample-ResourceClaims.sql` deletes and inserts again the default actions of the claims that it names, and the actions and overrides of the claim set that it names on those claims. If a claim exists under another parent, the script moves it (`Ed-Fi-Extensions`). **Each script runs once.** The journal records its path, which includes the extension version, not its content. A script of a new version is a new script. | The same rule: each fragment is applied once (D7). |
| Change Queries | The extension scripts are idempotent (`IF NOT EXISTS`), and existing rows get `ChangeVersion = 0`. | Not comparable. ODS has no CDC. |

**What this design takes from ODS:**

- Adding an extension in place brings DMS back to what ODS already does. DMS adds one transaction, a list of refused changes and a final check, which ODS does not have.
- ODS uses hand-written migrations only to update an extension, not to add one. D10 does the same.

### Parity Table

What the operator gets in each case:

| Case | ODS | DMS with this design | Same result? |
| --- | --- | --- | --- |
| Add an extension | In place, data kept | In place, data kept | Yes |
| Add an extension's claims to an existing deployment | Yes, by script, once | Yes, when the Configuration Service starts, once | Yes |
| Change the grants of an installed extension | A new script overwrites the grants that it names. Edits that an administrator makes later stay. | A fragment with a new file name or folder overwrites the grants that it names. Edits that an administrator makes later stay (D7). | Yes, except for a grant that the base claims already have. The composer keeps that one, also in a new deployment. |
| A new script or fragment puts an extension's existing claim under another parent | The script moves the claim | The fragment moves the claim (D7) | Yes, unless the move would give wider access. DMS then refuses it. |
| A new script or fragment puts a core claim under another parent | The script moves the claim | Refused (D7) | **No.** A DMS fragment cannot move a core claim in a new deployment either: the composer keeps it in both places. |
| A new script or fragment defines a claim set that a user already created with the same name, or gives a grant to it | The script writes into it. Each tenant has its own security database. | Refused (D7) | **No.** In DMS all tenants share one set of names, and that claim set belongs to one tenant. |
| Update an extension, additive change | In place, with a migration that the operator writes | In place, automatic | Yes, with less work |
| Update an extension, any other change | In place, with a migration that the operator writes | In place, with a migration that the operator writes (D10). A fresh database (D8) is the other choice. | Yes, with two exceptions in the first version. A renamed resource needs a fresh database. A new required reference or descriptor whose type is also new needs two updates. |
| Stop offering an extension in the API | `ExcludedExtensions`. The tables and data stay. | `ExcludedExtensions` (D11). The tables and data stay. | Yes, with two differences. ODS can also remove the extension's files. In DMS the package must stay loaded, because the schema hash includes it. After the setting changes, DMS answers 412 to an old `_etag`, to protect the extension's data. ODS accepts it, because its `_etag` is only the last modified date. |
| Change the core version with the extension tool | Refused | Refused | Yes |
| Start the API before the database has the extension's tables | Starts. Requests that need a missing table fail. | Starts. Every request to that data store gets 503. | Close. The 503 stays because DMS ids can move: without the check, DMS could save data under the wrong resource. |
| Add an extension to a database that uses CDC | ODS has no CDC | Refused in the first version (D6) | Not comparable |

---

## Evidence

The database numbers come from throwaway prototypes. That code is not in the repository.
The model of the claims merge is in [ClaimsMergeModel](../../spikes/DMS-1699/experiments/ClaimsMergeModel/README.md).

### Database Prototype

The prototype extended real databases on both engines.
It used the schema tool built from `dd81eb630` and the Data Standard 6.1 packages at 1.0.335.
Each run was one transaction.
"Ids moved" counts resource key ids, with the id order that ships today.
The times here and in the end-to-end test cover only the extension transaction. They do not include the reference database of [check 3](#check-3-real-database), which provisions two schemas.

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

- **Moved ids and extension updates through DMS.** The end-to-end test covers only a new extension that moves no id. The other cases were tested in the database only, so story 03 must prove moved ids through DMS, and story 04 must prove updates.
- **Claims.** The end-to-end test bypassed authorization.
- **A restored SQL Server template.** None was tested. The first ones with the current cache format were published on 2026-12-21, after the prototype (PR [#1534](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/pull/1534)). Story 02 must test one.
- **The fresh database (procedure 5).** Nobody has run it from start to finish. Story 02 must run it once on PostgreSQL.

### Facts That Shape the Design

1. **Changing the stored hash and running the DDL again is not enough.**
   An extension can reference a core resource that nothing referenced before, and the core table then needs a new `*_RefKey` unique constraint.
   That constraint is written inside `CREATE TABLE IF NOT EXISTS` (`src/dms/backend/EdFi.DataManagementService.Backend.Ddl/RelationalModelDdlEmitter.cs:370`), which skips a table that exists.
   Both engines failed on the first foreign key that needed the constraint, and rolled back cleanly.

2. **Resource key ids can move.**
   They are assigned by sorting project and resource names (`src/dms/core/EdFi.DataManagementService.Core/Startup/ResourceKeySeedProvider.cs:66-70`).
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
| D7 | Claims: apply each fragment once, as ODS does with its scripts. Add what is missing, move a claim that the fragment puts under another parent, and overwrite only the grants that the fragment names. |
| D8 | A fresh database and a reload is the fallback for a change that is not additive. |
| D9 | The core project always gets the first resource key ids. |
| D10 | For an extension update that is not additive, the operator can supply a migration script and keep the database. |
| D11 | A setting excludes an extension from the API and keeps its data, as in ODS. |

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

- **The schema files can look additive while a table changes.** The table name for an extension site inside an inlined object depends on how many sites share the base table (`docs/RELATIONAL-BACKEND.md:543-548`, DMS-1726). A new site can therefore rename an existing table. A column can also become a computed alias.
- **The table models can look unchanged while the API changes.** A removed descriptor has no table of its own, and a property can become required while its column stays nullable.
- **A matching hash does not prove that the real tables match.** The hash does not include the generated DDL, so a database from an earlier release can have the same hash and different tables (`docs/RELATIONAL-BACKEND.md:568-570`).

| Check | Compares | Delivered by |
| --- | --- | --- |
| 1. Schema files | The installed version of each project with its new version | Story 04 |
| 2. Table models | The table model of the starting schema with the one of the target schema | Story 02 for new extensions, story 04 for updates |
| 3. Real database | The catalog with the expected schema, before the first write and before the commit | Story 02 |

Story 02 accepts only new extensions, so it does not need check 1.
Its starting-schema check already proves that the installed schemas did not change (fact 3).
It also needs only a part of check 2 (see [Check 2](#check-2-table-models)).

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

**Every current table, column, key and constraint must be unchanged, except for the two cases after this list.**
Existing tables can gain only:

- Nullable columns.
- Unique constraints that contain the table's whole primary key, for example `DocumentId` in a root table and `CollectionItemId` in a collection table. The key is already unique, so existing rows cannot break the constraint.
  A collection table gets its constraint only when a child table points to it (`src/dms/backend/EdFi.DataManagementService.Backend.RelationalModel/SetPasses/StableCollectionConstraintPass.cs:98`). An extension that adds a field to `contacts.electronicMails[*]` therefore adds `(CollectionItemId, Contact_DocumentId)` to a core table.
- Check constraints over new columns.
- Foreign keys that include a new nullable column, and their indexes. An optional reference always adds one (`src/dms/backend/EdFi.DataManagementService.Backend.RelationalModel/SetPasses/ReferenceConstraintPass.cs:252-260`). Existing rows satisfy it, because the new column is `NULL`.
- Authorization indexes that are not unique. An extension resource that reaches a student, contact or staff member through a core table can add one there, or add `DocumentId` to the included columns of an existing one (`src/dms/backend/EdFi.DataManagementService.Backend.RelationalModel/SetPasses/DeriveAuthorizationIndexInventoryPass.cs:484`). Such an index does not limit the data.
- New triggers. The target DDL creates them. For example, an education organization type of an extension gets `TR_<name>_AuthHierarchy_Update` when it gains its first reference to a parent (`src/dms/backend/EdFi.DataManagementService.Backend.RelationalModel/SetPasses/DeriveAuthHierarchyPass.cs:88-92`).

**One loss is allowed:** a non-unique index, for a foreign key or for authorization, whose columns are the first columns of a new unique constraint on the same table.
Sample does this to one authorization index on `edfi.InterventionStudy`.
The tool keeps the index and reports it.

**One change is allowed, on SQL Server only:** the `ON UPDATE` action of an existing reference key.
SQL Server allows only one cascade path to a table, so a new optional reference can change an existing key from `CASCADE` to `NO ACTION` ([sql-server-pruning.md](../backend-redesign/design-docs/sql-server-pruning.md#select-a-survivor)).
The columns, the target and the `ON DELETE` action of the key must stay the same.
The check matches the key by its columns, not by its name, because a long name contains a hash of the action (`src/dms/backend/EdFi.DataManagementService.Backend.RelationalModel/Constraints/ConstraintNaming.cs:230`).

**Which story delivers each rule.**
A new extension can only add unique constraints to existing tables, and add, widen or replace their foreign-key and authorization indexes.
Story 02 delivers the rules for those.
Only an update can cause the other changes: nullable columns, check constraints, foreign keys, triggers and the `ON UPDATE` action.
Story 04 delivers those rules, with their part of [step 6](#transaction-steps-d3). Until then, the tool refuses these changes.

**What the check reads from `DerivedRelationalModelSet`** (`src/dms/backend/EdFi.DataManagementService.Backend.External/DerivedRelationalModelSetContracts.cs:603`):

| Part | Compared |
| --- | --- |
| `ConcreteResourcesInNameOrder` | The storage kind, and for each table its key, columns and constraints. For each column, the type, whether it allows `NULL`, the collation flag, and whether it is stored or a computed alias, with the columns that the alias uses. |
| `AbstractIdentityTablesInNameOrder` | The table, in the same way |
| `TrackedChangeTablesInNameOrder` | The columns and the primary key |
| `IndexesInCreateOrder` | Name, table, kind, key columns, included columns and uniqueness |
| `TriggersInCreateOrder` | Name and table only. The target DDL replaces the body. |
| `AbstractUnionViewsInNameOrder`, `AuthEdOrgHierarchy` | Not compared. The target DDL replaces the views and the triggers. |

JSON paths and reference bindings do not change a table, so check 1 covers them.

### Check 3: Real Database

The tool reads the database catalog twice:

- **Before it writes.** Every object that the starting schema expects must exist with the same shape. A database that missed a release change is refused here, even when its hash matches. If the database already has the hash of the target, the tool compares it with the target schema instead.
- **Before the commit.** Every object that the target schema expects must exist with the same shape. If one does not, the transaction rolls back.

The [comparison rules](#comparison-rules) below say which differences are accepted.

**The check reads only the schemas of the starting and target models:** `dms`, `auth`, one for each project, and their `tracked_changes_*` schemas.
The Configuration Service can share the database with DMS, and in the default Docker setup it does (`eng/docker-compose/README.md:315-319`).
Its `dmscs` tables are not part of the comparison.

**The expected shape comes from a reference database.**
This is an empty database on the same server, with the same collation as the real one.
The tool provisions the starting schema there in a transaction, reads the catalog and rolls back.
Then it does the same with the target schema.
The reference database is empty again at the end.

There are two ways to provide it:

- By default, the tool creates it and drops it. If the tool stops before that, it prints the name.
- With `--reference-connection-string`, the operator gives an empty database that already exists. The account then does not need permission to create one.

**This follows ODS.**
The ODS deploy tool also creates a database when it needs one, and the ODS update guide starts with a blank database that the operator prepares.
The prototype compared its results in the same way.

The alternative is to compute the expected catalog from the table models.
That needs new code to translate every type and expression into the form that each engine prints, and several fixed `dms` tables have no model to start from.

**The check compares every property that the engine would script for a column, a constraint or an index.**
Only the differences in the [comparison rules](#comparison-rules) are accepted. A property that nobody thought of then counts as a difference, as in check 1.

| Object | PostgreSQL | SQL Server |
| --- | --- | --- |
| Column | `format_type`, `NOT NULL`, default, identity, stored or virtual generated column, collation | Type with length, precision and scale, `NULL`, default, identity, computed expression, `PERSISTED`, collation |
| Constraint | `pg_get_constraintdef`, and whether it is enforced and validated | Columns, referenced columns, actions, expression, and whether it is enabled and trusted |
| Index | `pg_get_indexdef`, and whether it is valid | Key columns with their direction, included columns, filter, uniqueness, and whether it is enabled |

PostgreSQL 18 also stores each `NOT NULL` as a constraint. The check reads it as part of the column.
For a trigger, the check also reads whether it is enabled.

**The current introspector does not read enough**, so story 02 must extend it on both engines. Two cases show why:

- It records that a column is computed, but not its expression. A database from before 8.1.1 can have a computed column that depends on a `_Present` column that the 8.1.1 runtime no longer writes, and `GET` then omits a required value without an error (`docs/RELATIONAL-BACKEND.md:578-587`).
- It does not record that a column is an identity column. A migration script can create a resource table with an identity `DocumentId` by mistake. In a test on both engines, the column query of the introspector returned the same values for this column and for the right one, and an insert with a `DocumentId` then failed. DMS always sends that value, so every `POST` to the resource would fail.

It also misses the precision of `datetime2`, `time` and `timestamp` columns.

The test helper `DmsTargetComparison` already reads the index and trigger details (`src/config/clis/EdFi.DmsConfigurationService.Upgrade811.Tests.Integration/DmsTargetComparison.cs:17-73`).

#### Comparison Rules

- Functions, views and triggers are compared by name only, because the target DDL replaces their bodies. A migration script runs before that DDL, so the tool replaces them once more, before the script (see [step 2](#transaction-steps-d3)).
- The definitions are compared as text. On PostgreSQL 18.6, all 6,609 column definitions and all the index definitions of a database with Data Standard 5.2 and Sample were the same after a dump and restore.
- Column position is ignored, because `ALTER TABLE` adds columns at the end.
- A column in the schema of an extension that is nullable in the database and `NOT NULL` in the expected schema is reported, not refused. In any other schema it is refused. Before the commit, only the columns that were already reported may still differ, so a migration script that forgets a `NOT NULL` still fails.
  Databases that came from 8.1.0 need this rule. 8.1.1 made `OnBusRoute` `NOT NULL` in two Sample tables, and the 8.1.1 upgrade utility does not change those columns. DMS reads and writes them correctly (`docs/changelog/8.1.1.md:383-386`).
  The other schemas do not need it. In the generated DDL of Data Standard 5.2, TPDM and Sample, for both engines, these two columns are the only ones that became `NOT NULL` after 8.1.0.
- The expression of a check constraint is compared as text, and the constraint must be enabled and validated. The name is not enough: a migration script can create a constraint with the right name and a wrong condition, and DMS would then fail on valid data.
  PostgreSQL prints some of these expressions differently after a dump and restore. The tool therefore also accepts the text that PostgreSQL prints after the expected constraint is created again from its own printed text. It does this in the reference database, so it needs no list of known differences.
  In a test on PostgreSQL 18.6 with Data Standard 5.2 and Sample, a dump and restore changed 3 of 347 check constraints, all on fixed `dms` tables with a list of values. Creating them again gave exactly the restored text. This was not tested on SQL Server.
- An extra object is reported, not refused. Databases from earlier releases can have harmless leftovers, such as `dms.Document.CreatedAt`.
- A trigger of the starting schema that the target does not have is not such an extra object. [Step 6](#transaction-steps-d3) drops it, and if it is still there before the commit, everything rolls back. Any other extra trigger is reported.
- An extra object that can reject a write is refused. This means a `NOT NULL` column without a default, an extra unique, check or foreign-key constraint, or an extra unique index.
- An extra column is also refused in the five tables that `dms-document-cache` compares exactly: `dms.DataStoreIdentity`, `dms.ResourceKey`, `dms.DocumentCache`, `dms.DocumentCacheState` and `dms.DocumentProjectionWork` (`src/dms/backend/EdFi.DataManagementService.Backend/DocumentCacheInventoryValidatorSupport.cs:208-354`). That tool also runs the [restamp](#migration-script-d10), and it refuses such a database even when the cache is disabled. The operator would find out only after the commit.

The second read must see changes that are not committed yet.
`ISchemaIntrospector` opens its own connection today, so it needs an overload that uses the open transaction (`src/dms/clis/EdFi.DataManagementService.SchemaTools/Introspection/ISchemaIntrospector.cs`).

---

## Database Changes

### The Command (D2)

**The schema tool gets one new command, `api-schema-tools ddl extend`.**
Operators already use this tool, and the DMS runtime stays validate-only.
Each run changes one database.

| Option | Use |
| --- | --- |
| `--schema`, `--connection-string`, `--dialect`, `--timeout` | The same as in `ddl provision`. `--schema` lists the target packages: the core and every extension, old and new. |
| `--current-schema` | The packages that the database has now: the core and every installed extension. Needed only when an installed extension changed. |
| `--offline-writer-admission closedAndDrained` | Confirms that DMS and every other writer are stopped (D5). Required, except with `--dry-run`. |
| `--migration-script` | The operator's script for an extension update that is not additive (D10). |
| `--reference-connection-string` | An empty database for [check 3](#check-3-real-database). Without it, the tool creates a temporary one. |
| `--dry-run` | Runs the checks, prints the result and does not change the DMS database. It still needs the reference database. |

**The tool looks for the target first.**
It compares the stored hash with the target's. If they are equal, it runs the [preflight](#preflight) with the target schema, and then check 3 against the target schema.
If everything matches, it reports success and writes nothing, whatever `--current-schema` has, and it does not run the migration script.
If the hash is the target's but something else differs, it refuses and lists the differences.
Only when the hash is not the target's does it look for the starting schema.

**How the tool finds the starting schema:**

1. It reads the installed projects from `dms.SchemaComponent`.
2. Without `--current-schema`, it takes the target packages and drops the projects that the database does not list.
   With `--current-schema`, it takes those packages.
3. It computes the schema hash of that set. The hash must equal the one in `dms.EffectiveSchema`.
4. It runs the [preflight](#preflight) with that set.

The hash does not include the id order (`src/dms/core/EdFi.DataManagementService.Core/Startup/EffectiveSchemaSetBuilder.cs:43-50`), so step 4 is needed.
When the hash does not match, the tool cannot say which package is wrong, because `dms.SchemaComponent` stores the version of each project but not its hash.
There are only three outcomes:

| What the database has | Action |
| --- | --- |
| Exactly the target | Do nothing, and report success |
| Exactly the starting schema | Extend it |
| Anything else | Refuse without writing |

#### Preflight

**The tool uses the check that `ddl provision` already has for a completed database**, `PreflightSeedValidation` (`src/dms/clis/EdFi.DataManagementService.SchemaTools/Provisioning/DatabaseProvisionerBase.cs:136`).

- It compares the resource keys and components of the schema with the rows in `dms.ResourceKey` and `dms.SchemaComponent`, and with the stored count and seed hash.
- It requires the single rows of `dms.DataStoreIdentity` and `dms.DocumentCacheState`. It checks that they exist and are valid, and does not compare them with the reference database.
  Without the row in `dms.DocumentCacheState`, every write of a document fails, also when the cache is disabled (`src/dms/backend/EdFi.DataManagementService.Backend.Ddl/CoreDdlEmitter.cs:1338-1349`). Check 3 does not find this, because it reads only the catalog.
- With `--migration-script`, it also requires what the [representation restamp](#migration-script-d10) requires: `ProjectionLifecycleState` is `Disabled` or `Tracking`, and `CacheAheadRecoveryRequired` is not set (`src/dms/backend/EdFi.DataManagementService.Backend/RepresentationRestampCommand.cs:416-445`). `ddl provision` accepts the other states.
  Without this, an interrupted cache rebuild would let the update commit, and the restamp would then be refused. The operator would have to rebuild the whole cache during the outage. When the flag is set, there may be no supported recovery (`reference/document-cache-documentation/operations-runbook.md:352-358`), and only the backup would be left.
  The tool checks this for every run with a script, because the operator can add resources to the restamp that the tool does not know. It does not check it when the database already has the target, because nothing is written then.

The preflight runs before the first write, so the dry run shows these problems too.
It opens its own connection today, so it needs an overload that uses the open transaction, for [step 1](#transaction-steps-d3).

### Transaction Steps (D3)

**Every change to the database happens in one transaction, and the order matters.**
Before it, the tool runs checks 1 and 2, and reads the expected catalogs from the [reference database](#check-3-real-database).
DMS is already stopped at that point, so this work is part of the outage. Story 02 must record the total time.

1. **Lock and check again.**
   Lock `dms.EffectiveSchema`, `dms.SchemaComponent` and `dms.ResourceKey`, in the same way as `ddl re-stamp` (`src/dms/clis/EdFi.DataManagementService.SchemaTools/Restamping/SchemaRestampSql.cs:15-30`).
   Look for the target again on the locked rows, and then repeat the whole starting-schema check.
   Then run check 3 against the starting schema.
2. **Run the migration script, if there is one** (D10).
   First run the DDL of the starting schema, as `ddl provision` does on a finished database. Check 3 has just proved that every table is there, so this only replaces the functions, views and triggers.
   After the script, check that the transaction is still open, and that no row uses the id of a removed resource.
3. **If ids move, move them** (D4).
   Drop the foreign keys on `ResourceKeyId`, disable the triggers on the affected tables, update the ids, and enable the triggers.
4. **Prepare `dms.ResourceKey`.**
   If ids moved, delete all its rows and insert the target ones. An update in place would collide on the primary key.
   If no id moved, delete the rows of removed resources, keep the others, and update only a `ResourceVersion` that changed. Step 2 already proved that nothing uses the removed ones. The foreign key from `dms.Document` is still there and would block deleting the rest.
5. **Replace the `dms.SchemaComponent` rows and update `dms.EffectiveSchema`.**
   This must come before step 7, because the DDL starts with a guard that refuses a different stored hash.
6. **Add to existing tables what the DDL would skip:** the columns, unique constraints and checks that [check 2](#check-2-table-models) allows.
   `CREATE TABLE IF NOT EXISTS` ignores a table that exists (fact 1).
   The emitter can already render one column and one constraint (`src/dms/backend/EdFi.DataManagementService.Backend.Ddl/RelationalModelDdlEmitter.cs:423` and `:2869`).
   If an authorization index gains an included column, drop the old index here. Its name does not change, so the DDL would skip it. Step 7 creates it again.
   If the `ON UPDATE` action of a foreign key changes, drop the old key here. Step 7 creates it again. In a test on SQL Server 2025, the update failed with error 1785 (multiple cascade paths) when the old key stayed.
   If a migration script ran, correct the rows that only triggers write (see [Migration Script](#migration-script-d10)). This must come before step 7, because the new foreign keys need these rows.
   If a migration script ran, also drop the old triggers that the target does not have: each trigger that the starting schema has on a table that stays, and that the target schema does not have. On PostgreSQL, drop its function too. The DDL replaces only the triggers of the target.
7. **Run the unchanged target DDL.**
   It creates the new objects, adds the missing foreign keys, inserts the new resource keys, and replaces the functions, triggers and views.
8. **Run check 3 against the target schema.** Commit only if it passes.

**Why step 4 cannot be left to the DDL when ids move.**
The DDL adds the foreign key from `dms.Document` to `dms.ResourceKey` in its phase 6, and inserts the resource keys in phase 10.
With the old rows still in place, the foreign key would be checked against the wrong keys.

### Moving Resource Key Ids (D4)

**The tool gives every resource the id that a freshly provisioned database would have.**
An extended database is then the same as a new one with the same packages, so the runtime does not change.

These tables store the id:

| Table | Foreign key that step 3 drops |
| --- | --- |
| `dms.Document` | `FK_Document_ResourceKey` |
| `dms.Descriptor` | `FK_Descriptor_DocumentResourceKey` |
| Each abstract identity table, such as `edfi.EducationOrganizationIdentity` | `FK_<table>_DocumentResourceKey` |
| `tracked_changes_edfi.Descriptor` | none |

**`dms.Descriptor` needs two passes.**
Old and new ids overlap, and two descriptor types can share a URI, so the unique index `UX_Descriptor_UriLowered_ResourceKeyId` can fail in the middle of an update.
PostgreSQL checks it row by row, and SQL Server checks it at the end of the statement.
On both engines, the first pass sets the negative of the new id and the second pass sets the new id.
On PostgreSQL 18.6, a small test on 2026-12-23 failed with one pass and passed with two.

**Triggers are disabled during the move, so no `ContentVersion` changes and nothing enters the change history.**
On PostgreSQL this must be `DISABLE TRIGGER USER`.
`DISABLE TRIGGER ALL` also covers the system triggers of foreign keys, and only a superuser can do that.

**Why DMS does not keep ids stable, as ODS does.**
In ODS, a new extension never changes an existing id.
DMS could do the same by adding new keys at the end instead of sorting them.
This design does not, for two reasons:

- DMS computes the ids from the schema. With ids that depend on the history of each database, DMS would have to read them from the database, which is a larger runtime change.
- An extended database would differ from a new one with the same packages, which makes support and testing harder.

The operator still gets the ODS result: the data stays, and API clients never see these ids.
D9 removes the expensive case, which is moving the core ids.

### Core Ids First (D9)

**The core project always gets the first ids, whatever the extensions are called.**
The sort changes from `(ProjectName, ResourceName)` to `(isExtensionProject, ProjectName, ResourceName)`, with ordinal comparison.
Ids are still 1 to N, and the seed hash keeps its `v1` format.

Without this, a project that sorts before `Ed-Fi`, such as `Alpha`, `EPP` or `Eastern`, moves every core id.
In the prototype that was 474 ids, and 36.5 seconds for 1.5 million documents.
D9 removes only those moves. Moves between extensions stay, so story 03 is still needed.
This matters most on Data Standard 5.2, where the default deployment and the published templates contain the core and TPDM.
An extension whose name starts with `A` to `S`, such as Sample, sorts before `TPDM` and moves its 33 ids.

| Prototype case | Ids moved today | With D9 |
| --- | --- | --- |
| Core + Sample | 0 | 0 |
| Homograph added after Sample | 7 | 7 |
| Sample 1.0.0 to 1.1.0 | 6 | 6 |
| Core + `Alpha` | 474 | 0 |

**What changes:**

- **One place in the product.** DMS and the schema tool both register the same `ResourceKeySeedProvider` (`src/dms/clis/EdFi.DataManagementService.SchemaTools/Program.cs:139`, `src/dms/core/EdFi.DataManagementService.Core/DmsCoreServiceExtensions.cs:101`). The sort is at `src/dms/core/EdFi.DataManagementService.Core/Startup/ResourceKeySeedProvider.cs:66-70`.
- **The core is found by its flag, not by its name.** Each project declares `isExtensionProject`, and exactly one core project is required (`src/dms/core/EdFi.DataManagementService.Core/ApiSchema/ApiSchemaAssetManifestReader.cs:262-273`).

**What does not change:**

- **Ids in standard deployments.** All 38 generated SQL files in the repository that contain resource keys, 19 for each engine, already list `Ed-Fi` first. So do both schema sets that the 8.1.1 upgrade utility accepts.
- **Existing databases with standard packages.** Both schema sets that the 8.1.1 upgrade utility accepts, and every published template, list `Ed-Fi` first, so their ids do not change and no migration is needed.
  The exception is a database with a project that sorts before `Ed-Fi`, such as `Alpha`. It answers 503 after the upgrade and must be created again. This is a breaking change, and the 8.2.0 changelog must say so. `ddl extend` knows only the new order.
  An established CDC deployment with such a project has no supported upgrade for this change, and must stay on its current release. A fresh database would bring the API back and lose the CDC deployment ([D6](#cdc-d6)).
  An operator can check before the upgrade. The database is affected when this query returns a project other than `Ed-Fi`: `SELECT "ProjectName" FROM dms."ResourceKey" WHERE "ResourceKeyId" = 1`.
- **`RelationalMappingVersion`.** A new value would change every hash, and every existing database, Preview included, would answer 503.
  The version policy plans `v4` for the first qualifying mapping change after 8.1 (`reference/design/backend-redesign/design-docs/data-model.md:508-510`). D9 does not need it: no table or column changes, and the seed hash already detects a different id order.

**The rule in the design docs changes.**
`ddl-generation.md:661` says that ids must be deterministic for a given `EffectiveSchemaHash`.
After D9, one hash can have two id orders, one from before the change and one from after.
Story 01 replaces that sentence with:

> Because `ResourceKeyId` is persisted in core tables and indexes, `ResourceKeyId` assignments must be deterministic for a given effective schema and release. `EffectiveSchemaHash` identifies the schema, and `ResourceKeySeedHash` proves which assignment a database uses. A consumer that uses `ResourceKeyId` values must check both.

The sort rule at `ddl-generation.md:669` becomes:

> Sort pairs with the core project first, then by `(ProjectName, ResourceName)`, using **ordinal** (culture-invariant) string ordering.

The code already follows the new rule.
DMS checks both hashes before it serves a resource, and the mapping-pack format requires the seed check (`reference/design/backend-redesign/design-docs/mpack-format-v1.md:218-226`).
Two consumers check only the schema hash, and neither uses `ResourceKeyId` values: the template selection of the Configuration Service (`src/config/backend/EdFi.DmsConfigurationService.Backend/DataStoreProvisioning/Catalog/TemplateArtifactCatalog.cs:549-552`) and the available-change-versions endpoint (`docs/RELATIONAL-BACKEND.md:918-919`).

**Edits that story 01 owes**, besides the sort:

- `reference/design/backend-redesign/design-docs/ddl-generation.md:623`, `:661`, `:669` and `:736`
- `reference/design/backend-redesign/design-docs/data-model.md:45-46`
- The comments in `ResourceKeySeedProvider.cs` and `IResourceKeySeedProvider.cs`
- The test helper `RuntimePlanFixtureModelSetBuilder.cs:453-456`, which repeats the sort

### Migration Script (D10)

**When an extension update is not additive, the operator can write a script for the refused changes and keep the database.**
ODS does this today, by hand.
DMS adds safety: the script, the id move and the final check are one transaction, so a wrong script changes nothing.

- **What the script covers.** Only the differences that checks 1 and 2 refuse. `--dry-run` lists them, and names the ones that need two updates (see below). The tool still makes the additive changes, and skips those that the script already made. The operator can also compare with a blank database of the target version, as in ODS.
- **When it runs.** In step 2, after the starting-schema check and before the ids move. The triggers are still enabled, but they know only the old columns. A document gets a new `ContentVersion` only when the script changes a column that already exists.
  **The triggers must be the ones of this release.** A database can keep old ones after an upgrade (`docs/changelog/8.1.1.md:473-474`), and check 3 compares only their names. The tool therefore runs the DDL of the starting schema before the script.
  In a test on PostgreSQL 18.6 and SQL Server 2025, a stamp trigger that did not look at a column missed the script's change to it: no document got a new `ContentVersion`. With that DDL first, every changed document got one. It took 2.3 seconds on PostgreSQL and 43 seconds on SQL Server with Data Standard 5.2 and TPDM, and this is part of the outage.
  No released database is known to have such a trigger: the ones of 8.1.0 look at the same columns as today's. It can happen when somebody added a column by hand and did not run `ddl provision` afterward.
- **New columns and tables.** They do not exist yet when the script runs. A script that needs one must create it, with the definition from `ddl emit`.
- **How the result is proven.** Checks 1 and 2 report instead of refusing. Check 3 still decides: the real tables must match the target schema, or everything rolls back.
- **What the tool cannot prove.** A difference that exists only in the schema file, such as a higher `minItems` or a new `pattern`, has no table to check. The tool lists these differences, and the operator is responsible for the data. The tool also cannot know whether the values that the script wrote are right. ODS has the same limits.
- **Rows that only triggers write.** The table `auth.EducationOrganizationIdToEducationOrganizationId`, which relationship authorization uses, and the abstract identity tables get their rows only from triggers. When the script runs, the target triggers do not exist yet, and creating a trigger does not process old rows. Check 3 does not see the difference, because it reads only the catalog.
  At the end of step 6, the tool therefore does two things, and the operator does nothing:
    - It builds the rows of the `auth` table again from the parent columns of the target tables. `AuthEdOrgHierarchy` lists these columns for each type (`src/dms/backend/EdFi.DataManagementService.Backend.External/AuthEdOrgHierarchyContracts.cs`).
    - It makes each abstract identity table match the query of its target view, for example `edfi.EducationOrganization_View`. It adds the missing rows and deletes the extra ones. The view in the database is still the old one, so the tool takes the query from the table model (`AbstractUnionViewsInNameOrder`). If the update adds an abstract identity table, the tool creates it first, as the target DDL does.

  Both skip the types whose tables do not exist yet, because those have no rows.
  **This happens before the target DDL, because the DDL adds the foreign keys and does not fill these tables.** One update can turn an installed type into an education organization type, and also fill a new reference to it. In a test on PostgreSQL 18.6 and SQL Server 2025, the new foreign key failed when the rows were corrected after the DDL. When they were corrected before it, the update worked, and the links and the catalog were the same as in a fresh database.
  For the same reason, the script must not add a foreign key to an abstract identity table. Step 7 adds it.

  Without this correction, three updates left wrong rows in a test on both engines with the triggers of Data Standard 5.2: a type that gains its first parent had no links to it, a type that loses its parent kept the old links, and an installed type that becomes an education organization type had no identity rows. In the first case, the catalog was the same as in a fresh database, and one query over the parent columns gave exactly the links of a fresh load.
  The tool corrects the `auth` table and does not refuse a difference, because the triggers can already leave one today, for example after two agencies were each other's parent. The query must also stop when the parents form such a loop. On SQL Server, the test added links in rounds until a round found no new one.
- **Old triggers.** An update can remove the reason for a trigger while its table stays. The target DDL does not drop such a trigger, so the tool does it in step 6. It finds them by comparing the two catalogs of the reference database, because PostgreSQL splits some triggers of the table model in three. If the script already dropped one, that is not an error.
  In a test on PostgreSQL 18.6 and SQL Server 2025, with an edited Data Standard 5.2, two updates went wrong when the old triggers stayed:

  | Update | Triggers that stay | Result |
  | --- | --- | --- |
  | A type loses its last parent | `TR_<name>_AuthHierarchy_Update` | Every later update of that type fails, because the trigger reads a column that is gone (`42703` on PostgreSQL, error 207 on SQL Server) |
  | A type stops being an education organization type | `TR_<name>_AbstractIdentity` and the three `TR_<name>_AuthHierarchy_*` | No error. Each new row still gets an identity row and hierarchy links. |

  Both worked after these triggers were dropped.
- **Removed resource.** The script must delete its rows, including those in `dms.Document`, `dms.Descriptor`, `tracked_changes_edfi.Descriptor` and the abstract identity tables. If a row still uses the removed id, the tool refuses and names the resource and the number of rows. The script leaves `dms.ResourceKey` alone, because step 4 deletes the row there.
  The script must also drop the resource's tables, and its table in `tracked_changes_*`. The DDL never drops a table, and check 3 refuses the constraints and `NOT NULL` columns that stay.
  The change history of the resource goes with it, and its endpoints then answer 404. Clients that follow Change Queries never see the last deletes, and also not the ones that the script makes. They must delete their copies themselves (see step 1 of [procedure 4](#procedure-4-update-an-extension-with-a-migration-script-d10)).
- **Renamed resource.** Not supported in the first version. The tool sees one removed resource and one new one, so it refuses while the old documents exist. The operator needs a fresh database (D8).
- **New required reference or descriptor whose type is also new.** Not supported in one update in the first version when existing rows need a value. The script runs before the keys of new resources exist, so it cannot create the values.
  The operator makes two updates: first a version where the property is optional, and then, after the values are loaded through the API, the version that requires it, with a script for that change.
- **Different JSON for old documents.** If a `GET` of an old document returns different JSON after the update, the operator must run the [representation restamp](../../../src/dms/clis/EdFi.DataManagementService.DocumentCacheAdmin/README.md#representation-restamp) for that resource. Otherwise the `ContentVersion` does not change, and clients that follow Change Queries do not see the new content.
  This happens when a property is removed, renamed or moved, when its type changes, or when the script fills a new required property. It also happens when the script only renames the column, or when the new version keeps the old column with `relational.nameOverrides` and no row changes. In a test on both engines, filling a new column or a new child table from an old column left the `ContentVersion` as it was.
  The tool names each resource where check 1 or 2 refuses a difference, with two exceptions: a validation rule that keeps the type, such as a higher `minItems`, and an existing optional property that becomes required. In the second case the column already exists and the tool has just replaced the triggers, so each document that the script changes gets a new `ContentVersion`. A kind of change that nobody thought of is then named too.
  The list has only concrete resources of the target schema, because the restamp refuses any other name (`src/dms/backend/EdFi.DataManagementService.Backend/RepresentationRestampStoreHelpers.cs:21-37`). For `_ext` data, also when the update removes the whole extension of a core resource, the tool names the core one, for example `Ed-Fi` `Contact`. A removed resource has no documents left, so the tool shows it only with the changes and not in this list.
  The tool does not know what else the script fills. If the script fills a new optional column or a new child table, the operator must restamp that resource too.
- **Still refused, with or without a script:** a change to the core package, and a CDC-enabled database.

**The script cannot end the transaction.**
A script that commits would keep its changes when a later step fails, so the tool must stop this and not only detect it:

- **PostgreSQL.** The tool runs the script through PL/pgSQL `EXECUTE`, which refuses `COMMIT` and `ROLLBACK`. In a test on PostgreSQL 18.6, the refused script left nothing behind, and a script with several valid statements worked.
- **SQL Server.** The tool runs each batch with `INSERT ... EXEC`, which refuses a `ROLLBACK`, and a `COMMIT` of the tool's transaction. The tool then rolls everything back. A batch can still have its own `BEGIN TRAN` and `COMMIT`.
  In a test on SQL Server 2025 with `sqlcmd`, the refused batches left nothing behind, also when a `TRY`/`CATCH` block did the `ROLLBACK`. Story 05 must prove it with the .NET client that the tool uses.
- **The limits on SQL Server.** The script cannot return rows, and cannot use `INSERT ... EXEC` itself. A `#temp` table exists only in the batch that creates it.

SQL Server scripts can use `GO`, which the tool already splits.
PostgreSQL scripts cannot use `psql` commands such as `\i`.

### DMS Must Be Stopped (D5)

**Every DMS instance and every other writer to the database must be stopped during the run.**
DMS checks the schema once and caches the result until it restarts (`src/dms/core/EdFi.DataManagementService.Core/Middleware/ValidateDatabaseFingerprintMiddleware.cs:60-63`).
If ids moved while it was running, it would save documents under the wrong resource.

The operator confirms this with `--offline-writer-admission closedAndDrained`, the option that `dms-document-cache` already uses.
It is a confirmation only. The tool does not stop DMS or prove that it is stopped.
`--dry-run` does not write to the DMS database, so it does not need the option.

### CDC (D6)

**The first version refuses a database that has, or had, CDC.**
Moving ids updates rows in `dms.Document`, which is one of the captured tables, so CDC would record one change for each document that moved.
There is also no supported way to change the schema of an established CDC deployment.
PR [#1542](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/pull/1542) made SQL Server CDC available again, so the refusal applies to both engines.

| Engine | The tool refuses when |
| --- | --- |
| Both | The table `dms.CdcHeartbeat` exists. Only the CDC setup creates it (`reference/design/backend-redesign/design-docs/data-model.md:870-873`). |
| SQL Server | `is_cdc_enabled` is 1 for the database in `sys.databases` |

The CDC cleanup does not drop `dms.CdcHeartbeat`, so a database whose CDC was retired is refused too.
This is the safe side for a first version.

**The message says to defer the change. It does not suggest a fresh database.**
The first CDC version cannot replace the database behind an established deployment, not even with one that the operator prepared (`reference/design/backend-redesign/design-docs/cdc/cdc-streaming.md:1038-1064`).
A fresh database would bring the API back and lose the CDC deployment.
The supported answer is to keep the current packages until a CDC transition is designed.

### Release Precondition

**The database must already match the release of the tool.**
Upgrade the release first, then extend.
The hash check or check 3 enforces this before the first write.
The hash includes `RelationalMappingVersion`, so a database from another release can fail the hash check even with the right packages.
Check 3 accepts one leftover of an upgrade: an extension column that is still nullable (see [Comparison Rules](#comparison-rules)).

The reverse also matters.
A later release upgrade utility covers an extended database only if its schema set is qualified.
The 8.1.1 utility, for example, accepts only two exact schema sets (`docs/UPGRADE-8.1.1.md:90-100`).

### Refusals

Every refusal happens before a commit and leaves the database as it was.
The message lists what was found and what to do next:

| Reason | The message says |
| --- | --- |
| The database has, or had, CDC | Defer the change and keep the current packages |
| An extension update is not additive | Use `--migration-script` (from story 05), or a fresh database (D8) |
| The same, when `ddl re-stamp` would accept the change | Also names the manual route of [DMS-1774](https://edfi.atlassian.net/browse/DMS-1774): fix the values, apply the change, run `ddl re-stamp --migration-completed` |
| An installed extension is missing from `--schema` | Keep its package loaded |
| The real tables do not match the starting schema, or the target schema when the database already has its hash | Lists the differences. Upgrade the database to this release first, or use a fresh database (D8). |
| The packages do not match the stored hash | Shows the stored and the computed hash. Pass the exact core and extension packages that the database has now, in `--current-schema` (from story 04) for an extension update. Two builds with the same version can have different content. If the packages are right, the database is from another release. Upgrade it first. |
| A fixed row is missing or damaged, for example in `dms.ResourceKey`, `dms.DataStoreIdentity` or `dms.DocumentCacheState` | Names it. Restore a backup that has it, or use a fresh database (D8). The message must not repeat the advice of `ddl provision` to drop the database. |
| The run has a migration script, and the document cache is `Resetting` or `Rebuilding`, or its recovery flag is set | Names the state. First finish the interrupted cache command or the recovery, with the packages that the database has now (see the [document cache runbook](../../document-cache-documentation/operations-runbook.md)). |
| Any other refusal, such as a changed core package | Use a fresh database (D8). If only the build of the core package is different, pass the build that the database has now. |

`ddl re-stamp` accepts only a change that keeps the format version, the project versions and every resource key (`src/dms/clis/EdFi.DataManagementService.SchemaTools/README.md:217-229`).
The optional property that becomes required in MetaEd 4.10 is such a case.
A new extension version never is.

Until story 03, any change that moves ids is refused. Until story 04, any change to an installed extension is refused.
For moved ids, the message points to D8. A changed extension gets the message for a hash that does not match, which also names D8 for an operator who wants to update the extension.
On a standard Data Standard 5.2 database, this refuses most new extensions (see [Core Ids First](#core-ids-first-d9)). Version 8.2 therefore needs story 03 too.

### Dry Run, Failure and Rerun

**Dry run.**
`--dry-run` runs all three checks up to the first write.
It only reads the DMS database, but check 3 needs the reference database, so the dry run creates one or uses the one from `--reference-connection-string`.
The dry run takes no locks, because DMS can be running, and on SQL Server the locks of step 1 block every new document.
A real run repeats every check under the locks.
It prints the new tables, the changes to existing tables, the number of ids that move with the rows affected, the refused differences, and the extra objects and nullable columns that check 3 found.
It cannot prove step 7 or the final check, because it does not run the DDL.

**Failure.**
Any error before the commit rolls back everything, and the old packages still work.
One thing can stay after a failed migration script: the change versions that it used, because neither engine gives sequence values back.
`newestChangeVersion` can then be higher than before, with no changed document.
This does no harm, and any write that is rolled back does the same (`docs/RELATIONAL-BACKEND.md:1059-1061`).

**Lost connection during the commit.**
The tool cannot know whether the database committed, and it says so.
The operator keeps DMS stopped and runs the same command again.
It finds either the target, and does nothing, or the starting schema, and extends it.
This works with the same `--current-schema` and `--migration-script`, because the tool [looks for the target first](#the-command-d2). The script does not run twice.
The repeated command still names the resources that need the [restamp](#migration-script-d10), because checks 1 and 2 need only the two sets of packages.
`ddl re-stamp` already works this way.

**Output of a successful run.**
The tool prints the target hash, what it changed, and what it left in place: the redundant index that check 2 allows, and the extra objects and nullable columns from check 3.

### Permissions

The command needs what `ddl provision --create-database` needs, plus the right to change existing objects.
With `--reference-connection-string`, it does not need to create a database.

| Engine | Permissions |
| --- | --- |
| PostgreSQL | Owner of the DMS schemas and tables. `CREATE` on the database, for the schema of a new extension. The rights on `edfi_dms_enqueue_owner` that `ddl provision` already requires. `CREATEDB`, for the reference database. |
| SQL Server | `db_owner` in the database. `CREATE ANY DATABASE` on the server, for the reference database. In a reference database that the operator provides, the account must be `dbo`, for example the owner of the database. The `db_owner` role is not enough there, because the DDL accepts an empty database only from `dbo` (`reference/design/backend-redesign/design-docs/ddl-generation.md:572`). |

A smaller set on SQL Server may be enough, but it was not tested.
The DMS runtime account needs none of this.

### DMS Runtime Changes

For the database changes, only two things change in the runtime. D11 adds a setting (see [Exclude an Extension](#exclude-an-extension-d11)).

- The sort in `ResourceKeySeedProvider.cs` (D9).
- The messages for a schema hash that does not match. Today they tell the operator only to provision a fresh database:

| Message | Under `src/dms/core/EdFi.DataManagementService.Core/` | New advice |
| --- | --- | --- |
| 503, primary database | `Middleware/ValidateDatabaseFingerprintMiddleware.cs:60-63` | Also names `ddl extend`, and says to check that DMS loads the same packages. Without that, an operator who already extended the database would only run the command again. |
| Startup log, primary database | `Startup/ValidateStartupInstancesTask.cs:178` | The same |
| 503, snapshot or read replica | `Middleware/ValidateDatabaseFingerprintMiddleware.cs:65-69` | If the primary was extended, create the snapshot again. A read replica follows its primary. If the data store now uses another database, register a copy of that one. |

**The messages for resource keys that do not match stay as they are.**
DMS compares the resource keys only when the schema hash already matches.
`ddl extend` refuses such a database, because its keys are damaged or have the old id order, so naming the command there would be wrong.

---

## Claims Changes (D7)

**Each fragment is applied once, as ODS does with its claims scripts.**
When the Configuration Service starts, it applies the fragments that it has not applied before.
After that, it never touches their claims again, so later edits by an administrator stay.
[DMS-1603](https://edfi.atlassian.net/browse/DMS-1603) implements this section, with the corrections from [fact 5](#facts-that-shape-the-design).

Today the service reads the claims files only when its claims tables are empty.
An operator who adds an extension to a running deployment gets no access to the new resources.

### Applied Once

A new table, `dmscs.ClaimsFragmentJournal`, records each fragment that was applied: its path, its content, and the time.
The path is relative to the claims directory, with `/` as the separator. Paths are compared exactly, so on SQL Server the column needs a binary collation. Linux can have two files whose names differ only by case.
The service also reads fragments from subfolders (`src/config/backend/EdFi.DmsConfigurationService.Claims/Claims/ClaimsCompositionFileSystem.cs:36`), so two extensions can have files with the same name.
It does the work of `DeployJournal` in ODS.
It also gets one entry for the base claims, even when there are no fragments.
An empty journal therefore means only one thing: the claims were stored before the journal existed.

| Fragment file | Action |
| --- | --- |
| Not in the journal | Apply it, and add it to the journal |
| In the journal, same content | Nothing |
| In the journal, different content | Nothing, as in ODS, also when another fragment is applied in the same start. A warning says that a changed fragment needs a new file name or folder. |

- **To change the claims of an extension**, the operator replaces the old file with one that has a new name or folder, for example with the version in it. The old file must go, because the composer adds the same claims twice when it reads both. The file name must still end in `-claims.json`, because the service does not read other files (`src/config/backend/EdFi.DmsConfigurationService.Claims/Claims/ClaimsFragmentComposer.cs:276`).
- **A new fragment that defines a claim set must have a top-level `name`.** Without it, the claim set takes the name of the file (`ClaimsFragmentComposer.cs:428`). A new file name would then create a second claim set, and the applications would stay on the old one. When claims are already stored, such a fragment is a conflict. The error tells the operator to add the `name` that the claim set has now. The initial load still accepts it, as today.
- **A claim that an administrator removes stays removed**, because its fragment is not applied again.
- **The journal always changes in the same transaction as the hierarchy**, in the merge, in the initial load and in `reload-claims`. If the base claims were saved alone and the old journal stayed, a corrected fragment at the same path would never be applied.
  Today `reload-claims` commits the claims first, adds the metadata rows after that, and can then still report a failure (`src/config/backend/EdFi.DmsConfigurationService.Backend/ClaimsDataLoader/ClaimsDataLoader.cs:350-386`). The journal must not wait for that step. `upload-claims` uses the same method, `ReplaceClaimsDocument`, so only `reload-claims` gives it the journal entries.
- **The initial load is one transaction**: the claim sets, the hierarchy, the metadata rows and the journal. It runs when there is no stored hierarchy. It takes the same locks as the merge, and then checks this again.
  Today each claim set is saved alone, before the hierarchy (`src/config/backend/EdFi.DmsConfigurationService.Backend/ClaimsDataLoader/ClaimsDataLoader.cs:101-107`). If a later write fails, the claim sets stay, and the next start skips the initial load because the tables are not empty. The hierarchy would then be missing for good, and with the journal there is one more write that can fail.
  The new condition also repairs a database where an older release failed in this way: the load adds only the claim sets that are missing. If a stored claim set has the name of one in the files and another `isSystemReserved` value, nothing is written, and an error names it.
- **The initial load and `reload-claims`** write the journal for the base claims and for the fragments that they apply. `reload-claims` deletes all the journal entries and writes the new ones, because it replaces the stored document. If either one drops the fragments because one is invalid, it records only the base claims, and the next start tries the fragments again. `upload-claims` does not change the journal.
- **The first merge after an upgrade only adds.** Claims are stored and the journal is still empty, so the service cannot know which fragments were applied before. It adds the claims that are missing, and the claim sets that are missing with all their grants. It overwrites nothing and moves nothing. The log lists each difference that it left. Then it records the base claims and every fragment.
  Without this rule, the upgrade would overwrite edits that were made before the journal existed.
  To apply a difference from the log, the operator gives that fragment a new file name or folder.
- **In `Embedded`, when claims are stored and the journal is empty, the service adds only the entry for the base claims.** It reads no fragments, so there is nothing else to record. Without this rule, the journal would stay empty until the change to `Hybrid`, and the first extension's fragment would only add.
  One side effect: a service that once used `Hybrid` and later changed to `Embedded` applies its old fragments in full when it returns to `Hybrid`. They then overwrite later edits on the grants that they name. To keep those edits, write the current grants into the old files before the change.

### What the Merge Changes

The service composes the base claims and the fragments as it does today, with the existing composer and validation.
The composer runs on the base claims, never on the stored ones.
For an applied file that changed, the service composes the content from the journal, not the one on disk.
Without this, the edit could add a grant to a claim that a new fragment adds, or replace a grant of the new fragment, because the first grant wins. Both happened in a test with the composer.
The composer already reads its files through an interface, `IClaimsCompositionFileSystem` (`src/config/backend/EdFi.DmsConfigurationService.Claims/Claims/ClaimsCompositionFileSystem.cs:9-14`), so it needs no new rule. The interface is `internal` today, so DMS-1603 must open it to the `Backend` project.
Then the merge takes what the new fragments set in the composed document, and compares it with the database, by name:

| What the fragment sets | In the database | Result |
| --- | --- | --- |
| A claim | Missing | Added under the same parent, with its default strategies and all its grants |
| A claim | Exists under another parent | Moved to the parent in the fragment, with the claims below it and its stored grants |
| A claim set that it defines | Missing | Registered as system-reserved |
| A claim set that it defines, or that a parent lists in `claimSets[]` | Exists and is not system-reserved | Conflict. Nothing is written. |
| A claim set that a parent lists in `claimSets[]` | Missing, and this merge does not register it | Conflict. Nothing is written. |
| Default strategies of a claim that the fragment adds | Exist and differ | Overwritten |
| The grant of a claim set on a claim | Exists and differs | Overwritten, for that claim set on that claim, unless the base claims have the grant (see below) |

The first merge after an upgrade only adds missing claims and claim sets, so the two conflicts then cover only what it adds (see [Applied Once](#applied-once)).

**Nothing else changes.**
The grants of other claim sets, the claims and grants that no new fragment sets, and the claims from the base document stay as they are.

- **Names are compared without case.** Two claims whose names differ only by case are the same claim.
- **Only a claim that the fragment places can move.** That is a child in the fragment, or a new domain, which goes to the root. An `isParent` entry for a claim of the base document only says where its children go, so it moves nothing.
- **The first grant wins.** If the base claims or an earlier fragment already have a grant for that claim set on that claim, the composer skips the new one (`src/config/backend/EdFi.DmsConfigurationService.Claims/Claims/ClaimsFragmentComposer.cs:779-788`). The composer does not report a skipped grant today, so DMS-1603 must add that.
    - **The base claims have it:** the merge keeps the stored grant. A warning names the fragment, the claim, the claim set and the stored grant, or says that none is stored. No change to the file can help here, so it is not a conflict.
    - **Another fragment has it, with other values:** it is a conflict. This happens when the old file of an extension is still there. The journal would record the new file, and it would do nothing, also after the old file is removed. The error names both files. The same is true when one file has the grant twice, with different values.
- **A grant on a claim that the database does not have is a conflict**, when no new fragment adds the claim. This can happen after `upload-claims`, which replaces the claims and keeps the journal: an applied file still has the claim, but the database does not. The error names the claim. The file that defines it needs a new name, so that it is applied again.
- **A new fragment can name only system-reserved claim sets.** It names a claim set when it defines it, and when a parent lists it in `claimSets[]`. After the merge, each of these claim sets must be system-reserved. If one is not, nothing is written, and an error names the fragment, the claim and the claim set. There are two cases:
    - **The stored claim set is not system-reserved**, so a user created it. Without this rule, the clients of one tenant would get the access that the fragment defines. If the fragment defines the claim set, it needs another name. If a parent lists it, the operator removes that grant from the fragment, and can add it with the Management API. Migration `0043` also leaves such a claim set unchanged (`docs/CLAIMS-LOADING-GUIDE.md:772-773`).
    - **No claim set has that name.** It can be a typing error. It can also be a name that a tenant uses later, and that tenant would then get the access.

  The composer reports neither case. In a test with the Homograph fragment and the name `LocalReporting` in place of `EdFiSandbox`, a stored claim set with that name got access to all seven Homograph claims. The offline `merge` command already refuses a name that no file defines (`src/config/clis/EdFi.DmsConfigurationService.SecurityMetadataTools/CompleteClaimsDocumentValidator.cs`).
  In the first merge after an upgrade, the rule covers only the claims and claim sets that the merge adds. Otherwise an old fragment that already has such a grant would block every later merge. The initial load and `reload-claims` do not check this, as today.
  All the base claim sets of 8.0.0, 8.1.0 and this commit are system-reserved, and the Sample and Homograph fragments pass.
- **A claim in two places is a conflict.** When a fragment lists a core claim under another parent, the composer adds a second copy and keeps the first one (`src/config/backend/EdFi.DmsConfigurationService.Claims/Claims/ClaimsFragmentComposer.cs:571-578`). The same happens when the old and the new fragment file of an extension are both there. If a claim that a new fragment sets is twice in the composed document, nothing is written, and an error names it.
- **A missing or impossible parent is a conflict.** If the parent of a new or moved claim is not in the database and is not new, or is below the claim that moves, nothing is written, and an error names it.
- **A new fragment that cannot be applied completely is a conflict.** Today the composer skips a grant on a claim that does not exist, logs a warning and reports success (`src/config/backend/EdFi.DmsConfigurationService.Claims/Claims/ClaimsFragmentComposer.cs:711-728`). The journal would then record the fragment, and a corrected file with the same path would do nothing.
  The composer already marks such a problem and names the file (`ClaimsCompositionDiagnostic.IsIncomplete`), and the offline `merge` command refuses it. If the file is a new fragment, nothing is written, and an error names the fragment, the claim and the claim set. A problem in a fragment that was applied before does not stop the merge. A grant that is skipped because the base claims have it is not such a problem.
  The first merge after an upgrade only logs it, because the old release already loaded the fragment in the same way. The initial load and `reload-claims` also only log it, as today. All three record the fragment, so its correction needs a new file name or folder.
  The Sample and Homograph fragments that ship today have no such problem on Data Standard 5.2 and 6.1.
- **It is all or nothing.** One conflict stops the whole merge, and no fragment is recorded in the journal. The next start tries again.
- **The log lists every grant that was overwritten**, with its old value, and every claim that moved, with its old and new parent.

**An example with Sample.**
Its shipped fragment adds five claims under two existing parents, `systemDescriptors` and `relationshipBasedData`, and one new parent, `domains/sample`, with two claims (`src/config/backend/EdFi.DmsConfigurationService.Backend/Deploy/AdditionalClaims/004-sample-extension-claims.json`).
A claim set that already has a grant on an existing parent, such as `SISVendor`, gets the same access to the new claims, as it would in a new deployment.

### No Wider Access

**A new or moved claim must not give a claim set more than a new deployment would give it.**
A claim inherits the grants of its parents, so adding or moving one can open access that nobody asked for.
The merge checks this with `AuthorizationMetadataResolver`, the code that already computes the access of each claim set (`src/config/backend/EdFi.DmsConfigurationService.Claims/AuthorizationMetadata/AuthorizationMetadataResolver.cs`).

**The rule:** after the merge, a claim set may have only access that it had before the merge, or that the composed document gives it.
Access is a claim, an action and its strategies.

- **Which claim sets:** every one in the composed document, and every system-reserved one in the database. One that the composed document does not have can keep its access, but cannot gain any.
- **Before the merge:** a claim set that is not registered yet has no access, even when old grants with its name are still in the hierarchy.
- **Which claims:** every claim that has no children after the merge, except a parent that the merge itself left empty. The resolver lists such a parent as a claim with access, but it is not a resource.

If the check fails, nothing is written, and an error names the claim, the claim set and the fix:

- For a claim that the composed document has: move the claim, or give it its own grant.
- For a claim that only the database has: list it in the fragment, under its parent. The composed document then has it too, so the fragment gives that access openly. The Management API cannot add a grant here, because the claim sets of fragments are system-reserved (`docs/CLAIMS-LOADING-GUIDE.md:215`).
- For a claim set that no file defines any more: define it in a fragment again. If no application uses it, delete its row instead, as the claims guide describes for the `E2E-*` claim sets (`docs/CLAIMS-LOADING-GUIDE.md:674-708`).

Examples:

- **An added claim: refused.**
  A stored Data Standard 6.1 `surveyDomain` has the API Publisher Reader grant.
  In a new deployment with `Hybrid`, that grant moves to the survey claims when an extension adds a claim there (`src/config/backend/EdFi.DmsConfigurationService.Claims/Claims/SurveyReaderPolicy.cs:50-57`).
  A merge by name alone would leave it on the domain, and the Reader would get access to the extension's resource.
- **The claim set of a removed fragment: refused.**
  Its registration and its grants stay in the database. If it can read `domains/systemDescriptors`, it would also get every descriptor that a new extension adds there. A new deployment does not have this claim set.
- **A moved claim: depends on the new parent.**
  A moved claim, and every claim below it, inherits the grants of the new parent and no longer those of the old one. The merge stops if that is new access that the composed document does not give.
  Grants on the claim itself move with it. They are not new access, so they do not stop the move.
- **A changed strategy on a stored domain: refused when only the database has a claim below it.**
  An administrator added a custom claim under the domain, and a new fragment changes the strategy of `Read` on the domain to `NoFurtherAuthorizationRequired`. No action is new, but the clients could read every record of the custom claim's resource. The same is true for a default strategy.
- **Old grants of a deleted claim set: refused.**
  They stayed in the hierarchy, and a new claim set with the same name would get them back (`docs/CLAIMS-LOADING-GUIDE.md:712-714`).

The rule was tested on 2026-12-31 for all these examples, with the real composer and resolver and a model of the merge.
It also accepts Sample on the Data Standard 6.1 claims that releases 8.0.0 and 8.1.0 stored.

**What is not a conflict:**

- A claim set that a user created, which is one that is not system-reserved, inherits from the parent as usual. Only a fragment that names it is refused.
- If the stored default strategies of a base claim differ from the composed ones, the stored ones apply. The merge logs a warning.
- If the merged result gives less access than the composed document, for example because an administrator removed a grant, the merge continues and logs a warning.
- If a new fragment lists a claim, and no longer has a grant or the default strategies that are stored on it, they stay, as in ODS. The merge logs a warning that names them, because a new deployment would not have them.

### Saving the Merge

Three places must agree: the claim sets (`dmscs.ClaimSet`), the hierarchy (`dmscs.ClaimsHierarchy`) and the claim metadata (`dmscs.ResourceClaim`).
If one claim has no metadata row, the whole resource-claim list fails (`src/config/backend/EdFi.DmsConfigurationService.Backend.Postgresql/Repositories/ResourceClaimRepository.cs:83-87`, and the same on SQL Server).
The merge therefore never saves a claim without its row.

**A claim name of more than 255 characters makes a fragment invalid.**
`dmscs.ResourceClaim` cannot store a longer name, and nothing checks this today.
DMS-1603 adds the check to `ClaimsValidator`: `string.Length` of every claim name must be 255 or less (`src/config/backend/EdFi.DmsConfigurationService.Claims/Claims/ClaimsValidator.cs:122`).
The initial load, `reload-claims`, `upload-claims` and the offline tool use the same class, so they refuse such a name too.
`string.Length` counts as SQL Server does, and is never less than what PostgreSQL counts.
A `maxLength` in the JSON schema is not enough, because it counts visible characters: in a test, it accepted a name of 256 that ends in `e` and a combining accent, and PostgreSQL refused it.
The longest name that ships today has 110 characters.

**A document that has the same claim twice is invalid too**, ignoring case. DMS-1603 adds this check to the same class.
The merge already refuses it, but the initial load and `reload-claims` would store both copies when the old and the new file of an extension are there. In the test of the [matrix](#claims-state-and-failure-matrix), every later merge could then be refused. The offline `merge` command already has this check, with case.
The base claims of 8.0.0, 8.1.0 and this commit have no such claim, also with Sample and Homograph. A claim that an older release stored twice makes the merge fail with an error that names it. `reload-claims` with correct files repairs it.

1. Compare the fragment files with the journal. If there is nothing to apply and the journal is not empty, go to step 5.
2. Open a transaction. Lock `ClaimSet` and then `ClaimsHierarchy`, and read both and the journal again. If another instance applied the fragments, go to step 5. If not, compare and run the access check.
3. Insert the new claim sets, save the hierarchy if it changed, add the missing `ResourceClaim` rows for the claims that the merge added, and add the fragments to the journal. If the journal was empty, add the entry for the base claims too.
   Then check that each added claim has a row with exactly its name. If one does not, it is a conflict: roll back, and log an error that names the claim. On SQL Server, a row whose name differs only by case can cause this, because the insert ignores case and the lookup does not.
4. Commit. If the database refuses a write in step 3 or 4, roll back, log an error, and start with the stored claims. The next start tries again.
5. Add the `ResourceClaim` rows that are still missing for the stored hierarchy. This runs at every startup, and repairs claims that were stored without a row before, for example by an `upload-claims` that failed halfway.
   A stored claim that cannot get a row, such as one with a name that is too long, does not stop the service. The log names it, and the other rows are added.

**The precedent is CMS migration `0043`** (DMS-1677, `src/config/backend/EdFi.DmsConfigurationService.Backend.Postgresql/Deploy/Scripts/0043_Add_APIPublisherReader_Survey_Reads.sql`).
It also changes stored claims in place, and the merge follows its rules: stop on a conflict, lock in the same order as the other CMS writers, and advance `LastModifiedDate`, which the other writers use to detect a conflict.
Two details need care:

- **The lock on `ClaimSet` must be stronger than the one in `0043`.**
  The migration takes a `SHARE` lock, which is enough because it adds no claim set.
  Two instances that both hold it and then insert wait for each other.
  On PostgreSQL 18.6, a small test on 2026-12-23 ended in a deadlock with `SHARE` and worked with `SHARE ROW EXCLUSIVE`.
  On SQL Server, use `TABLOCKX, HOLDLOCK` on both tables.
- **`LastModifiedDate` must be later than its old value.**
  On PostgreSQL, `now()` is the time when the transaction started, so after waiting for a lock it can be older than the value that the first instance saved.
  The same test showed this.
  Use the later of the clock time and the old value plus one microsecond, as `0043` does in lines 724-727.

**The metadata insert on SQL Server must become safe for two instances.**
PostgreSQL uses `ON CONFLICT DO NOTHING`.
SQL Server uses `WHERE NOT EXISTS` without a lock (`src/config/backend/EdFi.DmsConfigurationService.Backend.Mssql/ClaimsDataLoader/ResourceClaimMetadataRepository.cs:36-44`).
Two instances can insert the same row, and the one that fails stops at startup.
The read inside that statement needs `UPDLOCK, HOLDLOCK`.

**The same insert must not cut a long name.**
It reads the names as `NVARCHAR(255)` in the `WITH` clause of `OPENJSON`.
In a test on SQL Server 2025, a name of 256 characters was saved with 255 and without an error. With `NVARCHAR(MAX)` there, the insert fails.
On PostgreSQL, the same name fails with error 22001, and the valid names in the same statement are not saved either.

### Startup Behavior

**A bad fragment must not stop a service that already has claims.**
Today such a service does not read the files at all when it starts, so it starts even when they are broken.
That must stay true.

| Situation | Claims tables empty (as today) | Claims already stored |
| --- | --- | --- |
| Invalid fragment | Hybrid and Filesystem use the base claims only, with a warning, for most errors | Error in the log. Nothing is written. The service starts. |
| Claims directory missing, or the survey access check cannot run | The service stops | Error in the log. Nothing is written. The service starts. |
| Merge conflict | Does not apply | Error in the log. Nothing is written. The service starts. |
| The database refuses a write of the merge (steps 3 and 4 of [Saving the Merge](#saving-the-merge)), or of the initial load | The service stops. Everything is rolled back, and the next start loads again. | Error in the log. Everything is rolled back. The service starts. |
| A stored claim cannot get its metadata row (step 5 of [Saving the Merge](#saving-the-merge)) | Does not apply | Error in the log that names the claim. The other rows are added. The service starts. |
| Any other database error, such as no connection | The service stops | The service stops |

The row about a refused write is the safety net: no check on the files can know every value that a database refuses.
For example, PostgreSQL cannot store a name with a NUL character in the hierarchy (`jsonb`), and the validator accepts that name.

The merge needs its own result to do this.
Today `ClaimsProvider` hides most composition errors behind the base claims (`src/config/backend/EdFi.DmsConfigurationService.Backend/Claims/ClaimsProvider.cs:346-357`), so the merge would see no fragment claims instead of an error.
It also loses the composer's diagnostics, because `IClaimsFragmentComposer` does not return them (`:324-326` in the same file), so the merge could not see an incomplete fragment.
`Program.cs` stops the service on every kind of failure (`src/config/frontend/EdFi.DmsConfigurationService.Frontend.AspNetCore/Program.cs:559-593`).

**Which configurations run the merge:**

| Configuration | Behavior |
| --- | --- |
| `Hybrid`, or `Filesystem` with fragments | Runs |
| `Embedded` | Never reads fragments, so it adds no claims. If the journal is empty, it adds the entry for the base claims (see [Applied Once](#applied-once)). To add an extension, the operator must change to `Hybrid` and set `ClaimsOptions:ClaimsDirectory` first. The first start after that adds the fragment claims. |
| `Filesystem` with the extension already merged into `Claims.json` | The extension's claims count as base claims and are not added. The operator must remove them from `Claims.json` and provide them as a fragment. With both, every claim is there twice, which is a conflict. |
| `DeployDatabaseOnStartup=false` | The service skips all claims loading at startup, so the merge does not run either. The operator starts one instance with `true`, once. |

**`Hybrid` becomes a supported mode for production.**
Today the claims guide recommends `Embedded` for production and describes `Hybrid` as a mode for development and testing (`docs/CLAIMS-LOADING-GUIDE.md:144`, `:159` and `:625-626`).
A deployment with extensions needs fragments, so DMS-1603 changes that guide.
`Embedded` stays the default for a deployment without extensions.

`POST /management/reload-claims` and `POST /management/upload-claims` still replace the whole stored document.
The only change is that `reload-claims` also replaces the journal, in the same transaction (see [Applied Once](#applied-once)).

DMS keeps claim sets in a cache for 10 minutes by default (`docs/CACHING-STRATEGY.md:148`).
It sees the new claims after that time, or after a restart.

### Claims State and Failure Matrix

**These rules must hold after every start, whatever the files contain:**

1. **They agree.** The claim sets, the hierarchy, the metadata rows and the journal change in one transaction.
2. **Once, and complete.** A fragment in the journal was applied completely, or the log says what was not applied and why.
3. **Nothing else changes.** A grant or claim that no new fragment sets stays as it is.
4. **No hidden access.** A claim set never gets access that it did not have and that the files do not give. No fragment gives access to a claim set that a user created.
5. **The service starts** when claims are stored. A refused merge writes nothing, and the next start tries again.
6. **There is always a way out.** The operator can always solve a refused merge by changing the files. If a file that was already applied is the cause, a new name for it is enough.

**What each change does:**

| Change | The journal has entries | The journal is empty (first start after an upgrade) |
| --- | --- | --- |
| No file changed | Nothing | Adds what is missing, logs the differences, and records every file |
| A new file | Applied in full | Only missing claims and claim sets are added. The log lists the rest. |
| An applied file is edited | Nothing, with a warning. Later merges use the content in the journal. | Does not apply |
| An applied file is removed | Nothing. Its claims stay, and later merges are composed without it. | Does not apply |
| An applied file is renamed or moved | Applied again, over later edits | Does not apply |
| An old file that was applied before comes back | Nothing, because its path is in the journal. It needs a new name. If the newer file is still there too, the next merge is refused until one of them is removed. | Does not apply |
| The old and the new file are both there | Conflict | Conflict |
| A new file no longer has a grant or default strategies that are stored | They stay, with a warning | They stay, and the log lists them |
| `reload-claims` in `Hybrid` or `Filesystem` | Replaces the claims and the journal | The same |
| `upload-claims` | Replaces the claims. The journal stays, so fragments that are in it are not applied again. A new fragment with a grant on one of their claims is refused if the upload does not have that claim. | The same. The next start is still the first one. |
| `Hybrid` to `Embedded` | Nothing | Records the base claims |
| `Embedded` to `Hybrid` | Every file that is not in the journal is applied in full | The same as a first start in `Hybrid` |
| SQL deletes the row of a claim set | A new fragment that names it only in `claimSets[]` is refused. One that defines it registers it again, unless it would get old grants back that the files do not give. | The same, for the claims that the merge adds |
| A backup is restored | The claims and the journal go back together. The operator must put the files back too. | The same |

**What each failure does:**

| Failure | Result |
| --- | --- |
| A new file is invalid, incomplete or in conflict | Nothing is written. The service starts with the stored claims, and the next start tries again. |
| The content of an applied file is no longer valid, for example because a later release checks more | The same. An edit at the same path does not help, because the merge uses the journal. The error says to give the file a new name. |
| The first merge after an upgrade fails | The same, and the journal stays empty. The next start is still the first one, so **a file that is added before the cause is corrected is only recorded, not applied in full.** The error says so. |
| The database refuses a write, or the connection is lost before the commit | Everything is rolled back, and the next start tries again |
| The connection is lost during the commit | The journal shows at the next start if the merge was saved |
| The initial load fails | Everything is rolled back, and the service stops. The next start loads again. |
| An older release failed in its initial load, and left claim sets without a hierarchy | The service runs the initial load again, and adds only the claim sets that are missing |
| Two instances start together | The second one waits for the locks, reads the journal again, and finds nothing to do |

**How this was checked.**
[ClaimsMergeModel](../../spikes/DMS-1699/experiments/ClaimsMergeModel/README.md) runs random sequences of these changes on a model of the merge, with the real composer, validator and resolver and small base claims.
It found four cases where an earlier version of these rules broke rule 2 or 6. With the current rules, 40,000 sequences (20,000 each with seeds 1 and 2) broke none of the rules 2 to 6.
The program also leaves out seven of the merge rules, one at a time, and it found an error each time.
The model has no database. Locks, two instances, lost connections, restored backups, metadata rows, `Filesystem` mode and content that a later release refuses were checked only by reading.
DMS-1603 must have the same test for the real code, with CsCheck, as in the [authorization metadata tests](../../../docs/property-based-testing/AUTHORIZATION-METADATA-PROPERTY-TESTING.md).

### What the Operator Must Know

**An edited fragment does nothing until it has a new name or folder.**
This is how ODS scripts work too. The log has a warning.
The file name must end in `-claims.json`, and the top-level `name` in the file must stay the same.
A fragment that did not change must stay where it is. If it is moved or renamed, the service applies it again and overwrites later edits.

**A new fragment overwrites edits on the grants that it names.**
An administrator who changed one of those grants must change it again.
The exception is a grant that the base claims already have: the fragment does not change it, and the log has a warning.
It also moves a claim that it puts under another parent, and that claim then inherits the grants of the new parent.
The log lists the old values and the old parent.

**A new fragment cannot remove access.**
A grant that is missing in the new file stays in the database, and the log has a warning.
To give a claim set less access, list it with fewer actions: the new grant replaces the whole old one.
To remove it completely, use `reload-claims`, which replaces all the stored claims and also deletes the claim sets that users created (`docs/CLAIMS-LOADING-GUIDE.md:714-716`).

**To verify the result, use `GET /v3/authorizationMetadata`.**
It reads the database.
`GET /management/current-claims` returns the document that the process composed from the files.

### Tenants and DMS-1757

The hierarchy is one row for the whole deployment, and claim-set names are unique across all tenants.
Claim sets from fragments are system-reserved, so every tenant can use them.
If a tenant already created a claim set with a name that a new fragment uses, the merge stops (see [What the Merge Changes](#what-the-merge-changes)).
One merge at startup therefore covers all tenants.

[DMS-1757](https://edfi.atlassian.net/browse/DMS-1757) may change this storage, for example to one hierarchy for each tenant.
The merge rules would stay the same, but the code would run once for each hierarchy.
DMS-1603 should therefore keep the comparison separate from the code that reads and saves.

---

## Exclude an Extension (D11)

**A new DMS setting, `AppSettings:ExcludedExtensions`, hides an installed extension from the API and keeps its data.**
It has the same name and the same effect as the ODS setting.
Its value is a comma-separated list of project names, like `DomainsExcludedFromOpenApi`.

The extension's package stays in `SCHEMA_PACKAGES`.
The schema hash, the compiled mapping and the database do not change, so nothing is migrated, and the operator can undo it with a restart.

| Part of the API | With the extension excluded |
| --- | --- |
| The extension's own resources, with their Change Queries endpoints | 404 |
| The API root, OpenAPI documents, dependencies, `/metadata/xsd` and `/oauth/token_info` | The extension is not listed, and its XSD files are not served |
| Reading a core resource | `_ext` does not have the extension's data |
| Writing a core resource with that `_ext` data | The data is ignored, without an error, as in ODS |
| Updating a core resource that has stored extension data | The stored data stays, except on a collection item that the update removes (see below) |
| A profile that names the excluded extension | The profile stays valid. Its other rules apply, and the extension's data stays hidden. |
| Deleting a core document that an extension resource uses | 409, because the reference is still in the database |
| CDC messages | Not changed. They still contain the extension's data. |

**How it can work.**
DMS profiles already do the two difficult parts: they hide `_ext` members when reading, and keep the hidden data when writing (`reference/design/backend-redesign/design-docs/profiles.md`).
The setting would act as a rule that every request follows, together with the profile of the request, if there is one.

**Extension data stays only as long as the collection item that holds it.**
If an update leaves out an address, the extension's data on that address is deleted with it.
A changed key field counts as a removal. The key of an address is its type, city, postal code, state and street, so correcting a street name also loses that data.
Profiles work this way (`reference/design/backend-redesign/design-docs/profiles.md:131`), and so does ODS: the tables of Sample have `ON DELETE CASCADE` to `edfi.ContactAddress` (`Ed-Fi-Extensions`).
DMS does not refuse such an update, because ODS accepts it and the client cannot see the data that would block it.

**Points that the story must settle:**

- The `_etag` of a resource that the extension extends must change when the setting changes, because the body changes. It must change in a part that `If-Match` compares.
  Without this, a client could read a document while the extension is excluded, and send that body with that `_etag` after the extension is offered again. The `PUT` would pass the check and delete the extension's data.
  The schema epoch is the likely place, because `If-Match` compares it and it already stands for the fields of a resource (`reference/adr-etag-from-content-version.md:182-184`). The profile part is the wrong place: `If-Match` ignores it on purpose (`:236-244`), and that must stay.
- The ETag that is stored with each cached document must not include the exclusion. If it did, the cached rows would stop matching when the setting changes (`src/dms/backend/EdFi.DataManagementService.Backend/DocumentCacheReadLookupContracts.cs:826-843`).
- The setting does not change any `ContentVersion`, so clients that follow Change Queries need a restamp or a full read when the extension is offered again (see [Stop Offering an Extension](#stop-offering-an-extension)). DMS does not do this itself.
- A name that is not an installed extension logs a warning. ODS ignores it. The core project cannot be excluded.
- The extension's claims can stay. They give access to nothing.
- Profiles must still be validated against the full schema, with the excluded extension (`src/dms/core/EdFi.DataManagementService.Core/Profile/ProfileDataValidator.cs:273`). Without it, a rule for that extension can make the profile invalid, and every resource request from its clients then gets 406 (`docs/changelog/8.1.1.md:14-16`).

**This was not prototyped.**
It is story 06. No other story depends on it.

---

## Operations

### Before Any Procedure

- **Run `ddl extend --dry-run` first, on every data store.** It does not change the DMS database, so DMS can keep running. It does need the reference database: the account must be able to create one on the same server, or the operator provides one. Provisioning it puts extra load on that server.
- **Take the backup after DMS is stopped, and before the change.** Back up every DMS database and the Configuration Service database. Once `ddl extend` commits, the old packages answer 503, so restoring the backup is the only way back.
- **Use the same release of the schema tool and DMS**, and the same package versions in `--schema` and in `SCHEMA_PACKAGES`.
- **Make sure that DMS reads the package list.** The container uses `SCHEMA_PACKAGES` only with `AppSettings__ApiSchema__UseCustomPath=true`, and `AppSettings__ApiSchema__Path` must then name a folder that it can write (`src/dms/run.sh:104-116`). Without the first one, DMS loads its built-in schema, and every request to the extended database gets 503. The Compose files of this repository set these two from `USE_API_SCHEMA_PATH` and `API_SCHEMA_PATH`. The container does not read the short names.
  The list must have the core and every extension, not only the new one, because the container builds its schema from this list alone. If DMS reads a prepared folder instead, add the extension there and to its `bootstrap-api-schema-manifest.json`.
- **Keep the build of the core package, and of every extension that you do not update, that the database has now.** Two builds with the same version can have different content, and then the schema hash does not match.
- **Give every profile rule for an extension resource its `logicalSchema`**, for example `<Resource name="Bus" logicalSchema="Sample">`. Without it, the rule works only while one extension has a resource with that name and the core has none. With it, the rule means the same before and after the change, so you can add it while DMS is running.
- **Change every data store behind the same DMS deployment.** One that was not extended answers 503.
- **After an upgrade of the Configuration Service, start it once before you change a fragment file or change `Embedded` to `Hybrid`.** That first start only adds claims, and in `Embedded` it only records the base claims (see [Applied Once](#applied-once)). Check that `dmscs.ClaimsFragmentJournal` has entries afterward. If it is empty, that start failed: correct the cause in the log first. A fragment that is new or changes in the same restart is recorded in the journal, but its grants on stored claims are not applied.
- **Databases with CDC are refused.** None of these procedures applies to them, not even the fresh database (D6).

### Procedure 1: Add an Extension

1. Stop every DMS instance and every other writer. Take the backups.
2. Extend each data store:

   ```bash
   api-schema-tools ddl extend \
     --schema core/ApiSchema.json --schema extensions/sample/ApiSchema.json \
     --connection-string "<connection string>" --dialect pgsql \
     --offline-writer-admission closedAndDrained
   ```

3. If DMS uses its own database account, give it the same rights on the new schemas that it has on the existing ones (see [side effects](#side-effects)).
4. Put the extension's fragment file in the claims directory. If the service uses `Embedded`, change it to `Hybrid` and set `ClaimsOptions:ClaimsDirectory`, which is blank by default. Fragments that are already in that directory are then applied too (see [Applied Once](#applied-once)). Restart the Configuration Service. Check the log for a merge error.
5. Add the extension's package to `SCHEMA_PACKAGES`, check that DMS reads that list (see [Before Any Procedure](#before-any-procedure)), and start DMS.
6. Verify: read a document that existed before, read a resource of the extension, and check the access with `GET /v3/authorizationMetadata`.
7. Do the follow-up work in [side effects](#side-effects): the document cache and the snapshots.

If step 2 fails for a data store, that database did not change, but the ones before it did. Fix the cause and run the command again.
To go back instead, restore the backups of the data stores that were already extended, and then start the old packages.
If a later step fails and cannot be repaired, restore the backups, put the fragment files back as they were, and start the old packages.
Without the old files, the Configuration Service would apply the new fragment again to the restored database.

### Procedure 2: Update an Extension, Additive Change

The same as procedure 1, with these differences:

- In step 2, `--schema` has the new version of the extension, and `--current-schema` lists the packages that the database has now. Keep the old package until the update is done.
- In step 3, on PostgreSQL, run the grants again for each existing schema that got new tables. `GRANT ... ON ALL TABLES IN SCHEMA` covers only the tables that exist when it runs.
- In step 4, replace the extension's fragment file with the new one, with a new file name or in a new folder. The file name must end in `-claims.json`. Do not change its top-level `name`. If the claims did not change, keep the old file where it is (see [Applied Once](#applied-once)).

### Procedure 3: Extend a Database Restored From a Template

1. Restore the template as usual. The template and the schema tool must be of the same release.
2. Run `ddl extend` on the restored database, once for each tenant or data store.
3. Continue with procedure 1 from step 3.

The new database has no writers yet, so there is nothing to stop.
The command still needs `--offline-writer-admission closedAndDrained`, and a script can pass it.
The whole procedure can run in a release pipeline without a manual step, which is what DMS-1711 needs for Preview.

An administrator that is not a superuser needs a PostgreSQL template built after DMS-1715.
Older templates restore objects that this administrator does not own.

**Data stores that the Configuration Service creates.**
The Configuration Service accepts only template packages that declare the exact schema hash and projects of the deployment (`docs/CONFIGURATION.md:603-604`).
After an extension is added, the core-only templates no longer match, so it cannot create new data stores from them.
The operator needs template packages built with the extension, and must update both settings.
Until then, the operator restores a template by hand, extends it, and registers it as an ordinary data store.
Data stores that the Configuration Service created earlier are extended like any other.

### Procedure 4: Update an Extension With a Migration Script (D10)

1. Run the dry run. It lists the changes that it refuses, and the ones that no table can prove. If it names a new required reference or descriptor whose type is also new, make two updates (see [Migration Script](#migration-script-d10)).
   With `--migration-script`, the dry run also checks that the document cache allows the restamp of step 5. Run it again with the script before the outage.
   If the update removes a resource, tell the clients that follow Change Queries to delete their copies, because they will not see the deletes. The other way is to delete its documents through the API before the update, and wait until the clients have read the changes.
2. Write the script for the refused changes. To compare, provision a blank database with the new packages.
3. Try it first on a restored copy of the production database.
4. Continue as in procedure 2, and add `--migration-script <file>`.
5. If old documents return different JSON after the update, run the [representation restamp](../../../src/dms/clis/EdFi.DataManagementService.DocumentCacheAdmin/README.md#representation-restamp) for each of those resources before DMS starts. `ddl extend` names the ones that it can find. Add each resource where your script fills a new optional column or a new child table (see [Migration Script](#migration-script-d10)). Configure the restamp tool with the same packages as DMS (`AppSettings:ApiSchema:UseCustomPath`), or it refuses the database.
6. If the update removed or renamed something, correct the profiles that name it in the Configuration Service, after the old DMS is stopped and before the new one starts (see [side effects](#side-effects)).

### Procedure 5: Fresh Database (D8)

**This is the fallback when a change is not additive and the operator does not want to write a script.**
It is the only way for a renamed resource in the first version.

**Clients have no access from step 3 until step 8**, not even to read. This can take long on a large database.
The old and the new version share the Configuration Service, so a change for one of them also reaches the other. With no clients connected, nobody can be affected, and one backup undoes everything (see [Going back](#going-back)).

**Before the outage**

1. Provision a new database with the new packages, under a new name.
   List every resource and property that the update renames or moves, with its old and new name, and every resource that only one version has. Steps 5 and 6 need these lists.
2. In the Configuration Service, add what the load needs. Nothing here changes what the existing clients use.
    - Register the new database as a second data store, with the same route context as the old one. Do not assign it to an existing client: a client with two data stores on the same route gets 400 on every request.
    - Create a temporary vendor, with an application without a profile and a client that is assigned only to the new data store. For the API Publisher, add a second application of the same kind, with a client that is assigned only to the old data store.
      Do not use an existing vendor. The load needs access to all the data (step 5), and a changed namespace prefix reaches every client of the vendor (`src/config/frontend/EdFi.DmsConfigurationService.Frontend.AspNetCore/Modules/VendorModule.cs:236-262`).
    - Run the access check of step 5 with the source client. While clients write, a small difference is normal. It is better to find missing access now than during the outage. If the old deployment uses `ExcludedExtensions`, the resources of those extensions can be checked only in step 5.

**The outage**

3. Close the access of all clients to the old deployment, wait until every running request has ended, and stop DMS. Then **back up the Configuration Service database**.
4. Change the Configuration Service to the new version:
    - Replace the extension's fragment file, as in step 4 of [procedure 2](#procedure-2-update-an-extension-additive-change), and restart the service.
      **Check that the fragment was applied.** Its path must be in `dmscs.ClaimsFragmentJournal`, the log must show no merge error, and `GET /v3/authorizationMetadata` must show the access that it gives. When a merge is refused, the service still starts, with the old claims. Correct the cause and restart it, or go back.
    - Correct the profiles that name something the update removed or renamed (see [side effects](#side-effects)).
    - Remove the read replica and the snapshot of the old data store with `/v3/dataStoreDerivatives` ([snapshot guide](../../../docs/SNAPSHOTS-AND-READ-REPLICAS.md#registering-replacing-and-removing-a-derivative)). They are separate registrations and use the old database. The Publisher would read from the replica, which can be behind.
    - Start two DMS deployments that only the operator can reach: one with the old release and packages, for the API Publisher, and one with the new packages. Start both without `ExcludedExtensions`, also if the setting is in use. Do not start them earlier, because DMS loads the claims when it starts and keeps them for 10 minutes by default.
5. Load the new database.
   The data can come from the source systems, or from the old deployment with the API Publisher. **In both cases, load the descriptors and the school years first.** The new database has neither, and DMS refuses a document that refers to a missing one.

   **The Publisher copies only what its clients can see, and hidden data gives no error.** The new database would then never have that data. Give the temporary clients access to all of it:
    - **Claim sets.** Both clients need a claim set that covers the extension's own resources. The shipped Sample and Homograph fragments give access to those only to `EdFiSandbox`. That claim set cannot create school years, so load those with another temporary client, for example with `EdFiAPIPublisherWriter`. If no claim set is enough, copy one with `POST /v3/claimSets/copy` and give the copy what the load needs.
    - **Education organizations.** Both applications need every top-level education organization of the data. The shipped claim sets read students, staff and contacts by their relationships, so a missing organization hides its people. A person without such a relationship is hidden too, for example a student without an enrollment. A claim set that reads with `NoFurtherAuthorizationRequired` avoids this.
    - **Namespaces.** The temporary vendor needs a prefix for every namespace in the data. `EdFiSandbox` writes descriptors, and reads and writes surveys, assessments and gradebook entries, by namespace. A missing prefix gives 403 on a write. A read of many records leaves the hidden ones out without an error. `SELECT DISTINCT "Namespace" FROM dms."Descriptor"` on the old database lists the ones of the descriptors.
    - **Profiles.** The application of the source client must have no profile. DMS applies a profile even when the request does not name it, if it is the only one for that resource (`src/dms/core/EdFi.DataManagementService.Core/Profile/CachedProfileService.cs:583-588`).

   **Check the access before the copy.** For each resource, compare the total that the source client gets (`?limit=0&totalCount=true`) with the number of documents in the old database. Nobody writes, so the two must be equal. A lower total means that documents are hidden, whatever the reason. This does not find a hidden field, so the rules for profiles and `ExcludedExtensions` still apply. For the target, compare the prefixes of the temporary vendor with the namespaces in the data. After a correction in the Configuration Service, restart both DMS deployments and get new tokens.

   For the API Publisher ([snapshot guide](../../../docs/SNAPSHOTS-AND-READ-REPLICAS.md#using-the-ed-fi-api-publisher)):
    - **School years.** Copy `/ed-fi/schoolYearTypes` through the API before the run. The Publisher never copies them, with any option.
    - **Options.** Run it with `--includeDescriptors=true` and `--ignoreIsolation=true`. By default it skips the descriptors, and it reads from a snapshot. No snapshot is needed here, because nothing writes. One run is enough, except after a failure or with some renames (see below).
    - **Resources that only the new version has.** Name them in `--excludeOnly`, for example `/sample/buses`. The Publisher takes its list of resources from the new deployment. The old one answers 404 for a new or renamed resource, and the run then ends as failed, although it copied the rest.
    - **Renames.** The Publisher does not copy a renamed resource, because it matches resources by name. It sends a renamed property with the old name, and DMS removes a property that it does not know, without an error (`src/dms/core/EdFi.DataManagementService.Core/Validation/DocumentValidator.cs:172-181`). The value is then lost, or the document is refused if the property is required. The operator must transform and load this data, in this order:
        1. Run the Publisher. Also leave out the resources with a renamed required property (`--excludeOnly`). Documents that refer to a resource that is not there yet can fail here.
        2. Load the renamed resources and the ones that were left out through the API, with the new names.
        3. If documents failed, run the Publisher again.
        4. Write the values of the other renamed properties. This must come last, because a new run of the Publisher would remove them again.

   If the run fails, correct the cause and run it again. The old data does not change, so a repeated copy does no harm.
   A run that copies extension resources was not tested. Story 02 must run this procedure once. The README of the [Publisher test harness](../../../eng/verification/PublisherSnapshotInterop/README.md) lists what else a run between two DMS data stores needs.
6. Compare the two databases.
   Compare the number of documents of each resource that both versions have (`dms.Document` joined with `dms.ResourceKey`, by `ProjectName` and `ResourceName`). This includes the descriptors and the school years.
   **Then account for every resource that only one version has.** It must be new, removed on purpose, or in the list of renames. For each rename, compare the old name with the new one: the number of documents, or the number of rows that have a value in the property. Compare the keys too, because an equal number does not prove that they are the same records.
   Compare also the number of rows in each extension table that both versions have. The document count does not show missing `_ext` data, because a resource extension has no resource key (`src/dms/core/EdFi.DataManagementService.Core/Startup/ResourceKeySeedProvider.cs:46-50`). These counts do not show one missing field in a row, so they do not replace the rules in step 5.
   **If a number or a key differs and the operator cannot explain it, go back.**
7. Switch to the new database.
   Point the data store to it with `PUT /v3/dataStores/{id}`. If you offer a read replica or snapshots, register copies of the new database. Without a read replica, reads use the primary.
   For a data store that the Configuration Service created, `PUT /v3/dataStores/{id}` answers 409 (`docs/CMS-MANAGED-DATA-STORES.md:120`). Keep the second data store instead, also in step 8. Assign it to each API client, in place of the old one, with `PUT /v3/apiClients/{id}`, which replaces the client's whole `dataStoreIds` list (`docs/API-CLIENT-AND-INSTANCE-CONFIGURATION.md:109`). The list is a claim in the token, so these clients need a new token.
   Stop both DMS deployments, and start the new version with its normal settings. Verify it with an ordinary `GET`, and with `Use-Snapshot: true` if you offer snapshots.
8. Open the access again. From here, going back loses the new writes.
   Then remove the temporary vendor with its applications and clients, the copied claim set if there is one, and the second data store. Keep the old database and the backup until you are sure that you do not need them. If the Configuration Service uses the same database as the old data store, do not drop it.

#### Going Back

This works at any moment from step 3 until the access opens in step 8, and it loses no data:

1. Stop DMS and the Configuration Service.
2. Restore the backup of step 3, and put the fragment files back as they were. This brings back the claims, the journal, the profiles and all the registrations together. Putting back only the old file does not undo the claims, because its path is already in the journal.
3. Start the Configuration Service.
   If step 7 assigned another data store to API clients and the identity provider is Keycloak, send `PUT /v3/apiClients/{id}` again with the old list. Keycloak has its own copy, and the backup does not restore it. A client that already has a token with the new list needs a new one.
4. Start the old DMS, read one document, and open the access. Then remove the temporary vendor and the second data store.

#### What Is Kept

| Kept | Lost |
| --- | --- |
| The data that the load can see (step 5) | The `id` of every resource |
| Vendors, applications, credentials and claims, which are in the Configuration Service | Change versions, so every Change Queries client must start with a full load |
| | Record ownership |

#### Why Clients Have No Access

Two ways to make the outage shorter were rejected for the first version:

- **Let clients read from the old deployment.** It needs a temporary fragment, a check of the journal, separate registrations and different ways back for each step, because the old deployment uses the same claims, profiles and data stores.
- **Copy while clients write, and copy the last changes later.** A record that is renamed once before the first copy and again after it would stay in the new database under its middle name. In a test on PostgreSQL 18.6 with a class period, DMS returned the two changes as one, from the first name to the last. The new database had only the middle name, so there was nothing to rename. The Publisher also never copies the delete of a descriptor.

A shorter outage needs its own story, with its own tests.

This procedure loses more than procedure 4, so procedure 4 is better for most deployments.

### Stop Offering an Extension

1. Keep the extension's package in `SCHEMA_PACKAGES`.
2. Add the extension to `AppSettings:ExcludedExtensions`, and restart DMS (D11, story 06).

To offer it again, remove it from the setting and restart.
If clients follow Change Queries, choose between the two options below first, because one of them must run before DMS starts.
The data is still there, except on collection items that were removed, or whose key changed, while the extension was excluded (see [Exclude an Extension](#exclude-an-extension-d11)).
A load through the API does not copy the hidden data to another database (see step 5 of [procedure 5](#procedure-5-fresh-database-d8)).

Each time the setting changes, saved ETags of the resources that the extension extends stop matching, so a `PUT` or `DELETE` with an old `If-Match` gets 412.
After the extension is offered again, clients must read a document again before they update it. An update without the extension's data deletes that data, as for any installed extension.

**Clients that follow Change Queries do not see that the setting changed.**
The JSON changes, but no `ContentVersion` does.
A client that read a contact while Sample was excluded has a copy without the Sample data, and the next incremental read does not return that contact.
When the operator offers the extension again, there are two options:

- Run the [representation restamp](../../../src/dms/clis/EdFi.DataManagementService.DocumentCacheAdmin/README.md#representation-restamp) while DMS is stopped, for each core resource that the extension extends and for the extension's own resources. A client that started while they were hidden has no copy of the extension's resources. If the database uses CDC, start with the handoff that the restamp guide names.
- Ask those clients to read these resources again in full. This needs no extra outage.

This is the same rule as in the [migration script](#migration-script-d10): when a `GET` of an old document returns different JSON, its `ContentVersion` must change too.
Excluding an extension does not remove its data from the copies that clients already have.

If the operator removes the package instead, the schema hash no longer matches and DMS answers 503.

### Side Effects

These apply to every procedure that uses `ddl extend`:

| Effect | What the operator does |
| --- | --- |
| **Saved ETags stop matching.** The schema hash is part of every `_etag`, so a `PUT` or `DELETE` with an old `If-Match` gets 412. | Tell the clients. They read the document again and retry. |
| **Change Queries clients see nothing new.** No `ContentVersion` changes, except in documents where a migration script changes a column that already exists. | Nothing in most cases. After an update that changes the JSON of old documents, run the restamp in [procedure 4](#procedure-4-update-an-extension-with-a-migration-script-d10). If an update removes a resource, clients must delete their copies (step 1 of the same procedure). |
| **The document cache is no longer used.** Its rows have the old ETag, so reads use the normal path. They are correct but slower. | If the cache is active, run `dms-document-cache rebuild-online` for each data store. Configure the tool with the same packages as DMS (`AppSettings:ApiSchema:UseCustomPath`), or it refuses the database. DMS can keep running. |
| **Snapshots answer 503.** They have the old schema. | Create them again. A read replica that copies the primary continuously needs nothing. |
| **A separate runtime account has no rights on the new schemas**, for example `sample` and `tracked_changes_sample`. Roles that cover the whole SQL Server database, such as `db_datareader`, need nothing. | Grant the same rights as on the existing schemas. The same is true for read-only accounts. |
| **On PostgreSQL, a separate account has no rights on new tables in an existing schema.** An update adds such tables. Without the grant, requests to the new resource answer 500. | Run the grants again for each existing schema that got new tables. |
| **A profile that names something the update removed or renamed is rejected.** Every resource request from its clients gets 406, also for core resources (`docs/changelog/8.1.1.md:14-16`). An additive change causes it in one case: a new resource has the same name as a resource of another extension, and a profile names it without `logicalSchema` (`src/dms/core/EdFi.DataManagementService.Core/Profile/ProfileResourceBinder.cs:94-117`). | Correct those profiles in the Configuration Service before DMS starts. Add the `logicalSchema` before the change (see [Before Any Procedure](#before-any-procedure)). |

### PRD Change

NFR-OPS-2 must change, because it forbids what this design does.
The reason is ODS parity.
There is no v8.2 PRD for the API yet, so this is the text for whoever writes it, or for a change to `docs/PRD-Ed-Fi-API-v8.0.md:588-592`:

> **NFR-OPS-2.** Adding or updating a data-model extension SHALL require an administrative database step, to match the extension's effective schema hash, and a service restart; the platform does not hot-reload extended schemas. As in the ODS/API, a host SHALL be able to add an extension to an already-provisioned database, and to update an installed extension, without losing data. This does not apply to a database that uses, or has used, CDC, or to a renamed resource. A new required reference or descriptor whose type is also new can need two updates. The platform SHALL refuse a change that it cannot prove safe, unless the operator supplies a migration script for it. A refusal SHALL leave the database unchanged. A change to the core data model is outside this requirement: provisioning a new core version stays create-only.

**Each story adds only the part that it delivers**, because stories 04 and 05 can move to a later release:

| Story | Part of the text |
| --- | --- |
| 02 | Everything about adding an extension, the CDC limit, the refusals and the core data model. It says that an update of an installed extension still needs a fresh database. |
| 04 | A host can update an installed extension when the change only adds things. Any other update still needs a fresh database. |
| 05 | The migration script, the renamed resource and the case that needs two updates. The text is then complete. |

Two other places refer to the old rule: the extension row in `docs/PRD-Ed-Fi-API-v8.0.md:661`, which stays correct, and NFR-OPS-29 in `docs/PRD-Ed-Fi-API-v8.1.md:734-742`, which is about CDC.
NFR-OPS-29 also stays correct, because `ddl extend` refuses CDC databases.

**FR-SCHEMA-5 needs an exception for D11.**
It says that the schema documents and the dependencies cover the full deployed model, including extensions (`docs/PRD-Ed-Fi-API-v8.0.md:450-453`), and an excluded extension is in neither.
Story 06 adds this sentence to it:

> An extension that the host excludes with the `ExcludedExtensions` setting is not covered.

### Documentation Each Story Must Update

This spike does not edit these documents, because they must describe what ships today.
The procedures above become one new operator guide, `docs/ADD-OR-UPDATE-AN-EXTENSION.md`, and each story writes its part.

| Story | Document | Change |
| --- | --- | --- |
| 01 | See [Core Ids First](#core-ids-first-d9) | The id order |
| 02 | `docs/ADD-OR-UPDATE-AN-EXTENSION.md` (new) | Procedures 1, 3 and 5, and the side effects |
| 02 | `src/dms/clis/EdFi.DataManagementService.SchemaTools/README.md` | The `ddl extend` command |
| 02 | `reference/design/backend-redesign/design-docs/ddl-generation.md:430`, `:512-520` and `:546`, `summary.md:303` in the same folder | Create-only stays true for `ddl provision`. `ddl extend` is the supported way to add an extension. |
| 02 | `docs/RELATIONAL-BACKEND.md:801-810`, `:903-911`, `:917-924` and `:1204-1227` | The same, and the new 503 messages |
| 02 | `docs/SNAPSHOTS-AND-READ-REPLICAS.md:41-44` | A snapshot must also be created again after `ddl extend`. Pointing a data store to another database does not move its read replica or snapshot. |
| 02 | `docs/CONFIGURATION.md:603-604` | Managed data stores need templates with the extension |
| 02 | `docs/PRD-Ed-Fi-API-v8.0.md:588-592`, or the v8.2 PRD if it exists by then | The part of the new NFR-OPS-2 about adding an extension (see [PRD Change](#prd-change)) |
| 03 | The new guide and the tool README | Adding an extension can move ids |
| 04 | The new guide and the tool README | Procedure 2 and `--current-schema` |
| 04 | The same PRD as story 02 | The part of NFR-OPS-2 about additive updates |
| 05 | The new guide and the tool README | Procedure 4 and `--migration-script` |
| 05 | `docs/RELATIONAL-BACKEND.md:1229-1240` | When to use `ddl extend` and when to use `ddl re-stamp` |
| 05 | The same PRD as story 02 | The part of NFR-OPS-2 about the migration script and its limits |
| DMS-1603 | `docs/CLAIMS-LOADING-GUIDE.md:511-512`, `:213-215`, `:222`, `:671-672`, `:725`, `:895` and the troubleshooting items on fragments | Startup now applies new fragments, once. Only the base claims still need an empty database. A fragment that is applied to stored claims can name only system-reserved claim sets. |
| DMS-1603 | `src/config/backend/EdFi.DmsConfigurationService.Backend/Deploy/AdditionalClaims/README.md:132-140` | "Adding New Fragments" needs the applied-once rule |
| DMS-1603 | `reference/design/backend-redesign/design-docs/bootstrap/bootstrap-design.md:793-797`, `:811-813` and `:1621-1624` | Claims no longer load only into empty tables. The teardown rule can stay, but it needs a new reason. |
| DMS-1603 | `reference/cdc-documentation/operations-runbook.md:806-810` | A restart can now supply the claims of fragments that the first start did not have |
| DMS-1603 | `docs/CONFIGURATION.md:346` | `DeployDatabaseOnStartup=false` also skips the merge |
| DMS-1603 | `docs/CLAIMS-LOADING-GUIDE.md:144`, `:159`, `:625-626` and `:655-656` | `Hybrid` is supported in production, for deployments with extensions. `Embedded` stays the default for the others. |
| DMS-1603 | The new guide | The claims steps, and the rule that a changed fragment needs a new file name or folder |
| 06 | The new guide, and `docs/CONFIGURATION.md` | How to stop offering an extension, the `ExcludedExtensions` setting, and its effect on procedure 5 |
| 06 | `reference/adr-etag-from-content-version.md` | The exclusion is part of the `_etag`, and `If-Match` compares it |
| 06 | `docs/PRD-Ed-Fi-API-v8.0.md:450-453`, or the v8.2 PRD if it exists by then | The exception in FR-SCHEMA-5 |
| 01 | `docs/changelog/8.2.0.md`, "Breaking changes" | A database with a project that sorts before `Ed-Fi` must be created again. An established CDC deployment cannot do that and must stay on its current release. The entry has the query that finds an affected database. |
| 02 to 06, DMS-1603 | `docs/changelog/8.2.0.md` | What changed |

---

## Rejected Alternatives

| Alternative | Why it was rejected |
| --- | --- |
| **Keep create-only provisioning**: every extension change needs a new database | It is today's behavior, and ODS does better. The operator loses resource ids, change versions and ownership. |
| **Change the stored hash and run the DDL again** | It fails when an extension needs a new constraint on a core table (fact 1). |
| **Run the DDL when DMS starts** | It breaks the rule that the runtime only validates. DMS would also need rights to change the schema. |
| **Hand-written scripts for every change**, as in ODS | The tool can make the additive changes itself. D10 asks for a script only for the rest. |
| **A migration script that runs outside the tool**, as in ODS | A wrong script would leave the database half changed, and only a backup could repair it. |
| **Ids that never move**, as in ODS | It needs a larger runtime change, and an extended database would differ from a new one. See [Moving Resource Key Ids](#moving-resource-key-ids-d4). |
| **A different id assignment for each database** | DMS would need a compiled mapping for each database. |
| **Refuse every change that moves an id** | It blocks most extension updates, because a new resource often moves some ids. |
| **Trust the schema hash, without reading the real tables** | A matching hash does not prove that the tables match. See [Why Three Checks](#why-three-checks). |
| **Compute the expected catalog from the table models** | It needs much new code. See [Check 3](#check-3-real-database). |
| **Apply the fragments to the stored claims**, as DMS-1603 says today | The composer duplicates claims when it runs on its own output (fact 5). |
| **Apply every fragment at every start** | A claim that an administrator removed would come back. ODS runs each script once. |
| **Never overwrite a stored grant** | The operator could not change the grants of an installed extension, because its claim set is system-reserved. ODS overwrites them. |
| **Take a skipped grant from the fragment file**, which is closer to ODS | A new deployment and `reload-claims` would give a different result from the merge, unless the composer changes too. |
| **Leave a stored claim under its old parent**, with a warning | The operator could not move an extension's claim without a reload, which replaces every stored claim. The ODS script moves it. |
| **Let clients read from the old deployment during procedure 5** | Both versions use the same claims, profiles and data stores, so each step needs its own protection and its own way back. See [Why Clients Have No Access](#why-clients-have-no-access). |
| **Copy the data twice in procedure 5**, first while clients write and then the last changes | A renamed record can keep an old name in the new database. See [Why Clients Have No Access](#why-clients-have-no-access). |
| **Remove an extension's claims to block access** | It hides only the extension's own resources. Its `_ext` data on core resources stays visible, because DMS authorizes a request by the resource in the URL. No endpoint removes one claim. |
