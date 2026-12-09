# DMS-1732 attendance-event POST performance

For a 519-byte attendance-event POST with schema-spelled property names, the median time from HTTP delivery to the POST ID guard rose by **0.541 µs/request (3.29%)**. Managed allocations rose by **8 bytes/request (0.026%)** for both spellings. Each revision used the same corrected fixture and all 180,000 measured requests per revision reached the guard.

## Corrected results

| Spelling | Baseline `cc179e722` µs/request (range) | Implementation `9912209d2` µs/request (range) | Time change | Baseline B/request | Implementation B/request |
| --- | ---: | ---: | ---: | ---: | ---: |
| Canonical | 16.435 (16.038–18.517) | 16.976 (16.384–19.469) | +0.541 (+3.29%) | 30,768 | 30,776 |
| Mixed-case | 16.512 (15.928–17.124) | 17.235 (16.742–21.296) | +0.723 (+4.38%) | 30,768 | 30,776 |

Each time is the median of 18 batch means across three fresh Release hosts. Parentheses give the lowest and highest batch means. Allocation counts are medians rounded to the nearest byte. Percentages use the unrounded CSV medians. [Baseline batches](corrected-cc179e722.csv) · [Implementation batches](corrected-9912209d2.csv)

Canonical host medians were 16.390, 16.604 and 16.450 µs at baseline and 16.852, 17.279 and 17.054 µs on the implementation. The increase held across all three host medians, though individual batch times overlapped. The allocation increase held across every batch.

The implementation checks even correctly spelled names against the schema. A three-host diagnostic on `9912209d2` omitted just `NormalizeWriteBodyMiddleware` from the measured pipeline. The canonical median fell to 16.290 µs and 30,608 bytes/request. Including the step cost 0.686 µs and 168 bytes/request in this comparison. The other changes together saved 160 bytes/request relative to baseline, leaving the observed 8-byte increase. The step selects the resource lookup and visits the known properties even when no keys need renaming. [Diagnostic batches](diagnostic-9912209d2-without-normalization.csv) · [Normalization middleware](../../../src/dms/core/EdFi.DataManagementService.Core/Middleware/NormalizeWriteBodyMiddleware.cs)

## Correction to the earlier comparison

