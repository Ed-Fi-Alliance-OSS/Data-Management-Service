# Data Management Service End to End Tests

This is a suite of end-to-end tests that cover the Ed-Fi Resources, Descriptors, and
Discovery API surface. They run against a locally-built DMS container stack that must be
rebuilt to stay in sync with the codebase, or against a locally-debugged API instance.

> [!NOTE]
> **No hot reload.** The effective schema is fixed at provisioning. After any ApiSchema
> change, reprovision a fresh database and restart DMS — see the
> [Relational Backend Developer Guide](../../../../docs/RELATIONAL-BACKEND.md). The full
> stack setup is documented in [`eng/docker-compose/README.md`](../../../../eng/docker-compose/README.md).

## Prerequisites

- Docker running (Docker Engine with the Compose plugin, or Docker Desktop);
  `docker ps` and `docker compose version` must succeed in the test session
- PowerShell Core (`pwsh`) 7.0 or higher
- .NET 10.0 SDK

On Linux with Docker Engine, check `systemctl status docker --no-pager`; if stopped, start
it with `sudo systemctl start docker`. Docker Desktop is not required. Verify `docker ps`
succeeds in the test session after starting the engine.

## Running the tests

All commands below are run **from the repository root** through the public `build-dms.ps1`
`E2ETest` target. That target starts the `dms-local` Docker stack, resets and provisions the
relational E2E database for the selected engine, restarts DMS, runs the tests, and writes a
`.trx` result to `./TestResults`. `-SkipDockerBuild` reuses the already-built local images
(`ed-fi-api-local`, `ed-fi-api-config-local`). Use it only when those images already contain
the changes being tested; omit it to rebuild after changing containerized code. The examples
below assume current images are available.

The suite is engine-aware. `-DatabaseEngine` defaults to `postgresql`; pass `mssql` to run the
same public entry point against SQL Server. The `-DatabaseEngine mssql` value composes the
`eng/docker-compose/.env.mssql` overlay onto `-EnvironmentFile` and swaps `mssql.compose.yml` for
`postgresql.compose.yml`; the SQL Server stack is relational-only (no Kafka / OpenSearch).

### PostgreSQL (default engine)

```pwsh
# Default engine (PostgreSQL), self-contained identity, standard DS 5.2 suite. The exclusion filter
# drops the unsharded @StandardVersion-6_1 scenarios and the separately configured DocumentCache
# fixture (run those with the focused commands below), plus the SQL Server-only @MssqlOnly variants:
pwsh ./build-dms.ps1 E2ETest -Configuration Release -SkipDockerBuild -IdentityProvider self-contained -EnvironmentFile './.env.e2e' -TestFilter '(Category!=@StandardVersion-6_1)&(Category!=@DocumentCacheHostedHappyPath)&(Category!=@MssqlOnly)'

# Explicit engine is equivalent to the default:
pwsh ./build-dms.ps1 E2ETest -Configuration Release -SkipDockerBuild -DatabaseEngine postgresql -IdentityProvider self-contained -EnvironmentFile './.env.e2e' -TestFilter '(Category!=@StandardVersion-6_1)&(Category!=@DocumentCacheHostedHappyPath)&(Category!=@MssqlOnly)'
```

### SQL Server (MSSQL)

