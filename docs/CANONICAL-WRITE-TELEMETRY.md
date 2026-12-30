# Canonical Write Telemetry

Canonical write telemetry measures relational transaction attempts made by the API resource and descriptor write paths. It reports elapsed time for each attempt and, after an acknowledged commit, the number of document stamp updates and tracked-history inserts observed in that transaction.

## Instruments

Meter name: `EdFi.DataManagementService.CanonicalWrite`.

| Instrument | Type and unit | Labels |
| --- | --- | --- |
| `edfi.dms.canonical_write.transaction.duration` | Histogram, milliseconds (`ms`) | `resource`, `operation`, `provider`, `target`, `outcome`, `write_kind` |
| `edfi.dms.canonical_write.stamp_updates` | Counter, rows (`{row}`) | `resource`, `operation`, `provider`, `target` |
| `edfi.dms.canonical_write.history_inserts` | Counter, rows (`{row}`) | `resource`, `operation`, `provider`, `target` |
| `edfi.dms.canonical_write.stamp_updates_per_transaction` | Histogram, rows (`{row}`) | `resource`, `operation`, `provider`, `target` |

`resource` is the project-qualified initiating API resource. `operation` is `post`, `put`, or `delete`; POST remains `post` whether target resolution inserts or updates. `provider` is `postgresql` or `sqlserver`. `target` is the configured target label used by document-cache metrics. Duration outcomes are `committed`, `rolled_back`, `begin_failed`, `completion_failed`, and `abandoned`; write kinds are `applied`, `noop`, and `none`.

Labels omit document identifiers, payload values, URLs, exception text, trace identifiers, and connection strings. Resource labels come from the loaded schema. Target cardinality grows with the configured tenant/data-store targets, so configure and monitor that count deliberately.

## Measurement boundaries

The duration timer starts immediately before `BeginTransactionAsync`, after connection acquisition and provider observation setup, including the PostgreSQL pre-transaction statistics flush. It includes first-phase target capture and authorization, reference resolution, merge, DML, synchronous database cascades, ending observation, and the first terminal commit or rollback call. It excludes connection acquisition, provider observation setup, cleanup after the terminal call, and metric/log publication.

An attempted transaction begin produces a duration even when begin fails. A failed connection acquisition produces none. Repeated completion calls and disposal do not create duplicate duration measurements. Disposal without an explicit terminal operation reports `abandoned` after transaction disposal finishes; this label does not assert whether the database committed or rolled back.

Stamp and history counters are emitted only after the database acknowledges commit. The attempt-local counts are discarded after rollback or a failed/uncertain completion. A retry begins a fresh observation. The counters report actual affected rows, including indirect work from cascades, and do not count distinct documents. Initial `Document` inserts and owner mirror writes are excluded from stamp counts; child inserts may still cause stamp updates.

`stamp_updates_per_transaction` records one stamp-update count per acknowledged canonical transaction with available counts, including known zero. It preserves the size distribution of individual writes so a wide identity cascade can be distinguished from several smaller writes with the same aggregate row total. It includes initiating-document and synchronous cascade stamp updates, including repeated updates of the same document. It also measures non-identity writes; it does not isolate cascade-only rows, count distinct affected documents, or identify an individual request. Use its distribution or maximum by initiating resource, operation, provider and target to investigate wide writes. Rolled-back, failed/uncertain and unavailable observations produce no sample. Subscribing to this histogram alone enables the existing provider count observation; it requires no additional observation queries.

History counters measure inserts into the redesign's `tracked_changes_*` tables, which hold delete tombstones and key changes. An ordinary content update can emit no history rows. These tables replace the earlier journal described as `dms.DocumentChangeEvent`; see [update tracking](../reference/design/backend-redesign/design-docs/update-tracking.md).

## Retry diagnostics

Retry instrumentation uses the existing Core logs. `Utility.CreateOnRetryHandler`, registered by `DmsCoreServiceExtensions`, logs each retry with its attempt number, configured maximum, delay, result type, operation, and trace identifier. `Utility.ExecuteWithRetryLogging` logs exhausted attempts, recovery after retries, a non-retryable result after retries, and retryable failures when retries are disabled. Resource POST, PUT, and DELETE handlers use that shared pipeline, including descriptor writes.

