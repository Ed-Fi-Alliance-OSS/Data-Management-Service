# Offline upgrade from Ed-Fi API 8.1.0 to 8.1.1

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
2. Follow the production procedure below on the test copies. After stopping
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

This limited prerelease pilot upgrades existing 8.1.0 databases to EdFi.Api and
EdFi.Api.SchemaTools `8.1.1-alpha.0.52` and EdFi.Api.ConfigurationService
`8.1.1-alpha.0.43`. Each selected primary must match one of the two complete
schema sets in the packaged `ReleaseData/Dms/inventory.json`. The API uses the
standard ApiSchema packages at `1.0.335`.

These target builds use relational mapping version `v3`. Later 8.1.1 builds use `v4` and answer
`503` for a database that this pilot upgraded, because the pilot does not make the
[`v4` changes](https://github.com/Ed-Fi-Alliance-OSS/Data-Management-Service/blob/main/docs/RELATIONAL-BACKEND.md#mapping-version-v4-811).
Do not deploy such a build after this upgrade.

| Settings schemaSet | Core | Extensions |
| --- | --- | --- |
| `ds-5.2-tpdm-sample-homograph` | 5.2.0 | TPDM 1.1.0, Sample 1.0.0, Homograph 1.0.0 |
| `ds-6.1-sample-homograph` | 6.1.0 | Sample 1.0.0, Homograph 1.0.0 |

On SQL Server, SchemaTools `8.1.1-alpha.0.52` raises error `51129` when
`ddl provision` recognizes a legacy v1 `dms.DocumentCache.DocumentJson` column.
Its drop-and-recreate guidance applies to fresh provisioning. For a populated
deployment matching this pilot, stop writers and run the offline utility's
`dry-run` over the CMS and every selected primary before considering fresh
provisioning.

Match your package to the digests in the pilot handoff. The published directory contains
`package-inventory.json` for the utility and CMS providers, `ReleaseData/Cms/inventory.json`
for the CMS release and `ReleaseData/Dms/references.json` for the API, SchemaTools,
database engines and schema packages.

| Selected database | Expected work |
| --- | --- |
| CMS, either provider | Apply the pending journaled scripts on the existing CMS database and verify its target journal and catalog. Registrations, assignments and connection settings are preserved. |
| PostgreSQL DMS | On PostgreSQL 18+ with UTF-8, verify the schema and the existing `jsonb` cache. Migrate pending pilot indexes and insert only missing Ed-Fi `SchoolYearType` resources for `2038`–`2050` in the same local transaction. The cache retains its data and physical shape. |
| SQL Server DMS, native JSON (`v2`) | On SQL Server 2025 or later, inspect each original `nvarchar(max)` cache row for a valid object, unique property names and a value-preserving native JSON round trip. Apply converts a pending cache in place and verifies IDs, JSON values, ETag bytes, the trusted object check and physical marker. The same transaction applies pending index changes and inserts only missing Ed-Fi `SchoolYearType` resources for `2038`–`2050`. An already-native cache needs only catalog inspection, including when indexes or school years are pending. |

Both engines keep the original physical datastore and its Change Query
history. The utility checks the cache, indexes and required school years
independently of the logical schema hash. On either engine a complete 8.1.0
index set is pending. Apply drops the 44 obsolete indexes and creates 47 target
indexes for the 5.2 pilot set, or drops 63 and creates 66 for 6.1. It verifies
every target definition and the absence of the obsolete indexes before commit.
Unrelated operator indexes carry forward.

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
private shell, set `PILOT_OUTPUT` to the published directory and copy its secret-free
`settings.example.json` file.

```sh
UPGRADE_DLL="$PILOT_OUTPUT/EdFi.DmsConfigurationService.Upgrade811.dll"
SETTINGS="$PWD/upgrade811-settings.json"
cp "$PILOT_OUTPUT/settings.example.json" "$SETTINGS"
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

1. Inventory the CMS and selected primaries by physical database, provider,
   Data Standard and extensions. Match them to the settings. Record the
   current service builds, cache targets and any established CDC bindings.
   Plan how snapshots and replicas will be kept consistent. Run one upgrade
   at a time.
2. Close traffic and stop CMS, all Ed-Fi API instances, background jobs,
   projectors and other writers. Pause publication and wait for in-flight work
   to finish. Record the paused feeds' committed offsets. Keep the database
   engines available. Take and retain a mutually consistent pre-upgrade backup
   set of the CMS and all selected primaries.
   The operator owns backups, restores, snapshots and replicas.
3. Run the read-only preflight over the whole selection.

   ```sh
   dotnet "$UPGRADE_DLL" dry-run --settings "$SETTINGS"
   ```

   Require exit zero and a `[Pending]` or `[Target]` line for each database.
   A nonzero exit or a `[Blocked]` line requires attention. For example,
   resolve a per-tenant datastore-name collision using the reported CMS IDs,
   investigate a conflicting claim using its `dmscs.ResourceClaim.Id`, or
   address an incompatible cache row using the primary label and `DocumentId`.
   For a partial release index set, conflicting name or dependency on an obsolete
   index, inspect the reported object against the shipped definitions. Resolve the
   conflict with the database owner while the deployment remains offline.
   A blocker on the last primary prevents writes to the CMS and earlier
   primaries. Resolve the cause and repeat this step with the same selection.
4. With the deployment still offline, run apply.

   ```sh
   dotnet "$UPGRADE_DLL" apply --settings "$SETTINGS"
   ```

   Apply repeats preflight on every database. Once all pass, it runs pending
   CMS work first, then upgrades pending primaries in settings order. It
   rechecks each primary inside its own transaction and applies its pending
   index, cache and school-year work together. Each completed database reports
   `[Target]`. On a nonzero exit, keep the deployment offline and follow
   [Interrupted apply or unknown commit outcome](#interrupted-apply-or-unknown-commit-outcome).
5. Run a final dry-run. Require exit zero and **`[Target]` for every database**.

   ```sh
   dotnet "$UPGRADE_DLL" dry-run --settings "$SETTINGS"
   ```

   Restart the qualified target CMS, Ed-Fi API and background services on
   those same databases. Check service readiness and return traffic. Resume
   publication only after verifying feed continuity.

### CDC publication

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
3. If recovery requires a restore, restore the **entire mutually consistent
   pre-upgrade backup set**. Recheck the physical sources, snapshots, replicas
   and any CDC continuity requirements. From that consistent point, retry the
   upgrade or restart the matching 8.1.0 services.
