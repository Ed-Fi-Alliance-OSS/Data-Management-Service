// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.Harness.Results;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;
using EdFi.DataManagementService.Performance.TrackedIndex.Measurement;
using FluentAssertions;

namespace EdFi.DataManagementService.Performance.Harness.Tests.Unit.Measurement;

internal static class WriteEvidenceSamples
{
    public static readonly TimeSpan Elapsed = TimeSpan.FromTicks(12_345);

    public static readonly PerfTrackedChangeWriteInput Input = new(
        new PerfTrackedWriteShape(PerfTrackedWriteKind.Tombstone, "StudentContactAssociation"),
        new PerfSeedTable(
            new DbTableName(
                new DbSchemaName(PerfTrackedChangeWriteInput.InputSchema),
                "Tombstone-StudentContactAssociation"
            ),
            ["ChangeVersion"],
            []
        ),
        FirstChangeVersion: 11,
        Rows: 3
    );

    /// <summary>
    /// The plan of a variant's insert of any input.
    /// </summary>
    public static string Plan(
        PerfProvider provider,
        PerfTrackedChangeWriteInput input,
        PerfVariant variant,
        int reads,
        string comment = ""
    )
    {
        string target = input.Shape.ResourceName;
        string source = input.Table.Table.Name;
        if (provider == PerfProvider.Postgresql)
        {
            return $$"""
                [{"Plan": {"Node Type": "ModifyTable", "Operation": "Insert", "Relation Name": "{{target}}",
                    "Schema": "tracked_changes_edfi", "Actual Rows": 0, "Actual Loops": 1,
                    "Shared Hit Blocks": {{reads}}, "Shared Read Blocks": 0,
                    "Plans": [{"Node Type": "Index Scan", "Relation Name": "{{source}}", "Schema": "perf_input",
                        "Actual Rows": {{input.Rows}}, "Actual Loops": 1}]}, "Execution Time": 1}]
                """;
        }

        string maintained = string.Concat(
            PerfTrackedIndexDefinition
                .FromOverlay(provider)
                .Where(index => index.Table == target && variant == PerfVariant.Candidate)
                .Select(index =>
                    $"""<Object Schema="[tracked_changes_edfi]" Table="[{target}]" Index="[{index.Name}]" IndexKind="NonClustered" />"""
                )
        );
        return PlanSamples.Showplan(
            $"""
            <RelOp PhysicalOp="Clustered Index Insert"><Update>
            <Object Schema="[tracked_changes_edfi]" Table="[{target}]" Index="[PK]" IndexKind="Clustered" />{maintained}
            <RelOp PhysicalOp="Clustered Index Scan"><IndexScan>
            <Object Schema="[perf_input]" Table="[{source}]" Index="[PK2]" IndexKind="Clustered" />
            </IndexScan></RelOp></Update></RelOp>
            """,
            "INSERT",
            comment
        );
    }

    public static void Refuses(Action assemble, string reason) =>
        assemble
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage($"*'Tombstone-StudentContactAssociation' is refused*{reason}*");
}

[TestFixture]
public class Given_Postgresql_Write_Evidence
{
    private const string Plan = """
        [{"Plan": {"Node Type": "ModifyTable", "Operation": "Insert",
            "Relation Name": "StudentContactAssociation", "Schema": "tracked_changes_edfi",
            "Actual Rows": 0.00, "Actual Loops": 1, "Shared Hit Blocks": 40, "Shared Read Blocks": 3,
            "Plans": [{"Node Type": "Sort", "Actual Rows": 3.00, "Actual Loops": 1,
                "Plans": [{"Node Type": "Seq Scan", "Relation Name": "Tombstone-StudentContactAssociation",
                    "Schema": "perf_input", "Actual Rows": 3, "Actual Loops": 1}]}]},
          "Planning": {"Shared Hit Blocks": 500, "Shared Read Blocks": 0},
          "Planning Time": 0.1, "Execution Time": 0.2}]
        """;

    private static PerfTrackedChangeWriteEvidence Assemble(
        string plan = Plan,
        long insertedRows = 3,
        TimeSpan? elapsed = null
    ) =>
        PerfTrackedChangeWriteEvidence.FromPostgresql(
            WriteEvidenceSamples.Input,
            PerfVariant.Candidate,
            elapsed ?? WriteEvidenceSamples.Elapsed,
            plan,
            insertedRows
        );