```pwsh
# SQL Server, self-contained identity, standard DS 5.2 suite. As above, exclude the DS 6.1-only
# scenarios, the separately configured DocumentCache fixture and the PostgreSQL-only
# @PostgresqlOnly variants:
pwsh ./build-dms.ps1 E2ETest -Configuration Release -SkipDockerBuild -DatabaseEngine mssql -IdentityProvider self-contained -EnvironmentFile './.env.e2e' -TestFilter '(Category!=@StandardVersion-6_1)&(Category!=@DocumentCacheHostedHappyPath)&(Category!=@PostgresqlOnly)'

# SQL Server, self-contained identity, bounded representative cross-section plus the @MssqlOnly
# engine variants (the PR-gated signal):
pwsh ./build-dms.ps1 E2ETest -Configuration Release -SkipDockerBuild -DatabaseEngine mssql -IdentityProvider self-contained -EnvironmentFile './.env.e2e' -TestFilter '(Category=@MssqlRepresentative|Category=@MssqlOnly)&(Category!=@PostgresqlOnly)'

# SQL Server, Keycloak identity, same representative set, then the Configuration Service's
# education-organization projection reader against the same stack (as CI runs it):
pwsh ./build-dms.ps1 E2ETest -Configuration Release -SkipDockerBuild -DatabaseEngine mssql -IdentityProvider keycloak -EnvironmentFile './.env.e2e' -TestFilter '(Category=@MssqlRepresentative|Category=@MssqlOnly)&(Category!=@PostgresqlOnly)' -RunDmsProjectionReaderKeycloakE2E
```

### Projection reader under Keycloak

`-RunDmsProjectionReaderKeycloakE2E` is accepted only by `E2ETest` with `-IdentityProvider keycloak`;
any other combination is refused before anything starts. After the DMS E2E tests pass, while the
stack is still up and in the same identity and test-process context, it runs the `KeycloakReader`
category of `src/config/tests/EdFi.DmsConfigurationService.Tests.DmsProjectionE2E`: the production
Configuration Service reader, with a single-tenant credential, reading through Discovery's
`urls.oauth` and `urls.educationOrganizationProjection` and checking that Keycloak issued every
page's token. The fixture registers its own data store, vendor, claim set and applications and
removes them afterwards. Its inputs (`KEYCLOAK_READER_E2E_*`) are set from the same values the E2E
test process receives and restored afterwards.

The run writes `TestResults/EdFi.DmsConfigurationService.Tests.DmsProjectionE2E.keycloak.trx`, and
`Assert-DmsProjectionReaderKeycloakTrxResults` fails the target unless all five named tests of the
fixture passed and every test passed. It prints
`DMS projection reader Keycloak E2E: <n> of 5 named live tests passed.` In CI the keycloak entry of
`run-e2e-tests-mssql` passes the switch, fails if that line is missing from the sanitized setup log
(and echoes it when present), and uploads the sanitized TRX.

The standard suite's own projection scenario, `Features/General/EducationOrganizationProjection.feature`
(`@e2e-ci-shard-2 @MssqlRepresentative`), reads the projection through the same Discovery URLs with
a projection-only credential (200) and a resource-only one (403), so it runs in both SQL Server
entries and in PostgreSQL shard 2.

### Filtered and version-coupled runs

Any run can be narrowed with `-TestFilter 'Category=@<tag>'`. Common tags:

| Filter                              | Selects                                                                 |
| ----------------------------------- | ----------------------------------------------------------------------- |
| `Category!=@StandardVersion-6_1`    | The full DS 5.2 suite. A bare no-filter run also selects the unsharded DS 6.1 scenarios, which require a DS 6.1 stack and fail on the default DS 5.2 provisioning, so exclude them as shown. |
| `Category=@e2e-ci-shard-1` … `-4`   | One of the four DS 5.2 CI shards.                                        |
| `Category=@MssqlRepresentative`     | The bounded SQL Server representative cross-section (a subset of DS 5.2).|
| `Category!=@MssqlOnly`              | Excludes the SQL Server-only variant of an engine-paired scenario. Every PostgreSQL run adds it. |
| `Category!=@PostgresqlOnly`         | Excludes the PostgreSQL-only variant of an engine-paired scenario. Every SQL Server run adds it. |
| `Category=@StandardVersion-6_1`     | The DS 6.1 version-coupled scenarios (XSD metadata, Discovery, and a datastore round-trip smoke that proves a public data-plane request reaches the DS 6.1 datastore); run only against a DS 6.1 stack (`-DataStandardVersion 6.1`). |
| `Category=@DocumentCacheHostedHappyPath` | The hosted DocumentCache fixture; run only with `-EnvironmentOverlayFile './.env.document-cache.e2e'`. |
| `Category=@TokenContractProxy` | DMS-1606 provider-response fixtures; run only through the dedicated proxy launcher below. |
| `Category=@TokenContractQualified` | DMS-1606 root and qualified token-route controls; run only through the dedicated proxy launcher below. |

