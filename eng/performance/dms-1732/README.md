# DMS-1732 attendance-event POST baseline

This benchmark measures the in-process cost of delivering a UTF-8 attendance event to the Ed-Fi API through the point immediately before the POST ID guard. Use the measurements from the pre-change branch HEAD for the implementation comparison. The older revision records the baseline originally identified in the implementation plan.

| Production revision | Role | Measurements |
| --- | --- | --- |
| `cc179e722d3cc3ad9cca7bbc31a1914478997201` | Branch HEAD immediately before DMS-1732 | [Branch baseline](baseline-cc179e722.csv) |
| `8f6428bca75bfd0dd172a2dbea9a33a6f85526a9` | Plan revision | [Plan baseline](baseline-8f6428bca.csv) |

## Results

The medians summarize 18 batch means per spelling across three fresh test hosts. The ranges show the smallest and largest elapsed-time means.

| Revision | Spelling | Median µs/request | Range in µs/request | Median managed bytes/request |
| --- | --- | ---: | ---: | ---: |
| `cc179e722` | canonical | 17.20 | 16.87–17.88 | 31,136 |
| `cc179e722` | mixed | 17.16 | 16.77–18.23 | 31,136 |
| `8f6428bca` | canonical | 17.21 | 16.59–23.88 | 31,136 |
| `8f6428bca` | mixed | 17.20 | 16.66–22.21 | 31,136 |

## Inputs and measurement

The two 519-byte inputs describe one synthetic DS 5.2 StudentSectionAttendanceEvent with the same date, attendance descriptor, student, section, and class period. Before warm-up, the fixture validates the canonical document against the resource's `jsonSchemaForInsert`. It compares the streams token by token, requiring identical values and property order and allowing ordinal case differences on property names. [Canonical body](canonical.json) · [Mixed-case body](mixed.json)

Each operation starts with a fresh unread `DefaultHttpContext` POST and body stream. Timing starts immediately before `AspNetCoreFrontend.Upsert`. The adapter calls the real `ApiService.Upsert`, which creates its usual request scope. The host keeps the production path parsing, effective-schema attachment, and endpoint resolution steps. From content-type validation up to the ID guard, the fixture takes every step in production order. This includes parsing, body logging, duplicate checking, the application context requirement, and profile resolution. On a revision that inserts name normalization before the guard, it also includes normalization. The runner prints the selected steps.

A terminal step at the guard position records the end timestamp and the precise process-wide managed allocation counter. Each operation must reach that step. The allocation delta includes work on asynchronous continuations and can include incidental allocations by other test-host threads. Request setup, schema initialization, pipeline construction, response processing, and database I/O are outside the measured interval. The application context is fixed in memory. Profile resolution uses the production cache with no assigned profiles. [Measurement fixture](../../../src/dms/frontend/EdFi.DataManagementService.Frontend.AspNetCore.Tests.Unit/AttendanceEventPostMeasurementTests.cs)

## Reproduce

From the repository root on Linux, run the following command on the implementation revision to produce the comparison CSV. The runner builds the frontend unit project in Release with locked dependencies, stages a temporary copy of the authoritative schema, and launches three independent test hosts sequentially. Each host warms up with 2,000 requests per spelling, then records six batches of 5,000 requests per spelling, alternating which spelling goes first. Each CSV row is a batch mean. [Runner](run.sh)

```sh
eng/performance/dms-1732/run.sh > /tmp/dms-1732-comparison.csv
```

To reproduce an earlier revision, run the following from a checkout containing the saved harness. Set `revision` to either full SHA above. The temporary directory holds the selected production source and the same benchmark files.

```sh
revision=cc179e722d3cc3ad9cca7bbc31a1914478997201
baseline_tree=$(mktemp -d)
git archive "$revision" | tar -x -C "$baseline_tree"
cp -R eng/performance/dms-1732 "$baseline_tree/eng/performance/"
fixture=src/dms/frontend/EdFi.DataManagementService.Frontend.AspNetCore.Tests.Unit/AttendanceEventPostMeasurementTests.cs
cp "$fixture" "$baseline_tree/$fixture"
"$baseline_tree/eng/performance/dms-1732/run.sh" > "/tmp/dms-1732-$revision.csv"
```

The measurements used Ubuntu 24.04.5 LTS x64, Linux 6.14.0-37-generic, an Intel Core Ultra 9 275HX with 24 logical CPUs and 62 GiB RAM, .NET SDK 10.0.102, and .NET and ASP.NET Core 10.0.2. Test hosts ran on logical CPU 0 with workstation GC and tiered compilation disabled. The CPU driver was `intel_pstate` with the `powersave` governor and `balance_performance` preference. The host used the Test environment, Serilog minimum level Warning, and request-body masking enabled. The runner supports `DMS1732_CPU` for machines with different CPU affinity. The authoritative input schema's SHA-256 was `a11205dfaf16c8ef07f5a4185802879fcdb3e5ff27bb70f5a5797fe13b610706`.
