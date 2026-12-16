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
dotnet test "$project" --filter 'FullyQualifiedName~Given_The_Generated_Corpus|FullyQualifiedName~Given_The_Oracles'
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

A frozen corpus includes its expectations. Version 1 predates the hidden row count,
absent hidden field and matched item presence checks. Regenerate to use those checks.
To repeat the [historical replay](../../README.md#historical-replay), generate the original
corpus with the project at `87af2fd82` using the database-free checks. Under the latest
`dms-1761-validity` run in the system temporary directory, use the `first` directory as
`DMS1761_CORPUS` and verify its hash against the report. Copy the current project sources
to the same path in a separate checkout of each revision.
Run the PostgreSQL fixture there without a filter, sample or limit. Use a separate
results directory for each revision.

| Optional environment variable | Effect |
| --- | --- |
| `DMS1761_RESULTS` | Parent of the engine directories. Defaults to `dms-1761-results` under the NUnit work directory. |
| `DMS1761_SAMPLE` | Select one case in N by case ID hash after filtering. |
| `DMS1761_CASE_LIMIT` | Limit the selection after filtering and sampling. |
| `DMS1761_MAX_SETUP_ERRORS` | Allow this many setup errors. Defaults to zero. |

## Extend the experiment

Start in [ShapeCatalog.cs](Corpus/ShapeCatalog.cs) to vary a resource or profile and
[CaseGenerator.cs](Corpus/CaseGenerator.cs) to vary stored data or updates. The same model
drives schema, profile and document generation. Keep expectations independent of production
merge logic. Run the database-free checks and inspect a focused sample on both engines.
Keep generated inputs and reports local. Put regressions for confirmed defects in the
normal test suite with their fixes.
