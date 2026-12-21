# Timing analyzer property tests

The [shared NUnit project](../../src/shared/EdFi.TimingAnalyzers.Tests.Unit) checks
[EDFI1001 and EDFI1002](../../src/shared/EdFi.TimingAnalyzers/README.md) by compiling generated C#
with Roslyn. The snippets never execute a wait or start a timer.

The standard DMS unit run includes all analyzer properties and examples. Run these commands
from the repository root.

```bash
dotnet tool restore
pwsh -File ./build-dms.ps1 Build -Configuration Release -LockedMode
pwsh -File ./build-dms.ps1 UnitTest -Configuration Release
```

To run only the property tests, use the category filter in Bash. The seed replay commands
below reuse `tests`.

```bash
tests=src/shared/EdFi.TimingAnalyzers.Tests.Unit
dotnet restore "$tests" --locked-mode
dotnet test "$tests" -c Release --no-restore --filter 'Category=TimingAnalyzerProperty'
```

## What the properties check

NUnit parameters select the cases to exercise on every run. CsCheck varies the inputs within
each case. [CheckPropertyAsync](../../src/shared/EdFi.TimingAnalyzers.Tests.Unit/TimingAnalyzerTest.cs)
uses `SampleAsync` with `iter: 25` and `threads: 1` per generated case. The category also includes
deterministic checks.

Each sample and shrink attempt builds fresh source. The tests derive expectations from the
scenario and record each operation's exact span as [TimingSource](../../src/shared/EdFi.TimingAnalyzers.Tests.Unit/TimingSource.cs)
appends it. The [harness](../../src/shared/EdFi.TimingAnalyzers.Tests.Unit/TimingAnalyzerHarnessTests.cs)
rejects compiler errors, analyzer crashes and diagnostics on the wrong occurrence of a repeated
or nested call. It checks the count, ID, default enablement, warning severity, source tree, span
and message.

| Suite | Expected behavior |
| --- | --- |
| [Cancellation sources](../../src/shared/EdFi.TimingAnalyzers.Tests.Unit/CancellationSourcePropertyTests.cs) | Check construction and each `CancelAfter` duration independently. Ordinary and linked sources reset on system time, even when linked to a fake deadline. Timed sources retain their provider. Direct, assigned, captured and identity-cast receivers agree when the origin is clear. |
| [Timer providers](../../src/shared/EdFi.TimingAnalyzers.Tests.Unit/TimerProviderPropertyTests.cs) | In unit scope, report explicit system time and constructed providers that inherit the real timer. Hiding `CreateTimer` leaves virtual dispatch unchanged. An override, fake timer or unknown provider stays silent. Both forms of `using` preserve the provider. |
| [Durations](../../src/shared/EdFi.TimingAnalyzers.Tests.Unit/DurationPropertyTests.cs) | Across all four APIs, exempt recognizable infinite durations and check finite controls, including zero. Preserve the exemption through one unchanged local, grouped declarations, identity casts and signed widening. Check writes in sibling initializers, loop conditions, bodies and incrementors. |
| [Clock scope](../../src/shared/EdFi.TimingAnalyzers.Tests.Unit/ClockScopePropertyTests.cs) | Count accessible parameters, readable members and definitely assigned captures. Respect shadowing and static boundaries. Exclude known-null receivers and captures. Another usable clock still counts. |
| [Diagnostic selection](../../src/shared/EdFi.TimingAnalyzers.Tests.Unit/DiagnosticSelectionPropertyTests.cs) | For linked source, vary only `build_property.MSBuildProjectName`. Equivalent helper names, aliases, overloads and named arguments preserve the result. Where both rules apply, report only EDFI1002. |

Reassigning a local or passing it by `ref` or `out` can invalidate its original value.
[TimerProviderTests](../../src/shared/EdFi.TimingAnalyzers.Tests.Unit/TimerProviderTests.cs) pairs
an infinite duration with a system provider and passes both as `out` arguments. The unknown
duration may be finite, so a subsequent delay with a known system provider still warns in unit
scope. The unknown provider alone gives no evidence of a real timer.

For `clock ?? TimeProvider.System`, require proof that `clock` is null. Exercise `null`, `default`
and `default(TimeProvider)`, harmless reads in a null guard, unchanged aliases and assignments
on either side of a local function declaration. When a captured provider is explicitly supplied,
check the delay, timed construction and reset. A fake fallback stays silent.

## Deliberately accepted false negatives

Pair each deliberate miss with a nearby case that must warn. These cases bound the analysis
without simulating loops or tracing callback invocations.

- **Cancellation sources.** For a source initialized to `null`, a single straight-line assignment
  before the loop or earlier in the same iteration makes a finite reset eligible for a warning.
  Skip the reset if establishing the source requires following a previous iteration, a conditional
  assignment or a callback created before assignment. Conflicting writes, mixed origins and
  reference escapes also silence an uncertain reset. Check construction independently.
- **Captured clocks.** A local function can use a clock initialized at the start of its enclosing
  block when definite assignment is clear. Skip a capture that requires tracing when callers
  invoke the function. For a finite implicit delay with no other usable clock, expect EDFI1001
  in unit scope and silence in production. Add another usable clock and expect EDFI1002 in both.

## Replay a generated case

Choose one seed and the filter from the same row below. Keep the filter quoted so Bash passes
`&` to the test runner. Check that exactly one NUnit case runs. For example, replay the captured
reset with an ordinary cancellation source and an accessible clock.

```bash
seed='aRHJfxWI-9D2'
caseFilter='Name~direct_assigned_and_captured_resets&Name~Ordinary&Name~True'
CsCheck_Seed="$seed" dotnet test "$tests" -c Release --no-restore --filter "$caseFilter"
```

