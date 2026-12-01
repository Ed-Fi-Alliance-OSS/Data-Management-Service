// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.Harness.Results;
using FluentAssertions;

namespace EdFi.DataManagementService.Performance.Harness.Tests.Unit.Results;

internal static class ComparisonAssertions
{
    public static void ShouldBeInvalidBecause(this PerfBenchmarkComparisonResult result, string fragment)
    {
        result.Result.Should().Be(PerfBenchmarkComparisonResult.Invalid);
        result.ExitCode.Should().Be(2);
        result.QualificationEligible.Should().BeFalse();
        result.InvalidReasons.Should().Contain(reason => reason.Contains(fragment));
    }

    public static void ShouldBeValid(this PerfBenchmarkComparisonResult result)
    {
        result.InvalidReasons.Should().BeEmpty();
        result.ExitCode.Should().Be(0);
    }

    public static PerfBenchmarkScenarioComparison Scenario(
        this PerfBenchmarkComparisonResult result,
        string scenario
    ) => result.Scenarios.Single(entry => entry.ScenarioId == scenario);

    public static PerfBenchmarkSizing Sizing(this PerfBenchmarkComparisonResult result, string scenario) =>
        result.Sizing!.Single(entry => entry.ScenarioId == scenario);
}

// ---------------------------------------------------------------- verdicts

[TestFixture]
public class Given_Same_Build_Pairs_Within_Threshold
{
    private PerfBenchmarkComparisonResult _result = null!;

    [SetUp]
    public void Setup()
    {
        ComparisonBuilder builder = new() { Purpose = PerfBenchmarkComparison.Calibration };
        builder.CandidateRatios[ComparisonBuilder.ZeroSmall] = [1.02m, 0.98m, 1.01m, 0.99m, 1.03m];
        _result = builder.Compare();
    }

    [Test]
    public void It_is_acceptable_with_exit_code_0()
    {
        _result.ShouldBeValid();
        _result.Result.Should().Be(PerfBenchmarkComparisonResult.Acceptable);
        _result.Scenarios.Should().HaveCount(7).And.OnlyContain(scenario => !scenario.Flagged);
    }

    [Test]
    public void It_emits_a_calibration_block_with_thresholds_derived_from_the_median_deviation()
    {
        _result.Calibration.Should().NotBeNull();
        _result.Calibration!.MedianDeviations[ComparisonBuilder.ZeroSmall].Should().Be(0.02m);
        _result.Calibration.Spreads[ComparisonBuilder.ZeroSmall].Should().Be(0.03m);
        _result.Calibration.DerivedThresholds[ComparisonBuilder.ZeroSmall].Should().Be(0.05m);
        _result.Calibration.DerivedThresholds[ComparisonBuilder.Write].Should().Be(0.05m);
    }

    [Test]
    public void It_rounds_a_derived_threshold_up_to_a_whole_percent()
    {
        ComparisonBuilder builder = new() { Purpose = PerfBenchmarkComparison.Calibration };
        builder.CandidateRatios[ComparisonBuilder.Write] = [1.031m, 0.969m, 1.031m, 1m, 1m];

        builder.Compare().Calibration!.DerivedThresholds[ComparisonBuilder.Write].Should().Be(0.07m);
    }

    [Test]
    public void It_records_the_observed_fingerprint_and_labels_the_profile_uncalibrated()
    {
        _result.Calibration!.Fingerprint.CpuModel.Should().Be("Example CPU");
        _result.Labels.Should().Contain(PerfBenchmarkComparisonResult.UncalibratedLabel);
    }
}

/// <summary>
/// The per-pair p50 ratios of the round-4 calibration runs (DMS-1019 evidence archive). The
/// verdict flags the median of these ratios, so one disturbed pair must not set the threshold;
/// when a majority of pairs move, the median moves and the threshold follows.
/// </summary>
[TestFixture]
public class Given_A_Calibration_Whose_Spread_Comes_From_Disturbed_Pairs
{
    // PostgreSQL offset-zero/25: one pair at 1.106. The worst-pair rule derived 22%.
    [TestCase(new[] { 1.001, 1.012, 1.006, 1.024, 1.106 }, 0.05)]
    // SQL Server offset-zero/25: one pair at 1.097. The worst-pair rule derived 20%.
    [TestCase(new[] { 1.097, 0.959, 1.020, 1.005, 1.029 }, 0.06)]
    // PostgreSQL write: two pairs at 1.304 and 1.189 and one at 0.86, so the median moves.
    // The worst-pair rule derived 61%.
    [TestCase(new[] { 0.86, 0.988, 0.977, 1.304, 1.189 }, 0.28)]
    public void It_derives_the_threshold_from_the_median_deviation(double[] ratios, double expected)
    {
        ComparisonBuilder builder = new() { Purpose = PerfBenchmarkComparison.Calibration };
        builder.CandidateRatios[ComparisonBuilder.ZeroSmall] = [.. ratios.Select(ratio => (decimal)ratio)];

        builder
            .Compare()
            .Calibration!.DerivedThresholds[ComparisonBuilder.ZeroSmall]
            .Should()
            .Be((decimal)expected);
    }
}

[TestFixture]
public class Given_A_Candidate_Slower_In_One_Scenario
{
    [Test]
    public void It_flags_only_that_scenario_by_the_median_of_pair_ratios()
    {
        ComparisonBuilder builder = new();
        builder.CandidateRatios[ComparisonBuilder.DeepLarge] = [1.30m, 1.02m, 1.31m, 1.29m, 1.01m];

        PerfBenchmarkComparisonResult result = builder.Compare();

        result.ShouldBeValid();
        result.Result.Should().Be(PerfBenchmarkComparisonResult.SuspectedRegression);
        result
            .Scenarios.Where(scenario => scenario.Flagged)
            .Select(scenario => scenario.ScenarioId)
            .Should()
            .Equal(ComparisonBuilder.DeepLarge);
        result.Scenario(ComparisonBuilder.DeepLarge).MedianP50Ratio.Should().Be(1.29m);
        result.Calibration.Should().BeNull();
    }

    [Test]
    public void It_does_not_flag_two_slow_pairs_out_of_five()
    {
        ComparisonBuilder builder = new();
        builder.CandidateRatios[ComparisonBuilder.DeepLarge] = [1.30m, 1.01m, 1.02m, 1.31m, 1.00m];

        PerfBenchmarkComparisonResult result = builder.Compare();

        result.Result.Should().Be(PerfBenchmarkComparisonResult.Acceptable);
        result.Scenario(ComparisonBuilder.DeepLarge).MedianP50Ratio.Should().Be(1.02m);
        result.Scenario(ComparisonBuilder.DeepLarge).Spread.Should().Be(0.31m);
    }
}

/// <summary>
/// The README recommends more pairs (<c>-Pairs 10</c>) to reproduce a regression, and with an
/// even count the median is the mean of the two middle ratios.
/// </summary>
[TestFixture]
public class Given_A_Six_Pair_Candidate
{
    [Test]
    public void It_takes_the_median_as_the_mean_of_the_two_middle_ratios()
    {
        ComparisonBuilder builder = new() { CandidateCommit = new string('c', 40), Pairs = 6 };
        // Sorted: 1.01, 1.02, 1.03, 1.29, 1.30, 1.31.
        builder.CandidateRatios[ComparisonBuilder.DeepLarge] = [1.30m, 1.01m, 1.31m, 1.02m, 1.03m, 1.29m];

        PerfBenchmarkComparisonResult result = builder.Compare();

        result.ShouldBeValid();
        result.Scenario(ComparisonBuilder.DeepLarge).MedianP50Ratio.Should().Be(1.16m);
    }
}

[TestFixture]
public class Given_A_Median_Ratio_At_The_Threshold_Boundary
{
    [TestCase("1.10", false)]
    [TestCase("1.1001", true)]
    public void It_flags_only_a_ratio_strictly_above_one_plus_the_threshold(string ratio, bool flagged)
    {
        ComparisonBuilder builder = new();
        decimal value = decimal.Parse(ratio, System.Globalization.CultureInfo.InvariantCulture);
        builder.CandidateRatios[ComparisonBuilder.Write] = [value, value, value, value, value];

        builder.Compare().Scenario(ComparisonBuilder.Write).Flagged.Should().Be(flagged);
    }
}

/// <summary>
/// p95 is descriptive only: a tail-only slowdown is reported but never warns.
/// </summary>
[TestFixture]
public class Given_A_Tail_Only_Slowdown
{
    // The profile's 60 measured reads: 56 at 10 ms and 4 at 20 ms, so p50 is 10 ms and the
    // nearest-rank p95 (rank 57) is 20 ms.
    private static double[] TailHeavy => [.. Enumerable.Repeat(10.0, 56), .. Enumerable.Repeat(20.0, 4)];

    [Test]
    public void It_reports_the_p95_ratio_without_a_warning()
    {
        ComparisonBuilder builder = new();
        builder.CandidateSamples[ComparisonBuilder.ZeroSmall] = TailHeavy;

        PerfBenchmarkComparisonResult result = builder.Compare();

        result.Scenario(ComparisonBuilder.ZeroSmall).MedianP95Ratio.Should().Be(2m);
        result.Scenario(ComparisonBuilder.ZeroSmall).Flagged.Should().BeFalse();
        result.Scenario(ComparisonBuilder.ZeroSmall).Reason.Should().NotContain("p95");
        result.Result.Should().Be(PerfBenchmarkComparisonResult.Acceptable);
    }
}

[TestFixture]
public class Given_Raw_Samples
{
    [Test]
    public void It_reports_nearest_rank_p99_descriptively()
    {
        ComparisonBuilder builder = new();
        builder.CandidateSamples[ComparisonBuilder.ZeroSmall] = [.. Enumerable.Repeat(10.0, 59), 50.0];

        PerfBenchmarkScenarioComparison scenario = builder.Compare().Scenario(ComparisonBuilder.ZeroSmall);

        scenario
            .Pairs.Should()
            .AllSatisfy(pair =>
            {
                pair.CandidateP99Ms.Should().Be(50);
                pair.CandidateP95Ms.Should().Be(10);
                pair.SampleCount.Should().Be(60);
            });
        scenario.Flagged.Should().BeFalse();
    }

    [Test]
    public void It_reports_command_counts_and_read_driver_diagnostics()
    {
        PerfBenchmarkComparisonResult result = new ComparisonBuilder().Compare();

        result.Scenario(ComparisonBuilder.Write).Pairs[0].CandidateCommandCounts.Should().Be("2x200");
        result.Scenario(ComparisonBuilder.Write).Pairs[0].CandidateDriverExecuteP50Ms.Should().BeNull();
        result.Scenario(ComparisonBuilder.ZeroSmall).Pairs[0].CandidateCommandCounts.Should().Be("1");
        result.Scenario(ComparisonBuilder.ZeroSmall).Pairs[0].CandidateDriverExecuteP50Ms.Should().Be(1);
    }
}

// ---------------------------------------------------------------- conformance

[TestFixture]
public class Given_Sides_That_Ran_30_Reads_Under_A_60_Read_Profile
{
    [Test]
    public void It_is_invalid_even_though_both_sides_agree()
    {
        new ComparisonBuilder { SidesRunSmoke = true }
            .Compare()
            .ShouldBeInvalidBecause("workload conformance");
    }
}

[TestFixture]
public class Given_A_Wrong_Deep_Offset_Or_Fixture
{
    [Test]
    public void It_rejects_a_side_reporting_another_deep_offset()
    {
        new ComparisonBuilder()
            .EditSide(
                2,
                "candidate",
                side =>
                    side with
                    {
                        Side = side.Side with { Workload = side.Side.Workload with { DeepOffset = 400_000 } },
                    }
            )
            .Compare()
            .ShouldBeInvalidBecause("pair 2 candidate: workload conformance");
    }

