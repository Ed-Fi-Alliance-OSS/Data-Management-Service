# Deployments the upgrade package does not cover: statement trace (step 2.7)

This record traces each statement in two runbook subsections of `docs/UPGRADE-8.1.1.md`, both under
"Pilot eligibility": "Deployments this package does not cover" (line 181) and "Extension-table
check" (line 251). It also traces the Production outage step 4 requirement that links to them
(line 493). The section is a **draft**:
- final package coverage is **Pending qualification** (step 2.5);
- which alternate paths the runbook may name is **Pending** decision D11 (DMS-1766 owner, DMS-1739
  assignee);
- the carry-forward paths named for uncovered deployments are not verified;
- the extension-table check's expected differences are confirmed against the final package in the
  joint rehearsal (step 2.5); the bounded test below is not final qualification.

The sources were read on 2026-12-15 on the merged source. Under `src/config`, that source differs
from `194ab081c` only in the `dotnet-stryker` version, so every utility line cited is unchanged from
`194ab081c`.

## How the findings are split

| Kind | Rule | Source |
| --- | --- | --- |
| 1. Eligibility failure | An explicit `[Blocked]` schema-identity or engine message, reported after the selection has been checked | Spec step 2.7 and its clarifications (2026-12-15) |
| 2. Recoverable preflight error | Connection, permission and other errors that the runbook already tells the operator to resolve while offline | Spec step 2.7 clarification; runbook Production outage step 4 |
| 3. Extension-table layout | Found by the extension-table check: `ddl emit` shows the expected differences, and the primary's catalog confirms them. The known `OnBusRoute` nullability differences are recorded; any other difference, or compatibility that cannot be established, stops the upgrade | Spec 2.5 item 8 and step 2.7 (step 5.2 review and the 2.7 review); DMS-1726 guidance |

## Kind 1: eligibility messages and the selection check

The messages are quoted verbatim from `src/config/clis/EdFi.DmsConfigurationService.Upgrade811/`.
Output takes the form `<label> [Blocked] <message>`, as in the runbook's own example (line 406).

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
| A datastore-name collision, a conflicting claim, an incompatible cache row, and a partial or conflicting index set are resolved offline, then `dry-run` is repeated | Runbook Production outage step 4 (lines 501–512) |
| Permission errors; an `apply` that stops part way | Runbook "CMS upgrade permissions"; "Interrupted apply or unknown commit outcome" |

## Kind 3: the extension-table check

| Statement | Source |
| --- | --- |
| `dry-run` can report `[Pending]` or `[Target]` for a primary whose extension tables 8.1.1 cannot use | The utility's per-primary checks are the schema identity, cache, indexes and school years (`DmsSchemaIdentity.cs:66–157`). It has no extension-column DDL (step 5.2). Neither DMS-1726 change alters the hash for the same inputs (`RELATIONAL-BACKEND.md`, the DMS-1726 section from line 538) |
| The check runs on every selected primary in Production outage step 4 (line 493), and in the rehearsal, and must pass before `apply` | 2.7 reviews (2026-12-15). The rehearsal follows the production steps (runbook, Production outage, opening paragraph) |
| Step 1: connect with the same primary connection string `dry-run` uses, and confirm both the server or instance and the database, because a database name alone can match on another server; on SQL Server use the effective `dbo` connection, because another user can be denied sight of a table | The runbook already requires effective `dbo` for `dry-run` and `apply` on a SQL Server primary pending native conversion, verified with `SELECT DB_NAME(), USER_NAME();` (line 399). `dbo` is not subject to permission checks, while a `DENY` can hide an object from a user that holds `VIEW DEFINITION` ([metadata visibility](https://learn.microsoft.com/en-us/sql/relational-databases/security/metadata-visibility-configuration?view=sql-server-ver16); 2.7 review) |
| Step 2: `ddl emit` with the provisioning build and the 8.1.1 build, then compare the extension tables' `CREATE TABLE` statements | `RELATIONAL-BACKEND.md:571`. Syntax from the SchemaTools README `ddl emit` section, the same in `v8.1.0` and now; the example quotes every path |
| Step 2: take names exactly as emitted; shortening can change the end of a long name | `SqlDialectRules.cs:84` (63 characters on PostgreSQL) and `:123` (128 on SQL Server). `ApplyDialectIdentifierShorteningPass.cs:556` shortens presence columns too |
| Step 3: read columns with `\d` in `psql` or `sp_help` on SQL Server, and count NULLs in each column that becomes `NOT NULL` | Existing client tools; no new script (2.7 review) |
| Step 4: the known nullability differences are the two Sample `OnBusRoute` columns, which differ by schema set | Step 5.2 record in [release dependencies](release-dependencies.md): DS 5.2 Sample fixture lines (pgsql 2135/7439, mssql 2077/7709); the pinned DS 6.1 Sample package lists `onBusRoute` under `contacts` and `studentDirectories` addresses |
| Step 4: no difference passes. Nullability only does not by itself make a deployment ineligible; record it with its NULL count, and continue only when the qualified procedure covers the observed NULL counts (pending); enforcement requires reprovisioning | `RELATIONAL-BACKEND.md:575`, `:593`; changelog breaking-changes entry for DMS-1726 |
| Whether the final package applies these constraints, and how the qualified procedure handles existing NULLs, is pending | Step 5.2 record, reconciliation item 1 (DMS-1766); 2.7 review (2026-12-15) |
| Step 4: any other difference (removed presence flag or other column, new table or column, changed type or expression) means the deployment is not eligible; follow the documented path | `RELATIONAL-BACKEND.md:578`, `:589` (DMS-1726). Spec 2.7 (step 5.2 review). The utility creates no extension tables or columns (step 5.2) |
| Step 4: stop when compatibility cannot be established: wrong server or instance or database, non-`dbo` on SQL Server, unreadable table or column, or an unclassified difference | 2.7 reviews (2026-12-15): treat uncertain visibility or an unexplained difference as an incomplete check |

**Evidence.** A bounded test on disposable PostgreSQL 18.6 and SQL Server 2025 CU11 databases
(2026-12-15) supports the expected differences. On both engines, a `ds-5.2-tpdm-sample-homograph`
database provisioned with the 8.1.0 SchemaTools differed from a target provisioned with DMS-1726's
source in exactly the two Sample `OnBusRoute` nullability changes. The test also showed that a SQL
Server user holding database `VIEW DEFINITION`, with a `DENY` on one table, no longer sees that table,
which is why step 1 requires `dbo`. The PR carries a short summary. The harness and raw output are kept
locally and are not part of this branch. Final qualification uses the published package and both
supported schema sets (step 2.5).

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
