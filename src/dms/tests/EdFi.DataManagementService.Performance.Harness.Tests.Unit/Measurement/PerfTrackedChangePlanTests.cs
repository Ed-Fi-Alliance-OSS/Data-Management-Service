// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Measurement;
using FluentAssertions;

namespace EdFi.DataManagementService.Performance.Harness.Tests.Unit.Measurement;

/// <summary>
/// Plans reduced from the ones both engines returned for the smoke fixture, then varied one property at
/// a time.
/// </summary>
internal static class PlanSamples
{
    public const string SchoolIndex = "IX_StudentSchoolAssociation_OldSchoolId_Unified_Auth";

    public const string ContactIndex = "IX_StudentContactAssociation_OldStudent_DocumentId_Auth";

    public static readonly PerfReadChangesViewCell StudentView = new(
        ReadChangesAuthViewKind.Student,
        PerfSubjectCardinality.District
    );

    public static readonly PerfReadChangesViewCell ContactView = new(
        ReadChangesAuthViewKind.Contact,
        PerfSubjectCardinality.District
    );

    public static PerfTrackedChangePlan Postgresql(string node) =>
        PerfTrackedChangePlan.Read(PerfProvider.Postgresql, $$"""[{"Plan": {{node}}}]""");

    public static string Node(string properties, params string[] children) =>
        $$"""{"Actual Rows": 3.50, "Actual Loops": 2, {{properties}}, "Plans": [{{string.Join(",", children)}}]}""";

    public static string Scan(
        string nodeType,
        string schema,
        string table,
        string alias,
        string properties = ""
    ) => $$"""
        {"Node Type": "{{nodeType}}", "Schema": "{{schema}}", "Relation Name": "{{table}}", "Alias": "{{alias}}",
         "Actual Rows": 3.50, "Actual Loops": 2{{properties}}}
        """;

    public static string Side(string relationship, string node) =>
        $$"""{"Parent Relationship": "{{relationship}}", {{node.TrimStart()[1..]}}""";

    /// <summary>
    /// A whole EXPLAIN document whose root produced its rows in one loop.
    /// </summary>
    public static string Explain(string node, long rows, int reads, string properties = "") => $$"""
        [{"Execution Time": 1{{properties}}, "Plan": {"Node Type": "Limit", "Actual Rows": {{rows}}, "Actual Loops": 1,
          "Shared Hit Blocks": {{reads - 1}}, "Shared Read Blocks": 1, "Plans": [{{node}}]} }]
        """;

    /// <summary>
    /// A whole actual plan of one statement, compiled for the values it ran with.
    /// </summary>
    public static string Showplan(string relOps, string statementType = "SELECT", string comment = "") => $"""
        <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan">
        <!-- {comment} --><BatchSequence><Batch><Statements>
        <StmtSimple StatementId="1" StatementType="{statementType}"><QueryPlan>{relOps}<ParameterList>
        <ColumnReference Column="@Claim" ParameterCompiledValue="(255901)" ParameterRuntimeValue="(255901)" />
        </ParameterList></QueryPlan></StmtSimple>
        </Statements></Batch></BatchSequence></ShowPlanXML>
        """;

    public static PerfTrackedChangePlan Mssql(string relOps) =>
        PerfTrackedChangePlan.Read(
            PerfProvider.Mssql,
            $"""<ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan">{relOps}</ShowPlanXML>"""
        );

    public static string RelOp(
        string physicalOp,
        string table,
        string index,
        string alias,
        string seekColumn = "",
        string schema = "tracked_changes_edfi",
        string attributes = "",
        int executions = 4
    )
    {
        string seek =
            seekColumn.Length == 0
                ? ""
                : $"""
                    <SeekPredicates><SeekPredicateNew><SeekKeys><Prefix ScanType="EQ">
                    <RangeColumns><ColumnReference Column="{seekColumn}" /></RangeColumns>
                    <RangeExpressions><ScalarOperator><Identifier>
                    <ColumnReference Column="TargetEducationOrganizationId" />
                    </Identifier></ScalarOperator></RangeExpressions>
                    </Prefix></SeekKeys></SeekPredicateNew></SeekPredicates>
                    """;
        return $"""
            <RelOp PhysicalOp="{physicalOp}"><RunTimeInformation>
            <RunTimeCountersPerThread Thread="0" ActualRows="0" ActualExecutions="0" />
            <RunTimeCountersPerThread Thread="1" ActualRows="7" ActualExecutions="{executions}" />
            </RunTimeInformation><IndexScan{attributes}>
            <Object Schema="[{schema}]" Table="[{table}]" Index="[{index}]" Alias="[{alias}]" TableReferenceId="1" />
            {seek}</IndexScan></RelOp>
            """;
    }
}

