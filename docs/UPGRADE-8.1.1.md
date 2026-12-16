# Offline upgrade from Ed-Fi API 8.1.0 to 8.1.1

> [!IMPORTANT]
> **Draft release procedure.** This procedure is being qualified against the final upgrade
> package ([DMS-1766](https://edfi.atlassian.net/browse/DMS-1766)). Statements marked
> **Pending qualification** describe the interim pilot package or are not settled yet:
>
> - the package name and digests;
> - eligibility and the expected index work;
> - how the package installs the 8.1.1 stamp triggers, and what `dry-run` reports for them;
> - the SchemaTools build and index inventory that the catalog checks compare against;
> - CDC publication.
>
> Production use waits for the qualified package and the final revision of this procedure.

The upgrade runs offline and in place, in this order:

1. Rehearse the whole procedure on test copies, including a restore.
2. Stop every writer.
3. Back up the Configuration Service database and every DMS primary, and check that the
   backups restore.
4. Run `dry-run`, `apply`, then a final `dry-run`.
5. Verify the result with everything still stopped.
6. Decide whether to continue or restore. Client traffic and background writers are still stopped
   at this point.
7. Then either start 8.1.1, or restore the whole backup set and choose between retrying while
   offline and returning to 8.1.0. On either path, check snapshots and read replicas
   before returning traffic, and keep CDC publication paused until feed continuity is confirmed.

## Rehearse in your test environment first

Run the complete procedure on disposable, populated copies of your 8.1.0
deployment. Use the same database engines, Data Standards, extensions, cache
configuration and approximate data volumes as production. Use the published
upgrade utility and the target CMS and Ed-Fi API builds you intend to deploy.

1. With an authorized test application, record a change-version lower bound,
   make a known delete and an allowed identity change, then save the newest
   change version. For example, request `/data/ed-fi/classPeriods/deletes` and
   `/data/ed-fi/classPeriods/keyChanges` with those same `minChangeVersion` and
   `maxChangeVersion` values. Save the responses and a surviving resource's
   UUID, references, change version and timestamps. Let the projector catch up
   if the cache is active.
2. Follow the [production procedure](#production-outage) below on the test
   copies, including the backup set. After stopping
   writers and before apply, capture the CMS registrations, client assignments and
   connection settings, school-year rows (including gaps through 2037 and any
   customized rows or current flags), and cache IDs, JSON and exact `StreamEtag`
   bytes. Compare these observations after apply and before restart, using value
   equality for JSON. Confirm existing school-year rows retained their original
   IDs, UUIDs, values, versions and timestamps, and that only missing Ed-Fi
   years in `2038`–`2050` were added as non-current with year-pair descriptions.
   Keep this evidence private.
3. Restart the target services on those upgraded copies. With the same
   application, read the surviving resource by UUID and replay both saved
   queries over the original bounds. Compare their IDs and values. Read a newly
   added school year (for example `2050`), verify it can be referenced, and make
   a test write confirming it appears when querying from the saved newest
   version plus one.
4. Practice the [restore path](#restore-path) once on each database engine you
   use. On a second set of disposable copies, follow the procedure up to the
   [rollback decision](#rollback-decision), then restore the whole backup set.
   Confirm the restored databases match the observations from step 2, and that a
   repeated `dry-run` reports the same results as the saved preflight. Choose to
   return to 8.1.0, start the 8.1.0 services, and read the surviving resource by
   UUID.

### Optional recovery practice on disposable copies

To practice an interruption, start with fresh disposable copies of the populated
8.1.0 databases. The rehearsal shows how to interrupt the PostgreSQL CMS between
the two 0039 scripts and how to trigger a primary rollback on PostgreSQL and SQL
Server after school-year inserts and during index creation. Check the CMS journal
or the rolled-back primary from a separate connection, then rehearse the retry.
[Rehearse interrupted apply](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/blob/main/src/config/clis/EdFi.DmsConfigurationService.Upgrade811.Tests.Integration/Fixtures/populated/REHEARSAL.md#rehearse-interrupted-apply)

### Optional outage and space measurements

In the test environment, record the time from stopping writers to reopening
service. Include backup, target verification and restart in the outage estimate.
Use the shell's `time` at the corresponding steps to measure each verb separately.

```sh
time dotnet "$UPGRADE_DLL" dry-run --settings "$SETTINGS"
# After reviewing a successful dry-run
time dotnet "$UPGRADE_DLL" apply --settings "$SETTINGS"
```

To estimate peak space, record a baseline before apply, sample throughout
apply from a second session, and retain the highest used space and lowest
free space on each volume. Include index creation and transaction commit in
the sampling interval. On SQL Server, also sample during cache conversion
while its temporary copy exists.

- **PostgreSQL.** Locate the data directory with `SHOW data_directory`, resolve
  its `pg_wal` path and include any separate tablespace volumes. On the database
  host, sample `df -k` against each resolved path, or use the storage service's
  equivalent data and WAL volume metrics. Allow for new index files, index
  build workspace and WAL generated while replaced indexes await commit.
- **SQL Server.** Run these read-only queries in each affected database and in
  `tempdb` as indicated. Record the data files' allocated and used space, log
  use, and backing-volume free space during index builds and any cache
  conversion. The data files and transaction log must accommodate both kinds
  of work in the same transaction. On an isolated test instance the increase
  in `tempdb` user-object pages includes the conversion session's temporary
  copy of the original cache. Other sessions can contribute to that total.

```sql
-- In the selected database
SELECT name, size / 128.0 AS allocated_MiB,
       FILEPROPERTY(name, 'SpaceUsed') / 128.0 AS used_MiB
FROM sys.database_files WHERE type_desc = 'ROWS';
SELECT total_log_size_in_bytes, used_log_space_in_bytes
FROM sys.dm_db_log_space_usage;

-- On the same instance
USE tempdb;
SELECT SUM(CONVERT(bigint, user_object_reserved_page_count)) / 128.0 AS user_objects_MiB,
       SUM(CONVERT(bigint, unallocated_extent_page_count)) / 128.0 AS free_MiB
FROM sys.dm_db_file_space_usage;
```

## Match the release and prepare the selection

### Pilot eligibility

This procedure upgrades existing 8.1.0 databases to the 8.1.1 release of
EdFi.Api, EdFi.Api.SchemaTools and EdFi.Api.ConfigurationService. Each selected
primary must match one of the complete schema sets in the packaged
`ReleaseData/Dms/inventory.json`.

**Pending qualification:** the exact versions, schema sets and ApiSchema package
version of the final package. The interim pilot package targeted EdFi.Api and
EdFi.Api.SchemaTools `8.1.1-alpha.0.52` and EdFi.Api.ConfigurationService
`8.1.1-alpha.0.43`, used the standard ApiSchema packages at `1.0.335`, and
supported these two schema sets:

| Settings schemaSet | Core | Extensions |
| --- | --- | --- |
| `ds-5.2-tpdm-sample-homograph` | 5.2.0 | TPDM 1.1.0, Sample 1.0.0, Homograph 1.0.0 |
| `ds-6.1-sample-homograph` | 6.1.0 | Sample 1.0.0, Homograph 1.0.0 |

On SQL Server, the pilot's SchemaTools `8.1.1-alpha.0.52` raises error `51129`
when `ddl provision` recognizes a legacy v1 `dms.DocumentCache.DocumentJson`
column. Its drop-and-recreate guidance applies to fresh provisioning. For a
populated 8.1.0 deployment, stop writers and run the offline utility's
`dry-run` over the CMS and every selected primary before considering fresh
provisioning. **Pending qualification:** whether the final SchemaTools behaves
the same way.

Match your package to its published checksum and release inventory.
**Pending qualification:** the package name and its SHA-256, which the 8.1.1
release notes publish with the qualification record. The published directory
contains `package-inventory.json` for the utility and CMS providers,
`ReleaseData/Cms/inventory.json` for the CMS release and
`ReleaseData/Dms/references.json` for the API, SchemaTools, database engines
and schema packages.

| Selected database | Expected work |
| --- | --- |
| CMS, either provider | Apply the pending journaled scripts on the existing CMS database and verify its target journal and catalog. Registrations, assignments and connection settings are preserved. |
| PostgreSQL DMS | On PostgreSQL 18+ with UTF-8, verify the schema and the existing `jsonb` cache. Migrate pending indexes and insert only missing Ed-Fi `SchoolYearType` resources for `2038`–`2050` in the same local transaction. The cache retains its data and physical shape. |
| SQL Server DMS, native JSON (`v2`) | On SQL Server 2025 or later, inspect each original `nvarchar(max)` cache row for a valid object, unique property names and a value-preserving native JSON round trip. Apply converts a pending cache in place and verifies IDs, JSON values, ETag bytes, the trusted object check and physical marker. The same transaction applies pending index changes and inserts only missing Ed-Fi `SchoolYearType` resources for `2038`–`2050`. An already-native cache needs only catalog inspection, including when indexes or school years are pending. |

**Pending qualification:** how the final package installs the 8.1.1 stamp
triggers ([DMS-1723](https://edfi.atlassian.net/browse/DMS-1723)) on each
engine, and what `dry-run` and `apply` report for them. A database provisioned
for 8.1.0 keeps its per-statement stamp triggers until the shipped trigger
definitions are installed, and startup validation does not report the
difference.

Both engines keep the original physical datastore and its Change Query
history. The utility checks the cache, indexes and required school years
independently of the logical schema hash. On either engine a complete 8.1.0
index set is pending. With the pilot package, apply drops the 44 obsolete
indexes and creates 47 target indexes for the 5.2 set, or drops 63 and creates
66 for 6.1 (**Pending qualification** for the final package). It verifies every
target definition and the absence of the obsolete indexes before commit.
Unrelated operator indexes carry forward.

#### Deployments this package does not cover

**Pending qualification:** which deployments the final package covers. This
section describes the checks of the current utility.

Three kinds of finding can stop an in-place upgrade. Only the first and the
third mean that the package does not cover a deployment. A recoverable
preflight error does not.

**1. Eligibility failures that the utility reports.** For a DMS primary,
`dry-run` prints `<label> [Blocked]` followed by one of the messages below.

Before treating a schema-identity message (the first five rows) as out of
scope, check the selection:
- confirm that the primary's connection string selects the intended database;
- confirm that its `schemaSet` names the set that database was provisioned with
  ([Match the release and prepare the selection](#match-the-release-and-prepare-the-selection)).

A valid inventory key can still name the wrong set. The fingerprint check
compares the stored schema hash, schema format, resource-key count and seed
hash with the named set. If the database or the `schemaSet` was wrong, correct
the settings and run `dry-run` again. A message that remains with the right
selection means the package does not cover the primary.

| Message | Meaning | What to do |
| --- | --- | --- |
| `The configured DMS schema set is absent from the release inventory.` | The settings name a schema set that is not in the packaged `ReleaseData/Dms/inventory.json`. | Check the selection. If the primary holds a listed set, name it and run `dry-run` again. Otherwise the package does not cover it. |
| `The dms.EffectiveSchema fingerprint differs from the approved schema set.` | The stored hash, schema format, resource-key count or seed hash differs from the named set. | Check the selection. If it was right, the package does not cover the primary, for example one provisioned with a custom extension. |
| `The dms.SchemaComponent rows differ from the approved schema set.` | The primary's recorded projects differ from the named set. | Check the selection. If it was right, the package does not cover the primary. |
| `No migration is qualified for this source schema hash.` | The primary's schema hash has no qualified migration in this package. | Check the selection. If it was right, the package does not cover the primary. |
| `dms.EffectiveSchema must contain exactly the singleton with ID 1.` | The schema fingerprint is missing or malformed, so the package cannot identify the database. | Check the selection. If it was right, the package does not cover the primary. |
| `A DMS primary requires PostgreSQL 18 or later.` or `A PostgreSQL DMS primary requires UTF8 database encoding.` | The server or database is below the DMS floor, which 8.1.0 already required. | Follow [Database versions](OPERATIONS.md#database-versions), then run `dry-run` again. |
| `The native DocumentCache release requires SQL Server 2025 (major version 17) or later.` | The SQL Server engine is older than SQL Server 2025. | **Pending:** no supported path to move an 8.1.0 database to SQL Server 2025 is documented here. Until one is, the deployment stays on 8.1.0. |

**2. Recoverable preflight errors.** These do not make a deployment
unsupported:
- connection and permission errors, including
  `Unable to read the required DMS schema information.`;
- a per-tenant datastore-name collision;
- a conflicting claim;
- an incompatible cache row;
- a partial or conflicting index set.

Resolve the cause while the deployment stays offline, as
[Production outage](#production-outage) step 4 and
[CMS upgrade permissions](#cms-upgrade-permissions) describe, then repeat
`dry-run`. An `apply` that stops part way follows
[Interrupted apply or unknown commit outcome](#interrupted-apply-or-unknown-commit-outcome).

**3. Extension-table layouts that the [extension-table check](#extension-table-check)
finds.** The utility cannot report these. The effective schema hash and the
utility's checks do not cover extension tables, so `dry-run` can report
`[Pending]` or `[Target]` for a primary whose extension tables 8.1.1 cannot
use. Release 8.1.1 changes two extension mappings
([DMS-1726](https://edfi.atlassian.net/browse/DMS-1726);
[extension tables](RELATIONAL-BACKEND.md#extension-tables-for-inlined-objects-and-required-extension-members-811)).

**When the package does not cover a deployment.** The documented alternative
to an in-place upgrade is a fresh database:
- provision it from the 8.1.1 DDL for the exact schema set, or restore a
  template rebuilt for 8.1.1 and verified against that DDL;
- then carry the data forward into it
  ([extension tables](RELATIONAL-BACKEND.md#extension-tables-for-inlined-objects-and-required-extension-members-811);
  [reprovisioning](RELATIONAL-BACKEND.md#reprovisioning-and-legacy-data-carry-forward)).

The carry-forward route documented there is for PostgreSQL legacy dumps.
**Pending:** whether that route applies to an 8.1.0 database that this package
does not cover, and a carry-forward route for SQL Server. Until a route is
confirmed for a deployment, it stays on 8.1.0.

#### Extension-table check

Run this check on every selected primary during
[Production outage](#production-outage) step 4, and in the rehearsal, before
`apply`. It is read-only.

**Pending qualification:** these queries have not yet been run against an
8.1.0 database on either engine.

1. **Emit both layouts.** Run `ddl emit` for the primary's engine with its
   exact core and extension `ApiSchema.json` files, core first and one `-s` per
   file. Run it once with the SchemaTools build that provisioned the database
   and once with the 8.1.1 build, into separate directories:

   ```sh
   # With the SchemaTools build that provisioned the database (8.1.0):
   api-schema-tools ddl emit -s "<core>/ApiSchema.json" -s "<extension>/ApiSchema.json" \
     -o "./ddl-before" -d pgsql

   # With the 8.1.1 SchemaTools build:
   api-schema-tools ddl emit -s "<core>/ApiSchema.json" -s "<extension>/ApiSchema.json" \
     -o "./ddl-8.1.1" -d pgsql
   ```

   Use `-d mssql` for SQL Server.

2. **Compare the extension tables in the two outputs.** Take every schema,
   table and column name exactly as written in the DDL. Do not search for name
   patterns: dialect identifier shortening (63 characters on PostgreSQL, 128 on
   SQL Server) can replace the end of a name, including a `_Present` suffix.
   Record:
   - tables in one output and not the other;
   - for each table in both, columns in one output and not the other;
   - columns whose type, nullability or generated expression differs.

   A presence flag in the older output is a column that gates a computed alias
   (`CASE WHEN <flag> IS NULL THEN NULL ELSE … END`) and has a check constraint
   `CHECK (<flag> IS NULL OR <flag> = true)` (`= 1` on SQL Server). The
   constraint's name can be shortened too, so identify it by its expression.

3. **Verify the connection and metadata visibility.** Run these on the primary
   with the account used for the check:

   ```sql
   -- PostgreSQL: must name the selected database, and can_see_all must be true.
   SELECT current_database() AS database_name, current_user AS role_name,
          (pg_catalog.pg_get_userbyid(d.datdba) = current_user
           OR (SELECT r.rolsuper FROM pg_catalog.pg_roles AS r
               WHERE r.rolname = current_user)) AS can_see_all
   FROM pg_catalog.pg_database AS d
   WHERE d.datname = current_database();

   -- PostgreSQL positive control: must return 1.
   SELECT count(*) FROM pg_catalog.pg_class AS c
   JOIN pg_catalog.pg_namespace AS n ON n.oid = c.relnamespace
   WHERE n.nspname = 'dms' AND c.relname = 'Document';

   -- SQL Server: must name the selected server and database. database_user
   -- must be dbo, or can_view_definition must be 1.
   SELECT @@SERVERNAME AS server_name, DB_NAME() AS database_name,
          USER_NAME() AS database_user,
          HAS_PERMS_BY_NAME(DB_NAME(), N'DATABASE', N'VIEW DEFINITION')
            AS can_view_definition;

   -- SQL Server positive control: must return 1.
   SELECT COUNT(*) FROM sys.tables AS t
   JOIN sys.schemas AS s ON s.schema_id = t.schema_id
   WHERE s.name = N'dms' AND t.name = N'Document';
   ```

4. **Read each extension table from the catalog by its exact names.** For
   every extension table named in either output:

   ```sql
   -- PostgreSQL: every column, in order. No rows means the table is absent.
   SELECT a.attname AS column_name, a.attnotnull AS not_null,
          pg_catalog.format_type(a.atttypid, a.atttypmod) AS data_type,
          a.attgenerated AS generated
   FROM pg_catalog.pg_attribute AS a
   JOIN pg_catalog.pg_class AS c ON c.oid = a.attrelid
   JOIN pg_catalog.pg_namespace AS n ON n.oid = c.relnamespace
   WHERE n.nspname = '<schema>' AND c.relname = '<table>'
     AND a.attnum > 0 AND NOT a.attisdropped
   ORDER BY a.attnum;

   -- PostgreSQL: NULL count of a column whose nullability changes.
   SELECT count(*) FROM "<schema>"."<table>" WHERE "<column>" IS NULL;

   -- SQL Server: every column, in order. No rows means the table is absent.
   SELECT c.name AS column_name, c.is_nullable, c.is_computed,
          TYPE_NAME(c.user_type_id) AS data_type
   FROM sys.columns AS c
   JOIN sys.tables AS t ON t.object_id = c.object_id
   JOIN sys.schemas AS s ON s.schema_id = t.schema_id
   WHERE s.name = N'<schema>' AND t.name = N'<table>'
   ORDER BY c.column_id;

   -- SQL Server: NULL count of a column whose nullability changes.
   SELECT COUNT_BIG(*) FROM [<schema>].[<table>] WHERE [<column>] IS NULL;
   ```

   "No rows" means a table is absent only after step 3 passed. Do not use
   `OBJECT_ID` for this: it returns `NULL` both for a missing object and for one
   that the account cannot see.

**The check is incomplete, and `apply` does not run, if:**
- any query fails;
- step 3 names another database, the account fails the visibility test, or the
  positive control does not return 1;
- a table's catalog columns match neither output.

Resolve the cause and run the check again.

**Classify each difference that the catalog confirms:**

- **Nullability only.** The column is `NULL` in the older output and `NOT NULL`
  in the 8.1.1 output, and otherwise unchanged. On its own, this does not make
  the deployment ineligible. Record the column and its NULL count. 8.1.1 reads
  and writes the column, but the database does not enforce the constraint until
  it is reprovisioned. The bundled Sample extension has this kind of difference
  in its `OnBusRoute` columns. **Pending qualification:** whether the final
  package applies these constraints or leaves the columns nullable.
- **A removed presence flag, or any other removed column.** The primary has a
  column from the older output that the 8.1.1 output lacks. The deployment is
  not eligible for the in-place path. Do not run 8.1.1 against the database.
- **An incompatible table layout.** The 8.1.1 output has an extension table or
  column that the primary lacks, or a type or expression differs, and the
  package does not apply the change. The deployment is not eligible for the
  in-place path.

The check passes when it is complete, it confirms neither of the last two kinds,
and every nullability-only difference is recorded with its NULL count. Save the
results with the preflight output.

### Ed-Fi school years (2038–2050)

The utility applies an **insert-only** rule for Ed-Fi `SchoolYearType` across
the inclusive range **`2038` through `2050`** on both PostgreSQL and SQL Server:

- **Preserved data.** Every existing `edfi.SchoolYearType` row retains its
  original `DocumentId`, `DocumentUuid`, description, `CurrentSchoolYear` flag,
  change version and timestamps (for example, a customized or current `2041`
  row). Gaps through `2037`, years outside `2038`–`2050`, and any separate
  extension `SchoolYearType` resources (such as `homograph.SchoolYearType`) are
  left untouched.
- **Expected defaults for newly created years.** For each missing year in
  `2038`–`2050`, apply inserts a normal `dms.Document` (fresh resource UUID,
  the live `Ed-Fi` `SchoolYearType` `ResourceKeyId`, and
  `CreatedByOwnershipTokenId = NULL`) and its `edfi.SchoolYearType` row with
  `SchoolYearDescription = "<year-1>-<year>"` (for example `2037-2038` through
  `2049-2050`) and `CurrentSchoolYear = false`. The database allocates change
  versions, stamps `ContentVersion`, `ContentCreatedAt` and
  `ContentLastModifiedAt`, and enqueues `dms.DocumentProjectionWork` according
  to `dms.DocumentCacheState`.
- **Prerequisites.** When any year in `2038`–`2050` is missing, both `dry-run`
  and `apply` verify `dms.ResourceKey`, the required tables and sequence, the
  enabled stamp and projection-enqueue triggers, and the `dms.DocumentCacheState`
  singleton (`StateId = 1` with lifecycle `Disabled`, `Resetting`, `Rebuilding`
  or `Tracking`). A primary that already contains all 13 years reports no seed
  work.

If a primary already has target indexes and cache (for example, a fresh target
primary or one whose catalog was migrated earlier) and only needs school years,
`dry-run` reports that primary as `[Pending]` with the exact missing years:

```text
CMS [Target] The CMS journal, DataStore name key, managed table and snapshot tables match the target.
District PostgreSQL [Pending] The DMS schema identity and PostgreSQL jsonb cache match the target. All target indexes are present and obsolete indexes are absent. Missing Ed-Fi school years (2038-2050): 2038, 2039, 2040, 2042, 2043, 2044, 2045, 2046, 2047, 2048, 2049, 2050.
```

Running `apply` inserts only those missing years without repeating index DDL or
scanning the document cache. Verify the result by running a final `dry-run` and
confirming `[Target]` with `Missing Ed-Fi school years (2038-2050): none.` for
every primary, and optionally inspecting `edfi.SchoolYearType`, `dms.Document`
and (when the cache lifecycle is active) `dms.DocumentProjectionWork` before
restarting services. A second `apply` is a no-op that leaves all `DocumentId`s,
`ContentVersion`s and projection work intact.

Install the .NET 10 and ASP.NET Core 10 runtimes on the utility host. In a
private shell, set `UPGRADE_PACKAGE` to the published directory and copy its
secret-free `settings.example.json` file.

```sh
UPGRADE_DLL="$UPGRADE_PACKAGE/EdFi.DmsConfigurationService.Upgrade811.dll"
SETTINGS="$PWD/upgrade811-settings.json"
cp "$UPGRADE_PACKAGE/settings.example.json" "$SETTINGS"
```

Edit `cms` and the ordered `primaries` list. Give each database a distinct
operator-readable label and a provider of `postgresql` or `mssql`. Set each
primary's `schemaSet` to its exact core and extension combination in the
inventory. The example shows the 5.2 set on PostgreSQL and the 6.1 set on SQL Server.
Either provider supports both sets. Supply the named environment
variables through your secret store or private shell. Each value is a direct
provider connection string specifying the server and existing writable
database. Include every primary served by the deployment you will restart.

For a **PostgreSQL CMS and each PostgreSQL primary**, include
`Options=-c quote_all_identifiers=off` in the upgrade utility's Npgsql
connection string. With `quote_all_identifiers=on`, PostgreSQL adds quotes
when it renders catalog definitions. Preflight reports the affected database
and blocks the upgrade before comparing those definitions. The following
example omits credentials.

| Upgrade connection variable | Example value |
| --- | --- |
| `UPGRADE811_CMS_CONNECTION` | `Host=db.example.org;Database=cms;Options=-c quote_all_identifiers=off` |
| `UPGRADE811_DISTRICT_PG_CONNECTION` | `Host=db.example.org;Database=district;Options=-c quote_all_identifiers=off` |

Use these connection strings for both `dry-run` and `apply`. The option
takes effect each time the utility opens a connection, including the new
connections it opens during apply. It applies only to those upgrade sessions.

For **each SQL Server primary pending native conversion**, both `dry-run`
and `apply` must connect as effective database principal **`dbo`**. Verify on
that connection with `SELECT DB_NAME(), USER_NAME();`. The pinned guard uses
this identity to prove the v2 marker is absent. With the example settings,
a non-`dbo` catalog reader with `VIEW DEFINITION` receives the following blocker.

```text
District SQL Server [Blocked] The absence of dms.MssqlPhysicalSchema cannot be verified. Connect as effective database principal dbo.
```

Use the label to correct that primary's connection, then rerun the whole
selection. A blocked preflight prevents writes to the CMS and every primary.

### CMS upgrade permissions

Use the same CMS login for `dry-run` and `apply`. Both commands check the
effective permissions for all pending scripts before any database changes.
The login needs access to the writable CMS database, visibility of the
affected catalog definitions and `SELECT` on `dmscs.DataStore` and the script
journal. On PostgreSQL include `USAGE` on `public` and `dmscs`. A CMS at
`[Target]` needs only inspection access. A script that committed without
its journal entry is still pending and runs again on apply.

While **any CMS script is pending**, check database discovery and journal
access for the selected provider.

- **PostgreSQL** — The login must authenticate and `CONNECT` to the
  `postgres` maintenance database and see the existing CMS destination in
  `pg_database` there. On the CMS database grant `INSERT` on `scriptname`
  and `applied` in `public."dmscs_SchemaVersions"` and either `USAGE` or
  `UPDATE` on the sequence for `schemaversionsid`.
- **SQL Server** — The deployer looks for the existing CMS database in
  `master.sys.sysdatabases`. Only a `SqlException` while opening `master`
  allows the same `sys.sysdatabases` lookup on the destination connection.
  A failed query or missing row on an open `master` connection blocks the
  upgrade. Grant `INSERT` on `dbo.dmscs_SchemaVersions` in the CMS database.

The following table lists additional rights by pending script. Application
tables and the SQL Server helper are in the `dmscs` schema.

| Script | PostgreSQL | SQL Server |
| --- | --- | --- |
| 0039 name key | Database `TEMP` and effective ownership of `DataStore`, including replay. The script always issues `ALTER TABLE` and builds a temporary comparison table. | To create the missing helper and column, grant database `CREATE FUNCTION`, schema `ALTER` and `ALTER` on `DataStore`. Replay reuses the approved `DataStoreNameComparisonKey` function and column without `CREATE FUNCTION`. |
| 0039 projection claim | Grant the claim rights below and `INSERT` on `ResourceClaim(ResourceName, ClaimName)`. | Grant the claim rights below and table-level `INSERT` on `ResourceClaim`. The CMS database must support `OPENJSON`. |
| 0040 datastore uniqueness | Database `TEMP` and eligibility for `ACCESS EXCLUSIVE` on `DataStore` on every run. Only replacing the legacy constraint requires effective ownership. | Replacing the legacy key requires database-wide `VIEW DEFINITION` to check incoming foreign keys and effective `ALTER` on `DataStore`. Replay with the canonical key keeps it in place. |
| 0041 managed table | Schema `CREATE` and both parent references below. Replay creates a comparison table and requires `ACCESS EXCLUSIVE` on the existing `DataStoreManage`. | Database `CREATE TABLE`, schema `ALTER` and both parent references, including replay. Replay also reads all columns of `DataStoreManage` for its row count. |
| 0042 snapshots | Schema `CREATE` on every run. Creation needs both parent references. Replay requires effective ownership of `EducationOrganizationSnapshotTarget` and `EducationOrganizationSnapshot`. | Creation needs database `CREATE TABLE`, schema `ALTER`, both parent references and schema `REFERENCES` for the foreign key to the new `EducationOrganizationSnapshotTarget`. Replay with both validated tables skips creation and these grants. |

- **Claim rights** — On both engines, allow `SELECT` on
  `ResourceClaim(Id, ClaimName)` and `ClaimsHierarchy(Id, Hierarchy)` and
  `UPDATE` on `ClaimsHierarchy(Hierarchy, LastModifiedDate, LastModifiedAt, ModifiedBy)`.
  The pending script needs its grants even if the claim already exists.
- **Parent references** — Grant `REFERENCES` on `Tenant(Id)` and
  `DataStore(Id)` whenever the script creates these foreign keys. SQL Server
  also needs visibility of definitions in `dmscs` to verify available names.
- **PostgreSQL locks** — Any one effective table-level privilege qualifies
  for `ACCESS EXCLUSIVE` here. Use `UPDATE`, `DELETE`, `TRUNCATE` or, on
  PostgreSQL 17 and later, `MAINTAIN`. Inherited privileges count.
  Column grants alone are insufficient. Preflight checks permissions
  without taking the exclusive locks.

## Production outage

The rehearsal follows these same steps on test copies. For production use, run
them only after the same package and builds passed the
[rehearsal](#rehearse-in-your-test-environment-first).

1. **Plan.** Inventory the CMS and selected primaries by physical database,
   provider, Data Standard and extensions. Match them to the settings. Record
   the current service builds, cache targets and any established CDC bindings.
   Plan how snapshots and replicas will be kept consistent. Run one upgrade
   at a time.
2. **Stop every writer.** Close client traffic. Stop the Configuration
   Service, every Ed-Fi API instance, projectors, background job workers,
   publication and any other process that writes to these databases. Wait for
   in-flight work to finish and record the paused feeds' committed offsets.
   Keep the database engines available.
3. **Back up.** After writers stop and before the first `dry-run`, take a
   mutually consistent backup set of the CMS database and every selected
   primary. Check that each backup can be restored by restoring it to a scratch
   server. On PostgreSQL, `pg_restore --list` reads only the archive's table of
   contents, so it does not show that the archive restores. On SQL Server,
   `RESTORE VERIFYONLY ... WITH CHECKSUM` can additionally check a backup that
   was created with backup checksums (`BACKUP ... WITH CHECKSUM` or the
   instance's `backup checksum default`). Keep the set until the upgraded
   deployment is accepted. The operator owns backups, restores, snapshots and
   replicas.
4. **Preflight.** Run the read-only preflight over the whole selection.

   ```sh
   dotnet "$UPGRADE_DLL" dry-run --settings "$SETTINGS"
   ```

   Require exit zero and a `[Pending]` or `[Target]` line for each database.
   Then run the [extension-table check](#extension-table-check) on every
   selected primary, and require it to be complete and to pass for each one
   before `apply`. `dry-run` can report `[Pending]` or `[Target]` for a primary
   whose extension-table layout 8.1.1 cannot use, because the utility does not
   inspect extension tables.
   When preflight and the check pass, save their output and record the pre-upgrade
   observations listed in rehearsal step 2 for the CMS and every selected
   primary. Keep them private. The restore path compares against both.
   A nonzero exit or a `[Blocked]` line requires attention. For example,
   resolve a per-tenant datastore-name collision using the reported CMS IDs,
   investigate a conflicting claim using its `dmscs.ResourceClaim.Id`, or
   address an incompatible cache row using the primary label and `DocumentId`.
   For a partial release index set, conflicting name or dependency on an obsolete
   index, inspect the reported object against the shipped definitions. Resolve the
   conflict with the database owner while the deployment remains offline.
   A blocker on the last primary prevents writes to the CMS and earlier
   primaries. Resolve the cause and repeat this step with the same selection.
   If resolving a blocker changes any selected database, the backup set no
   longer matches it. Take and check a fresh mutually consistent backup set of
   the whole selection as in step 3, then repeat this step before applying.
5. **Apply.** With the deployment still offline, run apply.

   ```sh
   dotnet "$UPGRADE_DLL" apply --settings "$SETTINGS"
   ```

   Apply repeats preflight on every database. Once all pass, it runs pending
   CMS work first, then upgrades pending primaries in settings order. It
   rechecks each primary inside its own transaction and applies its pending
   index, cache and school-year work together. Each completed database reports
   `[Target]`. On a nonzero exit, keep the deployment offline and follow
   [Interrupted apply or unknown commit outcome](#interrupted-apply-or-unknown-commit-outcome).
6. **Final dry-run.** Require exit zero and **`[Target]` for every database**.

   ```sh
   dotnet "$UPGRADE_DLL" dry-run --settings "$SETTINGS"
   ```

7. **Verify with everything still stopped.** Do not start any service yet.
   Run the [catalog checks](#catalog-checks) on every selected primary and
   require no difference. A matching effective schema hash does not show that
   the generated DDL, such as the stamp triggers, matches the release.
   **Pending qualification:** how the final package installs the stamp
   triggers.

### Rollback decision

Client traffic, the Configuration Service, every Ed-Fi API instance and every
background writer have stayed stopped since the backup. The only writes since
then are the upgrade utility's own, from `apply`. Restoring the whole backup
set reverses them. Decide now: take the [continue path](#continue-path) or the
[restore path](#restore-path).

Once the 8.1.1 services start, restoring the backup set discards everything
they write. After that, a restore means accepting that loss.

### Restore path

1. With everything still stopped, restore the **whole backup set**: the CMS
   database and every selected primary, never a subset.
2. Confirm the restored databases against the pre-upgrade observations saved
   in step 4. As a consistency check, run a read-only `dry-run` with the same
   settings file. It should report the same results as the saved preflight.
3. Choose explicitly, with the deployment still offline:
   - **Retry while offline.** Return to step 4 of the
     [production outage](#production-outage) and continue from there. The same
     backup set and observations apply unless you change a selected database
     first. In that case, take a fresh backup set as step 4 describes.
   - **Return to 8.1.0.** Start the 8.1.0 Configuration Service, Ed-Fi API and
     background services, check readiness, then continue with the steps below.
4. Before reopening client traffic, check the
   [snapshots and read replicas](#snapshots-and-read-replicas-before-traffic)
   of the restored primaries.
5. Return client traffic.
6. Keep CDC publication paused until feed continuity with the restored
   databases is confirmed. Redirecting an established feed to a restored
   database is a separate CDC operation.

### Continue path

1. Start the 8.1.1 Configuration Service, Ed-Fi API and background services on
   the upgraded databases.
2. Check service readiness.
3. Before reopening client traffic, check the
   [snapshots and read replicas](#snapshots-and-read-replicas-before-traffic)
   of the upgraded primaries.
4. Return client traffic.
5. Keep CDC publication paused until feed continuity is verified. See
   [CDC publication](#cdc-publication).

From the moment these services start, a restore discards what they have written.

### Snapshots and read replicas before traffic

A registered snapshot serves eligible reads that explicitly send
`Use-Snapshot: true`. A registered read replica automatically serves eligible
reads that do not request a snapshot. Neither falls back to the primary.
[Routing rules](SNAPSHOTS-AND-READ-REPLICAS.md#what-each-derivative-does)
On either path, before reopening traffic, check each derivative of an upgraded
or restored primary. Verify that each snapshot is suitable for its intended
point-in-time reads and that each read replica is synchronized with the
correct primary, or remove its registration.
[Removing a derivative](SNAPSHOTS-AND-READ-REPLICAS.md#registering-replacing-and-removing-a-derivative)
A registration change reaches a running Ed-Fi API only at its next
configuration reload. If you change one after the API has started, wait for
that reload or restart the API before reopening traffic.
[When a change takes effect](SNAPSHOTS-AND-READ-REPLICAS.md#when-a-change-takes-effect)

### CDC publication

**Pending qualification:** the final worker and its native JSON capability, and
when an established SQL Server feed can resume publication
([DMS-1764](https://edfi.atlassian.net/browse/DMS-1764)). The text below
describes the interim pilot.

For a native SQL Server release, both verbs report confirmed absence,
established capture or uncertain capture status per primary, along with the
pinned worker image and capability. The pilot worker reports
`mssqlNativeDocumentCache=false`. Established capture or incomplete visibility
requires a publication hold. A database can reach `[Target]` while that hold
remains in force. A separate `[Blocked]` result means the database upgrade
itself cannot proceed.

To release the hold on a SQL Server primary moving to native JSON, verify the
exact worker, SQL Server JDBC driver and native JSON converter are qualified.
Confirm the original capture instances and jobs are intact, the retained
LSN range covers committed connector offsets, and schema history is available.
Verify both snapshot and
live events carry the expected `STRING` payload for `DocumentJson`. Resolve
uncertain capture status before releasing the hold. Operators manage
connectors and capture. Redirecting an established feed to a restored
replacement is a separate CDC operation. [Native worker qualification](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/blob/583a09b9c93ef353fff0f342e9323c2845bbe5b8/docs/CDC-QUALIFICATION.md#preparing-the-native-sql-server-worker-cutover) · [Established feed validation](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/blob/583a09b9c93ef353fff0f342e9323c2845bbe5b8/reference/cdc-documentation/operations-runbook.md#established-validation)

### Interrupted apply or unknown commit outcome

Keep services, writers and publication stopped. On a reported apply failure,
read the list of databases completed in that invocation, the `[Stopped]`
database and the later pending databases. If the connection is lost while
committing, the stopped database's commit outcome can be unknown.

1. Run `dry-run` with the **same complete settings file**. For example, if
   SQL Server committed the first primary but the client lost its acknowledgement,
   the new dry-run shows the CMS and that primary at `[Target]` and the
   untouched next primary at `[Pending]`. An interruption before commit
   rolls back all index changes on that primary, together with any cache
   conversion and newly inserted school-year documents, rows and projection
   work. It appears as `[Pending]` on the next dry-run with its original missing
   years. A CMS interrupted at a supported journal boundary reports its
   remaining scripts.
2. If every database passes, retry `apply` over the whole selection, then
   repeat the target-only dry-run before restart. Resolve any blockers while
   the deployment remains offline.
3. If recovery requires a restore, follow the [restore path](#restore-path):
   restore the **entire mutually consistent pre-upgrade backup set**, confirm
   it, then choose between retrying while offline and returning to 8.1.0.
   Either way, snapshots, replicas and CDC continuity are handled before
   traffic and publication resume.

## Catalog checks

`dry-run` verifies the shipped indexes, the cache and the school years. It
does not compare trigger or function definitions, and a matching effective
schema hash does not show that the generated DDL matches the release. These
read-only checks compare each upgraded primary with a reference database
that the release's SchemaTools provisioned fresh for the same schema set:

- **Indexes.** Every index in the reference must exist on the primary with the
  same definition and be usable. The definition covers key order and
  direction, included columns, uniqueness and filter. Usable means valid,
  ready and live on PostgreSQL, and neither disabled nor hypothetical on SQL
  Server.
- **Obsolete indexes.** No index named as obsolete in the package's index
  inventory may remain.
- **Triggers.** Every non-internal trigger in the reference must exist on the
  primary with the same definition and enabled state.
- **PostgreSQL functions.** Every function in the reference's schemas,
  including the trigger functions that hold the stamp logic, must exist with
  the same definition. On PostgreSQL, a stale stamp trigger differs only in its
  function.

Unrelated operator indexes are left out of the comparison.

**Pending qualification:** the SchemaTools build and ApiSchema packages for the
reference, and the obsolete index names in the final package. The interim
pilot package lists them in `ReleaseData/Dms/references.json` and
`ReleaseData/Dms/Indexes/`.

### Prepare a reference database

Before the outage, provision one empty reference database for each engine
and schema set in the selection. Use the release's SchemaTools and the same
engine version as the primaries. Set `schemas` to the `ApiSchema.json` files
of the core and extension packages for the schema set, core first.

```sh
tool=(dotnet "$SCHEMA_TOOLS_DLL")
inputs=()
for schema in "${schemas[@]}"; do inputs+=(-s "$schema"); done
"${tool[@]}" ddl provision "${inputs[@]}" -d pgsql -c "$REFERENCE_CONNECTION" --create-database
```

Use `-d mssql` for SQL Server. The command writes only to the reference
database. Keep it unused until the upgraded deployment is accepted, then drop
it. Collect the reference catalog once, as described below. The comparison
script refuses a reference with an unusable index, a disabled trigger or an
obsolete index.

### Run the checks

Run the query for the engine against the reference and against each upgraded
primary, connected to that database. Each command must exit with status `0`.
A nonzero exit means the catalog was not collected: fix the cause and collect
it again. Each output line describes one object as
`kind|schema.table|name|definition|state`. Function lines read
`function|schema|name(arguments)|sha256=<digest>`, and SQL Server trigger
definitions also appear as a SHA-256 digest of the text.

**PostgreSQL.** Save this query as `catalog-checks.pgsql.sql`. It changes only
session settings, so that both databases render definitions the same way.

```sql
SET search_path = pg_catalog;
SET quote_all_identifiers = off;
WITH dms_schema AS (
    SELECT oid, nspname FROM pg_namespace
    WHERE nspname NOT IN ('information_schema', 'public') AND nspname NOT LIKE 'pg\_%'
)
SELECT concat_ws('|', 'index', s.nspname || '.' || t.relname, i.relname,
       pg_get_indexdef(x.indexrelid),
       CASE WHEN x.indisvalid AND x.indisready AND x.indislive THEN 'usable'
            ELSE format('valid=%s ready=%s live=%s', x.indisvalid, x.indisready, x.indislive) END)
FROM pg_index x
JOIN pg_class i ON i.oid = x.indexrelid
JOIN pg_class t ON t.oid = x.indrelid
JOIN dms_schema s ON s.oid = t.relnamespace
UNION ALL
SELECT concat_ws('|', 'trigger', s.nspname || '.' || t.relname, g.tgname,
       pg_get_triggerdef(g.oid),
       CASE g.tgenabled WHEN 'O' THEN 'enabled' WHEN 'D' THEN 'disabled'
                        WHEN 'R' THEN 'replica only' ELSE 'always' END)
FROM pg_trigger g
JOIN pg_class t ON t.oid = g.tgrelid
JOIN dms_schema s ON s.oid = t.relnamespace
WHERE NOT g.tgisinternal
UNION ALL
SELECT concat_ws('|', 'function', s.nspname,
       p.proname || '(' || pg_get_function_identity_arguments(p.oid) || ')',
       'sha256=' || encode(sha256(convert_to(replace(pg_get_functiondef(p.oid), E'\r', ''), 'UTF8')), 'hex'))
FROM pg_proc p
JOIN dms_schema s ON s.oid = p.pronamespace
WHERE p.prokind IN ('f', 'p')
  AND NOT EXISTS (SELECT 1 FROM pg_depend d
                  WHERE d.classid = 'pg_proc'::regclass AND d.objid = p.oid AND d.deptype = 'e')
ORDER BY 1;
```

Run it with `psql` and a libpq connection string for each database. With
`ON_ERROR_STOP=1`, `psql` stops at the first error and exits with status `3`.

```sh
psql "$REFERENCE_PSQL" -X -A -t -q -v ON_ERROR_STOP=1 -f catalog-checks.pgsql.sql -o reference.raw
psql "$PRIMARY_PSQL" -X -A -t -q -v ON_ERROR_STOP=1 -f catalog-checks.pgsql.sql -o primary.raw
```

**SQL Server.** Save this query as `catalog-checks.mssql.sql`. The login needs
`VIEW DEFINITION` on the database. Without it, the login can still see the
triggers, but not their text. Such a trigger is reported as
`definition unreadable`, and the comparison treats the catalog as not
collected.

```sql
SET NOCOUNT ON;
SELECT CONCAT_WS('|', 'index', s.name + '.' + t.name, i.name,
       CONCAT(i.type_desc,
              CASE WHEN i.is_primary_key = 1 THEN ' PRIMARY KEY'
                   WHEN i.is_unique_constraint = 1 THEN ' UNIQUE CONSTRAINT'
                   WHEN i.is_unique = 1 THEN ' UNIQUE' ELSE '' END,
              ' (', k.keys, ')',
              CASE WHEN inc.includes IS NULL THEN '' ELSE ' INCLUDE (' + inc.includes + ')' END,
              CASE WHEN i.has_filter = 1 THEN ' WHERE ' + i.filter_definition ELSE '' END),
       CASE WHEN i.is_disabled = 1 THEN 'disabled'
            WHEN i.is_hypothetical = 1 THEN 'hypothetical' ELSE 'usable' END)
       COLLATE Latin1_General_100_BIN2
FROM sys.indexes i
JOIN sys.tables t ON t.object_id = i.object_id
JOIN sys.schemas s ON s.schema_id = t.schema_id
OUTER APPLY (
    SELECT STRING_AGG(CONVERT(nvarchar(max), QUOTENAME(c.name))
                      + CASE WHEN ic.is_descending_key = 1 THEN ' DESC' ELSE '' END, ', ')
           WITHIN GROUP (ORDER BY ic.key_ordinal) AS keys
    FROM sys.index_columns ic
    JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
    WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0
) k
OUTER APPLY (
    SELECT STRING_AGG(CONVERT(nvarchar(max), QUOTENAME(c.name)), ', ')
           WITHIN GROUP (ORDER BY c.name COLLATE Latin1_General_100_BIN2) AS includes
    FROM sys.index_columns ic
    JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
    WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 1
) inc
WHERE i.type > 0 AND t.is_ms_shipped = 0
UNION ALL
SELECT CONCAT_WS('|', 'trigger', s.name + '.' + t.name, g.name,
       CONCAT(CASE WHEN g.is_instead_of_trigger = 1 THEN 'INSTEAD OF ' ELSE 'AFTER ' END, ev.events,
              CASE WHEN m.definition IS NULL THEN ' definition unreadable'
                   ELSE ' sha256=' + CONVERT(varchar(64),
                        HASHBYTES('SHA2_256', REPLACE(m.definition, NCHAR(13), N'')), 2) END),
       CASE WHEN g.is_disabled = 1 THEN 'disabled' ELSE 'enabled' END)
       COLLATE Latin1_General_100_BIN2
FROM sys.triggers g
JOIN sys.tables t ON t.object_id = g.parent_id
JOIN sys.schemas s ON s.schema_id = t.schema_id
LEFT JOIN sys.sql_modules m ON m.object_id = g.object_id
OUTER APPLY (
    SELECT STRING_AGG(e.type_desc, ',') WITHIN GROUP (ORDER BY e.type_desc) AS events
    FROM sys.trigger_events e WHERE e.object_id = g.object_id
) ev
WHERE g.parent_class = 1 AND g.is_ms_shipped = 0
ORDER BY 1;
```

Run it with `sqlcmd`, adding your authentication options. Without `-b`,
`sqlcmd` exits with status `0` after an error in the query and writes the
error message to the output file. With `-y 0`, it prints each line in full,
without headers or padding.

```sh
sqlcmd -S "$REFERENCE_SERVER" -d "$REFERENCE_DATABASE" -b -y 0 -i catalog-checks.mssql.sql -o reference.raw
sqlcmd -S "$PRIMARY_SERVER" -d "$PRIMARY_DATABASE" -b -y 0 -i catalog-checks.mssql.sql -o primary.raw
```

### Compare the results

Save this script as `compare-catalogs.sh`. It needs `bash`, `jq` and the
standard `sort`, `comm`, `grep`, `sed`, `cut` and `tr` tools. It removes the
carriage returns that Windows tools add, and sorts both files the same way.

```bash
#!/usr/bin/env bash
# Usage: compare-catalogs.sh REFERENCE_RAW PRIMARY_RAW INVENTORY_JSON OUTPUT_DIR
# Exit status: 0 no difference, 1 differences found, 2 the check did not run.
set -euo pipefail
export LC_ALL=C

not_run() { echo "CHECK NOT RUN: $*" >&2; exit 2; }
# grep, where status 1 means no match and any other failure stops the check.
search() {
  local status=0
  grep "$@" || status=$?
  [ "$status" -le 1 ] || not_run "grep $* failed with status $status"
}
keys() { cut -d'|' -f1-3 "$1" | sed 's/$/|/' | sort -u; }

[ "$#" -eq 4 ] || not_run "usage: compare-catalogs.sh REFERENCE_RAW PRIMARY_RAW INVENTORY_JSON OUTPUT_DIR"
out=$4
mkdir -p "$out"

# Both catalogs must be complete query output.
for side in reference primary; do
  if [ "$side" = reference ]; then raw=$1; else raw=$2; fi
  [ -s "$raw" ] || not_run "$raw is missing or empty"
  tr -d '\r' < "$raw" | sort > "$out/$side.txt"
  other=$(search -c -v -E '^(index|trigger|function)\|' "$out/$side.txt")
  [ "$other" -eq 0 ] || not_run "$raw has $other lines that are not catalog lines, such as an error message"
  unreadable=$(search -c -F 'definition unreadable' "$out/$side.txt")
  [ "$unreadable" -eq 0 ] ||
    not_run "$raw has $unreadable trigger definitions the login could not read: grant VIEW DEFINITION and collect again"
  indexes=$(search -c '^index|' "$out/$side.txt")
  triggers=$(search -c '^trigger|' "$out/$side.txt")
  [ "$indexes" -gt 0 ] && [ "$triggers" -gt 0 ] || not_run "$raw lists $indexes indexes and $triggers triggers"
done
unclean=$(search -c -v -E '^index\|.*\|usable$|^trigger\|.*\|enabled$|^function\|' "$out/reference.txt")
[ "$unclean" -eq 0 ] || not_run "the reference has $unclean unusable indexes or triggers that are not enabled"

# The inventory must be valid and match the reference's engine and schema set.
[ -f "$3" ] || not_run "inventory $3 not found"
jq -e -r '
  def entry: (.schema | type) == "string" and (.table | type) == "string" and (.name | type) == "string";
  if (.sourceOnly | type) == "array" and (.targetOnly | type) == "array"
     and (.sourceOnly | length) > 0 and (.targetOnly | length) > 0
     and all(.sourceOnly[], .targetOnly[]; entry)
  then (.sourceOnly[] | "obsolete index|\(.schema).\(.table)|\(.name)|"),
       (.targetOnly[] | "target index|\(.schema).\(.table)|\(.name)|")
  else error("sourceOnly and targetOnly must be nonempty lists of schema, table and name entries")
  end' "$3" > "$out/inventory.raw" 2> "$out/inventory.err" ||
  not_run "$3 is not a valid index inventory: $(head -n 1 "$out/inventory.err")"
tr -d '\r' < "$out/inventory.raw" > "$out/inventory.txt"
sed -n 's/^obsolete //p' "$out/inventory.txt" | sort -u > "$out/obsolete.keys"
sed -n 's/^target //p' "$out/inventory.txt" | sort -u > "$out/target.keys"
keys "$out/reference.txt" > "$out/reference.keys"
keys "$out/primary.txt" > "$out/primary.keys"
unmatched=$(comm -23 "$out/target.keys" "$out/reference.keys" | wc -l)
[ "$unmatched" -eq 0 ] ||
  not_run "$unmatched target indexes in $3 are not in the reference: select the inventory for its engine and schema set"
stale=$(comm -12 "$out/obsolete.keys" "$out/reference.keys" | wc -l)
[ "$stale" -eq 0 ] || not_run "the reference has $stale obsolete indexes: provision it with the release's SchemaTools"

# Differences.
comm -23 "$out/reference.txt" "$out/primary.txt" > "$out/missing-or-different.txt"
comm -13 "$out/reference.txt" "$out/primary.txt" > "$out/primary-form.txt"
comm -12 "$out/obsolete.keys" "$out/primary.keys" > "$out/obsolete-present.txt"
comm -23 "$out/primary.keys" "$out/reference.keys" > "$out/extra.keys"
search -v '^index|' "$out/extra.keys" > "$out/extra-triggers-functions.txt"
search '^index|' "$out/extra.keys" | comm -23 - "$out/obsolete.keys" > "$out/operator-indexes.txt"

status=0
for result in missing-or-different obsolete-present extra-triggers-functions; do
  count=$(wc -l < "$out/$result.txt")
  echo "$result: $((count))"
  if [ "$count" -gt 0 ]; then sed 's/^/  /' "$out/$result.txt"; status=1; fi
done
echo "operator-indexes (left out of the comparison): $(($(wc -l < "$out/operator-indexes.txt")))"
[ "$status" -eq 0 ] || echo "The primary's form of each listed object is in $out/primary-form.txt"
exit "$status"
```

Run it for each primary with the inventory for the primary's engine and
`schemaSet`. Set `DIALECT` to `pgsql` or `mssql` and `SCHEMA_SET` to the
primary's `schemaSet`.

```sh
bash compare-catalogs.sh reference.raw primary.raw \
  "$UPGRADE_PACKAGE/ReleaseData/Dms/Indexes/$SCHEMA_SET.$DIALECT.json" catalog-comparison
```

Read the result by its exit status:

- **`0`: no difference.** Unrelated operator indexes are counted but left out.
- **`1`: differences found.** Each one is listed by name:
  - `missing-or-different` lists a shipped object, as the reference defines
    it, that the primary lacks or holds with a different definition, usability
    or enabled state. `primary-form.txt` shows the primary's form of the same
    object.
  - `obsolete-present` lists an obsolete index still on the primary.
  - `extra-triggers-functions` lists a trigger or function that the reference
    does not have.
- **`2`: the check did not run.** The message names the cause: a missing,
  empty or incomplete catalog file, a trigger definition the login could not
  read, a reference that is not a clean baseline,
  or an inventory that is missing, invalid or for another engine or schema
  set. Correct it and run the script again. An empty difference counts only
  when the exit status is `0`.

To see why a definition differs, compare the object's full text on both
databases: `pg_get_functiondef` or `pg_get_triggerdef` on PostgreSQL, or
`OBJECT_DEFINITION` on SQL Server. Resolve every difference with the database
owner before taking the [rollback decision](#rollback-decision).
