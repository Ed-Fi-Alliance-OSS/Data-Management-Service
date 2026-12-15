# api-schema-tools CLI

Command-line tool for Ed-Fi DMS schema hashing and DDL generation. Generates
deterministic SQL artifacts and manifests from `ApiSchema.json` inputs without
requiring database connectivity.

> For the end-to-end provisioning, schema-fingerprint validation, and testing
> workflow, see the [Relational Backend Developer Guide](../../../../docs/RELATIONAL-BACKEND.md).

## Installation

There are two ways to use `api-schema-tools`:

1. Install the published .NET tool package from Azure Artifacts.
2. Download the source code and compile the tool locally with `dotnet build`.

### Install from Azure Artifacts

Use this option when you want the published tool without cloning or building the
DMS repository.

```powershell
$feed = "https://pkgs.dev.azure.com/ed-fi-alliance/Ed-Fi-Alliance-OSS/_packaging/EdFi/nuget/v3/index.json"
$version = "<published-version>"
dotnet tool install --global EdFi.Api.SchemaTools --source $feed --version $version
```

Use a published package version from the feed. To install the latest stable
package, omit `--version $version`.

The installed command is `api-schema-tools`.

### Build from source

Use this option when you have downloaded or cloned the DMS repository and want
to compile the tool locally.

```bash
dotnet build src/dms/clis/EdFi.DataManagementService.SchemaTools
```

The executable is output as `api-schema-tools` (or `api-schema-tools.exe` on Windows).

## Commands

### `hash` — Compute effective schema hash

Loads one or more `ApiSchema.json` files, normalizes them, and prints the
effective schema hash (SHA-256, lowercase hex).

```bash
api-schema-tools hash <coreSchemaPath> [extensionSchemaPath...]
```

**Arguments:**

| Argument | Required | Description |
|---|---|---|
| `coreSchemaPath` | Yes | Path to the core `ApiSchema.json` file |
| `extensionSchemaPath` | No | Path(s) to extension `ApiSchema.json` file(s) |

**Examples:**

```bash
# Core schema only
api-schema-tools hash core/ApiSchema.json

# Core + one extension
api-schema-tools hash core/ApiSchema.json extensions/tpdm/ApiSchema.json

# Core + multiple extensions
api-schema-tools hash core/ApiSchema.json extensions/tpdm/ApiSchema.json extensions/sample/ApiSchema.json
```

### `ddl emit` — Generate DDL SQL and manifests

Generates dialect-specific DDL scripts and manifest files to an output directory.
Does not require database connectivity.

```bash
api-schema-tools ddl emit --schema <paths...> --output <directory> [--dialect <dialect>] [--ddl-manifest]
```

**Options:**

| Option | Short | Required | Default | Description |
|---|---|---|---|---|
| `--schema` | `-s` | Yes | — | `ApiSchema.json` path(s). First is core, rest are extensions. |
| `--output` | `-o` | Yes | — | Output directory for generated files |
| `--dialect` | `-d` | No | `both` | SQL dialect: `pgsql`, `mssql`, or `both` |
| `--ddl-manifest` | — | No | `false` | Also emit `ddl.manifest.json` (dialect-independent normalized-SQL hash + statement count) for diagnostics |

**Examples:**

```bash
# Generate PostgreSQL DDL only
api-schema-tools ddl emit --schema core/ApiSchema.json --output ./ddl-output --dialect pgsql

# Generate both dialects
api-schema-tools ddl emit -s core/ApiSchema.json -o ./ddl-output -d both

# Core + extension, SQL Server only
api-schema-tools ddl emit -s core/ApiSchema.json -s extensions/tpdm/ApiSchema.json -o ./ddl-output -d mssql
```

**Output files:**

| File | Condition | Description |
|---|---|---|
| `pgsql.sql` | `--dialect pgsql` or `both` | PostgreSQL DDL script, without a built-in transaction wrapper |
| `mssql.sql` | `--dialect mssql` or `both` | SQL Server DDL script, without a built-in transaction wrapper |
| `relational-model.{dialect}.manifest.json` | Per selected dialect | Effective-schema-derived relational model inventory; the MSSQL file also records `mssql_physical_schema_version`. Fixed `dms` inventory is emitted in SQL and affects the optional DDL manifest hashes/counts instead |
| `effective-schema.manifest.json` | Always | Schema fingerprint, components, and resource key seed summary |
| `ddl.manifest.json` | Only with `--ddl-manifest` | Dialect-independent summary: normalized-SQL SHA-256 and statement count per dialect, plus `mssql_physical_schema_version` on the MSSQL entry, for diagnostics |

