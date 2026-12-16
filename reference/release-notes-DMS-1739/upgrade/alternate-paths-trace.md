# Deployments the upgrade package does not cover: statement trace (step 2.7)

This record traces each statement in "Deployments this package does not cover"
(`docs/UPGRADE-8.1.1.md`, line 181, under "Pilot eligibility") to its source. The subsection is a
**draft**:
- final package coverage is **Pending qualification** (step 2.5);
- which alternate paths the runbook may name is **Pending** decision D11 (DMS-1766 owner, DMS-1739
  assignee).

The sources were read on 2026-12-15 on the merged source. Under `src/config`, that source differs
from `194ab081c` only in the `dotnet-stryker` version, so every utility line cited is unchanged from
`194ab081c`.

## How the findings are split

| Kind | Rule | Source |
| --- | --- | --- |
| 1. Eligibility failure | An explicit `[Blocked]` message from the utility's schema-identity or engine checks. Only these, and kind 3, mean the package does not cover a deployment | Spec step 2.7 and its clarification of 2026-12-15 |
| 2. Recoverable preflight error | Connection, permission and other errors that the runbook already tells the operator to resolve while offline | Spec step 2.7 clarification; runbook Production outage step 4 |
| 3. Catalog-confirmed layout | `ddl emit` shows which physical differences to check, and the live catalog confirms them. A removed presence flag or an incompatible table layout is ineligible; a nullability-only difference is not | Spec 2.5 item 8 and step 2.7 (step 5.2 review); DMS-1726 guidance |

## Kind 1: eligibility messages

The messages are quoted verbatim from `src/config/clis/EdFi.DmsConfigurationService.Upgrade811/`.
Output takes the form `<label> [Blocked] <message>`, as in the runbook's own example (line 382).