Ordinary `E2ETest` runs, including runs with explicit filters, exclude `@TokenContractProxy` and
`@TokenContractQualified`. These scenarios intentionally fail with launcher guidance if selected
without their test-only proxy, and they are excluded from the ordinary CI shards.

### DMS-1606 OAuth token error contract

The provider-failure fixtures use a closed test-only proxy. It forwards ordinary client IDs to the
selected real identity provider and returns fixed responses only for the reserved `dms1606-*`
fixture IDs. The launcher builds and starts that proxy on the existing `dms` Docker network, derives
an endpoint-only overlay, runs the token contract scenarios, retains a separate TRX file for the
root and qualified route passes, then removes only its Compose project resources and restarts DMS
with the original environment. It never removes the shared `dms` network.

The launcher holds an exclusive file handle for the run, including cleanup. Its `active.lock`
file remains on disk; file existence does not indicate an active run. Normal exit or forced
termination releases ownership, so the next launcher can reuse the file. Do not delete it while
a launcher is running.

```pwsh
pwsh ./eng/docker-compose/tests/oauth-token-contract/Invoke-TokenContractE2E.ps1 `
  -IdentityProvider self-contained `
  -DatabaseEngine postgresql `
  -EnvironmentFile './.env.e2e' `
  -Configuration Release
```

Use `-IdentityProvider keycloak` to exercise the Keycloak endpoint, or `-DatabaseEngine mssql` for
the SQL Server lane. The launcher accepts `-SkipDockerBuild` and `-UsePrebuiltOutput` when the local
DMS and configuration service artifacts/images are already prepared. Docker, Compose, PowerShell 7,
and the .NET 10 SDK are required. Results are retained as
`TestResults/token-contract-root.trx` and `TestResults/token-contract-qualified.trx`.

```pwsh
# Data Standard 6.1 focused run (add -DataStandardVersion 6.1). The DS 6.1 PostgreSQL lane
# also needs a Kafka host entry (see the CI workflow); the MSSQL DS 6.1 stack is relational-only
# and needs none.

# PostgreSQL, DS 6.1:
pwsh ./build-dms.ps1 E2ETest -Configuration Release -SkipDockerBuild -IdentityProvider self-contained -EnvironmentFile './.env.e2e' -DataStandardVersion 6.1 -TestFilter '(Category=@StandardVersion-6_1)&(Category!=@MssqlOnly)'

# SQL Server, DS 6.1:
pwsh ./build-dms.ps1 E2ETest -Configuration Release -SkipDockerBuild -DatabaseEngine mssql -IdentityProvider self-contained -EnvironmentFile './.env.e2e' -DataStandardVersion 6.1 -TestFilter '(Category=@StandardVersion-6_1)&(Category!=@PostgresqlOnly)'
```

### DMS-1677 API Publisher Reader survey access (DS 6.1)

`Features/Authorization/PublisherReaderSurveys61.feature` (`@DMS1677 @StandardVersion-6_1`) proves that
the **shipped** `EdFiAPIPublisherReader` claim set reads the nine DS 6.1 survey-domain resources and their
change queries by namespace, and cannot write them. The fixture graph is written through the API by the
shipped `SeedLoader` and `EdFiSandbox` claim sets in one authorized namespace
(`uri://ed-fi.org/DMS1677/Allowed`) and one excluded namespace (`uri://ns2.org/DMS1677/Denied`); the Reader
is never imported or redefined. The feature is tagged `@reset-data-before-scenario`, so every scenario and
outline row starts from an empty data store. It needs a DS 6.1 stack (`-DataStandardVersion 6.1`) whose CMS
catalog carries the Reader `Read` and `ReadChanges` assignment on `surveyDomain`: a catalog that was populated from an older source does not pick
it up by rebuilding, only through migration `0043`, so use a freshly provisioned catalog. Rebuild the
images after changing containerized code; do not pass `-SkipDockerBuild` in that case.

