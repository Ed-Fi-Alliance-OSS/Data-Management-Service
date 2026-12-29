// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;
using EdFi.DataManagementService.Performance.TrackedIndex.Measurement;
using FluentAssertions;

namespace EdFi.DataManagementService.Performance.Harness.Tests.Unit.Measurement;

internal static class WriteDecisions
{
    public const long BatchRows = 100_000;

    public static readonly PerfReadConfiguration Postgresql = new(PerfProvider.Postgresql, null);
    public static readonly PerfReadConfiguration Mssql160 = new(PerfProvider.Mssql, 160);
    public static readonly PerfReadConfiguration Mssql170 = new(PerfProvider.Mssql, 170);

    public static readonly PerfTrackedWriteShape Shape = PerfTrackedChangeIndexScenarios.WriteShapes[0];

    /// <summary>
    /// A shape whose every pair has the given ratio, over a baseline of 100 ms.
    /// </summary>
    public static PerfWriteShapeDecision Decide(
        PerfReadConfiguration configuration,
        double ratio,
        PerfTrackedWriteShape? shape = null,
        long rows = BatchRows
    ) => PerfWriteShapeDecision.Decide(configuration, shape ?? Shape, new([Attempt(1, Times(ratio), rows)]));

    public static Func<PerfScheduledExecution, double> Times(double ratio) =>
        execution => execution.Variant == PerfVariant.Candidate ? 100 * ratio : 100;

    // Half of either variant's samples take twice as long as the others.
    public static double Noisy(PerfScheduledExecution execution) => execution.Pair % 2 == 0 ? 100 : 200;

    public static PerfPairedAttempt<PerfWriteObservation> Attempt(
        int attempt,
        Func<PerfScheduledExecution, double> elapsedMs,
        long rows = BatchRows
    ) =>
        PairedSamples.Attempt(attempt, elapsedMs, execution => new PerfWriteObservation(
            execution.Variant,
            rows,
            500
        ));

    public static List<PerfWriteShapeDecision> Matrix(
        PerfReadConfiguration configuration,
        params PerfWriteShapeDecision[] replacements
    ) =>
        [
            .. PerfTrackedChangeIndexScenarios.WriteShapes.Select(shape =>
                Array.Find(replacements, replacement => replacement.Shape == shape)
                ?? Decide(configuration, 1.5, shape)
            ),
        ];

    public static PerfWriteMatrixDecision DecideMatrix(
        PerfReadConfiguration configuration,
        IReadOnlyList<PerfWriteShapeDecision> shapes,
        PerfTrackedChangeIndexSeedContract? contract = null
    ) =>
        PerfWriteMatrixDecision.Decide(
            configuration,
            contract ?? PerfTrackedChangeIndexSeedContract.Full,
            ReadDecisions.Expectations,
            shapes
        );

    public static PerfTrackedChangeWriteSample Sample(
        string shapeId,
        PerfVariant variant,
        double elapsedMs
    ) =>
        new(
            new PerfTrackedChangeWriteEvidence(
                shapeId,
                variant,
                "INSERT",
                elapsedMs,
                BatchRows,
                500,
                "plan",
                null
            ),
            1_000
        );
}

[TestFixture]
public class Given_The_Write_Decision_Of_One_Shape
{
    [Test]
    public void It_passes_up_to_and_including_the_ceiling_of_each_provider()
    {
        Status(WriteDecisions.Postgresql, 0.9).Should().Be(PerfWriteStatus.Passed);
        Status(WriteDecisions.Postgresql, 1.85).Should().Be(PerfWriteStatus.Passed);
        Status(WriteDecisions.Postgresql, 1.8501).Should().Be(PerfWriteStatus.Failed);
        foreach (PerfReadConfiguration mssql in new[] { WriteDecisions.Mssql160, WriteDecisions.Mssql170 })
        {
            Status(mssql, 2).Should().Be(PerfWriteStatus.Passed);
            Status(mssql, 2.0001).Should().Be(PerfWriteStatus.Failed);
        }

        static PerfWriteStatus Status(PerfReadConfiguration configuration, double ratio) =>
            WriteDecisions.Decide(configuration, ratio).Status;
    }

    [Test]
    public void It_decides_by_the_rerun_of_a_noisy_comparison()
    {
        Decide(WriteDecisions.Times(1.2)).Status.Should().Be(PerfWriteStatus.Passed);
        Decide(WriteDecisions.Times(1.9)).Status.Should().Be(PerfWriteStatus.Failed);

        static PerfWriteShapeDecision Decide(Func<PerfScheduledExecution, double> rerun) =>
            PerfWriteShapeDecision.Decide(
                WriteDecisions.Postgresql,
                WriteDecisions.Shape,
                new([WriteDecisions.Attempt(1, WriteDecisions.Noisy), WriteDecisions.Attempt(2, rerun)])
            );
    }

