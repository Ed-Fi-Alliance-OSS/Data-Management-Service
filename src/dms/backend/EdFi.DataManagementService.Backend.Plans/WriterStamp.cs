// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;

namespace EdFi.DataManagementService.Backend.Plans;

/// <summary>
/// The write stamp: the document id and version that the first statement of a create allocates, and a
/// timestamp, which the later statements read, so the writer stores the document's version and timestamps itself.
/// </summary>
/// <remarks>
/// The compiled root INSERT references these values as <c>@name</c>. They are not parameters: the command that
/// carries the statement decides what each name stands for in its database. An update has no write stamp: the
/// triggers compare the stored values and decide whether the document changed.
/// </remarks>
public static class WriterStamp
{
    /// <summary>Bare name of the id of the document being written.</summary>
    public const string DocumentIdName = "dms_write_documentid";

    /// <summary>Bare name of the version allocated for this write.</summary>
    public const string ContentVersionName = "dms_write_contentversion";

    /// <summary>Bare name of the timestamp of this write.</summary>
    public const string StampedAtName = "dms_write_stampedat";

    /// <summary>All names, for reserving them against parameter allocation.</summary>
    public static IReadOnlyList<string> Names { get; } = [DocumentIdName, ContentVersionName, StampedAtName];

    /// <summary>
    /// Returns the stamp columns a root INSERT sets, in column order. Empty for other tables.
    /// </summary>
    public static IReadOnlyList<(DbColumnName Column, string ValueName)> InsertColumns(
        DbTableModel tableModel
    )
    {
        ArgumentNullException.ThrowIfNull(tableModel);

        // Only resource roots carry columns of these kinds.
        List<(DbColumnName Column, string ValueName)> columns = [];

        foreach (var column in tableModel.Columns)
        {
            var valueName = column.Kind switch
            {
                ColumnKind.MirroredContentVersion => ContentVersionName,
                ColumnKind.AuthoritativeContentLastModifiedAt or ColumnKind.AuthoritativeContentCreatedAt =>
                    StampedAtName,
                _ => null,
            };

            if (valueName is not null)
            {
                columns.Add((column.ColumnName, valueName));
            }
        }

        return columns;
    }
}