These logs cover all conflicts eligible for retry, and the existing message templates say "deadlock" for the full retry population. Each retry, exhaustion, and retries-disabled log also carries a `ConflictCause` field: `Deadlock`, `SerializationFailure`, `LockTimeout`, or `Unspecified`. The provider classifier sets the cause from the database error code (SQL Server 1205 deadlock; 1222 lock timeout; 3960, 41301, 41302, 41305, and 41325 serialization or isolation-validation failures; PostgreSQL `40P01`, `40001`, and `55P03`). `Unspecified` marks conflicts the backend raised without a classified database failure, such as a stale target or a unique violation that is replayed. Filter or count on `ConflictCause` to separate failure classes. The cause is diagnostic only: this feature adds no retry counter or change to retry eligibility, limits, backoff, or cancellation. Duration outcomes are transaction outcomes and cannot identify retry causes. Existing hook coverage is in [DeadlockRetryPolicyTests](../src/dms/core/EdFi.DataManagementService.Core.Tests.Unit/Handler/DeadlockRetryPolicyTests.cs).

## Observation failure handling

All telemetry publication is best-effort and cannot change the write result. Counts may be unavailable even when the write succeeds. Warnings identify the provider, configured target label, initiating resource, operation, and unavailable reason. Each five-minute diagnostic window emits at most one warning per provider/target/reason across resources and operations, and at most 1,024 warnings in total. Once that budget is reached, further combinations are suppressed until the next window. Diagnostic state is bounded by the same budget. Per-row protocol messages are not logged.

## Provider prerequisites and rollout

A committed, proven no-op can produce a known-zero per-transaction histogram sample even when provider observation is unavailable: no DML means there are no stamp updates to observe. Such samples alone do not verify collection for applied writes, which requires working provider observation. Verify collection with a committed mutation expected to produce nonzero stamp or history counts, and check unavailable-count diagnostics and the provider prerequisites below. Zero counter increments remain omitted.

### PostgreSQL

Counts use transaction-scoped `pg_stat_xact_all_tables` statistics for the `Document` table and the exact tracked-history table inventory from the active mapping set. PostgreSQL tracking must be enabled (`track_counts = on`). Count collection requires backend session affinity across preparation and the write transaction; Npgsql multiplexing disables counts with `metadataUnavailable` while writes and duration metrics continue. Transaction-pooling proxies cannot guarantee this affinity; use session pooling when collecting these counters. The observation query runs in a savepoint so an observation query error can be recovered without silently replacing the business write result. If the savepoint cannot be established or recovery fails, the error propagates and commit is not attempted. If tracking is disabled or a required table is absent, counts are unavailable; the API write continues.

Observation result-decoding failures also recover through the savepoint and make counts unavailable. Cancellation propagates, including cancellation during recovery. Other recovery failures preserve the original observation exception. Both prevent commit; an aborted transaction is not treated as a successful write.

Before `BEGIN`, a separate autocommit `SELECT pg_catalog.pg_stat_force_next_flush()` flushes this connection's pending statistics at its ReadyForQuery boundary, establishing a zero baseline for the write transaction. The command must complete separately from `BEGIN`; batching them would defer the flush. No observation query runs inside the transaction before the first business query, preserving the snapshot boundary under repeatable-read and serializable isolation. The ending sample runs inside an observation savepoint before commit. Enabled collection adds four observation commands to an applied write and one preparation command to a no-op attempt. If preparation fails, counts are unavailable and the write continues if the connection remains usable; cancellation propagates.

### SQL Server

