# Timing rules for DMS and CMS

After normal package restore, an ordinary build compiles the Roslyn analyzer from this checkout.
No separate installation is required. Both services import [TimingAnalyzers.targets](TimingAnalyzers.targets)
from `Directory.Build.targets`. The [EditorConfig settings](../../.editorconfig) enable both warnings.
`TreatWarningsAsErrors` makes either diagnostic fail `Build` and the compilation step of `BuildAndPublish`.

## Which rule applies?

- **EDFI1002** applies to all projects under `src/dms` and `src/config`, including tests. It reports an
  implicit system timer that can expire independently of an accessible `TimeProvider`.
- **EDFI1001** applies to `*.Tests.Unit` and `EdFi.DataManagementService.Backend.Tests.Common` in those
  services. It reports a real timer or `Thread.Sleep` that makes a test depend on scheduling.

Both rules check `Task.Delay`, timed `CancellationTokenSource` construction and `CancelAfter`.
Only EDFI1001 checks `Thread.Sleep`. When both rules match an operation, only **EDFI1002** is reported.
An explicit provider satisfies EDFI1002, but `TimeProvider.System` still triggers EDFI1001 in unit tests.

The analyzer uses the `MSBuildProjectName` of each compiling project. For example, a clock-free helper that
returns `Task.Delay(1)` in a linked file triggers EDFI1001 in both CDC and SchemaTools unit projects.
The CDC integration project can compile that same file without EDFI1001. Integration and E2E projects
still enforce EDFI1002. Neither rule is attached to projects under `src/plugins`.

## Fix the timing dependency

**For ordering**, replace a sleep or polling delay with a signal from the operation under test.
For example, complete a `TaskCompletionSource` created with `RunContinuationsAsynchronously` when the
worker enters the dependency. Await that signal before checking contention or cancelling the caller.
Release any gate in `finally`. A longer delay still leaves the order up to the scheduler.

**For a delay**, pass the injected clock and preserve caller cancellation. With `clock` in scope,
`await Task.Delay(interval, token)` triggers EDFI1002 even though it takes a token. Use
`await Task.Delay(interval, clock, token)`.

**For a deadline**, create the timer on the clock used to measure elapsed time, then link its token
to the caller. A finite `CancelAfter` on a linked source starts a system timer even when one of its
input tokens comes from a fake clock.

```csharp
using var deadline = new CancellationTokenSource(budget, clock);
using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller, deadline.Token);
await RunAsync(linked.Token);
```

In an expiry test, inject a `FakeTimeProvider` and wait for timer registration. Advance to one tick
before the deadline and assert that work is still pending. Advance the last tick and verify the timeout
and its effects. Test caller cancellation separately with time frozen.

## What the analyzer can infer

- It checks .NET symbols and bound arguments, including aliases, named arguments, target-typed `new`
  and calls inside helpers. Zero, parameters, fields and computed durations are checked. Recognizable
  infinite waits such as `Timeout.Infinite`, constant `-1` milliseconds and `Timeout.InfiniteTimeSpan`
  are skipped. For example, `Task.Delay(Timeout.Infinite, token)` can wait for cancellation.
  Prefer `Timeout.InfiniteTimeSpan` for an infinite `TimeSpan`. Equivalent values such as
  `TimeSpan.FromTicks(-TimeSpan.TicksPerMillisecond)` and `new TimeSpan(0, 0, 0, 0, -1)` can
  trigger false positives because the analyzer does not evaluate every duration expression.
  The analyzer can follow one unchanged local, either the duration itself or the milliseconds
  in `TimeSpan.FromMilliseconds(ms)`. Widening a signed millisecond value preserves `-1`, even
  with an explicit cast. Identity casts preserve the result for durations and `CancelAfter` receivers.
- A clock can be a `TimeProvider` or subtype available through a method or primary constructor parameter,
  a readable instance field or property (including inherited members), a legal capture, or a readable
  property directly on a parameter. Static functions cannot capture an outer clock.
- EDFI1001 follows simple unchanged provider locals, including both forms of `using`.
  A known concrete provider that inherits the real `CreateTimer` still uses system timers even if
  it overrides timestamp reads. The analyzer skips providers known only by their base type and
  providers that override `CreateTimer`, including fake timers.
  In `clock ?? TimeProvider.System` it reports the fallback only when it can prove `clock` is null.
  In the null branch of `clock is null ? … : …`, EDFI1001 recognizes this fallback on an
  unchanged parameter in a block body. It misses the fallback in expression-bodied methods,
  local functions and lambdas. For implicit timers, EDFI1002 excludes the null parameter in
  both body forms when the method, local function or lambda declares it.
