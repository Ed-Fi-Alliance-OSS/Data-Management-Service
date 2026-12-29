# DMS Performance Harness — Traditional Baseline, Final Gate and Benchmark Comparison

Reproducible cross-provider measurement of traditional `limit`/`offset` GET-many paging,
capturing the pre-change baseline that the performance final gate compares against. The
harness drives the real DMS pipeline in-process (the API integration harness boot), measures
the epic's fixed six-cell matrix, replays plans on a dedicated connection, and writes
machine-readable artifacts that fail loudly whenever the run did not do the expected work.
The paging artifacts never judge timing values; only completeness and internal consistency.
The [benchmark comparison](#benchmark-comparison) builds on the same pipeline to compare an
approved reference build with a candidate and reports advisory timing warnings.

## Layout

| Area | Contents |
| --- | --- |
| `Configuration/` | `PERF_*` environment binding and validation, provider/fixture/scenario catalogs, evidence-run settings and guardrail configuration; `benchmark-profile.json` and its strict loader (`PerfBenchmarkProfile.cs`); the DMS-1357 tracked PrimaryAssociation index read matrix with its descriptor regression controls (`PerfTrackedChangeIndexScenarios.cs`) and its pinned baseline and overlay SQL (`PerfTrackedChangeIndexInputs.cs`, `TrackedChangeIndexes/`), and the bound values its seed must honor (`PerfTrackedChangeIndexSeedContract.cs`) |
| `Fixtures/` | The deterministic 500,000-row fixture definition (with its 10,000-row smoke variant): every student carries one row in each of the four child collection tables plus descriptor-backed values from a fixed descriptor catalog; per-dialect set-based loader SQL, the loader executor, and verification queries; the DMS-1357 baseline and candidate databases (`PerfTrackedChangeIndexPair.cs`, `PerfTrackedChangeIndexPhysicalState.cs`), its synthetic tracked-change rows (`PerfTrackedChangeIndexFixture.cs`), the results they must give (`PerfTrackedChangeIndexExpectations.cs`), and their disposable database and loader (`PerfTrackedChangeIndexDatabase.cs`, `PerfTrackedChangeIndexLoader.cs`) |
| `Measurement/` | Latency measurement, driver command observer, page-selection capture, plan replay per provider, environment capture, the scenario executor, and the full run pipeline; for the benchmark, the serial write executor, the page-identity read observer, the test-only slowdown injection, and the side pipeline; the DMS-1357 statement compiler (`PerfTrackedChangeStatementCompiler.cs`), its timed execution (`PerfTrackedChangeStatementExecutor.cs`), the reads and actual plan captured with it (`PerfTrackedChangeReadEvidence.cs`), and what that plan shows about candidate index seeks and anti joins (`PerfTrackedChangePlan.cs`, `PerfTrackedChangePlanCoverage.cs`, `PerfTrackedIndexSeekUse.cs`); the paired sampling protocol (`PerfPairedProtocol.cs`) and the read gates decided from it (`PerfTrackedChangeReadDecision.cs`); the storage gate (`PerfTrackedIndexStorageDecision.cs`) |
| `Results/` | Versioned artifact records, JSON/CSV writers, the artifact validator, and the run-directory writer; for the benchmark, the side result, the comparison engine and its JSON/CSV/Markdown writer; the DMS-1357 raw evidence file of each shape (`PerfShapeArtifact.cs`) the setup of its run (`PerfTrackedIndexSetup.cs`) and the package of both (`PerfTrackedIndexPackage.cs`) |
| `Smoke/` | Explicit live proofs: loader-vs-POST proof gate, instrumentation probes, six-cell executor smoke, the full-pipeline smoke at 10k scale, and the benchmark side smokes |
| `Runs/` | The evidence-run entry points, configured entirely through `PERF_*` variables, including the benchmark side runs and the comparison report step |
| `HarnessAssemblyTeardown.cs` | Drops the cached per-fixture baseline databases when the harness's tests finish, so repeated runs do not accumulate databases on the server |
| `eng/performance/BenchmarkComparison.psm1`, `invoke-benchmark-comparison.ps1`, `tests/BenchmarkComparison.Tests.ps1` | The benchmark comparison wrapper module, its thin entry script, and the CI Pester test of its orchestration |

The project name deliberately does not match the CI test-discovery globs: CI compiles it via
the solution but never executes it. All executable fixtures here are `[Explicit]`. The
CI-run smoke tests live in `EdFi.DataManagementService.Performance.Harness.Tests.Unit`.

## Prerequisites

- A local PostgreSQL reachable through `ConnectionStrings__DatabaseConnection` (the compose
  container `dms-postgresql`, host port 5435, pinned `postgres:18.6-alpine`).
- A local SQL Server 2025 reachable through `ConnectionStrings__MssqlAdmin` (the
  `dms-mssql-integration-2025` container, host port 14333). `GENERATE_SERIES` requires
  SQL Server 2022+ at database compatibility level 160+; the loader guards this.
- For evidence runs through the capture wrapper, these connection strings are
  credential/option templates only: the wrapper rewrites their endpoint (host/port for
  PostgreSQL, data source for SQL Server) to the digest-validated container's published
  port binding, and refuses to run when the container does not publish the expected port —
  so the measured run cannot lease from a different server than the pinned container.
- Databases must not run on tmpfs for evidence runs.

## Running the smokes

Each smoke leases a fresh DS 5.2 database, so runs are isolated and repeatable.

```powershell
dotnet test src/dms/tests/EdFi.DataManagementService.Performance.Harness -c Release `
    --filter "FullyQualifiedName~Given_Postgresql_BaselineRunSmoke"
```

Available smokes, per provider (`Given_Postgresql_*` / `Given_Mssql_*`):

- `PerfFixtureLoaderSmoke` — loads 10k rows and runs the loader-vs-POST proof gate across
  `dms.Document`, `edfi.Student` and its child collections, `dms.Descriptor`, and tracked-change
  side effects.
- `ObserverProbe` — the instrumentation checkpoint: recorder and driver observer signals.
- `ScenarioExecutorSmoke` — the six-cell matrix with per-request guardrails.
- `BaselineRunSmoke` — the full pipeline writing validated artifacts to a temp directory.
- `TrackedChangeIndexSmoke` — loads the DMS-1357 tracked-change fixture at 40,000 rows per table
  and holds all 268 statements to their expected results before and after the candidate indexes;
  on SQL Server at compatibility levels 160 and 170. Each statement is captured as a measured
  sample would be: timed once without instrumentation, then replayed untimed for its reads and
  actual plan, and refused if any of that evidence is missing or inconsistent. Correctness only: the data is far below the
  workload floors, so its timings are not evidence.
- `TrackedChangeIndexPairSmoke` — loads the same fixture, copies it, and proves that the two databases
  differ only in the candidate indexes, that one shape is measured in alternation through both, and
  that both are dropped, also when the copy is refused. It also runs all ten
  [bulk inserts](#bulk-insert-evidence) once in each variant and one of them through the paired
  protocol. It needs a server of its own, see
  [Paired databases and storage](#paired-databases-and-storage).

### Shared-descriptor regression controls

DMS-1357 measures 248 shapes for the tracked PrimaryAssociation indexes and 20 shared-descriptor
`/deletes` controls beside them: `NoFurtherAuthorizationRequired` and `NamespaceBased`, each over the
five windows, page and count.

- They are controls because there is no descriptor candidate left. The spike proposed a
  `(Discriminator, ChangeVersion)` index; DMS-1404 removed `Discriminator` and ships
  `IX_Descriptor_ResourceKeyId_ChangeVersion` instead. That index is in the baseline and in the
  candidate, and a run stops if either lacks it or has another. The controls carry no benefit, write
  or storage gate; they can only show that the PrimaryAssociation indexes slow descriptor reads.
- Every control reads `GradeLevelDescriptor`, so the two strategies differ only by the namespace
  predicate. DS 5.2 claims authorize that type with `NoFurtherAuthorizationRequired`;
  `NamespaceBased` stands for the few types and claim sets that use it.
- The history has as many rows as each other tracked table, over five descriptor types. One tenth is
  `GradeLevelDescriptor`. Of each type, 40% is in the claimed namespace, and half of that is live
  again, so `/deletes` must leave it out. The live values are the fixture's own eight for each type;
  the live descriptor table is small, and each value was deleted and created again many times.
- `/keyChanges` is not measured. Production answers it for descriptors without a statement, which
  the unit tests hold to no rows and a total count of zero.

### Tracked-change read evidence

What a DMS-1357 sample does and does not show:

- Elapsed time is measured at the client, uninstrumented, and includes a round trip, so elapsed
  ratios of sub-millisecond statements are pulled toward one. Reads and the plan come from an
  untimed replay.
- Every shape is measured on a plan compiled for its own parameter values. On PostgreSQL the
  benchmark connection pins `Max Auto Prepare=0` and `plan_cache_mode=force_custom_plan`. On SQL
  Server the run's own database discards its cached plans before each shape. Production behaves
  differently: Npgsql prepares a statement on its third use, so PostgreSQL may settle on a
  generic plan, and SQL Server reuses a plan across claims and windows. Neither is measured.
- On SQL Server the replay is matched to the timed execution by the cached plan's execution
  count, which is only meaningful while nothing else uses the run's database.
- Seek use is judged on the view probes only. On SQL Server a scan of the index or a key lookup on
  its table anywhere in the probe voids its seeks, even when another arm of the view seeks it.
- The prohibited PostgreSQL anti join is a nested loop whose inner side is not probed by an index
  with a value of the outer row. A join filter over such a probe is reported but not prohibited.
- SQL Server reads are the sum of `STATISTICS IO`, which can exceed the counters in the plan. The
  raw text is kept with the raw plan.

### Paired databases and storage

`PerfTrackedChangeIndexPair` holds the two databases of one configuration. It loads the baseline once,
settles it, copies it and adds the five candidate indexes to the copy.

- **Copy.** PostgreSQL copies the files of a template database. SQL Server restores a checksummed
  backup. Both keep every page where it was, so no second load has to be shown to be equal.
- **Settled state.** After the load every table gets fresh statistics, and then nothing refreshes
  them. PostgreSQL runs `ANALYZE` and a full `VACUUM`, and its tables have autovacuum off. SQL Server
  first rebuilds each index in which the load left deleted entries, which a background task would
  otherwise remove from one database and not the other. It then builds statistics from every row for every column of every table with rows, and then
  `AUTO_CREATE_STATISTICS`, `AUTO_UPDATE_STATISTICS` and Query Store are off. Production leaves all of
  these on and samples, so its estimates can be worse than the ones measured here.
- **Comparison.** Table and index sizes, row counts, statistics, visibility and database options must
  be the same in both databases before the candidate indexes are added. They must be the same but for
  those five indexes afterwards, and again whenever `RequireEquivalentAsync` is called. It should be
  called after the last sample too. On PostgreSQL it does not see a row changed since the copy,
  because nothing refreshes the numbers it reads.
- **Indexes.** Both databases have the shipped shared-descriptor index and the baseline has no other
  secondary index on a tracked table.
- **Caches.** Page caches are never cleared, because that affects the whole server. The two databases
  compete for one cache, and the warm-ups fill it. Cached plans are discarded per database.
- **Storage gate.** Table sizes are read from the baseline before the candidate indexes exist. Each
  table is decided by itself, and exactly 40% or 50% passes. The indexes are measured as built. An
  index grown by inserts has emptier pages and is larger.

A pair refuses to start on a server with any other user database. Copying makes PostgreSQL write
checkpoints for the whole server and fills the disk and memory of either. The backup file of a SQL
Server copy is deleted when it is no longer needed. Start containers for the purpose and point `ConnectionStrings__DatabaseConnection` and
`ConnectionStrings__MssqlAdmin` at them:

```powershell
docker run -d --name dms-perf-pair-postgresql -e "POSTGRES_PASSWORD=<password>" `
  -p 127.0.0.1:54357:5432 postgres:18.6-alpine postgres -c max_locks_per_transaction=256
docker run -d --name dms-perf-pair-mssql -e ACCEPT_EULA=Y -e "MSSQL_SA_PASSWORD=<password>" `
  -p 127.0.0.1:14357:1433 mcr.microsoft.com/mssql/server:2025-latest
```

Pin both images by digest for an evidence run. Remove the containers with `docker rm -f -v`, which also
deletes their data volumes.

`Given_Postgresql_TrackedChangeIndexPairSmoke` and `Given_Mssql_TrackedChangeIndexPairSmoke` prove
the above on the smoke fixture. Their numbers are not evidence.

### Bulk-insert evidence

`PerfTrackedChangeIndexScenarios.WriteShapes` are ten inserts, tombstones and key changes separately into
each of the five tracked tables that get a candidate index. `PerfTrackedChangeIndexPair.PrepareWritesAsync`
prepares those of one table, and `PerfTrackedChangeWriteBench.InsertAsync` runs one of them once.

- **What is measured.** One `INSERT … SELECT … ORDER BY "ChangeVersion"` straight into the tracked table,
  without parameters: 100,000 rows at full scale, one percent of the table, and 400 in the smoke fixture.
  It isolates what the index costs. In production a trigger writes these rows and also updates the
  document and joins it. None of that is measured, so the ratio is not the one a production write has.
- **Input.** Each shape has a `perf_input` table, loaded, verified and settled with the fixture and copied
  with it, so both variants read the same pages. The rows have new documents and ChangeVersions past the
  fixture's. Their people and organizations come from cycles across the whole fixture, in shuffled
  order, so a candidate index is written all over.
- **Synthetic rows.** The API allows identity changes on StudentSchoolAssociation only. The key changes of
  the other four tables cannot occur there and only show what such rows would cost.
- **One execution.** A second insert would meet a changed table, so nothing is replayed: time, reads and
  plan come from the same instrumented execution. PostgreSQL runs
  `EXPLAIN (ANALYZE, BUFFERS, VERBOSE, TIMING OFF, FORMAT JSON)`, SQL Server runs under
  `STATISTICS XML, IO, TIME`.
- **What the time includes.** It is client-side and covers a round trip, planning, reading the input in
  order, the insert, the commit, the instrumentation and returning the plan. What each of these adds, and
  whether it moves the ratio, is not measured. Reads include those of the input.
- **Refused evidence.** The tracked table must have exactly the variant's indexes before the insert, and
  on SQL Server the plan must maintain exactly those; PostgreSQL's plan does not show them. The plan's
  only scan must be of the shape's own input table, which tells the two kinds apart. Afterwards
  every input row must be in the table with the values given. Missing counters, another statement's
  plan or a time or read count of zero are refused too.
- **State.** The insert is committed, into a database made for it alone. See below.

### Write resets and the write gate

Every insert, warm-ups and reruns included, starts from the same physical state of its variant.

- **Templates.** For each measured table both databases of the pair are copied. In the copies every table is
  emptied but the measured one and its two inputs. Sizes, row counts and statistics of those three must be
  what they were before. The pair itself is only copied from, so its reads stay valid.
- **A new database for each insert.** PostgreSQL copies the template's files. SQL Server restores one
  backup of it under a new name. The new database must match the recorded state of its template and hold no
  ChangeVersion past the fixture's. After the insert it is dropped, also when something fails.
- **Why SQL Server does not revert a database snapshot.** While a snapshot exists, the first change of
  each page costs more, and the candidate changes many more pages. A probe on a synthetic table of four
  million rows measured a candidate / baseline ratio near 4 without a snapshot and after `RESTORE`, and
  near 7 with one. It stayed there after several reverts, when the snapshot file received no more writes.
  The samples agreed with each other, so the noise check would not have caught it. The probe chose the
  method and says nothing about the real tables.
- **Files.** Before the SQL Server backup each template gets at least 512 MB of free data space and a log of
  at least 1,024 MB, which every restore keeps. A sample during which a file grew is refused. Emptying the
  other tables makes the backup small but not the data file, which every restore creates at its full size.
- **Freed pages.** SQL Server frees the pages of an emptied table in the background, up to seconds later. A
  backup taken before that holds them all, and every restore writes them again. The backup of a template
  therefore waits until no dropped storage is left, for five minutes at most, and is refused when it holds
  more pages than the remaining tables account for. Its page count is in `Setup`. Other copies are
  made once each and do not wait.
- **Cache.** A new database has nothing in the server's memory. Before the clock starts, the inputs and
  every index of the table that the insert changes at random places are read into it: `pg_prewarm` on
  PostgreSQL, index scans and a `CHECKPOINT` on SQL Server. A bench is refused when the server's cache is
  less than twice that size. PostgreSQL's default `shared_buffers` of 128 MB is therefore too small for a
  full run.
- **What remains in the times.** PostgreSQL logs a whole page at its first change after a checkpoint, and
  copying a database makes one. Each insert therefore pays this for every page it changes, and the candidate
  changes more. A running system pays it after each checkpoint too, but not for every insert. SQL Server
  compiles the insert each time. Neither share has been measured.
- **Evidence.** Each measured sample is handed over with its raw plan, statistics text and reset time before
  it is interpreted. `Setup` has the method, the server settings, and for each variant its file and
  backup sizes and its recorded state, for the artifact.
- **Gate.** Each of the ten inserts is decided by itself in each configuration, by `PerfPairedProtocol`: a
  median ratio of 1.85 on PostgreSQL and 2.00 on SQL Server still passes. An insert whose rerun is noisy
  too is `Blocked`. Data below the workload floors gives `NotEvidence` whatever the ratios are. Reads and
  storage are decided elsewhere and make up for nothing here.

### Read decisions

The rules are those of `22-spike-findings.md` § "Tracked-index evidence protocol". What the code adds:

- A comparison is one shape in one configuration: PostgreSQL, SQL Server at 160 or SQL Server at 170.
  Warm-ups alternate like the measured pairs, `AB` then `BA`.
- Each raw sample is handed over before its plan is interpreted. The decision keeps the numbers and
  the operators of every attempt, but not the raw plans.
- Times come from the last attempt only. Results and plans of a noisy attempt still count, because
  noise does not change them: one pair in which only the candidate compares row by row fails the
  shape.
- Benefit counts from the eight view probes only. An index is verified by a view probe that seeks it
  cleanly in every candidate sample; other probes that do not are kept but do not block.
- Missing, repeated, reordered or contradictory evidence is refused with an error. It is never a
  failed gate, and never a passed one.
- A failure is marked as the known flip only on PostgreSQL, for the narrow-window `/deletes` of a
  PrimaryAssociation whose own plans acquired the prohibited anti join. That shape's elapsed
  regression is marked with it only when all twenty pairs of the deciding attempt acquired it. A
  regression with fewer, or with the flip only in the noisy attempt, is a failure of its own.
  Everything else returns the design for review.
- Data below the workload floors, such as the smoke fixture, gives `NotEvidence` whatever its
  numbers are. `Passed` covers the read gates only and authorizes no index.

### Shape artifacts

`PerfShapeArtifact` stores the evidence of one shape in one configuration as
`<run>/<postgresql|mssql-160|mssql-170>/<shape>.ndjson.gz`, which `gzip -dc` and any JSON tool can read.
Its lines are:

1. `header`: the format and its version, the run ID, the configuration, the shape, the exact SQL and the
   parameters. `sqlDbType` and `size` are null for PostgreSQL, where Npgsql infers the type from
   `valueType` while sending.
2. `execution` and `sample`, once for each measured sample in the order it ran, including both attempts of
   a shape that was noisy. The sample is the captured evidence with nothing left out: the time, the reads,
   the row proof, the actual plan and the provider's statistics, and for an insert its statement and reset
   time. Warm-ups are not stored.
3. `result`: the ratios, noise and medians of each attempt, the ceilings, and what the shape decided.

Each attempt to measure a shape writes a file of its own, whose name ends in `.partial`, and every sample
is written out before the next execution starts. The file gets its final name only after it was read back
and its samples gave the same result again, and it never replaces another. An attempt that fails leaves
its `.partial` file, normally with a last `failure` line. That has the type and error code of each exception,
but not its message, which could quote a connection string. Reading refuses a file of another run,
configuration or statement, and one with missing, repeated or reordered samples, a sample whose raw
evidence does not show its reads, a damaged end, or a result its samples do not give. The environment and
the setup are in the other files of the run.

### Run setup

`PerfTrackedIndexSetup` records, from a live pair and before the first measurement, everything the shape
artifacts of a run depend on. Their run ID names it.

- **Code.** The commit of the worktree, the commit the harness was built at, and uncommitted paths.
  A full run needs a clean worktree and a harness built at its commit. The build records only the commit,
  so rebuild from the clean worktree right before: changes that were built and then discarded do not show.
- **Variants.** The schema hash, the hash of the whole DDL that was executed, the pinned hash of the
  measured objects, and the exact overlay statements.
- **Container.** `PerfMeasuredContainer` reads `docker container inspect` for the container named by
  `PERF_TRACKED_INDEX_CONTAINER` and refuses it unless its image reference includes a digest,
  its database port is published on 127.0.0.1 alone and is the one the connection uses, and the server
  reports the container's host name. All data and log directories the server reports must be on one volume
  of the `local` driver without driver options, and no other mount may be above, at or below them.
  PostgreSQL does not report a WAL directory that `initdb` was told to put elsewhere, so do not use
  `POSTGRES_INITDB_WALDIR`. The environment in Docker's description holds the password and is never copied.
- **Environment.** Server version and settings, the connection string without its password, driver and
  host. On macOS set `PROCESSOR_IDENTIFIER`, because the CPU model is not read there.
- **Data.** Generator version and seed, the bounds, rows and selectivity of each window, both claims with
  the people they reach, the strategy of each resource, the qualifying rows of each cell, and the
  authorized deletes whose identity is live again. The distributions of the tracked tables are counted
  in the baseline: distinct values, fewest and most rows for each identity column, and for each pair of
  education organization and person, or of contact and student. Columns are grouped by each engine's own
  collation, so the two engines can count a few text values differently.
- **State.** A hash of every table, index and statistics object of both variants, those of the loaded tables
  in full, and the table sizes from before the overlay.

The setup needs a volume for the data, which the SQL Server image does not create by itself:

```powershell
docker run -d --name dms-perf-pair-postgresql -e "POSTGRES_PASSWORD=<password>" `
  -p 127.0.0.1:54357:5432 postgres:18.6-alpine@sha256:<digest> postgres -c max_locks_per_transaction=256
docker run -d --name dms-perf-pair-mssql -e ACCEPT_EULA=Y -e "MSSQL_SA_PASSWORD=<password>" `
  -v /var/opt/mssql -p 127.0.0.1:14357:1433 mcr.microsoft.com/mssql/server:2025-latest@sha256:<digest>
```

`It_records_the_setup_of_a_run` in the two pair smokes proves it on the smoke fixture.

### Tracked-index runs

`Runs/Given_TrackedIndexRun` collects the evidence of one configuration: all 10 inserts, then all 268 reads
of the same two databases, one shape at a time.

| Variable | Meaning |
| --- | --- |
| `PERF_TRACKED_INDEX_CONFIGURATION` | `postgresql`, `mssql-160` or `mssql-170` |
| `PERF_TRACKED_INDEX_SCALE` | `full`, or `smoke` for one insert and one read on little data |
| `PERF_TRACKED_INDEX_CONTAINER` | The container the connection string leads to |
| `PERF_RESULTS_DIR` | Fully qualified base directory. Keep it outside the worktree, which must stay clean for the next run |

All four are required, and a run refuses GitHub Actions. There is no way to leave out a part of the full
protocol. A smoke run takes the same path, is named `smoke` in its directory and manifest, and never
decides anything.

1. **Preflight.** Before any database is made: a clean worktree and a harness built at its commit (full runs
   only), the container and its volume, no other databases on the server, and a readable environment.
2. **Setup.** The pair is made and `setup.json` is written before the first measurement. Data below the
   floors ends a full run here.
3. **Shapes.** Each goes into its own file as it is measured, and progress is reported after each. Every table
   first gets a `write-setup-<table>.json` that says how its inserts were prepared.
4. **Checks.** After the inserts and again after the reads, both databases must have the physical state the
   setup recorded, and the container must be the same.
5. **Package.** `manifest.json` has the size and SHA-256 of every file and, for a full run, what the write,
   read and storage gates say of this configuration. An index needs all three in all configurations,
   which no single run can say. The package is then verified as `PerfTrackedIndexPackage.ReadAsync` verifies
   it for any reader: a complete manifest and setup of one run, configuration and scale, and exactly the
   files of the plan, each as its hash says. That neither opens the shapes nor decides their samples or the
   gates again.

A run writes into `<run>.incomplete`, which gets its final name `<run>` last and never replaces anything. A
gate that fails is a result and the run goes on. Any error ends the run, also the timeout of one statement. A
refusal by the preflight leaves no directory. After any later error, and before the package is finished, the
directory keeps its `.incomplete` name, every shape that was completed and the `.partial` file of the one
that was not. `failure.json` says at which stage it ended and has the types and codes of the exceptions.
Their messages are only in the output of the test. An unfinished directory is a diagnosis for whoever ran
it. Do not publish it or take a result from it. A run cannot be resumed.

When only dropping the databases fails, after the package was finished, the test fails too, but the package
keeps its name and is valid: everything in it was measured and checked before. After any failure, databases
or backup files may be left on the server. Remove the container with `docker rm -f -v` before the next run.

The commands for a smoke run, with a container started as above. Set `$env:PROCESSOR_IDENTIFIER` on macOS.
For SQL Server set `ConnectionStrings__MssqlAdmin` instead of the connection string here:

```powershell
$env:ConnectionStrings__DatabaseConnection = "Host=127.0.0.1;Port=54357;Username=postgres;Password=<password>;Database=postgres"
$env:PERF_TRACKED_INDEX_CONFIGURATION = "postgresql"
$env:PERF_TRACKED_INDEX_SCALE = "smoke"
$env:PERF_TRACKED_INDEX_CONTAINER = "dms-perf-pair-postgresql"
$env:PERF_RESULTS_DIR = "<directory outside the worktree>"
git status --short
dotnet build --no-incremental -c Release src/dms/tests/EdFi.DataManagementService.Performance.Harness
dotnet test --no-build -c Release src/dms/tests/EdFi.DataManagementService.Performance.Harness `
  --filter "FullyQualifiedName~Given_TrackedIndexRun" --logger "console;verbosity=normal"
```

For a full run set the scale to `full`, start from a commit with nothing printed by `git status`, and use a new
container for each provider. PostgreSQL needs larger `shared_buffers` than its default, as `Write resets and
the write gate` says. No full run has been made yet.

**Do not start a full run before the design review of DMS-1357.** A pilot suggests that some PostgreSQL
statements exceed the 600 seconds each is given, which would end the run. See
[the pilot report](../../../../reference/design/backend-redesign/epics/10-update-tracking-change-queries/33-tracked-index-pilot-2026-12-28.md).

### Verifying tracked-index runs

`Runs/Given_TrackedIndexVerification` verifies finished runs from their files, without a database, and
prints a verdict. Name their directories in `PERF_TRACKED_INDEX_PACKAGES`, separated by semicolons:

```powershell
$env:PERF_TRACKED_INDEX_PACKAGES = "<postgresql run>;<mssql-160 run>;<mssql-170 run>"
dotnet test -c Release src/dms/tests/EdFi.DataManagementService.Performance.Harness `
  --filter "FullyQualifiedName~Given_TrackedIndexVerification" --logger "console;verbosity=normal"
```

For each run it checks the package, derives schema, DDL, overlay, data, statements and inserts from the
sources it was built from, and refuses a run that recorded anything else. It then reads one shape at a time,
decides it again from its raw samples, decides the gates again, and refuses a manifest that says otherwise.
Table sizes, row distributions and physical states cannot be derived; it takes them from the setup.
Verify runs with the sources at the commit they were measured at, which is in `setup.json`. Later sources
work too while they still derive the same.

One run, full or smoke, is verified by itself, and its `disposition` is null. A disposition needs exactly one
full run of each configuration, all of one commit and the same data, and both of SQL Server from one image
and version. Anything else is refused, which fails the test. A gate that failed does not: it is part of the
verdict, listed with its shape, index or table and the file of its raw samples. The worst consequence of any
failure in any configuration is the disposition of the five PrimaryAssociation indexes, the only category
evaluated:

| Disposition | When |
| --- | --- |
| `Selected` | Every gate passed in all three configurations |
| `BlockedByKnownNarrowDeletesFlip` | Nothing failed but the narrow `/deletes` flip of PostgreSQL the design records. Blocked, not rejected, until DMS-1358 changes the query shape and a dedicated evaluation is made |
| `BlockedByNoise` | A comparison was noisy twice, or no probe showed a benefit while one was noisy. Nothing can be concluded |
| `ReviewRequired` | A gate failed for any other reason, which returns the design for review |

The status of the reads in a run's `decision` does not tell noise from other failures. The disposition and
the `consequence` of each failure do.

## Evidence runs

The entry points are `Runs/Given_<Provider>_TraditionalBaselineRun`, normally invoked through
`eng/performance/invoke-traditional-baseline.ps1`, which handles the baseline worktree
overlay, image digest validation, binding the connection-string endpoint to the validated
container's published port, and environment wiring, and pins the documented
primary-run iteration plan and deep offset (10 warmups / 60 measured / 450,000) as
overridable parameters. Sixty measured iterations make p95 the third-slowest sample rather
than the second, so a tail gate needs three host-side stalls to flip instead of two; the
extra warmups absorb the stalls that cluster in the first measured iterations. The wrapper is
currently Windows-only: it drives the overlay with PowerShell and robocopy. It first takes the
benchmark comparison's host lock, as does `invoke-final-gate.ps1` (`-ReportOnly` too, because
it still builds and runs the harness), and fails while another benchmark run holds it.

| Variable | Required | Meaning |
| --- | --- | --- |
| `PERF_RESULTS_DIR` | yes | Fully qualified base directory; each run writes into a run-id subdirectory |
| `PERF_RUNNER_COMMIT` | yes | 40-hex commit of the harness sources (the subject commit is read from the worktree's git HEAD) |
| `PERF_FIXTURE` | yes | `primary-500k` or `smoke-10k` |
| `PERF_IMAGE_TAG` / `PERF_IMAGE_DIGEST` | yes | The validated image pin recorded in the manifest |
| `PERF_STORAGE_NOTE` | yes | Storage caveat, for example `local docker volume, not tmpfs` |
| `PERF_WARMUP_ITERATIONS` / `PERF_MEASURED_ITERATIONS` | no | Harness floor 5 / 30 (the original DMS-1391 baseline was captured at the floor); both wrappers pin 10 / 60. May be raised, never lowered |
| `PERF_DEEP_OFFSET` | no | Default 90% of the fixture row count (450,000 for the primary fixture) |
| `PERF_ALLOW_CI` | no | Default `false`: runs refuse GitHub Actions because its databases run on tmpfs |
| `PERF_ALLOW_DIRTY_PREFIXES` | no | Semicolon-separated allowlist for dirty worktree paths, matched on path-segment boundaries; defaults to the harness overlay directory. Empty entries are invalid — allow-all exists only as the in-code `AllowAnyDirtyPath` setting the smokes use, never through the environment |

Guardrails run before any measurement: a CI environment or a dirty path outside the
allowlist aborts the run, so baseline evidence cannot be produced from a contaminated tree.

## Baseline capture (overlay procedure)

The subject-under-test commit predates this harness, so the harness is overlaid onto a
worktree of that commit — only new files, never edits:

1. `git worktree add <path> 5656477957eb2f18e827b7969e5079b424596ae0`
2. Copy this project directory (without `bin`/`obj`) into the same relative path.
3. Build the harness csproj there and run the evidence fixtures with `PERF_RUNNER_COMMIT`
   set to the harness-source commit. The run manifest records both commits and the dirty
   overlay paths.

**Legacy paging compatibility.** The current harness no longer compiles against the
subject `5656477`: since #1212 (DMS-1367) it uses the `NpgsqlDataSourceLease`/`AcquireLease`
API that commit lacks, and the benchmark comparison adds references to
`DataStoreOwnershipSnapshot` and `IDataStoreOwnershipReconciler`, which it also lacks. To
recapture the DMS-1391 baseline, use the triple recorded in the retained DMS-1391 run
manifests (`dms-1392-traditional-baseline-raw.zip`, attached to DMS-1392), together:

| Part | Value |
| --- | --- |
| Runner (harness and wrapper) | `0d3241bf92f34a8807e2e444c9b920a2e1afb8b5`, a commit of DMS-1391's PR #1191 that is not on `main`: fetch it with `git fetch origin pull/1191/head` |
| Subject | `5656477957eb2f18e827b7969e5079b424596ae0` |
| PostgreSQL image | `postgres:16.8-alpine@sha256:951d0626662c85a25e1ba0a89e64f314a2b99abced2c85b4423506249c2d82b0` |
| SQL Server image | SQL Server 2025 `@sha256:86cc6144ef39bb0fbed2329e1ad79b13ee82e7b2e4739213a0db0800e668a74a` |

Run `eng/performance/invoke-traditional-baseline.ps1` from a worktree checked out at that
runner commit, so its overlay, digest pins and harness are the ones that produced the
baseline. Start the historical `postgres:16.8-alpine` container first: it differs from the
current `postgres:18.6-alpine` prerequisite, and the wrapper's digest guard refuses any other
image. The pair is verified to build: a `git archive` export of `5656477` on a short `subst`
drive (the paths exceed `MAX_PATH` otherwise), overlaid with the runner commit's harness
directory, builds with `dotnet build <harness csproj> -c Release -p:NuGetAudit=false`
(`NuGetAudit` only silences advisories published after that commit). Its runtime behavior is
attested by the original DMS-1391 run. If the retained manifests are unavailable, the fallback
runner is `d45b508d2`, the last harness/wrapper commit on `main` before #1212, whose wrapper
pins the same two digests.

## Artifact layout (schema 1.3.0)

| File | Content |
| --- | --- |
| `run-manifest.json` | Run/commit/fixture/iteration identity and the full environment identity |
| `results.json` | Six scenario rows: app latency, the driver-observed execute interval (diagnostic only), full-batch replay metrics, plan reference, SQL hash |
| `results.csv` | The same rows in a fixed 29-column order |
| `fixture-manifest.json` | The verified fixture definition and its analytic values |
| `plans/` | Full-hydration-batch replay evidence per cell. PostgreSQL: one `.explain.json` listing every batch statement with the raw `EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON)` document of each DML/SELECT statement. SQL Server: one `.plans.json` index pointing at the per-statement actual `.sqlplan` XML files (arrival order) and the raw `.stats.txt` |
| `sql/` | The one page-selection text, the one hydration-batch text, and per-cell bound parameter values |

The `database` metrics in `results.json`/`results.csv` come from replaying the full captured
hydration batch — the one DbCommand the measured request executed — with the same bound
paging parameters, not from replaying the page-selection statement alone. The page-selection
text and its SHA-256 are still captured separately for the textual SQL gate.

The fixture's one intentionally zero-row hydration statement is the person document-reference
resolution: the optional `personReference` stays null by design, because a faithful nonzero
shape would need one Person document per student (doubling `dms.Document` and shifting every
Document-join measurement) and a shared person would be an unfaithful fan-in. The statement
still executes and is replayed every run; every collection-hydration and descriptor-URI
statement does real, uniform work at every offset.

The replay is an out-of-band, one-shot execution on a dedicated connection: on PostgreSQL
each statement runs under a fresh `EXPLAIN`, which the server plans as a custom plan. What the
measured requests ran under depends on which of three connection regimes produced the run, so
read retained timing and plan evidence against the right one:

1. **The historical pinned baseline (`5656477`, the DMS-1391 runs).** PostgreSQL data sources
   were cached per connection string for the process lifetime, with auto-prepare after 3 uses
   (`AutoPrepareMinUsages = 3`, `MaxAutoPrepare = 256`); SQL Server used SqlClient's default
   pooling. Warm measured requests may therefore execute server-prepared (possibly generic)
   plans the replay does not reproduce: the replay evidences plan shape and work volume, not
   the measured requests' exact plan-caching regime. The effective
   `npgsql_auto_prepare_min_usages` / `npgsql_max_auto_prepare` values, read from a data source
   built by the production `NpgsqlDataSourceCache` code path, are recorded in the run
   manifest's settings.
2. **The current paging host (the traditional-baseline and final-gate entry points).** The
   in-process host never publishes data-store ownership, so when a request's lease on the
   connection string ends, the backend retires that string and clears its pool: every request
   opens a new physical connection and nothing stays prepared. Measured requests run custom
   plans, like the replay, and their latency includes connection setup.
3. **The benchmark comparison host.** Each benchmark side publishes data-store ownership for
   its leased primary right after host start and before any warmup, so connections stay
   pooled and PostgreSQL auto-prepares, as in production. The side records its effective
   connection settings, and the comparison requires them to equal the profile's
   `workload.connection.<provider>` (the drivers' defaults: pooling on, minimum 0, maximum 100,
   plus `NoResetOnClose` and auto-prepare 3/256 on PostgreSQL).

## Final gate (partitioned cursor paging)

The final gate is **manual and off-CI**, like the baseline capture: its fixtures are
`[Explicit]`, the harness project is never discovered by CI, and the in-pipeline guardrails
refuse CI databases. It measures the epic's closed 36-cell matrix and evaluates every
acceptance gate against the DMS-1391 baseline.

Entry points under `Runs/`, configured through the same `PERF_*` conventions:

- `Given_<Provider>_FinalGatePrimaryRun` — one `primary-500k` load measured across three
  ordered phase tests over one shared leased database: pristine (the traditional rerun,
  unfiltered cursor cells, and partitions 1/10/200, with authorization bypassed exactly
  like the baseline capture), authorized (after the set-based association seeding, under
  the relationship claim), and filtered (after the birth-date overlay). The filtered phase
  writes the run directory.
- `Given_<Provider>_FinalGateDescriptorRun` — the separate `descriptors-25k` fixture under
  the real namespace principal (`PERF_DESCRIPTOR_FIXTURE` selects `descriptors-25k` or
  `descriptors-smoke-2k`; default `descriptors-25k`).
- `Given_FinalGateReportRun` — the report step: no database, artifacts in, report out. It
  reads `PERF_REPORT_DIR` plus per-provider directory triplets
  (`PERF_BASELINE_DIR_<PROVIDER>`, `PERF_FINAL_PRIMARY_DIR_<PROVIDER>`,
  `PERF_FINAL_DESCRIPTORS_DIR_<PROVIDER>`, provider `POSTGRESQL` or `MSSQL`), loads and
  revalidates each run (including that every referenced plan-evidence file exists),
  evaluates the gates, and writes `final-report.md` and `final-report.json`.

The wrapper `eng/performance/invoke-final-gate.ps1` sequences everything: it requires the
harness and wrapper sources to be committed clean (HEAD is both runner and subject commit),
validates the running containers against the pinned digests, rewrites the connection-string
endpoints to the validated containers' published ports, runs both evidence fixtures per
provider, and finishes with the report step against the baseline directories.

```powershell
./eng/performance/invoke-final-gate.ps1 -Provider postgresql,mssql `
    -ResultsDirectory C:\perf\final-gate
```

