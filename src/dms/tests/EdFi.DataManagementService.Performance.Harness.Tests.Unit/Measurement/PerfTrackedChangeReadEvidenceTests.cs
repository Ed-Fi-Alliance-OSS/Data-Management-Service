// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.Harness.Results;
using EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;
using EdFi.DataManagementService.Performance.TrackedIndex.Measurement;
using FluentAssertions;
using Npgsql;

namespace EdFi.DataManagementService.Performance.Harness.Tests.Unit.Measurement;

internal static class ReadEvidenceSamples
{
    public static readonly TimeSpan Elapsed = TimeSpan.FromTicks(12_345);

    public static readonly PerfTrackedChangeStatementInput Page = Input("page", returnsPage: true);

    public static readonly PerfTrackedChangeStatementInput Count = Input("count", returnsPage: false);

    public static readonly IReadOnlyList<object[]> PageRows =
    [
        [1L, "a"],
        [2L, DBNull.Value],
    ];

    public static readonly IReadOnlyList<object[]> CountRows =
    [
        [567L],
    ];

    public static PerfTrackedChangeStatementResult Result(PerfTrackedChangeStatementInput input) =>
        PerfTrackedChangeStatementResult.FromRows(input, input.ReturnsPage ? PageRows : CountRows);

    private static PerfTrackedChangeStatementInput Input(string shapeId, bool returnsPage) =>
        new(shapeId, "strategy", returnsPage, new RelationalCommand("SELECT 1", []));
}

[TestFixture]
public class Given_The_Rows_Of_A_Tracked_Change_Statement
{
    [Test]
    public void It_reports_the_rows_of_a_page_and_the_number_of_a_count()
    {
        ReadEvidenceSamples.Result(ReadEvidenceSamples.Page).Value.Should().Be(2);
        ReadEvidenceSamples.Result(ReadEvidenceSamples.Count).Value.Should().Be(567);
    }

    [Test]
    public void It_hashes_every_value_in_order()
    {
        object[][][] variants =
        [
            [
                [1L, "a"],
                [2L, DBNull.Value],
            ],
            [
                [2L, DBNull.Value],
                [1L, "a"],
            ],
            [
                [1L, "a"],
                [2L, "b"],
            ],
            [
                [1L, "a"],
            ],
            [],
        ];

        variants
            .Select(rows =>
                PerfTrackedChangeStatementResult.FromRows(ReadEvidenceSamples.Page, rows).RowsSha256
            )
            .Should()
            .OnlyHaveUniqueItems();
    }

    [Test]
    public void It_refuses_a_count_that_is_not_one_number()
    {
        object[][][] variants =
        [
            [],
            [
                [1L],
                [2L],
            ],
            [
                [1L, 2L],
            ],
        ];

        foreach (object[][] rows in variants)
        {
            FluentActions
                .Invoking(() => PerfTrackedChangeStatementResult.FromRows(ReadEvidenceSamples.Count, rows))
                .Should()
                .Throw<PerfObservationException>();
        }
    }
}

[TestFixture]
public class Given_Postgresql_Read_Evidence_For_A_Tracked_Change_Statement
{
    private const string PagePlan = """
        [{"Plan": {"Node Type": "Limit", "Actual Rows": 2.00, "Actual Loops": 1,
            "Shared Hit Blocks": 40, "Shared Read Blocks": 3,
            "Plans": [{"Node Type": "Seq Scan", "Actual Rows": 9, "Actual Loops": 1,
                "Shared Hit Blocks": 40, "Shared Read Blocks": 3}]},
          "Planning": {"Shared Hit Blocks": 500, "Shared Read Blocks": 0},
          "Planning Time": 0.1, "Execution Time": 0.2}]
        """;

    private static readonly string _countPlan = PagePlan.Replace("2.00", "1", StringComparison.Ordinal);

    private static PerfTrackedChangeReadEvidence Assemble(
        PerfTrackedChangeStatementInput input,
        string explainJson,
        long expectedValue,
        TimeSpan? elapsed = null,
        string? planning = PerfTrackedChangeReadEvidence.FreshPlanning
    ) =>
        PerfTrackedChangeReadEvidence.FromPostgresql(
            input,
            expectedValue,
            elapsed ?? ReadEvidenceSamples.Elapsed,
            ReadEvidenceSamples.Result(input),
            explainJson,
            planning
        );

