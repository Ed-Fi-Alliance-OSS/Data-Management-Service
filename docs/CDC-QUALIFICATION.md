# CDC controller qualification evidence

This index covers [E19-S04 / DMS-1323](../reference/design/backend-redesign/epics/19-cdc-kafka/04-bootstrap-enable-kafka-cdc.md) and [E19-S05 / DMS-1324](../reference/design/backend-redesign/epics/19-cdc-kafka/05-message-contract-tests.md).
Contract IDs refer to the owning [CDC design](../reference/design/backend-redesign/design-docs/cdc/cdc-streaming.md).
They describe the evidence below, not a claim that this story qualifies every behavior in each invariant.

| Suite / CI lane | Story-owned evidence | Relevant design contracts |
| --- | --- | --- |
| [CDC unit tests](../src/dms/backend/EdFi.DataManagementService.Backend.Cdc.Tests.Unit), [SchemaTools CDC tests](../src/dms/clis/EdFi.DataManagementService.SchemaTools.Tests.Unit), offline CDC integration / `Contract` | Controller ordering, durable intent, guarded mutations, transport contracts, cancellation, sanitized results and command dispatch | CDC-INV-09, 10, 11, 12, 15 |
| [PostgreSQL admission](../src/dms/backend/EdFi.DataManagementService.Backend.Cdc.Tests.Integration/CdcPostgresqlAdmissionTests.cs), [SQL Server admission](../src/dms/backend/EdFi.DataManagementService.Backend.Cdc.Tests.Integration/CdcMssqlAdmissionTests.cs) / provider lanes | Actual CREATE receipts, emitted DDL, projection prerequisites, binding-before-activation, provider capture, interrupted registration, fresh barrier/lag and writer handoff | CDC-INV-01, 06, 09, 10, 12 |
| [Managed lifecycle](../src/dms/backend/EdFi.DataManagementService.Backend.Cdc.Tests.Integration/CdcManagedLifecycleTests.cs) / both providers | Verified stopped startup, intact-state restart, missing/corrupt provenance, source replacement rejection, terminal containment, interrupted retirement and shared-artifact preservation | CDC-INV-09, 11, 12 |
| [Native recovery](../src/dms/backend/EdFi.DataManagementService.Backend.Cdc.Tests.Integration/CdcNativeRecoveryTests.cs) / both providers | Real worker crash, task failure/reassignment, incomplete shutdown, stale telemetry invalidation and fresh validation. Observed publication before revalidation does **not** certify continuity during the gap | CDC-INV-09, 10, 11, 15 |
| [Telemetry qualification](../src/dms/backend/EdFi.DataManagementService.Backend.Cdc.Tests.Integration/CdcConnectorTelemetryQualificationTests.cs) / both providers | Shipped exporter image, current lag, connector/task correlation and replacement of prior task/JVM measurements | CDC-INV-09, 10, 15 |
| [Kafka policy](../src/dms/backend/EdFi.DataManagementService.Backend.Cdc.Tests.Integration/CdcKafkaPolicyTests.cs) / `Kafka` | Authorization-enabled three-broker RF3/ISR2 policy, worker-only shared offsets, positive/negative consumer and producer probes, wildcard/prefix leakage, inspection authority, safe reconciliation and governed cleanup. A separate authorization-disabled case supplies local-policy evidence only | CDC-INV-07 (capacity/retention policy only), 12 |
| [Packaged publication history](../src/dms/clis/EdFi.DataManagementService.DocumentCacheAdmin.Tests.Integration/CdcPublicationHistoryTests.cs) / both providers | Published SchemaTools source-history-only and initial-CDC provisioning; non-CDC enablement rejection with empty or previously written sources; published DocumentCacheAdmin history-gated commands, durable rejection and both winners of concurrent reservation/administration | CDC-INV-12, 14 |
| [Absent-connector retirement](../src/dms/backend/EdFi.DataManagementService.Backend.Cdc.Tests.Integration/CdcRetirementOffsetStoreTests.cs) / both providers | Pre-registration provider cleanup using production REST/Kafka adapters; actual pinned-worker offset keys, retained-offset rejection, exact tombstones and unchanged shared storage. Kafka policy qualification also checks existing administrator authority, denied access, unchanged ACLs and no new consumer groups | CDC-INV-12 |
| [Provider artifact cleanup](../src/dms/backend/EdFi.DataManagementService.Backend.Cdc.Tests.Integration/CdcArtifactCleanupProviderTests.cs) / provider history jobs | Live provider absence, retry, ownership rejection and peer preservation, using the same isolated admin servers | CDC-INV-12 |
| [Record-size rollout](../src/dms/backend/EdFi.DataManagementService.Backend.Cdc.Tests.Integration/CdcRecordSizeIncreaseTests.cs), [producer recovery](../src/dms/backend/EdFi.DataManagementService.Backend.Cdc.Tests.Integration/CdcRecordSizeIncreaseTests.Producer.cs) / both providers | Scoped consumer/no-consumer attestation, seven interruption boundaries, renewed confirmation, ordered live capacity alignment, retained over-budget record recovery without offset reset | CDC-INV-07 (operational capacity only), 11, 12, 14 |
| [Compose persistence](../src/dms/backend/EdFi.DataManagementService.Backend.Cdc.Tests.Integration/CdcComposePersistenceTests.cs) / both provider RecordSize jobs | Shipped broker/worker services and named data volume; verified stop and non-destructive Compose down/up; acknowledged increase through the production Compose broker-size adapter. Fresh broker startup and current-image broker recreation retain cluster/topic identity, public sentinel, connector configuration, storage metadata and committed source offsets, followed by fresh readiness validation | CDC-INV-07 (operational capacity only), 11, 12 |
| [CDC wrapper tests](../eng/docker-compose/tests) (`Cdc*.Tests.ps1`) / `Contract` | Bootstrap, E2E, worker startup, stop/start and destructive cleanup ordering; explicit provider/environment/state-root forwarding | CDC-INV-01, 10, 12 |
| [Message and consumer contracts](../src/dms/backend/Fixtures/cdc/message-contract/README.md) / `Contract` and both provider `MessageContract` jobs | Fixture and scenario traceability, focused admission, reference consumer bootstrap/continuity, published transform serialization, provider routing, broker replay, heartbeat acknowledgement and record-size enforcement. Synthetic prerequisites qualify evaluator behavior only; replay convergence does not certify lifecycle continuity | CDC-INV-02, 06, 07, 08, 09, 10, 13, 14 |
| [API-driven Kafka E2E](../src/dms/tests/EdFi.DataManagementService.Tests.E2E/Cdc/CdcApiScenarios.cs) / both provider `ApiE2E` jobs | API CRUD, executor restart, delete-before-projection, overlap, online rebuild, unavailable evidence and terminal loss using branch-built services and owned disposable stacks | See [API scenario traceability](../eng/ci/cdc-api-e2e.ps1) |

