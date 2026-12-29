// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Globalization;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Fixtures;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;

/// <summary>
/// The rows one bulk insert adds, held in a table of their own. They are loaded before the baseline is
/// copied, so both variants read the same input and none of it is generated while the insert is timed.
/// </summary>
/// <param name="Shape">What is inserted and where.</param>
/// <param name="Table">The input table and its rows, in ChangeVersion order.</param>
/// <param name="FirstChangeVersion">The lowest ChangeVersion, above every one the fixture loaded.</param>
/// <param name="Rows">How many rows there are, with ChangeVersions that have no gaps.</param>
public sealed record PerfTrackedChangeWriteInput(
    PerfTrackedWriteShape Shape,
    PerfSeedTable Table,
    long FirstChangeVersion,
    long Rows
)
{
    public const string InputSchema = "perf_input";

    private string Target => $"\"tracked_changes_edfi\".\"{Shape.ResourceName}\"";

    private string Input => $"\"{InputSchema}\".\"{Table.Table.Name}\"";

    private string ColumnList => string.Join(", ", Table.Columns.Select(column => $"\"{column}\""));

    /// <summary>
    /// The measured statement, complete as it is: it has no parameters. Both engines accept it.
    /// </summary>
    public string InsertSql => $"""
        INSERT INTO {Target} ({ColumnList})
        SELECT {ColumnList}
        FROM {Input}
        ORDER BY "ChangeVersion";
        """;

    /// <summary>
    /// Counts the input rows that are in the tracked table with every value the same.
    /// </summary>
    public string CountInsertedSql =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"""
            SELECT COUNT(*) FROM (
                SELECT {ColumnList} FROM {Target}
                WHERE "ChangeVersion" BETWEEN {FirstChangeVersion} AND {FirstChangeVersion + Rows - 1}
                INTERSECT
                SELECT {ColumnList} FROM {Input}
            ) inserted;
            """
        );

    /// <summary>
    /// Creates the empty input tables with the column types of the tracked tables they feed.
    /// </summary>
    internal static async Task CreateTablesAsync(
        DbConnection connection,
        PerfProvider provider,
        IReadOnlyList<PerfTrackedChangeWriteInput> inputs
    )
    {
        await PerfSeederDatabase.ExecuteNonQueryAsync(connection, $"CREATE SCHEMA \"{InputSchema}\";");
        foreach (PerfTrackedChangeWriteInput input in inputs)
        {
            await PerfSeederDatabase.ExecuteNonQueryAsync(
                connection,
                (
                    provider == PerfProvider.Postgresql
                        ? $"CREATE TABLE {input.Input} AS SELECT {input.ColumnList} FROM {input.Target} WITH NO DATA;"
                        : $"SELECT {input.ColumnList} INTO {input.Input} FROM {input.Target} WHERE 1 = 0;"
                ) + $"ALTER TABLE {input.Input} ADD PRIMARY KEY (\"ChangeVersion\");"
            );
        }
    }
}

public sealed partial class PerfTrackedChangeIndexFixture
{
    /// <summary>
    /// The input of every bulk insert, in <see cref="PerfTrackedChangeIndexScenarios.WriteShapes"/> order.
    /// <para>
    /// The rows repeat what happened in cycles drawn from the whole fixture, on new documents: as when an
    /// association is created again and then deleted or changed again. Their people and organizations are
    /// therefore ones the table already has, and arrive shuffled, so an index on either is written all
    /// over. New people would have the highest DocumentIds and only ever extend its end, which is cheaper.
    /// </para>
    /// <para>
    /// They are synthetic. The API allows identity changes on StudentSchoolAssociation only, so the key
    /// changes of the other four tables could not occur; they are there to cost what such rows would.
    /// </para>
    /// </summary>
    public IReadOnlyList<PerfTrackedChangeWriteInput> WriteInputs =>
        [
            .. PerfTrackedChangeIndexScenarios.WriteShapes.Select(shape =>
                shape.ResourceName switch
                {
                    // One row for each document: its delete, or one of its identity changes.
                    "StudentSchoolAssociation" => WriteInput(
                        shape,
                        EnrollmentHistory,
                        shape.Kind == PerfTrackedWriteKind.Tombstone
                            ? [(0, 0), (1, 0), (2, 0), (3, 0), (4, 0), (5, 0), (6, 1)]
                            : [(6, 0), (8, 1)]
                    ),
                    "StudentContactAssociation" => WriteInput(shape, StudentContactChange),
                    "StaffEducationOrganizationAssignmentAssociation" => WriteInput(
                        shape,
                        AssociationChange(AssignmentKey, AssignmentOffset, Staff)
                    ),
                    "StaffEducationOrganizationEmploymentAssociation" => WriteInput(
                        shape,
                        AssociationChange(EmploymentKey, EmploymentOffset, Staff)
                    ),
                    "StudentEducationOrganizationResponsibilityAssociation" => WriteInput(
                        shape,
                        AssociationChange(ResponsibilityKey, ResponsibilityOffset, Student)
                    ),
                    _ => throw new InvalidOperationException($"'{shape.Id}' has no generator."),
                }
            ),
        ];

