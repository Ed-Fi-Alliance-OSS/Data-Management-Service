// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.Harness.Tests.Unit.Measurement;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;
using EdFi.DataManagementService.Performance.TrackedIndex.Measurement;
using EdFi.DataManagementService.Performance.TrackedIndex.Results;
using FluentAssertions;

namespace EdFi.DataManagementService.Performance.Harness.Tests.Unit.Results;

/// <summary>
/// Measures nothing, but writes real packages: raw plans and statistics that satisfy every gate, unless a
/// test says otherwise, for the real statements.
/// </summary>
internal sealed class SyntheticTrackedIndexSession(
    PerfTrackedIndexRunSettings settings,
    PerfTrackedIndexReference reference
) : IPerfTrackedIndexSession
{
    private const int BaselineReads = 100;

    private readonly Dictionary<(string, PerfVariant), PerfTrackedChangeReadEvidence> _reads = [];
    private readonly IReadOnlyDictionary<string, long> _expected = reference.Expectations.StatementResults(
        PerfTrackedChangeStatementCompiler.PageSize
    );
    private PerfTrackedIndexSetup? _setup;

    /// <summary>
    /// How much slower the candidate is, by shape.
    /// </summary>
    public IReadOnlyDictionary<string, double> Ratios { get; init; } = new Dictionary<string, double>();

    /// <summary>
    /// Shapes whose times are noisy in both attempts.
    /// </summary>
    public IReadOnlyList<string> Noisy { get; init; } = [];

    /// <summary>
    /// Shapes whose candidate compares row by row.
    /// </summary>
    public IReadOnlyList<string> Flipped { get; init; } = [];

    /// <summary>
    /// The candidate's reads of a view probe, for 100 of the baseline.
    /// </summary>
    public int ViewReads { get; init; } = 40;

    public int AddedIndexSize { get; init; } = 100;

    public PerfTrackedChangeIndexExpectations Expectations => reference.Expectations;

    private PerfReadConfiguration Configuration => settings.Configuration;

    private bool IsPostgresql => Configuration.Provider == PerfProvider.Postgresql;

    public Task PreflightAsync() => Task.CompletedTask;

    public async Task<PerfTrackedIndexSetup> PrepareAsync(string runId)
    {
        PerfTrackedIndexSetup setup = SetupSamples.SetupOf(runId, settings);
        long rows = settings.Plan.Contract.RowsPerTrackedTable;
        _setup = setup with
        {
            Variants = (await reference.ForAsync(Configuration.Provider)).Variants,
            Policies = PerfTrackedIndexSetup.CurrentPolicies,
            Data = PerfTrackedIndexSetup.DataOf(
                reference.Fixture,
                settings.Plan.Contract,
                reference.Expectations,
                [
                    .. reference
                        .Fixture.TrackedTables.Append(reference.Fixture.DescriptorHistory)
                        .Select(table => new PerfTrackedTableProfile(
                            table.Table.Name,
                            rows,
                            0,
                            [
                                .. PerfTrackedTableProfile
                                    .ProfiledColumns(table.Columns)
                                    .Select(columns => new PerfValueDistribution(
                                        columns,
                                        // The engines group descriptor values differently.
                                        columns[0] == "OldCodeValue"
                                        && IsPostgresql
                                            ? 8
                                            : 9,
                                        1,
                                        2
                                    )),
                            ]
                        )),
                ]
            ),
            State = setup.State with
            {
                Tables =
                [
                    new("database", "options", ""),
                    .. settings.Plan.Writes.Select(shape => new PerfPhysicalObject(
                        shape.Id,
                        "rows 1",
                        $"tracked_changes_edfi.{shape.ResourceName}"
                    )),
                ],
                CandidateIndexes =
                [
                    .. PerfTrackedIndexDefinition
                        .FromOverlay(Configuration.Provider)
                        .Select(index => new PerfPhysicalObject(
                            index.Name,
                            "rows 1",
                            $"tracked_changes_edfi.{index.Table}"
                        )),
                ],
                IndexSizes =
                [
                    .. setup.State.IndexSizes.Select(index => index with { Size = AddedIndexSize }),
                ],
            },
        };
        return _setup;
    }

    public async Task MeasureWritesAsync(
        PerfTrackedIndexPackage package,
        IReadOnlyList<PerfTrackedWriteShape> shapes,
        Action<PerfWriteShapeDecision> completed
    )
    {
        string resourceName = shapes[0].ResourceName;
        HashSet<string> tables = ["", $"tracked_changes_edfi.{resourceName}"];
        PerfTrackedIndexState state = _setup!.State;
        await package.WriteWriteSetupAsync(
            resourceName,
            new PerfTrackedChangeWriteSetup(
                resourceName,
                "reset",
                "cache",
                [],
                new Dictionary<PerfVariant, IReadOnlyList<string>>(),
                new Dictionary<PerfVariant, IReadOnlyList<PerfPhysicalObject>>
                {
                    [PerfVariant.Baseline] = [.. state.Tables.Where(found => tables.Contains(found.Table))],
                    [PerfVariant.Candidate] =
                    [
                        .. state
                            .Tables.Concat(state.CandidateIndexes)
                            .Where(found => tables.Contains(found.Table)),
                    ],
                }
            )
        );
        foreach (PerfTrackedWriteShape shape in shapes)
        {
            PerfTrackedChangeWriteInput input = reference.Fixture.WriteInputs.Single(candidate =>
                candidate.Shape == shape
            );
            int number = 0;
            completed(
                await PerfShapeArtifact
                    .ForWrite(package.RunId, Configuration, input)
                    .WriteAsync(package.WorkingDirectory, recordAsync =>
                        PerfWriteShapeDecision.MeasureAsync(
                            Configuration,
                            shape,
                            variant =>
                                Task.FromResult(
                                    new PerfTrackedChangeWriteSample(
                                        new PerfTrackedChangeWriteEvidence(
                                            shape.Id,
                                            variant,
                                            input.InsertSql,
                                            Elapsed(shape.Id, variant, number++),
                                            input.Rows,
                                            BaselineReads,
                                            IsPostgresql
                                                ? PostgresqlPlan("""{"Node Type": "ModifyTable" """, 100)
                                                : Showplan("""<RelOp PhysicalOp="Insert" />"""),
                                            IsPostgresql ? null : Statistics(BaselineReads)
                                        ),
                                        1
                                    )
                                ),
                            recordAsync
                        )
                    )
            );
        }
    }

    public async Task<PerfReadShapeDecision> MeasureReadAsync(PerfTrackedIndexPackage package, string shapeId)
    {
        PerfTrackedChangeStatementInput statement = (
            await reference.ForAsync(Configuration.Provider)
        ).Statements[shapeId];
        int number = 0;
        return await PerfShapeArtifact
            .ForRead(package.RunId, Configuration, statement)
            .WriteAsync(package.WorkingDirectory, recordAsync =>
                PerfReadShapeDecision.MeasureAsync(
                    Configuration,
                    shapeId,
                    () => Task.CompletedTask,
                    variant =>
                        Task.FromResult(
                            ReadEvidence(shapeId, variant) with
                            {
                                ElapsedMs = Elapsed(shapeId, variant, number++),
                            }
                        ),
                    recordAsync
                )
            );
    }

    public Task RequireUnchangedAsync(PerfTrackedIndexSetup setup) => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private double Elapsed(string shapeId, PerfVariant variant, int number)
    {
        PerfScheduledExecution execution = PerfPairedProtocol.Schedule(1)[number % 50];
        return (Noisy.Contains(shapeId) ? PairedSamples.Noisy(execution) : 10)
            * (variant == PerfVariant.Candidate ? Ratios.GetValueOrDefault(shapeId, 1) : 1);
    }

    private PerfTrackedChangeReadEvidence ReadEvidence(string shapeId, PerfVariant variant)
    {
        if (_reads.TryGetValue((shapeId, variant), out PerfTrackedChangeReadEvidence? found))
        {
            return found;
        }

        bool isCandidate = variant == PerfVariant.Candidate;
        int reads = isCandidate && shapeId.StartsWith("view-") ? ViewReads : BaselineReads;
        PerfTrackedChangePlan plan = ReadDecisions.Plan(Configuration.Provider, shapeId, variant);
        found = new PerfTrackedChangeReadEvidence(
            shapeId,
            1,
            new PerfTrackedChangeStatementResult(_expected[shapeId], "hash"),
            reads,
            IsPostgresql
                ? RawPostgresql(plan, reads, isCandidate && Flipped.Contains(shapeId))
                : Showplan(string.Concat(plan.Accesses.Select(RawMssql))),
            IsPostgresql ? null : Statistics(reads)
        );
        _reads.Add((shapeId, variant), found);
        return found;
    }

    private static string RawPostgresql(PerfTrackedChangePlan plan, int reads, bool isFlipped)
    {
        string[] scans =
        [
            .. plan.Accesses.Select(access =>
                PlanSamples.Scan(
                    access.Operator,
                    "tracked_changes_edfi",
                    access.Table,
                    access.Reference,
                    access.Index is null
                        ? ""
                        : $$""", "Index Name": "{{access.Index}}", "Index Cond": "({{access.Reference}}.\"{{access.SeekColumns[0]}}\" = x.y)" """
                )
            ),
        ];
        if (plan.AntiJoins is not [{ } join])
        {
            return PostgresqlPlan(
                $$"""{"Node Type": "Append", "Plans": [{{string.Join(",", scans)}}]""",
                reads
            );
        }

        string[] live = join.ProbedTables[0].Split('.');
        string kind = isFlipped
            ? """
                "Node Type": "Nested Loop", "Join Type": "Anti",
                "Join Filter": "(live.\"X\" = c.\"OldX\")", "Rows Removed by Join Filter": 40
                """
            : "\"Node Type\": \"Hash Join\", \"Join Type\": \"Anti\"";
        string outer = PlanSamples.Side("Outer", scans[0]);
        string inner = PlanSamples.Side("Inner", PlanSamples.Scan("Seq Scan", live[0], live[1], "live"));
        return PostgresqlPlan(PlanSamples.Node(kind, outer, inner).TrimEnd()[..^1], reads);
    }

    /// <param name="node">The top node without its last brace.</param>
    /// <param name="reads">The buffers it reports.</param>
    private static string PostgresqlPlan(string node, int reads) =>
        $$$"""[{"Execution Time": 1, "Plan": {{{node}}}, "Shared Hit Blocks": {{{reads}}}, "Shared Read Blocks": 0}}]""";

    private static string RawMssql(PerfTrackedTableAccess access) =>
        PlanSamples.RelOp(
            access.Index is null ? "Clustered Index Scan" : access.Operator,
            access.Table,
            access.Index ?? "PK",
            access.Reference,
            access.SeekColumns.Count == 0 ? "" : access.SeekColumns[0]
        );

    private static string Showplan(string relOps) =>
        $"""<ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan">{relOps}</ShowPlanXML>""";

    private static string Statistics(int reads) => $"""
        Table 'T'. Scan count 1, logical reads {reads}, physical reads 0.
         SQL Server Execution Times:
           CPU time = 1 ms,  elapsed time = 3 ms.
        """;
}