`-ReportOnly` regenerates the report from existing artifact directories without rerunning
any measurement. Baseline directories are always passed explicitly: measured artifacts are
attached to their Jira story rather than kept in the repository, so extract the DMS-1391
baseline attachment and point `-PostgresqlBaselineDirectory` / `-MssqlBaselineDirectory` at
the extracted runs:

```powershell
./eng/performance/invoke-final-gate.ps1 -ReportOnly `
    -ReportDirectory C:\perf\final-gate\final-report `
    -PostgresqlPrimaryDirectory C:\perf\final-gate\postgresql-final-primary-... `
    -PostgresqlDescriptorsDirectory C:\perf\final-gate\postgresql-final-descriptors-...
```

Final-gate artifacts use schema `2.0.0` (the baseline stays at its frozen `1.3.0`). Each
provider produces two run directories — `<provider>-final-primary-<fixture>-<timestamp>`
and `<provider>-final-descriptors-<fixture>-<timestamp>` — with the same file shapes as
the baseline plus: rows carry family/variant/phase, cursor range and start anchor, and
partition request/return counts; the run manifest records the run kind and the phase log
(the association seeding and the overlay, with their analytic facts); `sql/` holds
per-cell selection text, hydration batch text where it is a separate statement, and a
`parameters.json` naming whether the replay values came from the hydration keyset or the
recorded relational command.

The report marks each gate **PASS**, **FAIL**, or **INCONCLUSIVE**. Latency gates are
app-level p50/p95 ratios (1.20x/1.30x; partition 200-vs-1 at 1.25x p50, unfiltered
primary only). Cross-run gates — the traditional shallow regression and the first-cursor
entry cost — additionally require the same fixture identity and a comparable environment
(machine fingerprint, image digest, server version) as the baseline; otherwise they report
INCONCLUSIVE rather than judging numbers measured on different ground. Deep-offset results
are recorded as an observation and are never a gate. FAIL or INCONCLUSIVE in the report is
the finding itself; the report step's test only fails when the report cannot be produced.

Notes for comparison work: app-level p50/p95 can be dominated by hydration work that is
invariant across page offsets, so a page-selection improvement can be diluted to noise in
app-level ratios — the final-gate comparison (DMS-1392) must treat the per-statement plan
metrics, above all the page-selection statement's, as first-class inputs wherever that
dilution applies. `driver_execute_*_ms` is the driver-observed execute/dispatch interval
from provider diagnostics and is diagnostic evidence only: it is not guaranteed to include
reader/result-set consumption — on SQL Server the diagnostic "after" event fires when
`ExecuteReader` returns, before the rows and subsequent result sets are consumed — so it
must not be used as a SQL Server gate quantity. SQL Server `db_cpu_ms`/`db_elapsed_ms` are
indicative only, because `STATISTICS TIME` reports whole milliseconds per statement and the
batch totals sum that integer rounding across every planned statement. The reliable SQL
Server comparison inputs are app-level latency for end-to-end behavior, `db_logical_reads`,
and the per-statement plan/IO evidence under `plans/`. And the epic's ratio gates assume
the final-gate runs reuse the same machine and pinned configuration recorded in the
manifest.

## Benchmark comparison

One unattended command compares an **approved reference** build with a **candidate** build on
one provider. It runs the six traditional paging cells plus one serial Student update that
changes a nested collection, in alternating-order pairs, each side in a fresh process, and
writes a comparison with advisory timing warnings. Timing regressions never fail the command;
an invalid comparison (wrong workload, failed work, unsuitable environment) does.

### Platform and prerequisites

One execution platform is supported, and every comparison checks it:

- Windows 11 x64 on AC power, with English (en-US) performance counter names; Docker Desktop
  with the WSL2 backend; PowerShell 7.2 or later (earlier versions turn the warnings git and
  dotnet write to stderr into errors); the repository's .NET SDK.
- The provider's database container running the pinned image, with every file the database
  stores on Docker **volumes** (never tmpfs or a bind mount). Setup asks the running server
  where its files are, never the container's configuration: PostgreSQL's `data_directory`
  (so a server started with `-D` or `data_directory` elsewhere counts, whatever `PGDATA`
  says) plus the real targets of its `pg_wal` and of each tablespace link (so a WAL moved by
  `POSTGRES_INITDB_WALDIR` counts), and SQL Server's `/var/opt/mssql` plus every file in
  `sys.master_files` and the default data and log paths (so directories moved by
  `MSSQL_DATA_DIR`, `MSSQL_LOG_DIR` or `mssql.conf` count). The paths are read inside the
  container with the image's `psql` or `sqlcmd` and the connection string's login, so it needs
  a user and password; on PostgreSQL that login must be able to read `data_directory`
  (a superuser or a member of `pg_read_all_settings`). Every path, on both providers, is then
  resolved inside the container (`readlink -f`) and must exist, so a symlinked `pg_wal`,
  tablespace or SQL Server data directory is classified by where it points. A path that does
  not exist as written resolves through the one entry in its directory whose name matches it
  ignoring case, because SQL Server on Linux matches file names that way: the pinned image
  reports msdb's files as `MSDBData.mdf` and `MSDBLog.ldf` and stores them in lowercase. A
  setup that cannot read or resolve any path fails with exit 1 rather than classify an
  incomplete list.
  Each path's type is taken from the mount at or above it, and paths of different types record
  the storage as `mixed`. A mount nested inside a path with a different type also records `mixed`, and
  either way the comparison is invalid. Examples: a `pg_wal` volume inside a bind-mounted
  data directory, a tmpfs inside a volume, or SQL Server's `data` and `log` volumes with
  nothing mounted at `/var/opt/mssql`. A volume nested inside a volume-backed data directory,
  such as a separate `pg_wal` volume, is still `volume`. A volume counts only by its backing:
  it must use Docker's `local` driver with no driver options (`docker volume create` without
  `--opt`, or a compose volume without `driver_opts`). A tmpfs-backed volume records `tmpfs`,
  and any other driver or option, or a volume `docker volume inspect` cannot read, records
  `custom-volume`; both make the comparison invalid. The defaults are `dms-postgresql`
  (`postgres:18.6-alpine@sha256:77f585114c32fbca283dc835b0596f4e52b51b4c6662d7810b2f4084f60a1873`)
  and `dms-mssql-integration-2025` (SQL Server 2025
  `@sha256:86cc6144ef39bb0fbed2329e1ad79b13ee82e7b2e4739213a0db0800e668a74a`); pass
  `-PostgresContainerName` / `-MssqlContainerName` and the digest parameters for others.
- A memory limit on the SQL Server container (for example
  `docker update --memory 6g --memory-swap 6g <container>`). Without one, SQL Server sizes
  itself to the whole Docker VM, the VM takes that memory from Windows, and the host-memory
  rule invalidates every side.
- **Only one provider's container running**: stop the other one. No other benchmark or
  harness process, and a quiet host: close heavy applications, because idle host CPU above
  15% on any side invalidates the comparison.
- `ConnectionStrings__DatabaseConnection` (always) and `ConnectionStrings__MssqlAdmin` (for
  `mssql`) set as credential templates. The wrapper replaces their endpoint with the pinned
  container's published port. Do not add pool options: the effective connection settings must
  equal the profile's, which are the drivers' defaults.
- The harness directory, `benchmark-profile.json`, the wrapper module and its entry script
  committed clean: the wrapper records the source `HEAD` as the harness commit.

### The command and the profile

```powershell
./eng/performance/invoke-benchmark-comparison.ps1 -Provider postgresql `
    -BaselineCommit df7e23425beef2de46fa98b3b5b48578cb2d3692 `
    -CandidateCommit <commit> -ResultsDirectory C:\perf\bench -WorktreeRoot C:\dmsb