    [Test]
    public void It_is_blocked_when_the_rerun_is_noisy_too_whatever_its_ratio()
    {
        foreach (double ratio in new[] { 1.0, 10.0 })
        {
            PerfWriteShapeDecision
                .Decide(
                    WriteDecisions.Postgresql,
                    WriteDecisions.Shape,
                    new([Noisy(1, ratio), Noisy(2, ratio)])
                )
                .Status.Should()
                .Be(PerfWriteStatus.Blocked);
        }

        static PerfPairedAttempt<PerfWriteObservation> Noisy(int attempt, double ratio) =>
            WriteDecisions.Attempt(attempt, execution =>
                WriteDecisions.Noisy(execution) * WriteDecisions.Times(ratio)(execution)
            );
    }

    [Test]
    public void It_refuses_samples_of_the_other_variant_or_of_other_batches()
    {
        Refuse(
            execution => new PerfWriteObservation(PerfVariant.Baseline, WriteDecisions.BatchRows, 500),
            "other variant"
        );
        Refuse(
            execution => new PerfWriteObservation(execution.Variant, execution.Pair == 7 ? 9 : 10, 500),
            "different numbers of rows"
        );

        static void Refuse(Func<PerfScheduledExecution, PerfWriteObservation> value, string reason) =>
            FluentActions
                .Invoking(() =>
                    PerfWriteShapeDecision.Decide(
                        WriteDecisions.Postgresql,
                        WriteDecisions.Shape,
                        new([PairedSamples.Attempt(1, _ => 100, value)])
                    )
                )
                .Should()
                .Throw<PerfObservationException>()
                .WithMessage($"*{reason}*");
    }
}

[TestFixture]
public class Given_The_Paired_Measurement_Of_A_Write_Shape
{
    [TestCase(false, 1)]
    [TestCase(true, 2)]
    public async Task It_restores_and_inserts_once_for_every_execution_and_records_the_measured_ones(
        bool isNoisy,
        int attempts
    )
    {
        PerfScheduledExecution[] scheduled =
        [
            .. Enumerable.Range(1, attempts).SelectMany(PerfPairedProtocol.Schedule),
        ];
        List<PerfVariant> inserted = [];
        List<PerfScheduledExecution> recorded = [];

        PerfWriteShapeDecision decision = await PerfWriteShapeDecision.MeasureAsync(
            WriteDecisions.Mssql170,
            WriteDecisions.Shape,
            variant =>
            {
                double elapsedMs = isNoisy
                    ? WriteDecisions.Noisy(scheduled[inserted.Count])
                    : WriteDecisions.Times(1.5)(scheduled[inserted.Count]);
                inserted.Add(variant);
                return Task.FromResult(WriteDecisions.Sample(WriteDecisions.Shape.Id, variant, elapsedMs));
            },
            (execution, sample) =>
            {
                // Each sample is stored before the next insert starts.
                execution.Should().Be(scheduled[inserted.Count - 1]);
                sample.Evidence.Variant.Should().Be(execution.Variant);
                recorded.Add(execution);
                return Task.CompletedTask;
            }
        );

        inserted.Should().Equal(scheduled.Select(execution => execution.Variant));
        recorded.Should().Equal(scheduled.Where(execution => !execution.IsWarmUp));
        decision.Status.Should().Be(isNoisy ? PerfWriteStatus.Blocked : PerfWriteStatus.Passed);
        decision.InsertedRows.Should().Be(WriteDecisions.BatchRows);
    }

    [Test]
    public async Task It_refuses_a_sample_of_another_shape_after_recording_it()
    {
        int recorded = 0;

        await FluentActions
            .Awaiting(() =>
                PerfWriteShapeDecision.MeasureAsync(
                    WriteDecisions.Mssql170,
                    WriteDecisions.Shape,
                    variant =>
                        Task.FromResult(
                            WriteDecisions.Sample(
                                // Only the first measured sample is of another shape.
                                recorded == 0
                                    ? WriteDecisions.Shape.Id
                                    : PerfTrackedChangeIndexScenarios.WriteShapes[1].Id,
                                variant,
                                100
                            )
                        ),
                    (_, _) => Task.FromResult(recorded++)
                )
            )
            .Should()
            .ThrowAsync<PerfObservationException>()
            .WithMessage("*was given a sample of 'KeyChange-StudentSchoolAssociation'*");

        recorded.Should().Be(2);
    }
}

