// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;
using EdFi.DataManagementService.Performance.TrackedIndex.Measurement;
using FluentAssertions;

namespace EdFi.DataManagementService.Performance.Harness.Tests.Unit.Measurement;

/// <summary>
/// Synthetic decisions over plans that satisfy every gate unless a test says otherwise.
/// </summary>
internal static class ReadDecisions
{
    public const string ContactProbe = "view-Contact-SingleSubject";
    public const string StudentProbe = "view-Student-District";
    public const string NarrowEnrollmentDeletes = "Deletes-StudentSchoolAssociation-BothNarrow-District-Page";

    public static readonly PerfReadConfiguration Postgresql = PerfReadConfiguration.All[0];
    public static readonly PerfReadConfiguration Mssql160 = PerfReadConfiguration.All[1];
    public static readonly PerfReadConfiguration Mssql170 = PerfReadConfiguration.All[2];

    /// <summary>
    /// Expectations of data that meets the floors, with rows wherever valid data can have them.
    /// </summary>
    public static readonly PerfTrackedChangeIndexExpectations Expectations = new(
        PerfTrackedChangeIndexScenarios.ViewCells.ToDictionary(
            cell => cell.Id,
            cell => cell.Cardinality == PerfSubjectCardinality.SingleSubject ? 1L : 50_000
        ),
        PerfTrackedChangeIndexScenarios
            .EndpointCells.Select(cell =>
                KeyValuePair.Create(
                    cell.Id,
                    PerfTrackedChangeIndexSeedContract.ExpectedEmptyReason(cell) is null ? 1_000L : 0
                )
            )
            .Concat(
                PerfTrackedChangeIndexScenarios.DescriptorControlCells.Select(cell =>
                    KeyValuePair.Create(cell.Id, 1_000L)
                )
            )
            .ToDictionary(),
        new Dictionary<PerfDescriptorHistoryGroup, long>(),
        []
    );

    private static readonly IReadOnlyDictionary<string, long> _results = Expectations.StatementResults(500);

    public static PerfReadObservation Observation(
        PerfReadConfiguration configuration,
        string shapeId,
        PerfVariant variant
    ) =>
        new(
            new PerfTrackedChangeStatementResult(_results[shapeId], "hash"),
            100,
            Plan(configuration.Provider, shapeId, variant)
        );

    public static PerfTrackedChangePlan Plan(PerfProvider provider, string shapeId, PerfVariant variant)
    {
        bool isPostgresql = provider == PerfProvider.Postgresql;
        PerfReadChangesViewCell? view = PerfTrackedChangeIndexScenarios.ViewCells.SingleOrDefault(cell =>
            cell.Id == shapeId
        );
        if (view is not null)
        {
            string[] tables = view.View switch
            {
                ReadChangesAuthViewKind.Student => ["StudentSchoolAssociation"],
                ReadChangesAuthViewKind.Contact => ["StudentContactAssociation", "StudentSchoolAssociation"],
                ReadChangesAuthViewKind.Staff =>
                [
                    "StaffEducationOrganizationAssignmentAssociation",
                    "StaffEducationOrganizationEmploymentAssociation",
                ],
                _ => ["StudentEducationOrganizationResponsibilityAssociation"],
            };
            if (variant == PerfVariant.Baseline)
            {
                return new PerfTrackedChangePlan([.. tables.Select(Scan)], []);
            }

            string seek = isPostgresql ? "Index Only Scan" : "Index Seek";
            return new PerfTrackedChangePlan(
                [
                    .. PerfTrackedIndexDefinition
                        .FromOverlay(provider)
                        .Where(index => tables.Contains(index.Table))
                        .OrderBy(index => index.Table, StringComparer.Ordinal)
                        .Select(index => new PerfTrackedTableAccess(
                            index.Table,
                            "t",
                            index.Name,
                            seek,
                            [index.KeyColumns],
                            IsLookup: false,
                            Executions: 1,
                            Rows: 1
                        )),
                ],
                []
            );
        }

        string[] parts = shapeId.Split('-');
        string tracked = parts[1] == "GradeLevelDescriptor" ? "Descriptor" : parts[1];
        string live = parts[1] == "GradeLevelDescriptor" ? "dms.Descriptor" : $"edfi.{parts[1]}";
        return new PerfTrackedChangePlan(
            [Scan(tracked)],
            isPostgresql && parts[0] == "Deletes" ? [AntiJoin(PerfAntiJoinForm.Hash, live)] : []
        );
    }