The required [DMS CI gate](../.github/workflows/on-dms-pullrequest.yml) runs only the fast `Contract` qualification lane on relevant ready PR updates, merge groups and manual dispatches. It does not start live CDC provider or Kafka fixtures. Existing non-qualification CI jobs are unchanged.

Both provider Telemetry selections execute the marked `cdc-telemetry-inspect`
and `cdc-provider-disk-inspect` commands plus `cdc-pg-retention-inspect` or
`cdc-sqlserver-retention-inspect` in the existing fixture-owned topology. Each
requires exporter replacement and its matching provider inspection method; missing,
skipped or duplicate outcomes fail qualification. The runner checks native curl
8.4+ and timeout, plus psql for PostgreSQL or sqlcmd (Go) for SQL Server. Nightly
installs the clients, pinning sqlcmd 1.10.0 by archive digest. SQL Server monitoring
uses the fixture administrator and the explicitly declared self-signed TLS exception;
it does not prove least-privilege monitoring grants or deployment TLS. Private
libpq files and raw metrics are removed by the fixture. Only selected observed
fields, snippet hashes and actions enter allowlisted `cdc-controller-telemetry-*`
attachments; raw LSNs and query output stay private. Retained LSNs do not prove
schema-history continuity: use the separately linked admission/recovery evidence
and topic-policy inspection.

