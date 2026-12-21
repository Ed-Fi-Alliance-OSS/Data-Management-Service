# DMS-1438 — Runtime-safe Configuration Service provisioner for DMS template databases

## 1. Document control

| Field | Value |
| --- | --- |
| Ticket | [DMS-1438](https://edfi.atlassian.net/browse/DMS-1438) |
| Consumer | [DMS-1439](https://edfi.atlassian.net/browse/DMS-1439), the managed data-store lifecycle, which runs inside the Configuration Service background jobs of DMS-1437 |
| Status | Implemented. This record states the design as delivered. The working specification, with its revision log and review rounds, is kept outside the repository. |
| Background | [DMS-1334 spike: DMS-1438 template provisioner](../../spikes/DMS-1334/DMS-1438-template-provisioner.md) |
| Operator documentation | [CONFIGURATION.md](../../../docs/CONFIGURATION.md#dmsdatastoreprovisioning), [OPERATIONS.md](../../../docs/OPERATIONS.md#configuration-service-dms-data-store-provisioning), [CONFIGURATION-SERVICE-BACKGROUND-JOBS.md](../../../docs/CONFIGURATION-SERVICE-BACKGROUND-JOBS.md#dms-data-store-provisioning), [RUNNING-LOCALLY.md](../../../docs/RUNNING-LOCALLY.md#cms-dms-template-provisioning-integration-tests) |

## 2. Problem and scope

DMS publishes `Minimal` and `Populated` database-template packages for PostgreSQL and SQL Server, with
PowerShell and Docker restore tooling. The Configuration Service had no administrative connection, process,
staging, or manifest code, yet DMS-1439 must create and delete DMS databases from inside a
durable job, without shelling out to that tooling and without referencing DMS projects.

**In scope:** a provider-neutral, typed, asynchronous resolve, create, and delete contract in
`src/config/backend/EdFi.DmsConfigurationService.Backend`, with engine adapters in `Backend.Postgresql` and
`Backend.Mssql`. It covers validation of the package before the requested name is bound,
ownership by the record's expected `SourceIdentity`, exclusion and outcome protocols, cancellation,
timeouts, bounded cleanup, secret-safe diagnostics, retry-classifiable results, startup validation, and a
readiness gate.

**Not in scope:** an endpoint, lifecycle persistence, job handlers, or job types (DMS-1439); template
production or bootstrap changes; DMS application or schema changes; a runtime NuGet feed download;
automatic reclaim of a database left between rename and marker by a crash; automatic sweeping of leftovers
across invocations; and defense against administrative DDL run by hand on managed names while an operation
runs.

## 3. Architecture

| Component | Project | Role |
| --- | --- | --- |
| `IDmsDataStoreProvisioner`, `IDmsDataStoreProvisionerReadiness`, `IDmsTargetEngine`, request and result types, failure taxonomy | `Backend` | Provider-neutral contracts |
| `DmsDataStoreProvisioningOptions` and validator, `ProtectedDatabaseNames` | `Backend` | Settings and static validation |
| Restore manifest reader, canonical inventory, package stager, `TemplateArtifactCatalog` | `Backend` | Package resolution and validation, pure C# |
| `DmsDataStoreProvisioningService` | `Backend` | The orchestrator: readiness refusal, request validation, target lock, pin check, stage, validate, rename, mark, outcome protocol, compensation, cleanup accounting |
| `DmsTargetValidator` | `Backend` | Content, schema, inventory, and security validation over rows the engine reads |
| `PostgresqlDmsTargetEngine`, `PostgresqlTargetLockSession`, `PsqlRestoreRunner` and query classes | `Backend.Postgresql` | PostgreSQL adapter |
| `MssqlDmsTargetEngine`, `MssqlTargetLockSession`, `MssqlBackupStager`, `MssqlRestorePlanner`, `MssqlStagingProbe` and query classes | `Backend.Mssql` | SQL Server adapter |
| `ConfigureDmsDataStoreProvisioning`, `DmsDataStoreProvisioningStartup`, `DisabledDmsDataStoreProvisioner` | `Frontend.AspNetCore`, `Backend` | Registration by `Provider`, startup validation, readiness |
| `IDmsProvisioningTestHooks` | `Backend` (internal) | Await points and fault injection for tests; a no-op in production |

Dependencies point Frontend → `Backend.{Postgresql,Mssql}` → `Backend`. Nothing references `src/dms`, and no
NuGet package was added.

## 4. Decisions as delivered

| Id | Decision |
| --- | --- |
| D-1 | Top-level section `DmsDataStoreProvisioning`, `Enabled` default `false`. While off, only the refusing provisioner and a `Disabled` readiness are registered. |
| D-2 | Static settings are validated with `ValidateOnStart`, so the process fails. Environmental checks set a readiness gate once at startup; every resolve, create, and delete checks it first and returns `NotReady` without touching anything. |
| D-3 | Packages come from a local directory, as unsigned `<id>.<version>.nupkg` files with no companion attestation. DMS does not authenticate who produced a package: templates are trusted at the feed level, like ODS templates and every other Ed-Fi package and image. Anyone who can publish to the feed or write to `ArtifactDirectory` therefore decides what a create restores. On PostgreSQL the service runs `psql --file <artifact>` on its own host, as the account that runs the service, with the administrative superuser login, so the package can run SQL as that superuser on the target server and, through `psql` meta-commands such as `\!`, operating-system commands on the Configuration Service host as that account; `--no-psqlrc` and `ON_ERROR_STOP` do not stop meta-commands. On SQL Server the server restores the `.bak` itself (`RESTORE DATABASE ... FROM DISK`), so no package-supplied script runs on that host, and the package decides the restored database's objects, permissions, and data. The allowlist (package id and version) and the per-data-store pin stay. There is no runtime feed download. |
| D-4 (removed) | There is no operator trust policy or trust-policy setting. The number is kept so references to later decisions stay valid. |
| D-5 | Each operation claims a private `0700` directory, copies the package into it (`0600`), hashes the copy, and reads the manifest from the copy's archive into memory without writing it out. Readiness and the resolution that issues a pin then hash the single artifact against the manifest's `artifactSha256` while streaming it from the archive, and write no file (`ArtifactTampered` at `VerifyArtifact`). A create extracts the artifact into the directory while hashing it, before it takes the target lock (`ArtifactTampered` at `ExtractArtifact`). The catalog file is never read again after hashing. |
| D-6 | Stage, validate, rename: the database is restored as `edfi_dms_provision_stage_<operation id>`, fully validated there, then renamed into the requested name. The name is bound only to a validated database. |
| D-7 | `dms.DataStoreIdentity.SourceIdentity` is assigned last and is the only ownership and commit marker. |
| D-7b | Outcome protocol: each mutating command runs on a session whose server identity is captured when it opens. A lost result is settled by re-reading state, ending that session first when needed, never by assuming either outcome. |
| D-8 | `ResolveArtifactAsync` returns a pin without contacting the server; DMS-1439 persists it; create and every retry present it and fail with `ArtifactChangedSinceCreate` unless the package resolved again equals it field by field. |
| D-9 | PostgreSQL 18 or later, `UTF8` `template0` (every staging database is created from `template0`; `template1` is not used), `psql` major at least `MinimumPsqlMajorVersion` (18), and the server major at least the manifest's. |
| D-10, D-10b | `psql` receives the password through a temporary `0600` `PGPASSFILE` and runs `--single-transaction` with `ON_ERROR_STOP`. Its standard error is read only into a bounded buffer to extract a SQLSTATE; it is never logged, stored, or put in an exception. PostgreSQL connection strings accept a fixed key subset. |
| D-11 | SQL Server backups must hold exactly one full backup set, with a recorded database name different from both the staging and the target name, data and log files only (at most 16), and safe logical names. Files go to the instance default paths under generated names, never to recorded paths; `REPLACE` is never used. |
| D-12 | Exclusion runs on the target server. Each operation holds a per-name lock on a dedicated holder session (PostgreSQL session advisory lock, SQL Server session application lock on `dms-provision-target:v1:<lowercase name>`). The rename into the target, fence, unfence, and drop are issued on that holder session, so losing the session removes the ability to make them. The identity marker is written on a work session opened against the verified instance and checked against it, not on the holder. A heartbeat detects loss. One execution gate serializes commands on the holder. A rename or fence whose result is lost, or whose holder is lost while it is in doubt, is settled after the lock is released, and its category comes from what settlement proves: it is transient only when the mutation provably left nothing in place (the rename did not happen and the target name is empty; the target is ours and accepts connections), and requires inspection otherwise. A loss while a fence is being reversed keeps requiring inspection, because the reversal was issued for another failure that the loss hides. A caller's cancellation reported as a lost result still propagates after settlement. |
| D-13 | Instance identity is detection, not atomicity. PostgreSQL uses `pg_database.oid` plus a claim comment (`edfi-dms-provision:v1:<operation>:<identity>`); SQL Server uses `database_id` plus a primary file named `…__<operation>.mdf`. A database replaced by hand between a check and a mutation is outside this boundary (the operational rule). |
| D-14 | A database left between rename and marker is `TargetUnverifiable` or `TargetUnowned` on retry and needs an operator; it is never reclaimed automatically. |
| D-15 | The delivered ownership, privilege, and security-state gates of the template tooling are ported as they are, and run before the rename and on every reconcile. |
| D-16 | Before a PostgreSQL replay, `edfi_dms_enqueue_owner` is created locked down, or refused if it exists in another state (`RoleStateUnsafe`). |
| D-17 | Provider tokens are `postgresql` and `mssql`; DMS-1439 maps `mssql` to `sqlserver` for its ordinary row. |
| D-18 | SQL Server staging separates writer and reader: a directory owned by the Configuration Service user, its group shared with the SQL Server identity, mode `2750`, staged files `0640`. The staged file is created with `CreateNew`, re-read and re-hashed before the restore, and re-hashed after it (`StagingIntegrityViolation`). |
| D-19 | Cleanup of what the running operation created runs on every outcome with bounded attempts. Anything left is reported in the result and logged by generated name; it never changes the outcome. Nothing is swept across invocations. |
| D-20 | `Compatibility:*` expectations are required and both allowlisted manifests must match them. |
| D-21 | At startup, SQL Server staging visibility is probed with the real staging routine and `RESTORE HEADERONLY` of a zero-byte file. |
| D-22 | Sessions are ended with a bound and proven gone by their identity (PostgreSQL `pid` with `backend_start`; SQL Server `session_id` with `login_time`). A delete fences the target, verifies exclusivity, re-verifies ownership and instance, then drops. |
| D-23 | Test seams (`IDmsProvisioningTestHooks`) inject collisions and faults at fixed points so live tests are deterministic. |

## 5. Departures and additions made during implementation

These were raised during review and accepted. They are reflected in the code and the operator documentation.

- **PostgreSQL administrator without `SUPERUSER` (DMS-1715).** As first delivered, the provisioner required
  a superuser. The template's final `ALTER FUNCTION … OWNER TO "edfi_dms_enqueue_owner"` succeeds for a
  non-superuser only when the login can `SET ROLE` to that owner and the owner may create in `dms`, which
  the template's security gate forbids. DMS-1715 removed the requirement. The template build now grants the
  role `CREATE` on `dms` immediately before the transfers and revokes it immediately after them. Every
  replay runs as one transaction with `ON_ERROR_STOP`, so a failure between the grant and the revoke leaves
  nothing behind. After its existing refusals, the D-16 role block grants the login `SET`-only membership
  when it cannot `SET ROLE` to the role yet. A login that created the role holds the admin-only membership
  that authorizes the grant, and a superuser or a login that already has `SET` skips it. Readiness no
  longer has the `Superuser` probe. `CreateDatabasePrivilege`, `SignalBackendPrivilege` and
  `ReadAllStatsPrivilege` are unchanged. `EnqueueOwnerRole` also refuses, as `AdminPrivilegeMissing`
  (operation `EnqueueOwnerRole.NoSetRoleOrGrantAuthority`), a non-superuser login when the role already exists
  and the login can neither `SET ROLE` to it (`pg_has_role(…, 'SET')`) nor grant itself that membership. The
  grant needs `ADMIN OPTION` held by the login or by a role whose privileges it uses
  (`pg_has_role(…, 'USAGE')`), which is where `GRANT` looks for authority. `MEMBER WITH ADMIN OPTION` is not
  enough because it also follows a membership without inheritance. Requests are then refused before any name
  is reserved; the operator grants the membership once and restarts CMS. Readiness runs only at startup.
  After it, the block skips the grant while the login holds `SET`, grants it again while usable
  `ADMIN OPTION` remains, and fails with `42501` only when both are gone, reported as
  `AdminPrivilegeMissing` (`Permanent`) at `EnsureEnqueueOwner` before any replay. Packages built
  before the change (8.1.0) still need a superuser. With one pinned, a non-superuser login is `Ready`, but
  every create fails with `AdminPrivilegeMissing` at `RestoreIntoStaging`. The target and relation trust
  rules are unchanged, so a target that a non-superuser login owns is trusted only while that login is
  configured.
- **SQL Server floor and engine comparison.** The adapter's own floor is SQL Server 2022 (major 16). Startup
  also compares the server major with the `engineVersion` of both allowlisted manifests, for either
  provider, so a server too old for the packages is `NotReady` at startup instead of failing every create.
- **SQL Server role and permission rules are literal.** `sysadmin`, `ALTER ANY DATABASE`,
  `ALTER ANY CONNECTION`, `VIEW SERVER STATE` (or `VIEW SERVER PERFORMANCE STATE`), and visibility of
  `sys.master_files` are each required and reported separately. `sysadmin` replaced the earlier `dbcreator`
  rule: a `dbcreator` login can restore, but the restored database keeps the backup's `dbo`, so the login
  cannot open the staging database to validate it (4060).
- **Visibility probe error numbers.** SQL Server on Linux answers a readable zero-byte file with `3254`, not
  `3241`/`3242`, so `3254` counts as visible. `3201` covers both a missing path and a file the server
  identity cannot read.
- **PostgreSQL staging databases are copies of `template0`.** They were created from the default
  `template1`, so objects an operator had added there reached the staging database and failed the exact
  inventory check, and any session on `template1` made the create fail (`55006`). The statement is now
  `CREATE DATABASE … TEMPLATE template0 ENCODING 'UTF8'`, with no locale clause, so the staging database takes
  the cluster's initialization locale. Readiness reads the encoding of `template0` (never `template1`), and
  the probe is `Template0Encoding` (formerly `Template1Encoding`). Compatibility consequence: a cluster whose
  `template1` is UTF-8 but whose `template0` is not, previously `Ready`, is now `NotReady`
  (`EngineIncompatible`, `Template0Encoding`) and must be initialized again with UTF-8 encoding.
- **`ServerRejected`** was added for an administrative command the server refuses for reasons other than
  privilege. It is `Permanent`, or `Transient` when the provider's error classifier names the rejection one
  that clears on its own (the same SQLSTATEs and SQL Server errors that make `RestoreFailed` transient). The
  engine outcome carries that verdict separately from what the error proves about the command's effect, so
  retryability never changes the code, settlement, or cleanup.
- **PostgreSQL target trust boundary.** A database under the target name whose owner is neither a
  superuser nor the administrative login is never opened (`TargetUnverifiable` at `InspectTarget`), and the
  relations the provisioner reads inside a candidate (identity, effective schema, the Populated predicate's
  tables) must be tables such a role owns with built-in column types, or the read is refused before it
  runs. Reading an object another role controls could run its code as the administrator. Any superuser
  owner is trusted, so targets created before a switch to another superuser login stay readable.
- **Unix operation root.** The private operation directory (D-5) is refused under a root, or an ancestor,
  that is a symbolic link, is owned by an account other than `root` or the service user, or is writable by
  its group or others without the sticky bit (no group is assumed trusted): another account could otherwise replace the directory `psql`
  later opens by path. The refusal is `StagingFailed` for inspection, at startup and per operation.
- **Real-package tests** use the unsigned feed packages as published. Restore cancellation and timeout tests hold the restore at a
  point only the test releases, instead of racing a running restore.
- **CI.** Jobs `run-dms-provisioning-integration-tests` (PostgreSQL) and
  `run-dms-provisioning-integration-tests-mssql` (SQL Server) run category `DmsProvisioning`, excluding
  `DmsProvisioningCrossEngine`. The PostgreSQL lane uses its SHA-256-pinned feed package pair; the SQL
  Server lane uses native template packages built from the same ref. Job
  `run-dms-provisioning-integration-tests-cross-engine` combines both providers' package pairs and runs
  `DmsProvisioningCrossEngine`. Each dedicated job requires no failures or skips; missing inputs fail
  under GitHub Actions. The regular integration job excludes `DmsProvisioning`.
- **Separate identities.** `MssqlSeparateIdentityStagingTests` (category `DmsProvisioningSeparateIdentity`,
  outside CI) runs the staging rules with real, separate Linux identities through the recipe in
  RUNNING-LOCALLY.md. Its negative case changes the directory's group to one SQL Server is not in, rather
  than restarting the server without `--group-add`.

## 6. Verification

- Unit: contracts, settings validation, manifest and canonical inventory, package staging, catalog, orchestrator
  ordering, outcomes, compensation and cleanup with fakes, `psql` runner secrecy, SQL Server restore
  planning and probe classification, startup and readiness.
- Adversarial: tampered packages; each manifest mismatch; content and security
  contamination; protected names; injection through names; collisions injected before the rename; pin
  drift; staged-file replacement as the reader and as a writer.
- Live, both engines, both templates: create, reconcile, delete, identity, effective schema, inventory,
  security gates, cancellation, timeout, cleanup and residue, competing operations, lock loss and takeover,
  lost results of the marker and the restore, and separate-identity staging.

## 7. Open items and follow-ups

- **Runtime package acquisition.** Packages are placed in `ArtifactDirectory` by the deployment; a feed
  download behind the catalog seam is a possible follow-up.
- **Non-superuser PostgreSQL administrator:** closed by DMS-1715 (Section 5). Two things remain unverified:
  replay on managed services (Azure Database for PostgreSQL, Amazon RDS, Cloud SQL), and two non-superuser
  sessions creating `edfi_dms_enqueue_owner` at the same time.
- **Log event IDs** were once duplicated: `1438_20` and `1438_21` named events of both the artifact catalog
  and the target lock holder. The lock holder's `ReleaseFailed` and `ProbeFailed` are now `1438_15` and
  `1438_16`, and a Frontend unit test fails when any two provisioning events share an id.
- **DMS-1439** owns the job handlers, persistence of the pin and expected identity, the mapping to the
  ordinary data store row, and suppressing its job types while the feature is off.