All output files use Unix line endings (`\n`) for deterministic, byte-for-byte
stable output across platforms. `ddl emit` writes standalone SQL; callers who apply the
script manually own any desired transaction wrapper. Apply SQL Server output with
`sqlcmd -b -i mssql.sql` (plus connection options) so a failed phase-zero guard stops
execution before later batches can mutate the target.

### `ddl provision` — Generate DDL and execute against a database

Generates dialect-specific DDL and executes the generated DDL against a target
database in a single transaction. Provisions one database at a time
(`--dialect both` is not accepted).

```bash
api-schema-tools ddl provision --schema <paths...> --connection-string <connstr> --dialect <dialect> [--create-database] [--timeout <seconds>]
```

**Options:**

| Option | Short | Required | Default | Description |
|---|---|---|---|---|
| `--schema` | `-s` | Yes | — | `ApiSchema.json` path(s). First is core, rest are extensions. |
| `--connection-string` | `-c` | Yes | — | ADO.NET connection string for the target database. |
| `--dialect` | `-d` | Yes | — | SQL dialect: `pgsql` or `mssql` (not `both`). |
| `--create-database` | — | No | `false` | Create the target database if it does not exist before provisioning. |
| `--timeout` | `-t` | No | `300` | Command timeout in seconds for DDL execution. |

**Examples:**

```bash
# Provision a PostgreSQL database
api-schema-tools ddl provision --schema core/ApiSchema.json --connection-string "Host=localhost;Port=5432;Database=edfi_dms;Username=postgres;Password=secret" --dialect pgsql --create-database

# Provision an existing SQL Server database (add --create-database to create it, as in the pgsql examples)
api-schema-tools ddl provision -s core/ApiSchema.json -c "Server=localhost;Initial Catalog=edfi_dms;User Id=sa;Password=secret;TrustServerCertificate=true" -d mssql

# Core + extension, PostgreSQL
api-schema-tools ddl provision -s core/ApiSchema.json -s extensions/tpdm/ApiSchema.json -c "Host=localhost;Database=edfi_dms;Username=postgres;Password=secret" -d pgsql --create-database
```

**Behavior:**

1. Loads and normalizes schema files, builds the effective schema set
2. Generates DDL (core tables, relational model, fixed DocumentCache inventory, seed DML)
   for the specified dialect
3. Optionally creates the database if `--create-database` is set
4. For SQL Server: configures Read Committed Snapshot Isolation (RCSI) on newly
   created databases; warns if RCSI is disabled on existing databases
5. Runs bounded preflight checks before any generated DDL
6. Executes all generated DDL in a single target-database transaction
7. Prints the provisioned database name and effective schema summary

SQL Server RCSI configuration for newly created databases, and RCSI warnings for
existing databases, run outside and before the generated DDL transaction.