The earlier fixture set only `Request.Body` to a `MemoryStream`. Accessing `Request.BodyReader` inside the baseline interval made ASP.NET Core create a pipe reader on demand. The implementation consumed the stream directly. Preparing both views before measurement lowered the baseline by 368 bytes/request, from 31,136 to 30,768. The implementation still measured 30,776. This comparison supersedes the previously reported 360-byte saving. [Earlier Jira report](https://edfi.atlassian.net/browse/DMS-1732?focusedCommentId=100722) · [Earlier baseline batches](baseline-cc179e722.csv) · [Earlier implementation batches](direct-project-name.csv)

The earlier implementation also evaluated the JSONPath `$.projectName` to select the normalization lookup. Reading the schema property directly removed 2,424 bytes/request between the two implementation runs, both of which used the same stream input. The initial implementation and plan-revision baseline batches are retained for the historical record. [Project-name lookup](../../../src/dms/core/EdFi.DataManagementService.Core/ApiSchema/ProjectSchema.cs) · [Initial implementation batches](implementation-1dde9204c.csv) · [Plan baseline batches](baseline-8f6428bca.csv)

## Inputs and measurement

The two 519-byte inputs describe one synthetic DS 5.2 StudentSectionAttendanceEvent with the same date, attendance descriptor, student, section, and class period. Before warm-up, the fixture validates the canonical document against the resource's `jsonSchemaForInsert`. It compares the streams token by token, requiring identical values and property order and allowing ordinal case differences on property names. [Canonical body](canonical.json) · [Mixed-case body](mixed.json)

Each operation starts with a fresh `DefaultHttpContext` POST. Before either counter starts, the fixture creates an unread `PipeReader` over the input bytes, installs it as `IRequestBodyPipeFeature.Reader`, and assigns its stream view to `Request.Body`. The baseline reads the pipe directly. The implementation reads the same input through the stream. The fixture completes the reader after the measured interval.

Timing starts immediately before `AspNetCoreFrontend.Upsert`. The adapter calls the real `ApiService.Upsert`, which creates its usual request scope. The host keeps the production path parsing, effective-schema attachment, and endpoint resolution steps. From content-type validation up to the ID guard, the fixture takes every step in production order. This includes parsing, body logging, duplicate checking, the application context requirement, and profile resolution. On the implementation revision the next step normalizes the names. The runner prints the selected steps.

A terminal step at the guard position records the end timestamp and the precise process-wide managed allocation counter. Each operation must reach that step. The allocation delta includes work on asynchronous continuations and can include incidental allocations by other test-host threads. Request setup, schema initialization, pipeline construction, response processing, and database I/O are outside the measured interval. The application context is fixed in memory. Profile resolution uses the production cache with no assigned profiles. [Measurement fixture](../../../src/dms/frontend/EdFi.DataManagementService.Frontend.AspNetCore.Tests.Unit/AttendanceEventPostMeasurementTests.cs)

## Reproduce

Run the following command from the repository root on Linux to measure the checked-out implementation. The runner builds the frontend unit project in Release with locked dependencies, stages a temporary copy of the authoritative schema, and launches three independent test hosts sequentially. Each host warms up with 2,000 requests per spelling, then records six batches of 5,000 requests per spelling, alternating which spelling goes first. Each CSV row is a batch mean. [Runner](run.sh)

```sh
eng/performance/dms-1732/run.sh > /tmp/dms-1732-comparison.csv
```

For a clone containing the baseline `cc179e722`, the corrected replay archive supplies `dms-1732.bundle`. Extract the archive and follow the fetch command in its top-level `README.md` to obtain the measured implementation commit `9912209d2`. [Download the corrected DMS-1732 replay archive](https://edfi.atlassian.net/rest/api/3/attachment/content/41530)

To reproduce the two reported measurements, run this in Bash from the checkout containing the corrected fixture. It overlays the same inputs, runner and fixture on each archived production revision.

```bash
set -e -o pipefail
bench=eng/performance/dms-1732
fixture=src/dms/frontend/EdFi.DataManagementService.Frontend.AspNetCore.Tests.Unit/AttendanceEventPostMeasurementTests.cs
for revision in cc179e722d3cc3ad9cca7bbc31a1914478997201 9912209d2d2302ba96ce0827d8859bf6facad541; do
    tree=$(mktemp -d)
    git archive "$revision" | tar -x -C "$tree"
    mkdir -p "$tree/$bench"
    cp "$bench"/{run.sh,canonical.json,mixed.json} "$tree/$bench/"
    cp "$fixture" "$tree/$fixture"
    "$tree/$bench/run.sh" > "/tmp/dms-1732-$revision.csv"
done
```

To replay the diagnostic, use the last temporary tree (`9912209d2`). In its copy of the measurement fixture, add `steps.RemoveAll(s => s is NormalizeWriteBodyMiddleware).Should().Be(1);` directly after `steps.AddRange(body);`. Run the same runner again. Its printed pipeline should end with `ProfileResolutionMiddleware -> GuardBoundary`.

The measurements used Ubuntu 24.04.5 LTS x64, Linux 6.14.0-37-generic, an Intel Core Ultra 9 275HX with 24 logical CPUs and 62 GiB RAM, .NET SDK 10.0.102, and .NET and ASP.NET Core 10.0.2. Test hosts ran on logical CPU 0 with workstation GC and tiered compilation disabled. The CPU driver was `intel_pstate` with the `powersave` governor and `balance_performance` preference. The host used the Test environment, Serilog minimum level Warning, and request-body masking enabled. The runner supports `DMS1732_CPU` for machines with different CPU affinity. The authoritative input schema's SHA-256 was `a11205dfaf16c8ef07f5a4185802879fcdb3e5ff27bb70f5a5797fe13b610706`.
