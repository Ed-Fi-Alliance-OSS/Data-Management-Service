// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;

namespace EdFi.DmsConfigurationService.Upgrade811;

internal static class MssqlCmsNameKey
{
    private const string SourceColumns = """
        SELECT COUNT(*) FROM sys.columns
        WHERE object_id = OBJECT_ID(N'dmscs.DataStore', 'U') AND is_computed = 0 AND is_identity = 0
          AND ((name = N'Name' AND user_type_id = TYPE_ID(N'nvarchar') AND max_length = 512 AND is_nullable = 0
                AND collation_name = CONVERT(sysname, DATABASEPROPERTYEX(DB_NAME(), 'Collation')))
            OR (name = N'TenantId' AND user_type_id = TYPE_ID(N'bigint') AND is_nullable = 1))
        """;

    private const string KeyColumn = """
        SELECT CAST(CASE WHEN cc.is_persisted = 1 AND c.user_type_id = TYPE_ID(N'varbinary')
                         AND c.max_length = 516 AND c.is_nullable = 1
                         AND COLUMNPROPERTY(c.object_id, c.name, 'IsDeterministic') = 1
                         AND COLUMNPROPERTY(c.object_id, c.name, 'IsPrecise') = 1 THEN 1 ELSE 0 END AS bit) AS Valid,
               cc.definition AS Expression
        FROM sys.columns c LEFT JOIN sys.computed_columns cc
          ON cc.object_id = c.object_id AND cc.column_id = c.column_id
        WHERE c.object_id = OBJECT_ID(N'dmscs.DataStore') AND c.name = N'NameComparisonKey'
        """;

    private const string Helper = """
        SELECT m.definition
        FROM sys.sql_modules m JOIN sys.objects o ON o.object_id = m.object_id
        WHERE o.object_id = OBJECT_ID(N'dmscs.DataStoreNameComparisonKey') AND o.type = 'FN'
          AND m.is_schema_bound = 1 AND m.uses_ansi_nulls = 1 AND m.uses_quoted_identifier = 1
          AND (SELECT COUNT(*) FROM sys.parameters WHERE object_id = o.object_id) = 2
          AND EXISTS (SELECT 1 FROM sys.parameters WHERE object_id = o.object_id AND parameter_id = 0
                      AND user_type_id = TYPE_ID(N'varbinary') AND max_length = 516)
          AND EXISTS (SELECT 1 FROM sys.parameters WHERE object_id = o.object_id AND parameter_id = 1
                      AND name = N'@Name' AND user_type_id = TYPE_ID(N'nvarchar') AND max_length = 512)
        """;

    // 0040 accepts only the two-column, ascending, enabled and unfiltered unique constraint.
    private const string Uniqueness = """
        SELECT CASE WHEN ic.is_descending_key = 0 AND ic.is_included_column = 0 THEN c.name END
        FROM sys.key_constraints k
        JOIN sys.indexes i ON i.object_id = k.parent_object_id AND i.index_id = k.unique_index_id
        JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
        JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
        WHERE k.parent_object_id = OBJECT_ID(@Table, 'U') AND k.type = 'UQ' AND k.name = @Constraint
          AND i.is_unique = 1 AND i.is_unique_constraint = 1 AND i.type = 2
          AND i.is_disabled = 0 AND i.is_hypothetical = 0 AND i.has_filter = 0 AND i.ignore_dup_key = 0
        ORDER BY ic.key_ordinal
        """;

    // Incoming foreign keys can live in another schema; require database-wide visibility before 0040 drops the key.
    private const string CanVerifyIncomingForeignKeys = """
        SELECT CAST(CASE WHEN HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DEFINITION') = 1
            AND NOT EXISTS (
                SELECT 1 FROM sys.database_permissions p JOIN sys.user_token u ON u.principal_id = p.grantee_principal_id
                WHERE p.state = 'D' AND p.permission_name IN ('VIEW DEFINITION', 'CONTROL')
                    AND ((p.class = 1 AND OBJECT_NAME(p.major_id) IS NULL)
                         OR (p.class = 3 AND (SCHEMA_NAME(p.major_id) IS NULL
                             OR ISNULL(HAS_PERMS_BY_NAME(SCHEMA_NAME(p.major_id), 'SCHEMA', 'VIEW DEFINITION'), 0) <> 1)))
            ) THEN 1 ELSE 0 END AS bit)
        """;

    private const string IncomingUniquenessForeignKey = """
        SELECT CAST(CASE WHEN EXISTS (
            SELECT 1
            FROM sys.key_constraints k
            JOIN sys.foreign_keys fk
              ON fk.referenced_object_id = k.parent_object_id
             AND fk.key_index_id = k.unique_index_id
            WHERE k.parent_object_id = OBJECT_ID(N'dmscs.DataStore', N'U')
              AND k.type = 'UQ'
              AND k.name = N'UX_DataStore_TenantId_Name'
        ) THEN 1 ELSE 0 END AS bit)
        """;

    private sealed record Key(bool Valid, string? Expression);