    [Test]
    public void It_adds_the_root_buffers_only_and_keeps_the_time_and_raw_plan()
    {
        PerfTrackedChangeReadEvidence evidence = Assemble(ReadEvidenceSamples.Page, PagePlan, 2);

        evidence.ShapeId.Should().Be("page");
        evidence.Reads.Should().Be(43);
        evidence.ElapsedMs.Should().Be(1.2345);
        evidence.Result.Should().Be(ReadEvidenceSamples.Result(ReadEvidenceSamples.Page));
        evidence.ActualPlan.Should().Be(PagePlan);
        evidence.StatisticsText.Should().BeNull();
    }

    [TestCase("1 prepared statements, force_custom_plan")]
    [TestCase("0 prepared statements, auto")]
    [TestCase("0 prepared statements, force_generic_plan")]
    [TestCase(null)]
    public void It_refuses_a_session_that_may_reuse_a_plan(string? planning) =>
        Refuses(() => Assemble(ReadEvidenceSamples.Page, PagePlan, 2, planning: planning), "reused plan");

    [Test]
    public void It_reports_the_counted_value_and_not_the_one_row_the_plan_produced() =>
        Assemble(ReadEvidenceSamples.Count, _countPlan, 567).Result.Value.Should().Be(567);

    [Test]
    public void It_refuses_a_value_the_fixture_does_not_expect()
    {
        Refuses(() => Assemble(ReadEvidenceSamples.Page, PagePlan, 3), "returned 2, not 3");
        Refuses(() => Assemble(ReadEvidenceSamples.Count, _countPlan, 1), "returned 567, not 1");
    }

    [Test]
    public void It_refuses_a_time_the_clock_could_not_resolve() =>
        Refuses(
            () => Assemble(ReadEvidenceSamples.Page, PagePlan, 2, TimeSpan.Zero),
            "clock did not advance"
        );

    [TestCase("\"Actual Rows\": 2.00", "\"Actual Rows\": 3", "produced 3 rows")]
    [TestCase("\"Actual Rows\": 2.00, \"Actual Loops\": 1", "\"Plan Rows\": 2", "produced")]
    [TestCase("\"Actual Loops\": 1,\n    \"Shared", "\"Actual Loops\": 2,\n    \"Shared", "in 2 loops")]
    [TestCase("\"Shared Hit Blocks\": 40, ", "", "Shared Hit Blocks")]
    [TestCase(
        "\"Shared Hit Blocks\": 40, \"Shared Read Blocks\": 3",
        "\"Shared Hit Blocks\": 0, \"Shared Read Blocks\": 0",
        "no reads"
    )]
    [TestCase("}]\n", "}, {}]\n", "exactly one statement")]
    public void It_refuses_an_incomplete_or_ambiguous_plan(string present, string changed, string reason)
    {
        string plan = PagePlan.ReplaceLineEndings("\n") + "\n";
        int index = plan.IndexOf(present, StringComparison.Ordinal);
        index.Should().BeGreaterThanOrEqualTo(0);

        Refuses(
            () =>
                Assemble(
                    ReadEvidenceSamples.Page,
                    plan[..index] + changed + plan[(index + present.Length)..],
                    2
                ),
            reason
        );
    }

    internal static void Refuses(Func<PerfTrackedChangeReadEvidence> assemble, string reason) =>
        FluentActions
            .Invoking(assemble)
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage($"*{reason}*");
}

[TestFixture]
public class Given_A_Tracked_Change_Connection_String_That_Prepares_Statements
{
    [Test]
    public void It_turns_automatic_preparation_and_pooling_off_and_keeps_every_other_setting()
    {
        const string configured =
            "Host=db;Database=bench;Pooling=true;Max Auto Prepare=256;Auto Prepare Min Usages=1";

        NpgsqlConnectionStringBuilder pinned = new(
            PerfTrackedChangeIndexDatabase.BenchmarkConnectionString(configured)
        );

        pinned.MaxAutoPrepare.Should().Be(0);
        pinned.Pooling.Should().BeFalse();
        pinned.MaxAutoPrepare = 256;
        pinned.Pooling = true;
        pinned.EquivalentTo(new NpgsqlConnectionStringBuilder(configured)).Should().BeTrue();
    }
}

