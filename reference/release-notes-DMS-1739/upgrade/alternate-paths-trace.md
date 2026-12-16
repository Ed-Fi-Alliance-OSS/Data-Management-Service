# Deployments the upgrade package does not cover: statement trace (step 2.7)

This record traces each statement in two runbook subsections of `docs/UPGRADE-8.1.1.md`, both under
"Pilot eligibility": "Deployments this package does not cover" (line 181) and "Extension-table
check" (line 251). It also traces the Production outage step 4 requirement that links to them
(line 558). The section is a **draft**:
- final package coverage is **Pending qualification** (step 2.5);
- which alternate paths the runbook may name is **Pending** decision D11 (DMS-1766 owner, DMS-1739
  assignee);
- the carry-forward paths named for uncovered deployments are not verified;
- the catalog queries have not been run on either engine. They must be tested on both before the
  runbook is frozen.

The sources were read on 2026-12-15 on the merged source. Under `src/config`, that source differs
from `194ab081c` only in the `dotnet-stryker` version, so every utility line cited is unchanged from
`194ab081c`.

## How the findings are split

| Kind | Rule | Source |
| --- | --- | --- |
| 1. Eligibility failure | An explicit `[Blocked]` schema-identity or engine message, reported after the selection has been checked | Spec step 2.7 and its clarifications (2026-12-15) |
| 2. Recoverable preflight error | Connection, permission and other errors that the runbook already tells the operator to resolve while offline | Spec step 2.7 clarification; runbook Production outage step 4 |
| 3. Extension-table layout | Found by the extension-table check. `ddl emit` shows what to check, and the catalog confirms it by exact name. A removed column (presence flag or other) or an incompatible layout is ineligible; nullability only is not | Spec 2.5 item 8 and step 2.7 (step 5.2 review and the 2.7 review); DMS-1726 guidance |

## Kind 1: eligibility messages and the selection check

The messages are quoted verbatim from `src/config/clis/EdFi.DmsConfigurationService.Upgrade811/`.
Output takes the form `<label> [Blocked] <message>`, as in the runbook's own example (line 471).