    public static PerfTrackedTableAccess Scan(string table) =>
        new(table, "c", null, "Seq Scan", [], IsLookup: false, Executions: 1, Rows: 1);

    public static PerfAntiJoin AntiJoin(PerfAntiJoinForm form, string liveTable) =>
        new(form, "Anti", [liveTable], null, OuterRows: 1, RowsRemovedByJoinFilter: 0);

    public static PerfTrackedChangePlan WithAntiJoin(
        this PerfTrackedChangePlan plan,
        PerfAntiJoinForm form
    ) => plan with { AntiJoins = [.. plan.AntiJoins.Select(join => join with { Form = form })] };

    /// <summary>
    /// One decision whose candidate takes and reads the given parts of the baseline.
    /// </summary>
    public static PerfReadShapeDecision Shape(
        PerfReadConfiguration configuration,
        string shapeId,
        double elapsedRatio = 1,
        double readsRatio = 1,
        Func<PerfScheduledExecution, PerfReadObservation, PerfReadObservation>? change = null,
        Func<PerfScheduledExecution, double>[]? times = null
    )
    {
        Func<PerfScheduledExecution, double>[] attempts = times ?? [_ => 100];
        return PerfReadShapeDecision.Decide(
            configuration,
            shapeId,
            new PerfPairedComparison<PerfReadObservation>([
                .. attempts.Select(
                    (elapsed, index) =>
                        PairedSamples.Attempt(
                            index + 1,
                            execution =>
                                elapsed(execution)
                                * (execution.Variant == PerfVariant.Candidate ? elapsedRatio : 1),
                            execution =>
                            {
                                PerfReadObservation observation = Observation(
                                    configuration,
                                    shapeId,
                                    execution.Variant
                                );
                                if (execution.Variant == PerfVariant.Candidate)
                                {
                                    observation = observation with { Reads = (long)(100 * readsRatio) };
                                }

                                return change?.Invoke(execution, observation) ?? observation;
                            }
                        )
                ),
            ])
        );
    }

    /// <summary>
    /// The whole matrix, with one view probe reading half, and the given decisions in place of their own.
    /// </summary>
    public static PerfReadMatrixDecision Matrix(
        PerfReadConfiguration configuration,
        params PerfReadShapeDecision[] replacements
    ) =>
        PerfReadMatrixDecision.Decide(
            configuration,
            PerfTrackedChangeIndexSeedContract.Full,
            Expectations,
            Shapes(configuration, replacements)
        );

    public static List<PerfReadShapeDecision> Shapes(
        PerfReadConfiguration configuration,
        params PerfReadShapeDecision[] replacements
    ) =>
        [
            .. PerfTrackedChangeIndexScenarios.ShapeIds.Select(id =>
                replacements.SingleOrDefault(shape => shape.ShapeId == id)
                ?? Shape(configuration, id, readsRatio: id == StudentProbe ? 0.5 : 1)
            ),
        ];
}