```

| Parameter | Meaning |
| --- | --- |
| `-Provider` | `postgresql` (alias `pgsql`) or `mssql`; one provider per invocation. Provider and purpose are case-insensitive; the run records the canonical spelling |
| `-BaselineCommit` | Mandatory; must be the profile's `approvedReferenceCommit` |
| `-CandidateCommit` | The build under test; defaults to the baseline |
| `-Pairs` | Comparison pairs; defaults to the profile's `comparison.pairs` (5). Fewer fail setup: the thresholds are calibrated for the median of that many pairs. Only `-Smoke` rehearsals of the purposes other than `Repeatability` and `Detection` may use fewer. More pairs are allowed |
| `-Purpose` | `Candidate` (default), `Calibration`, `Sizing`, `Repeatability`, `Detection` or `BoundaryProbe`; see [calibration, sizing and qualification](#calibration-sizing-and-qualification) |
| `-InjectSlowdown` | `<scenarioId>=<factor>;...`, the test-only slowdown on candidate sides; only for `Sizing` or `Candidate` |
| `-Smoke` | Run the profile's `smokeWorkload` instead of its `workload`; a smoke comparison is never evidence |
| `-WorktreeRoot` | Where each invocation creates a fresh worktree per commit (`<run id prefix>-<commit>`) and removes it when the run ends; keep it short (`MAX_PATH`). Defaults to `dms-bench` beside the repository |
| `-ResultsDirectory` | Each invocation writes a fresh `<provider>-<purpose>-<yyyyMMddTHHmmssZ>-<candidate8>` directory here |

`Configuration/benchmark-profile.json` is the versioned definition of everything a comparison
depends on:

- the supported range and the approved reference commit;
- the `workload`: fixture `primary-500k`, deep offset 450,000, reads 50 warmups / 60 measured
  per cell, writes 1,000 / 200, one request in flight, authorization bypassed, Serilog `Warning`,
  published ownership, and the pinned connection settings;
- the `smokeWorkload` for rehearsals: `smoke-10k`, reads 5 / 30, writes 5 / 20, and fixed
  injection factors;
- the required environment, the comparison rule and thresholds, the detection rule, and the
  environment rules.

Its SHA-256 is recorded in the run plan and in every side, and the report refuses a profile
whose hash differs from the one the run used. A profile at version 1.0.0 or later is frozen: it
must carry each provider's thresholds, qualified environment fingerprint, and detection
factors.

### What one invocation does

1. **Setup.** Any failure returns 1 before any side runs. The wrapper:
   - takes the exclusive host lock `%ProgramData%\EdFi\dms-benchmark.lock`, which the
     paging-baseline and final-gate wrappers also take, so no two harness builds or runs share
     the host. Where `ProgramData` is unset (Linux and macOS, for the final gate), the lock is
     `dms-benchmark.lock` in the temp directory (`/tmp` unless `TMPDIR` is set). The lock is
     per operating system: a WSL shell and Windows on the same machine do not see each other's;
   - requires the harness, profile, module and script to be committed clean;
   - resolves both commits and applies the supported-range and purpose rules;
   - creates the invocation directory;
   - creates a fresh worktree per commit (never reused, so no local edit can be lost; each
     run therefore builds the harness clean), checks the harness directory out from the
     harness commit, so ignored or local files never reach the build, and builds it in
     Release;
   - checks the container's image digest and rewrites the connection-string endpoint;
   - writes `run-plan.json` with a new `runId`.
2. **Each side**, in the recorded order (odd pairs run the baseline first):
   - start the collector and wait until it has both host and Docker samples (30 s at most,
     otherwise the side fails);
   - write `environment.json`;
   - mark the `settle` phase for 60 s and the `idle` phase for 10 s;
   - mark `side` and run the side in a fresh `dotnet test` process
     (`Given_<Provider>_BenchmarkSideRun`), teeing its output to `side.log`; the wrapper sets
     every `PERF_*` variable the side reads and clears `PERF_ALLOW_DIRTY_PREFIXES` and
     `PERF_ALLOW_CI`, so values left in the shell never reach a side;
   - wait at most 10 s until every metric has a sample stamped after the process exited, then
     stop the collector and rewrite `environment.json` with the phase windows and the side
     process's exit code. The side writes `benchmark-side.json` before its test teardown, so a
     side that exits nonzero, or has no recorded exit code, makes the comparison invalid even
     when its evidence is complete.

   The first failed side stops the loop.
3. **The report step** (`Given_BenchmarkComparisonRun`, no database) always runs over the
   invocation directory and writes `comparison.json`, `.csv` and `.md`.

Inside a side, the harness:

- leases a freshly provisioned database built from that commit's own generated DDL and loads
  the deterministic fixture;
- on PostgreSQL, sets `synchronous_commit = off` on the leased database before the host opens
  a connection, and fails the side unless a new session reads it back as `off`. A commit then
  returns without waiting for the WAL flush. On this platform the flush made some fresh sides
  about 40% slower on the write: in a same-build calibration on 2026-11-26, the write's pair
  ratios were 0.718–1.405 with it on and 0.959–1.087 with it off, with the reads unchanged.
  That noise hides the DMS code changes the benchmark compares. The trade-off: a change that
  adds a commit looks cheaper than it would with a flush per commit, and the command counts
  cannot show it either, because they leave out transaction begin and commit. A PostgreSQL
  write comparison therefore says nothing about the cost of an added or split transaction,
  so review a transaction change in the diff itself. `fsync` stays on. SQL Server keeps full
  durability, because its write is stable, so its write comparison still pays for an added
  commit. The paging and final-gate runs keep the server's setting;
- refreshes statistics over every fixture table (`VACUUM (ANALYZE)` on PostgreSQL,
  `UPDATE STATISTICS` on SQL Server);
- on PostgreSQL, compacts every fixture table with `VACUUM (FULL, ANALYZE)`. The stamp
  triggers update each root row during the load, and the dead space a plain `VACUUM` keeps
  varies from load to load. The size of `dms.Document` decides between two near-equal-cost
  plans for the hydration join to the page temp table (an index nested loop or a full-scan
  hash join), so without the rewrite, sides of the same build ran different plans. The
  paging and final-gate runs do not compact;
- publishes data-store ownership;
- runs the six read cells and then the write scenario, each with its warmups before its
  measured iterations. Nothing is cleared between warmup and measurement: the warmups are the
  warm-cache procedure, and they also bring the in-process host to JIT steady state. With 20
  write warmups, .NET was still recompiling the write path during the measured writes
  (about 1 s of compilation inside a 1.6 s phase, a different amount on every side); with
  1,000, the host's CPU per measured write fell from 6–8 ms to about 2 ms. On PostgreSQL, a
  `CHECKPOINT` runs right before the writes. It restarts the server's `checkpoint_timeout`
  timer, so the periodic checkpoint, whose fsyncs slow every commit, cannot overlap the few
  seconds of writes.

The reads mutate nothing. Each write is a `PUT` of a target student's full fixture document
with only `otherNames[0].firstName` changed (`Perf` to `PerfUpdated`). Targets are selected
by a fixed stride with no randomness, and warmup and measured targets are disjoint. A
set-based check before and after the writes proves that exactly the targeted rows changed and
that each child table kept its row count. After the writes, every target, warmup and
measured, is read back by id and must equal the payload written to it, by the same rule the
read check applies to every page item against its fixture document: every value at every
depth, collections equal in length and order, and no member the expected document lacks
except the server's own `id`, `_etag` and `_lastModifiedDate` at the root. So a write that
also changed or added anything else, such as `otherNames[0].lastSurname` or
`otherNames[0].middleName`, fails the side. These
reads carry no `limit` or `offset`, so the slowdown injection neither delays nor counts them.
Every request's status, returned page identities, hydrated collections, and command count are
checked outside the timed window. Provisioning,
loading, warmup and verification are never timed, and every side starts from a fresh
database, so no state carries over between sides; the side drops its databases when it
finishes.

### Environment contract

Two different fingerprints are compared:

- **Within one comparison**, every side must agree on the profile SHA-256, the harness commit,
  the fixture, the log level, the ownership flag, the effective connection settings, the
  instrumentation, and every environment-fingerprint field. Permitted to differ, and listed in
  the report: the subject commit, `EffectiveSchemaHash`, the OS build, the .NET patch version,
  and the Docker version. The .NET major.minor is a fingerprint field, so only the patch can
  differ.
- **Against qualification**, when the profile sets `qualifiedEnvironments.<provider>`, every
  side's fingerprint must equal it: OS family and architecture, the .NET runtime (major.minor,
  `dotnetRuntime`), the GC mode (`serverGc`), machine fingerprint, CPU model and cores, host
  memory, power plan and AC state, Docker VM CPUs and memory, the database container's CPU
  limit, CPU set and memory limit, image digest, server version, database settings, storage
  mount type, and effective connection settings. It never includes the profile hash or the harness commit, so editing the
  profile does not invalidate it. When it is null, the result is labelled `uncalibrated`.

The database settings are an explicit list, read as each setting's effective value for the
session, so a change through `ALTER SYSTEM`, a `-c` flag, `ALTER DATABASE` or `ALTER ROLE` is
captured too:

- PostgreSQL memory, JIT and timing: `shared_buffers`, `work_mem`, `jit`, `track_io_timing`,
  `max_parallel_workers_per_gather`, `plan_cache_mode`;
- PostgreSQL commit and WAL path: `fsync`, `synchronous_commit`, `full_page_writes`,
  `wal_sync_method`, `wal_level`, `wal_compression`, `commit_delay`;
- PostgreSQL checkpoint timing: `checkpoint_timeout`, `max_wal_size`;
- PostgreSQL planner: `random_page_cost`, `seq_page_cost`, `effective_cache_size`,
  `effective_io_concurrency`, and `enable_seqscan`, `enable_indexscan`, `enable_indexonlyscan`,
  `enable_bitmapscan`, `enable_hashjoin`, `enable_mergejoin`, `enable_nestloop`, `enable_sort`;
- SQL Server: the edition, `max degree of parallelism`, `cost threshold for parallelism`,
  `max server memory (MB)`, and the database's read-committed snapshot, snapshot isolation and
  delayed durability options.

A setting off the list is not fingerprinted, so adding one is a deliberate change to this
contract. Settings are never captured by their source, because an override such as
`primary_conninfo` can carry credentials and these values are written to the evidence.

The GC mode is the side process's observed `GCSettings.IsServerGC`. The DMS pipeline runs
inside that process, so server GC changes how the requests being timed allocate and pause. The
mode follows an inherited `DOTNET_gcServer`, or a subject commit's `ServerGarbageCollection`
in a shared `Directory.Build.props` (only the harness directory is overlaid), so either can
change it without anything else changing.

The OS build, the Docker version and the .NET patch are recorded and listed, but they never
invalidate a qualification: they change with routine servicing of the workstation, and pinning
them would force a recalibration after every update. A new .NET major is a new platform, so it
does.

The Docker VM's memory is `docker info`'s MemTotal rounded to the nearest whole GiB, and so is
the database container's memory limit when it has none of its own: MemTotal moved by 8 KiB
for the same 16 GB WSL2 allocation when Docker restarted between two DMS-1019 runs, and an
exact byte count would have invalidated the qualification after every restart. An explicit
`--memory` limit is recorded exactly.

The database container's CPU limit is the smallest of its `--cpus`, its CFS quota
(`--cpu-quota` / `--cpu-period`), the number of CPUs its `--cpuset-cpus` allows, and the Docker
VM's CPUs, so a quota or a CPU pinning changes the fingerprint even though Docker records them
apart from `--cpus`. The CPU set (`databaseCpuset`) records which CPUs that list allows, in
canonical form (`0-3` and `3,2,1,0` are both `0,1,2,3`; empty when unpinned), so moving a pin
to other CPUs, or widening it under the same cap, changes the fingerprint too.

Required values are asserted on every side directly, not only compared between sides: Serilog
`Warning`, ownership published, connection settings equal to `workload.connection.<provider>`,
Windows, x64, AC power online, and a volume mount. Two sides that agree on a disallowed value
are still invalid.

The collector writes `samples.csv` (`timestampUtc,phase,metric,value`):

- the host through `Get-Counter` (CPU %, available MB), at a nominal 1 s interval;
- the database container through `docker stats --no-stream` (CPU %, memory % of its limit,
  cumulative block I/O bytes), at a nominal 2 s interval. A Docker sample is stamped when its
  poll completes.

Every value must be a finite, non-negative number, or the side's artifacts are unreadable. The
rules never read the `phase` column: a sample belongs to the phase whose recorded window,
start inclusive and end exclusive, contains its timestamp. `environment.json` must record the
`settle`, `idle` and `side` windows once each, back to back, each ending after it starts, and
an idle window of at least `idleSeconds` less one host sample interval; otherwise the side is
invalid.

`Get-Counter` fires about every 1.01 s and one Docker poll takes 1 to 2 s, so two host
samplers run offset by half an interval and three Docker pollers run on a fixed schedule
offset by a third. Samples therefore arrive about every half interval.

These rules make a comparison invalid, with the reason:

| Rule | Threshold |
| --- | --- |
| Idle host CPU, mean over the samples stamped inside the `idle` window | at most 15% |
| Idle database CPU, mean over the samples stamped inside the `idle` window | at most 5% |
| Host available memory, any sample | at least 2048 MB |
| Database memory, any sample | at most 90% of its limit |
| Completeness, for each metric and each phase window | samples stamped inside it: at least 90% of its duration divided by the metric's nominal interval |
| Measured-window coverage, for each scenario's measured window and each metric (`i` = its nominal interval) | a sample in `[start − i, start]`, one in `[end, end + i]`, and no gap over `2 × i` across `[start − i, end + i]` |
| Competing harness process and the other provider's container running, each checked before the side's settle phase and again after the side exits; tmpfs storage | none |

A check that cannot answer (a failed WMI query for the battery or the processes, or a failed
`docker ps`) fails the side, so the comparison is invalid rather than assuming a quiet host.
After the side exits, only the process query and `docker ps` run again; every other fact keeps
its pre-side value, so a failure in any other probe after the side cannot fail it.

Workload CPU and I/O during measurement never invalidate a run. The limits of these checks:

- the host counter sees the whole WSL2 VM as host load;
- nothing attributes background activity to its source;
- the competing-process check matches only harness command lines, and only those the wrapper's
  account can read: a non-elevated wrapper sees no command line for elevated processes or other
  accounts' processes, so a harness started by hand from an elevated shell goes unseen;
- the other-container check knows only the other provider's container name;
- the lock keeps out the harness's own wrappers, but the process and container checks sample
  only at side boundaries, so anything else that starts and ends within one side is caught
  only through the memory rules.

They catch a noisy or misconfigured host. They do not prove a quiet one.

### Supported range and baseline approval

`supportedRange.floorCommit` (`df7e2342`) is the oldest commit the pinned harness and fixture
definition are known to measure without adaptation. Setup rejects each of these with exit
code 1 and the reason:

- a commit that does not resolve to a full commit id;
- a commit that does not descend from the floor;
- a baseline that is not `approvedReferenceCommit`.

Broader historical comparison is out of scope. A new reference is approved by a pull request
that changes `approvedReferenceCommit` in the profile; candidates are never promoted
automatically. The reference is re-run beside every candidate, so historical timing artifacts
are supporting evidence only.

### Environment changes and recalibration

A comparison whose sides differ from the frozen `qualifiedEnvironments.<provider>` fingerprint
is invalid. After a change to any fingerprint field (the host, the Docker VM allocation, the
image, a database setting, the connection settings, or the .NET runtime), recalibrate
that provider (see [calibration, sizing and qualification](#calibration-sizing-and-qualification)),
then update its thresholds, fingerprint, and factors in the profile through a pull request.
`Calibration` and `Sizing` runs do not check the frozen fingerprint, so they can derive those
replacements on the changed environment; a mismatch only labels them `uncalibrated`. Every
other purpose stays invalid there until the updated profile is merged. For a connection-setting
change, update `workload.connection.<provider>` first, because every side must match it; the
frozen fingerprint keeps the old settings until the calibration replaces it.

### Results and exit codes

| Exit code | Meaning |
| --- | --- |
| `0` | A valid comparison: `acceptable`, or `suspected-regression` (warnings are advisory) |
| `1` | Setup failed or the pair was rejected (no side ran), or the report could not be produced or read |
| `2` | `invalid`: a failed or missing side, the wrong workload, failed operations, a violated rule, or an incompatible environment |

A scenario is a **suspected regression** when the median of its per-pair
`candidate p50 / baseline p50` ratios exceeds `1 + threshold`. Profiles 1.0.0 and later carry each
provider's calibrated per-scenario thresholds (see the qualification evidence); a provisional
profile uses 10% everywhere. Each provider is compared only with its own baseline. An invalid
comparison still reports each scenario's statistics, but every scenario's result is `invalid`.

### Artifacts and interpretation

The invocation directory holds:

- `run-plan.json`: run id, purpose, commits, profile hash, injection, and order;
- `wrapper.log`, the entry script's transcript (a setup failure has no invocation directory and
  leaves it in the results directory as `wrapper-<yyyyMMddTHHmmssZ>-<id>.log`);
- `comparison.json`, `.csv`, `.md`, and `.log`;
- `pairs/NN/<role>/` for each side: `benchmark-side.json`, `environment.json`, `samples.csv`,
  `side.log`, and the side's paging run directory with its unchanged schema 1.3.0 artifacts,
  including the plan evidence under `plans/`.

`benchmark-side.json` names its paging run (`readRun.runId`, the directory's name) and records
the SHA-256 of that run's `results.json`, where the read latencies come from. The report reads
only that run and rejects the side when the run's manifest or results are not the ones the side
measured. In a same-build run the commits cannot tell the sides apart, so this is what keeps one
side's timings from passing as another's. The other side files are already tied to their side:
`benchmark-side.json` and `environment.json` by run, pair and role, and `samples.csv` by the
measured-window coverage rule.

Build logs (`build-<run8>-<commit12>.log`, one per run and commit) stay in the results directory,
so a failed setup keeps them too. `<run8>` is the first 8 hex digits after `run-` in
`run-plan.json`'s `runId`, as in the run's worktree names.

- `comparison.json` (`benchmark-comparison 1.0.0`) carries:
  - the result, exit code, and purpose;
  - `evidence` (false for smoke) and `qualificationEligible`;
  - labels: `demonstration` when injected, `uncalibrated`, `unqualified`, `smoke`.
    `unqualified` marks a calibrated provider missing from `detection.qualifiedProviders`:
    its warnings use the calibrated thresholds, but its qualification set did not pass, so its
    detection sensitivity is the one recorded under the qualification evidence, not the
    declared target. The label changes neither the result nor the exit code, and
    `comparison.md` explains it in one line under the result;
  - the run-plan profile hash, the invalid and not-eligible reasons, and the permitted
    differences;
  - every scenario's statistics, and the calibration, detection, or sizing block.

  The wrapper returns its `exitCode`.
- `comparison.csv` has one row per scenario and pair plus a `combined` row per scenario. The
  `diagnostic_` columns are read diagnostics, blank for the write.
- `comparison.md` is the human-readable report.
- **Latency.** p50 drives the verdict. p95 is always reported but never warns, because no
  provider or scenario has p95 qualification evidence; a regression that only affects the tail
  can be missed. Warning on p95 would need its own per-provider, per-scenario thresholds and
  qualification runs. p99 is
  descriptive and limited by the sample size: nearest-rank p99 over 60 read samples is the
  maximum, and over 200 write samples it is the third slowest.
  No throughput is reported: this is serial latency with one request in flight, not capacity.
- **Command counts** are driver command executions per request, counted from Npgsql's
  `ActivitySource` (activities carrying a statement) and SqlClient's `DiagnosticListener`
  command events. Connection opens, pool resets and transaction begin/commit are not counted,
  although they add network round trips, so a command count is not a round-trip count. Each read executes exactly one command (the executor rejects anything
  else); the write records its distribution, currently two commands per `PUT` on both
  providers.
- The driver-observed execute time is diagnostic only (see the final-gate notes above).

### Reproducing a reported regression

1. Read `comparison.md`: which scenarios are flagged, their per-pair ratios and spread, and
   whether the profile was `uncalibrated` for that provider.
2. Rerun the same command with the same commits on the same host, ideally with more pairs
   (`-Pairs 10`). A real regression flags again with a similar median ratio; noise does not.
3. Compare the flagged scenario's sides: the command counts in `comparison.csv`, the plan
   evidence under each side's `plans/`, and the environment facts in `environment.json`.
4. Narrow the change down with `-Purpose Candidate` runs on commits between the reference and
   the candidate. Every candidate must descend from the floor commit.

### Calibration, sizing and qualification

Detection is declared before any qualification run: a **+20%** client p50 increase on
`student-put-collection-update` and `traditional-offset-deep/25`. The read was
`traditional-offset-zero/25` until 2026-11-27; it moved before qualification, because SQL
Server measures that roughly 7.5 ms request too unevenly to demonstrate detection (see the
qualification evidence). A test-only
`IStartupFilter` injects it on candidate sides only, busy-waiting `factor × the request's own
pipeline time` and counting the requests it affected. A `Detection` run detects the declared
slowdown only when all of these hold:

- both demonstration scenarios are flagged;
- each one's observed increase lies in
  `[max(target − 2 pp, threshold + 5 pp), target + 5 pp]`, which is 18–25% while the
  threshold is at most 13%;
- no other scenario is flagged.

The threshold uses the median deviation because the verdict uses the median ratio: the median
moves only when a majority of pairs move, so one disturbed pair cannot raise the threshold any
more than it can raise the verdict.

A demonstration scenario whose threshold exceeds 13% cannot qualify. Recalibrate it with more
samples or pairs, never by raising the target or widening the band.

Every purpose except `Candidate` requires baseline = candidate = the approved reference, so
the injection is the only controlled difference:

| Purpose | Injection | Pairs | Output |
| --- | --- | --- | --- |
| `Calibration` | none | 5 or more | `calibration`: each scenario's derived threshold `max(5%, 2 × median \|pair ratio − 1\|)`, rounded up to a whole percent, with that median deviation, the spread (the largest deviation, descriptive), and the observed fingerprint |
| `Sizing` | `-InjectSlowdown`, required | 5 or more | `sizing`: for each demonstration scenario, `in-band` (20% ± 2 pp), `adjust` with `suggestedFactor = factor × 0.20 / observed`, or `inconclusive`; `nextFactor` is always defined |
| `Repeatability` | none | 5 or more | must show no warnings; qualification evidence |
| `Detection` | the frozen `detection.injectionFactors` | 5 or more | `detection`: the frozen rule above; qualification evidence |
| `BoundaryProbe` | the frozen factors × `threshold / 0.20` | the profile's pair count or more | the outcomes, reported whatever they are |

Only `Repeatability` and `Detection` can be `qualificationEligible`, and only with a frozen
profile, at least five pairs, the full workload, and exactly the injection the purpose
requires. Everything else is a diagnostic.

The procedure, for each provider, one provider at a time:

1. Run one `Calibration` with at least 5 pairs.
2. Size each demonstration scenario with 5-pair `Sizing` runs: start at factor 0.20, then use
   for each scenario the mean of the `suggestedFactor` of every run so far (an in-band run
   counts its own factor; an inconclusive run counts nothing), not the last run's
   `nextFactor` alone: one run's observed increase moves a few points at the same factor, so
   following each run chases that noise. Stop when both are in band, after four runs, or after
   two consecutive inconclusive runs for one scenario. Freeze the factor of the in-band run.
3. Once both providers have in-band factors and every derived demonstration threshold is at
   most 13%, write all thresholds, fingerprints, and factors into the profile in one edit and
   bump `profileVersion` to 1.0.0.
4. Qualify: one `Repeatability` run, three `Detection` runs, and one `BoundaryProbe` run. Keep
   every run, including unsuccessful ones.

`-Smoke` runs any purpose on the small workload to rehearse the mechanics. Smoke runs are
never evidence.

### Qualification evidence

**Frozen: profile 1.0.0**, 2026-11-27, after the commit-flush fix and the move of the
demonstration read to `traditional-offset-deep/25` (both below); **1.0.1**, 2026-11-28,
re-sized the SQL Server write factor after two failed `Detection` runs (see the qualification
runs); **1.0.2**, 2026-11-30, adds `detection.qualifiedProviders` (`postgresql` only), so SQL
Server reports carry the `unqualified` label, and removes `comparison.p95WarningsEnabled`
(it was off; p95 stays descriptive); **1.0.3**, 2026-11-30, adds the GC mode to both
fingerprints as `serverGc: false`, the value all 210 run manifests of the retained runs
record; **1.0.4**, 2026-11-30, removes `detection.requiredRepeats`, which nothing read (the
three `Detection` runs are the procedure's rule, step 4). None of 1.0.2, 1.0.3 and 1.0.4
changes a threshold, a factor or any other fingerprint value, so the runs below stand. It
carries:

| | PostgreSQL | SQL Server |
| --- | --- | --- |
| Calibration run | `postgresql-Calibration-20261126T200832Z` | `mssql-Calibration-20261127T011706Z` |
| p50 thresholds | 5% for every scenario | zero/25 9%, zero/500 6%, shallow/25 11%, shallow/500 6%, deep/25 5%, deep/500 5%, write 8% |
| Write factor (sizing run → increase) | 0.20 (`20261127T130831Z` → 18.3%) | 0.1653, the mean implied factor of six runs (1.0.0: 0.1576, `20261127T144924Z` → 20.7%) |
| deep/25 factor (sizing run → increase) | 0.20 (`20261127T130831Z` → 20.3%) | 0.20 (`20261127T144924Z` → 21.5%) |
| Qualified fingerprint | the calibration's observed fingerprint, Docker VM memory rounded to the GiB | the calibration's observed fingerprint, Docker VM memory rounded to the GiB |

**Qualification runs.** PostgreSQL, profile 1.0.0:

| Run | Result |
| --- | --- |
| `Repeatability` `20261127T183901Z` | acceptable in every scenario (−0.4% to +0.9%); qualification eligible |
| `Detection` `20261127T220059Z` | passed: write +23.1%, deep/25 +19.2%, nothing else flagged |
| `Detection` `20261127T234153Z` | passed: write +20.9%, deep/25 +19.8%, nothing else flagged |
| `Detection` `20261128T012251Z` | passed: write +22.3%, deep/25 +19.2%, nothing else flagged |
| `BoundaryProbe` `20261128T030336Z` | factors × 0.05 / 0.20: deep/25 +5.1% flagged, write +5.0% not flagged (the rule is strictly above the 5% threshold) |
| Invalid, kept | `Repeatability` `20261127T165838Z` (a 3 s gap in the host samples); `Detection` `20261127T201908Z` (idle host CPU 48.9%, a background process) |

The two retained `BoundaryProbe` reports (`20261128T030336Z`, `20261128T145723Z`) also print
"Frozen detection rule: **failed**". That verdict does not apply to a probe, whose factors aim
at the threshold rather than the target, and later reports omit it.

SQL Server, profile 1.0.0: `Repeatability` `20261128T044506Z` was acceptable in every scenario
(−2.5% to +1.2%) and qualification eligible. Both `Detection` runs failed the frozen rule on the
write alone: `20261128T064202Z` write +17.5%, deep/25 +20.5%; `20261128T083929Z` write +16.9%,
deep/25 +19.8%. The write was flagged each time, well above its 8% threshold, but under the
band's 18% floor, and nothing else was flagged. The remaining runs at that factor were not
made. The six SQL Server runs at a known write factor implied 0.1476, 0.1765, 0.1487, 0.1523,
0.1801 and 0.1865 for +20% (mean 0.1653, standard deviation 0.0176, about ±2.1 points of
observed increase), so profile 1.0.1 sets the mean. Its thresholds and fingerprints are those
of 1.0.0, so the injection-free `Repeatability` run stands.

Under 1.0.1, `Detection` `20261128T124927Z` failed the same way: write +17.9% (flagged, under the
18% floor), deep/25 +21.5%, nothing else flagged. **SQL Server is not qualified**, and the
remaining runs were not made: a set needs three passing `Detection` runs, and a failed run is
never rerun to look for a pass. The runs show a drift, not only noise: the factors the sizing
runs implied on 2026-11-27 (0.148, 0.177, 0.149, 0.152) and those the `Detection` runs implied
on 2026-11-28 (0.180, 0.187, 0.185) do not overlap, with baseline write p50s of 10.1–10.8 ms on
both days. No frozen factor keeps the injected write inside a 7-point band when its response
to the injection moves between days on this host.

**Where qualification stands:**

- **PostgreSQL is qualified** on this workstation: calibrated thresholds, five same-build pairs
  with no warning, the declared +20% slowdown detected in three of three runs inside the band,
  and the boundary probe reported.
- **SQL Server is calibrated but not qualified**: its thresholds come from calibration and its
  `Repeatability` run raised no warning, and the injected write slowdown was flagged in every
  run (16.9–17.9% against an 8% threshold), but the frozen rule's band floor (18%) was missed
  in all three `Detection` runs. Its demonstrated sensitivity is therefore a flagged slowdown
  of about 17–18% on the write and 20–21.5% on deep/25, not the declared +20% under the
  frozen rule. Its `BoundaryProbe` `20261128T145723Z` (factors × threshold / 0.20: write 0.0661,
  deep/25 0.05) observed write +6.7% against 8% and deep/25 +3.6% against 5%, neither flagged.
- **The SQL Server result is accepted as this story's outcome** (2026-11-30). Its
  demonstrated sensitivity above stands as recorded, and no further campaign runs on this host.
  Lowering the band floor now would change a frozen rule after seeing the results. Every SQL
  Server report carries the `unqualified` label, so a reader does not take its warnings as
  proof that it detects the declared +20%.

**Validity checks tightened after these runs.** The runs above, made on 2026-11-27 and
2026-11-28 with five pairs each, used the harness as of those days. Three of its validity
checks were tightened on 2026-11-30:

- **Paging.** Every item on a page is now equal to its fixture document, apart from the
  server's root `id`, `_etag` and `_lastModifiedDate`. The runs above
  checked every item's position and identity, but checked the hydrated collections only on
  the first and last items.
- **Writes.** Every written document is now read back by id and must equal its payload by
  the same rule.
  The runs above checked only the changed first names and each child table's row count.
- **Storage.** The server now reports where every database file is (PostgreSQL's
  `data_directory`, `pg_wal` and tablespaces; SQL Server's `sys.master_files` and default
  paths), a volume counts as `volume` only by its backing (Docker's `local` driver with no
  options), and paths of different types record `mixed`. The runs above recorded `volume`
  from the mount type at the configured data directory alone.

All three run outside the timed window, so they can fail a run but never change its
timings. The retained runs were not repeated under the stricter checks.

Rounds 1 to 4 below (profiles 0.1.0 to 0.3.0) did not qualify: three of the four provider and
demonstration-scenario combinations stayed above the 13% threshold limit or never sized into
the band. Until the freeze, comparisons were labelled `uncalibrated`, used the provisional 10%
threshold, and could not run `Detection` or `BoundaryProbe`.

Every run is kept, including the invalid ones, in the evidence archive attached to DMS-1019.
Each run's `run-plan.json` records its harness commit and profile hash.

**Final calibration**, round 4: profile 0.3.0, 5 pairs per provider, baseline = candidate =
`df7e2342`, each scenario's spread followed by its derived threshold under the worst-pair rule
these rounds used, `max(5%, 2 × max \|pair ratio − 1\|)`:

| Scenario | PostgreSQL | SQL Server |
| --- | --- | --- |
| `traditional-offset-zero/25` (demonstration) | 10.6% → **22%** | 9.7% → **20%** |
| `traditional-offset-zero/500` | 5.0% → 10% | 3.1% → 7% |
| `traditional-offset-shallow/25` | 2.5% → 5% | 10.7% → 22% |
| `traditional-offset-shallow/500` | 7.1% → 15% | 2.8% → 6% |
| `traditional-offset-deep/25` | 7.0% → 15% | 2.1% → 5% |
| `traditional-offset-deep/500` | 6.0% → 13% | 2.0% → 5% |
| `student-put-collection-update` (demonstration) | 30.4% → **61%** | 6.1% → **13%** |

**Sizing history**, SQL Server, round 4, 5 pairs per run, shown as factor → observed p50
increase:

| Run | `student-put-collection-update` | `traditional-offset-zero/25` |
| --- | --- | --- |
| 1 | 0.20 → 23.4% (adjust) | 0.20 → 23.9% (adjust) |
| 2 | 0.1711 → 14.0% (adjust) | 0.1675 → 15.1% (adjust) |
| 3 | 0.2446 → 28.8% (adjust) | 0.2223 → 25.2% (adjust) |
| 4 | 0.1698 → 20.8% (**in band**) | 0.1767 → 22.7% (adjust) |

The SQL Server write met the freeze criteria, a 13% threshold and an in-band factor of 0.1698,
but it is not qualified: the qualification runs need a frozen profile. Its offset-zero/25 read
did not size into the band after four runs. PostgreSQL was not sized in round 4, because
both of its demonstration thresholds were already over the limit.

**Demonstrated sensitivity.** All four of the round-4 SQL Server sizing runs flagged both
injected scenarios, with observed increases of 14–29%, and flagged no other scenario.
Earlier 2-pair sizing runs flagged the injected scenarios whenever the observed increase
exceeded the provisional threshold. Two of the PostgreSQL ones also flagged scenarios that
were not injected: five in round 1, from the plan flip, and `traditional-offset-shallow/500`
in round 2. Near-boundary probes were not run, since they need frozen
factors. The injection is the test-only `IStartupFilter`: on candidate sides only, it
busy-waits `factor × the request's own pipeline time` and counts the requests it affected,
and every comparison checked those counts.