- EDFI1002 can still count a clock as available and flag an implicit timer in the `clock is null`
  branch. This can happen when an instance method checks a primary constructor parameter, an
  expression-bodied constructor checks its own parameter, or a callback checks a captured local
  initialized by a factory. A direct null check on a `readonly` instance field has the same limitation.
- `CancelAfter` checks the new duration independently of construction. A timed source retains its
  provider. An ordinary or linked source uses system time. The analyzer follows direct creation,
  an unchanged initializer (including an initialized capture) or one unambiguous assignment.
  It skips a reset when conflicting writes, a ref escape or an unknown origin obscures the provider.
  A finite construction can still trigger a warning.
- Analysis is local. It does not trace arbitrary calls across methods or detect general races.
  Timestamp reads, assignments, `WaitAsync`, unrelated APIs and calls that only configure a duration
  are outside the rules. An indirect deadline can therefore go undetected.

### When the analyzer accepts a missed warning

Both rules block builds. For a source initialized to `null`, the analyzer follows a single
straight-line assignment before the reset. This includes initialization before a loop or earlier
in the same iteration. It skips resets that require reasoning about which branch ran, what happened
in a previous iteration or when a callback ran relative to the assignment.

```csharp
CancellationTokenSource? source = null;
for (int i = 0; i < 2; i++)
{
    source?.CancelAfter(1); // No diagnostic. Only the second iteration has a source.
    source ??= new();
}
```

Moving initialization before the loop makes the reset visible to both rules. In a unit test
without an accessible clock this produces EDFI1001. With a usable clock, EDFI1002 takes precedence.

If `source` was initialized to `null`, both rules miss `source.CancelAfter(1)` in the body
when the assignment occurs in `using (source = new())` or the initializer of a `for` loop.
The analyzer follows a local declared and initialized in either header. For an existing local,
put `source = new();` on its own before the `using` or `for` statement.

A local function can run before its declaration. To check captured clocks the analyzer uses
definite assignment at the timer, at lambda creation or on entry to the local function's enclosing
block. It also accepts a clock initialized by the block's first declaration if that declaration
cannot call or reference a local function. It skips other captures that would require checking
individual calls or delegate conversions. A captured clock declared without an initializer is
still unusable if its only assignment is a standalone `clock = null;` or `clock = default;`
earlier in the same callback body, even when the timer is inside a braced `using` statement.
A different usable clock still triggers EDFI1002.
If no clock qualifies, a real timer still triggers EDFI1001 in unit scope.

The same unchanged-local check supports durations and explicit providers. Reassignment or
passing the local by reference prevents the analyzer from relying on its old value. An unknown
duration still needs checking because it might be finite. An unknown explicit provider gives
no evidence of a real timer, so EDFI1001 stays silent.

## Exceptions

Reserve exceptions for independent hang guards or tests that intentionally exercise real timers or
external systems. A guard must fail the test on expiry and must never establish the expected order
or timeout. Explain the need at the call site. If suppression is necessary, disable only the affected
ID around that operation and restore it immediately. For a false positive, fix the analyzer and add
a regression test.

## Run locally

Run these commands from the repository root. DMS `UnitTest` runs the shared analyzer examples
and [property tests](../../../docs/property-based-testing/TIMING-ANALYZER-PROPERTY-TESTING.md)
alongside the service tests.

```sh
dotnet tool restore
pwsh -File ./build-dms.ps1 Build -Configuration Release -LockedMode
pwsh -File ./build-dms.ps1 UnitTest -Configuration Release
pwsh -File ./build-config.ps1 Build -Configuration Release -LockedMode
```

In the [DMS PR workflow](../../../.github/workflows/on-dms-pullrequest.yml), `build-dms-solution`
stages the shared test output and `run-unit-tests` runs it once. Each identity provider in the
[weekend build](../../../.github/workflows/dms-weekend-build.yml) uses the same `UnitTest` command.
It requires one fresh analyzer TRX report with at least one test and every test passing. Raw
analyzer coverage stays in `TestResults/unit-coverage` and is excluded from the DMS thresholds.
The [CMS workflow](../../../.github/workflows/on-config-pullrequest.yml) also compiles and
enforces the analyzer. Only DMS runs its tests.