[TestFixture]
public class Given_One_Shapes_Read_Decision
{
    [TestCase(1.20, false)]
    [TestCase(1.21, true)]
    public void It_fails_an_elapsed_ratio_above_the_ceiling_only(double ratio, bool fails)
    {
        foreach (string id in new[] { ReadDecisions.StudentProbe, ControlId, EmptyKeyChanges })
        {
            PerfReadShapeDecision decision = ReadDecisions.Shape(
                ReadDecisions.Mssql170,
                id,
                elapsedRatio: ratio
            );

            decision.ElapsedRatio.Should().Be(ratio);
            decision
                .Failures.Select(failure =>
                    (failure.Gate, failure.SubjectId, failure.IsKnownNarrowDeletesFlip)
                )
                .Should()
                .Equal(fails ? [(PerfReadGate.ElapsedRegression, id, false)] : [], id);
        }
    }

    [Test]
    public void It_does_not_fail_a_shape_for_reading_more()
    {
        ReadDecisions
            .Shape(ReadDecisions.Postgresql, ReadDecisions.StudentProbe, readsRatio: 3)
            .Failures.Should()
            .BeEmpty();
    }

    [TestCase(0.80, 1, true)]
    [TestCase(0.81, 1, false)]
    [TestCase(1, 0.80, true)]
    [TestCase(1, 0.81, false)]
    public void It_finds_a_benefit_of_at_least_20_percent_in_time_or_reads(
        double elapsedRatio,
        double readsRatio,
        bool shows
    )
    {
        ReadDecisions
            .Shape(ReadDecisions.Postgresql, ReadDecisions.StudentProbe, elapsedRatio, readsRatio)
            .ShowsBenefit.Should()
            .Be(shows);
    }

    [TestCase(ReadDecisions.NarrowEnrollmentDeletes)]
    [TestCase(ControlId)]
    public void It_finds_no_benefit_outside_the_view_probes(string shapeId)
    {
        ReadDecisions
            .Shape(ReadDecisions.Postgresql, shapeId, elapsedRatio: 0.1, readsRatio: 0.1)
            .ShowsBenefit.Should()
            .BeFalse();
    }

    [Test]
    public void It_blocks_on_a_noisy_rerun_without_deciding_anything_from_its_times()
    {
        PerfReadShapeDecision decision = ReadDecisions.Shape(
            ReadDecisions.Postgresql,
            ReadDecisions.StudentProbe,
            elapsedRatio: 0.1,
            readsRatio: 0.1,
            times: [PairedSamples.Noisy, PairedSamples.Noisy]
        );

        decision.ShowsBenefit.Should().BeFalse();
        decision.Failures.Should().ContainSingle();
        decision.Failures[0].Gate.Should().Be(PerfReadGate.Noise);
        decision.Failures[0].Detail.Should().Be("0.333 then 0.333");
    }

    [Test]
    public void It_decides_times_from_a_quiet_rerun_and_keeps_the_noisy_attempt()
    {
        PerfReadShapeDecision decision = ReadDecisions.Shape(
            ReadDecisions.Postgresql,
            ReadDecisions.StudentProbe,
            times:
            [
                execution =>
                    PairedSamples.Noisy(execution) * (execution.Variant == PerfVariant.Candidate ? 5 : 1),
                PairedSamples.Quiet,
            ]
        );

        decision.Comparison.Attempts[0].MedianRatio(o => o.ElapsedMs).Should().Be(5);
        decision.ElapsedRatio.Should().Be(1);
        decision.Failures.Should().BeEmpty();
    }

    [TestCase("Deletes-StudentSchoolAssociation-BothNarrow-District-Page", true)]
    [TestCase("Deletes-StudentContactAssociation-BothNarrow-SingleSubject-Count", true)]
    [TestCase("Deletes-StudentSchoolAssociation-BothFull-District-Page", false)]
    [TestCase("Deletes-Contact-BothNarrow-District-Page", false)]
    [TestCase("Deletes-GradeLevelDescriptor-NamespaceBased-BothNarrow-Page", false)]
    public void It_tells_the_known_narrow_deletes_flip_from_any_other(string shapeId, bool isKnown)
    {
        PerfReadShapeDecision decision = ReadDecisions.Shape(
            ReadDecisions.Postgresql,
            shapeId,
            elapsedRatio: 5,
            change: Flip(execution => execution.Variant == PerfVariant.Candidate)
        );

        decision
            .Failures.Select(failure => (failure.Gate, failure.IsKnownNarrowDeletesFlip))
            .Should()
            .Equal((PerfReadGate.AcquiredPerRowAntiJoin, isKnown), (PerfReadGate.ElapsedRegression, isKnown));
        decision.Failures.Should().OnlyContain(failure => failure.SubjectId == shapeId);
        decision.Failures[0].Detail.Should().Be("20 of 20 pairs");
    }