[TestFixture]
public class Given_Mssql_Read_Evidence_For_A_Tracked_Change_Statement
{
    private const string Plan = """
        <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan"><BatchSequence><Batch><Statements>
        <StmtSimple StatementId="1"><QueryPlan><RelOp NodeId="0"><RunTimeInformation>
        <RunTimeCountersPerThread Thread="0" ActualRows="2" /></RunTimeInformation></RelOp><ParameterList>
        <ColumnReference Column="@Claim" ParameterCompiledValue="(255901)" ParameterRuntimeValue="(255901)" />
        <ColumnReference Column="@Limit" ParameterCompiledValue="(500)" ParameterRuntimeValue="(500)" />
        </ParameterList></QueryPlan></StmtSimple>
        </Statements></Batch></BatchSequence></ShowPlanXML>
        """;

    private static PerfTrackedChangeReadEvidence Assemble(
        IReadOnlyList<string> plans,
        IReadOnlyList<object[]>? replayedRows = null,
        long logicalReads = 77,
        long expectedValue = 2,
        TimeSpan? elapsed = null,
        IReadOnlyList<long>? planExecutions = null
    ) =>
        PerfTrackedChangeReadEvidence.FromMssql(
            ReadEvidenceSamples.Page,
            expectedValue,
            elapsed ?? ReadEvidenceSamples.Elapsed,
            ReadEvidenceSamples.Result(ReadEvidenceSamples.Page),
            replayedRows ?? ReadEvidenceSamples.PageRows,
            new MssqlPlanCaptureResult(
                plans,
                "statistics",
                new PerfDatabaseMetrics(null, null, null, logicalReads, 0, 0, 0)
            ),
            planExecutions ?? [2]
        );

    private static void Refuses(Func<PerfTrackedChangeReadEvidence> assemble, string reason) =>
        Given_Postgresql_Read_Evidence_For_A_Tracked_Change_Statement.Refuses(assemble, reason);

    [Test]
    public void It_keeps_the_logical_reads_the_client_time_and_the_raw_plan_and_statistics()
    {
        PerfTrackedChangeReadEvidence evidence = Assemble([Plan]);

        evidence.Reads.Should().Be(77);
        evidence.ElapsedMs.Should().Be(1.2345);
        evidence.Result.Value.Should().Be(2);
        evidence.ActualPlan.Should().Be(Plan);
        evidence.StatisticsText.Should().Be("statistics");
    }

    [Test]
    public void It_refuses_anything_but_one_actual_plan_of_one_statement()
    {
        const string reason = "exactly one statement";
        Refuses(() => Assemble([]), reason);
        Refuses(() => Assemble([Plan, Plan]), reason);
        Refuses(
            () => Assemble([Plan.Replace("RunTimeCountersPerThread", "Other", StringComparison.Ordinal)]),
            reason
        );
        Refuses(
            () =>
                Assemble([
                    Plan.Replace("</Statements>", "<StmtSimple /></Statements>", StringComparison.Ordinal),
                ]),
            reason
        );
    }

    [TestCase("ParameterCompiledValue=\"(255901)\"", "ParameterCompiledValue=\"(255901001)\"")]
    [TestCase("ParameterCompiledValue=\"(255901)\"", "")]
    [TestCase("ParameterRuntimeValue=\"(255901)\"", "")]
    [TestCase("ParameterList", "Other")]
    public void It_refuses_a_plan_compiled_for_other_parameter_values(string present, string changed)
    {
        Plan.Should().Contain(present);

        Refuses(
            () => Assemble([Plan.Replace(present, changed, StringComparison.Ordinal)]),
            "not compiled for its own parameter values"
        );
    }

    [Test]
    public void It_refuses_a_plan_that_cannot_be_matched_to_the_one_that_was_timed()
    {
        long[][] variants =
        [
            [],
            [1],
            [2, 2],
        ];

        foreach (long[] executions in variants)
        {
            Refuses(() => Assemble([Plan], planExecutions: executions), "cannot be matched to the timed one");
        }
    }

    [Test]
    public void It_refuses_a_replay_that_returned_other_rows() =>
        Refuses(
            () =>
                Assemble(
                    [Plan],
                    replayedRows:
                    [
                        [1L, "a"],
                        [3L, DBNull.Value],
                    ]
                ),
            "other rows"
        );

    [Test]
    public void It_refuses_missing_reads_an_unexpected_value_and_an_unresolved_time()
    {
        Refuses(() => Assemble([Plan], logicalReads: 0), "no reads");
        Refuses(() => Assemble([Plan], expectedValue: 1), "returned 2, not 1");
        Refuses(() => Assemble([Plan], elapsed: TimeSpan.Zero), "clock did not advance");
    }
}
