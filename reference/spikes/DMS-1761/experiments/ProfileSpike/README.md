# ProfileSpike

[Experiment findings](../../README.md) · [DMS-1761](https://edfi.atlassian.net/browse/DMS-1761)

Use this standalone .NET 10 project to explore profiled writes through the in-process Ed-Fi
API. All fixtures are explicit NUnit tests. The project is outside the DMS solution and CI.

**Read the report even when NUnit passes.** A passing database run means the harness ran
its controls and stayed within the setup error limit. HTTP 500 responses, rejected writes
and incorrect stored data appear in the report and leave the run free to finish.

## Check the generator without a database

Run these shell commands from the repository root. The checks generate the inputs twice,
compare hashes, build strict DDL for both engines, parse every profile and exercise the
result checks against known outcomes.

```sh
project=reference/spikes/DMS-1761/experiments/ProfileSpike
dotnet test "$project" --filter 'FullyQualifiedName~Given_The_Generated_Corpus|FullyQualifiedName~Given_The_Oracles' --logger 'console;verbosity=normal'
```

## Reproduce the omission failures

Follow the [API integration prerequisites](../../../../../src/dms/tests/EdFi.DataManagementService.Tests.Integration/README.md#prerequisites).
Set `ConnectionStrings__DatabaseConnection` for PostgreSQL or `ConnectionStrings__MssqlAdmin`
for SQL Server. Use a local test server. The harness provisions and releases test databases.
A missing connection string can cause a skipped fixture.

Run either or both commands below. Each selects twelve cases plus three controls.
The filter pairs resends and omissions across three resource shapes and two profiles.

```sh
project=reference/spikes/DMS-1761/experiments/ProfileSpike
export DMS1761_RESULTS="$PWD/reference/spikes/DMS-1761/artifacts/results-local"
export DMS1761_CASE_FILTER='^Probe(13|14|34)[.](filter|item-exclude)[.]full[.](resend|omit-item)$'

dotnet test "$project" --filter 'FullyQualifiedName~Given_Postgresql_Generated_Profile_Cases' --logger 'console;verbosity=normal'
dotnet test "$project" --filter 'FullyQualifiedName~Given_Mssql_Generated_Profile_Cases' --logger 'console;verbosity=normal'
```

To run one case, set `DMS1761_CASE_FILTER='^Probe34[.]filter[.]full[.]omit-item$'` and
repeat a database command. To run the full corpus, use `unset DMS1761_CASE_FILTER` first.

## Read and replay results

Each case creates a document and reads it without a profile. It applies a profiled PUT or
update-by-POST and reads successful writes without a profile again. A visible marker proves
the write reached storage. The checks compare visible and hidden data by item key. Each
stored hidden key must match exactly once under its original parent. Counting hidden rows
also catches extra keys. A hidden field that was absent must stay absent.

The spike host sets `CircuitBreaker:MinimumThroughput` to `int.MaxValue`. A burst of expected
backend failures would otherwise open the shared breaker and turn subsequent creates into
HTTP 503 setup failures. Production settings stay unchanged.

Open `summary.md` in the `postgresql` or `mssql` results directory. Check the case count
and outcomes. The three controls deliberately lose hidden data or leave the marker
unchanged. They appear separately from generated cases. Use `results.jsonl` for individual
cases. `updateStatus` is null if setup failed and otherwise records the update response,
even if the following GET failed. Only cases with `storageChecked` contribute to the scope
coverage table. See `summary.json` for the revision, corpus hash, counts and timings.
A rerun overwrites the same engine's reports.

The console prints the temporary corpus directory. Save that directory to preserve the
exact inputs. Set `DMS1761_CORPUS` to its absolute path and repeat a database command.
The runner verifies the manifest hashes before replay. Match `caseId` in `results.jsonl`
to `cases.jsonl` in the corpus for the stored document, update and expectations.

A frozen corpus includes its expectations. Choose the version that matches the question.

| Version | Cases | Use |
| --- | ---: | --- |
| 1 | 5,902 | Repeat the [historical replay](../../README.md#historical-replay) with the original requests and checks. |
| 2 | 5,902 | Replay the same inputs with checks for hidden row counts, absent hidden fields and matched items. |
| 3 (default) | 6,466 | Also submit hidden values on new items and in previously absent objects and extensions. |

The [database-free checks](#check-the-generator-without-a-database) regenerate versions
1 and 2 from the current sources and verify their hashes against the original measurements.
For historical replay, set `DMS1761_CORPUS` to the absolute path printed after
`Verified corpus v1:`. Keep that directory for every revision. Copy the current project
sources to the same path in a separate checkout of each revision. From each checkout's
root, with the PostgreSQL connection configured, run the following commands.

```sh
project=reference/spikes/DMS-1761/experiments/ProfileSpike
: "${DMS1761_CORPUS:?Set DMS1761_CORPUS to the verified v1 directory}"
export DMS1761_CORPUS
unset DMS1761_CASE_FILTER DMS1761_SAMPLE DMS1761_CASE_LIMIT
export DMS1761_RESULTS="$PWD/reference/spikes/DMS-1761/artifacts/$(git rev-parse --short HEAD)"
dotnet test "$project" --filter 'FullyQualifiedName~Given_Postgresql_Generated_Profile_Cases' --logger 'console;verbosity=normal'
```

Verify the corpus hash and case count in `summary.json`. Exclude the three `control-`
records when comparing results by case ID. For DMS-1702, compare the `HiddenLost` and
`Rejected` cases at `043116aa7` with the same IDs at `420441f66`.

For a focused run of the 564 new requests, unset `DMS1761_CORPUS`, run
`export DMS1761_CASE_FILTER='[.](add-item-hidden|send-absent)$'` and repeat either
database command with a fresh results directory.

| Optional environment variable | Effect |
| --- | --- |
| `DMS1761_RESULTS` | Parent of the engine directories. Defaults to `dms-1761-results` under the NUnit work directory. |
| `DMS1761_SAMPLE` | Select one case in N by case ID hash after filtering. |
| `DMS1761_CASE_LIMIT` | Limit the selection after filtering and sampling. |
| `DMS1761_MAX_SETUP_ERRORS` | Allow this many setup errors. Defaults to zero. |

## Extend the experiment

Start in [ShapeCatalog.cs](Corpus/ShapeCatalog.cs) to vary a resource or profile and
[CaseGenerator.cs](Corpus/CaseGenerator.cs) to vary stored data or updates. The same model
drives schema, profile and document generation. Append new shapes after the existing 48
to preserve probe IDs, include new shapes and profiles only in a new `CorpusVersion`, and
never change the pinned hashes for versions 1 and 2.

Keep expectations independent of production merge logic. Run the database-free checks
and inspect a focused sample on both engines. Keep generated inputs and reports local.
Put regressions for confirmed defects in the normal test suite with their fixes.
