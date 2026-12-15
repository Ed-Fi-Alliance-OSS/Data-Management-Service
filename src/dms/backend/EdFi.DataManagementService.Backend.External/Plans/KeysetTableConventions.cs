// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

namespace EdFi.DataManagementService.Backend.External.Plans;

/// <summary>
/// Deterministic conventions for read-plan keyset relation contracts.
/// </summary>
public static class KeysetTableConventions
{
    /// <summary>
    /// Bare name of the PostgreSQL <c>bigint[]</c> parameter that a page keyset relation reads.
    /// </summary>
    public const string PgsqlDocumentIdsParameterName = "page_document_ids";

    /// <summary>
    /// Name of the PostgreSQL transaction-local setting that carries a query keyset's selected ids.
    /// </summary>
    public const string PgsqlCarrierSettingName = "dms.page_keyset";

    /// <summary>
    /// Bare name of the SQL Server batch variable that carries the selected keys as JSON, for resource
    /// candidate-metadata reads and descriptor page reads.
    /// </summary>
    public const string MssqlCarrierVariableName = "page_keyset";

    /// <summary>
    /// Name of the document-id column every keyset relation exposes, for every dialect.
    /// </summary>
    public const string DocumentIdColumnNameValue = "DocumentId";

    private static readonly DbColumnName DocumentIdColumnName = new(DocumentIdColumnNameValue);

    private static readonly KeysetTableContract PgsqlKeysetTableContract = new(
        Table: new SqlRelationRef.PgsqlPageKeyset(PgsqlDocumentIdsParameterName, PgsqlCarrierSettingName),
        DocumentIdColumnName: DocumentIdColumnName
    );

    private static readonly KeysetTableContract MssqlKeysetTableContract = new(
        Table: new SqlRelationRef.TempTable("#page"),
        DocumentIdColumnName: DocumentIdColumnName
    );

    /// <summary>
    /// Returns the dialect-specific keyset relation contract used by hydration executors.
    /// </summary>
    /// <param name="dialect">SQL dialect.</param>
    public static KeysetTableContract GetKeysetTableContract(SqlDialect dialect)
    {
        return dialect switch
        {
            SqlDialect.Pgsql => PgsqlKeysetTableContract,
            SqlDialect.Mssql => MssqlKeysetTableContract,
            _ => throw new ArgumentOutOfRangeException(nameof(dialect), dialect, "Unsupported SQL dialect."),
        };
    }
}
