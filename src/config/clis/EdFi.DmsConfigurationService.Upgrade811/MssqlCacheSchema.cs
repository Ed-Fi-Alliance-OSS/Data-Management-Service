// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using Dapper;

namespace EdFi.DmsConfigurationService.Upgrade811;

internal static class MssqlCacheSchema
{
    // Compare the catalog definition recorded from the pinned 8.1.0 DDL, including the literal and identifier.
    private const string LegacyCheck = "(isjson([DocumentJson])=(1) AND left(ltrim([DocumentJson]),(1))='{')";

    private const string LegacyColumnAndCheck = """
        SELECT CASE WHEN EXISTS (
            SELECT 1 FROM sys.tables t
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            JOIN sys.columns c ON c.object_id = t.object_id
            JOIN sys.types ty ON ty.user_type_id = c.user_type_id
            JOIN sys.check_constraints ck ON ck.parent_object_id = t.object_id
            WHERE s.name COLLATE Latin1_General_100_BIN2 = N'dms'
              AND t.name COLLATE Latin1_General_100_BIN2 = N'DocumentCache'
              AND c.name COLLATE Latin1_General_100_BIN2 = N'DocumentJson'
              AND c.user_type_id = c.system_type_id AND ty.name = N'nvarchar' AND c.max_length = -1
              AND c.is_nullable = 0 AND c.is_computed = 0
              AND ck.name COLLATE Latin1_General_100_BIN2 = N'CK_DocumentCache_IsJsonObject'
              AND ck.is_disabled = 0 AND ck.is_not_trusted = 0 AND ck.is_not_for_replication = 0
              AND ck.definition COLLATE Latin1_General_100_BIN2 = @LegacyCheck
        ) THEN 1 ELSE 0 END
        """;

    // Run only for a pending conversion, with the owner visibility established by the version guard.
    private const string ConversionBlocker = """
        DECLARE @cache int = OBJECT_ID(N'dms.DocumentCache', N'U');
        DECLARE @column int = COLUMNPROPERTY(@cache, N'DocumentJson', 'ColumnId');
        DECLARE @check int = OBJECT_ID(N'dms.CK_DocumentCache_IsJsonObject', N'C');
        SELECT CASE
          WHEN EXISTS (
              SELECT 1 FROM sys.security_predicates p
              JOIN sys.security_policies policy ON policy.object_id = p.object_id
              WHERE p.target_object_id = @cache AND p.predicate_type_desc = N'FILTER' AND policy.is_enabled = 1
          ) THEN 'an enabled row-level security FILTER predicate on dms.DocumentCache'
          WHEN NOT EXISTS (
              SELECT 1 FROM sys.columns WHERE object_id = @cache
                AND name COLLATE Latin1_General_100_BIN2 = N'StreamEtag'
                AND user_type_id = TYPE_ID(N'varchar') AND max_length = 64 AND is_nullable = 0 AND is_computed = 0
          ) THEN 'a missing or incompatible dms.DocumentCache.StreamEtag (requires a stored built-in varchar(64) NOT NULL)'
          WHEN OBJECT_ID(N'dms.PK_MssqlPhysicalSchema') IS NOT NULL THEN 'the occupied name dms.PK_MssqlPhysicalSchema'
          WHEN OBJECT_ID(N'dms.CK_MssqlPhysicalSchema_Singleton') IS NOT NULL THEN 'the occupied name dms.CK_MssqlPhysicalSchema_Singleton'
          WHEN EXISTS (
              SELECT 1 FROM sys.columns WHERE object_id = @cache AND column_id = @column
                AND (default_object_id <> 0 OR rule_object_id <> 0 OR encryption_type IS NOT NULL
                     OR is_masked = 1 OR is_sparse = 1)
          ) THEN 'a default, rule or unsupported column property'
          WHEN EXISTS (
              SELECT 1 FROM sys.sql_expression_dependencies
              WHERE referenced_id = @cache AND referenced_minor_id = @column
                AND is_schema_bound_reference = 1 AND referencing_id <> @check
          ) THEN 'a schema-bound expression'
          WHEN EXISTS (
              SELECT 1 FROM sys.index_columns WHERE object_id = @cache AND column_id = @column
          ) OR EXISTS (
              SELECT 1 FROM sys.fulltext_index_columns WHERE object_id = @cache AND column_id = @column
          ) THEN 'an index'
          WHEN EXISTS (
              SELECT 1 FROM sys.stats_columns sc
              JOIN sys.stats s ON s.object_id = sc.object_id AND s.stats_id = sc.stats_id
              WHERE sc.object_id = @cache AND sc.column_id = @column AND s.user_created = 1 AND s.auto_drop = 0
          ) THEN 'user-created statistics'
          WHEN EXISTS (
              SELECT 1 FROM sys.foreign_key_columns
              WHERE (parent_object_id = @cache AND parent_column_id = @column)
                 OR (referenced_object_id = @cache AND referenced_column_id = @column)
          ) THEN 'a foreign key'
          WHEN EXISTS (
              SELECT 1 FROM sys.indexes i JOIN sys.partition_schemes p ON p.data_space_id = i.data_space_id
              WHERE i.object_id = @cache AND i.index_id IN (0, 1)
          ) THEN 'a partitioned cache table'
          WHEN EXISTS (
              SELECT 1 FROM sys.tables WHERE object_id = @cache
                AND (temporal_type <> 0 OR is_memory_optimized = 1 OR ledger_type <> 0)
          ) THEN 'an unsupported cache table configuration'
        END
        """;

