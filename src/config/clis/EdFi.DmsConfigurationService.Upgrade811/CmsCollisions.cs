// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using Dapper;
using EdFi.DmsConfigurationService.DataModel.Model.DataStoreManage;

namespace EdFi.DmsConfigurationService.Upgrade811;

internal static class CmsCollisions
{
    // 0039 inserts into ResourceClaim and updates ClaimsHierarchy. Inspect metadata before
    // compiling statements that refer to those columns, so a missing column can be named safely.
    private const string PostgresqlColumnMismatch = """
        SELECT e.tbl || '.' || e.col
        FROM (VALUES
            ('ResourceClaim', 'Id', 'integer', true, 'a'),
            ('ResourceClaim', 'ResourceName', 'character varying(255)', true, ''),
            ('ResourceClaim', 'ClaimName', 'character varying(255)', true, ''),
            ('ClaimsHierarchy', 'Id', 'bigint', true, 'a'),
            ('ClaimsHierarchy', 'Hierarchy', 'jsonb', true, ''),
            ('ClaimsHierarchy', 'LastModifiedDate', 'timestamp without time zone', true, ''),
            ('ClaimsHierarchy', 'LastModifiedAt', 'timestamp without time zone', false, ''),
            ('ClaimsHierarchy', 'ModifiedBy', 'character varying(256)', false, '')
        ) AS e(tbl, col, typ, required, identity_kind)
        WHERE NOT EXISTS (
            SELECT FROM pg_catalog.pg_attribute a JOIN pg_catalog.pg_class t ON t.oid = a.attrelid
            WHERE t.relnamespace = 'dmscs'::pg_catalog.regnamespace AND t.relname = e.tbl AND t.relkind = 'r'
              AND a.attname = e.col AND NOT a.attisdropped AND a.attgenerated = '' AND a.attidentity = e.identity_kind
              AND a.attnotnull = e.required AND pg_catalog.format_type(a.atttypid, a.atttypmod) = e.typ
              AND (a.attcollation = 0 OR a.attcollation = 'pg_catalog."default"'::pg_catalog.regcollation)
        ) ORDER BY e.tbl, e.col LIMIT 1
        """;

    private const string PostgresqlUniqueClaimName = """
        SELECT EXISTS (
            SELECT FROM pg_catalog.pg_constraint c JOIN pg_catalog.pg_index i ON i.indexrelid = c.conindid
            WHERE c.conrelid = 'dmscs."ResourceClaim"'::pg_catalog.regclass
              AND c.conname = 'UX_ResourceClaim_ClaimName' AND c.contype = 'u' AND c.convalidated AND NOT c.condeferrable
              AND pg_catalog.pg_get_constraintdef(c.oid) = 'UNIQUE ("ClaimName")'
              AND i.indisunique AND i.indisvalid AND i.indisready AND i.indislive AND i.indimmediate
              AND pg_catalog.pg_get_indexdef(i.indexrelid) =
                  'CREATE UNIQUE INDEX "UX_ResourceClaim_ClaimName" ON dmscs."ResourceClaim" USING btree ("ClaimName")'
        )
        """;

    private const string MssqlColumnMismatch = """
        SELECT TOP (1) e.tbl + '.' + e.col
        FROM (VALUES
            ('ResourceClaim', 'Id', 'int', 4, 0, 1),
            ('ResourceClaim', 'ResourceName', 'nvarchar', 510, 0, 0),
            ('ResourceClaim', 'ClaimName', 'nvarchar', 510, 0, 0),
            ('ClaimsHierarchy', 'Id', 'bigint', 8, 0, 1),
            ('ClaimsHierarchy', 'Hierarchy', 'nvarchar', -1, 0, 0),
            ('ClaimsHierarchy', 'LastModifiedDate', 'datetime2', 8, 0, 0),
            ('ClaimsHierarchy', 'LastModifiedAt', 'datetime2', 8, 1, 0),
            ('ClaimsHierarchy', 'ModifiedBy', 'nvarchar', 512, 1, 0)
        ) AS e(tbl, col, typ, bytes, nullable, identity_kind)
        WHERE NOT EXISTS (
            SELECT 1 FROM sys.columns c WHERE c.object_id = OBJECT_ID(N'dmscs.' + e.tbl, 'U')
              AND c.name = e.col AND c.user_type_id = TYPE_ID(e.typ) AND c.max_length = e.bytes
              AND c.is_nullable = e.nullable AND c.is_identity = e.identity_kind AND c.is_computed = 0
              AND c.generated_always_type = 0 AND c.encryption_type IS NULL
              AND (e.typ <> 'datetime2' OR c.scale = 7)
              AND (e.typ <> 'nvarchar' OR c.collation_name = CONVERT(sysname, DATABASEPROPERTYEX(DB_NAME(), 'Collation')))
        ) ORDER BY e.tbl, e.col
        """;

    // 0039 reads and updates the same columns on both providers. PostgreSQL also
    // supports column-level INSERT, while SQL Server grants INSERT on the table.
    private const string ProjectionClaimReadsAndUpdates = """
        ('ResourceClaim', 'Id', 'SELECT'),
        ('ResourceClaim', 'ClaimName', 'SELECT'),
        ('ClaimsHierarchy', 'Id', 'SELECT'),
        ('ClaimsHierarchy', 'Hierarchy', 'SELECT'),
        ('ClaimsHierarchy', 'Hierarchy', 'UPDATE'),
        ('ClaimsHierarchy', 'LastModifiedDate', 'UPDATE'),
        ('ClaimsHierarchy', 'LastModifiedAt', 'UPDATE'),
        ('ClaimsHierarchy', 'ModifiedBy', 'UPDATE')
        """;

