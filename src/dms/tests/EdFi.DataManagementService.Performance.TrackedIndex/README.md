# DMS-1357 Tracked-Index Benchmark

Measures whether the candidate indexes for the tracked PrimaryAssociation tables pay for themselves: the
reads they should speed up, the inserts they slow down and the storage they take. It builds on the
[performance harness](../EdFi.DataManagementService.Performance.Harness/README.md) and shares its providers,
environment capture, plan capture and artifact rules.

**Keep this code out of the harness project.** The
[benchmark comparison](../EdFi.DataManagementService.Performance.Harness/README.md#benchmark-comparison) copies
the harness directory onto the approved reference commit and builds it there, and this code needs test
helpers which that commit does not have.

## Layout

| Area | Contents |
| --- | --- |
| `Configuration/` | The read matrix with its descriptor regression controls (`PerfTrackedChangeIndexScenarios.cs`), the pinned baseline and overlay SQL (`PerfTrackedChangeIndexInputs.cs`, `TrackedChangeIndexes/`), the bound values the seed must honor (`PerfTrackedChangeIndexSeedContract.cs`) and the settings of a run (`PerfTrackedIndexRunSettings.cs`) and of a diagnosis (`PerfTrackedIndexDiagnosisSettings.cs`) |
| `Fixtures/` | The baseline and candidate databases (`PerfTrackedChangeIndexPair.cs`, `PerfTrackedChangeIndexPhysicalState.cs`), the synthetic tracked-change rows (`PerfTrackedChangeIndexFixture.cs`), the results they must give (`PerfTrackedChangeIndexExpectations.cs`), their disposable database and loader (`PerfTrackedChangeIndexDatabase.cs`, `PerfTrackedChangeIndexLoader.cs`) and the bulk inserts (`PerfTrackedChangeWriteBench.cs`, `PerfTrackedChangeWriteInput.cs`) |
| `Measurement/` | The statement compiler (`PerfTrackedChangeStatementCompiler.cs`), its timed execution (`PerfTrackedChangeStatementExecutor.cs`), the reads and actual plan captured with it (`PerfTrackedChangeReadEvidence.cs`), and what that plan shows about candidate index seeks and anti joins (`PerfTrackedChangePlan.cs`, `PerfTrackedChangePlanCoverage.cs`, `PerfTrackedIndexSeekUse.cs`); the paired sampling protocol (`PerfPairedProtocol.cs`); the read, write and storage gates (`PerfTrackedChangeReadDecision.cs`, `PerfTrackedChangeWriteDecision.cs`, `PerfTrackedIndexStorageDecision.cs`); the run itself (`PerfTrackedIndexRun.cs`) |
| `Results/` | The raw evidence file of each shape (`PerfShapeArtifact.cs`), the setup of its run (`PerfTrackedIndexSetup.cs`), the package of both (`PerfTrackedIndexPackage.cs`) and its offline verification (`PerfTrackedIndexVerification.cs`) |
| `Smoke/` | Explicit live proofs on little data |
| `Runs/` | The entry points of an evidence run, of the verification and of a diagnosis, configured through `PERF_*` variables |

As in the harness, every fixture here is `[Explicit]`: CI compiles the project but never executes it. Its
unit tests are in `EdFi.DataManagementService.Performance.Harness.Tests.Unit`.

## Running the smokes

```powershell
dotnet test src/dms/tests/EdFi.DataManagementService.Performance.TrackedIndex -c Release `
    --filter "FullyQualifiedName~Given_Postgresql_TrackedChangeIndexSmoke"
```

Available smokes, per provider (`Given_Postgresql_*` / `Given_Mssql_*`):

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

## Shared-descriptor regression controls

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

## Tracked-change read evidence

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

## Paired databases and storage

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
Server copy is deleted when it is no longer needed.

Start a container for the purpose with the commands in [Run setup](#run-setup). The digest and the data
volume there are required for the pair smokes too: `It_records_the_setup_of_a_run` refuses a container
without them. Then set the connection string and the container name of the provider. On macOS also set
`$env:PROCESSOR_IDENTIFIER`.

```powershell
# Given_Postgresql_TrackedChangeIndexPairSmoke
$env:ConnectionStrings__DatabaseConnection = "Host=127.0.0.1;Port=54357;Username=postgres;Password=<password>;Database=postgres"
$env:PERF_TRACKED_INDEX_CONTAINER = "dms-perf-pair-postgresql"

# Given_Mssql_TrackedChangeIndexPairSmoke
$env:ConnectionStrings__MssqlAdmin = "Server=127.0.0.1,14357;User Id=sa;Password=<password>;TrustServerCertificate=true"
$env:PERF_TRACKED_INDEX_CONTAINER = "dms-perf-pair-mssql"
```

The variable names one container, so run the smokes of one provider at a time. Remove the containers with
`docker rm -f -v`, which also deletes their data volumes.

`Given_Postgresql_TrackedChangeIndexPairSmoke` and `Given_Mssql_TrackedChangeIndexPairSmoke` prove
the above on the smoke fixture. Their numbers are not evidence.

## Bulk-insert evidence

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

## Write resets and the write gate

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

## Read decisions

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

## Shape artifacts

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
evidence does not show its reads, a damaged end, or a result its samples do not give. It also holds every
stored plan to the checks it passed when it was captured: the operation, target, input and, on SQL Server,
the maintained indexes of an insert; the root's rows and loops of a PostgreSQL read; and the one statement
and equal compiled and runtime parameter values of a SQL Server read. What only the live session showed
cannot be checked again: which indexes a PostgreSQL insert maintained, and whether a plan was reused. The
environment and the setup are in the other files of the run.

## Run setup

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

## Tracked-index runs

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
dotnet build --no-incremental -c Release src/dms/tests/EdFi.DataManagementService.Performance.TrackedIndex
dotnet test --no-build -c Release src/dms/tests/EdFi.DataManagementService.Performance.TrackedIndex `
  --filter "FullyQualifiedName~Given_TrackedIndexRun" --logger "console;verbosity=normal"
```

For a full run set the scale to `full`, start from a commit with nothing printed by `git status`, and use a new
container for each provider. PostgreSQL needs larger `shared_buffers` than its default, as `Write resets and
the write gate` says. No full run has been made yet.

**Do not start a full run before the design review of DMS-1357.** A pilot suggests that some PostgreSQL
statements exceed the 600 seconds each is given, which would end the run. See
[the pilot report](../../../../reference/design/backend-redesign/epics/10-update-tracking-change-queries/33-tracked-index-pilot-2026-12-28.md).
To look at those statements on full data, use a [diagnosis](#diagnosing-slow-statements) instead.

## Diagnosing slow statements

`Runs/Given_TrackedIndexDiagnosis` saves the plans of chosen reads, on full data if asked. It is for finding
out why a statement is slow, such as the district `/deletes` that DMS-1358 changes. It loads the baseline
only: no candidate indexes, no copy and no inserts. It makes no package and decides nothing, and its files
are not evidence.

| Variable | Meaning |
| --- | --- |
| `PERF_TRACKED_INDEX_CONFIGURATION` | `postgresql`, `mssql-160` or `mssql-170` |
| `PERF_TRACKED_INDEX_SCALE` | `full`, or `smoke` to try it on little data |
| `PERF_TRACKED_INDEX_SHAPES` | Shape IDs separated by semicolons, such as `Deletes-Contact-BothFull-District-Count` |
| `PERF_TRACKED_INDEX_PLANS` | `estimated` executes none of the shapes. `actual` also executes them, after every estimated plan was saved |
| `PERF_RESULTS_DIR` | Fully qualified base directory |

All five are required, and it refuses GitHub Actions. An ID is
`<Deletes|KeyChanges>-<resource>-<window>-<SingleSubject|District>-<Page|Count>`, or
`view-<view>-<SingleSubject|District>`, with the names in `PerfTrackedChangeIndexScenarios.cs`. The code may
have uncommitted changes, so a changed query can be tried before it is committed.

Each diagnosis writes a directory `tracked-index-diagnosis-<configuration>-<scale>-<time>-<id>`:

- `diagnosis.json` has the commit and uncommitted paths, the server version, and the SQL and parameters of
  each shape.
- `<shape>.estimated.json` or `.estimated.sqlplan` is the plan for the shape's own parameter values. PostgreSQL
  runs `EXPLAIN` without `ANALYZE`. SQL Server compiles the statement under `SET NOEXEC ON` and the plan is
  read from its cache, because `SHOWPLAN_XML` returns nothing for a statement with parameters.
- `<shape>.actual.json` or `.actual.sqlplan`, and `<shape>.execution.json` with the time, result and reads, only
  with `actual`. The statement runs twice, as for a [sample](#tracked-change-read-evidence): once timed and once
  for its plan. The time is one sample without warm-ups.

Either execution is cancelled after 600 seconds. `execution.json` then says `TimedOut`, the shape has only its
estimated plan, and the next shape runs. Any other error, also a wrong result, ends the diagnosis and leaves
the files saved so far.

It needs a server without other databases, but not the container checks of a run. Start a container as in
[Run setup](#run-setup), with larger `shared_buffers` on PostgreSQL. The plans depend on the server's settings,
and the pilot's are in its report. The database is loaded for each diagnosis and dropped afterwards, so name
every shape of interest at once.

```powershell
$env:ConnectionStrings__DatabaseConnection = "Host=127.0.0.1;Port=54357;Username=postgres;Password=<password>;Database=postgres"
$env:PERF_TRACKED_INDEX_CONFIGURATION = "postgresql"
$env:PERF_TRACKED_INDEX_SCALE = "full"
$env:PERF_TRACKED_INDEX_SHAPES = "Deletes-Contact-BothFull-District-Count;Deletes-StudentSchoolAssociation-BothFull-District-Count"
$env:PERF_TRACKED_INDEX_PLANS = "estimated"
$env:PERF_RESULTS_DIR = "<directory outside the worktree>"
dotnet test -c Release src/dms/tests/EdFi.DataManagementService.Performance.TrackedIndex `
  --filter "FullyQualifiedName~Given_TrackedIndexDiagnosis" --logger "console;verbosity=normal"
```

## Verifying tracked-index runs

`Runs/Given_TrackedIndexVerification` verifies finished runs from their files, without a database, and
prints a verdict. Name their directories in `PERF_TRACKED_INDEX_PACKAGES`, separated by semicolons:

```powershell
$env:PERF_TRACKED_INDEX_PACKAGES = "<postgresql run>;<mssql-160 run>;<mssql-170 run>"
dotnet test -c Release src/dms/tests/EdFi.DataManagementService.Performance.TrackedIndex `
  --filter "FullyQualifiedName~Given_TrackedIndexVerification" --logger "console;verbosity=normal"
```

For each run it checks the package, derives schema, DDL, overlay, data, statements and inserts from the
sources it was built from, and refuses a run that recorded anything else. It then reads one shape at a time,
decides it again from its raw samples, decides the gates again, and refuses a manifest that says otherwise.
Table sizes, row distributions and physical states cannot be derived; it takes them from the setup.
It does refuse inserts without evidence of their reset, even when both setup files lack the same: the reset
and cache preparation must be those of the provider, and each variant needs the state of its database, the
measured table and both inputs, with the candidate index in the candidate only. On SQL Server each variant
also needs its data and log files at their least sizes and the pages of its backup.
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