    [Test]
    public void It_keeps_the_statement_time_rows_root_buffers_and_raw_plan() =>
        Assemble()
            .Should()
            .Be(
                new PerfTrackedChangeWriteEvidence(
                    "Tombstone-StudentContactAssociation",
                    PerfVariant.Candidate,
                    WriteEvidenceSamples.Input.InsertSql,
                    1.2345,
                    3,
                    43,
                    Plan,
                    null
                )
            );

    [TestCase("\"Operation\": \"Insert\"", "\"Operation\": \"Update\"")]
    [TestCase("\"Schema\": \"tracked_changes_edfi\"", "\"Schema\": \"edfi\"")]
    [TestCase("\"Relation Name\": \"StudentContactAssociation\"", "\"Relation Name\": \"Contact\"")]
    [TestCase("\"Actual Rows\": 3.00", "\"Actual Rows\": 2.00")]
    [TestCase("\"Plans\":", "\"Other\":")]
    public void It_refuses_the_plan_of_another_insert(string text, string replacement) =>
        WriteEvidenceSamples.Refuses(
            () => Assemble(Plan.Replace(text, replacement, StringComparison.Ordinal)),
            "its plan is"
        );

    [TestCase("Tombstone-StudentContactAssociation", "KeyChange-StudentContactAssociation")]
    [TestCase("perf_input", "edfi")]
    [TestCase("\"Relation Name\": \"Tombstone-StudentContactAssociation\",", "")]
    [TestCase(
        "\"Actual Loops\": 1}]}]",
        "\"Actual Loops\": 1}, {\"Relation Name\": \"Contact\", \"Schema\": \"edfi\"}]}]"
    )]
    public void It_refuses_a_plan_that_did_not_read_its_input_alone(string text, string replacement)
    {
        Plan.Should().Contain(text);
        WriteEvidenceSamples.Refuses(
            () => Assemble(Plan.Replace(text, replacement, StringComparison.Ordinal)),
            "its plan reads"
        );
    }

    [Test]
    public void It_refuses_a_plan_without_buffers() =>
        FluentActions
            .Invoking(() => Assemble(Plan.Replace("Shared Read Blocks", "Other", StringComparison.Ordinal)))
            .Should()
            .Throw<PerfObservationException>();

    [TestCase(0)]
    [TestCase(2)]
    [TestCase(4)]
    public void It_refuses_other_than_all_input_rows(long insertedRows) =>
        WriteEvidenceSamples.Refuses(
            () => Assemble(insertedRows: insertedRows),
            $"{insertedRows} of its 3 rows"
        );

    [Test]
    public void It_refuses_a_time_or_reads_of_zero()
    {
        WriteEvidenceSamples.Refuses(() => Assemble(elapsed: TimeSpan.Zero), "00:00:00 and 43 reads");
        WriteEvidenceSamples.Refuses(
            () => Assemble(Plan.Replace(": 40, \"Shared Read Blocks\": 3", ": 0, \"Shared Read Blocks\": 0")),
            "and 0 reads"
        );
    }
}

[TestFixture]
public class Given_Mssql_Write_Evidence
{
    private static readonly string _candidateIndex = PerfTrackedIndexDefinition
        .FromOverlay(PerfProvider.Mssql)
        .Single(index => index.Table == "StudentContactAssociation")
        .Name;

    private static readonly string _baselinePlan = """
        <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan"><BatchSequence><Batch><Statements>
        <StmtSimple StatementId="1" StatementType="INSERT"><QueryPlan><RelOp NodeId="0"><Update>
        <Object Database="[d]" Schema="[tracked_changes_edfi]" Table="[StudentContactAssociation]" Index="[PK]" IndexKind="Clustered" />
        <RelOp NodeId="1"><IndexScan>
        <Object Database="[d]" Schema="[perf_input]" Table="[Tombstone-StudentContactAssociation]" Index="[PK2]" IndexKind="Clustered" />
        </IndexScan></RelOp></Update></RelOp></QueryPlan></StmtSimple>
        </Statements></Batch></BatchSequence></ShowPlanXML>
        """;