[TestFixture]
public class Given_The_Write_Decision_Of_The_Matrix
{
    [Test]
    public void It_passes_ten_shapes_within_their_ceiling_in_every_configuration()
    {
        foreach (PerfReadConfiguration configuration in PerfReadConfiguration.All)
        {
            PerfWriteMatrixDecision decision = WriteDecisions.DecideMatrix(
                configuration,
                WriteDecisions.Matrix(configuration)
            );

            decision.Status.Should().Be(PerfWriteStatus.Passed);
            decision.Shapes.Should().HaveCount(10);
            decision.FloorFailures.Should().BeEmpty();
        }
    }

    [Test]
    public void It_lets_no_cheap_shape_make_up_for_an_expensive_one()
    {
        foreach (PerfTrackedWriteShape expensive in PerfTrackedChangeIndexScenarios.WriteShapes)
        {
            List<PerfWriteShapeDecision> shapes =
            [
                .. PerfTrackedChangeIndexScenarios.WriteShapes.Select(shape =>
                    WriteDecisions.Decide(WriteDecisions.Postgresql, shape == expensive ? 1.86 : 0.5, shape)
                ),
            ];

            WriteDecisions
                .DecideMatrix(WriteDecisions.Postgresql, shapes)
                .Status.Should()
                .Be(PerfWriteStatus.Failed, expensive.Id);
        }
    }

    [Test]
    public void It_is_blocked_by_noise_and_failed_by_cost_before_noise()
    {
        PerfWriteShapeDecision noisy = PerfWriteShapeDecision.Decide(
            WriteDecisions.Postgresql,
            WriteDecisions.Shape,
            new([
                WriteDecisions.Attempt(1, WriteDecisions.Noisy),
                WriteDecisions.Attempt(2, WriteDecisions.Noisy),
            ])
        );
        PerfWriteShapeDecision expensive = WriteDecisions.Decide(
            WriteDecisions.Postgresql,
            3,
            PerfTrackedChangeIndexScenarios.WriteShapes[5]
        );

        Status(noisy).Should().Be(PerfWriteStatus.Blocked);
        Status(noisy, expensive).Should().Be(PerfWriteStatus.Failed);

        static PerfWriteStatus Status(params PerfWriteShapeDecision[] replacements) =>
            WriteDecisions
                .DecideMatrix(
                    WriteDecisions.Postgresql,
                    WriteDecisions.Matrix(WriteDecisions.Postgresql, replacements)
                )
                .Status;
    }

    [Test]
    public void It_never_passes_data_below_the_floor()
    {
        PerfTrackedChangeIndexSeedContract smoke = PerfTrackedChangeIndexSeedContract.Smoke;
        List<PerfWriteShapeDecision> shapes =
        [
            .. PerfTrackedChangeIndexScenarios.WriteShapes.Select(shape =>
                WriteDecisions.Decide(WriteDecisions.Postgresql, 1, shape, smoke.WriteBatchRows)
            ),
        ];

        PerfWriteMatrixDecision decision = WriteDecisions.DecideMatrix(
            WriteDecisions.Postgresql,
            shapes,
            smoke
        );

        decision.Status.Should().Be(PerfWriteStatus.NotEvidence);
        decision.FloorFailures.Should().ContainSingle().Which.Should().Contain("40000 rows");
    }

    [Test]
    public void It_refuses_a_matrix_that_is_not_each_insert_once_in_one_configuration()
    {
        List<PerfWriteShapeDecision> complete = WriteDecisions.Matrix(WriteDecisions.Mssql160);

        Refuse([], "each of its ten inserts once");
        Refuse(complete[1..], "each of its ten inserts once");
        Refuse([.. complete, complete[0]], "each of its ten inserts once");
        Refuse([.. complete[1..], complete[1]], "each of its ten inserts once");
        Refuse(
            [.. complete[1..], WriteDecisions.Decide(WriteDecisions.Mssql170, 1.5)],
            "was measured in*170*not*160"
        );
        Refuse(
            [.. complete[1..], WriteDecisions.Decide(WriteDecisions.Mssql160, 1.5, rows: 400)],
            "inserted 400 rows, not 100000"
        );
        FluentActions
            .Invoking(() => WriteDecisions.DecideMatrix(new(PerfProvider.Mssql, 150), complete))
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage("*not a measured configuration*");

        static void Refuse(IReadOnlyList<PerfWriteShapeDecision> shapes, string reason) =>
            FluentActions
                .Invoking(() => WriteDecisions.DecideMatrix(WriteDecisions.Mssql160, shapes))
                .Should()
                .Throw<PerfObservationException>()
                .WithMessage($"*{reason}*");
    }
}