    internal static string? Inspect(DbConnection connection, CmsJournal journal, JsonElement catalog)
    {
        var prerequisites = CheckPrerequisites(connection, journal);
        if (prerequisites is not null)
        {
            return prerequisites;
        }
        if (connection.ExecuteScalar<int>(SourceColumns) != 2)
        {
            return "DataStore.Name or TenantId differs from its approved CMS column definition.";
        }

        var key = connection.QuerySingleOrDefault<Key>(KeyColumn);
        if (key is null)
        {
            // Object metadata can be hidden from a principal that only reads DataStore.
            if (
                connection.ExecuteScalar<int?>(
                    "SELECT HAS_PERMS_BY_NAME(N'dmscs', 'SCHEMA', 'VIEW DEFINITION')"
                ) != 1
            )
            {
                return "Cannot verify the absence of the SQL Server DataStoreNameComparisonKey helper.";
            }
            if (
                connection.ExecuteScalar<int?>("SELECT OBJECT_ID(N'dmscs.DataStoreNameComparisonKey')")
                is not null
            )
            {
                return "The SQL Server DataStoreNameComparisonKey helper exists without its computed column.";
            }
        }
        else
        {
            if (
                !key.Valid
                || key.Expression
                    != CmsJournal.NameKeyColumn(catalog).GetProperty("persistedExpression").GetString()
            )
            {
                return "The SQL Server DataStore NameComparisonKey column differs from its approved definition.";
            }
            var definition = connection.ExecuteScalar<string>(Helper);
            var digest = catalog
                .GetProperty("nameKeyFunction")
                .GetProperty("definitionUtf8LfSha256")
                .GetString();
            if (
                definition is null
                || Convert.ToHexStringLower(
                    SHA256.HashData(
                        Encoding.UTF8.GetBytes(definition.Replace("\r\n", "\n", StringComparison.Ordinal))
                    )
                ) != digest
            )
            {
                return "The SQL Server DataStoreNameComparisonKey helper differs from its approved definition or is unreadable.";
            }
        }

        var columns = UniqueKeyColumns(connection, "dmscs.DataStore", "UX_DataStore_TenantId_Name");
        var canonical = columns is ["TenantId", "NameComparisonKey"];
        if (!canonical && columns is not ["TenantId", "Name"])
        {
            return "DataStore UX_DataStore_TenantId_Name must enforce the approved ordered, unfiltered unique key.";
        }
        var boundary = journal.CheckNameKeyBoundary(key is not null, canonical);
        if (boundary is not null)
        {
            return boundary;
        }
        if (journal.IsPending(CmsJournal.Uniqueness) && !canonical)
        {
            if (!connection.ExecuteScalar<bool>(CanVerifyIncomingForeignKeys))
            {
                return "Cannot verify foreign-key dependencies on DataStore UX_DataStore_TenantId_Name without database-wide VIEW DEFINITION visibility.";
            }
            if (connection.ExecuteScalar<bool>(IncomingUniquenessForeignKey))
            {
                return "DataStore UX_DataStore_TenantId_Name is referenced by a foreign key and cannot be replaced by 0040.";
            }
            // 0039 creates the helper and column together. A committed replay reuses both.
            if (
                key is null
                && connection.ExecuteScalar<int?>(
                    "SELECT HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CREATE FUNCTION')"
                ) != 1
            )
            {
                return $"The pending CMS script {CmsJournal.NameKey} requires CREATE FUNCTION on the selected database to create dmscs.DataStoreNameComparisonKey.";
            }
            if (
                connection.ExecuteScalar<int?>(
                    "SELECT HAS_PERMS_BY_NAME(N'dmscs.DataStore', 'OBJECT', 'ALTER')"
                ) != 1
            )
            {
                var script = key is null ? CmsJournal.NameKey : CmsJournal.Uniqueness;
                return $"The pending CMS script {script} requires ALTER on dmscs.DataStore.";
            }
        }
        return null;
    }

    internal static string[] UniqueKeyColumns(DbConnection connection, string table, string constraint) =>
        connection.Query<string>(Uniqueness, new { Table = table, Constraint = constraint }).ToArray();

    private static string? CheckPrerequisites(DbConnection connection, CmsJournal journal)
    {
        bool needsNameKey = journal.IsPending(CmsJournal.NameKey) || journal.IsPending(CmsJournal.Uniqueness);
        if (
            needsNameKey
            && connection.ExecuteScalar<int?>(
                "SELECT TRY_CONVERT(int, SERVERPROPERTY('ProductMajorVersion'))"
            )
                is not >= 15
        )
        {
            return "The pending DataStore name key migration requires SQL Server 2019 or later.";
        }

        var collations = connection
            .Query<string>(
                """
                SELECT name FROM sys.fn_helpcollations()
                WHERE name IN (N'Latin1_General_100_BIN2', N'Latin1_General_100_BIN2_UTF8', N'Latin1_General_BIN2')
                """
            )
            .ToHashSet(StringComparer.Ordinal);
        bool needsUtf8 = needsNameKey || journal.IsPending(CmsJournal.Manage);
        if (needsUtf8 && !collations.Contains("Latin1_General_100_BIN2_UTF8"))
        {
            return "The pending CMS scripts require the Latin1_General_100_BIN2_UTF8 collation.";
        }
        if (
            (needsUtf8 || journal.IsPending(CmsJournal.ProjectionClaim))
            && !collations.Contains("Latin1_General_100_BIN2")
        )
        {
            return "The pending CMS scripts require the Latin1_General_100_BIN2 collation.";
        }
        if (journal.IsPending(CmsJournal.Snapshots) && !collations.Contains("Latin1_General_BIN2"))
        {
            return "The pending 0042 script requires the Latin1_General_BIN2 collation.";
        }
        // Send this query separately, after checking that SQL Server can bind the UTF8 collation.
        if (
            needsNameKey
            && !connection.ExecuteScalar<bool>(
                """
                SELECT CAST(CASE WHEN CONVERT(varbinary(1024), CONVERT(varchar(1024),
                    CONVERT(nvarchar(20), 0x630061006600E90000E000D800DC) COLLATE Latin1_General_100_BIN2_UTF8))
                    = 0x636166C3A9EE8080F0908080 THEN 1 ELSE 0 END AS bit)
                """
            )
        )
        {
            return "The pending DataStore name key migration requires lossless SQL Server UTF8 conversion.";
        }
        return null;
    }
}