## Verify DMS enforcement

Start with a clean `src/dms` tree and a passing DMS build. Save a copy of `src/dms/Directory.Build.props`.
Try the edits below **one at a time**. For each edit, run both commands independently.
`BuildAndPublish` rewrites the props file before compilation, so restore the copy after each publish attempt.

```sh
pwsh -File ./build-dms.ps1 Build -Configuration Release -LockedMode
pwsh -File ./build-dms.ps1 BuildAndPublish -Configuration Release -LockedMode
```

Both commands should restore packages successfully and fail in `Compile` with only the expected ID
on the new `Task.Delay` line. Record each exit code and the full diagnostic, including the file,
line number and suggested fix. Compare with the `build-dms-solution` and `verify-dms-packages` logs
when CI runs are available.

1. **EDFI1001** — Add this method as the first member of
   [CdcDeploymentRequestTestData](../../dms/backend/EdFi.DataManagementService.Backend.Cdc.Tests.Unit/CdcDeploymentRequestTestData.cs).

   ```csharp
   public static Task TimingProbeAsync() => Task.Delay(1);
   ```

   With the method still present, build each consumer separately. Both unit builds should report
   EDFI1001 on the same line in `CdcDeploymentRequestTestData.cs`. The integration build should pass.

   ```sh
   dotnet build src/dms/backend/EdFi.DataManagementService.Backend.Cdc.Tests.Unit -c Release
   dotnet build src/dms/clis/EdFi.DataManagementService.SchemaTools.Tests.Unit -c Release
   dotnet build src/dms/backend/EdFi.DataManagementService.Backend.Cdc.Tests.Integration -c Release
   ```

2. **EDFI1002** — Remove the helper, then add this statement at the start of
   [CdcManagedLifecycle.ExecuteAsync](../../dms/backend/EdFi.DataManagementService.Backend.Cdc/CdcManagedLifecycle.cs).
   The method can access `_time`, so the implicit timer should trigger EDFI1002.

   ```csharp
   await Task.Delay(1, cancellationToken);
   ```

Remove the temporary edits even if a check fails. Confirm that `git diff -- src/dms` is empty and
`dotnet build src/dms/EdFi.DataManagementService.sln -c Release` passes.

### DMS examples and exceptions

- [GatedClaimSetProvider](../../dms/core/EdFi.DataManagementService.Core.Tests.Unit/Security/GatedClaimSetProvider.cs)
  signals entry after registering cancellation. Tests can hold the first fetch open while another
  caller joins it, then release the fetch and check that both callers shared one lookup.
- [MappingSetCacheTests](../../dms/backend/EdFi.DataManagementService.Backend.Plans.Tests.Unit/MappingSetCacheTests.cs)
  observes failure publication, timer registration and eviction separately. One tick before expiry
  the cache still returns the same exception. After eviction exactly one retry succeeds.
- [Direct fill](../../dms/backend/EdFi.DataManagementService.Backend/DocumentCacheReadAccelerationCoordinator.cs)
  links the caller's token to one injected-clock deadline shared across all candidates. On timeout
  the API returns the relational result and records the timeout separately from caller cancellation.

The following DMS fixtures each suppress EDFI1001 for a single independent timer. Expiry fails the test.

- [Cache coherence](../../dms/backend/EdFi.DataManagementService.Backend.Tests.Common/DocumentCacheOwnerCoherenceScenario.cs)
  interrupts stalled database work. Arrival and release signals determine the reread order.
- [CDC containment](../../dms/clis/EdFi.DataManagementService.SchemaTools.Tests.Unit/CdcCommandContainmentTests.cs)
  stops a hung PowerShell bridge even with the test clock frozen.
- [Log redaction](../../dms/frontend/EdFi.DataManagementService.Frontend.AspNetCore.Tests.Unit/Infrastructure/EducationOrganizationProjectionLogRedactionTests.cs)
  bounds the entire wait for request completion so unrelated log events cannot extend it.

On Linux, [CDC process-tree tests](../../dms/backend/EdFi.DataManagementService.Backend.Cdc.Tests.Unit/CdcWorkerProcessTreeTests.cs)
suppress EDFI1001 to bound synchronous reparenting.
[ReparentingProcessTree](../../dms/backend/EdFi.DataManagementService.Backend.Cdc.Tests.Unit/ReparentingProcessTree.cs)
uses two more suppressions to bound process and pipe I/O and to poll `/proc` until the kernel
confirms the grandchild has exited.