    [Test]
    public void It_rejects_a_paging_run_on_another_fixture()
    {
        new ComparisonBuilder()
            .EditSide(
                3,
                "baseline",
                side => side with { Reads = side.Reads! with { FixtureId = "smoke-10k" } }
            )
            .Compare()
            .ShouldBeInvalidBecause("pair 3 baseline: workload conformance");
    }
}

[TestFixture]
public class Given_A_Missing_Or_Extra_Pair_Role_Position
{
    [Test]
    public void It_rejects_a_missing_side()
    {
        ComparisonBuilder builder = new();
        builder.OmittedSides.Add((3, "candidate"));

        builder.Compare().ShouldBeInvalidBecause("pair 3 candidate: the planned side is missing");
    }

    [Test]
    public void It_rejects_a_side_outside_the_plan()
    {
        ComparisonBuilder builder = new();
        builder.PlanEdits.Add(plan => plan with { Order = [.. plan.Order.Where(side => side.Pair != 5)] });

        builder.Compare().ShouldBeInvalidBecause("pair 5 baseline: the side is not in the run plan");
    }

    [Test]
    public void It_rejects_a_side_at_the_wrong_position()
    {
        new ComparisonBuilder()
            .EditSide(1, "candidate", side => side with { Side = side.Side with { Position = 1 } })
            .Compare()
            .ShouldBeInvalidBecause("pair 1 candidate: ran at position 1");
    }
}

[TestFixture]
public class Given_Non_Alternating_Order
{
    [Test]
    public void It_is_invalid()
    {
        ComparisonBuilder builder = new();
        builder.PlanEdits.Add(plan =>
            plan with
            {
                Order =
                [
                    .. plan.Order.Select(side => side with { Position = side.Role == "baseline" ? 1 : 2 }),
                ],
            }
        );

        builder.Compare().ShouldBeInvalidBecause("alternating");
    }
}

[TestFixture]
public class Given_A_Baseline_Other_Than_The_Approved_Reference
{
    [Test]
    public void It_is_invalid()
    {
        new ComparisonBuilder { BaselineCommit = new string('b', 40) }
            .Compare()
            .ShouldBeInvalidBecause("is not the approved reference");
    }
}

[TestFixture]
public class Given_A_Subject_Or_Runner_Commit_Mismatch
{
    [Test]
    public void It_rejects_a_subject_commit_other_than_the_declared_one()
    {
        new ComparisonBuilder()
            .EditSide(
                2,
                "candidate",
                side => side with { Reads = side.Reads! with { SubjectCommit = new string('e', 40) } }
            )
            .Compare()
            .ShouldBeInvalidBecause("pair 2 candidate: subject commit");
    }

    [Test]
    public void It_rejects_a_runner_commit_other_than_the_harness_commit()
    {
        new ComparisonBuilder()
            .EditSides(side => side with { Reads = side.Reads! with { RunnerCommit = new string('e', 40) } })
            .Compare()
            .ShouldBeInvalidBecause("is not the harness commit");
    }
}

[TestFixture]
public class Given_The_Smoke_Workload
{
    [Test]
    public void It_is_valid_but_never_evidence()
    {
        PerfBenchmarkComparisonResult result = new ComparisonBuilder { Smoke = true }.Compare();

        result.ShouldBeValid();
        result.Evidence.Should().BeFalse();
        result.Labels.Should().Contain(PerfBenchmarkComparisonResult.SmokeLabel);
        result.Scenario(ComparisonBuilder.Write).Pairs[0].SampleCount.Should().Be(20);
    }

    [Test]
    public void It_is_evidence_on_the_full_workload()
    {
        new ComparisonBuilder().Compare().Evidence.Should().BeTrue();
    }
}

// ---------------------------------------------------------------- required values

[TestFixture]
public class Given_Required_Values_Both_Sides_Agree_On
{
    private static IEnumerable<TestCaseData> Cases()
    {
        yield return Case(
            "Given_Both_Sides_Logging_At_Information",
            side => side with { Side = side.Side with { EffectiveLogLevel = "Information" } },
            "log level Information"
        );
        yield return Case(
            "Given_Both_Sides_Without_Published_Ownership",
            side => side with { Side = side.Side with { OwnershipPublished = false } },
            "ownership was not published"
        );
        yield return Case(
            "Given_Both_Sides_With_Pooling_Disabled_And_Ownership_Published",
            side =>
                side with
                {
                    Side = side.Side with
                    {
                        EffectiveConnection = side.Side.EffectiveConnection with { Pooling = false },
                    },
                },
            "effective connection settings"
        );
        yield return Case(
            "Given_Both_Sides_With_A_Changed_Max_Pool_Size",
            side =>
                side with
                {
                    Side = side.Side with
                    {
                        EffectiveConnection = side.Side.EffectiveConnection with { MaxPoolSize = 50 },
                    },
                },
            "effective connection settings"
        );
        yield return Case(
            "Given_Both_Sides_On_Battery",
            side => side with { Environment = side.Environment with { AcPowerOnline = false } },
            "AC power"
        );
        yield return Case(
            "Given_Both_Sides_On_A_Bind_Mount",
            side => side with { Environment = side.Environment with { StorageMountType = "bind" } },
            "bind mount"
        );
        yield return Case(
            "Given_Both_Sides_On_Tmpfs",
            side => side with { Environment = side.Environment with { StorageMountType = "tmpfs" } },
            "tmpfs"
        );
        yield return Case(
            "Given_A_Non_Windows_Platform",
            side => side with { Environment = side.Environment with { OsFamily = "Linux" } },
            "platform Linux"
        );
    }

    private static TestCaseData Case(
        string name,
        Func<PerfBenchmarkSideEvidence, PerfBenchmarkSideEvidence> edit,
        string reason
    ) => new TestCaseData(edit, reason).SetName(name);

    [TestCaseSource(nameof(Cases))]
    public void It_is_invalid_and_emits_no_calibration(
        Func<PerfBenchmarkSideEvidence, PerfBenchmarkSideEvidence> edit,
        string reason
    )
    {
        PerfBenchmarkComparisonResult result = new ComparisonBuilder
        {
            Purpose = PerfBenchmarkComparison.Calibration,
        }
            .EditSides(edit)
            .Compare();

        result.ShouldBeInvalidBecause(reason);
        result.Calibration.Should().BeNull();
    }
}

// ---------------------------------------------------------------- purpose eligibility

[TestFixture]
public class Given_A_Repeatability_Run_With_Two_Pairs_Under_A_Two_Pair_Profile
{
    [Test]
    public void It_is_not_eligible_because_of_the_hard_minimum()
    {
        ComparisonBuilder builder = new() { Purpose = PerfBenchmarkComparison.Repeatability, Pairs = 2 };
        builder.Profile = ComparisonProfiles.FrozenFor(
            builder,
            profile => profile["comparison"]!["pairs"] = 2
        );

        PerfBenchmarkComparisonResult result = builder.Compare();

        result.ShouldBeValid();
        result.QualificationEligible.Should().BeFalse();
        result.NotEligibleReasons.Should().Contain(reason => reason.Contains("at least 5"));
    }
}

[TestFixture]
public class Given_A_Repeatability_Run_With_Four_Pairs
{
    [Test]
    public void It_is_not_eligible()
    {
        ComparisonBuilder builder = new() { Purpose = PerfBenchmarkComparison.Repeatability, Pairs = 4 };
        builder.Profile = ComparisonProfiles.FrozenFor(builder);

        PerfBenchmarkComparisonResult result = builder.Compare();

        result.QualificationEligible.Should().BeFalse();
        result.NotEligibleReasons.Should().Contain(reason => reason.Contains("4 pairs"));
    }
}

/// <summary>
/// The thresholds are calibrated for the median of the profile's five pairs. One same-build
/// PostgreSQL pair measured +11.08% on the write against a 5% threshold, so a one-pair
/// candidate could report noise as a suspected regression.
/// </summary>
[TestFixture]
public class Given_A_Run_With_Fewer_Pairs_Than_The_Thresholds_Are_Calibrated_For
{
    [Test]
    public void It_rejects_a_one_pair_candidate_that_would_flag_one_noisy_ratio()
    {
        ComparisonBuilder builder = new() { CandidateCommit = new string('c', 40), Pairs = 1 };
        builder.CandidateRatios[ComparisonBuilder.Write] = [1.1108m];

        builder
            .Compare()
            .ShouldBeInvalidBecause("run plan: 1 pairs; the thresholds are calibrated for the median of 5");
    }

    [TestCase(PerfBenchmarkComparison.Candidate)]
    [TestCase(PerfBenchmarkComparison.Calibration)]
    [TestCase(PerfBenchmarkComparison.Repeatability)]
    public void It_rejects_four_pairs(string purpose)
    {
        new ComparisonBuilder
        {
            Purpose = purpose,
            Pairs = 4,
            CandidateCommit = purpose == PerfBenchmarkComparison.Candidate ? new string('c', 40) : null,
        }
            .Compare()
            .ShouldBeInvalidBecause($"so a {purpose} run needs at least that many");
    }

    [Test]
    public void It_accepts_the_calibrated_count()
    {
        new ComparisonBuilder { CandidateCommit = new string('c', 40) }
            .Compare()
            .ShouldBeValid();
    }

    [Test]
    public void It_lets_a_smoke_candidate_rehearse_with_one_pair()
    {
        new ComparisonBuilder
        {
            CandidateCommit = new string('c', 40),
            Pairs = 1,
            Smoke = true,
        }
            .Compare()
            .InvalidReasons.Should()
            .NotContain(reason => reason.Contains("calibrated for the median"));
    }

    [Test]
    public void It_still_rejects_a_smoke_detection_with_four_pairs()
    {
        new ComparisonBuilder
        {
            Purpose = PerfBenchmarkComparison.Detection,
            Pairs = 4,
            Smoke = true,
        }
            .Compare()
            .InvalidReasons.Should()
            .Contain(reason => reason.Contains("so a Detection run needs at least that many"));
    }
}

[TestFixture]
public class Given_A_Non_Candidate_Purpose_With_Different_Commits
{
    [TestCase(
        PerfBenchmarkComparison.Detection,
        TestName = "Given_A_Detection_Run_With_Different_Baseline_And_Candidate_Commits"
    )]
    [TestCase(PerfBenchmarkComparison.Sizing, TestName = "Given_A_Sizing_Run_With_Different_Commits")]
    [TestCase(
        PerfBenchmarkComparison.BoundaryProbe,
        TestName = "Given_A_Boundary_Probe_With_Different_Commits"
    )]
    public void It_is_invalid(string purpose)
    {
        new ComparisonBuilder
        {
            Purpose = purpose,
            CandidateCommit = ComparisonBuilder.OtherCommit,
            Injection = ComparisonProfiles.FrozenInjection,
        }
            .Compare()
            .ShouldBeInvalidBecause($"purpose {purpose} requires baseline = candidate");
    }
}

[TestFixture]
public class Given_A_Side_With_A_Different_Run_Id
{
    [Test]
    public void It_is_invalid_because_stale_sides_are_rejected()
    {
        new ComparisonBuilder()
            .EditSide(4, "baseline", side => side with { Side = side.Side with { RunId = "run-0000" } })
            .Compare()
            .ShouldBeInvalidBecause("pair 4 baseline: the side belongs to run run-0000");
    }