    [Test]
    public void It_does_not_call_a_slow_shape_the_known_flip_without_the_plan()
    {
        ReadDecisions
            .Shape(ReadDecisions.Postgresql, ReadDecisions.NarrowEnrollmentDeletes, elapsedRatio: 5)
            .Failures.Should()
            .ContainSingle()
            .Which.IsKnownNarrowDeletesFlip.Should()
            .BeFalse();
    }

    [Test]
    public void It_finds_a_flip_in_a_single_pair_even_of_the_attempt_that_was_too_noisy()
    {
        ReadDecisions
            .Shape(
                ReadDecisions.Postgresql,
                ReadDecisions.NarrowEnrollmentDeletes,
                change: Flip(execution =>
                    execution is { Attempt: 1, Pair: 7, Variant: PerfVariant.Candidate }
                ),
                times: [PairedSamples.Noisy, PairedSamples.Quiet]
            )
            .Failures.Should()
            .ContainSingle()
            .Which.Detail.Should()
            .Be("1 of 40 pairs");
    }

    // Which pairs flip in the noisy first attempt and in the quiet one that decides.
    [TestCase(1, 0, false, TestName = "It_reviews_a_regression_when_only_the_noisy_attempt_flipped")]
    [TestCase(20, 0, false, TestName = "It_reviews_a_regression_when_the_whole_noisy_attempt_flipped")]
    [TestCase(20, 19, false, TestName = "It_reviews_a_regression_when_one_deciding_pair_did_not_flip")]
    [TestCase(0, 20, true, TestName = "It_explains_a_regression_when_every_deciding_pair_flipped")]
    public void It_explains_a_regression_only_by_a_flip_in_every_deciding_pair(
        int noisyFlips,
        int decidingFlips,
        bool isExplained
    )
    {
        PerfReadShapeDecision decision = ReadDecisions.Shape(
            ReadDecisions.Postgresql,
            ReadDecisions.NarrowEnrollmentDeletes,
            elapsedRatio: 1.5,
            change: Flip(execution =>
                execution.Variant == PerfVariant.Candidate
                && execution.Pair <= (execution.Attempt == 1 ? noisyFlips : decidingFlips)
            ),
            times: [PairedSamples.Noisy, PairedSamples.Quiet]
        );

        decision
            .Failures.Select(failure => (failure.Gate, failure.IsKnownNarrowDeletesFlip))
            .Should()
            .Equal(
                (PerfReadGate.AcquiredPerRowAntiJoin, true),
                (PerfReadGate.ElapsedRegression, isExplained)
            );
        decision.Failures[0].Detail.Should().Be($"{noisyFlips + decidingFlips} of 40 pairs");
        ReadDecisions
            .Matrix(ReadDecisions.Postgresql, decision)
            .Status.Should()
            .Be(isExplained ? PerfReadStatus.BlockedByKnownNarrowDeletesFlip : PerfReadStatus.ReviewRequired);
    }

    [Test]
    public void It_does_not_blame_the_candidate_for_a_form_the_baseline_has()
    {
        ReadDecisions
            .Shape(ReadDecisions.Postgresql, ReadDecisions.NarrowEnrollmentDeletes, change: Flip(_ => true))
            .Failures.Should()
            .BeEmpty();
    }

