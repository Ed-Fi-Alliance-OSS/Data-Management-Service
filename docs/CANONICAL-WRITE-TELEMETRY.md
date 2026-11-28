# Canonical Write Telemetry

Canonical write telemetry measures relational transaction attempts made by the API resource and descriptor write paths. It reports elapsed time for each attempt and, after an acknowledged commit, the number of document stamp updates and tracked-history inserts observed in that transaction.

## Instruments

Meter name: `EdFi.DataManagementService.CanonicalWrite`.

| Instrument | Type and unit | Labels |
| --- | --- | --- |
| `edfi.dms.canonical_write.transaction.duration` | Histogram, milliseconds (`ms`) | `resource`, `operation`, `provider`, `target`, `outcome`, `write_kind` |
| `edfi.dms.canonical_write.stamp_updates` | Counter, rows (`{row}`) | `resource`, `operation`, `provider`, `target` |
| `edfi.dms.canonical_write.history_inserts` | Counter, rows (`{row}`) | `resource`, `operation`, `provider`, `target` |

`resource` is the project-qualified initiating API resource. `operation` is `post`, `put`, or `delete`; POST remains `post` whether target resolution inserts or updates. `provider` is `postgresql` or `sqlserver`. `target` is the configured target label used by document-cache metrics. Duration outcomes are `committed`, `rolled_back`, `begin_failed`, `completion_failed`, and `abandoned`; write kinds are `applied`, `noop`, and `none`.

Labels omit document identifiers, payload values, URLs, exception text, trace identifiers, and connection strings. Resource labels come from the loaded schema. Target cardinality grows with the configured tenant/data-store targets, so configure and monitor that count deliberately.

## Measurement boundaries

The duration timer starts immediately before `BeginTransactionAsync`, after connection acquisition and SQL Server observation setup. It includes the PostgreSQL baseline observation, first-phase target capture and authorization, reference resolution, merge, DML, synchronous database cascades, ending observation, and the first terminal commit or rollback call. It excludes connection acquisition, cleanup after the terminal call, and metric/log publication.

An attempted transaction begin produces a duration even when begin fails. A failed connection acquisition produces none. Repeated completion calls and disposal do not create duplicate duration measurements. Disposal without an explicit terminal operation reports `abandoned` after transaction disposal finishes; this label does not assert whether the database committed or rolled back.

Stamp and history counters are emitted only after the database acknowledges commit. The attempt-local counts are discarded after rollback or a failed/uncertain completion. A retry begins a fresh observation. The counters report actual affected rows, including indirect work from cascades, and do not count distinct documents. Initial `Document` inserts and owner mirror writes are excluded from stamp counts; child inserts may still cause stamp updates.

History counters measure inserts into the redesign's `tracked_changes_*` tables, which hold delete tombstones and key changes. An ordinary content update can emit no history rows. These tables replace the earlier journal described as `dms.DocumentChangeEvent`; see [update tracking](../reference/design/backend-redesign/design-docs/update-tracking.md).

All telemetry publication is best-effort and cannot change the write result. Counts may be unavailable even when the write succeeds. A bounded warning identifies the provider, resource, operation, and unavailable reason; it does not log per-row protocol messages.

## Provider prerequisites and rollout

### PostgreSQL

Counts use transaction-scoped `pg_stat_xact_all_tables` statistics for the `Document` table and the exact tracked-history table inventory from the active mapping set. PostgreSQL tracking must be enabled (`track_counts = on`). The observation query runs in a savepoint so an observation query error can be recovered without silently replacing the business write result. If the savepoint cannot be established or recovery fails, the error propagates and commit is not attempted. If tracking is disabled or a required table is absent, counts are unavailable; the API write continues.

Baseline and ending statistics are sampled inside the same explicit write transaction, with the baseline taken before business DML. This excludes pending work from previously completed transactions on a reused connection without allowing a statistics flush between samples. Both reads use observation savepoints. Enabled collection therefore adds six observation command executions to an applied write; no-op attempts need only the three baseline commands.

### SQL Server

Counts use informational messages emitted by the generated canonical write triggers. The runtime validates the complete expected trigger inventory, definitions, enabled state, event set, and observation sites before arming the session protocol. An incomplete, mixed, disabled, invisible, or invalid inventory disables count collection for that mapping-set/target identity while writes continue.

After applying a compatible SQL Server DDL refresh, restart the DMS host so its capability cache validates the refreshed trigger inventory. Same schema hash alone does not prove trigger compatibility. Session context is cleared before connection reuse; if safe cleanup cannot be proven, the exact connection pool is cleared. This cleanup may cause connection churn for that pool.

Refresh triggers transactionally with the normal DDL provisioning workflow. No new tables or columns are introduced for this telemetry. PostgreSQL generated DDL is unchanged by the observation mechanism.

## Collection

The DMS host currently publishes `Meter` instruments but does not configure a `MeterProvider` or register an exporter. A host that collects these measurements must subscribe to the exact meter name `EdFi.DataManagementService.CanonicalWrite` through its OpenTelemetry metrics configuration. OTLP logging configuration alone does not collect metrics. This feature does not add a dashboard, exporter, or deployment-specific telemetry configuration.

Each attempt checks whether either row counter has an active listener before preparing row observation. With no row-counter listener, both providers skip observation SQL, capability validation, and session-context setup. Duration remains independent. A listener attached midway through an attempt starts collecting row counts with subsequent attempts; an armed attempt always completes its cleanup even if its listener detaches.

## Scope exclusions

These instruments cover canonical API resource and descriptor writes that use the observed relational write-session factory overload. Direct SQL, maintenance sessions, document-cache administrative writes, reads, projections, and other noncanonical operations are excluded. Existing document-cache enqueue and wait metrics keep their meanings.
