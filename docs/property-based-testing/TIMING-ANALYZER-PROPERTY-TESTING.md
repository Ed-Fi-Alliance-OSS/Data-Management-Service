# Timing analyzer property tests (DMS-1697)

The [shared NUnit project](../../src/shared/EdFi.TimingAnalyzers.Tests.Unit) checks
[EDFI1001 and EDFI1002](../../src/shared/EdFi.TimingAnalyzers/README.md) by compiling generated C#
with Roslyn. The snippets never execute a wait or start a timer. Run from the repository root in Bash.

```bash
tests=src/shared/EdFi.TimingAnalyzers.Tests.Unit
dotnet restore "$tests" --locked-mode
dotnet test "$tests" -c Release --no-restore --filter 'Category=TimingAnalyzerProperty'
```

## What runs

NUnit parameters select the branches to exercise on every run. CsCheck 5.0.1 varies the inputs within
each branch. [CheckPropertyAsync](../../src/shared/EdFi.TimingAnalyzers.Tests.Unit/TimingAnalyzerTest.cs)
uses `SampleAsync` with `iter: 25` and `threads: 1` per generated case.

| Suite | NUnit cases | Samples per passing run | What each suite checks |
| --- | ---: | ---: | --- |
| [Cancellation sources](../../src/shared/EdFi.TimingAnalyzers.Tests.Unit/CancellationSourcePropertyTests.cs) | 16 | 400 | Both reset overloads, initializers and captures, independent durations, straight-line assignments, deliberate misses, conflicting writes and ref escapes |
| [Timer providers](../../src/shared/EdFi.TimingAnalyzers.Tests.Unit/TimerProviderPropertyTests.cs) | 20 | 450 | Explicit and target-typed construction, inherited, hidden and overridden timers, captured locals, aliases and nullable fallbacks across guards and assignment orders |
| [Durations](../../src/shared/EdFi.TimingAnalyzers.Tests.Unit/DurationPropertyTests.cs) | 40 | 1,000 | Finite and infinite values across all four APIs, signed widening, millisecond locals, identity casts, grouped declarations, `for` initializers, writes and captured assignments |
| [Clock scope](../../src/shared/EdFi.TimingAnalyzers.Tests.Unit/ClockScopePropertyTests.cs) | 17 | 425 | Parameter and member accessibility, null receivers, shadowing, static boundaries and definite assignment in callbacks and `out` parameters |
| [Diagnostic selection](../../src/shared/EdFi.TimingAnalyzers.Tests.Unit/DiagnosticSelectionPropertyTests.cs) | 2 | 50 | Ten compiling project names, equivalent renamed helpers, overloads, aliases, named arguments, silent controls and rule precedence |
| [Harness](../../src/shared/EdFi.TimingAnalyzers.Tests.Unit/TimingAnalyzerHarnessTests.cs) | 3 | 50 | Two generated cases for repeated and nested calls and one deterministic check that rejects a warning at the wrong occurrence |

The category includes **98 cases and 2,375 samples**. Two timer provider cases and one harness
case are deterministic. The other 95 cases generate 25 samples each. One sample can exercise
multiple operations and projects.

The millisecond property moves a constant into an unchanged local passed to `TimeSpan.FromMilliseconds`.
The infinite exemption must survive named arguments and implicit numeric widening. A finite value,
a nonzero microsecond component, a reassignment or a `ref` escape must still produce a warning
where the rule applies. The duration and cancellation properties also compare plain and cast
expressions. Identity casts on a duration, source creation or reset receiver preserve the diagnostic
at the corresponding operation. The signed-local property pairs `ms` with `(int)ms` for every
integer overload. Widening an unchanged `short` or `sbyte` preserves the infinite exemption.

The provider construction property compares `using var` with a parenthesized `using` statement.
Both forms must preserve the timer chosen by the constructed type, including when an unsealed
provider hides or overrides `CreateTimer`.