[TestFixture]
public class Given_Finished_Tracked_Index_Runs
{
    private const string Flip = "Deletes-StudentSchoolAssociation-BothNarrow-District-Page";
    private const string OtherDeletes = "Deletes-Contact-NoBounds-District-Page";
    private const string Write = "Tombstone-StudentSchoolAssociation";
    private const string Probe = "view-Student-District";

    private static readonly PerfTrackedIndexReference _smoke = PerfTrackedIndexReference.Derive(
        PerfTrackedIndexPlan.Smoke
    );

    // The real data takes most of a minute to count, so these counts are invented.
    private static readonly PerfTrackedIndexReference _full = new(
        PerfTrackedIndexPlan.Full,
        new PerfTrackedChangeIndexFixture(
            PerfTrackedChangeIndexSeedContract.Full,
            PerfTrackedChangeIndexFixture.ResourceKeyIds(
                PerfTrackedChangeIndexSchema.Derive(PerfProvider.Postgresql).Schema
            )
        ),
        ReadDecisions.Expectations
    );

    private string _results = null!;
    private string[] _passed = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _results = Directory.CreateTempSubdirectory("perf-verify-").FullName;
        _passed =
        [
            await CollectAsync(ReadDecisions.Postgresql),
            await CollectAsync(ReadDecisions.Mssql160),
            await CollectAsync(ReadDecisions.Mssql170),
        ];
    }

    [OneTimeTearDown]
    public void OneTimeTearDown() => Directory.Delete(_results, recursive: true);

    private Task<string> CollectAsync(
        PerfReadConfiguration configuration,
        Func<PerfTrackedIndexRunSettings, PerfTrackedIndexReference, SyntheticTrackedIndexSession>? create =
            null,
        PerfTrackedIndexPlan? plan = null
    )
    {
        PerfTrackedIndexRunSettings settings = new(
            configuration,
            plan ?? PerfTrackedIndexPlan.Full,
            _results,
            "container"
        );
        PerfTrackedIndexReference reference = settings.Plan.IsFull ? _full : _smoke;
        return PerfTrackedIndexRun.CollectAsync(
            settings,
            create?.Invoke(settings, reference) ?? new SyntheticTrackedIndexSession(settings, reference),
            _ => { }
        );
    }

    private static Task<PerfTrackedIndexVerdict> VerifyAsync(params string[] directories) =>
        PerfTrackedIndexVerification.VerifyAsync(directories, plan => plan.IsFull ? _full : _smoke, _ => { });

    private static async Task RefusesAsync(string reason, params string[] directories) =>
        await FluentActions
            .Awaiting(() => VerifyAsync(directories))
            .Should()
            .ThrowAsync<PerfObservationException>()
            .WithMessage($"*{reason}*");

    [Test]
    public async Task It_selects_the_category_when_every_gate_passed_everywhere()
    {
        // In any order.
        PerfTrackedIndexVerdict verdict = await VerifyAsync(_passed[2], _passed[0], _passed[1]);

        verdict.Disposition.Should().Be(PerfTrackedIndexDisposition.Selected);
        verdict
            .Runs.Select(run => run.Configuration)
            .Should()
            .Equal(ReadDecisions.Mssql170, ReadDecisions.Postgresql, ReadDecisions.Mssql160);
        foreach (PerfVerifiedTrackedIndexRun run in verdict.Runs)
        {
            run.Decision.Should()
                .Be(new PerfVerifiedTrackedIndexGates(PerfWriteStatus.Passed, PerfReadStatus.Passed, true));
            run.Failures.Should().BeEmpty();
            run.ManifestSha256.Should().MatchRegex("^[0-9a-f]{64}$");
        }
    }

    [Test]
    public async Task It_blocks_the_category_for_the_known_flip_alone()
    {
        string flipped = await CollectAsync(ReadDecisions.Postgresql, (settings, reference) =>
            new(settings, reference)
            {
                Flipped = [Flip],
                Ratios = new Dictionary<string, double> { [Flip] = 5 },
            }
        );

        PerfTrackedIndexVerdict verdict = await VerifyAsync(flipped, _passed[1], _passed[2]);

        verdict.Disposition.Should().Be(PerfTrackedIndexDisposition.BlockedByKnownNarrowDeletesFlip);
        verdict.Runs[0].Failures.Should().HaveCount(2).And.OnlyContain(failure => failure.Subject == Flip);
        File.Exists(Path.Combine(flipped, verdict.Runs[0].Failures[0].File!)).Should().BeTrue();
        verdict.Runs[1].Failures.Should().BeEmpty();
    }

    [Test]
    public async Task It_returns_the_design_for_review_for_any_other_failure()
    {
        string failed = await CollectAsync(ReadDecisions.Postgresql, (settings, reference) =>
            new(settings, reference)
            {
                Flipped = [Flip, OtherDeletes],
                Noisy = [Probe],
                Ratios = new Dictionary<string, double> { [Write] = 3 },
                AddedIndexSize = 401,
            }
        );

        PerfTrackedIndexVerdict verdict = await VerifyAsync(failed, _passed[1], _passed[2]);

        verdict.Disposition.Should().Be(PerfTrackedIndexDisposition.ReviewRequired);
        IReadOnlyList<PerfTrackedIndexFailure> failures = verdict.Runs[0].Failures;
        failures
            .Where(failure => failure.Gate != "Storage")
            .Select(failure => (failure.Gate, failure.Subject, failure.Consequence))
            .Should()
            .BeEquivalentTo([
                ("Write", Write, PerfTrackedIndexDisposition.ReviewRequired),
                ("AcquiredPerRowAntiJoin", Flip, PerfTrackedIndexDisposition.BlockedByKnownNarrowDeletesFlip),
                ("AcquiredPerRowAntiJoin", OtherDeletes, PerfTrackedIndexDisposition.ReviewRequired),
                ("Noise", Probe, PerfTrackedIndexDisposition.BlockedByNoise),
            ]);
        failures.Count(failure => failure.Gate == "Storage").Should().Be(5);
        failures.First(failure => failure.Gate == "Storage").Detail.Should().Be("0.4010 above 0.4000");
        failures[0].Detail.Should().Be("3.0000 above 1.8500");
    }

    [Test]
    public async Task It_concludes_nothing_from_noise()
    {
        // No probe has a usable time, so none can show a benefit, and that is not the index's failure.
        string noisy = await CollectAsync(ReadDecisions.Mssql160, (settings, reference) =>
            new(settings, reference)
            {
                Noisy = [Write, .. PerfTrackedChangeIndexScenarios.ViewCells.Select(cell => cell.Id)],
            }
        );

        PerfTrackedIndexVerdict verdict = await VerifyAsync(_passed[0], noisy, _passed[2]);

        verdict.Disposition.Should().Be(PerfTrackedIndexDisposition.BlockedByNoise);
        verdict
            .Runs[1]
            .Failures.Select(failure => failure.Gate)
            .Distinct()
            .Should()
            .BeEquivalentTo("Write", "Noise", "Benefit");
    }

    [Test]
    public async Task It_returns_the_design_for_review_without_a_benefit()
    {
        string useless = await CollectAsync(ReadDecisions.Mssql170, (settings, reference) =>
            new(settings, reference) { ViewReads = 90 }
        );

        PerfTrackedIndexVerdict verdict = await VerifyAsync(_passed[0], _passed[1], useless);

        verdict.Disposition.Should().Be(PerfTrackedIndexDisposition.ReviewRequired);
        verdict.Runs[2].Failures.Should().ContainSingle().Which.Gate.Should().Be("Benefit");
    }

    [Test]
    public async Task It_verifies_one_run_and_decides_nothing()
    {
        PerfTrackedIndexVerdict full = await VerifyAsync(_passed[0]);
        full.Disposition.Should().BeNull();
        full.Runs.Should().ContainSingle().Which.Decision!.Reads.Should().Be(PerfReadStatus.Passed);

        foreach (PerfReadConfiguration configuration in PerfReadConfiguration.All)
        {
            PerfTrackedIndexVerdict smoke = await VerifyAsync(await SmokeAsync(configuration));
            smoke.Disposition.Should().BeNull();
            smoke.Runs.Should().ContainSingle().Which.Decision.Should().BeNull();
        }
    }

    private Task<string> SmokeAsync(PerfReadConfiguration? configuration = null) =>
        CollectAsync(configuration ?? ReadDecisions.Mssql170, plan: PerfTrackedIndexPlan.Smoke);

    [Test]
    public async Task It_decides_only_from_one_full_run_of_each_configuration()
    {
        const string reason = "one full run of each configuration";
        await RefusesAsync(reason);
        await RefusesAsync(reason, _passed[0], _passed[1]);
        await RefusesAsync(reason, _passed[0], _passed[1], _passed[1]);
        await RefusesAsync(reason, [.. _passed, _passed[0]]);
        await RefusesAsync(reason, _passed[0], _passed[1], await SmokeAsync());
        await RefusesAsync(
            reason,
            await SmokeAsync(ReadDecisions.Postgresql),
            await SmokeAsync(ReadDecisions.Mssql160),
            await SmokeAsync()
        );
    }

    [TestCase("commit", "of one commit")]
    [TestCase("distribution", "of one data")]
    [TestCase("server version", "of one SQL Server")]
    [TestCase("image", "of one SQL Server")]
    [TestCase("descriptor values", "of one SQL Server")]
    public async Task It_refuses_runs_that_do_not_belong_together(string difference, string reason)
    {
        string other = await ChangedAsync(_passed[2], "setup.json", setup =>
        {
            JsonArray spreads = setup["data"]!["tables"]!.AsArray()[^1]!["distributions"]!.AsArray();
            switch (difference)
            {
                case "commit":
                    setup["code"]!["commit"] = new string('2', 40);
                    setup["code"]!["builtFrom"] = new string('2', 40);
                    break;
                case "distribution":
                    spreads[0]!["mostRows"] = 3;
                    break;
                case "server version":
                    setup["environment"]!["server"]!["serverVersion"] = "another";
                    break;
                case "image":
                    setup["container"]!["image"] = "another";
                    break;
                case "descriptor values":
                    spreads.Single(spread => (string)spread!["columns"]![0]! == "OldCodeValue")!["mostRows"] =
                        3;
                    break;
            }
        });

        await RefusesAsync(reason, _passed[0], _passed[1], other);
    }

    [TestCase("ddl", "variants")]
    [TestCase("overlay", "variants")]
    [TestCase("seed", "data")]
    [TestCase("window", "data")]
    [TestCase("claimed subjects", "data")]
    [TestCase("rows", "holds 1 rows")]
    [TestCase("table missing", "tables")]
    [TestCase("policy", "policies")]
    public async Task It_refuses_a_run_of_anything_the_sources_do_not_define(string difference, string reason)
    {
        string other = await ChangedAsync(await SmokeAsync(), "setup.json", setup =>
        {
            JsonNode data = setup["data"]!;
            switch (difference)
            {
                case "ddl":
                    setup["variants"]!["ddlSha256"] = "another";
                    break;
                case "overlay":
                    setup["variants"]!["overlay"]!.AsArray().RemoveAt(4);
                    break;
                case "seed":
                    data["seed"] = 1;
                    break;
                case "window":
                    data["windows"]![4]!["minChangeVersion"] = 1;
                    break;
                case "claimed subjects":
                    data["claims"]![1]!["resolvedSubjects"]!["Student"] = 50_000;
                    break;
                case "rows":
                    data["tables"]![0]!["rows"] = 1;
                    break;
                case "table missing":
                    data["tables"]!.AsArray().RemoveAt(0);
                    break;
                case "policy":
                    setup["policies"]![0] = "another";
                    break;
            }
        });

        await RefusesAsync(reason, other);
    }

    [TestCase("other table")]
    [TestCase("other state")]
    [TestCase("index missing")]
    [TestCase("variant missing")]
    [TestCase("unknown part")]
    public async Task It_refuses_inserts_that_did_not_start_from_the_setup(string difference)
    {
        string other = await ChangedAsync(
            await SmokeAsync(),
            "mssql-170/write-setup-StudentSchoolAssociation.json",
            setup =>
            {
                JsonNode pinned = setup["pinnedState"]!;
                switch (difference)
                {
                    case "other table":
                        setup["table"] = "Contact";
                        break;
                    case "other state":
                        pinned["Baseline"]![1]!["state"] = "rows 2";
                        break;
                    case "index missing":
                        pinned["Candidate"]!.AsArray().RemoveAt(pinned["Candidate"]!.AsArray().Count - 1);
                        break;
                    case "variant missing":
                        pinned.AsObject().Remove("Candidate");
                        break;
                    case "unknown part":
                        setup["note"] = "x";
                        break;
                }
            }
        );

        await RefusesAsync(difference == "unknown part" ? "cannot be read" : "did not start from", other);
    }

    [TestCase(Probe, "sample missing", "20 scheduled pairs in order")]
    [TestCase(Probe, "faster", "do not give its result")]
    [TestCase(Probe, "other result", "has the result 7")]
    [TestCase(Probe, "other statement", "shape and statement")]
    [TestCase(Write, "sample missing", "20 scheduled pairs in order")]
    [TestCase(Write, "other rows", "has the result 7")]
    [TestCase(Write, "other statement", "shape and statement")]
    public async Task It_refuses_samples_that_were_changed_even_if_every_hash_is_right(
        string shapeId,
        string difference,
        string reason
    )
    {
        string directory = Copy(await SmokeAsync());
        string file = PerfShapeArtifact.FileOf(ReadDecisions.Mssql170, shapeId);
        string path = Path.Combine(directory, file);
        List<string> lines = [.. ShapeArtifactTests.Lines(path)];
        if (difference == "sample missing")
        {
            lines.RemoveAt(5);
        }

        for (int index = 0; index < lines.Count; index++)
        {
            JsonNode line = JsonNode.Parse(lines[index])!;
            JsonNode? sample = line["sample"]?["evidence"] ?? line["sample"];
            if (difference == "faster" && (string?)line["execution"]?["variant"] == "Candidate")
            {
                sample!["elapsedMs"] = 1;
            }
            else if (difference == "other result" && sample is not null)
            {
                sample["result"]!["value"] = 7;
            }
            else if (difference == "other rows" && sample is not null)
            {
                sample["insertedRows"] = 7;
            }
            else if (difference == "other statement" && line["header"] is { } header)
            {
                header["sql"] = "SELECT 1";
            }

            if (difference == "other result" && line["result"] is { } result)
            {
                result["resultValue"] = 7;
            }
            else if (difference == "other rows" && line["result"] is { } inserted)
            {
                inserted["insertedRows"] = 7;
            }

            lines[index] = line.ToJsonString(PerfShapeArtifact.Json);
        }

        ShapeArtifactTests.Write(path, lines);
        await RehashAsync(directory, file);

        await RefusesAsync(reason, directory);
    }

    [TestCase("writes")]
    [TestCase("reads")]
    [TestCase("storage")]
    [TestCase("size")]
    public async Task It_refuses_a_manifest_whose_decision_its_samples_do_not_give(string difference)
    {
        string directory = await ChangedAsync(_passed[1], "manifest.json", manifest =>
        {
            JsonNode decision = manifest["decision"]!;
            switch (difference)
            {
                case "writes":
                    decision["writes"] = "Failed";
                    break;
                case "reads":
                    decision["reads"] = "ReviewRequired";
                    break;
                case "storage":
                    decision["storagePassed"] = false;
                    break;
                case "size":
                    decision["storage"]![0]!["addedIndexSize"] = 200;
                    decision["storage"]![0]!["ratio"] = 0.2;
                    break;
            }
        });

        await RefusesAsync("do not give the decision in its manifest", directory);
    }

    /// <summary>
    /// Copies a package and changes one of its files, with a manifest that says so.
    /// </summary>
    private static async Task<string> ChangedAsync(string source, string file, Action<JsonNode> change)
    {
        string directory = Copy(source);
        string path = Path.Combine(directory, file);
        JsonNode root = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        change(root);
        await File.WriteAllTextAsync(path, root.ToJsonString(PerfShapeArtifact.IndentedJson));
        if (file != "manifest.json")
        {
            await RehashAsync(directory, file);
        }

        return directory;
    }

    private static async Task RehashAsync(string directory, string file)
    {
        string path = Path.Combine(directory, "manifest.json");
        JsonNode manifest = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        byte[] bytes = await File.ReadAllBytesAsync(Path.Combine(directory, file));
        JsonNode entry = manifest["files"]!.AsArray().Single(entry => (string)entry!["path"]! == file)!;
        entry["bytes"] = bytes.Length;
        entry["sha256"] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        await File.WriteAllTextAsync(path, manifest.ToJsonString(PerfShapeArtifact.IndentedJson));
    }

    /// <summary>
    /// A package keeps its name, so a copy goes into another directory.
    /// </summary>
    private static string Copy(string source)
    {
        string target = Path.Combine(
            Path.GetDirectoryName(source)!,
            Guid.NewGuid().ToString("N"),
            Path.GetFileName(source)
        );
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string copy = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
        }

        return target;
    }
}