    /// <param name="shape">What to generate.</param>
    /// <param name="rowAt">The old values and then the new ones of a cycle's row.</param>
    /// <param name="rowsOfCycle">The position and step of each row a cycle has; by default all ten.</param>
    private PerfTrackedChangeWriteInput WriteInput(
        PerfTrackedWriteShape shape,
        Func<long, int, int, (long DocumentId, object?[] Values)> rowAt,
        params (int Position, int Step)[] rowsOfCycle
    )
    {
        (int Position, int Step)[] positions =
            rowsOfCycle.Length > 0
                ? rowsOfCycle
                : [.. Enumerable.Range(0, RowsPerCycle).Select(position => (position, 0))];
        string[] oldColumns =
        [
            .. TrackedTables
                .Single(table => table.Table.Name == shape.ResourceName)
                .Columns.Where(column => column.StartsWith("Old", StringComparison.Ordinal)),
        ];
        // As in production, a delete does not name the new columns at all.
        string[] columns =
            shape.Kind == PerfTrackedWriteKind.Tombstone
                ? oldColumns
                : [.. oldColumns, .. oldColumns.Select(column => $"New{column[3..]}")];
        long rows = _contract.WriteBatchRows;
        // The kinds have versions of their own, so both can be inserted into one table.
        long firstVersion =
            HighestTrackedChangeVersion + 1 + (shape.Kind == PerfTrackedWriteKind.KeyChange ? rows : 0);
        return new PerfTrackedChangeWriteInput(
            shape,
            new PerfSeedTable(
                new DbTableName(new DbSchemaName(PerfTrackedChangeWriteInput.InputSchema), shape.Id),
                ["ChangeVersion", "DocumentId", "Id", .. columns],
                Rows()
            ),
            firstVersion,
            rows
        );

        IEnumerable<object?[]> Rows()
        {
            ulong seed = shape.Id.Aggregate((ulong)Seed, (seed, character) =>
                PerfSeededPermutation.Mix(seed ^ character)
            );
            PerfSeededPermutation shuffle = new(checked((int)rows), seed);
            // Without cycle 0, whose single subject is measured by name.
            PerfSeededPermutation cycles = new(checked((int)(_cycles - 1)), PerfSeededPermutation.Mix(seed));
            long newDocuments = HighestDocumentId + 1 - CycleDocumentBase;
            for (long index = 0; index < rows; index++)
            {
                long slot = shuffle.Apply(index);
                (int position, int step) = positions[slot % positions.Length];
                (long earlierDocumentId, object?[] values) = rowAt(
                    cycles.Apply(slot / positions.Length) + 1,
                    position,
                    step
                );
                long documentId = earlierDocumentId + newDocuments;
                yield return
                [
                    firstVersion + index,
                    documentId,
                    DocumentUuid(documentId),
                    .. values.Take(columns.Length),
                ];
            }
        }
    }

    private static (long, object?[]) StudentContactChange(long cycle, int position, int step)
    {
        (long documentId, object?[] old) = StudentContactDelete(cycle, position, step);
        Person contact = Contact(cycle, UnchangedContact);
        return (documentId, [.. old, contact.UniqueId, contact.DocumentId, .. old.Skip(2)]);
    }

    /// <summary>
    /// The delete's values, then the same key at a later date and, in half of the rows, held by the
    /// organization that holds the cycle's last one.
    /// </summary>
    private static Func<long, int, int, (long, object?[])> AssociationChange(
        Func<long, int, AssociationKey> keyOf,
        int documentOffset,
        Func<long, int, Person> personOf
    ) =>
        (cycle, position, step) =>
        {
            AssociationKey key = keyOf(cycle, position);
            Organization heldBy = keyOf(cycle, position % 2 == 0 ? RowsPerCycle - 1 : position).HeldBy;
            (long documentId, object?[] old) = AssociationDelete(keyOf, documentOffset, personOf)(
                cycle,
                position,
                step
            );
            return (documentId, [.. old, key.Date.AddDays(45), heldBy.Id, .. old.Skip(2)]);
        };
}