    [Test]
    public void It_rejects_a_stale_environment_file_too()
    {
        new ComparisonBuilder()
            .EditSide(
                4,
                "baseline",
                side => side with { Environment = side.Environment with { RunId = "run-0000" } }
            )
            .Compare()
            .ShouldBeInvalidBecause("environment run-0000");
    }
}

[TestFixture]
public class Given_A_Sizing_Run
{
    internal static ComparisonBuilder Sizing(
        decimal writeRatio,
        decimal readRatio = 1.20m,
        decimal factor = 0.20m
    )
    {
        // The profile's five pairs: a Sizing run with fewer is invalid (thresholds and the
        // observed increase both come from the median of comparison.pairs).
        ComparisonBuilder builder = new()
        {
            Purpose = PerfBenchmarkComparison.Sizing,
            Injection = new Dictionary<string, decimal>
            {
                [ComparisonBuilder.Write] = factor,
                [ComparisonBuilder.DemonstrationRead] = 0.20m,
            },
        };
        builder.CandidateRatios[ComparisonBuilder.Write] = [.. Enumerable.Repeat(writeRatio, builder.Pairs)];
        builder.CandidateRatios[ComparisonBuilder.DemonstrationRead] =
        [
            .. Enumerable.Repeat(readRatio, builder.Pairs),
        ];
        return builder;
    }

    [TestCase("1.00", "zero", TestName = "Given_A_Sizing_Run_Observing_Zero")]
    [TestCase("0.95", "negative", TestName = "Given_A_Sizing_Run_Observing_Negative")]
    [TestCase("1.01", "below 0.02", TestName = "Given_A_Sizing_Run_Observing_1_Percent")]
    public void It_is_inconclusive_without_a_suggestion(string ratio, string reason)
    {
        PerfBenchmarkSizing sizing = Sizing(
                decimal.Parse(ratio, System.Globalization.CultureInfo.InvariantCulture)
            )
            .Compare()
            .Sizing(ComparisonBuilder.Write);

        sizing.Status.Should().Be(PerfBenchmarkSizing.Inconclusive);
        sizing.SuggestedFactor.Should().BeNull();
        sizing.NextFactor.Should().Be(0.20m);
        sizing.Reason.Should().Contain(reason);
    }

    [Test]
    public void It_is_inconclusive_when_the_suggested_factor_exceeds_5()
    {
        PerfBenchmarkSizing sizing = Sizing(1.10m, factor: 3.0m).Compare().Sizing(ComparisonBuilder.Write);

        sizing.Status.Should().Be(PerfBenchmarkSizing.Inconclusive);
        sizing.SuggestedFactor.Should().BeNull();
        sizing.NextFactor.Should().Be(3.0m);
        sizing.Reason.Should().Contain("outside (0, 5]");
    }

    [Test]
    public void It_suggests_factor_0_40_after_observing_10_percent_at_0_20()
    {
        PerfBenchmarkSizing sizing = Sizing(1.10m).Compare().Sizing(ComparisonBuilder.Write);

        sizing.Status.Should().Be(PerfBenchmarkSizing.Adjust);
        sizing.SuggestedFactor.Should().Be(0.40m);
        sizing.NextFactor.Should().Be(0.40m);
    }

    [Test]
    public void It_reports_in_band_with_no_detection_verdict_and_no_eligibility()
    {
        PerfBenchmarkComparisonResult result = Sizing(1.20m).Compare();

        result.ShouldBeValid();
        result.Sizing(ComparisonBuilder.Write).Status.Should().Be(PerfBenchmarkSizing.InBand);
        // Sizing has its own block; the frozen detection rule judges Detection runs only.
        result.Detection.Should().BeNull();
        result.QualificationEligible.Should().BeFalse();
        result.NotEligibleReasons.Should().Contain(reason => reason.Contains("diagnostic"));
    }
}

[TestFixture]
public class Given_Detection_And_Repeatability_Eligibility
{
    internal static ComparisonBuilder Eligible(
        string purpose,
        IReadOnlyDictionary<string, decimal>? injection = null,
        int pairs = 5,
        bool smoke = false
    )
    {
        ComparisonBuilder builder = new()
        {
            Purpose = purpose,
            Pairs = pairs,
            Smoke = smoke,
            Injection =
                injection
                ?? (
                    purpose == PerfBenchmarkComparison.Detection
                        ? ComparisonProfiles.FrozenInjection
                        : new Dictionary<string, decimal>()
                ),
        };
        decimal[] ratios =
        [
            .. Enumerable.Repeat(purpose == PerfBenchmarkComparison.Detection ? 1.20m : 1m, pairs),
        ];
        builder.CandidateRatios[ComparisonBuilder.Write] = ratios;
        builder.CandidateRatios[ComparisonBuilder.DemonstrationRead] = ratios;
        builder.Profile = ComparisonProfiles.FrozenFor(builder);
        return builder;
    }

    [Test]
    public void It_makes_a_frozen_detection_run_eligible()
    {
        PerfBenchmarkComparisonResult result = Eligible(PerfBenchmarkComparison.Detection).Compare();

        result.ShouldBeValid();
        result.QualificationEligible.Should().BeTrue();
        result.Detection!.Passed.Should().BeTrue();
        result.Labels.Should().NotContain(PerfBenchmarkComparisonResult.UncalibratedLabel);
    }

    [Test]
    public void It_makes_a_repeatability_run_eligible()
    {
        PerfBenchmarkComparisonResult result = Eligible(PerfBenchmarkComparison.Repeatability).Compare();

        result.ShouldBeValid();
        result.QualificationEligible.Should().BeTrue();
        result.NotEligibleReasons.Should().BeEmpty();
    }

    [Test]
    public void It_makes_a_detection_run_with_non_frozen_factors_ineligible()
    {
        Eligible(
                PerfBenchmarkComparison.Detection,
                new Dictionary<string, decimal>
                {
                    [ComparisonBuilder.Write] = 0.5m,
                    [ComparisonBuilder.DemonstrationRead] = 0.4m,
                }
            )
            .Compare()
            .QualificationEligible.Should()
            .BeFalse();
    }

    [Test]
    public void It_makes_a_detection_run_injecting_one_scenario_ineligible()
    {
        PerfBenchmarkComparisonResult result = Eligible(
                PerfBenchmarkComparison.Detection,
                new Dictionary<string, decimal> { [ComparisonBuilder.Write] = 0.4m }
            )
            .Compare();

        result.QualificationEligible.Should().BeFalse();
        result
            .NotEligibleReasons.Should()
            .Contain(reason => reason.Contains("frozen detection.injectionFactors"));
    }

    [Test]
    public void It_makes_a_detection_run_with_fewer_pairs_than_the_profile_ineligible()
    {
        ComparisonBuilder builder = Eligible(PerfBenchmarkComparison.Detection);
        builder.Profile = ComparisonProfiles.FrozenFor(
            builder,
            profile => profile["comparison"]!["pairs"] = 7
        );

        PerfBenchmarkComparisonResult result = builder.Compare();

        result.QualificationEligible.Should().BeFalse();
        result.NotEligibleReasons.Should().Contain(reason => reason.Contains("at least 7"));
    }

    [Test]
    public void It_makes_a_detection_run_on_an_unfrozen_profile_ineligible()
    {
        ComparisonBuilder builder = Eligible(PerfBenchmarkComparison.Detection);
        builder.Profile = ComparisonProfiles.Provisional();

        PerfBenchmarkComparisonResult result = builder.Compare();

        result.QualificationEligible.Should().BeFalse();
        result.NotEligibleReasons.Should().Contain("the profile is not frozen");
    }

    [Test]
    public void It_makes_a_repeatability_run_with_injection_ineligible()
    {
        PerfBenchmarkComparisonResult result = Eligible(
                PerfBenchmarkComparison.Repeatability,
                ComparisonProfiles.FrozenInjection
            )
            .Compare();

        result.QualificationEligible.Should().BeFalse();
        result.NotEligibleReasons.Should().Contain("a repeatability run injects nothing");
    }

    [Test]
    public void It_makes_a_smoke_detection_run_valid_but_not_evidence()
    {
        PerfBenchmarkComparisonResult result = Eligible(PerfBenchmarkComparison.Detection, smoke: true)
            .Compare();

        result.ShouldBeValid();
        result.Evidence.Should().BeFalse();
        result.QualificationEligible.Should().BeFalse();
        result.NotEligibleReasons.Should().Contain("the smoke workload is not evidence");
    }
}

// ---------------------------------------------------------------- validity

[TestFixture]
public class Given_Invalid_Work
{
    [Test]
    public void It_is_invalid_for_a_failed_side()
    {
        new ComparisonBuilder()
            .EditSide(
                2,
                "baseline",
                side =>
                    side with
                    {
                        Side = side.Side with
                        {
                            Status = new PerfBenchmarkSideStatus(
                                PerfBenchmarkSideStatus.Failed,
                                PerfBenchmarkSideStatus.PostReadPhase,
                                "plan replay failed"
                            ),
                        },
                    }
            )
            .Compare()
            .ShouldBeInvalidBecause(
                "pair 2 baseline: the side failed in phase post-read: plan replay failed"
            );
    }

    [Test]
    public void It_is_invalid_for_a_missing_side()
    {
        ComparisonBuilder builder = new();
        builder.OmittedSides.Add((5, "baseline"));

        PerfBenchmarkComparisonResult result = builder.Compare();

        result.ShouldBeInvalidBecause("pair 5 baseline: the planned side is missing");
        result.Scenarios.Should().BeEmpty();
    }

    [Test]
    public void It_is_invalid_for_failed_read_operations()
    {
        new ComparisonBuilder()
            .EditSide(
                1,
                "candidate",
                side =>
                    side with
                    {
                        Side = side.Side with
                        {
                            ReadCells =
                            [
                                side.Side.ReadCells[0] with
                                {
                                    MeasuredCompleted = 59,
                                    MeasuredFailed = 1,
                                },
                                .. side.Side.ReadCells.Skip(1),
                            ],
                        },
                    }
            )
            .Compare()
            .ShouldBeInvalidBecause("failed read operations");
    }

    [Test]
    public void It_is_invalid_for_failed_write_operations()
    {
        new ComparisonBuilder()
            .EditSide(
                1,
                "candidate",
                side =>
                    side with
                    {
                        Side = side.Side with
                        {
                            Write = side.Side.Write with { MeasuredCompleted = 199, Failed = 1 },
                        },
                    }
            )
            .Compare()
            .ShouldBeInvalidBecause("failed write operations");
    }

    [Test]
    public void It_is_invalid_for_a_failed_write_verification()
    {
        new ComparisonBuilder()
            .EditSide(
                3,
                "candidate",
                side =>
                    side with
                    {
                        Side = side.Side with
                        {
                            Status = new PerfBenchmarkSideStatus(
                                PerfBenchmarkSideStatus.Failed,
                                PerfBenchmarkSideStatus.WritesPhase,
                                "Write verification failed: updated-other-names-total: expected 220, got 219."
                            ),
                        },
                    }
            )
            .Compare()
            .ShouldBeInvalidBecause("Write verification failed");
    }

    [Test]
    public void It_is_invalid_for_a_side_without_its_paging_run()
    {
        new ComparisonBuilder()
            .EditSide(3, "candidate", side => side with { Reads = null })
            .Compare()
            .ShouldBeInvalidBecause("the paging run's artifacts are missing");
    }

    [Test]
    public void It_is_invalid_for_a_load_error()
    {
        PerfBenchmarkComparisonInput input = new ComparisonBuilder().Build();

        PerfBenchmarkComparison
            .Compare(input with { LoadErrors = ["pair 1 baseline: unreadable artifacts: boom"] })
            .ShouldBeInvalidBecause("unreadable artifacts");
    }
}