The null-guard properties check both the timer provider and the available clocks. In the null
arm, a declaration that uses `clock ?? TimeProvider.System` selects system time for the source
and its resets. The properties vary the two durations independently and include a fake fallback.
A clock property on a null parameter cannot supply a clock. Another usable parameter still can.

The `for` initializer property checks that moving an unchanged infinite duration into the loop
initializer preserves the exemption. Every sample pairs it with a finite control and writes in a
sibling initializer, the condition, the body and an incrementor. It also covers `ref` and `out`
arguments and a write through a ref alias. Changing only the loop counter keeps the exemption.

The cancellation properties pair direct creation, an unchanged local and a captured reset.
Ordinary and linked sources use system time, even when the linked token comes from a fake
deadline. A timed source keeps its provider. Each finite construction or reset is checked
independently. Conflicting writes, mixed origins and ref escapes silence only the uncertain reset.

For each overload, initialize a source before a loop or earlier in the same iteration and expect
the usual diagnostic. Move the assignment after the reset and expect silence, even on a second
pass. The analyzer also skips a branch-dependent assignment and a nullable capture created before
assignment. These are deliberate misses. The tests specify the result directly, without simulating
the loop or tracing callback invocations.

The local function property shuffles a direct call, a delegate conversion and a clock assignment
around the function declaration. It compiles a second snippet that reads the clock in place of
the delay. If C# rejects the read because the clock is unassigned, the delay should produce
EDFI1001 only in unit tests. A legal capture should produce EDFI1002 in both projects.

The captured provider properties move an assignment across a local function declaration.
Both versions assign the provider before the call. In unit projects, `TimeProvider.System` and
providers that inherit the system timer must produce EDFI1001 at the same operations in both
versions — `Task.Delay`, timed `CancellationTokenSource` construction and a finite `CancelAfter`.
Fake timers, timer overrides, unknown providers, reassignments and ref escapes stay silent.
The deterministic regression also checks that a later assignment from another local stays
unresolved. Provider aliases are followed only toward earlier assignments.

For `clock ?? TimeProvider.System`, each sample checks `null`, `default` and `default(TimeProvider)`
in both assignment orders. Each must produce EDFI1001 on all three operations in unit projects.
A fake fallback, a fake or unknown clock, a reassignment and a ref escape stay silent.
The same snippets must produce no diagnostics in production projects.

Each evaluation and shrink attempt builds fresh source. The tests derive expectations from the
scenario and record each operation's exact span as [TimingSource](../../src/shared/EdFi.TimingAnalyzers.Tests.Unit/TimingSource.cs)
appends it. The harness rejects compiler errors and analyzer crashes and checks the diagnostic count,
ID, default enablement, warning severity, source tree, span and message. Only
`build_property.MSBuildProjectName` changes between compilations of a linked snippet.

## Discovery and execution time

The original measurements used .NET SDK 10.0.102. The final run at
`15aa04c20d660fc64c5a3a3c5c6a3ac554537fa1` predates the additional loop and captured provider coverage.
With the analyzer restored, rebuild once and time each run separately. The `real` column includes
test runner startup. The VSTest column shows the duration printed by `dotnet test`.

```bash
dotnet build "$tests" -c Release --no-restore
time dotnet test "$tests" -c Release --no-build --no-restore --filter 'Category=TimingAnalyzerProperty'
time dotnet test "$tests" -c Release --no-build --no-restore
```

| Release run | Revision | Passed | VSTest | Bash `real` |
| --- | --- | ---: | ---: | ---: |
| Unfiltered before the property harness | `911c6cb5d230bcca181ebd723a228d42e369f36f` | 65/65 | 2 s | 3.220 s |
| Focused category | `15aa04c20` | 63/63 | 22 s | 23.403 s |
| Unfiltered with all five suites | `15aa04c20` | 133/133 | 23 s | 24.621 s |