    private const string PostgresqlMissingPermission = $"""
        SELECT p.perm || ' on dmscs.' || p.tbl || '(' || p.col || ')'
        FROM (VALUES {ProjectionClaimReadsAndUpdates},
            ('ResourceClaim', 'ResourceName', 'INSERT'),
            ('ResourceClaim', 'ClaimName', 'INSERT')
        ) AS p(tbl, col, perm)
        WHERE pg_catalog.has_column_privilege(pg_catalog.format('dmscs.%I', p.tbl), p.col, p.perm) IS NOT TRUE
        ORDER BY p.tbl, p.col, p.perm LIMIT 1
        """;

    private const string MssqlMissingPermission = $"""
        IF ISNULL(HAS_PERMS_BY_NAME(N'dmscs.ResourceClaim', 'OBJECT', 'INSERT'), 0) <> 1
            SELECT 'INSERT on dmscs.ResourceClaim'
        ELSE
            SELECT TOP (1) p.perm + ' on dmscs.' + p.tbl + '(' + p.col + ')'
            FROM (VALUES {ProjectionClaimReadsAndUpdates}) AS p(tbl, col, perm)
            WHERE ISNULL(HAS_PERMS_BY_NAME(N'dmscs.' + p.tbl, 'OBJECT', p.perm, p.col, 'COLUMN'), 0) <> 1
            ORDER BY p.tbl, p.col, p.perm
        """;

    // Verbatim opening lookup from the pinned MSSQL 0039 projection-claim resource.
    private const string ConflictingResourceClaimId = """
            SELECT TOP (1) s.Id
            FROM dmscs.ResourceClaim s
            WHERE s.ClaimName = N'http://ed-fi.org/identity/claims/services/educationOrganizationProjection'
              AND NOT (
                    s.ClaimName COLLATE Latin1_General_100_BIN2 NOT LIKE N'%[^ -~]%'
                    AND DATALENGTH(s.ClaimName)
                        = DATALENGTH(N'http://ed-fi.org/identity/claims/services/educationOrganizationProjection')
                    AND UPPER(s.ClaimName COLLATE Latin1_General_100_BIN2)
                        = UPPER(N'http://ed-fi.org/identity/claims/services/educationOrganizationProjection' COLLATE Latin1_General_100_BIN2)
                )
            ORDER BY s.Id
        """;

    internal static string? Inspect(DbConnection connection, DatabaseProvider provider, CmsJournal journal)
    {
        var nameCollision = CheckDataStoreNames(connection, provider);
        if (nameCollision is not null || !journal.IsPending(CmsJournal.ProjectionClaim))
        {
            return nameCollision;
        }

        return CheckProjectionClaim(connection, provider);
    }

    private static string? CheckDataStoreNames(DbConnection connection, DatabaseProvider provider)
    {
        var stores = connection.Query<(int Id, long? TenantId, string Name)>(
            provider == DatabaseProvider.Postgresql
                ? """SELECT "Id", "TenantId", "Name" FROM dmscs."DataStore" ORDER BY "Id" """
                : "SELECT Id, TenantId, Name FROM dmscs.DataStore ORDER BY Id",
            buffered: false
        );
        var collisions = stores
            .GroupBy(s => (s.TenantId, Name: CatalogName.Canonicalize(s.Name)), s => s.Id)
            .Where(group => group.Count() > 1)
            .Select(group =>
                $"TenantId {group.Key.TenantId?.ToString() ?? "NULL"} (DataStore IDs {string.Join(", ", group)})"
            )
            .ToArray();
        return collisions.Length > 0
            ? $"Canonical DataStore names collide within {string.Join(", ", collisions)}."
            : null;
    }

    private static string? CheckProjectionClaim(DbConnection connection, DatabaseProvider provider)
    {
        bool postgres = provider == DatabaseProvider.Postgresql;
        var column = connection.QuerySingleOrDefault<string>(
            postgres ? PostgresqlColumnMismatch : MssqlColumnMismatch
        );
        if (column is not null)
        {
            return $"The pending 0039 projection claim requires the approved dmscs.{column} column.";
        }
        bool unique = postgres
            ? connection.ExecuteScalar<bool>(PostgresqlUniqueClaimName)
            : MssqlCmsNameKey.UniqueKeyColumns(
                connection,
                "dmscs.ResourceClaim",
                "UX_ResourceClaim_ClaimName"
            )
                is ["ClaimName"];
        if (!unique)
        {
            return "The pending 0039 projection claim requires the approved UX_ResourceClaim_ClaimName constraint.";
        }

        var missingPermission = connection.QuerySingleOrDefault<string>(
            postgres ? PostgresqlMissingPermission : MssqlMissingPermission
        );
        if (missingPermission is not null)
        {
            return $"The pending 0039 projection claim requires {missingPermission}.";
        }

        if (!postgres)
        {
            try
            {
                connection.QuerySingle<int>("SELECT CONVERT(int, [value]) FROM OPENJSON(N'[1]')");
            }
            catch (DbException)
            {
                return "The pending 0039 projection claim requires OPENJSON in this CMS database.";
            }

            var id = connection.QuerySingleOrDefault<int?>(ConflictingResourceClaimId);
            if (id is not null)
            {
                return $"dmscs.ResourceClaim.Id {id} conflicts with the pending 0039 projection claim under UX_ResourceClaim_ClaimName.";
            }
        }
        return null;
    }
}