Integration tests also use explicit system time for SQL Server Agent polling, Extended Events
delivery and PostgreSQL statistics flushing. Advancing the API clock cannot drive those systems.

### Check DMS release artifacts

After removing the probes, start with clean build and publish directories and move old
`EdFi.Api*.nupkg` files out of the repository root. Run this from the root in Bash. Keep the
generated props through packaging and restore the original before building the image. On Unix,
if the shared temporary directory has many files, give `UnitTest` a private `TMPDIR` to keep
the CDC journal's directory scans small.

```sh
(
  set -e
  dotnet tool restore
  pwsh -File ./build-dms.ps1 Build -Configuration Release -LockedMode
  pwsh -File ./build-dms.ps1 UnitTest -Configuration Release
  (
    props=src/dms/Directory.Build.props
    backup=$(mktemp)
    cp "$props" "$backup"
    trap 'cp "$backup" "$props" && rm "$backup"' EXIT
    pwsh -File ./build-dms.ps1 BuildAndPublish -Configuration Release -LockedMode
    pwsh -File ./build-dms.ps1 Package -Configuration Release -LockedMode
  )
  git diff --exit-code -- src/dms/Directory.Build.props
  docker buildx build --load --build-context parentdir=src -f src/dms/Dockerfile \
    -t edfi-dms:timing-check src/dms
  docker image inspect --format '{{.Id}}' edfi-dms:timing-check
)
```

Require successful exits, passing DMS and analyzer tests and six fresh NuGet packages. Check `EdFi.Api`
and its `SchemaTools`, `DocumentCacheAdmin`, `CustomValidation`, `Plugins` and `Identity` packages.
Inspect the frontend and API schema downloader `publish` directories and the tool packages'
`bin/Release/<framework>/publish` directories. Check archive entries, `.nuspec` dependencies and
the image's `/app` tree. None should ship or depend on `EdFi.TimingAnalyzers`.
Record the service and analyzer test counts, package filenames and the loaded image ID with the probe results.

## Verify CMS enforcement

Start with a clean `src/config` tree and a passing CMS build. Save a copy of
`src/config/Directory.Build.props`. For each edit below, run both commands independently.
Restore the saved props after every `BuildAndPublish` attempt, even if compilation fails.

```sh
pwsh -File ./build-config.ps1 Build -Configuration Release -LockedMode
pwsh -File ./build-config.ps1 BuildAndPublish -Configuration Release -LockedMode
```

1. **EDFI1001** — Add a static helper as the first member of
   [JobDatabaseSessionTests](../../config/backend/EdFi.DmsConfigurationService.Backend.Tests.Unit/Jobs/JobDatabaseSessionTests.cs).
   The helper has no clock in scope. The analyzer checks it even if no test calls it.

   ```csharp
   public static Task TimingProbeAsync() => Task.Delay(1);
   ```

2. **EDFI1002** — Remove the helper, then add this statement at the start of
   [JobScheduleDispatcherService.ExecuteAsync](../../config/backend/EdFi.DmsConfigurationService.Backend/Jobs/JobScheduleDispatcherService.cs).
   The delay accepts `stoppingToken` but bypasses the primary constructor's `timeProvider`.

   ```csharp
   await Task.Delay(1, stoppingToken);
   ```

For each edit, both commands should restore successfully and fail in `Compile` with only the expected
diagnostic on the new line. Publishing should never start. Record the exit code, file, line, ID and
full message for each run. When [CMS workflow](../../../.github/workflows/on-config-pullrequest.yml)
logs are available, compare the diagnostics with `Build` in `run-unit-tests` and `BuildAndPublish`
in the `verify-secrets-contract` versioning tests.

Remove all temporary edits even if a check fails. Confirm that `git diff -- src/config` is empty and
`dotnet build src/config/EdFi.DmsConfigurationService.sln -c Release` passes.

### CMS examples and exceptions

- [HostedServiceProbe](../../config/backend/EdFi.DmsConfigurationService.Backend.Tests.Unit/Jobs/HostedServiceProbe.cs)
  signals each timer registration. Worker tests wait for the poll timer and handler starts, advance
  through a poll at capacity, then release one job and check that exactly one more starts.
- [JobDatabaseSession](../../config/backend/EdFi.DmsConfigurationService.Backend/Jobs/JobDatabaseSession.cs)
  waits on the same clock that measures the remaining job budget. The
  [session tests](../../config/backend/EdFi.DmsConfigurationService.Backend.Tests.Unit/Jobs/JobDatabaseSessionTests.cs)
  hold the operation and its cancellation callback independently. At expiry the session passes to
  cleanup once. The connection stays open until both finish.