**What calibration changed in the harness.** Each round exposed a source of same-build
variance:

| Round | Profile | Finding | Change |
| --- | --- | --- | --- |
| 1 | 0.1.0 | PostgreSQL sides of one build ran two plans for the hydration join (read thresholds up to 155%) | Benchmark sides compact the fixture with `VACUUM (FULL, ANALYZE)` |
| 2 | 0.1.0 | PostgreSQL write split per side (82%); SQL Server's fast reads too noisy for 2-pair sizing | A `CHECKPOINT` before the writes; 300 measured reads (0.2.0); 5-pair sizing |
| 3 | 0.2.0 | The write still split. About 1 s of JIT compilation ran inside the 1.6 s write phase | 1,000 write and 50 read warmups, back to 60 measured reads (0.3.0) |
| 4 | 0.3.0 | Host CPU per write fell from 6–8 ms to about 2 ms; the remaining spread came from single disturbed pairs | None: closed as unqualified |
| Diagnostic | 0.3.0 | The PostgreSQL write's slow sides come from the commit flush (see below) | Benchmark sides set `synchronous_commit = off` |

**Why it did not qualify:**

- The derived threshold uses the single worst pair. On PostgreSQL, the quiet pairs agreed
  within about 2% (read ratios 1.006–1.012, write ratios 0.977–0.988), while the pairs measured
  at 16–24% host CPU set the thresholds.