The unfiltered run took 21.401 s longer than the recorded baseline. It added 63 category cases and
five deterministic loop cases. Given that local cost, the sample count remains 25 per generated case.
These are single measurements and may vary with the machine and load.

For discovery, add `--logger 'trx;LogFileName=focused.trx'` to the category run and
`--logger 'trx;LogFileName=unfiltered.trx'` to a separate unfiltered run. Comparing the two TRX
reports by fixture and parameterized test name confirmed that all 63 focused cases ran and passed
under ordinary discovery, with no skips. The [DMS workflow](../../.github/workflows/on-dms-pullrequest.yml)
runs this project without a category filter.

## Mutation checks and replay

Make one temporary edit at a time in an isolated copy. Run the named property, confirm the
expected diagnostic mismatch and rerun the failing seed. Restore the analyzer and rerun the
same seed. Always rebuild. CsCheck can shrink the example further on replay.

- In `CancellationSourceAnalysis.SingleDefinition`, return `null` for a receiver inside a lambda.
  The ordinary source with a clock loses the captured EDFI1002, leaving six of seven warnings.
  Seed `aRHJfxWI-9D2` shrank once to a 134 ms integer reset. Replay shrank once more to
  a named 645 ms `TimeSpan` reset (`a6-c_Wu3ltm1`). The original seed passed after restoration.

```bash
CsCheck_Seed=aRHJfxWI-9D2 dotnet test "$tests" -c Release --no-restore \
  --filter 'Name~It_preserves_the_timer_for_direct_assigned_and_captured_resets&Name~Ordinary&Name~True'
```

Keep the generator revision, CsCheck version, NUnit parameters and reduced input with the seed.
For a real defect, add a deterministic NUnit regression. The earlier mutation checks, including
the cross-iteration expectation retired here, are recorded in the guide at `12d87bcc5`.

## Captured provider regression

With the new property and the analyzer from `9ded1883b`, CsCheck seed `4GY_iLA0dMb4` produced
9 of 18 expected warnings. All nine missing warnings came from assignments after the local
function declaration. Replay shrank the example from a positional 28 ms delay to a named 17 ms
delay (seed `1JrfXd1sTFd1`). Both seeds passed after the fix.

```bash
CsCheck_Seed=1JrfXd1sTFd1 dotnet test "$tests" -c Release --no-restore \
  --filter 'Name~It_checks_captured_providers_assigned_before_or_after_a_local_function'
```

## Infinite duration in a `for` initializer

With the analyzer from `101da3d43`, seed `apTxl7TjlnF2` produced ten EDFI1002 warnings where
eight were expected. The extra warnings were on unchanged infinite durations in single and
grouped loop declarations. Replay also reproduced the failure with
`TimeSpan.FromMilliseconds(18 - 19)` (seed `am1KNWALkGS1`). Both seeds passed after the fix.

```bash
CsCheck_Seed=apTxl7TjlnF2 dotnet test "$tests" -c Release --no-restore \
  --filter 'Name~declared_in_for_initializers&Name~Delay&Name~True'
```

All eight property cases failed when the analyzer trusted the initializer unconditionally or
checked only the body. Removing the condition, body or incrementor check individually also
failed all eight cases.

## Retired reachability checks

The loop simulations and their original replay commands are preserved in this guide at
`12d87bcc5`. Their cross-iteration warnings are outside the current contract. For the
replacement, compare the paired cases in `CancellationSourcePropertyTests`.

## Captured null fallback regression

With the analyzer from `ef66e0418`, seed `99a_OGhpmku4` produced 9 of 18 expected EDFI1001
warnings. All nine missing warnings came from the three null forms assigned after the local
function declaration. Removing only `IsNullConstant(direct)` from the forward assignment check
reproduced the failure. CsCheck reduced it to a positional zero-millisecond delay and a
`TimeSpan` reset. The reduced seed reproduced the failure without further shrinking.
Both seeds passed with the fix.