    [Test]
    public void It_names_only_indexes_a_view_probe_seeks_cleanly_in_every_candidate_sample()
    {
        ReadDecisions
            .Shape(ReadDecisions.Mssql160, ReadDecisions.ContactProbe)
            .SeekedIndexes.Should()
            .BeEquivalentTo(PlanSamples.SchoolIndex, PlanSamples.ContactIndex);

        // One sample of twenty also scans the contact index.
        ReadDecisions
            .Shape(ReadDecisions.Mssql160, ReadDecisions.ContactProbe, change: (execution, observation) =>
                execution is not { Pair: 20, Variant: PerfVariant.Candidate }
                    ? observation
                    : observation with
                    {
                        Plan = observation.Plan with
                        {
                            Accesses =
                            [
                                .. observation.Plan.Accesses,
                                observation.Plan.Accesses[0] with
                                {
                                    Operator = "Index Scan",
                                    SeekColumns = [],
                                },
                            ],
                        },
                    }
            )
            .SeekedIndexes.Should()
            .Equal(PlanSamples.SchoolIndex);
    }

    [Test]
    public void It_refuses_samples_that_do_not_belong_together()
    {
        Refuse("different results", (execution, observation) =>
            execution.Sequence != 50
                ? observation
                : observation with
                {
                    Result = observation.Result with { RowsSha256 = "other" },
                }
        );
        Refuse("read a candidate index", (execution, observation) =>
            observation with
            {
                Plan = ReadDecisions.Plan(
                    PerfProvider.Postgresql,
                    ReadDecisions.StudentProbe,
                    PerfVariant.Candidate
                ),
            }
        );
        Refuse("does not read StudentSchoolAssociation", (_, observation) =>
            observation with
            {
                Plan = new PerfTrackedChangePlan([], []),
            }
        );

        static void Refuse(
            string reason,
            Func<PerfScheduledExecution, PerfReadObservation, PerfReadObservation> change
        ) =>
            FluentActions
                .Invoking(() =>
                    ReadDecisions.Shape(ReadDecisions.Postgresql, ReadDecisions.StudentProbe, change: change)
                )
                .Should()
                .Throw<PerfObservationException>()
                .WithMessage($"*{reason}*");
    }

    [Test]
    public async Task It_records_each_measured_raw_sample_before_interpreting_it()
    {
        List<(PerfScheduledExecution Execution, string Plan)> recorded = [];
        int captured = 0;
        const string scan = """
            [{"Plan": {"Node Type": "Seq Scan", "Schema": "tracked_changes_edfi",
            "Relation Name": "StudentSchoolAssociation", "Alias": "c", "Actual Rows": 1, "Actual Loops": 1}}]
            """;

        Task<PerfReadShapeDecision> Measure(Func<int, string> planOf, string sampledShape) =>
            PerfReadShapeDecision.MeasureAsync(
                ReadDecisions.Postgresql,
                ReadDecisions.StudentProbe,
                () => Task.CompletedTask,
                _ =>
                    Task.FromResult(
                        new PerfTrackedChangeReadEvidence(
                            sampledShape,
                            10,
                            new PerfTrackedChangeStatementResult(50_000, "hash"),
                            100,
                            planOf(++captured),
                            null
                        )
                    ),
                (execution, evidence) =>
                {
                    recorded.Add((execution, evidence.ActualPlan));
                    return Task.CompletedTask;
                }
            );

        PerfReadShapeDecision decision = await Measure(_ => scan, ReadDecisions.StudentProbe);
        captured.Should().Be(50);
        recorded
            .Select(sample => sample.Execution)
            .Should()
            .Equal(PerfPairedProtocol.Schedule(1).Where(execution => !execution.IsWarmUp));
        decision.ElapsedRatio.Should().Be(1);

        // The first measured sample, the eleventh, has a plan that cannot be read.
        recorded.Clear();
        captured = 0;
        await FluentActions
            .Invoking(() => Measure(number => number == 11 ? "[{}]" : scan, ReadDecisions.StudentProbe))
            .Should()
            .ThrowAsync<Exception>();
        recorded.Should().ContainSingle().Which.Plan.Should().Be("[{}]");

        await FluentActions
            .Invoking(() => Measure(_ => scan, ReadDecisions.ContactProbe))
            .Should()
            .ThrowAsync<PerfObservationException>();
    }