```pwsh
# PostgreSQL, DS 6.1:
pwsh ./build-dms.ps1 E2ETest -Configuration Release -DatabaseEngine postgresql -IdentityProvider self-contained -EnvironmentFile './.env.e2e' -DataStandardVersion 6.1 -TestFilter '(Category=@DMS1677)&(Category=@StandardVersion-6_1)&(Category!=@MssqlOnly)'

# SQL Server, DS 6.1:
pwsh ./build-dms.ps1 E2ETest -Configuration Release -DatabaseEngine mssql -IdentityProvider self-contained -EnvironmentFile './.env.e2e' -DataStandardVersion 6.1 -TestFilter '(Category=@DMS1677)&(Category=@StandardVersion-6_1)&(Category!=@PostgresqlOnly)'
```

Each run must report a nonzero scenario count covering all nine routes for E01–E05 and E07. The
migration tests in the Configuration Service backend integration projects establish delivery to an
already-populated catalog; these scenarios establish that the real API consumes the result. Operational
upgrade guidance lives in `docs/CLAIMS-LOADING-GUIDE.md`.

#### DS 5.2 inheritance

`Features/Authorization/PublisherReaderSurveys52.feature` (`@DMS1677 @DMS1677Ds52`, shard 3, SQL Server
representative) proves the unchanged DS 5.2 hierarchy already gives the shipped Reader the same behavior on
the six core survey routes and the two `tpdm` person-target association routes (no aggregate response and no
evaluation chain exist in DS 5.2). It runs on the default DS 5.2 stack and is expected to pass without a RED
phase. Run it after building the E2E project so the generated feature code is current:

```pwsh
pwsh ./build-dms.ps1 E2ETest -Configuration Release -DatabaseEngine postgresql -IdentityProvider self-contained -EnvironmentFile './.env.e2e' -TestFilter '(Category=@DMS1677Ds52)&(Category!=@StandardVersion-6_1)&(Category!=@MssqlOnly)'
pwsh ./build-dms.ps1 E2ETest -Configuration Release -DatabaseEngine mssql -IdentityProvider self-contained -EnvironmentFile './.env.e2e' -TestFilter '(Category=@DMS1677Ds52)&(Category!=@StandardVersion-6_1)&(Category!=@PostgresqlOnly)'
```

Each run must report 42 executed scenarios.

The hosted DocumentCache fixture has an explicit environment overlay so ordinary E2E runs retain
the production default of disabled read acceleration:

```pwsh
pwsh ./build-dms.ps1 E2ETest -Configuration Release -SkipDockerBuild -IdentityProvider self-contained -EnvironmentFile './.env.e2e' -EnvironmentOverlayFile './.env.document-cache.e2e' -TestFilter 'Category=@DocumentCacheHostedHappyPath'
```

The DocumentCache filter writes
`TestResults/EdFi.DataManagementService.Tests.E2E.e2e-document-cache.trx`. The
`@MssqlRepresentative` and `@StandardVersion-6_1` filters carry no shard and write
`...E2E.filtered.trx`; a shard filter writes `...E2E.e2e-shard-<N>.trx`.

> [!IMPORTANT]
> A filtered run only matches scenarios whose tags are compiled into the current Release test
> assembly. After editing feature-file tags, run `build-dms.ps1 Build` (or drop `-SkipDockerBuild`)
> before a filtered run, otherwise `Category=@MssqlRepresentative` can match zero tests against a
> stale assembly.