// ---------------------------------------------------------------- consistency

[TestFixture]
public class Given_A_Mismatch
{
    private static IEnumerable<TestCaseData> Cases()
    {
        yield return Case(
            "ProfileHash",
            side => side with { Side = side.Side with { ProfileSha256 = new string('f', 64) } },
            "profile SHA-256"
        );
        yield return Case(
            "HarnessCommit",
            side => side with { Reads = side.Reads! with { RunnerCommit = new string('e', 40) } },
            "harness commit"
        );
        yield return Case(
            "Fixture",
            side =>
                side with
                {
                    Side = side.Side with { Workload = side.Side.Workload with { Fixture = "smoke-10k" } },
                },
            "fixture"
        );
        yield return Case(
            "LogLevel",
            side => side with { Side = side.Side with { EffectiveLogLevel = "Information" } },
            "log level"
        );
        yield return Case(
            "OwnershipFlag",
            side => side with { Side = side.Side with { OwnershipPublished = false } },
            "ownership-published flag"
        );
        yield return Case(
            "Instrumentation",
            side =>
                side with
                {
                    Side = side.Side with { Instrumentation = new PerfBenchmarkInstrumentation(false, true) },
                },
            "instrumentation"
        );
        yield return Fingerprint(
            "osFamily",
            side => side with { Environment = side.Environment with { OsFamily = "Linux" } }
        );
        yield return Fingerprint(
            "architecture",
            side => side with { Environment = side.Environment with { Architecture = "arm64" } }
        );
        yield return Fingerprint(
            "dotnetRuntime",
            side =>
                side with
                {
                    Reads = side.Reads! with { Host = side.Reads.Host with { DotnetVersion = "11.0.0" } },
                }
        );
        yield return Fingerprint(
            "machineFingerprint",
            side =>
                side with
                {
                    Reads = side.Reads! with { Host = side.Reads.Host with { MachineFingerprint = "other" } },
                }
        );
        yield return Fingerprint(
            "cpuModel",
            side =>
                side with
                {
                    Reads = side.Reads! with { Host = side.Reads.Host with { CpuModel = "Other CPU" } },
                }
        );
        yield return Fingerprint(
            "logicalCores",
            side =>
                side with
                {
                    Reads = side.Reads! with { Host = side.Reads.Host with { LogicalCores = 8 } },
                }
        );
        yield return Fingerprint(
            "totalMemoryBytes",
            side =>
                side with
                {
                    Reads = side.Reads! with { Host = side.Reads.Host with { TotalMemoryBytes = 1 } },
                }
        );
        yield return Fingerprint(
            "serverGc",
            side => side with { Reads = side.Reads! with { Host = side.Reads.Host with { ServerGc = true } } }
        );
        yield return Fingerprint(
            "powerPlan",
            side => side with { Environment = side.Environment with { PowerPlan = "Balanced" } }
        );
        yield return Fingerprint(
            "acPowerOnline",
            side => side with { Environment = side.Environment with { AcPowerOnline = false } }
        );
        yield return Fingerprint(
            "dockerVmCpus",
            side => side with { Environment = side.Environment with { DockerVmCpus = 4 } }
        );
        yield return Fingerprint(
            "dockerVmMemoryBytes",
            side => side with { Environment = side.Environment with { DockerVmMemoryBytes = 1 } }
        );
        yield return Fingerprint(
            "databaseCpuLimit",
            side => side with { Environment = side.Environment with { DatabaseCpuLimit = 2 } }
        );
        // The same number of CPUs, so the limit agrees, but other CPUs.
        yield return Fingerprint(
            "databaseCpuset",
            side => side with { Environment = side.Environment with { DatabaseCpuset = "4,5,6,7" } }
        );
        yield return Fingerprint(
            "databaseMemoryLimitBytes",
            side => side with { Environment = side.Environment with { DatabaseMemoryLimitBytes = 1 } }
        );
        yield return Fingerprint(
            "imageDigest",
            side =>
                side with
                {
                    Reads = side.Reads! with
                    {
                        Server = side.Reads.Server with { ImageDigest = "sha256:" + new string('8', 64) },
                    },
                }
        );
        yield return Fingerprint(
            "serverVersion",
            side =>
                side with
                {
                    Reads = side.Reads! with
                    {
                        Server = side.Reads.Server with { ServerVersion = "PostgreSQL 18.7" },
                    },
                }
        );
        yield return Fingerprint(
            "databaseSettings",
            side =>
                side with
                {
                    Reads = side.Reads! with
                    {
                        Server = side.Reads.Server with { Settings = [new PerfSetting("work_mem", "8192")] },
                    },
                }
        );
        yield return Fingerprint(
            "storageMountType",
            side => side with { Environment = side.Environment with { StorageMountType = "bind" } }
        );
        yield return Fingerprint(
            "connection",
            side =>
                side with
                {
                    Side = side.Side with
                    {
                        EffectiveConnection = side.Side.EffectiveConnection with { MaxPoolSize = 50 },
                    },
                }
        );
    }

    private static TestCaseData Case(
        string field,
        Func<PerfBenchmarkSideEvidence, PerfBenchmarkSideEvidence> edit,
        string reason
    ) => new TestCaseData(edit, reason).SetName($"Given_A_Mismatch_In_{field}");

    private static TestCaseData Fingerprint(
        string field,
        Func<PerfBenchmarkSideEvidence, PerfBenchmarkSideEvidence> edit
    ) => Case($"Fingerprint_{field}", edit, $"fingerprint field {field}");

    [TestCaseSource(nameof(Cases))]
    public void It_is_invalid(Func<PerfBenchmarkSideEvidence, PerfBenchmarkSideEvidence> edit, string reason)
    {
        new ComparisonBuilder()
            .EditSide(2, "candidate", edit)
            .Compare()
            .ShouldBeInvalidBecause($"consistency: the sides disagree on {reason}");
    }
}

[TestFixture]
public class Given_Permitted_Differences
{
    [Test]
    public void It_is_valid_and_lists_them()
    {
        PerfBenchmarkComparisonResult result = new ComparisonBuilder()
            .EditSide(
                1,
                "candidate",
                side =>
                    side with
                    {
                        Side = side.Side with { EffectiveSchemaHash = "other-hash" },
                        Environment = side.Environment with
                        {
                            OsBuild = "10.0.26301",
                            DockerVersion = "28.0.2",
                        },
                        Reads = side.Reads! with
                        {
                            Host = side.Reads.Host with { DotnetVersion = "10.0.16" },
                        },
                    }
            )
            .Compare();

        result.ShouldBeValid();
        result
            .PermittedDifferences.Should()
            .BeEquivalentTo(
                "subjectCommit",
                "effectiveSchemaHash",
                "osBuild",
                "dotnetVersion",
                "dockerVersion"
            );
    }
}

// ---------------------------------------------------------------- injection

[TestFixture]
public class Given_An_Injected_Candidate
{
    [Test]
    public void It_is_valid_and_labelled_demonstration()
    {
        PerfBenchmarkComparisonResult result = new ComparisonBuilder
        {
            Injection = new Dictionary<string, decimal> { [ComparisonBuilder.Write] = 1.0m },
        }.Compare();

        result.ShouldBeValid();
        result.Labels.Should().Contain(PerfBenchmarkComparisonResult.DemonstrationLabel);
        result.Detection.Should().BeNull();
    }

    [Test]
    public void It_is_invalid_with_injection_on_a_baseline_side()
    {
        new ComparisonBuilder()
            .EditSide(
                2,
                "baseline",
                side =>
                    side with
                    {
                        Side = side.Side with
                        {
                            Injection = side.Side.Injection with
                            {
                                Factors = new Dictionary<string, decimal>
                                {
                                    [ComparisonBuilder.Write] = 1.0m,
                                },
                            },
                        },
                    }
            )
            .Compare()
            .ShouldBeInvalidBecause("pair 2 baseline: injection");
    }

    [Test]
    public void It_is_invalid_when_the_injection_spec_differs_from_the_run_plan()
    {
        new ComparisonBuilder
        {
            Injection = new Dictionary<string, decimal> { [ComparisonBuilder.Write] = 1.0m },
        }
            .EditSide(
                4,
                "candidate",
                side =>
                    side with
                    {
                        Side = side.Side with
                        {
                            Injection = side.Side.Injection with
                            {
                                Factors = new Dictionary<string, decimal>
                                {
                                    [ComparisonBuilder.Write] = 0.5m,
                                },
                            },
                        },
                    }
            )
            .Compare()
            .ShouldBeInvalidBecause("differs from the run plan's");
    }

    [Test]
    public void It_is_invalid_when_one_scenarios_affected_count_falls_short()
    {
        new ComparisonBuilder
        {
            Injection = new Dictionary<string, decimal> { [ComparisonBuilder.Write] = 1.0m },
        }
            .EditSide(
                4,
                "candidate",
                side =>
                    side with
                    {
                        Side = side.Side with
                        {
                            Injection = side.Side.Injection with
                            {
                                AffectedRequests = PerfBenchmarkScenarios.AllIds.ToDictionary(
                                    id => id,
                                    id => id == ComparisonBuilder.Write ? 1199 : 0
                                ),
                            },
                        },
                    }
            )
            .Compare()
            .ShouldBeInvalidBecause(
                "injection affected 1199 student-put-collection-update requests; expected 1200"
            );
    }
}

// ---------------------------------------------------------------- fingerprint

[TestFixture]
public class Given_A_Profile_Frozen_From_A_Calibration_Run
{
    [Test]
    public void It_matches_a_later_run_with_a_new_profile_hash_and_harness_commit()
    {
        PerfBenchmarkComparisonResult calibration = new ComparisonBuilder
        {
            Purpose = PerfBenchmarkComparison.Calibration,
        }.Compare();
        PerfLoadedBenchmarkProfile frozen = ComparisonProfiles.Frozen(
            "postgresql",
            calibration.Calibration!.Fingerprint
        );

        ComparisonBuilder later = new() { Profile = frozen };
        later.PlanEdits.Add(plan => plan with { HarnessCommit = new string('9', 40) });
        later.EditSides(side =>
            side with
            {
                Reads = side.Reads! with { RunnerCommit = new string('9', 40) },
            }
        );
        PerfBenchmarkComparisonResult result = later.Compare();

        frozen.Sha256.Should().NotBe(ComparisonProfiles.Provisional().Sha256);
        result.ShouldBeValid();
        result.Labels.Should().NotContain(PerfBenchmarkComparisonResult.UncalibratedLabel);
    }
}

[TestFixture]
public class Given_A_Fingerprint_For_The_Other_Provider_Only
{
    [Test]
    public void It_labels_this_provider_uncalibrated()
    {
        ComparisonBuilder mssql = new() { Provider = "mssql" };
        PerfLoadedBenchmarkProfile profile = ComparisonProfiles.Edited(json =>
            json["environment"]!["qualifiedEnvironments"]!["mssql"] = System.Text.Json.Nodes.JsonNode.Parse(
                PerfBenchmarkJson.Serialize(mssql.Fingerprint())
            )
        );

        PerfBenchmarkComparisonResult result = new ComparisonBuilder { Profile = profile }.Compare();

        result.ShouldBeValid();
        result.Labels.Should().Contain(PerfBenchmarkComparisonResult.UncalibratedLabel);
    }
}

