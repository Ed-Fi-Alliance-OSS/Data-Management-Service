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
| [Cancellation sources](../../src/shared/EdFi.TimingAnalyzers.Tests.Unit/CancellationSourcePropertyTests.cs) | 48 | 1,200 | Both `CancelAfter` overloads, independent construction and reset durations, callback captures, loop lifetimes, guarded assignments, exits, ambiguous origins and ref escapes |
| [Timer providers](../../src/shared/EdFi.TimingAnalyzers.Tests.Unit/TimerProviderPropertyTests.cs) | 20 | 450 | Explicit and target-typed construction, inherited, hidden and overridden timers, captured locals, aliases and nullable fallbacks across guards and assignment orders |
| [Durations](../../src/shared/EdFi.TimingAnalyzers.Tests.Unit/DurationPropertyTests.cs) | 40 | 1,000 | Finite and infinite values across all four APIs, signed widening, millisecond locals, identity casts, grouped declarations, `for` initializers, writes and captured assignments |
| [Clock scope](../../src/shared/EdFi.TimingAnalyzers.Tests.Unit/ClockScopePropertyTests.cs) | 17 | 425 | Parameter and member accessibility, null receivers, shadowing, static boundaries and definite assignment in callbacks and `out` parameters |
| [Diagnostic selection](../../src/shared/EdFi.TimingAnalyzers.Tests.Unit/DiagnosticSelectionPropertyTests.cs) | 2 | 50 | Ten compiling project names, equivalent renamed helpers, overloads, aliases, named arguments, silent controls and rule precedence |
| [Harness](../../src/shared/EdFi.TimingAnalyzers.Tests.Unit/TimingAnalyzerHarnessTests.cs) | 3 | 50 | Two generated cases for repeated and nested calls and one deterministic check that rejects a warning at the wrong occurrence |

The category includes **130 cases and 3,175 samples**. Two timer provider cases and one harness
case are deterministic. The other 127 cases generate 25 samples each. One sample can exercise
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

The two-pass `CancelAfter` property checks the same reset with `source ??= new()`, a braced or
unbraced `if (source is null)` assignment, and nested blocks. It also checks that a reachable
`continue` can carry the source into the next pass, while an unconditional `break` prevents it.
Each sample exercises both reset overloads and verifies the exact warning spans.

Moving a stable Boolean guard inside the loop must preserve the result. The test tracks whether
the source is live at the start of each pass. A fresh local, a single pass or a `break` after
assignment prevents a reset. In straight-line code, extra braces around the guard must preserve
the effect of a `return` or `throw` that prevents the assignment from reaching a later reset.

Two more properties check multi-statement null guards. Adding harmless reads before or after
the sole assignment preserves the warning. A `break` or `return` that always exits after the
assignment prevents a second pass. When the loop ends with `break`, moving a conditional
`continue` from before the assignment to after it makes the reset reachable with a live source.

When the assignment and reset occupy opposite branches, each sample inverts the null check and
swaps the branches. With an accessible clock, both forms must report only EDFI1002 at the reset.
Without a clock, both must report EDFI1001 in unit tests and stay silent in production. A second
property checks which branch exits the loop. A `break` after assignment prevents the reset,
while a `break` after the reset still allows the first pass to initialize the source.

The two-arm guard property checks a reset before the guard and another in the non-null branch.
Both can see the source on a later pass only if the assignment reaches that pass. The property
moves `continue` between the two branches and the common loop tail, and checks that a single
pass through opposite branches cannot trigger a warning.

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

The original runs used revision `15aa04c20` and CsCheck 5.0.1. To replay the four mutations
from this branch's history, start at `e7693426f`. It has identical analyzer and test sources,
including the `allowLaterAssignment` parameter removed by the later captured provider fix.

Start from a clean analyzer directory. Apply one edit below and rerun the category with the
build enabled. Check the failing assertion, project and printed source. Replay the selected case
with the edit in place, restore the file even if the experiment fails, then repeat the same seed
and filter. Verify `git diff HEAD -- src/shared` is empty before the next experiment.

| Temporary edit | Failed cases out of 63 | Selected failure |
| --- | ---: | --- |
| In `TimerProviderAnalysis.Resolve`, remove the implicit conversion check for an `IObjectCreationOperation` operand. | 2 | The unsealed timestamp-only provider lost both EDFI1001 warnings for `targetClock = new()`. Explicit construction still warned. Two of four diagnostics remained. |
| In `TimingAnalyzer.IsInfinite`, set `allowLaterAssignment` to `false`. | 8 | An extra EDFI1002 on `Task.Delay(late, token)` raised the count from eight to nine. The sole assignment sets `late` to infinity after the declaration of `Wait` and before its call. |
| Replace only `CancellationSourceAnalysis.cs` with its version from `9bd02f4f6`, identical to the original replay file from `573afcb17^`. | 2 | The clock-free case lost its only EDFI1001. The first iteration assigns `retained ??= new()` and the second reaches `retained?.CancelAfter(TimeSpan.FromMilliseconds(26))`. |
| In `TimingAnalyzer.GetRule`, return `_isUnitProject ? _realTime : _bypassedClock` in the accessible-clock branch. | 29 | With a clock in scope in the DMS backend unit project, `Task.Delay(32, token)` received EDFI1001 instead of EDFI1002. |

Each command below selected one NUnit case. Each failed with the intended mismatch on its
corresponding mutation and passed on the restored analyzer.