    private const string ControlId = "Deletes-GradeLevelDescriptor-NamespaceBased-NoBounds-Count";
    private const string EmptyKeyChanges = "KeyChanges-Contact-NoBounds-District-Page";

    private static Func<PerfScheduledExecution, PerfReadObservation, PerfReadObservation> Flip(
        Func<PerfScheduledExecution, bool> isFlipped
    ) =>
        (execution, observation) =>
            isFlipped(execution)
                ? observation with
                {
                    Plan = observation.Plan.WithAntiJoin(PerfAntiJoinForm.PerRowJoinFilter),
                }
                : observation;
}

[TestFixture]
public class Given_The_Read_Decision_Of_A_Whole_Matrix
{
    [Test]
    public void It_passes_a_complete_matrix_in_every_configuration()
    {
        foreach (PerfReadConfiguration configuration in PerfReadConfiguration.All)
        {
            PerfReadMatrixDecision decision = ReadDecisions.Matrix(configuration);

            decision.Failures.Should().BeEmpty();
            decision.Status.Should().Be(PerfReadStatus.Passed);
            decision.Shapes.Should().HaveCount(268);
        }
    }

    [Test]
    public void It_never_accepts_smoke_data()
    {
        PerfReadMatrixDecision decision = PerfReadMatrixDecision.Decide(
            ReadDecisions.Postgresql,
            PerfTrackedChangeIndexSeedContract.Smoke,
            ReadDecisions.Expectations,
            ReadDecisions.Shapes(ReadDecisions.Postgresql)
        );

        decision.Failures.Should().ContainSingle().Which.Gate.Should().Be(PerfReadGate.WorkloadFloor);
        decision.Status.Should().Be(PerfReadStatus.NotEvidence);
    }

    [Test]
    public void It_refuses_results_of_other_data()
    {
        FluentActions
            .Invoking(() =>
                PerfReadMatrixDecision.Decide(
                    ReadDecisions.Postgresql,
                    PerfTrackedChangeIndexSeedContract.Full,
                    ReadDecisions.Expectations with
                    {
                        ResolvedSubjects = ReadDecisions.Expectations.ResolvedSubjects.ToDictionary(
                            pair => pair.Key,
                            pair => pair.Value == 1 ? 1L : 60_000
                        ),
                    },
                    ReadDecisions.Shapes(ReadDecisions.Postgresql)
                )
            )
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage("*measured over other data*");
    }

    [Test]
    public void It_refuses_missing_repeated_and_foreign_shapes()
    {
        List<PerfReadShapeDecision> complete = ReadDecisions.Shapes(ReadDecisions.Mssql160);

        Refuse(ReadDecisions.Mssql160, [.. complete.Skip(1)], "missing: [view-Student-SingleSubject]");
        Refuse(ReadDecisions.Mssql160, [.. complete, complete[0]], "once each");
        Refuse(ReadDecisions.Mssql160, [.. complete.Skip(1), complete[1]], "once each");
        Refuse(ReadDecisions.Mssql170, complete, "was measured in");
        Refuse(new PerfReadConfiguration(PerfProvider.Mssql, 150), complete, "not a measured configuration");

        static void Refuse(
            PerfReadConfiguration configuration,
            IReadOnlyList<PerfReadShapeDecision> shapes,
            string reason
        ) =>
            FluentActions
                .Invoking(() =>
                    PerfReadMatrixDecision.Decide(
                        configuration,
                        PerfTrackedChangeIndexSeedContract.Full,
                        ReadDecisions.Expectations,
                        shapes
                    )
                )
                .Should()
                .Throw<PerfObservationException>()
                .WithMessage($"*{reason}*");
    }