- [SQL Server termination tests](../../config/backend/EdFi.DmsConfigurationService.Backend.Mssql.Tests.Integration/DataStoreProvisioning/MssqlSessionTerminationTests.cs)
  check that the batch is running before advancing the deadline. Independent system timers fail
  the fixture if the driver stalls while fake time is frozen.

Four CMS operations suppress EDFI1001 locally. Each deals with a process or platform that fake
time cannot advance.

- [ManagedDataStoreWorkerProcess](../../config/backend/EdFi.DmsConfigurationService.Backend.Tests.Unit/ManagedDataStores/ManagedDataStoreWorkerProcess.cs)
  uses one guard factory on both ends of the pipe. A blocked read or write fails on expiry.
- [FakePsql](../../config/backend/EdFi.DmsConfigurationService.Backend.Tests.Unit/DataStoreProvisioning/Postgresql/FakePsql.cs)
  retries reading a renamed signal file and deleting replay files on Windows. The OS provides no
  notification when the other process releases its handle. Persistent sharing violations fail the test.
- [PostgresqlAdminConnectionTests](../../config/backend/EdFi.DmsConfigurationService.Backend.Tests.Unit/DataStoreProvisioning/Postgresql/PostgresqlAdminConnectionTests.cs)
  retries certificate chain construction while the platform reloads its intermediate store. Only a
  successful chain build proves the certificate is visible.

### Check CMS release artifacts

Start with clean build and publish directories. Set aside old test results, coverage files and
CMS packages in the repository root. Run this from the root in Bash. If overriding `TMPDIR` on
Linux, use a private directory created with `mktemp -d`. The provisioning tests reject a
group-writable ancestor without the sticky bit.

```sh
(
  set -e
  dotnet tool restore
  pwsh -File ./build-config.ps1 Build -Configuration Release -LockedMode
  pwsh -File ./build-config.ps1 UnitTest -Configuration Release
  marker=$(mktemp)
  trap 'rm "$marker"' EXIT
  (
    props=src/config/Directory.Build.props
    backup=$(mktemp)
    cp "$props" "$backup"
    trap 'cp "$backup" "$props" && rm "$backup"' EXIT
    pwsh -File ./build-config.ps1 BuildAndPublish -Configuration Release -LockedMode
    touch "$marker"
    pwsh -File ./build-config.ps1 Package -Configuration Release -LockedMode
    test -s EdFi.Api.ConfigurationService.*.nupkg
    test EdFi.Api.ConfigurationService.*.nupkg -nt "$marker"
  )
  git diff --exit-code -- src/config/Directory.Build.props
  touch "$marker"
  pwsh -File ./build-config.ps1 Package -PackageTarget SecurityMetadataTools -Configuration Release -LockedMode
  test -s EdFi.Api.SecurityMetadataTools.*.nupkg
  test EdFi.Api.SecurityMetadataTools.*.nupkg -nt "$marker"
  docker buildx build --load --build-context parentdir=src -f src/config/Dockerfile \
    -t edfi-config:timing-check src/config
  docker image inspect --format '{{.Id}}' edfi-config:timing-check
)
```

Require nonzero passing test counts. The marker checks catch a successful command that left a
stale package behind. Verify the package ID, version and application DLL in each archive. Neither
the frontend `publish` directory nor the tool's `bin/Release/<framework>/publish` directory should
contain `EdFi.TimingAnalyzers`. Check for the analyzer in both archives, their `.nuspec` dependencies,
the runtime manifests and the image's `/app` tree as well.

Run `verify-secrets-contract` from the [CMS workflow](../../../.github/workflows/on-config-pullrequest.yml)
with fresh feed, package cache and extraction directories. Use
[Invoke-SecretsConsumerCheck.ps1](../../../eng/verification/Invoke-SecretsConsumerCheck.ps1)
to compile the consumer and examples, then run
[Assert-SecretsPackage.ps1](../../../eng/verification/Assert-SecretsPackage.ps1) on the same
`EdFi.Api.Secrets` archive. Require zero dependencies and all
[versioning tests](../../../eng/ci/tests/ConfigSecretsContractVersioning.Tests.ps1) to pass.
Those tests rebuild and replace the frontend publish output, so inspect release artifacts first.