    private const string UnverifiableAbsence =
        "The absence of dms.MssqlPhysicalSchema cannot be verified. Connect as effective database principal dbo.";

    private static readonly string _nativeVersion = ReadNativeVersionSql();

    private static string ReadNativeVersionSql()
    {
        using var stream = typeof(MssqlCacheSchema).Assembly.GetManifestResourceStream(
            "MssqlDocumentCacheCatalog.sql"
        ) ?? throw new InvalidDataException("The SQL Server DocumentCache catalog resource is missing.");
        using var reader = new StreamReader(stream);
        return "DECLARE @require_native_document_cache bit = 1;\n"
            + reader.ReadToEnd()
            + """

                SELECT @document_cache_physical_version AS Version, @document_json_type AS ColumnType,
                       COLUMNPROPERTY(@document_cache_object_id, N'DocumentJson', 'IsComputed') AS IsComputed,
                       @object_check_valid AS ValidNativeCheck, @physical_marker_object_id AS MarkerId,
                       @can_prove_boundary_absence AS CanProveAbsence
                """;
    }

    private sealed record NativeCache(
        string? Version,
        string? ColumnType,
        int? IsComputed,
        bool ValidNativeCheck,
        int? MarkerId,
        bool CanProveAbsence
    );

    internal static DatabaseInspection Inspect(
        DbConnection connection,
        MssqlCacheTarget target,
        DbTransaction? transaction = null
    )
    {
        if (target == MssqlCacheTarget.NativeJson)
        {
            // Keep this command separate. An earlier engine must never compile the native catalog batch.
            if (
                connection.ExecuteScalar<int>(
                    "SELECT TRY_CONVERT(int, SERVERPROPERTY('ProductMajorVersion'))",
                    transaction: transaction
                ) < 17
            )
            {
                return new(
                    UpgradeState.Blocked,
                    "The native DocumentCache release requires SQL Server 2025 (major version 17) or later."
                );
            }

            var cache = connection.QuerySingle<NativeCache>(_nativeVersion, transaction: transaction);
            if (cache is { Version: "v2", IsComputed: 0 })
            {
                return new(
                    UpgradeState.Target,
                    "The SQL Server native DocumentCache column, object check and v2 marker match the target."
                );
            }
            if (cache.Version != "v1")
            {
                string reason = cache switch
                {
                    { ColumnType: "nvarchar(max)", MarkerId: null, CanProveAbsence: false } =>
                        UnverifiableAbsence,
                    { ColumnType: "nvarchar(max)", MarkerId: not null } =>
                        "The legacy DocumentJson column has an unexpected dms.MssqlPhysicalSchema marker.",
                    { ColumnType: "json", ValidNativeCheck: false } =>
                        "The native DocumentJson column requires NOT NULL and the enabled, trusted CK_DocumentCache_IsJsonObject object check.",
                    { ColumnType: "json", IsComputed: 0 } =>
                        "The dms.MssqlPhysicalSchema v2 singleton is missing, incompatible or unreadable.",
                    _ =>
                        "DocumentCache requires a stored DocumentJson column of built-in nvarchar(max) or json type.",
                };
                return new(UpgradeState.Blocked, reason);
            }
        }
        else
        {
            // No native catalog, engine requirement or ALTER dependency checks on a legacy-only release.
            var (markerExists, owner) = connection.QuerySingle<(int, int)>(
                """
                SELECT CASE WHEN OBJECT_ID(N'dms.MssqlPhysicalSchema') IS NULL THEN 0 ELSE 1 END,
                       CASE WHEN USER_ID() = DATABASE_PRINCIPAL_ID(N'dbo') THEN 1 ELSE 0 END
                """,
                transaction: transaction
            );
            if (markerExists == 1)
            {
                return new(
                    UpgradeState.Blocked,
                    "The physical marker is outside the qualified SQL Server legacy cache baseline."
                );
            }
            if (owner == 0)
            {
                return new(UpgradeState.Blocked, UnverifiableAbsence);
            }
        }

        if (!connection.ExecuteScalar<bool>(LegacyColumnAndCheck, new { LegacyCheck }, transaction))
        {
            return new(
                UpgradeState.Blocked,
                "The legacy cache requires a built-in nvarchar(max) NOT NULL DocumentJson column and the trusted 8.1.0 object check."
            );
        }
        if (target == MssqlCacheTarget.Legacy)
        {
            return new(
                UpgradeState.Target,
                "The SQL Server legacy DocumentCache matches the release target."
            );
        }

        var blocker = connection.QuerySingle<string?>(ConversionBlocker, transaction: transaction);
        return blocker is null
            ? MssqlCacheDocuments.Inspect(connection, transaction)
            : new(UpgradeState.Blocked, $"DocumentJson conversion is blocked by {blocker}.");
    }
}
