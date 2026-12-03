# DMS-1732 attendance-event POST performance

For a 519-byte attendance event with schema-spelled property names, the final write path took **16.79 µs and 30,776 managed bytes per request** from HTTP delivery to just before the POST ID check. Relative to the pre-change branch, the median fell by 0.42 µs (2.42%) and 360 bytes (1.16%). For mixed-case names it fell by 0.25 µs (1.43%) and 360 bytes (1.16%). These measurements end before persistence.

## Results

Each time is the median of 18 batch means across three fresh Release hosts. Parentheses give the minimum and maximum batch means. Byte counts are medians rounded to the nearest byte. Deltas use the unrounded medians from the CSVs.

| Production revision | Canonical µs/request (range) | Mixed-case µs/request (range) | Bytes/request, either spelling | Raw batches |
| --- | ---: | ---: | ---: | --- |
| Pre-change branch `cc179e722` | 17.20 (16.87–17.88) | 17.16 (16.77–18.23) | 31,136 | [Branch baseline](baseline-cc179e722.csv) |
| Initial implementation `1dde9204c` | 18.03 (17.50–19.69) | 18.36 (17.63–24.56) | 33,200 | [Initial comparison](implementation-1dde9204c.csv) |
| Implementation with direct project-name lookup | 16.79 (16.30–17.79) | 16.91 (16.39–17.36) | 30,776 | [Final comparison](direct-project-name.csv) |
| Earlier plan revision `8f6428bca` | 17.21 (16.59–23.88) | 17.20 (16.66–22.21) | 31,136 | [Plan baseline](baseline-8f6428bca.csv) |

The initial implementation increased canonical cost by 0.83 µs (4.81%) and 2,064 bytes (6.63%). The three canonical host medians were 18.59, 17.65 and 17.91 µs, compared with 17.71, 17.03 and 17.06 µs at baseline. The new normalizer selects a resource lookup by project and resource name. Reading `ProjectSchema.ProjectName` on the request's first access parsed and evaluated `$.projectName` against the project schema. Reading the same property directly removed 2,424 bytes per request and reduced the canonical median by 1.24 µs in the rerun. The normalizer still ran immediately before the guard for every measured request. [Project-name lookup](../../../src/dms/core/EdFi.DataManagementService.Core/ApiSchema/ProjectSchema.cs) · [Normalization middleware](../../../src/dms/core/EdFi.DataManagementService.Core/Middleware/NormalizeWriteBodyMiddleware.cs)

Across final batches, allocations varied by at most 0.03 bytes per request. The final canonical batch range overlaps the baseline, and the spread between baseline host medians (17.03–17.71 µs) exceeds the 0.42 µs median improvement. These runs show a repeatable allocation saving and no observed common-case slowdown. The exact timing improvement is sensitive to host variation.

## Inputs and measurement

The two 519-byte inputs describe one synthetic DS 5.2 StudentSectionAttendanceEvent with the same date, attendance descriptor, student, section, and class period. Before warm-up, the fixture validates the canonical document against the resource's `jsonSchemaForInsert`. It compares the streams token by token, requiring identical values and property order and allowing ordinal case differences on property names. [Canonical body](canonical.json) · [Mixed-case body](mixed.json)

Each operation starts with a fresh unread `DefaultHttpContext` POST and body stream. Timing starts immediately before `AspNetCoreFrontend.Upsert`. The adapter calls the real `ApiService.Upsert`, which creates its usual request scope. The host keeps the production path parsing, effective-schema attachment, and endpoint resolution steps. From content-type validation up to the ID guard, the fixture takes every step in production order. This includes parsing, body logging, duplicate checking, the application context requirement, and profile resolution. Both implementation runs include name normalization after profile resolution. The runner prints the selected steps.

A terminal step at the guard position records the end timestamp and the precise process-wide managed allocation counter. Each operation must reach that step. The allocation delta includes work on asynchronous continuations and can include incidental allocations by other test-host threads. Request setup, schema initialization, pipeline construction, response processing, and database I/O are outside the measured interval. The application context is fixed in memory. Profile resolution uses the production cache with no assigned profiles. [Measurement fixture](../../../src/dms/frontend/EdFi.DataManagementService.Frontend.AspNetCore.Tests.Unit/AttendanceEventPostMeasurementTests.cs)

## Reproduce

Run the following command from the repository root on Linux to measure the checked-out implementation. The runner builds the frontend unit project in Release with locked dependencies, stages a temporary copy of the authoritative schema, and launches three independent test hosts sequentially. Each host warms up with 2,000 requests per spelling, then records six batches of 5,000 requests per spelling, alternating which spelling goes first. Each CSV row is a batch mean. [Runner](run.sh)

```sh
eng/performance/dms-1732/run.sh > /tmp/dms-1732-comparison.csv
```

The comparison baseline is `cc179e722d3cc3ad9cca7bbc31a1914478997201`. The initial implementation is `1dde9204cd69d8524a33396db0be2b96c2a9dcd2`. The final implementation is the commit that adds `direct-project-name.csv`. Resolve its full SHA in a checkout containing this report. The earlier plan baseline was `8f6428bca75bfd0dd172a2dbea9a33a6f85526a9`.

```sh
git log -1 --diff-filter=A --format=%H -- eng/performance/dms-1732/direct-project-name.csv
```

To replay any of these revisions with the same harness, set `revision` to its SHA and run the following from the checkout containing this report.

```sh
revision=cc179e722d3cc3ad9cca7bbc31a1914478997201
baseline_tree=$(mktemp -d)
git archive "$revision" | tar -x -C "$baseline_tree"
mkdir -p "$baseline_tree/eng/performance/dms-1732"
cp -R eng/performance/dms-1732/. "$baseline_tree/eng/performance/dms-1732/"
fixture=src/dms/frontend/EdFi.DataManagementService.Frontend.AspNetCore.Tests.Unit/AttendanceEventPostMeasurementTests.cs
cp "$fixture" "$baseline_tree/$fixture"
"$baseline_tree/eng/performance/dms-1732/run.sh" > "/tmp/dms-1732-$revision.csv"
```

The measurements used Ubuntu 24.04.5 LTS x64, Linux 6.14.0-37-generic, an Intel Core Ultra 9 275HX with 24 logical CPUs and 62 GiB RAM, .NET SDK 10.0.102, and .NET and ASP.NET Core 10.0.2. Test hosts ran on logical CPU 0 with workstation GC and tiered compilation disabled. The CPU driver was `intel_pstate` with the `powersave` governor and `balance_performance` preference. The host used the Test environment, Serilog minimum level Warning, and request-body masking enabled. The runner supports `DMS1732_CPU` for machines with different CPU affinity. The authoritative input schema's SHA-256 was `a11205dfaf16c8ef07f5a4185802879fcdb3e5ff27bb70f5a5797fe13b610706`.