    [Test]
    public void It_borrows_no_benefit_from_endpoints_or_controls()
    {
        PerfReadConfiguration configuration = ReadDecisions.Postgresql;
        PerfReadMatrixDecision decision = ReadDecisions.Matrix(
            configuration,
            [
                ReadDecisions.Shape(configuration, ReadDecisions.StudentProbe),
                .. PerfTrackedChangeIndexScenarios
                    .ShapeIds.Where(id => !id.StartsWith("view-", StringComparison.Ordinal))
                    .Select(id => ReadDecisions.Shape(configuration, id, elapsedRatio: 0.1, readsRatio: 0.1)),
            ]
        );

        decision.Failures.Should().ContainSingle().Which.Gate.Should().Be(PerfReadGate.Benefit);
        decision.Status.Should().Be(PerfReadStatus.ReviewRequired);
    }

    [Test]
    public void It_needs_one_clean_probe_for_each_index_and_not_every_probe()
    {
        PerfReadConfiguration configuration = ReadDecisions.Mssql160;
        PerfReadShapeDecision single = Unseeked("view-Contact-SingleSubject");
        PerfReadShapeDecision district = Unseeked("view-Contact-District");

        ReadDecisions.Matrix(configuration, district).Status.Should().Be(PerfReadStatus.Passed);

        PerfReadMatrixDecision neither = ReadDecisions.Matrix(configuration, single, district);
        neither.Failures.Should().ContainSingle();
        neither.Failures[0].Gate.Should().Be(PerfReadGate.SeekUse);
        neither.Failures[0].SubjectId.Should().Be(PlanSamples.ContactIndex);
        neither.Status.Should().Be(PerfReadStatus.ReviewRequired);

        PerfReadShapeDecision Unseeked(string shapeId) =>
            ReadDecisions.Shape(configuration, shapeId, change: (_, observation) =>
                observation with
                {
                    Plan = observation.Plan with
                    {
                        Accesses =
                        [
                            ReadDecisions.Scan("StudentContactAssociation"),
                            .. observation.Plan.Accesses.Skip(1),
                        ],
                    },
                }
            );
    }

    [Test]
    public void It_blocks_on_the_known_flip_and_returns_anything_else_for_review()
    {
        PerfReadConfiguration configuration = ReadDecisions.Postgresql;
        PerfReadShapeDecision flipped = Flipped(ReadDecisions.NarrowEnrollmentDeletes);

        PerfReadMatrixDecision known = ReadDecisions.Matrix(configuration, flipped);
        known.Status.Should().Be(PerfReadStatus.BlockedByKnownNarrowDeletesFlip);
        known
            .Failures.Select(failure => failure.SubjectId)
            .Should()
            .Equal(ReadDecisions.NarrowEnrollmentDeletes, ReadDecisions.NarrowEnrollmentDeletes);

        PerfReadMatrixDecision mixed = ReadDecisions.Matrix(
            configuration,
            flipped,
            Flipped("Deletes-Contact-BothNarrow-District-Page")
        );
        mixed.Status.Should().Be(PerfReadStatus.ReviewRequired);
        mixed.Failures.Should().HaveCount(4);
        mixed.Failures.Count(failure => failure.IsKnownNarrowDeletesFlip).Should().Be(2);

        PerfReadShapeDecision Flipped(string shapeId) =>
            ReadDecisions.Shape(configuration, shapeId, elapsedRatio: 5, change: (execution, observation) =>
                execution.Variant == PerfVariant.Baseline
                    ? observation
                    : observation with
                    {
                        Plan = observation.Plan.WithAntiJoin(PerfAntiJoinForm.PerRowJoinFilter),
                    }
            );
    }