The Kafka lane requires the marked broker retention inspection, local packaged
`cdc-topic-policy-inspect`, authenticated allow/deny probes and separate secured/local
required-case reports. The local case uses the existing PostgreSQL admission fixture,
so this lane also requires the PostgreSQL image input (no external admin
server). It exercises the shared initial-enable retry before status. Secured inspections
use the pinned Kafka image's client tools and privately scoped broker JMX; administrator
and denied-consumer samples retain only selected fields. Missing or duplicate cases fail
qualification even if the remaining suite passed. The PostgreSQL MessageContract lane
also requires all six DMS-1324 consumer broker cases. No lane or production adapter was added.
See the [procedure-to-test mappings](../reference/cdc-documentation/cdc-inv-evidence.md#procedure-evidence)
for the consumer unit/broker split. Store generated reports outside the repository
and link retained artifacts from the relevant PR or release record with their tested revision.

The [Nightly CDC Qualification](../.github/workflows/nightly-cdc-qualification.yml) matrix runs daily at 08:17 UTC, including Saturday. The full matrix contains Kafka plus Admission, Lifecycle, Recovery, RecordSize, Telemetry, History, MessageContract and ApiE2E for each provider. These jobs run independently of the regular DMS CI gate. Nightly provides post-merge integration evidence. Pre-merge live results require a run on the PR revision. Nightly posts the selected job count on success and the selection and qualification status on failure. Raw diagnostic logs stay private.

Until the shipped worker qualifies for native SQL Server `DocumentJson`, the SQL Server Admission job verifies refusal on a freshly provisioned native datastore before provider setup or writer publication. The SQL Server MessageContract job runs the serialized cases against the shipped worker. Packaged History and provider artifact cleanup also continue to run. Successful native admission, the SQL Server live wrapper, Lifecycle, Recovery, RecordSize, Telemetry, live MessageContract cases, ApiE2E and the managed retirement case within History require the qualified worker. The default nightly matrix runs 12 jobs during the hold and returns to 17 when the shipped qualification record enables native support.

For targeted pre-merge validation, manually dispatch Nightly CDC Qualification on the desired branch with `lane` set to `Postgresql` or `Mssql` and a specific `suite`. `suite: All` runs the provider's available jobs. `lane: Kafka` with `suite: All` selects the Kafka job. A specific suite requires a provider lane and any required native worker capability.

The nightly workflow loads `CDC_CONNECTOR_TEMPLATE_CONNECT_IMAGE` from the checked-out `CdcQualifiedWorkerImage.json` record. The nightly workflow and the manually dispatched CDC connector-template smoke job load `CDC_CONNECTOR_TEMPLATE_POSTGRES_IMAGE` from the checked-in default in `eng/docker-compose/postgresql.compose.yml`, using `eng/ci/Get-CdcQualificationPostgresqlImage.ps1`. The qualification runner and smoke workflow select the shipped Apache Kafka image through `eng/ci/Get-CdcQualificationKafkaImage.ps1`, which requires matching digest pins in Compose and `CdcComposeBrokerSizeDeployment.BrokerImage`. SQL Server still uses the `CDC_CONNECTOR_TEMPLATE_SQLSERVER_2025_IMAGE` repository variable. No Redpanda image or compatibility lane is required.

`Get-CdcQualificationPostgresqlImage.ps1` requires a digest-pinned PostgreSQL 18 or later default and fails before image pulls when the pin is missing, malformed, or too old. A stale GitHub PostgreSQL image variable cannot override it. Direct local qualification still requires `CDC_CONNECTOR_TEMPLATE_POSTGRES_IMAGE`; set it from the same script to match CI. SchemaTools also rejects older servers before provisioning (see [Database versions](OPERATIONS.md#database-versions)). The move to PostgreSQL 18 follows the [DMS-1447 closure checklist](../reference/design/backend-redesign/epics/21-storage-reduction/05-postgresql-18-and-descriptor-collation-upgrade.md#post-merge-closure-checklist).

Each provider's RecordSize selection includes shipped-image Compose persistence
(20 scenarios per provider). The required-case guard rejects results missing that
persistence case. See [Kafka startup and persistence](KAFKA-UPGRADE.md) and the
[dated image security assessment](KAFKA-IMAGE-SECURITY.md). Retained managed
startup requires the deployment's original Compose fingerprint.

Both workflows call [Invoke-CdcQualification.ps1](../eng/ci/Invoke-CdcQualification.ps1). Its default `All` selection runs Contract and the available live jobs sequentially. `-Lane` selects a lane, and a provider `-Suite` selects one CI job. Results default to a unique system temporary directory. An explicit `-ResultsDirectory` must be new and outside the checkout. CI uploads sanitized results from the runner temporary directory with 14-day retention. Keep generated diagnostics outside the repository.

Qualification requires PowerShell 7.5 or newer, including direct Pester runs of the CDC lifecycle and qualification tests. Retained Compose input checks distinguish empty environment variables from absent ones; PowerShell 7.4 removes variables assigned an empty string. Check `$PSVersionTable.PSVersion` before running locally.

Live lanes require Docker, .NET 10, `CDC_CONNECTOR_TEMPLATE_CONNECT_IMAGE` equal to the [shipped qualification record](../src/dms/backend/EdFi.DataManagementService.Backend.Cdc/CdcQualifiedWorkerImage.json), and the selected `CDC_CONNECTOR_TEMPLATE_POSTGRES_IMAGE` / `CDC_CONNECTOR_TEMPLATE_SQLSERVER_2025_IMAGE`. The repository-pinned Apache Kafka image is also required. The runner sets `CDC_CONNECTOR_TEMPLATE_KAFKA_IMAGE` to that pin for all selected suites and restores the caller's value afterward. Direct `dotnet test` fixture runs default to the same pin; an optional `CDC_CONNECTOR_TEMPLATE_KAFKA_IMAGE` override is for candidate Apache Kafka experiments and does not qualify the shipped broker. Images must exist locally unless `-PullImages` is supplied to the qualification runner; direct smoke fixtures allow Docker to pull missing configured images during setup. Packaged-history tests require `ConnectionStrings__DatabaseConnection` / `ConnectionStrings__MssqlAdmin` pointing to isolated PostgreSQL / SQL Server 2025 admin servers. The contract lane, provider Admission and Lifecycle lanes require Pester 5.7.1.

For candidate-image experiments, use direct `Category=CdcConnectorTemplateSmoke`
runs. Controller/admission paths using `CdcComposeKafkaAuthorizationInspection`
require the exact shipped Kafka image; overriding it can start the candidate broker
but then return authorization `Unavailable`. The qualification runner always selects
the shipped pin.

### Preparing the native SQL Server worker cutover

The DMS SQL Server template already renders the column-specific native JSON converter.
The companion worker must contain that converter and a SQL Server JDBC driver that
discovers the native column. Until the exact replacement image is qualified, leave
`mssqlNativeDocumentCache` false and retain the current fail-closed admission behavior.
The local candidate is not a substitute for a published, qualified worker.

When the companion change is ready, use the Kafka Connect repository's
[`Docker build and publish` workflow](https://github.com/Ed-Fi-Alliance-OSS/Ed-Fi-Kafka-Connect/actions/workflows/docker-publish.yml)
with an immutable DMS fixture commit to produce a candidate and record its image digest,
companion commit, DMS commit, and workflow evidence. Its packaging and telemetry checks
alone do not establish native `DocumentJson` compatibility.

For pre-release qualification, use a disposable, isolated checkout of the intended DMS
revision and an exclusively owned test environment. In that checkout only, update the
embedded `CdcQualifiedWorkerImage.json` and the Connect Compose default to the exact
candidate digest, and set `mssqlNativeDocumentCache` to true so the production admission
path and full SQL Server qualification matrix exercise the candidate. Build all DMS and
SchemaTools artifacts from that checkout; do not use this temporary qualification change
as evidence that the image is already approved for production. Use the same digest as
`CDC_CONNECTOR_TEMPLATE_CONNECT_IMAGE`, the pinned Kafka image, and the normal provider
prerequisites in this guide.

Run the full SQL Server qualification, including managed initial admission, lifecycle,
recovery, record-size, telemetry, history, message-contract and API E2E suites. Require
the native `DocumentCache` snapshot and live messages to retain the required Connect
`STRING` field and the existing downstream contract; exercise the legacy text control
and PostgreSQL compatibility as well. Record the exact image digest, source revisions,
engine and driver versions, test results, and any skips or failures. A smoke test, a
temporarily enabled flag, or telemetry-only evidence is not sufficient qualification.

After the required checks pass, update the real DMS worker record and Connect Compose pin
together to that same published digest, set the capability to true, and rerun the release
qualification from the intended DMS revision. Until then, native SQL Server managed CDC
remains unavailable; do not remove the refusal guard or claim this dependency is closed.

The live Admission and Lifecycle wrappers also require `CDC_RUNBOOK_OWNED_STACK=1` and a disposable, exclusively owned
local/published Compose environment with no retained containers, volumes or bootstrap
workspace. The shared live runbook fixture requires two PostgreSQL setup cases and
three SQL Server setup cases (local, published and direct DMS E2E); missing or skipped
cases fail qualification independently of the controller suite. SQL Server published
qualification tags matching branch-built application and Configuration Service images under the published
Compose names and records their image IDs; it does not qualify a registry release.
Both provider Lifecycle lanes reuse that fixture with `Procedure=Lifecycle` and require
`CDC-DOC cdc-managed-start` in addition to the provider `CdcControllerManagedLifecycle`
selection. That live case invokes marked inventory, managed stop/start, validation,
restart/resume and rejection examples on the original custom root. A separate report
guard requires the existing retained-offset, restart, provenance, unavailable-evidence,
source-mismatch and terminal-incident provider cases. SQL Server uses the same
marked command harness with provider-specific fixture database cloning for source
mismatch rejection; those fixture mutations are not operator recovery procedures.
The runner builds SchemaTools in the selected configuration and in Debug, which
the shipped wrapper resolver prefers when present, before executing the snippets.

The provider Recovery selection also requires all eight native-recovery outcomes across
six methods. The existing provider fixture invokes the exact marked
`cdc-native-recovery-watch` and `cdc-incomplete-shutdown-status` commands through
the packaged SchemaTools executable, using its original state and private fixture
settings. The shared snippet extractor and literal-argument binder reject undeclared
substitutions. No local bootstrap stack or additional Pester process is needed for
Recovery. Each native-recovery attachment records snippet/scenario IDs, command
results and immutable service image IDs. Test hooks supply failed/unverified shutdown
and unavailable observations; real worker/task recovery, offset loss, state-file
absence and CLI containment operate only on fixture-owned services. The fixture
reuses the packaged-administration test Configuration Service endpoint and runtime-compatible schema
workspace; the CLI loads complete matching settings and inspects live
provider, broker, worker, offsets and metrics. Its invocation-owned projector is
not started by status/watch, so projection health remains unavailable. Separate
in-process assertions qualify fresh readiness and invalidation of retained telemetry.
Neither layer certifies the unobserved interval. SQL Server task
failure uses a temporary password change on the fixture-owned login, restored
before controller inspection; this is a test fault, not an operator procedure.

The provider RecordSize selection requires all twenty outcomes across seven methods,
including the three marked-command cases in
[CdcRecordSizeIncreaseTests.Runbook.cs](../src/dms/backend/EdFi.DataManagementService.Backend.Cdc.Tests.Integration/CdcRecordSizeIncreaseTests.Runbook.cs).
The provider-parameterized fixture reuses the packaged command/settings harness and
shipped Compose services. It loads exact `cdc-size-no-consumers` and
`cdc-size-consumers` acknowledgements, invokes `cdc-size-increase` and `cdc-size-retry`,
and rejects missing confirmation on every invocation. Record-size command settings use
the public setup examples' 5,000 ms lag threshold for both providers. A fixture-only
interruption after the actual broker update leaves original scope and settings pending; the new CLI
process renews consumer evidence, reconciles the partial changes and completes.
The acknowledgement is an operator attestation, not independent consumer certification.
After aligned limits and fresh eligibility, the controller starts its invocation-owned
projector before resume; a startup failure leaves pending intent without resume.
The CLI leaves settings unchanged. The fixture then applies only the two documented
size settings, preserves the broker override and invokes `cdc-validate`; its unstarted
projector remains unavailable even though pre-start eligibility succeeds. Original
fixtures retain seven interruption boundaries, changed-scope rejection, producer failure
recovery and Compose replacement/persistence coverage. Missing/skipped/duplicate required
cases fail the separate report guard.

The provider History selection requires all 25 packaged-history cases and six
provider-cleanup/retirement cases. The history fixture binds the exact
`cdc-history-internal-only` and `cdc-history-rejected` snippets to its normal settings,
normalized target and provider-read physical-source fingerprint. It invokes published
DocumentCacheAdmin through the existing process harness; no history result is mocked.
The narrow `CdcRunbookRetirement` category adds the existing interrupted-retirement
case to the provider-cleanup follow-on. That case executes `cdc-retire` through
SchemaTools, rejects missing confirmation and wrong generation, and retries partial
cleanup using original state. It also executes `cdc-restamp-handoff-status` and
`cdc-disclosure-containment-result`. Retained historical exposure, peer topics and
shared offset storage are checked independently of the successful CLI result.
Missing, skipped or duplicate required cases fail separate History/Cleanup guards.
Shared-volume teardown ordering has separate wrapper tests; controller
cleanup supplies no platform purge or independent consumer-store evidence.

Controller and secured-policy fixture workers use a 1 GiB maximum Java heap, checked against their declared worker policy. The controller fixture allows one minute for observation freshness across live read-back and offline shutdown; expiry cases use explicit shorter windows. SQL Server setup commands and provider calls allow three minutes; the complete invocation allows five minutes for multi-step setup and worker read-back. Each invocation isolates its temporary files from prior test runs. CI provisions those history servers; controller fixtures own and remove their separate resources.

`qualification.json` records every suite's counts and outcome. Empty selection, missing/inconsistent reports, skipped cases and nonzero process exits fail qualification. Prerequisite failures are labeled `EnvironmentUnavailable`; they are not passing behavior evidence. No automatic retry replaces a failed test scenario or suite run. Structured JSON attachments retain controller boundaries, provider/lag observations, recovery, rollout, history and cleanup evidence, linked from TRX results. Fixture validation diagnostics retain bounded code locations without exception messages or values. Public TRX files omit raw assertion output; raw logs stay in a private temporary directory and are never uploaded.

When the live E2E setup wrapper fails with `CDC_RUNBOOK_EVIDENCE_DIRECTORY` set,
its `cdc-runbook-e2e-setup-*.json` record includes a `worker` snapshot captured before
governed cleanup. Discovery is restricted to the selected Compose project's
`kafka-cdc-worker` service; zero or multiple matches are reported without inspecting
another container. Collection shares a ten-second deadline across discovery, inspection,
and logs, with at most 16 KiB retained from each output pipe (32 KiB total per command) and
100 recent log lines requested. Log collection drains through EOF or the shared deadline,
keeping the newest bytes in fixed buffers so earlier verbose lines cannot displace a late
failure signature. Discovery and inspection stop when either pipe reaches its limit.
Truncated logs report `OutputLimit`; deadline exhaustion reports `TimedOut`.
The snapshot contains only state flags, exit/restart
counts, health status, collection stage/status, and fixed Java out-of-memory and broker
connection failure signatures. Unknown signatures and incomplete collection are explicit;
signatures are hints, not confirmed causes. Raw log text, health-check output, configuration,
and exception messages are never exported. The original admission failure codes and
subsequent cleanup outcome remain separate, even if diagnostic collection fails.

### API E2E cleanup failures

When API E2E scenarios pass but teardown fails, open the artifact
`cdc-qualification-<Provider>-ApiE2E-<attempt>` and inspect the `Cleanup` object in
`<Provider>-ApiE2E/cdc-api-e2e.json`. The Actions log also prints the provider,
first failed cleanup step (or last started step if interrupted), and cleanup process outcome.

- `Steps` records running and completed checkpoints with UTC start times, durations,
  command categories, and allowlisted exception/source metadata. It distinguishes ownership
  and deployment validation, controller retirement, worker verification, Compose teardown,
  runtime/bootstrap cleanup, image removal, resource verification, and final state cleanup.
  A `Running` checkpoint without a completion can indicate an interrupted child process;
  consult `Process` for its exit code, failure kind and timeout status.
- `ChildFailures` retains controller exit codes and fixed failure classifications before
  outer catches replace their error messages. Each child failure's `ControllerDiagnostics`
  preserves the ordered, sanitized controller entries, including the retirement operation,
  artifact step, and Kafka error code when available.
- `RemainingResources` is a fresh, bounded observation after cleanup, including failures.
  It is separate from `RuntimeInputs.OwnedCounts`, which is the **pre-cleanup** inventory.
  A missing count means its probe failed or did not run, not that no resources remain.

The cleanup child writes checkpoints incrementally. If it times out, the parent retains the
process result and attempts the remaining-resource probes before export. Collection and
export have size limits; `Missing`, `Partial`, `Invalid`, `IdentityMismatch`, or `Oversized`
identify unavailable/incomplete evidence. Diagnostics do not authorize cleanup, suppress its
failure, or replace the scenario results. Raw exception messages, command arguments, resource
names, stdout and stderr remain private; only explicitly allowed fields enter the existing
always-uploaded artifact, retained for 14 days. A runner cancellation or loss before export
can still prevent artifact publication.

With `-PullImages`, each prerequisite image gets at most three pull attempts, with waits of five and fifteen seconds after failures. Exhausting those attempts reports `EnvironmentUnavailable` before any suite starts. The uploaded `image-pulls.jsonl` retains one JSON record per attempt, including failures followed by a successful retry: image reference, attempt/budget, UTC start time, duration, exit code, outcome, failure category, next retry delay, and private log filename. Categories distinguish rate limits, authorization, missing images, disk exhaustion, DNS, TLS, timeouts, connection failures, and registry availability; unrecognized errors are `Unknown`. These classifications are diagnostic hints from Docker output, not confirmed underlying causes. The corresponding `pull-<id>-<attempt>.log` files preserve complete output under the private temporary directory printed by the runner. Raw logs are never uploaded, and unsafe image references are redacted from public evidence and console messages.

Operator runbooks and documentation checks belong to E19-S07; plugin publication belongs to the companion repository. API-driven Kafka scenarios belong to E19-S06. Explanatory prose remains human-reviewed; marked operator examples and relative links have focused documentation checks. Executable E19-S05 scenario-to-invariant traceability remains covered by Contract tests.

Compose persistence qualification starts with newly provisioned Kafka volumes. The storage change does not migrate logs from older containers' writable layers.

Workflow journal version 2 retains its creation-time purpose before CREATE DATABASE. Ordinary managed provisioning defaults to `SourceHistoryOnly`; the offline CDC bootstrap selects `InitialCdcProvisioning` after ownership checks. Purpose cannot be changed on retry. Journals with missing purpose or an older version fail closed; surviving databases cannot gain initial CDC eligibility through a state upgrade.

## Kafka Connect fixture readiness recovery

Before scenario assertions, the pinned-image fixture polls Kafka Connect REST readiness for up to 90 seconds. If that readiness window expires, it retains structured failure evidence, removes and recreates only the Connect container once, reads its mapped endpoint again, and allows one more 90-second readiness window within the caller's existing overall cancellation budget. Provider and broker preparation are not replayed. Docker launch failures retain their separate port-conflict policy; unrelated exceptions, caller cancellation, failed evidence retention/removal, a second readiness timeout, and `CDC_CONNECTOR_TEMPLATE_KEEP_CONTAINERS=true` stop recovery. Test assertions are never retried.

`admission-evidence-connect-readiness-*.json` retains both timeouts when recovery fails, or the first timeout plus a `Recovered` event when replacement readiness succeeds. Evidence includes probe count, last HTTP status/failure category, allowlisted container state, and a bounded log-tail digest with fixed exception/error markers. Arbitrary log prose, configuration and credentials are not published; these signals do not establish an unknown underlying cause. Diagnostic collection is bounded to five seconds and explicitly records unavailable logs/state.

`qualification.json` and the CI step summary report `ConnectReadinessFailures` and `ConnectReadinessRecoveries`. The Admission suites for both providers inject one readiness timeout and verify real Docker inspection, recreation, replacement HTTP readiness, and cleanup. Their `ConnectReadinessInjectedFailures` and `ConnectReadinessInjectedRecoveries` remain separate from observed infrastructure failures.

For runs through [Invoke-CdcQualification.ps1](../eng/ci/Invoke-CdcQualification.ps1), any observed (non-injected) Connect readiness timeout prevents qualification from passing, even if recreation succeeds and all scenario assertions pass. The report marks an otherwise passing suite `Failed`, and the runner exits nonzero; test counts and recovery evidence remain intact. Deliberately injected timeouts do not fail qualification, but a real replacement timeout during an injected recovery test does. Recovery permits further evidence collection; it does not establish that an unexplained timeout is an acceptable transient.

The manually dispatched connector-template smoke job in [on-dms-pullrequest.yml](../.github/workflows/on-dms-pullrequest.yml) runs `dotnet test` directly with the `CdcConnectorTemplateSmoke` category and does not apply this report-level timeout gate. It can pass after a real Connect readiness timeout if fixture recreation succeeds and all selected tests pass. The same limitation applies to other direct `dotnet test` runs.

## SQL Server fixture startup recovery and diagnostics

Before database provisioning or scenario work, the pinned-image fixture permits one SQL Server container recreation when Docker reports an exited container with exit code 1 and a scan of both standard output and standard error through end of stream finds SQL Server's fatal-error message. An incomplete scan blocks recreation. A Docker OOM kill or any memory, address-mapping, SQL-error, or signal marker rules out recreation. The exact LSA initialization timeout and reason 2 / errno 11 retain their diagnostic labels. Other reason/errno pairs, including the observed 2/2 crash, qualify under the same checks.

The fixture retains the first failure, removes only the unprovisioned SQL Server container, waits five seconds, and requires the replacement to pass SQL Server and Agent readiness. Both attempts share the existing 200-second overall deadline. A second failure, failed evidence retention/removal, caller cancellation, or `CDC_CONNECTOR_TEMPLATE_KEEP_CONTAINERS=true` prevents further recreation. Failures after provisioning and CDC assertions are never retried by this mechanism.

`admission-evidence-sql-fresh-*.json` records the initial container launch as soon as `docker run --detach` succeeds, before the first readiness probe. When recovery inspects a failed attempt, the fixture writes a `sql-startup` attachment. It writes a `sql-recovery` attachment when a replacement reaches readiness. The suite's `qualification.json` and CI step summary include these counts even on passing runs.

- `SqlFirstAttemptCrashes / SqlFreshStarts` measures the frequency of observed initial exits with a SQL Server fatal message. Each successful initial launch contributes once to the denominator. A suite with no fresh-start records has a null denominator, including suites from older runs.
- `SqlFirstAttemptCrashCodes` groups those crashes by decimal reason/errno (for example, `2/2` or `2/11`). A missing or ambiguous code is reported as `unknown`.
- `SqlStartupFailures` counts all observed failed attempts, including failed replacements and readiness failures. In `qualification.json`, `SqlStartupFailureSignatures` groups those same attempts by signature (`LsaInitializationTimeout`, `ReasonTwoErrnoEleven`, or `Other`). `SqlStartupRecoveries` counts ready replacements. Each attachment counts once across NUnit and VSTest copies.

Offline tests exercise recovery ordering, unfamiliar codes, and exclusions. Ordinary live suites exercise the same fixture. See the [coverage boundary](#permanent-live-coverage-reductions-dms-1577) for the dedicated forced-recreation tests.

Published crash evidence includes numeric status/parameter codes, an allowlisted module/offset stack, a fixed message classification and message SHA-256, and the SQL build stamp. Arbitrary messages, paths and logs remain unpublished. Failed startup attempts also sample host memory/swap, task and PID limits, configured container memory/CPU/PID/ulimit settings, the image's SQL version label, and available disk space on the local Docker data filesystem. Container inspection, the full log scan, and resource collection share one five-second Docker budget per failed attempt. Resources use the time remaining after the scan. Resource collection can time out after a complete qualifying scan and still permit recreation. Container usage after exit is explicitly unavailable because its cgroup has already been removed; `OomKilled=false` does not rule out every allocation failure.

The general startup-failure attachment reuses that attempt's snapshot, including partial
results. If startup ends before an acknowledged, unready container was inspected and the
caller is still active, the fixture spends the unused inspection budget before cleanup.
This can add up to five seconds after the overall startup deadline. Recovery has already
ended at that point.

If failures recur, compare repeated fresh starts of the pinned image on the normal and a larger runner, then compare a newer pinned SQL Server 2025 CU with the same runner settings. Keep the complete CDC matrix as the acceptance check for an image change. Measure failure frequency rather than treating one successful retry as proof of a fix.

For a diagnostic reproduction, follow [Microsoft's dump-capture guidance](https://learn.microsoft.com/en-us/sql/linux/containers/troubleshoot?view=sql-server-ver17#enable-dump-captures): enable `--cap-add SYS_PTRACE` on the diagnostic SQL container and collect `/var/opt/mssql/log` before removing it. Keep raw logs and dumps in restricted storage, outside the public qualification artifact path. A local fixture reproduction can set `CDC_CONNECTOR_TEMPLATE_KEEP_CONTAINERS=true` (direct `dotnet test`; the qualification runner deliberately overrides it) to retain the failing container. The normal nightly workflow publishes only sanitized evidence.

## Permanent live-coverage reductions (DMS-1577)

The revised selection permanently removes eight live cases. Provider category filters,
required-case guards, operator runbooks, and failure handling remain unchanged except
for removing the deleted recovery method from its required-method map. A passing
revised matrix does not mean the previous selection passed or its incidents were fixed.

| Deleted live cases | Reason and retained coverage | Coverage no longer provided |
| --- | --- | --- |
| `Given_CdcSqlServerFixtureStartupLiveRecreation.It_recreates_only_the_failed_unprovisioned_provider_and_retains_the_attempt_evidence` (2 SQL Server cases) | Offline tests retain startup policy, evidence-before-removal, cancellation, cleanup and retry bounds; ordinary live suites still exercise SQL startup and its recovery policy. | Dedicated forced SQL startup recreation through real Docker. |
| `It_waits_for_retained_projection_work_in_the_single_start_invocation` (4 cases, 2 per provider) | Lifecycle unit tests retain delayed catch-up, one authorized mutation, durable completion, fresh post-completion observations and operation-deadline rejection. Other live lifecycle tests retain runtime/adapter integration. | A deliberately held real projection writer and retained database work across managed startup. |
| `It_rejects_unknown_recovery_evidence_and_unauthorized_controller_mutations` (2 cases, 1 per provider) | Native-recovery unit tests cover changed-worker invalidation, exercised observation faults, not-ready results, rejected Start/Restart/Resume, no Create/Resume/Restart, sanitization and recovery after clearing faults. Other required live cases retain actual crashes and revalidation. | The duplicate crash followed by unknown-evidence fault combinations. |

Real Connect readiness timeouts still fail runs through `Invoke-CdcQualification.ps1`,
including successful recovery from an observed timeout. Existing lifecycle unit tests
outside the narrowed deadline case still use real timing; this change does not make
that entire fixture deterministic.