/// <summary>
/// A calibrated provider whose qualification set failed (SQL Server since profile 1.0.2): its
/// reports say so, and the label changes neither the verdict nor the exit code.
/// </summary>
[TestFixture]
public class Given_A_Frozen_Profile_With_An_Unqualified_Provider
{
    private static PerfBenchmarkComparisonResult CompareOn(string provider, string purpose, decimal ratio)
    {
        ComparisonBuilder builder = new() { Provider = provider, Purpose = purpose };
        builder.Profile = ComparisonProfiles.FrozenFor(
            builder,
            profile => profile["detection"]!["qualifiedProviders"] = new JsonArray("postgresql")
        );
        builder.CandidateRatios[ComparisonBuilder.ZeroSmall] = [.. Enumerable.Repeat(ratio, builder.Pairs)];
        return builder.Compare();
    }

    [Test]
    public void It_labels_an_acceptable_candidate_unqualified()
    {
        PerfBenchmarkComparisonResult result = CompareOn("mssql", PerfBenchmarkComparison.Candidate, 1m);

        result.ShouldBeValid();
        result.Labels.Should().Contain(PerfBenchmarkComparisonResult.UnqualifiedLabel);
        result.Labels.Should().NotContain(PerfBenchmarkComparisonResult.UncalibratedLabel);
        result.Result.Should().Be(PerfBenchmarkComparisonResult.Acceptable);
        result.ExitCode.Should().Be(0);
    }

    [Test]
    public void It_keeps_the_suspected_regression_verdict_and_exit_code()
    {
        PerfBenchmarkComparisonResult result = CompareOn("mssql", PerfBenchmarkComparison.Candidate, 1.5m);

        result.Labels.Should().Contain(PerfBenchmarkComparisonResult.UnqualifiedLabel);
        result.Result.Should().Be(PerfBenchmarkComparisonResult.SuspectedRegression);
        result.ExitCode.Should().Be(0);
    }

    [Test]
    public void It_does_not_label_the_qualified_provider()
    {
        PerfBenchmarkComparisonResult result = CompareOn("postgresql", PerfBenchmarkComparison.Candidate, 1m);

        result.ShouldBeValid();
        result.Labels.Should().NotContain(PerfBenchmarkComparisonResult.UnqualifiedLabel);
    }
}

[TestFixture]
public class Given_A_Different_Environment
{
    [Test]
    public void It_is_invalid_naming_the_fields()
    {
        ComparisonBuilder builder = new();
        builder.Profile = ComparisonProfiles.FrozenFor(builder);
        builder.EditSides(side =>
            side with
            {
                Reads = side.Reads! with { Host = side.Reads.Host with { CpuModel = "Other CPU" } },
            }
        );

        builder.Compare().ShouldBeInvalidBecause("differs from qualifiedEnvironments.postgresql in cpuModel");
    }

    [Test]
    public void It_is_invalid_when_a_later_run_changes_the_qualified_connection_settings()
    {
        ComparisonBuilder builder = new();
        builder.Profile = ComparisonProfiles.FrozenFor(builder);
        builder.EditSides(side =>
            side with
            {
                Side = side.Side with
                {
                    EffectiveConnection = side.Side.EffectiveConnection with { MinPoolSize = 5 },
                },
            }
        );

        builder.Compare().ShouldBeInvalidBecause("qualifiedEnvironments.postgresql in connection");
    }

    /// <summary>
    /// The documented connection-setting recalibration: workload.connection already holds the
    /// new settings, the frozen fingerprint still the old ones, and the sides run the new ones.
    /// The profile goes through the real loader, which used to reject that mismatch.
    /// </summary>
    private static ComparisonBuilder OnNewConnectionSettings(ComparisonBuilder builder)
    {
        builder.Profile = ComparisonProfiles.FrozenFor(
            builder,
            profile => profile["workload"]!["connection"]!["postgresql"]!["maxPoolSize"] = 80
        );
        return builder.EditSides(side =>
            side with
            {
                Side = side.Side with
                {
                    EffectiveConnection = side.Side.EffectiveConnection with { MaxPoolSize = 80 },
                },
            }
        );
    }

    [Test]
    public void It_lets_a_calibration_on_new_connection_settings_derive_the_replacement_fingerprint()
    {
        PerfBenchmarkComparisonResult result = OnNewConnectionSettings(
                new ComparisonBuilder { Purpose = PerfBenchmarkComparison.Calibration }
            )
            .Compare();

        result.ShouldBeValid();
        result.Labels.Should().Contain(PerfBenchmarkComparisonResult.UncalibratedLabel);
        result.Calibration!.Fingerprint.Connection.MaxPoolSize.Should().Be(80);
    }

    [Test]
    public void It_keeps_a_candidate_on_new_connection_settings_invalid_until_the_fingerprint_is_replaced()
    {
        OnNewConnectionSettings(new ComparisonBuilder())
            .Compare()
            .ShouldBeInvalidBecause("qualifiedEnvironments.postgresql in connection");
    }

    /// <summary>
    /// Qualified pinned to CPUs 0-3, then run on <paramref name="cpuset" />. The CPU limit is 4
    /// both times, so only the CPU set can tell the environments apart.
    /// </summary>
    private static ComparisonBuilder QualifiedOnCpus0To3RunOn(string cpuset)
    {
        ComparisonBuilder builder = new();
        builder.Profile = ComparisonProfiles.Frozen(
            builder.Provider,
            builder.Fingerprint() with
            {
                DatabaseCpuLimit = 4,
                DatabaseCpuset = "0,1,2,3",
            }
        );
        return builder.EditSides(side =>
            side with
            {
                Environment = side.Environment with { DatabaseCpuLimit = 4, DatabaseCpuset = cpuset },
            }
        );
    }

    [Test]
    public void It_keeps_the_qualification_on_the_same_cpus()
    {
        PerfBenchmarkComparisonResult result = QualifiedOnCpus0To3RunOn("0,1,2,3").Compare();

        result.ShouldBeValid();
        result.Labels.Should().NotContain(PerfBenchmarkComparisonResult.UncalibratedLabel);
    }

    /// <summary>
    /// The frozen fingerprint typed as <c>16</c> while the wrapper's ConvertTo-Json writes
    /// <c>16.0</c>: System.Text.Json keeps each decimal's scale.
    /// </summary>
    [Test]
    public void It_keeps_the_qualification_when_the_cpu_limit_differs_only_in_scale()
    {
        ComparisonBuilder builder = new();
        builder.Profile = ComparisonProfiles.Frozen(
            builder.Provider,
            builder.Fingerprint() with
            {
                DatabaseCpuLimit = 16m,
            }
        );
        builder.EditSides(side =>
            side with
            {
                Environment = side.Environment with { DatabaseCpuLimit = 16.0m },
            }
        );

        PerfBenchmarkComparisonResult result = builder.Compare();

        result.ShouldBeValid();
        result.Labels.Should().NotContain(PerfBenchmarkComparisonResult.UncalibratedLabel);
    }

    [Test]
    public void It_lets_sides_agree_on_a_cpu_limit_that_differs_only_in_scale()
    {
        ComparisonBuilder builder = new();
        builder.EditSides(side =>
            side with
            {
                Environment = side.Environment with { DatabaseCpuLimit = 16.0m },
            }
        );
        builder.EditSide(
            1,
            PerfBenchmarkSideResult.BaselineRole,
            side => side with { Environment = side.Environment with { DatabaseCpuLimit = 16m } }
        );

        builder.Compare().ShouldBeValid();
    }

    [Test]
    public void It_is_invalid_on_the_same_number_of_other_cpus()
    {
        QualifiedOnCpus0To3RunOn("4,5,6,7")
            .Compare()
            .ShouldBeInvalidBecause("differs from qualifiedEnvironments.postgresql in databaseCpuset.");
    }

    private static ComparisonBuilder OnDotnet(ComparisonBuilder builder, string dotnetVersion)
    {
        builder.Profile = ComparisonProfiles.FrozenFor(builder);
        return builder.EditSides(side =>
            side with
            {
                Reads = side.Reads! with { Host = side.Reads.Host with { DotnetVersion = dotnetVersion } },
            }
        );
    }

    [Test]
    public void It_is_invalid_on_another_dotnet_major()
    {
        OnDotnet(new ComparisonBuilder(), "11.0.0")
            .Compare()
            .ShouldBeInvalidBecause("differs from qualifiedEnvironments.postgresql in dotnetRuntime");
    }

    [Test]
    public void It_keeps_the_qualification_across_a_dotnet_patch()
    {
        PerfBenchmarkComparisonResult result = OnDotnet(new ComparisonBuilder(), "10.0.16").Compare();

        result.ShouldBeValid();
        result.Labels.Should().NotContain(PerfBenchmarkComparisonResult.UncalibratedLabel);
    }

    [Test]
    public void It_lets_a_calibration_on_another_dotnet_major_derive_the_replacement_fingerprint()
    {
        PerfBenchmarkComparisonResult result = OnDotnet(
                new ComparisonBuilder { Purpose = PerfBenchmarkComparison.Calibration },
                "11.0.0"
            )
            .Compare();

        result.ShouldBeValid();
        result.Labels.Should().Contain(PerfBenchmarkComparisonResult.UncalibratedLabel);
        result.Calibration!.Fingerprint.DotnetRuntime.Should().Be("11.0");
    }

    /// <summary>
    /// Qualified on workstation GC (as every retained qualification run was), then run on server
    /// GC: an inherited DOTNET_gcServer or a subject commit's ServerGarbageCollection.
    /// </summary>
    private static ComparisonBuilder OnServerGc(ComparisonBuilder builder)
    {
        builder.Profile = ComparisonProfiles.FrozenFor(builder);
        return builder.EditSides(side =>
            side with
            {
                Reads = side.Reads! with { Host = side.Reads.Host with { ServerGc = true } },
            }
        );
    }

    [Test]
    public void It_is_invalid_on_another_gc_mode()
    {
        OnServerGc(new ComparisonBuilder())
            .Compare()
            .ShouldBeInvalidBecause("differs from qualifiedEnvironments.postgresql in serverGc.");
    }

    [Test]
    public void It_lets_a_calibration_on_another_gc_mode_derive_the_replacement_fingerprint()
    {
        PerfBenchmarkComparisonResult result = OnServerGc(
                new ComparisonBuilder { Purpose = PerfBenchmarkComparison.Calibration }
            )
            .Compare();

        result.ShouldBeValid();
        result.Labels.Should().Contain(PerfBenchmarkComparisonResult.UncalibratedLabel);
        result.Calibration!.Fingerprint.ServerGc.Should().BeTrue();
    }

    private static ComparisonBuilder OnOtherCpu(ComparisonBuilder builder)
    {
        builder.Profile = ComparisonProfiles.FrozenFor(builder);
        return builder.EditSides(side =>
            side with
            {
                Reads = side.Reads! with { Host = side.Reads.Host with { CpuModel = "Other CPU" } },
            }
        );
    }

    [Test]
    public void It_lets_a_calibration_derive_the_replacement_fingerprint()
    {
        PerfBenchmarkComparisonResult result = OnOtherCpu(
                new ComparisonBuilder { Purpose = PerfBenchmarkComparison.Calibration }
            )
            .Compare();

        result.ShouldBeValid();
        result.Labels.Should().Contain(PerfBenchmarkComparisonResult.UncalibratedLabel);
        result.Calibration.Should().NotBeNull();
        result.Calibration!.Fingerprint.CpuModel.Should().Be("Other CPU");
        result.QualificationEligible.Should().BeFalse();
    }

    [Test]
    public void It_lets_a_sizing_run_derive_the_replacement_factors()
    {
        PerfBenchmarkComparisonResult result = OnOtherCpu(Given_A_Sizing_Run.Sizing(writeRatio: 1.10m))
            .Compare();

        result.ShouldBeValid();
        result.Sizing.Should().NotBeNull();
        result.Sizing(ComparisonBuilder.Write).SuggestedFactor.Should().Be(0.40m);
    }