### Debugging against a locally-run API

To debug the API while running the tests, change `ApiUrl` in `SearchContainerSetup.cs` to
`http://localhost:5198/` and run `EdFi.DataManagementService.Frontend.AspNetCore` in debug mode.

Set `AppSettings__DmsLogFilePath` for the test process to the absolute path of the running
API's current JSON log file (the default file sink writes `logs/.log` with a daily date suffix).
Token error assertions use this file instead of Docker logs to verify response-to-log
correlation. The file must exist and remain the active log file during the run; update the path
after daily rollover. Leave the setting unset for the normal container workflow.

> [!WARNING]
> Your database tables are truncated after each feature file runs. Double-check your
> `DatabaseConnection` in `appsettings.json` and be aware of this before you run the tests.

## Local and CI support matrix

The `build-dms.ps1` public entry points can run any combination below locally. The **Required
PR lane** column names the job in
[`.github/workflows/on-dms-pullrequest.yml`](../../../../.github/workflows/on-dms-pullrequest.yml)
that runs that combination on every DMS-relevant pull request (a subset of what is runnable
locally); combinations without a named lane are locally-runnable only. The Instance Management
suite rows are documented in its own
[README](../EdFi.InstanceManagement.Tests.E2E/README.md).

| Suite    | Engine     | Identity        | Data Standard / filter                 | Required PR lane                             |
| -------- | ---------- | --------------- | -------------------------------------- | -------------------------------------------- |
| Standard | PostgreSQL | self-contained  | DS 5.2 full (shards `@e2e-ci-shard-1..4`), excluding `@MssqlOnly` | `run-e2e-tests`                              |
| Standard | PostgreSQL | self-contained  | DS 6.1 `@StandardVersion-6_1`, excluding `@MssqlOnly` | `run-e2e-tests-ds61`                         |
| Standard | PostgreSQL | self-contained  | `@CursorPartitionSizing`, excluding `@MssqlOnly` | `run-e2e-tests-partition-sizing`             |
| Standard | SQL Server | self-contained  | `@MssqlRepresentative` or `@MssqlOnly`, excluding `@PostgresqlOnly` | `run-e2e-tests-mssql`                        |
| Standard | SQL Server | keycloak        | `@MssqlRepresentative` or `@MssqlOnly`, excluding `@PostgresqlOnly`; then the projection reader (`-RunDmsProjectionReaderKeycloakE2E`) | `run-e2e-tests-mssql`                        |
| Standard | SQL Server | self-contained  | DS 6.1 `@StandardVersion-6_1`, excluding `@PostgresqlOnly` | `run-e2e-tests-mssql-ds61`                   |
| Standard | PostgreSQL | keycloak        | any, excluding `@MssqlOnly`            | _(locally runnable; not a required PR lane)_ |
| Standard | SQL Server | self-contained  | DS 5.2 full, excluding `@PostgresqlOnly` | _(locally runnable; not a required PR lane)_ |
| Instance | PostgreSQL / SQL Server | self-contained | `@instance-management-ci-shard-1/2` | `run-instance-management-e2e-tests` / `run-instance-management-e2e-tests-mssql`; the PostgreSQL-only identity plugin slice (`@instance-management-identity-plugin`) runs in `run-instance-management-identity-plugin-e2e-tests` |

`e2e-summary` aggregates the four standard DMS E2E lanes and, with the other required jobs,
feeds the single required `dms-ci-gate` status check. The scheduled full DS 6.1 and smoke
workflows are owned elsewhere and are not part of this suite. Template restore / API-SDK smoke
coverage is owned by separate DMS-1289 workflows and is not part of these lanes.

## Direct `setup` and direct `dotnet test`

`build-dms.ps1 E2ETest` is the supported path. For interactive debugging you can prepare only
the stack and then run `dotnet test` yourself, but the test process configuration must align
with the running, provisioned stack.