[TestFixture]
public class Given_A_Postgresql_Plan_That_Reads_A_Tracked_Table
{
    private const string Table = "StudentSchoolAssociation";
    private const string Cond =
        """, "Index Cond": "(ssa_tc.\"OldSchoolId_Unified\" = edorg_1.\"TargetEducationOrganizationId\")" """;

    private static PerfTrackedIndexSeekUse Use(string node) =>
        PerfTrackedIndexSeekUse
            .Evaluate(PerfProvider.Postgresql, PlanSamples.StudentView, PlanSamples.Postgresql(node))
            .Should()
            .ContainSingle()
            .Subject;

    private static string IndexScan(
        string nodeType,
        string properties,
        string index = PlanSamples.SchoolIndex
    ) =>
        PlanSamples.Scan(
            nodeType,
            "tracked_changes_edfi",
            Table,
            "ssa_tc",
            $$""", "Index Name": "{{index}}"{{properties}}"""
        );

    [TestCase("Index Only Scan")]
    [TestCase("Index Scan")]
    public void It_verifies_an_index_read_bounded_by_the_key(string nodeType)
    {
        PerfTrackedIndexSeekUse use = Use(
            PlanSamples.Node("\"Node Type\": \"Append\"", IndexScan(nodeType, Cond))
        );

        use.IsVerified.Should().BeTrue();
        use.ReferencesInView.Should().Be(1);
        PerfTrackedTableAccess access = use.Accesses.Should().ContainSingle().Subject;
        access.Reference.Should().Be("ssa_tc");
        access.Operator.Should().Be(nodeType);
        access.SeekColumns.Should().Equal("OldSchoolId_Unified");
        access.Executions.Should().Be(2);
        access.Rows.Should().Be(7);
    }

    [TestCase(
        """, "Filter": "(ssa_tc.\"OldSchoolId_Unified\" = edorg_1.\"TargetEducationOrganizationId\")" """,
        TestName = "It_does_not_verify_a_key_that_only_filters"
    )]
    [TestCase(
        """, "Index Cond": "(ssa_tc.\"OldEntryDate\" = x.\"OldSchoolId_Unified\")" """,
        TestName = "It_does_not_verify_the_key_name_on_another_table"
    )]
    [TestCase(
        """, "Index Cond": "(ssa_tc.\"OldEntryDate\" = 'it''s ssa_tc.\"OldSchoolId_Unified\"'::text)" """,
        TestName = "It_does_not_verify_the_key_name_inside_a_literal"
    )]
    [TestCase("", TestName = "It_does_not_verify_a_full_index_read")]
    public void It_does_not_verify(string properties) =>
        Use(IndexScan("Index Only Scan", properties)).IsVerified.Should().BeFalse();

    [Test]
    public void It_does_not_verify_another_index_or_a_sequential_or_unexecuted_read()
    {
        Use(IndexScan("Index Scan", Cond, "PK_other")).IsVerified.Should().BeFalse();
        Use(PlanSamples.Scan("Seq Scan", "tracked_changes_edfi", Table, "ssa_tc"))
            .IsVerified.Should()
            .BeFalse();

        PerfTrackedIndexSeekUse neverRan = Use(
            IndexScan("Index Only Scan", Cond).Replace("\"Actual Loops\": 2", "\"Actual Loops\": 0")
        );
        neverRan.IsVerified.Should().BeFalse();
        neverRan.Accesses.Should().ContainSingle().Which.Executions.Should().Be(0);
    }

    [Test]
    public void It_reports_a_bitmap_read_but_does_not_verify_it()
    {
        PerfTrackedIndexSeekUse use = Use(
            PlanSamples.Node(
                $$"""
                "Node Type": "Bitmap Heap Scan", "Schema": "tracked_changes_edfi", "Relation Name": "{{Table}}",
                "Alias": "ssa_tc"
                """,
                $$"""{"Node Type": "Bitmap Index Scan", "Index Name": "{{PlanSamples.SchoolIndex}}"{{Cond}}}"""
            )
        );

        use.IsVerified.Should().BeFalse();
        use.Accesses.Should().ContainSingle().Which.Index.Should().Be(PlanSamples.SchoolIndex);
    }