Provisioning always creates the fixed `dms.DataStoreIdentity`, `dms.DocumentCache`,
`dms.DocumentProjectionWork`, and `dms.DocumentCacheState` objects. Their physical shape
is owned by
[`data-model.md`](../../../../reference/design/backend-redesign/design-docs/data-model.md);
cached-document semantics are owned by the
[`Cached Document Contract`](../../../../reference/design/backend-redesign/design-docs/cdc/0001-relational-cdc-projector-and-sources.md#cached-document-contract);
transactional-enqueue semantics are owned by
[`Transactional Enqueue`](../../../../reference/design/backend-redesign/design-docs/cdc/0001-relational-cdc-projector-and-sources.md#transactional-enqueue);
create-only DDL behavior is owned by
[`ddl-generation.md`](../../../../reference/design/backend-redesign/design-docs/ddl-generation.md#provision-semantics-create-only-no-migrations);
schema/query integration is owned by
[`cdc-streaming.md`](../../../../reference/design/backend-redesign/design-docs/cdc/cdc-streaming.md#schema-and-query-integration);
and the `CDC-INV-02` / `CDC-INV-03` traceability rows live under
[`Contract-to-Evidence Traceability`](../../../../reference/design/backend-redesign/design-docs/cdc/cdc-streaming.md#contract-to-evidence-traceability).

Provisioning is create-only. Its phase-zero checks are limited to the effective-schema
hash, `dms.DataStoreIdentity` and `dms.DocumentCacheState` singleton safety, known legacy
DocumentCache artifacts (`DocumentCache.Etag`, `UX_DocumentCache_DocumentUuid`, and
`IX_DocumentCache_ProjectName_ResourceName_LastModifiedAt`), PostgreSQL
enqueue-owner prerequisites, and the SQL Server DocumentCache physical-schema preflight:
the SQL Server 2025 (major version 17) engine floor, rejection of the legacy v1
`nvarchar(max)` `DocumentJson` shape, and, for an existing schema, the v2 physical marker,
native `json` column type, and marker-object constraint checks.

If provisioning reports error `51129` on a populated SQL Server v1 database, check
the offline upgrade pilot before dropping the database. Eligible deployments can
convert the cache in place. [Pilot eligibility](../../../../docs/UPGRADE-8.1.1.md#pilot-eligibility)

Outside the pilot, a legacy or incompatible SQL Server database requires fresh
provisioning. Plan the data carry-forward, then drop and recreate the database and
provision the v2 baseline. Dropping only `dms.DocumentCache` leaves other boundary objects
in place and does not make the database eligible for fresh provisioning. Provisioning
does not migrate old cache shapes, reconcile arbitrary drift, or classify every partial
database state. A completed same-hash rerun preserves
`SourceIdentity`, projection lifecycle, `CacheAheadRecoveryRequired`, cache rows, pending
work, and enqueue timestamps, while compatible existence checks and replaceable
functions/triggers can finish or refresh generated definitions. Known legacy cache
artifacts require dropping and recreating the database.

PostgreSQL provisioning requires capability to create or refresh the locked-down
`NOLOGIN` `edfi_dms_enqueue_owner` role used to own the security-definer enqueue
functions. That role is not a runtime DMS credential. SQL Server uses same-owner trigger
execution over the referenced `dms` tables and emits no `EXECUTE AS`, enqueue user, or
enqueue role. Runtime projection, projection administration, health/readiness,
cache-backed reads, complete target eligibility validation, CDC capture objects, and CDC
reader grants are outside this CLI provisioning contract.

### `ddl re-stamp` — Record a validated physical schema migration

This administrative operation changes the effective schema fingerprint metadata
after an operator has independently completed and validated a physical,
data-preserving migration. It does not execute migration DDL or certify that the
database's physical objects match the supplied schema.

Supported transitions require the same ApiSchema format version, resource-key
count and seed hash, every ResourceKey ID/name/version mapping, and every
component endpoint/name/version/extension flag. Only the effective hash and its
component associations may change. Adding or removing resources or projects,
changing their versions, or converting schema formats requires a separately
supported migration; this command rejects those metadata changes.

```bash
api-schema-tools ddl re-stamp --schema <paths...> --connection-string <connstr> --dialect <dialect> [--migration-completed] [--timeout <seconds>]
```

Use `api-schema-tools` from the same release/build as the target DMS, with that
DMS deployment's exact core and extension schema inputs. The computed hash also
depends on the tool's compiled relational mapping version; schema files alone
do not select the target release. Both a committed re-stamp and an already
matching no-op print the target effective schema hash. Compare it with the
expected hash in the target DMS preflight error before restarting services. If
they differ, keep services stopped and correct the tool build or schema inputs;
a successful no-op from an older tool does not establish target compatibility.

The command validates the existing fingerprint, resource-key seed and schema
component metadata before it acts. A valid matching fingerprint is a read-only
success and needs no confirmation. A changed fingerprint requires
`--migration-completed`; it updates the parent hash and associated component
hashes atomically while preserving the other metadata. It never creates or
repairs missing metadata. A commit transport failure may leave the result
uncertain; inspect the database and retry with the same schema inputs while
services remain offline. A retry from a fully validated old stamp can apply the
transition; a retry from the target stamp is a no-op.

The connection role needs access to the existing database and schema, `SELECT`
on `dms.EffectiveSchema`, `dms.ResourceKey`, and `dms.SchemaComponent`, `UPDATE`
on `dms.EffectiveSchema`, and `DELETE`/`INSERT` on `dms.SchemaComponent`.
PostgreSQL also requires permission to take `SHARE ROW EXCLUSIVE` table locks
on all three tables, including the read-only `ResourceKey` check: table
ownership or one of `MAINTAIN`, `UPDATE`, `DELETE`, or `TRUNCATE` grants permits
that lock. Prefer `MAINTAIN` on `ResourceKey` where available rather than a data
mutation grant. These lock privileges are needed even for a no-op or an
invocation without `--migration-completed`; locks keep validation and mutation
on the same stable metadata snapshot. See PostgreSQL's
[LOCK privilege rules](https://www.postgresql.org/docs/18/sql-lock.html#SQL-LOCK-NOTES).
The separate physical migration and provision steps need their own DDL privileges.

For a changed stamp, keep DMS and workers stopped, apply and validate the
provider-specific physical migration, run `ddl re-stamp`, run ordinary
`ddl provision` separately, then restart DMS and workers. Provisioning remains
create-only and rejects an ordinary mismatched fingerprint. The operation does
not verify every existing physical object: provision can succeed even when a
required migration was omitted, including a missing column on an existing
table. Independently validate the migrated physical shape before re-stamping
and verify affected API operations before reopening traffic. If provision
fails, the re-stamp remains committed; keep services offline and resolve the
failure through the migration's recovery procedure. The operation does
not guarantee rollback of the physical migration and makes no claim about CDC
continuity. See the [schema fingerprint operations guide](../../../../docs/RELATIONAL-BACKEND.md#re-stamping-after-a-validated-physical-migration).

Re-stamp preserves `dms.DocumentCache` and document versions. If the migration
changes API document representations, include the supported offline
[DocumentCacheAdmin representation-restamp procedure](../EdFi.DataManagementService.DocumentCacheAdmin/README.md#representation-restamp)
in the migration plan before reopening traffic, then validate affected reads.
Restarting alone does not invalidate stored cache entries. A cache rebuild
alone does not perform the document-version and publication changes required
by a representation correction.

## Determinism guarantee

For a fixed set of `(ApiSchema.json inputs, dialect, relational mapping version)`,
`ddl emit` produces **byte-for-byte identical** output files across runs.
This enables reliable golden-file testing and change detection.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | Success |
| 1 | Error (invalid arguments, missing files, schema validation failure, etc.) |

Errors are written to stderr with descriptive messages.

## Integration tests

### PostgreSQL

PostgreSQL integration tests run automatically and require a PostgreSQL server.
The connection string is configured in `appsettings.json` in the
`SchemaTools.Tests.Integration` project (port 5432 for CI, overridden to 5435
locally via `appsettings.Test.json`). If PostgreSQL is unreachable, the tests
fail — this is intentional so CI detects infrastructure problems.

### SQL Server

SQL Server integration tests **run by default** — the project's committed `appsettings.json`
already supplies an `MssqlAdmin` connection string pointing at `localhost`. The skip guard
only checks that `MssqlAdmin` is set (it does not probe connectivity), so the tests fail on
connection errors if no SQL Server is reachable there. To point them at your own SQL Server
locally:

1. Create `appsettings.Test.json` in the `SchemaTools.Tests.Integration` project
   directory (this file is gitignored):

   ```json
   {
       "ConnectionStrings": {
           "PostgresAdmin": "Host=localhost;Port=5435;Database=postgres;Username=postgres;Password=abcdefgh1!;",
           "MssqlAdmin": "Server=localhost;Database=master;User Id=sa;Password=YourPassword;TrustServerCertificate=true;"
       }
   }
   ```

2. Ensure SQL Server is running (e.g., via Docker):

   ```bash
   docker run -e "ACCEPT_EULA=Y" -e "MSSQL_SA_PASSWORD=YourPassword" -p 1433:1433 -d mcr.microsoft.com/mssql/server:2025-latest
   ```

3. Run the integration tests:

   ```bash
   dotnet test src/dms/clis/EdFi.DataManagementService.SchemaTools.Tests.Integration
   ```

Because the committed `appsettings.json` always sets `MssqlAdmin`, the SQL Server tests run
and fail on any server issue — same behavior as the PostgreSQL tests. They report as skipped
only if `MssqlAdmin` is removed from the committed config.

## Breaking changes

Prior to DMS-950, the CLI accepted positional arguments for schema hashing:

```bash
# Old (no longer works)
api-schema-tools core/ApiSchema.json

# New equivalent
api-schema-tools hash core/ApiSchema.json
```

The `hash` subcommand is now required.

## CDC deployment commands

For ordered setup and operations, start with the
[CDC operator reference](../../../../reference/cdc-documentation/README.md).
This section owns the command/configuration catalog; the runbook supplies prerequisites,
retained inputs, completion criteria and failure actions. Its
[evidence index](../../../../reference/cdc-documentation/cdc-inv-evidence.md)
distinguishes qualified fixtures from pending live snippet exercises.

`api-schema-tools cdc` uses the deployment controllers in `Backend.Cdc`. The shipped
CLI composes the qualified single-worker, single-broker local Compose deployment
(`LocalSingleBroker` / `AuthorizationDisabledLocal`); it reports that this profile
has no ACL isolation proof. Other deployments must supply their own live deployment
authority adapters. DMS HTTP startup does not register connectors. See the
[topology](../../../../reference/design/backend-redesign/design-docs/cdc/cdc-streaming.md#connector-topology-and-provider-setup)
and [security](../../../../reference/design/backend-redesign/design-docs/cdc/cdc-streaming.md#security-telemetry-and-operations)
owners; changing profile tokens does not install a production deployment.

Use the **original** managed provisioning state root and the same DMS settings and
selected target as the eventual DMS host. The database must already have its managed
CREATE receipt and source-history record (`ddl provision --managed-state-path ...`).
`enable` requires the exclusively owned initial offline window, before any canonical
writer or seed process starts. It returns a writer-publication receipt only after
the temporary projection runtime has stopped. Configuration is not provenance.

These are independent command shapes, not a sequence to execute. Settings paths and
generation `1` are illustrative: use the actual retained settings, original state root
and generation from the [setup](../../../../reference/cdc-documentation/operations-runbook.md#postgresql-setup)
or [retirement](../../../../reference/cdc-documentation/operations-runbook.md#generation-retirement)
procedure. Initial `enable` and established lifecycle commands have different admission
requirements.

```bash
api-schema-tools cdc enable --settings ./cdc-postgresql.json --state-path "$PWD/.cdc-state" --json
api-schema-tools cdc enable --settings ./cdc-mssql.json --state-path "$PWD/.cdc-state" --json
api-schema-tools cdc validate --settings ./cdc-postgresql.json --state-path "$PWD/.cdc-state" --json
api-schema-tools cdc status --settings ./cdc-mssql.json --state-path "$PWD/.cdc-state" --json
api-schema-tools cdc watch --settings ./cdc-postgresql.json --state-path "$PWD/.cdc-state" --maximum-passes 20 --json
api-schema-tools cdc stop --settings ./cdc-postgresql.json --state-path "$PWD/.cdc-state" --json
api-schema-tools cdc start --settings ./cdc-postgresql.json --state-path "$PWD/.cdc-state" --json
api-schema-tools cdc restart --settings ./cdc-mssql.json --state-path "$PWD/.cdc-state" --json
api-schema-tools cdc resume --settings ./cdc-mssql.json --state-path "$PWD/.cdc-state" --json
api-schema-tools cdc retire --settings ./cdc-postgresql.json --state-path "$PWD/.cdc-state" --generation 1 --destructive-cleanup --json
```

Each settings file contains the normal DMS configuration (including Configuration Service access,
schema packages, and `DataManagement:DocumentCache:Targets`) plus a `Cdc` section. For example,
merge the following fragment into your PostgreSQL DMS settings, replacing local paths and
principals with those of your deployment. `42` denotes the actual target ID the Configuration Service selected,
not a target this fragment creates. For complete settings preparation and host/worker
endpoints, use the [PostgreSQL setup procedure](../../../../reference/cdc-documentation/operations-runbook.md#postgresql-setup).

```json
{
  "AppSettings": { "Datastore": "postgresql" },
  "DataManagement": { "DocumentCache": { "Targets": [{ "DataStoreId": 42 }] } },
  "Cdc": {
    "Provider": "postgresql",
    "DeploymentKey": "local",
    "TenantKey": "",
    "DataStoreId": "42",
    "InstanceKey": "datastore-42",
    "Generation": 1,
    "TopicPrefix": "edfi",
    "PartitionCount": 1,
    "Schemas": ["/absolute/path/to/ApiSchema.json"],
    "SetupPrincipal": "postgres",
    "DatabaseConnectorPrincipal": "cdc_reader",
    "ConnectEndpoint": "http://127.0.0.1:8083",
    "WorkerMetricsEndpoint": "http://127.0.0.1:9404/metrics",
    "KafkaBootstrapServers": "dms-kafka1:9092",
    "KafkaAdminBootstrapServers": "127.0.0.1:9092",
    "MaxRecordBytes": 10000000,
    "DurabilityProfile": "LocalSingleBroker",
    "AuthorizationProfile": "AuthorizationDisabledLocal",
    "LagThresholdMilliseconds": 5000,
    "Worker": {
      "Key": "local-worker",
      "OffsetStorageTopic": "dms-connect-offsets",
      "HeapBytes": 536870912,
      "Principal": "worker",
      "ConnectorPrincipal": "connector",
      "AdministratorPrincipal": "administrator"
    },
    "Consumers": [],
    "ProviderConnectionProperties": {
      "database.hostname": "dms-postgresql",
      "database.port": "5432",
      "database.dbname": "edfi_cdc",
      "database.user": "cdc_reader",
      "database.password": "${env:CDC_DATABASE_PASSWORD}"
    },
    "KafkaClientSecurityProperties": {},
    "KafkaAdminProperties": {},
    "Compose": {
      "File": "/absolute/path/to/eng/docker-compose/kafka-cdc.compose.yml",
      "EnvironmentFile": "/absolute/path/to/eng/docker-compose/.env",
      "Project": "dms-local",
      "BrokerSizeOverrideFile": "/absolute/path/to/retained/broker-size.json"
    },
    "Timing": {
      "CallMilliseconds": 30000,
      "WaitMilliseconds": 300000,
      "PollMilliseconds": 1000,
      "MaximumObservationAgeMilliseconds": 10000
    }
  }
}
```

For SQL Server use `AppSettings:Datastore=mssql`, `Cdc:Provider=sqlserver`, the
SQL Server setup/connector principals, port `1433`, and `database.names` instead of
`database.dbname`. Set the connector's JDBC `driver.encrypt` and
`driver.trustServerCertificate` properties for the deployment; the
[SQL Server setup](../../../../reference/cdc-documentation/operations-runbook.md#sql-server-setup)
example uses TLS with local certificate trust. The deployment supplies a restricted SQL
login; initial provider setup can map the missing same-name database user. After durable
provider completion, retry is validation-only, as specified by the
[SQL Server provider contract](../../../../reference/design/backend-redesign/design-docs/cdc/cdc-streaming.md#sql-server).
The schema inputs must match the deployed schema, including
extensions. `KafkaBootstrapServers` is the address seen by the worker;
`KafkaAdminBootstrapServers` is reachable from the CLI. Worker identity, offset topic,
heap, image, ports and project must match the selected Compose deployment. The image
digest comes from the shipped qualification record; there is no image override.
The broker-size override's parent directory must already exist and survive restarts.

Environment variables with prefix `DMS_CDC__` override settings in memory. For
example, provide the setup connection through
`DMS_CDC__Cdc__SetupConnectionString`; this connection reaches the selected physical
DMS database as the setup principal. Supply normal Configuration Service credentials through the same
prefix, such as `DMS_CDC__ConfigurationServiceSettings__ClientSecret`. Connector secret
properties must contain externalized references resolved by the worker; literal
connector passwords are rejected. The controller never emits connector payloads.

Under the [managed lifecycle contract](../../../../reference/design/backend-redesign/design-docs/cdc/cdc-streaming.md#controller-managed-lifecycle-and-native-recovery-boundary),
commands emit one JSON result on stdout (also the default without `--json`), with
safe diagnostics and watch passes on stderr. Exit codes: `0` successful operation or
ready observation; `1` rejected/not-ready/unavailable/timed-out operation; `2` invalid
command/configuration input; `130` cancellation. `data` contains the operation's
typed result; `deploymentProfile` explicitly reports disabled local authorization and
`aclIsolationProven: false`. `binding`, when present, is validated scope for downstream command
input, not independent ownership evidence. `validate` never repairs. `status/watch`
can persist terminal incidents and stop affected connectors. `stop` retains all
artifacts; only a fresh verified stop result for every connector permits shared
worker shutdown. `start` requires retained STOPPED state and the managed stop receipt.
`retire` removes only this generation's governed artifacts while infrastructure stays
reachable, and retains source history and shared worker state.

Record-size increases require `increase-record-size --acknowledgement ./increase.json
--confirm-consumer-capacity` together with `--settings`, `--state-path`, and `--json`.
The acknowledgement has `operationId` (a stable UUID reused for retries),
`bindingIdentity` (the complete identity fields from the command result's binding),
`previousMaxRecordBytes`, `requestedMaxRecordBytes`, `requestedProducerBufferBytes`,
`operatorIdentity`, `noConsumers`, and `consumers`. Each consumer entry contains
`deploymentIdentity`, `revision`, `confirmingOwner`, and `evidenceReference`, using
credential-free opaque tokens. Complete identity fields are `deploymentKey`,
`tenantKey`, `dataStoreId`, `instanceKey`, `generation`, `provider`,
`physicalSourceFingerprint`, `connectorName`, and `topicName`.

The operator is responsible for complete consumer inventory and owner evidence of
fetch/deserialization capacity maintained through consumption, or an explicit
`noConsumers: true` with an empty inventory. The CLI does not certify consumers.
Every invocation requires the confirmation flag again; it creates a fresh invocation
ID and confirmation time. Retain the previous settings and the same acknowledgement
scope while retrying a partial rollout. After success, update normal settings to the
new ceilings. Use invocation-local timing overrides if broker recreation needs longer;
do not change wrapper-hashed retained timing settings. The
[record-size procedure](../../../../reference/cdc-documentation/operations-runbook.md#record-size-increase)
contains the complete acknowledgement example and interrupted-rollout retry, including
override cleanup before wrapper use. The same durable broker-size override path is used
for size changes and subsequent worker startup.

Intact binding, journal, source history and provider/offset evidence are required.
There is no adoption, force, import, or physical-source replacement operation. Native
worker/task recovery can consume before revalidation; later containment or readiness
does not certify unsampled continuity. Independently provisioning a new source and
retiring an old one does not certify migration or continuity.

Owning design: [initial enablement](../../../../reference/design/backend-redesign/design-docs/cdc/cdc-streaming.md#enablement-and-initial-readiness-sequence),
[state continuity](../../../../reference/design/backend-redesign/design-docs/cdc/cdc-streaming.md#v1-deployment-state-continuity-and-adoption-deferral),
[native recovery](../../../../reference/design/backend-redesign/design-docs/cdc/cdc-streaming.md#controller-managed-lifecycle-and-native-recovery-boundary),
[record-size increases](../../../../reference/design/backend-redesign/design-docs/cdc/cdc-streaming.md#in-place-record-size-increase),
and [source replacement deferral](../../../../reference/design/backend-redesign/design-docs/cdc/cdc-streaming.md#v1-physical-source-replacement-deferral).


### Bootstrap CDC handoff

Use the complete repository-root [PostgreSQL setup](../../../../reference/cdc-documentation/operations-runbook.md#postgresql-setup)
or [SQL Server setup](../../../../reference/cdc-documentation/operations-runbook.md#sql-server-setup)
procedure for both local and published bootstrap. They cover the protected complete
settings file, separate Configuration Service topology, selected target ID, dedicated new database,
restricted connector principal, schema inputs and initial writer/seed exclusion required
by the [local bootstrap contract](../../../../reference/design/backend-redesign/design-docs/cdc/cdc-streaming.md#local-bootstrap-and-ci).

The bootstrap parameter handoff is:

| Parameter | Purpose |
| --- | --- |
| `-EnableKafkaCdc` | Explicit initial managed CDC opt-in. |
| `-SeparateConfigDatabase` | Required separate Configuration Service topology. |
| `-DataStoreDatabaseName` | Dedicated new DMS database selected with the settings' Configuration Service target. |
| `-CdcSettingsPath` | Protected complete DMS plus CDC input settings. |
| `-CdcBindingStatePath` | Original persistent managed provisioning/controller state root. |
| `-DatabaseEngine` | `postgresql` or `mssql`; the latter uses `Cdc:Provider=sqlserver`. |

Bootstrap snapshots settings under `.bootstrap/cdc-runtime` and stages the selected schema
inputs. Subsequent direct CLI calls use the emitted retained settings/state paths.
Bootstrap rejects `DMS_CDC__` overrides; place its required secrets in the protected input
settings. See [deployment-state preservation](../../../../reference/cdc-documentation/operations-runbook.md#deployment-state)
and [initial-enable retry](../../../../reference/cdc-documentation/operations-runbook.md#initial-enable-retry),
governed by the [state-continuity owner](../../../../reference/design/backend-redesign/design-docs/cdc/cdc-streaming.md#v1-deployment-state-continuity-and-adoption-deferral).
The setup procedures distinguish local `-InfraOnly`, published startup and seed-after-admission.

### Managed stack lifecycle

The [DMS E2E opt-in](../../../../reference/cdc-documentation/operations-runbook.md#dms-e2e-setup)
and [SQL Server variant](../../../../reference/cdc-documentation/operations-runbook.md#sql-server-e2e-variant)
provide exact repository-root `setup-local-dms.ps1` and `build-dms.ps1 E2ETest` examples.
Both accept `-EnableKafkaCdc`, `-CdcSettingsPath` and `-CdcBindingStatePath`; their
settings must select the actual `E2E_DATABASE_NAME`, schema and Configuration Service target together.
This setup wiring does not qualify the separate
[API-driven message scenarios](../../../../reference/design/backend-redesign/epics/19-cdc-kafka/06-e2e-kafka-scenarios.md)
or add CDC to [Instance Management E2E](../../tests/EdFi.InstanceManagement.Tests.E2E/README.md#cdc-support).

The local and published bootstrap wrappers and `start-*-dms.ps1` primitives use retained
`.cdc-deployments/<project>.json` inventory for established deployments. Under the
[managed lifecycle contract](../../../../reference/design/backend-redesign/design-docs/cdc/cdc-streaming.md#controller-managed-lifecycle-and-native-recovery-boundary),
the wrappers own whole-worker shutdown/startup; direct `cdc start-worker` is only the
infrastructure building block. Use the procedure for each intent:

| Intent | Procedure |
| --- | --- |
| Stop infrastructure with volumes retained, then resume | [Managed shutdown/startup](../../../../reference/cdc-documentation/operations-runbook.md#managed-lifecycle) (`-d` and subsequent startup on the same wrapper). |
| Inspect or restart one intact connector | [Established validation](../../../../reference/cdc-documentation/operations-runbook.md#established-validation) and [restart/resume](../../../../reference/cdc-documentation/operations-runbook.md#intact-restart). |
| Diagnose native recovery or an unverified stop | [Native recovery/incomplete shutdown](../../../../reference/cdc-documentation/operations-runbook.md#native-recovery). |
| Retire one generation | [Guarded retirement](../../../../reference/cdc-documentation/operations-runbook.md#generation-retirement). |
| Delete shared stack volumes | [Destructive stack/E2E teardown](../../../../reference/cdc-documentation/operations-runbook.md#stack-teardown) (`-d -v` on either bootstrap wrapper; separate E2E teardown entry point). |

Ordinary lifecycle and direct retirement retain original settings. Stack teardown may
remove eligible inventoried generated settings, while source history, custom settings
and protected roots remain. Teardown is governed by the
[binding lifecycle owner](../../../../reference/design/backend-redesign/design-docs/cdc/cdc-streaming.md#deployment-owned-cdc-target-and-physical-source-binding);
it does not establish internal-only publication history or continuity-preserving replacement.