    [Test]
    public void It_keeps_a_detection_run_invalid()
    {
        OnOtherCpu(
                new ComparisonBuilder
                {
                    Purpose = PerfBenchmarkComparison.Detection,
                    Injection = ComparisonProfiles.FrozenInjection,
                }
            )
            .Compare()
            .ShouldBeInvalidBecause("differs from qualifiedEnvironments.postgresql in cpuModel");
    }
}

[TestFixture]
public class Given_A_Completed_Side_Whose_Process_Failed
{
    [Test]
    public void It_is_invalid_when_the_recorded_exit_code_is_nonzero()
    {
        PerfBenchmarkComparisonResult result = new ComparisonBuilder
        {
            Purpose = PerfBenchmarkComparison.Calibration,
        }
            .EditSide(
                5,
                "candidate",
                side => side with { Environment = side.Environment with { SideExitCode = 1 } }
            )
            .Compare();

        result.ShouldBeInvalidBecause("pair 5 candidate: the side process exited with 1; see side.log.");
        result.Calibration.Should().BeNull();
    }

    [Test]
    public void It_is_invalid_when_no_exit_code_was_recorded()
    {
        new ComparisonBuilder()
            .EditSide(
                5,
                "candidate",
                side => side with { Environment = side.Environment with { SideExitCode = null } }
            )
            .Compare()
            .ShouldBeInvalidBecause(
                "pair 5 candidate: the wrapper recorded no exit code for the side process; see wrapper.log."
            );
    }
}

// ---------------------------------------------------------------- rules

[TestFixture]
public class Given_A_Rule_Violated
{
    private static IEnumerable<TestCaseData> Cases()
    {
        yield return Case(
            "Idle_Host_Cpu",
            ComparisonBuilder.SetSamples(
                PerfBenchmarkMetrics.HostCpuPercent,
                50,
                second => second is >= 30 and < 40
            ),
            "idle host-cpu-percent"
        );
        yield return Case(
            "Idle_Database_Cpu",
            ComparisonBuilder.SetSamples(
                PerfBenchmarkMetrics.DatabaseCpuPercent,
                20,
                second => second is >= 30 and < 40
            ),
            "idle db-cpu-percent"
        );
        yield return Case(
            "Low_Host_Memory",
            ComparisonBuilder.SetSamples(PerfBenchmarkMetrics.HostAvailableMb, 1_000, second => second == 70),
            "host available memory"
        );
        yield return Case(
            "Database_Memory",
            ComparisonBuilder.SetSamples(
                PerfBenchmarkMetrics.DatabaseMemoryPercent,
                95,
                second => second == 70
            ),
            "database memory"
        );
        yield return Case(
            "Competing_Process",
            side => side with { Environment = side.Environment with { CompetingHarnessProcess = true } },
            "a competing harness process"
        );
        yield return Case(
            "Other_Container",
            side =>
                side with
                {
                    Environment = side.Environment with { OtherProviderContainerRunning = true },
                },
            "the other provider's database container"
        );
        yield return Case(
            "Tmpfs",
            side => side with { Environment = side.Environment with { StorageMountType = "tmpfs" } },
            "the database ran on tmpfs"
        );
        yield return Case(
            "No_Idle_Phase_Samples",
            ComparisonBuilder.DropSamples(Enumerable.Range(30, 10), [.. PerfBenchmarkMetrics.All]),
            "incomplete samples for host-cpu-percent in the idle phase"
        );
        yield return Case(
            "Missing_Phase",
            side =>
                side with
                {
                    Environment = side.Environment with
                    {
                        Phases = [.. side.Environment.Phases.Where(phase => phase.Name != "settle")],
                    },
                },
            "environment.json records no settle phase"
        );
        // The rules judge a sample by its timestamp, never its phase label: a busy idle window
        // relabelled settle, with quiet settle samples relabelled idle, used to pass.
        yield return Case(
            "Busy_Idle_Window_Hidden_By_Labels",
            side =>
            {
                PerfBenchmarkPhaseWindow idle = Window(side, PerfBenchmarkMetrics.IdlePhase);
                return WithSamples(
                    side,
                    sample =>
                    {
                        if (idle.Contains(sample.TimestampUtc))
                        {
                            return sample with
                            {
                                Phase = PerfBenchmarkMetrics.SettlePhase,
                                Value =
                                    sample.Metric == PerfBenchmarkMetrics.HostCpuPercent ? 90 : sample.Value,
                            };
                        }

                        return
                            sample.TimestampUtc >= idle.StartUtc.AddSeconds(-10)
                            && sample.TimestampUtc < idle.StartUtc
                            ? sample with
                            {
                                Phase = PerfBenchmarkMetrics.IdlePhase,
                            }
                            : sample;
                    }
                );
            },
            "idle host-cpu-percent averaged 90%"
        );
        yield return Case(
            "Idle_Samples_Stamped_Outside_The_Idle_Window",
            side =>
            {
                PerfBenchmarkPhaseWindow idle = Window(side, PerfBenchmarkMetrics.IdlePhase);
                return WithSamples(
                    side,
                    sample =>
                        idle.Contains(sample.TimestampUtc)
                            ? sample with
                            {
                                TimestampUtc = sample.TimestampUtc.AddSeconds(-20),
                            }
                            : sample
                );
            },
            "incomplete samples for host-cpu-percent in the idle phase: 0 of 10 expected"
        );
        // A zero-length idle window expected no samples, so it passed with none.
        yield return Case(
            "Zero_Length_Idle_Window",
            WithPhases(phase =>
                phase.Name == PerfBenchmarkMetrics.IdlePhase ? phase with { EndUtc = phase.StartUtc } : phase
            ),
            "the idle phase window does not end after it starts"
        );
        yield return Case(
            "Duplicated_Idle_Window",
            side =>
                side with
                {
                    Environment = side.Environment with
                    {
                        Phases = [.. side.Environment.Phases, Window(side, PerfBenchmarkMetrics.IdlePhase)],
                    },
                },
            "environment.json records the idle phase 2 times"
        );
        yield return Case(
            "Windows_Not_Back_To_Back",
            WithPhases(phase =>
                phase.Name == PerfBenchmarkMetrics.SidePhase
                    ? phase with
                    {
                        StartUtc = phase.StartUtc.AddSeconds(1),
                    }
                    : phase
            ),
            "the settle, idle and side phase windows are not back to back"
        );
        yield return Case("Short_Idle_Window", ResizeIdle(8), "the idle phase lasted 8 s (minimum 9 s");
    }

    [Test]
    public void It_accepts_an_idle_window_one_host_interval_short_of_idle_seconds()
    {
        // idleSeconds 10 less one 1 s host interval: clock and sleep granularity, not a defect.
        new ComparisonBuilder()
            .EditSide(3, "baseline", ResizeIdle(9))
            .Compare()
            .ShouldBeValid();
    }

    private static PerfBenchmarkPhaseWindow Window(PerfBenchmarkSideEvidence side, string phase) =>
        side.Environment.Phases.Single(window => window.Name == phase);

    private static PerfBenchmarkSideEvidence WithSamples(
        PerfBenchmarkSideEvidence side,
        Func<PerfBenchmarkSample, PerfBenchmarkSample> edit
    ) => side with { Samples = [.. side.Samples.Select(edit)] };

    private static Func<PerfBenchmarkSideEvidence, PerfBenchmarkSideEvidence> WithPhases(
        Func<PerfBenchmarkPhaseWindow, PerfBenchmarkPhaseWindow> edit
    ) =>
        side =>
            side with
            {
                Environment = side.Environment with { Phases = [.. side.Environment.Phases.Select(edit)] },
            };

    /// <summary>
    /// Shortens the idle window to <paramref name="seconds" />, moving the side window's start
    /// with it so the windows stay back to back.
    /// </summary>
    private static Func<PerfBenchmarkSideEvidence, PerfBenchmarkSideEvidence> ResizeIdle(int seconds) =>
        side =>
        {
            DateTimeOffset boundary = Window(side, PerfBenchmarkMetrics.IdlePhase)
                .StartUtc.AddSeconds(seconds);
            return WithPhases(phase =>
                phase.Name switch
                {
                    PerfBenchmarkMetrics.IdlePhase => phase with { EndUtc = boundary },
                    PerfBenchmarkMetrics.SidePhase => phase with { StartUtc = boundary },
                    _ => phase,
                }
            )(side);
        };

    private static TestCaseData Case(
        string name,
        Func<PerfBenchmarkSideEvidence, PerfBenchmarkSideEvidence> edit,
        string reason
    ) => new TestCaseData(edit, reason).SetName($"Given_{name}_Violated");

    [TestCaseSource(nameof(Cases))]
    public void It_is_invalid(Func<PerfBenchmarkSideEvidence, PerfBenchmarkSideEvidence> edit, string reason)
    {
        new ComparisonBuilder()
            .EditSide(3, "baseline", edit)
            .Compare()
            .ShouldBeInvalidBecause($"pair 3 baseline: rule: {reason}");
    }

    [Test]
    public void It_does_not_count_high_workload_cpu_during_measurement()
    {
        new ComparisonBuilder()
            .EditSides(
                ComparisonBuilder.SetSamples(PerfBenchmarkMetrics.HostCpuPercent, 100, second => second >= 40)
            )
            .EditSides(
                ComparisonBuilder.SetSamples(
                    PerfBenchmarkMetrics.DatabaseCpuPercent,
                    400,
                    second => second >= 40
                )
            )
            .Compare()
            .ShouldBeValid();
    }
}

[TestFixture]
public class Given_Incomplete_Samples
{
    [Test]
    public void It_is_invalid_for_host_cpu_in_settle()
    {
        // 30 expected at 1 s; 26 left is below 90%.
        new ComparisonBuilder()
            .EditSide(
                1,
                "baseline",
                ComparisonBuilder.DropSamples([1, 3, 5, 7], PerfBenchmarkMetrics.HostCpuPercent)
            )
            .Compare()
            .ShouldBeInvalidBecause("incomplete samples for host-cpu-percent in the settle phase: 26 of 30");
    }

    [Test]
    public void It_is_invalid_for_database_memory_in_idle()
    {
        // 5 expected at 2 s; 4 left is below 90%.
        new ComparisonBuilder()
            .EditSide(
                1,
                "baseline",
                ComparisonBuilder.DropSamples([32], PerfBenchmarkMetrics.DatabaseMemoryPercent)
            )
            .Compare()
            .ShouldBeInvalidBecause("incomplete samples for db-memory-percent in the idle phase: 4 of 5");
    }

    [Test]
    public void It_accepts_complete_docker_samples_at_their_2_second_interval()
    {
        // Judged at 1 s, five idle Docker samples would be 50% complete.
        new ComparisonBuilder()
            .Compare()
            .ShouldBeValid();
    }
}

[TestFixture]
public class Given_Measured_Window_Coverage
{
    private static readonly string[] _dockerMetrics =
    [
        PerfBenchmarkMetrics.DatabaseCpuPercent,
        PerfBenchmarkMetrics.DatabaseMemoryPercent,
        PerfBenchmarkMetrics.DatabaseBlockIoBytes,
    ];

    [Test]
    public void It_is_invalid_without_samples_in_a_measured_window_even_with_a_complete_side_phase()
    {
        // The first cell's window is side seconds 50-53; dropping 49-55 keeps the side phase at
        // 93% (host) and 94% (Docker) complete.
        new ComparisonBuilder()
            .EditSide(
                2,
                "candidate",
                ComparisonBuilder.DropSamples(Enumerable.Range(49, 7), [.. PerfBenchmarkMetrics.All])
            )
            .Compare()
            .ShouldBeInvalidBecause(
                "measured window of traditional-offset-zero/25 is not covered by host-cpu-percent"
            );
    }