- On the quiet SQL Server calibration, one pair of the five set the offset-zero/25 threshold:
  its ratios were 1.097, 0.959, 1.020, 1.005 and 1.029.
- Even with 5 pairs, the observed increase moved 4–7 pp between runs at nearly the same
  factor, against the ±2 pp sizing band.
- The PostgreSQL write varies 5–6.5 ms between fresh sides even when the host is quiet, with
  identical plans and statement times. The rest of the request time is commit flush and
  Docker networking on the Windows/WSL2 host, outside the harness.

**Threshold rule changed after round 4.** The derived threshold now uses the median per-pair
deviation instead of the largest (see the `Calibration` row above). The target, the detection
band and the 13% limit are unchanged. Re-deriving round 4's calibration runs with it:

| Demonstration scenario | PostgreSQL | SQL Server |
| --- | --- | --- |
| `traditional-offset-zero/25` | 22% → **5%** | 20% → **6%** |
| `student-put-collection-update` | 61% → **28%** | 13% → **6%** |

Both SQL Server demonstrations and the PostgreSQL read are now within the 13% limit. The
PostgreSQL write is not: two of its five pairs moved (ratios 0.860, 0.988, 0.977, 1.304,
1.189), so its median deviation is 14%, which matches the side-to-side write variance described
above. Applying each run's new thresholds to the provider's other same-build calibration runs
flagged nothing except against an invalid run (host memory pressure) and a run from before the
JIT warmup fix. The profile stays at 0.3.0 until recalibration under the new rule.

