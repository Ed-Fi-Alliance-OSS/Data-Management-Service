// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Performance.Harness.Fixtures;
using EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;
using FluentAssertions;

namespace EdFi.DataManagementService.Performance.Harness.Tests.Unit.Fixtures;

[TestFixture]
public class Given_The_Physical_States_Of_A_Pair
{
    private static readonly PerfPhysicalObject _table = new("Contact", "rows 10 pages 2", "t.Contact");
    private static readonly PerfPhysicalObject _statistics = new("Contact", "statistics abc", "t.Contact");
    private static readonly PerfPhysicalObject _added = new("IX_Added", "rows 10 pages 1", "t.Contact");

    [Test]
    public void It_accepts_a_candidate_that_only_adds_the_named_indexes()
    {
        Compare([_table, _statistics], [_statistics, _added, _table]).Should().NotThrow();
    }

    [Test]
    public void It_refuses_any_other_difference()
    {
        Refuse([_table, _statistics], [_table], "Only the baseline has*statistics abc");
        Refuse([_table], [_table, _statistics], "Only the candidate has*statistics abc");
        Refuse([_table], [_table with { State = "rows 10 pages 3" }], "Only the candidate has*pages 3");
        Refuse(
            [_table],
            [_table, new("IX_Other", "rows 10", "t.Contact")],
            "Only the candidate has*IX_Other"
        );
        Refuse([_table, _added], [_table, _added], "Only the baseline has*IX_Added");
        Refuse([_table], [_table, _table], "1 and 2 objects");
        Refuse([], [], "0 and 0 objects");

        static void Refuse(PerfPhysicalObject[] baseline, PerfPhysicalObject[] candidate, string reason) =>
            Compare(baseline, candidate)
                .Should()
                .Throw<PerfFixtureLoadException>()
                .WithMessage($"*not alike*{reason}*");
    }

    private static Action Compare(PerfPhysicalObject[] baseline, PerfPhysicalObject[] candidate) =>
        () =>
            PerfTrackedChangeIndexPhysicalState.RequireEquivalent(
                baseline,
                candidate,
                new HashSet<string> { _added.Name }
            );
}