    [Test]
    public void It_is_invalid_for_a_gap_longer_than_twice_the_interval()
    {
        // The write window is 110-113; dropping 110 and 112 leaves 108 → 114, a 6 s gap.
        new ComparisonBuilder()
            .EditSide(2, "candidate", ComparisonBuilder.DropSamples([110, 112], _dockerMetrics))
            .Compare()
            .ShouldBeInvalidBecause(
                "measured window of student-put-collection-update is not covered by db-cpu-percent samples (start bracket True, end bracket True, gap over 4 s True)"
            );
    }

    [Test]
    public void It_is_invalid_without_a_bracketing_sample_at_the_window_end()
    {
        // The first cell's window ends at 53; the only Docker sample in [53, 55] is at 54.
        new ComparisonBuilder()
            .EditSide(2, "candidate", ComparisonBuilder.DropSamples([54], _dockerMetrics))
            .Compare()
            .ShouldBeInvalidBecause("end bracket False");
    }

    [Test]
    public void It_accepts_a_window_shorter_than_one_docker_interval_with_bracketing_samples()
    {
        new ComparisonBuilder()
            .EditSides(side =>
                side with
                {
                    Side = side.Side with
                    {
                        Write = side.Side.Write with
                        {
                            MeasuredWindow = new PerfMeasuredWindow(
                                ComparisonBuilder.SideStart(side.Side.Pair, side.Side.Role).AddSeconds(110.5),
                                ComparisonBuilder.SideStart(side.Side.Pair, side.Side.Role).AddSeconds(111),
                                1
                            ),
                        },
                    },
                }
            )
            .Compare()
            .ShouldBeValid();
    }

    [Test]
    public void It_judges_each_gap_by_its_own_metrics_interval()
    {
        // A 4 s Docker gap is within 2 × 2 s; the same gap for host samples is beyond 2 × 1 s.
        new ComparisonBuilder()
            .EditSide(2, "candidate", ComparisonBuilder.DropSamples([52], _dockerMetrics))
            .Compare()
            .ShouldBeValid();

        new ComparisonBuilder()
            .EditSide(
                2,
                "candidate",
                ComparisonBuilder.DropSamples([51, 52], PerfBenchmarkMetrics.HostAvailableMb)
            )
            .Compare()
            .ShouldBeInvalidBecause("not covered by host-available-mb");
    }
}

// ---------------------------------------------------------------- detection

[TestFixture]
public class Given_An_Injected_Run
{
    private static PerfBenchmarkComparisonResult Observing(
        decimal demonstrationRatio,
        decimal otherRatio = 1m
    )
    {
        ComparisonBuilder builder = new()
        {
            Purpose = PerfBenchmarkComparison.Detection,
            Injection = ComparisonProfiles.FrozenInjection,
        };
        builder.CandidateRatios[ComparisonBuilder.Write] = [.. Enumerable.Repeat(demonstrationRatio, 5)];
        builder.CandidateRatios[ComparisonBuilder.DemonstrationRead] =
        [
            .. Enumerable.Repeat(demonstrationRatio, 5),
        ];
        builder.CandidateRatios[ComparisonBuilder.DeepLarge] = [.. Enumerable.Repeat(otherRatio, 5)];
        return builder.Compare();
    }

    [Test]
    public void It_flags_11_percent_over_a_10_percent_threshold_but_fails_detection()
    {
        PerfBenchmarkComparisonResult result = Observing(1.11m);

        result.Scenario(ComparisonBuilder.Write).Flagged.Should().BeTrue();
        result.Detection!.Passed.Should().BeFalse();
        result
            .Detection.Scenarios.Should()
            .AllSatisfy(scenario =>
            {
                scenario.InBand.Should().BeFalse();
                scenario.BandLow.Should().Be(0.18m);
                scenario.BandHigh.Should().Be(0.25m);
            });
    }

    [Test]
    public void It_passes_detection_at_20_percent()
    {
        PerfBenchmarkComparisonResult result = Observing(1.20m);

        result.Detection!.Passed.Should().BeTrue();
        result
            .Detection.Scenarios.Should()
            .OnlyContain(scenario => scenario.Passed && scenario.ObservedIncrease == 0.20m);
    }

    [Test]
    public void It_fails_detection_at_40_percent()
    {
        Observing(1.40m).Detection!.Passed.Should().BeFalse();
    }

    [Test]
    public void It_fails_detection_when_a_non_demonstration_scenario_is_flagged()
    {
        PerfBenchmarkComparisonResult result = Observing(1.20m, otherRatio: 1.30m);

        result.Detection!.Passed.Should().BeFalse();
        result.Detection.OtherFlaggedScenarios.Should().Equal(ComparisonBuilder.DeepLarge);
    }
}

[TestFixture]
public class Given_A_BoundaryProbe_Run
{
    private PerfBenchmarkComparisonResult _result = null!;

    [SetUp]
    public void Setup()
    {
        // The frozen factors scaled by threshold / target (0.10 / 0.20), as the procedure sizes
        // a probe. Like the retained PostgreSQL probe, the read lands just above its threshold
        // and is flagged, and the write lands on it and is not (the rule is strictly above).
        ComparisonBuilder builder = new()
        {
            Purpose = PerfBenchmarkComparison.BoundaryProbe,
            Injection = ComparisonProfiles.FrozenInjection.ToDictionary(
                entry => entry.Key,
                entry => entry.Value * 0.10m / 0.20m
            ),
        };
        builder.CandidateRatios[ComparisonBuilder.Write] = [.. Enumerable.Repeat(1.10m, builder.Pairs)];
        builder.CandidateRatios[ComparisonBuilder.DemonstrationRead] =
        [
            .. Enumerable.Repeat(1.11m, builder.Pairs),
        ];
        builder.Profile = ComparisonProfiles.FrozenFor(builder);
        _result = builder.Compare();
    }

    [Test]
    public void It_is_valid_and_labelled_demonstration()
    {
        _result.ShouldBeValid();
        _result.Labels.Should().Contain(PerfBenchmarkComparisonResult.DemonstrationLabel);
    }

    [Test]
    public void It_is_not_qualification_eligible()
    {
        _result.QualificationEligible.Should().BeFalse();
        _result.NotEligibleReasons.Should().Contain("purpose BoundaryProbe is a diagnostic");
    }

    [Test]
    public void It_reports_the_outcomes_in_the_scenario_table()
    {
        _result.Scenario(ComparisonBuilder.DemonstrationRead).Flagged.Should().BeTrue();
        _result.Scenario(ComparisonBuilder.Write).Flagged.Should().BeFalse();
    }

    [Test]
    public void It_carries_no_detection_verdict()
    {
        _result.Detection.Should().BeNull();
    }
}

[TestFixture]
public class Given_A_Sizing_Run_With_The_Read_Inconclusive_And_The_Write_Adjusting
{
    [Test]
    public void It_emits_both_next_factors()
    {
        PerfBenchmarkComparisonResult result = Given_A_Sizing_Run
            .Sizing(writeRatio: 1.10m, readRatio: 1.00m)
            .Compare();

        result
            .Sizing(ComparisonBuilder.DemonstrationRead)
            .Status.Should()
            .Be(PerfBenchmarkSizing.Inconclusive);
        result.Sizing(ComparisonBuilder.DemonstrationRead).NextFactor.Should().Be(0.20m);
        result.Sizing(ComparisonBuilder.Write).Status.Should().Be(PerfBenchmarkSizing.Adjust);
        result.Sizing(ComparisonBuilder.Write).NextFactor.Should().Be(0.40m);
    }
}

[TestFixture]
public class Given_A_Sizing_Run_With_One_Scenario_In_Band
{
    [Test]
    public void It_keeps_that_scenarios_factor()
    {
        PerfBenchmarkComparisonResult result = Given_A_Sizing_Run
            .Sizing(writeRatio: 1.21m, readRatio: 1.10m)
            .Compare();

        result.Sizing(ComparisonBuilder.Write).Status.Should().Be(PerfBenchmarkSizing.InBand);
        result.Sizing(ComparisonBuilder.Write).NextFactor.Should().Be(0.20m);
        result.Sizing(ComparisonBuilder.DemonstrationRead).NextFactor.Should().Be(0.40m);
    }
}

// ---------------------------------------------------------------- profile identity

[TestFixture]
public class Given_Sides_That_Agree_But_A_Report_Profile_That_Differs
{
    [Test]
    public void It_is_invalid_naming_the_profile_mismatch()
    {
        ComparisonBuilder builder = new()
        {
            ReportProfile = ComparisonProfiles.Edited(profile =>
                profile["comparison"]!["p50Thresholds"]!["postgresql"]![ComparisonBuilder.Write] = 0.13m
            ),
        };

        builder.Compare().ShouldBeInvalidBecause("profile identity: the run plan recorded profile");
    }
}

[TestFixture]
public class Given_A_Run_Plan_Hash_Different_From_The_Sides
{
    [Test]
    public void It_is_invalid()
    {
        ComparisonBuilder builder = new();
        builder.PlanEdits.Add(plan => plan with { ProfileSha256 = new string('e', 64) });

        builder
            .Compare()
            .ShouldBeInvalidBecause("pair 1 baseline: profile identity: the side ran with profile");
    }
}

// ---------------------------------------------------------------- loading

[TestFixture]
public class Given_A_Comparison_Directory
{
    private string _directory = null!;

    [SetUp]
    public void Setup()
    {
        _directory = Path.Combine(Path.GetTempPath(), "dms-comparison-tests", Guid.NewGuid().ToString("N"));
    }

    [TearDown]
    public void TearDown()
    {
        Directory.Delete(_directory, recursive: true);
    }

    [Test]
    public void It_loads_the_same_verdict_the_input_produces()
    {
        ComparisonBuilder builder = new();
        builder.CandidateRatios[ComparisonBuilder.DeepLarge] = [1.30m, 1.02m, 1.31m, 1.29m, 1.01m];
        PerfBenchmarkComparisonInput input = builder.Build();
        ComparisonBuilder.WriteDirectory(_directory, input);

        PerfBenchmarkComparisonResult loaded = PerfBenchmarkComparison.Compare(
            PerfBenchmarkComparisonLoader.Load(_directory, builder.Profile)
        );

        loaded.ShouldBeValid();
        loaded.Result.Should().Be(PerfBenchmarkComparisonResult.SuspectedRegression);
        loaded.Scenario(ComparisonBuilder.DeepLarge).MedianP50Ratio.Should().Be(1.29m);
    }

    // NaN fails every threshold comparison, so an idle mean of NaN passed the idle CPU rule
    // and a NaN made Min() hide a low available-memory sample; a negative value drags a mean down.
    [TestCase(double.NaN)]
    [TestCase(double.PositiveInfinity)]
    [TestCase(-1d)]
    public void It_rejects_a_sample_value_that_is_not_a_finite_non_negative_number(double value)
    {
        ComparisonBuilder builder = new ComparisonBuilder().EditSide(
            3,
            "baseline",
            ComparisonBuilder.SetSamples(PerfBenchmarkMetrics.HostCpuPercent, value, second => second == 35)
        );
        ComparisonBuilder.WriteDirectory(_directory, builder.Build());

        PerfBenchmarkComparisonResult loaded = PerfBenchmarkComparison.Compare(
            PerfBenchmarkComparisonLoader.Load(_directory, builder.Profile)
        );

        loaded.ShouldBeInvalidBecause("pair 3 baseline: unreadable artifacts");
        loaded.ShouldBeInvalidBecause(
            "samples.csv line 126: the value must be a finite, non-negative number."
        );
    }