    [Test]
    public void It_ignores_the_live_table_of_the_same_name() =>
        PlanSamples
            .Postgresql(PlanSamples.Scan("Seq Scan", "edfi", Table, "ssa"))
            .Accesses.Should()
            .BeEmpty();

    [TestCase("\"Schema\": \"tracked_changes_edfi\", ", "", "no 'Schema'")]
    [TestCase("\"Actual Loops\": 2", "\"Plan Width\": 8", "no 'Actual Loops'")]
    [TestCase("\"Index Name\"", "\"Other\"", "no 'Index Name'")]
    [TestCase("\"Index Scan\"", "\"Custom Scan\"", "'Custom Scan'")]
    public void It_refuses_a_plan_it_cannot_interpret(string present, string changed, string reason)
    {
        string node = IndexScan("Index Scan", Cond);
        node.Should().Contain(present);

        FluentActions
            .Invoking(() => PlanSamples.Postgresql(node.Replace(present, changed, StringComparison.Ordinal)))
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage($"*{reason}*");
    }

    [Test]
    public void It_refuses_a_tracked_table_the_view_does_not_read() =>
        FluentActions
            .Invoking(() => Use(PlanSamples.Scan("Seq Scan", "tracked_changes_edfi", "Contact", "c")))
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage("*reads Contact*");
}

[TestFixture]
public class Given_A_Postgresql_Plan_With_A_Join
{
    private const string NullFilter = """, "Filter": "(live.\"DocumentId\" IS NULL)" """;
    private const string JoinFilter = """
        , "Join Filter": "(live.\"Student_StudentUniqueId\" = c.\"OldStudent_StudentUniqueId\")",
        "Rows Removed by Join Filter": 40
        """;
    private const string OuterCond =
        """, "Index Name": "UX", "Index Cond": "((live.\"SchoolId\")::bigint = (c.\"OldSchoolId\")::bigint)" """;
    private const string ConstantCond =
        """, "Index Name": "UX", "Index Cond": "(live.\"SchoolId\" = '1'::bigint)" """;

    private static readonly string _outer = PlanSamples.Scan(
        "Seq Scan",
        "tracked_changes_edfi",
        "StudentSchoolAssociation",
        "c"
    );

    private static string Live(string nodeType = "Seq Scan", string properties = "") =>
        PlanSamples.Scan(nodeType, "edfi", "StudentSchoolAssociation", "live", properties);

    private static IReadOnlyList<PerfAntiJoin> AntiJoins(
        string nodeType,
        string joinType,
        string properties,
        string inner,
        string? outer = null
    ) =>
        PlanSamples
            .Postgresql(
                PlanSamples.Node(
                    $"\"Node Type\": \"{nodeType}\", \"Join Type\": \"{joinType}\"{properties}",
                    PlanSamples.Side("Outer", outer ?? _outer),
                    PlanSamples.Side("Inner", inner)
                )
            )
            .AntiJoins;

    [TestCase("Anti", "")]
    [TestCase("Left", NullFilter)]
    public void It_recognizes_the_prohibited_form_in_both_spellings(string joinType, string filter)
    {
        string materialized = PlanSamples.Node(
            "\"Node Type\": \"Materialize\"",
            PlanSamples.Side("Outer", Live())
        );

        PerfAntiJoin join = AntiJoins("Nested Loop", joinType, JoinFilter + filter, materialized)
            .Should()
            .ContainSingle()
            .Subject;

        join.Form.Should().Be(PerfAntiJoinForm.PerRowJoinFilter);
        join.JoinType.Should().Be(joinType);
        join.ProbedTables.Should().Equal("edfi.StudentSchoolAssociation");
        join.JoinFilter.Should().Contain("OldStudent_StudentUniqueId");
        join.OuterRows.Should().Be(7);
        join.RowsRemovedByJoinFilter.Should().Be(80);
    }