**Commit-flush diagnostic**, 2026-11-26: two 5-pair PostgreSQL `Calibration` runs at the
reference commit, harness `79633ddf`, back to back on the same container, with the server's
`synchronous_commit` changed between them (both runs valid, every environment rule passed):

| `synchronous_commit` | Write p50 per side (ms) | Write pair ratios | Write median deviation, threshold | Read thresholds |
| --- | --- | --- | --- | --- |
| `off` | 3.66–4.26 | 1.087, 0.991, 1.015, 0.959, 0.977 | 2.3%, **5%** | all 5% |
| `on` | 4.40–4.67, and two sides at 6.19 and 6.29 | 1.405, 1.001, 1.001, 1.039, 0.718 | 3.9%, **8%** (spread 40.5%) | all 5% |

With the flush, two of ten fresh sides ran about 40% slower on the write, as several did in
round 4; without it, none did. The median rule tolerates one or two such pairs in a
calibration, but a `Sizing` or `Detection` run in which most pairs contain a slow side reads
as a different increase each time. Benchmark sides now set `synchronous_commit = off`
themselves (see what a side does, above), so this needs no prerequisite.

**Demonstration read moved to `traditional-offset-deep/25`**, 2026-11-27. With the flush fix,
PostgreSQL sized both original demonstration scenarios in band on its first run at factor 0.20
(write +19.9%, offset-zero/25 +19.3%, pair ratios 1.18–1.22, nothing else flagged). SQL Server
did not: after its calibration (offset-zero/25 9%, write 8%), three `Sizing` runs observed