For ordinary direct runs, include `(Category!=@TokenContractProxy)&(Category!=@TokenContractQualified)`
in `--filter`, combined with the engine exclusions above. Direct `dotnet test` does not apply the
build script's fixture exclusions. Use the dedicated launcher for provider-fixture scenarios.

The setup wrapper starts infra + Configuration Service, configures the E2E data store,
provisions the E2E database, and starts DMS:

```pwsh
pwsh src/dms/tests/EdFi.DataManagementService.Tests.E2E/setup-local-dms.ps1 -DatabaseEngine <postgresql|mssql> -EnvironmentFile './.env.e2e'
```

A direct `dotnet test` then reads its configuration from `appsettings.json` plus environment
variables. The engine, database name, and both connection strings must match the stack the
setup created. The relevant configuration keys (settable as `AppSettings__<Name>` environment
variables — **names only; never commit or echo credential values**) are:

- `AppSettings__DatabaseEngine` — `postgresql` (default) or `mssql`.
- `AppSettings__DataStoreDatabaseName` — the provisioned E2E database (default `edfi_datamanagementservice_e2e`).
- `AppSettings__DataStoreAdminConnectionString` — host-side admin connection used to reset the database between feature files.
- `AppSettings__DataStoreConnectionString` — the data-store connection the registered application uses.
- `AppSettings__DmsContainerName` — the running DMS container the representation-restamp scenarios
  copy the API schema out of and stop/start (default `ed-fi-api`, the local-image name). Leave it
  unset for the setup paths above; `build-dms.ps1 E2ETest` sets it from the image mode, which is
  `dms-published-dms-1` under `-UsePublishedImage`. A name with no matching container fails the
  scenario immediately on `docker cp`, reporting the operation, the name, the exit code, and both
  Docker streams.

The representation-restamp scenarios share one database and the E2E DMS container runs no
DocumentCache projector, so the harness keeps them isolated from each other: each scenario reads
`dms.DocumentCacheState` (lifecycle and cache-ahead latch) after stopping DMS and before changing
it, and cleanup restores both values, so the database returns to the seeded `Disabled` state and a
Disabled restamp never orphans a work row for the next Tracking drain. The Tracking drain completes
as soon as the scenario's own document is projected and only reports any foreign work rows still
queued. Setup (`ProjectorSetup`) and the drain (`OrdinaryDrain`) run under separate two-minute
budgets; a timeout names the phase, and a drain failure carries the page tallies, the queued rows
marked own or foreign, and the projector's per-document failure diagnostics. A drain that pages
twenty times in a row without acknowledging anything fails fast with the same diagnostics.

If the engine or database name does not match the provisioned stack, the run fails fast at
setup (an engine/schema mismatch surfaces as an `EffectiveSchemaHash` mismatch and all
data-plane requests return 503).

## Environment files and engine variable names (names, not values)

The Docker-compose environment file supplies the containerized stack's settings. The default is
[`eng/docker-compose/.env.e2e`](../../../../eng/docker-compose/.env.e2e); `-DatabaseEngine mssql`
composes [`eng/docker-compose/.env.mssql`](../../../../eng/docker-compose/.env.mssql) on top of
it. The engine-specific database, credential, and port variable **names** you may need to align
for a custom stack (never their values) are:

| Scope       | PostgreSQL                                                    | SQL Server                      |
| ----------- | ------------------------------------------------------------ | ------------------------------- |
| Database    | `POSTGRES_DB_NAME`                                           | `MSSQL_DB_NAME`                 |
| Credentials | `POSTGRES_PASSWORD` (user `POSTGRES_USER`, default `postgres`) | `MSSQL_SA_PASSWORD` (user `sa`) |
| Host port   | `POSTGRES_PORT` (default `5435`)                            | `MSSQL_PORT` (default `1435`)   |

