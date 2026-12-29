// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Results;

/// <summary>
/// What a file may say of an exception. A message can quote anything, a connection string with its password
/// included, so none is stored. The exception itself goes on to whoever runs the measurement.
/// </summary>
/// <param name="Type">The type of the exception.</param>
/// <param name="Code">
/// The error number of SQL Server, the SQLSTATE of PostgreSQL or the result code of an I/O error, if it has
/// one.
/// </param>
internal sealed record PerfFailureCause(string Type, string? Code)
{
    /// <summary>
    /// The exception and everything that caused it, each before its own causes.
    /// </summary>
    public static IReadOnlyList<PerfFailureCause> Of(Exception failure)
    {
        IEnumerable<Exception> causes = failure is AggregateException several
            ? several.InnerExceptions
            : new[] { failure.InnerException }.OfType<Exception>();
        return [new PerfFailureCause(failure.GetType().Name, CodeOf(failure)), .. causes.SelectMany(Of)];
    }

    private static string? CodeOf(Exception failure) =>
        failure switch
        {
            SqlException sql => sql.Number.ToString(CultureInfo.InvariantCulture),
            DbException database => database.SqlState,
            IOException io => $"0x{io.HResult:x8}",
            _ => null,
        };
}
