// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using Dapper;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace EdFi.DmsConfigurationService.Upgrade811;

internal sealed class ConnectedDatabaseInspector(
    Func<DbConnection, DatabaseSelection, DatabaseInspection> inspectRelease
)
{
    private const string PostgresqlFacts = """
        SELECT pg_catalog.current_database()::text = @ExpectedDatabase AS MatchesDatabase,
               NOT pg_catalog.pg_is_in_recovery()
                   AND NOT pg_catalog.current_setting('transaction_read_only')::boolean AS Writable,
               (SELECT count(*) = 2
                FROM pg_catalog.pg_class t
                JOIN pg_catalog.pg_namespace s ON s.oid = t.relnamespace
                JOIN (VALUES (@FirstSchema, @FirstTable), (@SecondSchema, @SecondTable)) AS required(ns, rel)
                  ON s.nspname = required.ns AND t.relname = required.rel
                WHERE t.relkind IN ('r', 'p')
                  AND pg_catalog.has_schema_privilege(s.oid, 'USAGE')
                  AND pg_catalog.has_table_privilege(t.oid, 'SELECT')) AS CatalogReadable,
               pg_catalog.current_setting('quote_all_identifiers')::boolean AS QuoteAllIdentifiers
        """;

    // Updateability reflects the connected replica, including a readable Always On secondary.
    private const string MssqlFacts = """
        SELECT CAST(CASE WHEN DB_ID() = DB_ID(@ExpectedDatabase) THEN 1 ELSE 0 END AS bit) AS MatchesDatabase,
               CAST(CASE CONVERT(nvarchar(60), DATABASEPROPERTYEX(DB_NAME(), 'Updateability'))
                    WHEN N'READ_WRITE' THEN 1 WHEN N'READ_ONLY' THEN 0 END AS bit) AS Writable,
               (SELECT CAST(CASE WHEN COUNT(*) = 2 THEN 1 ELSE 0 END AS bit)
                FROM sys.tables t
                JOIN sys.schemas s ON s.schema_id = t.schema_id
                JOIN (VALUES (@FirstSchema, @FirstTable), (@SecondSchema, @SecondTable)) AS required(ns, rel)
                  ON s.name = required.ns AND t.name = required.rel
                WHERE HAS_PERMS_BY_NAME(QUOTENAME(s.name) + N'.' + QUOTENAME(t.name), 'OBJECT', 'SELECT') = 1
               ) AS CatalogReadable,
               CAST(0 AS bit) AS QuoteAllIdentifiers
        """;

    private sealed record DatabaseFacts(
        bool MatchesDatabase,
        bool? Writable,
        bool CatalogReadable,
        bool QuoteAllIdentifiers
    );

    internal DatabaseInspection Inspect(DatabaseSelection database)
    {
        var failure = "Unable to connect to the selected database.";
        try
        {
            using var connection = CreateConnection(database);
            // Capture the configured name before opening or following a provider redirect.
            var expectedDatabase = connection.Database;
            connection.Open();
            failure = "Unable to read required database information.";
            return InspectConnected(connection, expectedDatabase, database);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Provider diagnostics may contain credentials, connection options or data values.
            return new(UpgradeState.Blocked, failure);
        }
    }

    internal static DbConnection CreateConnection(DatabaseSelection database) =>
        database.Provider == DatabaseProvider.Postgresql
            ? new NpgsqlConnection(database.ConnectionString)
            : new SqlConnection(database.ConnectionString);

    internal DatabaseInspection InspectConnected(
        DbConnection connection,
        string expectedDatabase,
        DatabaseSelection database
    )
    {
        return InspectDatabaseFacts(connection, expectedDatabase, database)
            ?? inspectRelease(connection, database);
    }

    internal static DatabaseInspection? InspectDatabaseFacts(
        DbConnection connection,
        string expectedDatabase,
        DatabaseSelection database,
        DbTransaction? transaction = null
    )
    {
        var cms = database.SchemaSet is null;
        var postgres = database.Provider == DatabaseProvider.Postgresql;
        var journalSchema = postgres ? "public" : "dbo";
        var facts = connection.QuerySingle<DatabaseFacts>(
            postgres ? PostgresqlFacts : MssqlFacts,
            new
            {
                ExpectedDatabase = expectedDatabase,
                FirstSchema = cms ? journalSchema : "dms",
                FirstTable = cms ? "dmscs_SchemaVersions" : "EffectiveSchema",
                SecondSchema = cms ? "dmscs" : "dms",
                SecondTable = cms ? "DataStore" : "SchemaComponent",
            },
            transaction
        );

        if (!facts.MatchesDatabase)
        {
            return new(UpgradeState.Blocked, "The connected database differs from the configured database.");
        }

        if (facts.QuoteAllIdentifiers)
        {
            return new(
                UpgradeState.Blocked,
                "The PostgreSQL session has quote_all_identifiers=on. Set Options=-c quote_all_identifiers=off in the upgrade connection string."
            );
        }

        if (facts.Writable is null)
        {
            return new(UpgradeState.Blocked, "Database writability could not be verified.");
        }

        if (!facts.Writable.Value)
        {
            return new(
                UpgradeState.Blocked,
                postgres
                    ? "The PostgreSQL session is read-only or connected to a standby."
                    : "The SQL Server database is read-only or connected to a secondary replica."
            );
        }

        if (!facts.CatalogReadable)
        {
            return new(
                UpgradeState.Blocked,
                cms
                    ? "The CMS script journal and DataStore tables must exist and be readable."
                    : "The DMS EffectiveSchema and SchemaComponent tables must exist and be readable."
            );
        }

        return null;
    }
}