| Statement | Source |
| --- | --- |
| Check the connection string and `schemaSet` before treating a schema-identity message as out of scope; a valid inventory key can still name the wrong set | `DmsSchemaIdentity.cs:72` looks the set up by the configured name. Every later check compares the database with that named set (lines 194–243). The runbook's schema-set table is at line 138 |
| The fingerprint check compares the stored hash, schema format, resource-key count and seed hash | `DmsSchemaIdentity.cs:201–207`: `Hash`, `Format` (`ApiSchemaFormatVersion`), `KeyCount` (`ResourceKeyCount`) and `SeedHash` (`ResourceKeySeedHash`) |
| `The configured DMS schema set is absent from the release inventory.` | `DmsSchemaIdentity.cs:77` |
| `The dms.EffectiveSchema fingerprint differs from the approved schema set.` | `DmsSchemaIdentity.cs:211` |
| `The dms.SchemaComponent rows differ from the approved schema set.` | `DmsSchemaIdentity.cs:236`, after the comparison at lines 225–232 |
| `No migration is qualified for this source schema hash.` | `DmsSchemaIdentity.cs:242`: line 240 refuses a hash other than the set's target hash |
| `dms.EffectiveSchema must contain exactly the singleton with ID 1.` | `DmsSchemaIdentity.cs:198` |
| `A DMS primary requires PostgreSQL 18 or later.` / `A PostgreSQL DMS primary requires UTF8 database encoding.`, path [Database versions](../../../docs/OPERATIONS.md#database-versions) | `DmsSchemaIdentity.cs:176`, `:180`. The same floor is at line 33 of the `v8.1.0` copy of `OPERATIONS.md`, so 8.1.0 already required it |
| `The native DocumentCache release requires SQL Server 2025 (major version 17) or later.`: **Pending**, stays on 8.1.0 | `MssqlCacheSchema.cs:137`. A search of `docs/` finds the requirement (`RELATIONAL-BACKEND.md:194`) and a fresh-datastore template flow (`OPERATIONS.md:1805`). It finds no procedure for moving an existing 8.1.0 database to SQL Server 2025. Decision D11 |

## Kind 2: recoverable preflight errors

| Statement | Source |
| --- | --- |
| `Unable to read the required DMS schema information.` is recoverable | `DmsSchemaIdentity.cs:62`. It is returned for a `DbException` that comes with guidance, which is a connection or permission problem |
| A datastore-name collision, a conflicting claim, an incompatible cache row, and a partial or conflicting index set are resolved offline, then `dry-run` is repeated | Runbook Production outage step 4 (lines 566–577) |
| Permission errors; an `apply` that stops part way | Runbook "CMS upgrade permissions"; "Interrupted apply or unknown commit outcome" |

## Kind 3: the extension-table check

| Statement | Source |
| --- | --- |
| `dry-run` can report `[Pending]` or `[Target]` for a primary whose extension tables 8.1.1 cannot use | The utility's per-primary checks are the schema identity, cache, indexes and school years (`DmsSchemaIdentity.cs:66–157`). It has no extension-column DDL (step 5.2). Neither DMS-1726 change alters the hash for the same inputs (`RELATIONAL-BACKEND.md`, the DMS-1726 section from line 538) |
| The check runs on every selected primary in Production outage step 4, and in the rehearsal, and must be complete and pass before `apply` | 2.7 review (2026-12-15). The rehearsal follows the production steps (runbook, Production outage, opening paragraph) |
| `ddl emit` with the provisioning build and the 8.1.1 build, for the engine and exact schema set | `RELATIONAL-BACKEND.md:571`. Syntax from the SchemaTools README `ddl emit` section, the same in `v8.1.0` and now: one `-s` per file, core first (line 103 example). The example quotes every path |
| Names must be taken exactly from the DDL, not matched by pattern, because shortening can replace the end of a name | `SqlDialectRules.cs`: `MaxIdentifierLength` is 63 for PostgreSQL (line 84) and 128 for SQL Server (line 123). `ApplyDialectIdentifierShorteningPass.cs:556`: presence columns are shortened like any other column. Example: in `Backend.Ddl.Tests.Unit/Fixtures/small/profile-root-only-merge/expected/pgsql.sql:1000`, a presence flag's check constraint is named `CK_ProfileRootOnlyMergeItem_PrimarySchoolTypeDescrip_61d9cbded7`, which loses its `_Present_NullOrTrue` ending |
| A presence flag gates a computed alias and has a `CHECK (<flag> IS NULL OR <flag> = true)` constraint (`= 1` on SQL Server) | The same fixture, `pgsql.sql:1000` and `mssql.sql:860` and `:869`. `RelationalModelDdlEmitter.cs:2878` emits the `NullOrTrue` check |
| Verify the connection and metadata visibility; a positive control must return 1 | 2.7 review. `dms.Document` is created by every DMS database (`ds-5.2/expected/pgsql.sql:248`, `mssql.sql:350`; also in the `v8.1.0` fixture). On PostgreSQL, the role must own the database or be a superuser. On SQL Server, the user must be `dbo` or hold `VIEW DEFINITION`. The utility already requires effective `dbo` for some SQL Server checks (runbook line 471) |
| Read the catalog by exact schema, table and column names through `pg_catalog` and `sys` views; do not use `OBJECT_ID` to decide absence | SQL Server metadata visibility: `OBJECT_ID` returns `NULL` when the caller cannot see the object ([OBJECT_ID](https://learn.microsoft.com/en-us/sql/t-sql/functions/object-id-transact-sql?view=sql-server-ver17); 2.7 review). "No rows" means absent only after the visibility check passed |
| A failed query, a wrong database, failed visibility, a failed positive control, or catalog columns matching neither output make the check incomplete, and `apply` does not run | 2.7 review: query errors or uncertain visibility make the check incomplete |
| Nullability only is not ineligible on its own. Record it with its NULL count; enforcement requires reprovisioning | `RELATIONAL-BACKEND.md:575`, `:593`; changelog breaking-changes entry for DMS-1726 |
| The bundled Sample extension has this kind in `OnBusRoute` | `RELATIONAL-BACKEND.md:593`; the step 5.2 record in [release dependencies](release-dependencies.md) |
| Whether the final package applies these constraints is pending | Step 5.2 record, reconciliation item 1 (DMS-1766) |
| A removed presence flag, or any other removed column, is ineligible; do not run 8.1.1 against the database | `RELATIONAL-BACKEND.md:578`, `:589`. DMS-1726 removes only presence flags, so any other removed column is a difference beyond nullability |
| An added table or column, or a changed type or expression that the package does not apply, is ineligible | Spec 2.7 (step 5.2 review). The utility creates no extension tables or columns (step 5.2) |

**The queries are untested.** They have not been run against a database on either engine, because
no database was started for this step. They must be tested on both engines before the runbook is
frozen (2.7 review). Step 2.5 item 8 then runs them on the upgraded databases and fresh final
targets. The SQL Server queries use bracket quoting, which works with `sqlcmd`'s default
`QUOTED_IDENTIFIER OFF`.

## The alternative when the package does not cover a deployment

| Statement | Source |
| --- | --- |
| A fresh database from the 8.1.1 DDL, or a template rebuilt for 8.1.1 and verified against it, with the data carried forward | `RELATIONAL-BACKEND.md:589–592` (DMS-1726) and `:242` (reprovisioning) |
| The documented carry-forward route is for PostgreSQL legacy dumps | `RELATIONAL-BACKEND.md:242–246`: `Copy-NorthridgeDataForward.ps1` "For PostgreSQL legacy dumps" |
| Pending: whether that route applies to an 8.1.0 database the package does not cover, and a SQL Server route; until then the deployment stays on 8.1.0 | No SQL Server carry-forward route is documented in that section. D11 recommends that the runbook name only documented paths, and say the deployment stays on 8.1.0 where none exists |

## Not in the section

- The final package's eligibility and behavior (step 2.5; DMS-1766).
- Any change to the utility (section 7 of the spec).
- MetaEd 4.10 hash changes, which are AC 4 (Phase 5).