```bash
CsCheck_Seed=4Pg29xqFekOd dotnet test "$tests" -c Release --no-restore \
  --filter 'Name~It_checks_explicit_and_target_typed_construction_against_the_virtual_timer&Name~TimestampOnly&Name~False'

CsCheck_Seed=e0Im-a17BJu5 dotnet test "$tests" -c Release --no-restore \
  --filter 'Name~It_exempts_only_unchanged_infinite_durations_assigned_before_or_after_a_local_function&Name~Delay&Name~True'

CsCheck_Seed=bLbsF8D9k6Ua dotnet test "$tests" -c Release --no-restore \
  --filter 'Name~It_resets_only_the_source_retained_for_a_second_pass&Name~False'

CsCheck_Seed=4RXkx2GBIF65 dotnet test "$tests" -c Release --no-restore \
  --filter 'Name~It_selects_one_rule_per_operation_across_linked_and_renamed_helpers&Name~True'
```

CsCheck can shrink again during replay. The table records the reduced inputs from both runs.
All additional seeds also passed on the restored analyzer.

| Case and parameters | Category seed and shrinks | Reduced input | Replay seed and further shrinks | Reduced input on replay |
| --- | --- | --- | --- | --- |
| Provider `(TimestampOnly, False)` | `4Pg29xqFekOd` (4) | `Clock9`, one base layer, 774 ms, cast and one initialized alias | `1kVUAmnQivd1` (2) | `Clock4` directly inherits `TimeProvider`, 590 ms, no cast or alias |
| Duration `(Delay, True)` | `e0Im-a17BJu5` (1) | `int` values `50 - 51` and `count + 50` | `bAdNOleCYbZ1` (1) | `TimeSpan.FromMilliseconds` with `36 - 37` and `36` |
| Loop `(False)` | `bLbsF8D9k6Ua` (2) | Positional 26 ms `TimeSpan` reset, no clock | `bLbsF8D9k6Ua` (0) | Same input |
| Selection `(True)` | `4RXkx2GBIF65` (3) | Clock present, 32 ms integer delay with token, suffix 15 | `2ggi7eBx1Sk2` (2) | Clock present, 5 ms integer delay without token, suffix 19 |

Keep the generator revision, CsCheck version, NUnit parameters and failure output with the seed.
For a real defect, add a deterministic NUnit regression using the reduced C# example. These four
failures required deliberate edits. No new defect appeared with the original analyzer.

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

## Guarded `CancelAfter` on a later iteration

With the analyzer from `f323d1fb0`, seed `001zmQr6vJv2` produced only one of two expected
EDFI1002 warnings. Adding two reads of the loop counter before the assignment hid the second
warning. Seed `001zoCZdzLA2` reproduced all four missing EDFI1001 warnings for a named 5 ms
`TimeSpan` reset. Both seeds passed after the fix.

```bash
CsCheck_Seed=001zmQr6vJv2 dotnet test "$tests" -c Release --no-restore \
  --filter 'Name~It_preserves_reset_detection&Name~True'
CsCheck_Seed=001zoCZdzLA2 dotnet test "$tests" -c Release --no-restore \
  --filter 'Name~It_reports_a_guarded_reset&Name~False'
```

Skipping the control-flow check inside the guard produced three extra warnings for unconditional
exits. Counting a `continue` before the assignment produced one extra warning.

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

## `CancelAfter` with initialization in the `else` branch

With the analyzer from `5c80a4ea5`, seed `878K7-cXDnq1` produced two of four expected EDFI1002
warnings. Both inverted checks missed the 18 ms reset. Removing the assignment branch's
`CanReachEndOrContinue` check from the fix produced seven EDFI1001 warnings instead of four
with seed `9z0rN6J9_7R1`. Three loops always exited after assignment, so none could reach
`CancelAfter(0)` on the next pass. Both seeds passed with the fix in place.

```bash
CsCheck_Seed=878K7-cXDnq1 dotnet test "$tests" -c Release --no-restore \
  --filter 'Name~It_preserves_reset_diagnostics_when_the_null_check_is_inverted&Name~True'
CsCheck_Seed=9z0rN6J9_7R1 dotnet test "$tests" -c Release --no-restore \
  --filter 'Name~It_reports_an_else_arm_reset&Name~False'
```

## Two-arm guards and clock captures in local functions

With the new tests and the analyzer from `48627502c`, the cancellation property caught both
missing and unexpected warnings. The clock property caught cases where the diagnostic disagreed
with the compiler's definite assignment check. All four seeds passed with both fixes at `3be7abaf6`.

```bash
for seed in 2L0QgGvjtJt1 9a6HSucHobp3; do
  CsCheck_Seed="$seed" dotnet test "$tests" -c Release --no-restore \
    --filter 'Name~It_follows_only_the_write_path_through_either_orientation_of_a_two_arm_guard'
done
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
| `c_hCZ75Qs5g1` | `Name~It_preserves_a_retained_reset_when_a_stable_guard_moves_inside_the_loop&Name~False` | Moving `if (!choose)` inside the loop lost both 7 ms reset warnings. |
| `3n7L7EDpN2v3` | `Name=It_requires_a_usable_clock_in_each_arm_of_a_null_guard` | A null receiver selected EDFI1002 instead of EDFI1001. |
| `b1PXNiu-Bxl4` | `Name~It_requires_a_single_pass_allocation_to_reach_the_reset&Name~True` | One extra block caused a third EDFI1002 even though the assignment path returned. |
| `2guoXW1lcpp1` | `Name~It_recognizes_one_unchanged_signed_local_in_integer_duration_overloads&Name~Delay&Name~True` | Two explicit casts of infinite `short` locals produced two extra EDFI1002 warnings. |

Set `seed` and `caseFilter` from the same row and run the following command with the updated tests.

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
