// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;
using FluentAssertions;

namespace EdFi.DataManagementService.Performance.Harness.Tests.Unit.Fixtures;

[TestFixture]
public class Given_The_Bulk_Insert_Inputs_Of_The_Smoke_Fixture
{
    private const long FixtureRows = 40_000;
    private const int BatchRows = 400;

    private PerfTrackedChangeIndexFixture _fixture = null!;
    private Dictionary<string, LoadedTable> _tracked = null!;
    private (PerfTrackedChangeWriteInput Input, LoadedTable Rows)[] _inputs = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _fixture = TrackedChangeIndexFixtures.Create(PerfTrackedChangeIndexSeedContract.Smoke);
        _tracked = _fixture.TrackedTables.ToDictionary(
            table => table.Table.Name,
            table => new LoadedTable(table)
        );
        _inputs = [.. _fixture.WriteInputs.Select(input => (input, new LoadedTable(input.Table)))];
    }

    [Test]
    public void It_has_one_batch_for_each_write_shape()
    {
        _inputs
            .Select(entry => entry.Input.Shape)
            .Should()
            .Equal(PerfTrackedChangeIndexScenarios.WriteShapes);
        foreach ((PerfTrackedChangeWriteInput input, LoadedTable rows) in _inputs)
        {
            input.Rows.Should().Be(BatchRows, input.Shape.Id);
            rows.Rows.Should().HaveCount(BatchRows, input.Shape.Id);
        }
    }

    [Test]
    public void It_generates_the_same_rows_every_time()
    {
        PerfTrackedChangeIndexFixture again = TrackedChangeIndexFixtures.Create(
            PerfTrackedChangeIndexSeedContract.Smoke
        );

        foreach (
            ((_, LoadedTable rows), PerfTrackedChangeWriteInput repeated) in _inputs.Zip(again.WriteInputs)
        )
        {
            LoadedTable repeatedRows = new(repeated.Table);
            AllText(repeatedRows).Should().Equal(AllText(rows), repeated.Shape.Id);
        }
    }

    [Test]
    public void It_continues_the_change_versions_of_the_table()
    {
        foreach ((PerfTrackedChangeWriteInput input, LoadedTable rows) in _inputs)
        {
            long first =
                FixtureRows + 1 + (input.Shape.Kind == PerfTrackedWriteKind.KeyChange ? BatchRows : 0);

            input.FirstChangeVersion.Should().Be(first, input.Shape.Id);
            rows.Rows.Select(row => rows.Get<long>(row, "ChangeVersion"))
                .Should()
                .Equal(Enumerable.Range(0, BatchRows).Select(index => first + index), input.Shape.Id);
        }
    }

    [Test]
    public void It_adds_the_new_values_to_key_changes_only()
    {
        foreach ((PerfTrackedChangeWriteInput input, LoadedTable rows) in _inputs)
        {
            string[] oldColumns =
            [
                .. _tracked[input.Shape.ResourceName].Definition.Columns.Where(c => c.StartsWith("Old")),
            ];
            string[] newColumns = [.. oldColumns.Select(column => $"New{column[3..]}")];
            string[] expected =
                input.Shape.Kind == PerfTrackedWriteKind.Tombstone
                    ? oldColumns
                    : [.. oldColumns, .. newColumns];

            rows.Definition.Columns.Should()
                .Equal(["ChangeVersion", "DocumentId", "Id", .. expected], input.Shape.Id);
            rows.Rows.Count(row => row.Length != rows.Definition.Columns.Count || row.Contains(null))
                .Should()
                .Be(0, input.Shape.Id);
            if (input.Shape.Kind == PerfTrackedWriteKind.KeyChange)
            {
                rows.Rows.Count(row => rows.Text(row, oldColumns) == rows.Text(row, newColumns))
                    .Should()
                    .Be(0, input.Shape.Id);
            }
        }
    }

    [Test]
    public void It_gives_every_row_a_new_document()
    {
        foreach ((PerfTrackedChangeWriteInput input, LoadedTable rows) in _inputs)
        {
            rows.Rows.Select(row => rows.Get<long>(row, "DocumentId"))
                .Should()
                .OnlyHaveUniqueItems(input.Shape.Id)
                .And.OnlyContain(id => id > _fixture.HighestDocumentId, input.Shape.Id);
            rows.Rows.Select(row => rows.Get<Guid>(row, "Id")).Should().OnlyHaveUniqueItems(input.Shape.Id);
        }
    }

    /// <summary>
    /// The candidate indexes are keyed on these columns. Values the table lacks, or values in order, would
    /// make their maintenance cheaper than it is.
    /// </summary>
    [Test]
    public void It_writes_all_over_each_candidate_index()
    {
        IReadOnlyList<PerfTrackedIndexDefinition> indexes = PerfTrackedIndexDefinition.FromOverlay(
            PerfProvider.Postgresql
        );
        foreach ((PerfTrackedChangeWriteInput input, LoadedTable rows) in _inputs)
        {
            PerfTrackedIndexDefinition index = indexes.Single(i => i.Table == input.Shape.ResourceName);
            LoadedTable table = _tracked[input.Shape.ResourceName];
            HashSet<string> existing =
            [
                .. table.Rows.Select(row => table.Text(row, index.KeyColumns, index.IncludedColumns)),
            ];
            long[] sorted = [.. table.Rows.Select(row => table.Get<long>(row, index.KeyColumns)).Order()];
            long[] keys = [.. rows.Rows.Select(row => rows.Get<long>(row, index.KeyColumns))];

            rows.Rows.Count(row =>
                    !existing.Contains(rows.Text(row, index.KeyColumns, index.IncludedColumns))
                )
                .Should()
                .Be(0, input.Shape.Id);
            // Each tenth of the index gets about a tenth of the batch, and so does each half of the batch. A
            // smoke batch comes from as few as 57 cycles, so chance alone moves a share by up to 0.2; keys at
            // one end, or in order, are off by 0.5 and more.
            foreach (long[] part in new[] { keys, keys[..(BatchRows / 2)], keys[(BatchRows / 2)..] })
            {
                for (int tenth = 1; tenth < 10; tenth++)
                {
                    long boundary = sorted[sorted.Length * tenth / 10];
                    double share = part.Count(key => key < boundary) / (double)part.Length;
                    double expected = sorted.Count(key => key < boundary) / (double)sorted.Length;
                    share.Should().BeApproximately(expected, 0.25, $"{input.Shape.Id} below {tenth} tenths");
                }
            }
        }
    }

    /// <summary>
    /// The rows of one cycle share an organization and people, and their documents are close together. Side
    /// by side they would write the same index pages.
    /// </summary>
    [Test]
    public void It_does_not_keep_the_rows_of_a_cycle_together()
    {
        foreach ((PerfTrackedChangeWriteInput input, LoadedTable rows) in _inputs)
        {
            long[] documents = [.. rows.Rows.Select(row => rows.Get<long>(row, "DocumentId"))];
            documents
                .Zip(documents.Skip(1))
                .Count(pair => Math.Abs(pair.First - pair.Second) < 10)
                .Should()
                .BeLessThan(BatchRows / 10, input.Shape.Id);
        }
    }

    [Test]
    public void It_never_uses_the_single_subject()
    {
        foreach ((PerfTrackedChangeWriteInput input, LoadedTable rows) in _inputs)
        {
            string? organization = rows.Definition.Columns.FirstOrDefault(column =>
                column is "OldSchoolId_Unified" or "OldEducationOrganization_EducationOrganizationId"
            );
            if (organization is not null)
            {
                rows.Rows.Select(row => rows.Get<long>(row, organization))
                    .Should()
                    .NotContain(
                        PerfTrackedChangeIndexSeedContract.SingleSubjectEducationOrganizationId,
                        input.Shape.Id
                    );
            }
        }
    }

    [Test]
    public void It_inserts_in_change_version_order_without_parameters()
    {
        PerfTrackedChangeWriteInput input = _inputs[2].Input;

        input
            .InsertSql.ReplaceLineEndings("\n")
            .Should()
            .Be(
                """
                INSERT INTO "tracked_changes_edfi"."StudentContactAssociation" ("ChangeVersion", "DocumentId", "Id", "OldContact_ContactUniqueId", "OldContact_DocumentId", "OldStudent_StudentUniqueId", "OldStudent_DocumentId")
                SELECT "ChangeVersion", "DocumentId", "Id", "OldContact_ContactUniqueId", "OldContact_DocumentId", "OldStudent_StudentUniqueId", "OldStudent_DocumentId"
                FROM "perf_input"."Tombstone-StudentContactAssociation"
                ORDER BY "ChangeVersion";
                """.ReplaceLineEndings("\n")
            );
        input.CountInsertedSql.Should().Contain("BETWEEN 40001 AND 40400");
    }

    private static IEnumerable<string> AllText(LoadedTable table) =>
        table.Rows.Select(row => table.Text(row, [.. table.Definition.Columns]));
}
