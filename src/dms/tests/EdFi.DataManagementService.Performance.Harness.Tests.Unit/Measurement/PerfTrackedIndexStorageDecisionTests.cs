// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Measurement;
using FluentAssertions;

namespace EdFi.DataManagementService.Performance.Harness.Tests.Unit.Measurement;

[TestFixture]
public class Given_The_Storage_Decision_Of_The_Candidate_Indexes
{
    [TestCase(nameof(PerfProvider.Postgresql), 400, true)]
    [TestCase(nameof(PerfProvider.Postgresql), 401, false)]
    [TestCase(nameof(PerfProvider.Mssql), 500, true)]
    [TestCase(nameof(PerfProvider.Mssql), 501, false)]
    public void It_allows_the_ceiling_itself_and_nothing_above_it(string engine, long added, bool passes)
    {
        PerfProvider provider = Enum.Parse<PerfProvider>(engine);

        PerfTrackedIndexStorageDecision decision = Decide(
            provider,
            Tables(provider),
            Indexes(provider, added)
        );

        decision.Passed.Should().Be(passes);
        decision.Tables.Should().HaveCount(5).And.OnlyContain(table => table.AddedIndexSize == added);
        decision.Failures.Should().HaveCount(passes ? 0 : 5);
    }

    [Test]
    public void It_does_not_let_small_tables_pay_for_a_large_index()
    {
        PerfRelationSize[] indexes = Indexes(PerfProvider.Postgresql, 1);
        indexes[2] = indexes[2] with { Size = 401 };

        PerfTrackedIndexStorageDecision decision = Decide(
            PerfProvider.Postgresql,
            Tables(PerfProvider.Postgresql),
            indexes
        );

        decision.Passed.Should().BeFalse();
        decision.Failures.Should().ContainSingle().Which.Table.Should().Be(indexes[2].Table);
    }

    [Test]
    public void It_ignores_tables_and_indexes_that_are_not_the_candidates()
    {
        PerfTrackedIndexStorageDecision decision = Decide(
            PerfProvider.Mssql,
            [.. Tables(PerfProvider.Mssql), new PerfRelationSize("Descriptor", "Descriptor", 1)],
            [
                .. Indexes(PerfProvider.Mssql, 100),
                new PerfRelationSize("Descriptor", PerfTrackedIndexDefinition.SharedDescriptor.Name, 1_000),
            ]
        );

        decision.Passed.Should().BeTrue();
        decision.Tables.Should().HaveCount(5);
    }

    [Test]
    public void It_never_passes_smoke_data()
    {
        PerfTrackedIndexStorageDecision decision = PerfTrackedIndexStorageDecision.Decide(
            PerfProvider.Postgresql,
            PerfTrackedChangeIndexSeedContract.Smoke,
            Tables(PerfProvider.Postgresql),
            Indexes(PerfProvider.Postgresql, 1)
        );

        decision.Failures.Should().BeEmpty();
        decision.Passed.Should().BeFalse();
    }

    [Test]
    public void It_refuses_sizes_that_are_missing_repeated_empty_or_of_another_table()
    {
        PerfRelationSize[] tables = Tables(PerfProvider.Postgresql);
        PerfRelationSize[] indexes = Indexes(PerfProvider.Postgresql, 1);

        Refuse(tables[1..], indexes);
        Refuse([.. tables, tables[0]], indexes);
        Refuse([tables[0] with { Size = 0 }, .. tables[1..]], indexes);
        Refuse(tables, indexes[1..]);
        Refuse(tables, [.. indexes, indexes[0]]);
        Refuse(tables, [indexes[0] with { Size = 0 }, .. indexes[1..]]);
        Refuse(tables, [indexes[0] with { Table = indexes[1].Table }, .. indexes[1..]]);

        static void Refuse(PerfRelationSize[] tables, PerfRelationSize[] indexes) =>
            FluentActions
                .Invoking(() => Decide(PerfProvider.Postgresql, tables, indexes))
                .Should()
                .Throw<PerfObservationException>();
    }

    private static PerfTrackedIndexStorageDecision Decide(
        PerfProvider provider,
        PerfRelationSize[] tables,
        PerfRelationSize[] indexes
    ) =>
        PerfTrackedIndexStorageDecision.Decide(
            provider,
            PerfTrackedChangeIndexSeedContract.Full,
            tables,
            indexes
        );

    private static PerfRelationSize[] Tables(PerfProvider provider) =>
        [
            .. PerfTrackedIndexDefinition
                .FromOverlay(provider)
                .Select(index => new PerfRelationSize(index.Table, index.Table, 1_000)),
        ];

    private static PerfRelationSize[] Indexes(PerfProvider provider, long size) =>
        [
            .. PerfTrackedIndexDefinition
                .FromOverlay(provider)
                .Select(index => new PerfRelationSize(index.Table, index.Name, size)),
        ];
}