The examples should pass on the unchanged analyzer. The seeds below were verified with
[CsCheck 5.0.1](../../src/Directory.Packages.props). Changes to the generator or CsCheck can
change the input a seed produces. Save the seed, NUnit parameters, CsCheck version and reduced
input when reporting a failure. Replay can shrink the example further. Add a deterministic
regression for each confirmed defect.

### Check that the properties detect a broken rule

Make one temporary edit at a time in an isolated copy. Rebuild with the replay command above,
verify the indicated mismatch, then restore the analyzer and rerun the same seed. The second
seed in a row is a further reduction of the same scenario.

| Temporary edit | Seed | NUnit filter | Expected failure |
| --- | --- | --- | --- |
| In [`CancellationSourceAnalysis.SingleDefinition`](../../src/shared/EdFi.TimingAnalyzers/CancellationSourceAnalysis.cs), return `null` for a receiver inside a lambda. | `aRHJfxWI-9D2`, `a6-c_Wu3ltm1` | `Name~direct_assigned_and_captured_resets&Name~Ordinary&Name~True` | The captured reset loses EDFI1002. |
| In [`CompilationAnalysis.Analyze`](../../src/shared/EdFi.TimingAnalyzers/TimingAnalyzer.cs), remove the `IsInfinite` check. | `495U02ZjGIn3` | `Name~direct_and_unchanged_infinite_values&Name~Delay&Name~True` | Infinite delays produce extra EDFI1002 warnings. |
| In [`CompilationAnalysis.GetRule`](../../src/shared/EdFi.TimingAnalyzers/TimingAnalyzer.cs), prefer EDFI1001 when both rules apply. | `ce451fPG_Th2`, `9R60E2x7GW81` | `Name~linked_and_renamed_helpers&Name~True` | A linked unit helper reports EDFI1001 instead of EDFI1002. |

### Regression cases

| Seed | NUnit filter | Failure the property catches |
| --- | --- | --- |
| `4GY_iLA0dMb4`, `1JrfXd1sTFd1` | `Name~captured_providers_assigned_before_or_after` | Assigning a real provider after the local function declaration hides EDFI1001 on calls inside the function. |
| `99a_OGhpmku4`, `001zOwK3ybk1` | `Name~proven_null_fallback_diagnostics` | A captured null assignment after the declaration hides the system fallback. |
| `2BMz46KU9DQ2` | `Name~target_typed_construction&Name~TimestampOnly&Name~False` | A provider constructed in a parenthesized `using` statement loses its real-timer warnings. |
| `dQWQSkfTCAq5` | `Name~guarded_provider_across_source_declarations` | A declaration in a null guard hides the system fallback from construction and reset checks. |
| `bhn-QWUB1sH7` | `Name~null_guard_across_unrelated_statements&Name~True` | A harmless read of the guarded parameter hides EDFI1001 on the system fallback. |
| `3n7L7EDpN2v3` | `Name~usable_clock_in_each_arm` | A null receiver incorrectly selects EDFI1002 over EDFI1001. |
| `bs0uxlng3gI2` | `Name~unchanged_null_captures&Name~Lambda` | A captured null clock incorrectly selects EDFI1002 over EDFI1001. |
| `edf0en4TBQm2` | `Name~direct_assigned_and_captured_resets&Name~Ordinary&Name~True` | Identity casts on the source or receiver hide finite reset warnings. |
| `apTxl7TjlnF2`, `am1KNWALkGS1` | `Name~declared_in_for_initializers&Name~Delay&Name~True` | Unchanged infinite durations in single or grouped loop initializers produce extra EDFI1002 warnings. |
| `dRJZw23vxTo3` | `Name~direct_and_unchanged_infinite_values&Name~Delay&Name~True` | Identity casts cause infinite waits to warn. |
| `7m0MESmBTll2` | `Name~millisecond_locals_in_time_span_factories&Name~Reset&Name~False` | Passing an unchanged `-1` millisecond local to `TimeSpan.FromMilliseconds` causes an infinite reset to warn. |
| `2guoXW1lcpp1` | `Name~unchanged_signed_local_in_integer_duration_overloads&Name~Delay&Name~True` | Explicitly widening a signed `-1` local to `int` triggers EDFI1002. |
| `8xIHgIK1DGD5` | `Name~millisecond_locals_in_time_span_factories&Name~Delay&Name~True` | Widening infinite milliseconds to `long` or `double` in `TimeSpan.FromMilliseconds` triggers EDFI1002. |

## Verify discovery and service builds

The [DMS PR workflow](../../.github/workflows/on-dms-pullrequest.yml) runs the suite in
`run-unit-tests`. Each [weekend job](../../.github/workflows/dms-weekend-build.yml) that calls
`UnitTest` also runs it. CMS compiles the analyzer and leaves test execution to DMS.

To verify discovery, find the TRX in `TestResults/unit-coverage` whose test definitions name
`EdFi.TimingAnalyzers.Tests.Unit.dll`. Compare fixture and parameterized test names with the
standalone runs below. The unit run and unfiltered run should match. Every focused case
should pass exactly once in each.

```bash
dotnet test "$tests" -c Release --no-restore --logger 'trx;LogFileName=unfiltered.trx'
dotnet test "$tests" -c Release --no-build --no-restore --filter 'Category=TimingAnalyzerProperty' \
  --logger 'trx;LogFileName=focused.trx'
```

When changing the analyzer, force fresh compilation of both services with locked dependencies.
Compare the project, diagnostic ID and source location of each EDFI1001 and EDFI1002 before
and after the change.

```bash
dotnet build src/dms/EdFi.DataManagementService.sln -c Release --no-incremental -p:RestoreLockedMode=true
dotnet build src/config/EdFi.DmsConfigurationService.sln -c Release --no-incremental -p:RestoreLockedMode=true
git diff --check
```