    private static readonly string _candidatePlan = _baselinePlan.Replace(
        "<RelOp NodeId=\"1\">",
        $"""
        <Object Database="[d]" Schema="[tracked_changes_edfi]" Table="[StudentContactAssociation]" Index="[{_candidateIndex}]" IndexKind="NonClustered" /><RelOp NodeId="1">
        """,
        StringComparison.Ordinal
    );

    private static PerfTrackedChangeWriteEvidence Assemble(
        string plan,
        PerfVariant variant,
        long insertedRows = 3,
        TimeSpan? elapsed = null
    ) =>
        PerfTrackedChangeWriteEvidence.FromMssql(
            WriteEvidenceSamples.Input,
            variant,
            new MssqlPlanCaptureResult(
                [plan],
                "raw statistics",
                new PerfDatabaseMetrics(null, null, null, 77, 1, 2, 3)
            )
            {
                Elapsed = elapsed ?? WriteEvidenceSamples.Elapsed,
            },
            insertedRows
        );

    [Test]
    public void It_keeps_the_statement_time_rows_reads_and_raw_text()
    {
        Assemble(_candidatePlan, PerfVariant.Candidate)
            .Should()
            .Be(
                new PerfTrackedChangeWriteEvidence(
                    "Tombstone-StudentContactAssociation",
                    PerfVariant.Candidate,
                    WriteEvidenceSamples.Input.InsertSql,
                    1.2345,
                    3,
                    77,
                    _candidatePlan,
                    "raw statistics"
                )
            );
        Assemble(_baselinePlan, PerfVariant.Baseline).Variant.Should().Be(PerfVariant.Baseline);
    }

    [Test]
    public void It_refuses_an_insert_that_maintained_the_other_variants_indexes()
    {
        WriteEvidenceSamples.Refuses(() => Assemble(_candidatePlan, PerfVariant.Baseline), _candidateIndex);
        WriteEvidenceSamples.Refuses(() => Assemble(_baselinePlan, PerfVariant.Candidate), "maintains");
    }

    [Test]
    public void It_refuses_the_plan_of_another_statement()
    {
        WriteEvidenceSamples.Refuses(
            () => Assemble(_baselinePlan.Replace("\"INSERT\"", "\"UPDATE\""), PerfVariant.Baseline),
            "not one insert"
        );
        WriteEvidenceSamples.Refuses(
            () =>
                Assemble(
                    _baselinePlan.Replace(
                        "</Statements>",
                        "<StmtSimple StatementType=\"INSERT\" /></Statements>"
                    ),
                    PerfVariant.Baseline
                ),
            "2 statements"
        );
        WriteEvidenceSamples.Refuses(
            () =>
                Assemble(
                    _baselinePlan.Replace("[StudentContactAssociation]", "[Contact]"),
                    PerfVariant.Baseline
                ),
            "its plan writes"
        );
        WriteEvidenceSamples.Refuses(
            () => Assemble(_baselinePlan.Replace("[tracked_changes_edfi]", "[edfi]"), PerfVariant.Baseline),
            "writes 0 objects"
        );
    }

    [TestCase("[Tombstone-StudentContactAssociation]", "[KeyChange-StudentContactAssociation]")]
    [TestCase("[perf_input]", "[edfi]")]
    [TestCase("IndexScan>", "Other>")]
    [TestCase(
        "</IndexScan></RelOp>",
        "</IndexScan></RelOp><RelOp><TableScan><Object Schema=\"[edfi]\" Table=\"[Contact]\" /></TableScan></RelOp>"
    )]
    public void It_refuses_a_plan_that_did_not_read_its_input_alone(string text, string replacement)
    {
        _baselinePlan.Should().Contain(text);
        WriteEvidenceSamples.Refuses(
            () =>
                Assemble(
                    _baselinePlan.Replace(text, replacement, StringComparison.Ordinal),
                    PerfVariant.Baseline
                ),
            "its plan reads"
        );
    }

    [Test]
    public void It_refuses_missing_rows_and_a_time_of_zero()
    {
        WriteEvidenceSamples.Refuses(
            () => Assemble(_baselinePlan, PerfVariant.Baseline, insertedRows: 2),
            "2 of its 3 rows"
        );
        WriteEvidenceSamples.Refuses(
            () => Assemble(_baselinePlan, PerfVariant.Baseline, elapsed: TimeSpan.Zero),
            "it took 00:00:00"
        );
    }
}
