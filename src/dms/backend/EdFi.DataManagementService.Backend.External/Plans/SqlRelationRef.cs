// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

namespace EdFi.DataManagementService.Backend.External.Plans;

/// <summary>
/// Dialect-neutral relation reference for SQL emitters.
/// </summary>
public abstract record SqlRelationRef
{
    /// <summary>
    /// Physical table relation (always schema-qualified in emitted SQL).
    /// </summary>
    /// <param name="Table">Physical table name.</param>
    public sealed record PhysicalTable(DbTableName Table) : SqlRelationRef;

    /// <summary>
    /// Temporary relation (never schema-qualified in emitted SQL).
    /// </summary>
    /// <param name="Name">Temporary table name (for example, <c>page</c> or <c>#page</c>).</param>
    public sealed record TempTable(string Name) : SqlRelationRef;

    /// <summary>
    /// PostgreSQL page keyset relation, rendered as a derived table with <c>DocumentId</c> and
    /// <c>Ordinal</c> columns. It reads the ids of a bound <c>bigint[]</c> parameter in their bound order,
    /// or, when that parameter is <c>NULL</c>, the ids a query keyset's selecting statement stored in a
    /// transaction-local setting, with a <c>NULL</c> ordinal. It issues no DDL.
    /// </summary>
    /// <param name="DocumentIdsParameterName">Bare name of the <c>bigint[]</c> parameter.</param>
    /// <param name="CarrierSettingName">Name of the transaction-local setting that carries the ids.</param>
    public sealed record PgsqlPageKeyset(string DocumentIdsParameterName, string CarrierSettingName)
        : SqlRelationRef;

    /// <summary>
    /// PostgreSQL single-document keyset relation, for a single-document batch built without the
    /// single-document fast path. It reads the document id parameter, under the guard predicate when one
    /// is supplied, and yields no row when the guard is false. It reads no array parameter and no carrier.
    /// </summary>
    /// <param name="DocumentIdParameterName">Bare name of the single-document id parameter.</param>
    /// <param name="GuardPredicateSql">
    /// Optional raw predicate that is true only when the document id is present.
    /// </param>
    public sealed record PgsqlSingleDocumentKeyset(string DocumentIdParameterName, string? GuardPredicateSql)
        : SqlRelationRef;

    /// <summary>
    /// SQL Server page keyset relation over an <c>nvarchar(max)</c> batch variable that holds the selected
    /// ids as a <c>FOR JSON PATH</c> array, read with <c>OPENJSON</c>, with a <c>NULL</c> ordinal. Used only
    /// by the read-acceleration candidate-metadata batch; it is never compiled into a read plan.
    /// </summary>
    /// <param name="CarrierVariableName">Bare name of the batch variable, without <c>@</c>.</param>
    public sealed record MssqlJsonPageKeyset(string CarrierVariableName) : SqlRelationRef;
}
