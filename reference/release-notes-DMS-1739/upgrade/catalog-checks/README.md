# Catalog checks: test on disposable databases (step 2.3)

This folder tests the [catalog checks](../../../../docs/UPGRADE-8.1.1.md#catalog-checks) in the
8.1.1 runbook. The checks have three outcomes:

- On each engine, two freshly provisioned databases show no difference.
- Each of four databases that received one change has that difference reported by name.
- A failed collection, an unreadable trigger definition, or a missing, invalid or mismatched
  inventory stops the comparison with exit status `2`. It never passes as an empty difference.

The same checks run again on the upgraded databases during final-package qualification (step 2.5),
against a reference provisioned by the final SchemaTools.

## Result

On 2026-12-15, run `overlap_20261215202015` passed all 96 checks (42 on PostgreSQL, 54 on SQL
Server) with no failures. The full log is in [`results/run.log`](results/run.log).

### Comparison of altered databases

| Case | Change | Exit | PostgreSQL | SQL Server |
| --- | --- | --- | --- | --- |
| Matching database | None | `0` | Identical catalogs, digest `349c6a08…` | Identical catalogs, digest `7ca4872a…` |
| Stale stamp trigger | The 8.1.0 body of one stamp trigger | `1` | `missing-or-different` names function `edfi.TF_TR_StudentEducationOrganizationAssociationAddress_Stamp_ins()` | `missing-or-different` names trigger `TR_StudentEducationOrganizationAssociationAddress_Stamp` |
| Disabled trigger | `TR_StudentSchoolAssociation_Stamp` disabled | `1` | Named as `enabled` in the reference and `disabled` in `primary-form.txt` | Same |
| Old index left in place | The first parent-first index of the 5.2 inventory created again | `1` | `obsolete-present` names `IX_CommunityOrganizationAddressPeriod_ParentCollecti_6aa8425e21` | `obsolete-present` names `IX_CommunityOrganizationAddressPeriod_ParentCollectionItemId_CommunityOrganization_DocumentId` |
| Unrelated operator index | `IX_Operator_Student_LastSurname` added | `0` | Counted under `operator-indexes` and left out | Same |

The PostgreSQL stale case confirms why the checks include functions. Between 8.1.0 and this branch,
DMS-1723 changed 1,403 PostgreSQL stamp functions and no PostgreSQL trigger definition, so a stale
stamp trigger differs only in its function. On SQL Server, 578 trigger bodies changed.

### Failures that must stop the comparison

Each case below ended with comparison exit status `2` and a message naming the cause.
`results/<dialect>/negative-cases.txt` records the client and comparison exit statuses with the first
line of each message.

| Case | Client exit | Cause named by the comparison |
| --- | --- | --- |
| Query error during collection (a copy of the runbook query with `ORDER BY 99`) | `psql` `3`, `sqlcmd -b` `1` | The PostgreSQL output is empty; the SQL Server output holds the error message, which is not a catalog line |
| The same query error with `sqlcmd` but without `-b` | `0` | The error message in the output file is not a catalog line |
| Connection to a database that does not exist | `psql` `2`, `sqlcmd -b` `1` | An empty output on PostgreSQL; an error message on SQL Server |
| SQL Server collection by a login without `VIEW DEFINITION` (`db_datareader` only) | `0` | 623 trigger definitions could not be read |
| Matching SQL Server catalogs with every trigger row `definition unreadable` | — | 623 trigger definitions could not be read |
| One unreadable trigger row in the primary catalog, or in the reference catalog | — | 1 trigger definition could not be read |
| Empty reference or primary catalog file | — | Missing or empty |
| Inventory file that does not exist | — | Not found |
| Inventory that is not JSON, has no index lists, or has an entry without a name | — | Not a valid index inventory |
| Inventory for the other engine | — | 43 target indexes are not in the reference |
| Inventory for another schema set (`ds-6.1-sample-homograph`) | — | 33 target indexes are not in the reference |
| Reference with an obsolete index, or with a disabled trigger | — | The reference is not a clean baseline |

Without `-b`, `sqlcmd` reports success after a query error. That is why the runbook requires `-b`,
and why the comparison also refuses any line that is not a catalog line. A login without
`VIEW DEFINITION` also collects with exit status `0`: it sees every trigger but none of their text.
Before this check, two such catalogs compared as identical.

### Harness safety

The harness writes only to the databases it creates. Its output for each guard is in
[`results/safety-checks.txt`](results/safety-checks.txt).

- **Disposable containers.** Each container must carry the label `dms.catalog-checks=disposable`
  and publish the given port on `127.0.0.1`.
- **Exclusive creation.** The harness creates each database itself with `CREATE DATABASE`, which
  fails if the name exists. It records the database as its own only after that statement succeeds,
  with the settings SchemaTools applies to a database it creates: `ENCODING 'UTF8'` on PostgreSQL,
  and `READ_COMMITTED_SNAPSHOT` and `ALLOW_SNAPSHOT_ISOLATION` on SQL Server. SchemaTools then
  provisions that database through the host port without `--create-database`. The harness confirms
  through the container that the database holds the provisioned schema.
- **Cleanup.** The harness drops only databases, and removes only logins, that it created,
  including when it stops early.
- **Separate files.** Each invocation uses a new random token that no environment variable
  controls. Its files live in `/tmp/catalog-checks-<token>` in each container and in
  `run-<token>` under the work directory, both created with `mkdir`, which fails if the directory
  exists. Each run leaves its results in `run-<token>/results` and prints that path at the end.
  The harness never writes to this folder's `results/`, so a rerun cannot replace or delete the
  committed evidence. A PostgreSQL run on 2026-12-15 (`20261215213303_1360fe`, 42 checks passed)
  confirmed this: the SHA-256 of the `results/` tree, which held an extra untracked file for the
  test, was the same before and after, and the run reported its own results directory.

| Guard | Test | Result |
| --- | --- | --- |
| Label | `PG_CONTAINER=ed-fi-api`, an existing container without the label | Stopped before any database access |
| Port | PostgreSQL port given as `55433` instead of `55432` | Stopped before any database access |
| Existing name | `cat_guardtest_pgsql_reference` created in advance with a marker table, then a run with `CATALOG_RUN_ID=guardtest` | `CREATE DATABASE` failed and the run stopped. The database kept its single marker table and was not dropped. No container directory remained, and the run produced no results |
| Overlapping run | A second run with the same `CATALOG_RUN_ID`, started while the recorded run held `cat_overlap_20261215202015_mssql_reference` | The second run's `CREATE DATABASE` failed and it stopped. The first run's database was still present, only the first run's container directory remained, and the second run produced no results. The first run then passed all its checks |

Run names carry a UTC timestamp and three random bytes unless `CATALOG_RUN_ID` replaces them.
After the recorded run, neither server held a `cat%` database or login, and neither container held
a `/tmp/catalog-checks-*` directory.

## How it ran

[`run-catalog-checks.sh`](run-catalog-checks.sh) extracts both queries and `compare-catalogs.sh`
from the runbook text, so it tests the runbook as written. It provisions one database at a time,
applies the case's change, collects the catalog with the runbook's `psql` or `sqlcmd` options, and
drops the database. It then runs the runbook's comparison script for each case. The `results/`
folder holds the output of run `overlap_20261215202015`, which the previous revision of the harness
copied there. Each case's output is in `results/<dialect>/<case>/`: the script's report (`result.txt`), its exit status and the
files it writes. `results/<dialect>/catalogs.txt` gives the line count and SHA-256 of each sorted
catalog. The reference catalogs held 3,307 index, 1,450 trigger and 1,452 function lines on
PostgreSQL, and 3,308 index and 623 trigger lines on SQL Server. Recorded paths are relative to the
work directory (`<work>`) and the repository (`<repo>`).

| Input | Value |
| --- | --- |
| SchemaTools | Built in Release from the DMS-1739 worktree. The worktree's source matched `194ab081c`, because the DMS-1739 changes touch no file under `src/`. The DLL's embedded product version names the branch commit it was built at, not `194ab081c`. The tested binary is identified by its digest: `api-schema-tools.dll` SHA-256 `68ccd52f6cf12bee6761c67512a03dbf5cd0dcf954faedfe1e96f5167c9fa3eb` |
| Schema set | `ds-5.2-tpdm-sample-homograph`: ApiSchema packages `1.0.335`, with the `ApiSchema.json` digests pinned in [`references.json`](../../../../src/config/clis/EdFi.DmsConfigurationService.Upgrade811/ReleaseData/Dms/references.json). Effective schema hash `fd0c20a4…51f1` on every database |
| PostgreSQL | 18.6, image `postgres@sha256:9ba53c7d…085b` |
| SQL Server | 2025 RTM-CU11 17.0.5065.9, image `mssql/server@sha256:05644dad…d9d9`, data on tmpfs |
| Inventories | The pilot inventories in `ReleaseData/Dms/Indexes/` |
| Comparison tools | GNU coreutils, `grep`, `sed` and `jq` 1.8.2 in Git Bash on Windows |

The stale bodies in [`fixtures/`](fixtures/) come from `ddl emit` of SchemaTools built at `v8.1.0`
(`59937bba5`) for the same schema set: the `edfi` `TF_TR_StudentEducationOrganizationAssociationAddress_Stamp_ins`
function from `pgsql.sql` (SHA-256 `2199148a…`) and the `TR_StudentEducationOrganizationAssociationAddress_Stamp`
trigger batch from `mssql.sql` (SHA-256 `dd65af30…`).

To repeat the run, start disposable containers with the label, then set the variables listed in the
script's header.

```bash
docker run -d --name catalog-pg --label dms.catalog-checks=disposable -e POSTGRES_PASSWORD=postgres \
  -p 127.0.0.1:55432:5432 postgres@sha256:9ba53c7d41ea093baf5c1ba635ba5434c4f979880527d49bb7d9237d3193085b
docker run -d --name catalog-mssql --label dms.catalog-checks=disposable --memory 3g --memory-swap 3g \
  -e ACCEPT_EULA=Y -e "MSSQL_SA_PASSWORD=$MSSQL_SA_PASSWORD" --tmpfs /var/opt/mssql:rw,size=6g,mode=1777 \
  -p 127.0.0.1:51433:1433 mcr.microsoft.com/mssql/server@sha256:05644dad1266ca3d445d1e8f6d2ebb9a6a03df9a39376e0f7b48917356dca9d9
bash run-catalog-checks.sh "$WORK_DIR"
```

## Findings that shaped the runbook text

- Without `-b`, `sqlcmd` exits with status `0` after a query error and writes the error message to
  the `-o` file. The runbook requires `-b`, and the comparison refuses lines that are not catalog
  lines.
- `jq` on Windows writes CRLF line endings. Inventory keys with a trailing `\r` match nothing. The
  comparison removes carriage returns from every file it reads.
- `sqlcmd -W` truncates long values at 256 characters. With `-y 0`, `sqlcmd` prints whole lines
  without headers or padding.
- On SQL Server, `CONCAT_WS` over catalog columns has no single collation. `ORDER BY` then fails with
  error 451, so each line takes an explicit `COLLATE Latin1_General_100_BIN2`.
- `pg_get_triggerdef` omits the trigger function's schema when that schema is on the search path
  (checked on PostgreSQL 18.6: `EXECUTE FUNCTION f()` with `search_path = s`, `s.f()` with
  `search_path = pg_catalog`). The query sets `search_path = pg_catalog`, so both databases render
  qualified names whatever the login's default search path is.
- With six SQL Server databases on tmpfs in a 3 GB container, provisioning timed out. The harness
  now keeps one database at a time.
