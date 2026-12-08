// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Text.Json;
using Dapper;

namespace EdFi.DmsConfigurationService.Upgrade811;

internal static class PostgresqlCmsNameKey
{
    private const string SourceColumns = """
        SELECT count(*) = 2
        FROM pg_catalog.pg_attribute a
        WHERE a.attrelid = 'dmscs."DataStore"'::pg_catalog.regclass
          AND NOT a.attisdropped AND a.attgenerated = '' AND a.attidentity = ''
          AND ((a.attname = 'Name' AND a.attnotnull
                AND pg_catalog.format_type(a.atttypid, a.atttypmod) = 'character varying(256)'
                AND a.attcollation = 'pg_catalog."default"'::pg_catalog.regcollation)
            OR (a.attname = 'TenantId' AND NOT a.attnotnull AND a.atttypid = 'pg_catalog.int8'::pg_catalog.regtype))
        """;

    private const string KeyColumn = """
        SELECT a.attgenerated = 's' AND NOT a.attnotnull AND a.atttypid = 'pg_catalog.text'::pg_catalog.regtype
                   AND a.attcollation = 'pg_catalog."C"'::pg_catalog.regcollation AS Valid,
               pg_catalog.pg_get_expr(d.adbin, d.adrelid) AS Expression
        FROM pg_catalog.pg_attribute a
        LEFT JOIN pg_catalog.pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
        WHERE a.attrelid = 'dmscs."DataStore"'::pg_catalog.regclass
          AND a.attname = 'NameComparisonKey' AND NOT a.attisdropped
        """;

    private const string Uniqueness = """
        SELECT pg_catalog.pg_get_constraintdef(c.oid) AS Definition, pg_catalog.pg_get_indexdef(i.indexrelid) AS Index
        FROM pg_catalog.pg_constraint c
        JOIN pg_catalog.pg_index i ON i.indexrelid = c.conindid
        WHERE c.conrelid = 'dmscs."DataStore"'::pg_catalog.regclass
          AND c.conname = 'UX_DataStore_TenantId_Name' AND c.contype = 'u' AND c.convalidated AND NOT c.condeferrable
          AND i.indisunique AND i.indisvalid AND i.indisready AND i.indislive AND i.indnullsnotdistinct
          AND i.indnkeyatts = 2 AND i.indnatts = 2 AND i.indpred IS NULL AND i.indexprs IS NULL
        """;

    private sealed record Key(bool Valid, string? Expression);

    private sealed record UniqueKey(string Definition, string Index);

    internal static string? Inspect(DbConnection connection, CmsJournal journal, JsonElement catalog)
    {
        if (
            connection.ExecuteScalar<int>("SELECT pg_catalog.current_setting('server_version_num')::int")
            < 150000
        )
        {
            return "CMS requires PostgreSQL 15 or later.";
        }
        if (
            (journal.IsPending(CmsJournal.NameKey) || journal.IsPending(CmsJournal.Uniqueness))
            && connection.ExecuteScalar<string>("SELECT pg_catalog.current_setting('server_encoding')")
                != "UTF8"
        )
        {
            return "The pending DataStore name key migration requires PostgreSQL UTF8 encoding.";
        }
        if (
            !connection.ExecuteScalar<bool>(
                """
                SELECT EXISTS (SELECT FROM pg_catalog.pg_collation
                    WHERE oid = pg_catalog.to_regcollation('pg_catalog."C"') AND collisdeterministic)
                """
            )
        )
        {
            return "The DataStore name key requires the deterministic pg_catalog.C collation.";
        }
        if (!connection.ExecuteScalar<bool>(SourceColumns))
        {
            return "DataStore.Name or TenantId differs from its approved CMS column definition.";
        }

        var key = connection.QuerySingleOrDefault<Key>(KeyColumn);
        var expected = CmsJournal.NameKeyColumn(catalog).GetProperty("storedExpression").GetString();
        if (key is not null && (!key.Valid || key.Expression != expected))
        {
            return "The PostgreSQL DataStore NameComparisonKey column differs from its approved definition.";
        }

        const string constraint = "UX_DataStore_TenantId_Name";
        var baseline = catalog.GetProperty("baselineNameUniqueness");
        var target = catalog.GetProperty("targetTables").GetProperty("DataStore");
        var unique = connection.QuerySingleOrDefault<UniqueKey>(Uniqueness);
        var canonical =
            unique
            == new UniqueKey(
                target.GetProperty("constraints").GetProperty(constraint).GetString()!,
                target.GetProperty("indexes").GetProperty(constraint).GetString()!
            );
        if (
            !canonical
            && unique
                != new UniqueKey(
                    baseline.GetProperty("constraint").GetString()!,
                    baseline.GetProperty("index").GetString()!
                )
        )
        {
            return "DataStore UX_DataStore_TenantId_Name must enforce the approved ordered UNIQUE NULLS NOT DISTINCT key.";
        }
        return journal.CheckNameKeyBoundary(key is not null, canonical);
    }
}