Shared, engine-neutral names: `DMS_DATASTORE` (engine selector, `postgresql` / `mssql`),
`E2E_DATABASE_NAME` (the E2E database the reset/provision step targets), `SCHEMA_PACKAGES` (the
ApiSchema packages baked into the provisioned database), and `DATABASE_CONNECTION_STRING_ADMIN`
(admin connection used for provisioning, in the selected engine's connection-string format).

> [!WARNING]
> The tracked `.env.e2e` / `.env.mssql` files contain **local test credentials**. Never copy
> their secret values into documentation, logs, or shared artifacts.

## Diagnostics and logging

- For local images, verify the running DMS engine with
  `docker inspect ed-fi-api --format '{{range .Config.Env}}{{println .}}{{end}}' | rg '^AppSettings__Datastore='`.
  Expect `AppSettings__Datastore=postgresql` or `AppSettings__Datastore=mssql` for the selected
  engine. For published images, substitute the DMS container name listed below.
- Test logs are written to the console and to the file system per `appsettings.json`. The API
  container logs are appended to the same file-system log at the end of the run before the
  container is destroyed; search for `API stdout logs`.
- The **SQL Server** CI lanes capture the full `build-dms.ps1` setup/provisioning/test output to
  a per-job diagnostic file (never streamed to the console), snapshot each container's logs to
  files, and produce the `.trx` result plus timing artifacts. Those lanes run
  [`eng/ci/sanitize-e2e-artifacts.ps1`](../../../../eng/ci/sanitize-e2e-artifacts.ps1) — redacting
  connection-string passwords, tokens, client keys/secrets, and Authorization headers — and gate
  every reporter, artifact upload, and console display on the sanitizer step succeeding.
- The existing **PostgreSQL** standard and DS 6.1 lanes upload their captured container logs and
  report their `.trx`/timing artifacts directly; they do **not** run that sanitizer step.
- **Regardless of engine, raw local diagnostics (container logs, TRX, setup output) may contain
  connection strings, tokens, or client secrets — sanitize them before sharing.** Inspect a
  running stack with `docker logs <container>`; the containers are `ed-fi-api` (DMS),
  `ed-fi-api-config-service` (Configuration Service), and `dms-postgresql` or `dms-mssql` (the
  datastore). Never echo raw credentials from these logs.

## Teardown and cleanup

Each `build-dms.ps1 E2ETest` run resets and provisions the `dms-local` stack for its engine, so
back-to-back runs are self-cleaning. To tear the stack down explicitly, use the engine-aware
wrapper with the **same engine** you started it with. Its `-EnvironmentFile` defaults to
`.env.e2e` (resolved against `eng/docker-compose`); pass the same custom file if you used one:

```pwsh
# PostgreSQL:
pwsh ./src/dms/tests/EdFi.DataManagementService.Tests.E2E/teardown-local-dms.ps1 -DatabaseEngine postgresql -EnvironmentFile '.env.e2e'

# SQL Server:
pwsh ./src/dms/tests/EdFi.DataManagementService.Tests.E2E/teardown-local-dms.ps1 -DatabaseEngine mssql -EnvironmentFile '.env.e2e'
```

The wrapper delegates to the project-scoped `start-local-dms.ps1 -d -v` and
`start-published-dms.ps1 -d -v` primitives, so it cleans up both the `dms-local` project and the
`dms-published` project that `E2ETest -UsePublishedImage` creates, without needing to be told
which image mode ran (a down for a project the run never created is a no-op). Those Docker
Compose projects are the sole authority for which containers, networks, and volumes are removed,
and only the two known locally-built images are additionally removed by exact name. It never
touches unrelated containers, volumes, or databases.

> [!TIP]
> Switching branches or changing DMS debugging code invalidates the running stack. Tear down
> and run `E2ETest` without `-SkipDockerBuild` to rebuild the images and reprovision a fresh
> database, or you will silently test a stale build. Direct test runs can leave data behind;
> tear down and set up again if repeated runs behave inconsistently.

## Test authoring (Reqnroll)

This project uses [Reqnroll](https://reqnroll.net/) (an open-source SpecFlow successor). Install
the [Reqnroll extension for Visual Studio](https://marketplace.visualstudio.com/items?itemName=Reqnroll.ReqnrollForVisualStudio2022)
(the SpecFlow extension also works for syntax highlighting), or for VS Code the
[Cucumber extension](https://marketplace.visualstudio.com/items?itemName=CucumberOpen.cucumber-official),
to add tests and browse to step definitions.

Scenarios use Gherkin _Given_/_When_/_Then_ syntax and should read non-technically so the intent
is clear without knowing the implementation. The `Hooks` folder contains the environment and
Playwright setup/teardown.

## Troubleshooting

- **Failures before API requests.** Check container logs and health checks for environment
  failures, including missing shell tools used by health checks, before diagnosing API behavior.
- **A filtered run reports "No test matches the given testcase filter".** The Release test
  assembly predates the feature-file tags. Run `build-dms.ps1 Build` (or drop `-SkipDockerBuild`)
  first so the current `@MssqlRepresentative` / other tags are compiled in.
- **All data-plane requests return 503 / `EffectiveSchemaHash` mismatch.** The provisioned
  database schema and the DMS runtime schema differ (often a `SCHEMA_PACKAGES` or engine
  mismatch). Tear down and rerun `E2ETest` so the database is reprovisioned to match the image.
  Both setup paths try to catch this before any scenario runs, and they catch different things.
  `build-dms.ps1 E2ETest` compares the provisioned and runtime schema **hashes** and fails with
  `E2E setup mismatch: ...`. The direct `setup-local-dms.ps1` compares the started container's schema
  **settings** against the selected environment file and fails with `DMS E2E setup mismatch: ...`;
  that gate catches settings divergence, not every possible hash divergence. Both wrappers also run
  each Docker phase inside a guard that removes `USE_API_SCHEMA_PATH`, `API_SCHEMA_PATH`, and
  `SCHEMA_PACKAGES` from the process, so the selected `-EnvironmentFile` is authoritative and an
  ambient value cannot reach Compose. A blank or `false` value for one of those three in your shell
  is one way to reach this symptom — confirmed by construction from Compose's documented precedence
  rather than diagnosed from a particular incident — and it is not the only way. To point a run at a
  different package surface, select a different `-EnvironmentFile`; ambient overrides of those three
  names are deliberately not a supported channel here. The mechanism is explained in full in
  `eng/docker-compose/dms-schema-environment.psm1`.
- **SQL Server stack fails to start or is unhealthy.** Treat an unavailable or unhealthy
  `dms-mssql` container as an infrastructure failure, not a test result — inspect
  `docker logs dms-mssql` and the container's health, and confirm the `1435` host port is free.
- **`NODE_OPTIONS` errors.** The `E2ETest` target clears `NODE_OPTIONS` for the test process.
  For direct runs, clear it if Playwright reports an unsupported Node option, for example
  `env -u NODE_OPTIONS dotnet test ...` on Linux.
- **Container names/ports.** DMS `ed-fi-api` (`8080`), Configuration Service
  `ed-fi-api-config-service` (`8081`), PostgreSQL `dms-postgresql` (`5435`), SQL Server
  `dms-mssql` (`1435`), Swagger UI `ed-fi-api-swagger-ui` (`8082`), Keycloak `dms-keycloak`.
  Those are the local-image names. Only `local-dms.compose.yml` sets `container_name`, so under
  `-UsePublishedImage` Compose names the DMS container after the project and service instead:
  `dms-published-dms-1`.
- **Custom database names.** If you override `E2E_DATABASE_NAME` (or the connection strings),
  keep the setup, provisioning, and test-process values aligned to the same database, or the
  reset/provision step targets a different database than the test run.