Counts use informational messages emitted by the generated canonical write triggers. The write path sets the stamps of a document it creates and announces the document, so that these triggers return at once (see [Write design](RELATIONAL-BACKEND.md#write-design)). While the counters observe a create, the write path does not announce it and the triggers stamp the document as well, so an observed create is slower than an unobserved one. A trigger acknowledges every statement that touches rows, including one that changes no stored value (for example a decimal that rounds back to the stored scale), so a zero-count write reports zero counts. A write that applied changes yet produces no message is reported as `observationFailed`. Before arming the session protocol, the runtime checks the expected stamping-trigger inventory, parent tables, enabled state, event count, row-count capture sites, and the token declaration, guard, and protocol message shape. Missing or invisible definitions and incompatible checked sites disable count collection for that mapping-set/target identity while writes continue.

These checks recognize the generated observation pattern; they do not verify the full semantics of manually altered trigger bodies. For example, changing a row-count accumulator's initialization from zero to one can pass validation and inflate the reported counts. Use the complete, unmodified trigger definitions from the supported DDL provisioning workflow. Passing capability validation alone does not establish the correctness of manually altered triggers.

The runtime database principal must be able to read every expected stamping trigger's `sys.sql_modules.definition`. Ordinary DML permissions alone do not provide this access; see [SQL Server metadata visibility](https://learn.microsoft.com/en-us/sql/relational-databases/security/metadata-visibility-configuration). A provisioning administrator can grant `VIEW DEFINITION` on the schemas containing those triggers, for example:

```sql
GRANT VIEW DEFINITION ON SCHEMA::[dms] TO [dms_runtime];
GRANT VIEW DEFINITION ON SCHEMA::[edfi] TO [dms_runtime];
```

Replace `dms_runtime` with the runtime database user or role, and include every extension/resource schema in the generated stamping-trigger inventory. These grants expose definitions within those schemas. For narrower access, grant `VIEW DEFINITION` on each expected trigger's parent table (for example, `GRANT VIEW DEFINITION ON OBJECT::[dms].[Descriptor] TO [dms_runtime];`). DML trigger permissions are inherited from their parent table. Administrative roles or DDL write permissions are unnecessary.

Connect as the runtime principal in the target database and check definition visibility:

```sql
SELECT s.name AS [Schema], t.name AS [Trigger],
       CASE WHEN m.definition IS NULL THEN 0 ELSE 1 END AS DefinitionVisible
FROM sys.triggers AS t
INNER JOIN sys.tables AS tb ON tb.object_id = t.parent_id
INNER JOIN sys.schemas AS s ON s.schema_id = tb.schema_id
LEFT JOIN sys.sql_modules AS m ON m.object_id = t.object_id
WHERE t.parent_class = 1 AND t.is_ms_shipped = 0;
```

Compare the result with the expected stamping-trigger inventory in the generated DDL. Missing rows can produce `missingInventory`; visible triggers with null definitions produce `metadataUnavailable`. Check scoped permissions (including explicit denies) when definitions are invisible; `invalidDefinition` indicates a disabled or incompatible trigger shape/event set instead.

A capability check that fails with an error (for example a timeout reading trigger metadata) is remembered for 30 seconds, during which callers with healthy write connections can proceed with counts unavailable (`metadataUnavailable`) without re-running the check; the next write after that retries it. The caller performing the check still receives the original provider error through normal write-error handling if it is fatal or leaves that connection unusable. That write fails rather than continuing without counts; other callers with healthy connections can continue, including callers using the cached failure during the cooldown. Cancellation by the validation owner is not cached, even when SqlClient reports it as a provider error or an invalid-operation error. A joining caller can cancel its wait without cancelling the shared validation or changing its cached verdict/cooldown. Interrupted session-token setup still disarms or retires the session before propagating cancellation; cancellation itself is not reported as `observationFailed`. After applying a compatible SQL Server DDL refresh or changing definition permissions, restart the DMS host to force capability revalidation. Verdicts are cached for at most 256 recently used effective targets, with one current mapping-set/inventory per target; cold entries, including removed or rotated targets, are evicted as new targets arrive. An eviction causes validation on the next use. Same schema hash alone does not prove trigger compatibility. Session context is cleared before connection reuse; if safe cleanup cannot be proven, the exact connection pool is cleared. This cleanup may cause connection churn for that pool.

Refresh triggers transactionally with the normal DDL provisioning workflow. No new tables or columns are introduced for this telemetry. PostgreSQL generated DDL is unchanged by the observation mechanism.

SQL Server rollout changes existing trigger definitions; it is a generated-DDL change even though it adds no persistent database objects. The effective schema hash does not include those definitions, so a matching hash does not establish compatibility. Stop the host, apply the complete core and extension trigger refresh to an otherwise compatible database, verify runtime definition visibility, and restart before trusting counts. The [relational provisioning guide](RELATIONAL-BACKEND.md#reprovisioning-and-legacy-data-carry-forward) distinguishes compatible refreshes from legacy schemas that require reprovisioning.

## Collection

The DMS host currently publishes `Meter` instruments but does not configure a `MeterProvider` or register an exporter. Collectors must subscribe to the exact meter name `EdFi.DataManagementService.CanonicalWrite`, either through .NET diagnostic tooling or through an OpenTelemetry metrics configuration in the host. OTLP logging configuration alone does not collect metrics. This feature does not add a dashboard, exporter, or deployment-specific telemetry configuration.

Each attempt checks whether a row counter or the per-transaction stamp histogram has an active listener before preparing row observation. With no listener on these row instruments, both providers skip observation SQL, capability validation, and session-context setup. Duration remains independent. A listener attached midway through an attempt starts collecting row measurements with subsequent attempts; an armed attempt always completes its cleanup even if its listener detaches.

Enabled-observation overhead has not been qualified by a provider benchmark. PostgreSQL's forced statistics flush and four-command cost and SQL Server's protocol traffic still require measurement on representative nested and cascade writes. Listener-free execution skips provider observation, but SQL Server's refreshed trigger bodies still contain the added declarations, row-count captures, and opt-in guard.

### View measurements locally

For a DMS process running directly on your machine, install `dotnet-counters` and find the API process:

```powershell
dotnet tool install --global dotnet-counters
dotnet-counters ps
```

If the tool is already installed, use `dotnet tool update --global dotnet-counters`. Replace `1234` below with the API process ID, then start monitoring:

```powershell
dotnet-counters monitor --process-id 1234 --counters EdFi.DataManagementService.CanonicalWrite
```

See the [dotnet-counters reference](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/dotnet-counters) for installation and attachment requirements. Run the tool as the application user or with sufficient diagnostic permissions. Linux tools and the target process must share `TMPDIR` and access to the diagnostic socket.

While monitoring, use an authorized API client to create a descriptor, change its description with PUT, then delete it. Duration measurements appear for the transaction attempts. The content update can increment stamp counts without history inserts; the committed delete emits a tracked-history row. Zero counter increments are omitted. Start the listener **before** the writes: earlier measurements are not retained, and count observation starts with subsequent attempts. Provider prerequisites above still apply.

To save a capture instead of watching the terminal, use:

```powershell
dotnet-counters collect --process-id 1234 --counters EdFi.DataManagementService.CanonicalWrite --format csv --output canonical-write.csv
```

Stop collection with Ctrl+C. Open the CSV in a spreadsheet to plot the captured measurements. Displayed values are aggregated by the tool; they are not a per-request audit log.

### Docker attachment and troubleshooting

Host-side process IDs cannot be used directly for a process inside a Linux container. Run diagnostics tooling in the container or a diagnostics sidecar with access to the target's diagnostic socket; a PID-based sidecar attachment also needs the target's process namespace. The standard API image does not include `dotnet-counters`. See [.NET diagnostic ports](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/diagnostic-port) for attachment options.

The local launcher accepts `DMS_ENABLE_DOTNET_DIAGNOSTICS=true` in its environment file to add [the diagnostics overlay](../eng/docker-compose/local-dms-diagnostics.yml). It shares `/diag` and sets the default `TMPDIR` there. Recreate the API container after enabling it, and give the diagnostics tool access to the same directory and `TMPDIR`. The overlay alone does not start a collector. Rebuild the API image after source changes; SQL Server additionally requires the trigger refresh described above.

If no measurements appear, confirm the listener targets the API process and exact meter name, then send new API writes. If duration appears but expected row counts do not, inspect application logs for `Canonical write counts unavailable` and check the reported provider prerequisite. For the standard local container, use `docker logs -f ed-fi-api`. Retry and exhausted-retry messages are also in those logs; ordinary successful writes do not generate retries.

## Scope exclusions

These instruments cover canonical API resource and descriptor writes that use the observed relational write-session factory overload. Direct SQL, maintenance sessions, document-cache administrative writes, reads, projections, and other noncanonical operations are excluded. Existing document-cache enqueue and wait metrics keep their meanings.