| Run | Write factor → increase | offset-zero/25 factor → increase |
| --- | --- | --- |
| 1 | 0.20 → 27.1% | 0.20 → 28.1% |
| 2 | 0.1474 → 16.7% | 0.1423 → 22.4% |
| 3 | 0.1769 → 23.8% | 0.1271 → 13.6% |

The factor each run implies for +20% moved by about 20% between runs. Bootstrapping the SQL
Server calibration's samples showed why for offset-zero/25: a side's p50 of 60 requests of
about 7.5 ms carries a 3.4% sampling error and sides differ by 4.5%, against 0.8% and 1.9% for
`traditional-offset-deep/25` (about 135 ms) and 0.3–0.4% and 1.7–1.8% for every PostgreSQL
read. Five times the samples would still leave about 3.3%, so the read would miss the 18–25%
detection band in most sets of three `Detection` runs. The deep page measures the same paging
path with the noise of the reads that do size, so it became the demonstration read, and
sizing switched to the mean factor above.

**Environment:**

- Windows 11 build 26300 x64 on AC power, Balanced power plan; an Intel Family 6 Model 141
  CPU with 16 logical cores and 32 GB of memory.
- Docker 29.9.3 with a WSL2 VM of 16 CPUs and 16 GB.
- PostgreSQL 18.6 (`postgres:18.6-alpine@sha256:77f58511…`) with no container limits.
- SQL Server 2025 CU7 (`@sha256:86cc6144…`) limited to 6 GB.
- .NET 10.0.15, Npgsql 8.0.4, Microsoft.Data.SqlClient 6.1.5.

The host was a shared workstation, not a dedicated benchmark machine. One SQL Server
calibration was invalid because host available memory fell below 2,048 MB with desktop
applications open: start a SQL Server run with at least 12 GB available.

**Limitations:**

- This is pilot evidence for repeatability, not a statistical guarantee.
- Warnings are p50-only, so a regression that only affects the tail can be missed.
- One platform and one host were measured.
- Fast scenarios (about 5–10 ms) vary more between fresh processes and databases than the
  ±2 pp sizing band allows on this host.

To qualify the profile, repeat the procedure above on a dedicated, idle host.