    [Test]
    public void It_recognizes_the_prohibited_form_over_an_index_read_no_outer_value_bounds() =>
        AntiJoins("Nested Loop", "Anti", JoinFilter, Live("Index Scan", ConstantCond))
            .Should()
            .ContainSingle()
            .Which.Form.Should()
            .Be(PerfAntiJoinForm.PerRowJoinFilter);

    [TestCase("Anti", "")]
    [TestCase("Left", NullFilter)]
    [TestCase("Left", JoinFilter + NullFilter)]
    public void It_accepts_an_index_probe_even_with_a_residual_join_filter(
        string joinType,
        string properties
    ) =>
        AntiJoins("Nested Loop", joinType, properties, Live("Index Scan", OuterCond))
            .Should()
            .ContainSingle()
            .Which.Form.Should()
            .Be(PerfAntiJoinForm.IndexProbe);

    [TestCase("Hash Join", "Anti", "", nameof(PerfAntiJoinForm.Hash))]
    [TestCase("Hash Join", "Left", NullFilter, nameof(PerfAntiJoinForm.Hash))]
    [TestCase("Hash Join", "Anti", JoinFilter, nameof(PerfAntiJoinForm.Hash))]
    [TestCase("Merge Join", "Anti", "", nameof(PerfAntiJoinForm.Merge))]
    public void It_tells_hash_and_merge_anti_joins_apart(
        string nodeType,
        string joinType,
        string properties,
        string form
    ) =>
        AntiJoins(nodeType, joinType, properties, Live())
            .Should()
            .ContainSingle()
            .Which.Form.Should()
            .Be(Enum.Parse<PerfAntiJoinForm>(form));

    [TestCase("Right Anti", "")]
    [TestCase("Right", NullFilter)]
    public void It_finds_the_probed_side_of_a_reversed_join(string joinType, string properties)
    {
        PerfAntiJoin join = AntiJoins("Hash Join", joinType, properties, inner: _outer, outer: Live())
            .Should()
            .ContainSingle()
            .Subject;

        join.Form.Should().Be(PerfAntiJoinForm.Hash);
        join.ProbedTables.Should().Equal("edfi.StudentSchoolAssociation");
    }

    [TestCase("Left", JoinFilter)]
    [TestCase("Left", JoinFilter + """, "Filter": "(c.\"NewEntryDate\" IS NULL)" """)]
    [TestCase("Left", JoinFilter + """, "Filter": "(live.\"DocumentId\" IS NOT NULL)" """)]
    [TestCase("Inner", JoinFilter + NullFilter)]
    [TestCase("Semi", JoinFilter)]
    public void It_does_not_mistake_another_join_for_an_anti_join(string joinType, string properties) =>
        AntiJoins("Nested Loop", joinType, properties, Live()).Should().BeEmpty();

    [Test]
    public void It_refuses_a_join_it_cannot_interpret()
    {
        Refuses(() => AntiJoins("Nested Loop", "Sideways", JoinFilter, Live()), "join type 'Sideways'");
        Refuses(() => AntiJoins("Nested Loop", "Anti", "", Live()), "no recognizable condition");
        Refuses(
            () =>
                PlanSamples.Postgresql(
                    PlanSamples.Node("\"Node Type\": \"Nested Loop\", \"Join Type\": \"Anti\"", _outer)
                ),
            "0 Outer sides"
        );

        static void Refuses(Func<object> read, string reason) =>
            FluentActions
                .Invoking(read)
                .Should()
                .Throw<PerfObservationException>()
                .WithMessage($"*{reason}*");
    }
}

[TestFixture]
public class Given_A_Mssql_Plan_That_Reads_A_Tracked_Table
{
    private const string School = "StudentSchoolAssociation";
    private const string Contact = "StudentContactAssociation";

    private static readonly string _schoolSeek = PlanSamples.RelOp(
        "Index Seek",
        School,
        PlanSamples.SchoolIndex,
        "ssa_tc",
        "OldSchoolId_Unified"
    );

    private static readonly string _contactSeek = PlanSamples.RelOp(
        "Index Seek",
        Contact,
        PlanSamples.ContactIndex,
        "sca_tc",
        "OldStudent_DocumentId"
    );

    private static PerfTrackedIndexSeekUse SchoolUse(string relOps) =>
        PerfTrackedIndexSeekUse
            .Evaluate(PerfProvider.Mssql, PlanSamples.StudentView, PlanSamples.Mssql(relOps))
            .Should()
            .ContainSingle()
            .Subject;

