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
   connection settings, school-year rows (including gaps and current flags),
   and cache IDs, JSON and exact `StreamEtag` bytes. Compare these observations
   after apply and before restart, using value equality for JSON. Keep this
   evidence private.
3. Restart the target services on those upgraded copies. With the same
   application, read the surviving resource by UUID and replay both saved
   queries over the original bounds. Compare their IDs and values. Make a
   test write and confirm it appears when querying from the saved newest
   version plus one.
4. Practice recovery on a disposable run before scheduling production. The
   earlier alpha.0.47 rehearsal covers CMS script and SQL Server cache conversion
   interruptions. For the alpha.0.52 pilot, also exercise an interruption during
   index creation on each engine. Verify the affected primary retains its source
   indexes and original cache after rollback, then follow the whole-selection
   recovery procedure below. [Source fixture](../src/config/clis/EdFi.DmsConfigurationService.Upgrade811.Tests.Integration/Fixtures/populated/README.md) · [Rehearsal and recovery checks](../src/config/clis/EdFi.DmsConfigurationService.Upgrade811.Tests.Integration/Fixtures/populated/REHEARSAL.md)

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

Match the utility, CMS, Ed-Fi API, SchemaTools build, engine versions and
schema packages to the qualified release inventory for your deployment. The
preliminary DMS `8.1.1-alpha.0.47` and CMS `8.1.1-alpha.0.43` rehearsal used
the native SQL Server inventory. The selected DMS and SchemaTools
`8.1.1-alpha.0.52` add DMS-1722 indexes on both engines for
`ds-5.2-tpdm-sample-homograph` and `ds-6.1-sample-homograph`. Use the
qualified release artifacts and pilot schema sets for production. [DMS builds and schema sets](../src/config/clis/EdFi.DmsConfigurationService.Upgrade811/ReleaseData/Dms/README.md) · [CMS provider inventory](../src/config/clis/EdFi.DmsConfigurationService.Upgrade811/ReleaseData/Cms/README.md)

| Selected database | Expected work |
| --- | --- |
| CMS, either provider | Apply the pending journaled scripts on the existing CMS database and verify its target journal and catalog. Registrations, assignments and connection settings are preserved. |
| PostgreSQL DMS | On PostgreSQL 18+ with UTF-8, verify the schema and the existing `jsonb` cache. Migrate pending pilot indexes in place. The cache retains its data and physical shape. |
| SQL Server DMS, inventory includes DMS-1328 (`v2`) | On SQL Server 2025 or later, inspect each original `nvarchar(max)` cache row for a valid object, unique property names and a value-preserving native JSON round trip. Apply converts a pending cache in place and verifies IDs, JSON values, ETag bytes, the trusted object check and physical marker. The same transaction applies pending index changes. An already-native cache needs only catalog inspection, including when indexes are pending. |
| SQL Server DMS, inventory excludes DMS-1328 (`v1`) | Verify the approved legacy `nvarchar(max)` cache. The release requires neither a conversion nor native-cache CDC discovery. |

Both engines keep the original physical datastore and its Change Query
history. The utility checks the cache and indexes independently of the logical
schema hash. On either engine a complete 8.1.0 index set is pending. Apply
drops the 44 obsolete indexes and creates 47 target indexes for the 5.2 pilot
set, or drops 63 and creates 66 for 6.1. It verifies every target definition
and the absence of the obsolete indexes before commit. Unrelated operator
indexes and existing school-year rows carry forward.

Install the .NET 10 and ASP.NET Core 10 runtimes on the utility host. In a
private shell, set `PILOT_OUTPUT` to the published directory and copy its secret-free
settings example. [Settings example](../src/config/clis/EdFi.DmsConfigurationService.Upgrade811/settings.example.json)

```sh
UPGRADE_DLL="$PILOT_OUTPUT/EdFi.DmsConfigurationService.Upgrade811.dll"
SETTINGS="$PWD/upgrade811-settings.json"
cp "$PILOT_OUTPUT/settings.example.json" "$SETTINGS"
```

Edit `cms` and the ordered `primaries` list. Give each database a distinct
operator-readable label and a provider of `postgresql` or `mssql`. Set each
primary's `schemaSet` to its exact core and extension combination in the
inventory. For the alpha.0.52 pilot, set each example primary to the matching
pilot schema set listed above. Supply the named environment
variables through your secret store or private shell. Each value is a direct
provider connection string specifying the server and existing writable
database. Include every primary served by the deployment you will restart.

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
   index and cache work together. Each completed database reports
   `[Target]`. On a nonzero exit, follow the recovery procedure below.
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
pinned worker image and capability. The rehearsal pin reports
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
replacement is a separate CDC operation. [Native worker qualification](CDC-QUALIFICATION.md#preparing-the-native-sql-server-worker-cutover) · [Established feed validation](../reference/cdc-documentation/operations-runbook.md#established-validation)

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
   conversion. It appears as `[Pending]` on the next dry-run. A CMS interrupted
   at a supported journal boundary reports its remaining scripts.
2. If every database passes, retry `apply` over the whole selection, then
   repeat the target-only dry-run before restart. Resolve any blockers while
   the deployment remains offline.
3. If recovery requires a restore, restore the **entire mutually consistent
   pre-upgrade backup set**. Recheck the physical sources, snapshots, replicas
   and any CDC continuity requirements. From that consistent point, retry the
   upgrade or restart the matching 8.1.0 services.