    /// <summary>
    /// Loads a frozen-profile comparison whose pair 1 candidate manifest records the GC mode as
    /// <paramref name="serverGc" />, or omits it when null.
    /// </summary>
    private PerfBenchmarkComparisonInput LoadWithCandidateGcMode(JsonNode? serverGc)
    {
        ComparisonBuilder builder = new();
        builder.Profile = ComparisonProfiles.FrozenFor(builder);
        PerfBenchmarkComparisonInput input = builder.Build();
        ComparisonBuilder.WriteDirectory(_directory, input);
        string manifest = Directory
            .GetFiles(
                PerfBenchmarkComparisonLoader.SideDirectory(_directory, 1, "candidate"),
                "run-manifest.json",
                SearchOption.AllDirectories
            )
            .Single();
        JsonNode json = JsonNode.Parse(File.ReadAllText(manifest))!;
        JsonObject host = json["environment"]!["host"]!.AsObject();
        host.Remove("serverGc");
        if (serverGc is not null)
        {
            host["serverGc"] = serverGc;
        }

        File.WriteAllText(manifest, json.ToJsonString());
        return PerfBenchmarkComparisonLoader.Load(_directory, input.Profile);
    }

    [Test]
    public void It_rejects_a_manifest_that_omits_the_gc_mode()
    {
        // An omitted bool deserializes as false, so the side passed as workstation GC and
        // matched the frozen fingerprint: acceptable, exit 0, qualification eligible.
        PerfBenchmarkComparisonInput loaded = LoadWithCandidateGcMode(null);

        loaded.LoadErrors.Should().ContainSingle(error => error.Contains("environment.host.serverGc"));
        PerfBenchmarkComparison
            .Compare(loaded)
            .ShouldBeInvalidBecause("pair 1 candidate: the planned side is missing");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void It_loads_an_explicit_gc_mode(bool serverGc)
    {
        PerfBenchmarkComparisonInput loaded = LoadWithCandidateGcMode(JsonValue.Create(serverGc));

        loaded.LoadErrors.Should().BeEmpty();
        loaded.Sides.Should().Contain(side => side.Reads!.Host.ServerGc == serverGc);
    }

    [TestCase(PerfBenchmarkComparison.Candidate)]
    [TestCase(PerfBenchmarkComparison.Calibration)]
    public void It_rejects_a_run_plan_with_no_pairs(string purpose)
    {
        // The loader reads only planned sides, so an empty order plans no work and nothing is
        // missing: different builds read as acceptable at exit 0, and a same build threw while
        // taking its calibration fingerprint from the first side.
        PerfBenchmarkComparisonInput input = new ComparisonBuilder { Purpose = purpose }.Build();
        ComparisonBuilder.WriteDirectory(_directory, input);
        File.WriteAllText(
            Path.Combine(_directory, PerfBenchmarkRunPlan.FileName),
            PerfBenchmarkJson.Serialize(input.Plan with { Order = [] })
        );

        PerfBenchmarkComparisonInput loaded = PerfBenchmarkComparisonLoader.Load(_directory, input.Profile);

        loaded.Sides.Should().BeEmpty();
        PerfBenchmarkComparison.Compare(loaded).ShouldBeInvalidBecause("run plan: the order must hold");
    }

    [Test]
    public void It_reports_unreadable_side_artifacts_as_a_load_error()
    {
        PerfBenchmarkComparisonInput input = new ComparisonBuilder().Build();
        ComparisonBuilder.WriteDirectory(_directory, input);
        File.WriteAllText(
            Path.Combine(
                PerfBenchmarkComparisonLoader.SideDirectory(_directory, 2, "baseline"),
                PerfBenchmarkMetrics.SamplesFileName
            ),
            "time,value\n"
        );

        PerfBenchmarkComparisonInput loaded = PerfBenchmarkComparisonLoader.Load(_directory, input.Profile);

        loaded
            .LoadErrors.Should()
            .ContainSingle()
            .Which.Should()
            .Contain("pair 2 baseline: unreadable artifacts");
        PerfBenchmarkComparison
            .Compare(loaded)
            .ShouldBeInvalidBecause("pair 2 baseline: the planned side is missing");
    }

    // The paging reader throws InvalidOperationException on a document that is just null, which
    // escaped the loader: the report step failed (wrapper exit 1, no comparison.json) instead of
    // listing the side as unreadable.
    [TestCase("run-manifest.json")]
    [TestCase("results.json")]
    public void It_reports_a_paging_artifact_that_is_null_as_a_load_error(string fileName)
    {
        PerfBenchmarkComparisonInput input = new ComparisonBuilder().Build();
        ComparisonBuilder.WriteDirectory(_directory, input);
        string file = Directory
            .GetFiles(
                PerfBenchmarkComparisonLoader.SideDirectory(_directory, 2, "candidate"),
                fileName,
                SearchOption.AllDirectories
            )
            .Single();
        File.WriteAllText(file, "null");

        PerfBenchmarkComparisonInput loaded = PerfBenchmarkComparisonLoader.Load(_directory, input.Profile);

        loaded
            .LoadErrors.Should()
            .ContainSingle()
            .Which.Should()
            .Contain("pair 2 candidate: unreadable artifacts");
        PerfBenchmarkComparisonResult result = PerfBenchmarkComparison.Compare(loaded);
        result.ShouldBeInvalidBecause("pair 2 candidate: the planned side is missing");
        result.ExitCode.Should().Be(2);
    }

    [Test]
    public void It_rejects_paging_rows_from_another_build_than_the_manifest()
    {
        PerfBenchmarkComparisonInput input = new ComparisonBuilder().Build();
        ComparisonBuilder.WriteDirectory(_directory, input);
        string results = Directory
            .GetFiles(
                PerfBenchmarkComparisonLoader.SideDirectory(_directory, 3, "candidate"),
                "results.json",
                SearchOption.AllDirectories
            )
            .Single();
        File.WriteAllText(
            results,
            File.ReadAllText(results).Replace(ComparisonBuilder.OtherCommit, ComparisonBuilder.Reference)
        );

        PerfBenchmarkComparisonInput loaded = PerfBenchmarkComparisonLoader.Load(_directory, input.Profile);

        loaded
            .LoadErrors.Should()
            .ContainSingle()
            .Which.Should()
            .Contain("pair 3 candidate: unreadable artifacts")
            .And.Contain("subject commit");
        PerfBenchmarkComparison
            .Compare(loaded)
            .ShouldBeInvalidBecause("pair 3 candidate: the planned side is missing");
    }

    [Test]
    public void It_rejects_a_write_summary_its_retained_samples_do_not_reproduce()
    {
        // Every write sample is 10 ms on both sides. Each candidate's stored summary claims 30 ms
        // while staying ordered, so before the summary was recomputed on load this read as a
        // suspected regression at exit 0.
        PerfBenchmarkComparisonInput input = new ComparisonBuilder().Build();
        ComparisonBuilder.WriteDirectory(_directory, input);
        for (int pair = 1; pair <= input.Plan.PairCount; pair++)
        {
            string side = Path.Combine(
                PerfBenchmarkComparisonLoader.SideDirectory(_directory, pair, "candidate"),
                PerfBenchmarkSideResult.FileName
            );
            JsonNode json = JsonNode.Parse(File.ReadAllText(side))!;
            JsonNode latency = json["write"]!["latencyMs"]!;
            foreach (string statistic in new[] { "p50Ms", "p95Ms", "meanMs", "maxMs" })
            {
                latency[statistic] = 30.0;
            }

            File.WriteAllText(side, json.ToJsonString());
        }

        PerfBenchmarkComparisonInput loaded = PerfBenchmarkComparisonLoader.Load(_directory, input.Profile);

        loaded.LoadErrors.Should().HaveCount(input.Plan.PairCount);
        loaded
            .LoadErrors.Should()
            .AllSatisfy(error =>
                error.Should().Contain("write: latency p50 30 must match 10 recomputed from the samples")
            );
        PerfBenchmarkComparison
            .Compare(loaded)
            .ShouldBeInvalidBecause("pair 1 candidate: the planned side is missing");
    }
}

/// <summary>
/// Every file the report reads from a side directory must be bound to the side that produced
/// it. In a same-build run the commits cannot tell the sides apart, so a file copied from one
/// side to another must still make the comparison invalid.
/// </summary>
[TestFixture]
public class Given_A_Same_Build_Directory_With_A_File_Copied_From_Another_Side
{
    private string _directory = null!;
    private PerfBenchmarkComparisonInput _input = null!;

    [SetUp]
    public void Setup()
    {
        _directory = Path.Combine(Path.GetTempPath(), "dms-comparison-tests", Guid.NewGuid().ToString("N"));

        // A repeatability run whose candidate sides measured 1.5x on offset-zero/25: a
        // repeatability failure the copied baseline results would hide.
        ComparisonBuilder builder = new() { Purpose = PerfBenchmarkComparison.Repeatability };
        builder.CandidateRatios[ComparisonBuilder.ZeroSmall] = [1.5m, 1.5m, 1.5m, 1.5m, 1.5m];
        _input = builder.Build();
        ComparisonBuilder.WriteDirectory(_directory, _input);
    }

    [TearDown]
    public void TearDown()
    {
        Directory.Delete(_directory, recursive: true);
    }

    private void CopyFromBaseline(int pair, string fileName)
    {
        static string Find(string sideDirectory, string fileName) =>
            Directory.GetFiles(sideDirectory, fileName, SearchOption.AllDirectories).Single();

        File.Copy(
            Find(PerfBenchmarkComparisonLoader.SideDirectory(_directory, pair, "baseline"), fileName),
            Find(PerfBenchmarkComparisonLoader.SideDirectory(_directory, pair, "candidate"), fileName),
            overwrite: true
        );
    }

    [Test]
    public void It_flags_the_repeatability_failure_before_any_copy()
    {
        PerfBenchmarkComparisonResult result = PerfBenchmarkComparison.Compare(
            PerfBenchmarkComparisonLoader.Load(_directory, _input.Profile)
        );

        result.ShouldBeValid();
        result.Scenario(ComparisonBuilder.ZeroSmall).MedianP50Ratio.Should().Be(1.5m);
        result.Result.Should().Be(PerfBenchmarkComparisonResult.SuspectedRegression);
    }

    [Test]
    public void It_rejects_every_baseline_results_json_copied_over_its_candidate()
    {
        for (int pair = 1; pair <= 5; pair++)
        {
            CopyFromBaseline(pair, "results.json");
        }

        PerfBenchmarkComparisonInput loaded = PerfBenchmarkComparisonLoader.Load(_directory, _input.Profile);

        loaded.LoadErrors.Should().HaveCount(5);
        loaded
            .LoadErrors.Should()
            .AllSatisfy(error => error.Should().Contain("results.json is not the one the side measured"));
        PerfBenchmarkComparison
            .Compare(loaded)
            .ShouldBeInvalidBecause("pair 1 candidate: the planned side is missing");
    }

    [TestCase("results.json")]
    [TestCase("run-manifest.json")]
    [TestCase(PerfBenchmarkSideResult.FileName)]
    [TestCase(PerfBenchmarkEnvironment.FileName)]
    [TestCase(PerfBenchmarkMetrics.SamplesFileName)]
    public void It_is_invalid(string fileName)
    {
        CopyFromBaseline(1, fileName);

        PerfBenchmarkComparison
            .Compare(PerfBenchmarkComparisonLoader.Load(_directory, _input.Profile))
            .ShouldBeInvalidBecause("pair 1 candidate");
    }
}