    [Test]
    public void It_verifies_a_covering_seek_on_the_key()
    {
        PerfTrackedIndexSeekUse use = SchoolUse(_schoolSeek);

        use.IsVerified.Should().BeTrue();
        PerfTrackedTableAccess access = use.Accesses.Should().ContainSingle().Subject;
        access.Reference.Should().Be("ssa_tc#1");
        access.SeekColumns.Should().Equal("OldSchoolId_Unified");
        access.Executions.Should().Be(4);
        access.Rows.Should().Be(7);
    }

    [Test]
    public void It_attributes_both_sides_of_the_contact_join_to_their_own_index()
    {
        IReadOnlyList<PerfTrackedIndexSeekUse> uses = PerfTrackedIndexSeekUse.Evaluate(
            PerfProvider.Mssql,
            PlanSamples.ContactView,
            PlanSamples.Mssql(_contactSeek + _schoolSeek + _contactSeek)
        );

        uses.Select(use => (use.Index.Table, use.ReferencesInView, use.Seeks, use.IsVerified))
            .Should()
            .Equal((Contact, 2, 2, true), (School, 2, 1, true));
    }

    [Test]
    public void It_does_not_verify_a_seek_beside_a_scan_of_the_same_index()
    {
        PerfTrackedIndexSeekUse use = SchoolUse(
            _schoolSeek + PlanSamples.RelOp("Index Scan", School, PlanSamples.SchoolIndex, "ssa_tc")
        );

        use.Seeks.Should().Be(1);
        use.IsVerified.Should().BeFalse();
        use.Violations.Should().ContainSingle().Which.Should().Contain("Index Scan");
    }

    [Test]
    public void It_does_not_verify_a_seek_that_needs_a_key_lookup()
    {
        PerfTrackedIndexSeekUse use = SchoolUse(
            _schoolSeek
                + PlanSamples.RelOp(
                    "Clustered Index Seek",
                    School,
                    "PK",
                    "ssa_tc",
                    "ChangeVersion",
                    attributes: " Lookup=\"1\""
                )
        );

        use.IsVerified.Should().BeFalse();
        use.Violations.Should().ContainSingle().Which.Should().Contain("looks up PK");
    }

    [Test]
    public void It_does_not_hold_another_table_against_the_index()
    {
        string others =
            PlanSamples.RelOp("Index Scan", Contact, PlanSamples.ContactIndex, "sca_tc")
            + PlanSamples.RelOp(
                "Index Scan",
                School,
                "live",
                "ssa",
                schema: "edfi",
                attributes: " Lookup=\"1\""
            );

        PerfTrackedIndexSeekUse
            .Evaluate(PerfProvider.Mssql, PlanSamples.ContactView, PlanSamples.Mssql(_schoolSeek + others))
            .Single(use => use.Index.Table == School)
            .IsVerified.Should()
            .BeTrue();
    }

    [Test]
    public void It_does_not_verify_an_unexecuted_seek_or_one_on_another_column()
    {
        SchoolUse(
            _schoolSeek.Replace("ActualExecutions=\"4\"", "ActualExecutions=\"0\"", StringComparison.Ordinal)
        )
            .IsVerified.Should()
            .BeFalse();
        // The key now appears only among the values compared with.
        SchoolUse(
            _schoolSeek
                .Replace("OldSchoolId_Unified", "ChangeVersion", StringComparison.Ordinal)
                .Replace("TargetEducationOrganizationId", "OldSchoolId_Unified", StringComparison.Ordinal)
                .Replace("_ChangeVersion_Auth", "_OldSchoolId_Unified_Auth", StringComparison.Ordinal)
        )
            .IsVerified.Should()
            .BeFalse();
    }

    [TestCase("IndexScan", "TableScan")]
    [TestCase("RunTimeCountersPerThread", "Other")]
    [TestCase(" Alias=", " Other=")]
    public void It_refuses_an_operator_it_cannot_interpret(string present, string changed) =>
        FluentActions
            .Invoking(() =>
                PlanSamples.Mssql(_schoolSeek.Replace(present, changed, StringComparison.Ordinal))
            )
            .Should()
            .Throw<PerfObservationException>();
}