```bash
CsCheck_Seed=001zOwK3ybk1 dotnet test "$tests" -c Release --no-restore \
  --filter 'Name=It_preserves_proven_null_fallback_diagnostics_across_local_function_assignment_order'
```

## Two-arm guards and clock captures in local functions

With the new tests and the analyzer from `48627502c`, the cancellation property caught both
missing and unexpected warnings. The clock property caught cases where the diagnostic disagreed
with the compiler's definite assignment check. All four seeds passed with both fixes at `3be7abaf6`.

```bash
for seed in 31LTKwTY-oL8 001BfrAeXCg5; do
  CsCheck_Seed="$seed" dotnet test "$tests" -c Release --no-restore \
    --filter 'Name~It_matches_the_compiler_when_local_function_uses_and_clock_assignment_are_reordered'
done
```

## Disposable providers, millisecond locals and identity casts

With the analyzer from `00dbfa40f`, the provider property missed both warnings for the clock
constructed in the `using` statement. The millisecond and duration properties produced extra
warnings for infinite waits. The cancellation property missed all three resets with cast sources.
Each seed passed after the fixes.

```bash
CsCheck_Seed=2BMz46KU9DQ2 dotnet test "$tests" -c Release --no-restore \
  --filter 'Name~It_checks_explicit_and_target_typed_construction&Name~TimestampOnly&Name~False'
CsCheck_Seed=7m0MESmBTll2 dotnet test "$tests" -c Release --no-restore \
  --filter 'Name~It_checks_millisecond_locals_in_time_span_factories&Name~Reset&Name~False'
CsCheck_Seed=dRJZw23vxTo3 dotnet test "$tests" -c Release --no-restore \
  --filter 'Name~It_distinguishes_direct_and_unchanged_infinite_values&Name~Delay&Name~True'
CsCheck_Seed=edf0en4TBQm2 dotnet test "$tests" -c Release --no-restore \
  --filter 'Name~It_preserves_the_timer_for_direct_assigned_and_captured_resets&Name~Ordinary&Name~True'
```

## Guarded timers, reachable resets and signed widening

With the updated tests and the analyzer from `dd9667883`, all 21 targeted cases failed on a
diagnostic count or ID. All 21 passed after the fixes. Each seed below reproduced a failure
on that analyzer and passed on the corrected one. CsCheck can shrink further on replay.

| Seed | NUnit filter for `--filter` | Failure before the fix |
| --- | --- | --- |
| `dQWQSkfTCAq5` | `Name=It_preserves_the_guarded_provider_across_source_declarations_and_resets` | A declaration in the null arm hid the system fallback from construction and reset checks. |
| `3n7L7EDpN2v3` | `Name=It_requires_a_usable_clock_in_each_arm_of_a_null_guard` | A null receiver selected EDFI1002 instead of EDFI1001. |
| `2guoXW1lcpp1` | `Name~It_recognizes_one_unchanged_signed_local_in_integer_duration_overloads&Name~Delay&Name~True` | Two explicit casts of infinite `short` locals produced two extra EDFI1002 warnings. |

Set `seed` and `caseFilter` from the same row and run the following command at `12d87bcc5`.

```bash
CsCheck_Seed="$seed" dotnet test "$tests" -c Release --no-restore --filter "$caseFilter"
```

The unfiltered Release run grew from 216 cases at `dd9667883` to 227 with these changes.
The two local runs took 46.188 s and 47.866 s wall time. All 130 focused cases passed
in 46.796 s and appeared in the unfiltered TRX with no skips.

## Service builds

After the final replay, both locked Release builds compiled the restored analyzer and finished
with zero warnings and errors. The shared sources matched the tested revision.

```bash
git diff --exit-code HEAD -- src/shared
pwsh -File ./build-dms.ps1 Build -Configuration Release -LockedMode
pwsh -File ./build-config.ps1 Build -Configuration Release -LockedMode
git diff --check
```