| Message | File and line | Runbook path | Source of the path |
| --- | --- | --- | --- |
| `The configured DMS schema set is absent from the release inventory.` | `DmsSchemaIdentity.cs:77` | Correct the `schemaSet` setting if the primary holds a listed set; otherwise not covered | The runbook's schema-set table (line 138) and "Match the release and prepare the selection" |
| `The dms.EffectiveSchema fingerprint differs from the approved schema set.` | `DmsSchemaIdentity.cs:211` | Not covered | The check compares the stored hash, format, key count and seed hash with the inventoried set (lines 201–207) |
| `The dms.SchemaComponent rows differ from the approved schema set.` | `DmsSchemaIdentity.cs:236` | Not covered | Lines 225–232 compare every recorded project with the set |
| `No migration is qualified for this source schema hash.` | `DmsSchemaIdentity.cs:242` | Not covered | Line 240: a hash other than the set's target hash is refused |
| `dms.EffectiveSchema must contain exactly the singleton with ID 1.` | `DmsSchemaIdentity.cs:198` | Not covered: the package cannot identify the database | Lines 194–199 |
| `A DMS primary requires PostgreSQL 18 or later.` | `DmsSchemaIdentity.cs:176` | Follow [Database versions](../../../docs/OPERATIONS.md#database-versions) | `OPERATIONS.md` "Database versions". The same floor is at line 33 of the `v8.1.0` copy, so 8.1.0 already required it |
| `A PostgreSQL DMS primary requires UTF8 database encoding.` | `DmsSchemaIdentity.cs:180` | Same | Same |
| `The native DocumentCache release requires SQL Server 2025 (major version 17) or later.` | `MssqlCacheSchema.cs:137` | **Pending.** The deployment stays on 8.1.0 | A search of `docs/` for SQL Server 2025 finds the requirement (`RELATIONAL-BACKEND.md:194`) and a fresh-datastore template flow (`OPERATIONS.md:1805`). It finds no procedure for moving an existing 8.1.0 database to SQL Server 2025. Decision D11 |

## Kind 2: recoverable preflight errors

| Statement | Source |
| --- | --- |
| `Unable to read the required DMS schema information.` is recoverable | `DmsSchemaIdentity.cs:62`. It is returned for a `DbException` that comes with guidance, which is a connection or permission problem |
| A datastore-name collision, a conflicting claim, an incompatible cache row, and a partial or conflicting index set are resolved offline, after which `dry-run` is repeated | Runbook Production outage step 4 (lines 472–483): "A nonzero exit or a `[Blocked]` line requires attention", and the examples that follow |
| Permission errors | Runbook "CMS upgrade permissions" |
| An `apply` that stops part way | Runbook "Interrupted apply or unknown commit outcome" |

## Kind 3: catalog-confirmed layouts

| Statement | Source |
| --- | --- |
| The hash and the utility's checks do not cover extension tables | `RELATIONAL-BACKEND.md`, the DMS-1726 section (line 538 onward): neither change bumps `RelationalMappingVersion` or the hash for the same inputs. The utility's checks are the schema identity, cache, indexes and school years (`DmsSchemaIdentity.cs:66–157`). It has no extension-column DDL (step 5.2) |
| `ddl emit` with the provisioning build and with the 8.1.1 build, for the engine and exact schema set, then compare the `CREATE TABLE` statements of the extension tables | `RELATIONAL-BACKEND.md:571` ("run `ddl emit` for the database's engine and exact core and extension schema set …"). Command syntax: SchemaTools README, `ddl emit`, the same in `v8.1.0` and now (`-s` repeated per file, as in its line-103 example) |
| The emitted DDL shows what to check; the catalog confirms it | Spec 2.5 item 8 and step 2.7 (step 5.2 review) |
| Presence flags are named `<Member>_Present`, optionally with a `_U<hash>` or `_U<hash>_<n>` suffix before `_Present` | `Backend.RelationalModel/SetPasses/KeyUnificationPass.cs:1598`, `:1606`, `:1618` |
| Nullability only does not by itself make a deployment ineligible. 8.1.1 reads and writes the column, and enforcement requires reprovisioning | `RELATIONAL-BACKEND.md:575`, `:593`; changelog breaking-changes entry for DMS-1726 |
| The bundled Sample extension has this kind in `OnBusRoute` | `RELATIONAL-BACKEND.md:593`; the step 5.2 record in [release dependencies](release-dependencies.md) |
| Whether the final package applies the constraints is pending | Step 5.2 record, reconciliation item 1 (DMS-1766) |
| A removed presence flag: do not run 8.1.1 against the database | `RELATIONAL-BACKEND.md:578`, `:589` |
| An incompatible table layout is ineligible for the in-place path | Spec 2.7 (step 5.2 review). DMS-1726 gives each inlined-object site sharing a base table its own table (`RELATIONAL-BACKEND.md`, DMS-1726 section). The utility creates no extension tables |

**The catalog queries have not been run.** They are read-only queries on `information_schema` and
`sys` catalog views. No database was started for this step. Step 2.5 item 8 runs them on both
engines against the upgraded databases and fresh final targets. The SQL Server queries use bracket
quoting, which works with `sqlcmd`'s default `QUOTED_IDENTIFIER OFF`.

## The alternative when the package does not cover a deployment

| Statement | Source |
| --- | --- |
| A fresh database from the 8.1.1 DDL, or a template rebuilt for 8.1.1 and verified against it, with the data carried forward | `RELATIONAL-BACKEND.md:589–592` (DMS-1726) and `:242` (reprovisioning) |
| The documented carry-forward route is for PostgreSQL legacy dumps | `RELATIONAL-BACKEND.md:242–246`: `Copy-NorthridgeDataForward.ps1` "For PostgreSQL legacy dumps" |
| Pending: whether that route applies to an 8.1.0 database the package does not cover, and a SQL Server carry-forward route; until then the deployment stays on 8.1.0 | No SQL Server carry-forward route is documented in that section. D11 recommends that the runbook name only documented paths, and say the deployment stays on 8.1.0 where none exists |

## Not in the subsection

- The final package's eligibility and behavior (step 2.5; DMS-1766).
- Any change to the utility (section 7 of the spec).
- MetaEd 4.10 hash changes, which are AC 4 (Phase 5).