    [Test]
    public void It_combines_the_three_configurations_by_the_worst_one()
    {
        PerfReadMatrixDecision postgresql = ReadDecisions.Matrix(ReadDecisions.Postgresql);
        PerfReadMatrixDecision mssql160 = ReadDecisions.Matrix(ReadDecisions.Mssql160);
        PerfReadMatrixDecision mssql170 = ReadDecisions.Matrix(ReadDecisions.Mssql170);
        PerfReadMatrixDecision slow170 = ReadDecisions.Matrix(
            ReadDecisions.Mssql170,
            ReadDecisions.Shape(
                ReadDecisions.Mssql170,
                ReadDecisions.NarrowEnrollmentDeletes,
                elapsedRatio: 1.3
            )
        );

        PerfReadMatrixDecision.Combine([mssql170, postgresql, mssql160]).Should().Be(PerfReadStatus.Passed);
        PerfReadMatrixDecision
            .Combine([postgresql, mssql160, slow170])
            .Should()
            .Be(PerfReadStatus.ReviewRequired);
        Refuse(postgresql, mssql160);
        Refuse(postgresql, mssql160, mssql160);
        Refuse(postgresql, mssql160, mssql170, mssql170);

        static void Refuse(params PerfReadMatrixDecision[] decisions) =>
            FluentActions
                .Invoking(() => PerfReadMatrixDecision.Combine(decisions))
                .Should()
                .Throw<PerfObservationException>();
    }
}

[TestFixture]
public class Given_The_Required_Coverage_Of_A_Plan
{
    [Test]
    public void It_accepts_a_covering_plan_of_every_shape_and_refuses_an_empty_one()
    {
        foreach (PerfProvider provider in Enum.GetValues<PerfProvider>())
        {
            foreach (string id in PerfTrackedChangeIndexScenarios.ShapeIds)
            {
                PerfTrackedChangePlanCoverage.Require(
                    provider,
                    id,
                    ReadDecisions.Plan(provider, id, PerfVariant.Baseline)
                );
                Refuse(provider, id, new PerfTrackedChangePlan([], []));
            }
        }
    }

    [Test]
    public void It_requires_exactly_the_anti_join_a_postgresql_statement_has()
    {
        const string deletes = ReadDecisions.NarrowEnrollmentDeletes;
        PerfTrackedChangePlan plan = ReadDecisions.Plan(
            PerfProvider.Postgresql,
            deletes,
            PerfVariant.Baseline
        );

        Refuse(PerfProvider.Postgresql, deletes, plan with { AntiJoins = [] });
        Refuse(
            PerfProvider.Postgresql,
            deletes,
            plan with
            {
                AntiJoins = [.. plan.AntiJoins, .. plan.AntiJoins],
            }
        );
        Refuse(
            PerfProvider.Postgresql,
            deletes,
            plan with
            {
                AntiJoins = [ReadDecisions.AntiJoin(PerfAntiJoinForm.Hash, "dms.Descriptor")],
            }
        );
        Refuse(PerfProvider.Postgresql, deletes.Replace("Deletes", "KeyChanges"), plan);
    }

    [Test]
    public void It_requires_every_tracked_table_of_a_view_and_a_shape_of_the_matrix()
    {
        PerfTrackedChangePlan plan = ReadDecisions.Plan(
            PerfProvider.Mssql,
            ReadDecisions.ContactProbe,
            PerfVariant.Candidate
        );

        Refuse(PerfProvider.Mssql, ReadDecisions.ContactProbe, plan with { Accesses = [plan.Accesses[0]] });
        Refuse(PerfProvider.Mssql, "view-Unknown", plan);
    }

    private static void Refuse(PerfProvider provider, string shapeId, PerfTrackedChangePlan plan) =>
        FluentActions
            .Invoking(() => PerfTrackedChangePlanCoverage.Require(provider, shapeId, plan))
            .Should()
            .Throw<PerfObservationException>();
}
