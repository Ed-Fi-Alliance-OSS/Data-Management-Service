// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using Dapper;
using EdFi.DmsConfigurationService.Backend.Deploy;
using EdFi.DmsConfigurationService.Backend.Repositories;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace EdFi.DmsConfigurationService.Backend.Postgresql.Tests.Integration;

/// <summary>
/// A disposable CMS database for the aggregate-deletion fixtures. Every current embedded script is
/// deployed; the adverse configuration then recreates only the application education organization
/// cascade so that its DELETE trigger fires after the API client cascade, as on databases restored
/// or upgraded in that order. The shared integration database is never touched.
/// </summary>
internal sealed class AggregateDeleteTestDatabase : IAsyncDisposable
{
    private const string EducationOrganizationFk = "FK_ApplicationEducationOrganization_Application";
    private const string ApiClientFk = "FK_ApiClient_Application";
    private const string ClientEducationOrganizationClientFk = "FK_ApiClientEducationOrganization_ApiClient";

    private readonly string _databaseName;

    public AggregateDeleteTestDatabase()
    {
        NpgsqlConnectionStringBuilder builder = new(Configuration.DatabaseOptions.Value.DatabaseConnection)
        {
            Database = $"dms1690_delete_{Guid.NewGuid():N}",
            Pooling = false,
        };

        _databaseName = builder.Database!;
        ConnectionString = builder.ConnectionString;
    }

    public string ConnectionString { get; }

    public IOptions<DatabaseOptions> CreateDatabaseOptions(string? connectionString = null) =>
        Options.Create(
            new DatabaseOptions
            {
                DatabaseConnection = connectionString ?? ConnectionString,
                EncryptionKey = Configuration.DatabaseOptions.Value.EncryptionKey,
            }
        );

    public async Task DeployAsync(bool adverseOrder)
    {
        DatabaseDeployResult result = new Postgresql.Deploy.DatabaseDeploy().DeployDatabase(ConnectionString);

        if (result is DatabaseDeployResult.DatabaseDeployFailure failure)
        {
            Assert.Fail($"Database deploy failed: {failure.Error}");
        }

        if (!adverseOrder)
        {
            return;
        }

        await using NpgsqlConnection connection = await OpenAsync();
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync();
        await connection.ExecuteAsync(
            $"""
            ALTER TABLE "dmscs"."ApplicationEducationOrganization" DROP CONSTRAINT "{EducationOrganizationFk}";
            ALTER TABLE "dmscs"."ApplicationEducationOrganization"
                ADD CONSTRAINT "{EducationOrganizationFk}" FOREIGN KEY ("ApplicationId")
                REFERENCES "dmscs"."Application"("Id") ON DELETE CASCADE;
            """,
            transaction: transaction
        );
        await transaction.CommitAsync();
    }

    /// <summary>Opens a connection to the disposable database; the caller disposes it.</summary>
    public async Task<NpgsqlConnection> OpenAsync()
    {
        NpgsqlConnection connection = new(ConnectionString);
        try
        {
            await connection.OpenAsync();
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Asserts the actual firing order of the two Application DELETE cascade triggers, read from the
    /// catalog without altering it. Normal order fires the education organization cascade first;
    /// adverse order fires the API client cascade first.
    /// </summary>
    public async Task AssertOrderAsync(bool adverseOrder)
    {
        await using NpgsqlConnection connection = await OpenAsync();

        // Triggers fire in name order; compare names with ordinal (C) semantics, never OIDs.
        string[] firingOrder =
        [
            .. await connection.QueryAsync<string>(
                $"""
                SELECT c.conname
                FROM pg_trigger t
                JOIN pg_constraint c ON t.tgconstraint = c.oid
                WHERE t.tgrelid = '"dmscs"."Application"'::regclass
                  AND (t.tgtype & 8) <> 0
                  AND t.tgfoid = 'pg_catalog."RI_FKey_cascade_del"'::regproc
                  AND c.conname IN ('{EducationOrganizationFk}', '{ApiClientFk}')
                ORDER BY t.tgname COLLATE "C";
                """
            ),
        ];

        string[] expected = adverseOrder
            ? [ApiClientFk, EducationOrganizationFk]
            : [EducationOrganizationFk, ApiClientFk];
        firingOrder.Should().Equal(expected, "the DELETE cascade trigger order must be the configured one");

        var cascades = (
            await connection.QueryAsync<(string Name, bool Validated, char DeleteAction, char Enabled)>(
                $"""
                SELECT c.conname, c.convalidated, c.confdeltype, t.tgenabled
                FROM pg_constraint c
                JOIN pg_trigger t ON t.tgconstraint = c.oid
                    AND t.tgrelid = '"dmscs"."Application"'::regclass AND (t.tgtype & 8) <> 0
                WHERE c.conname IN ('{EducationOrganizationFk}', '{ApiClientFk}');
                """
            )
        ).ToArray();
        cascades.Should().HaveCount(2);
        cascades.Should().OnlyContain(row => row.Validated && row.DeleteAction == 'c' && row.Enabled == 'O');

        (bool deferrable, bool validated, char deleteAction) = await connection.QuerySingleAsync<(
            bool,
            bool,
            char
        )>(
            $"""
            SELECT condeferrable, convalidated, confdeltype FROM pg_constraint
            WHERE conname = '{ClientEducationOrganizationClientFk}'
              AND conrelid = '"dmscs"."ApiClientEducationOrganization"'::regclass;
            """
        );
        deferrable.Should().BeFalse("the composite client FK must stay immediate");
        validated.Should().BeTrue();
        deleteAction.Should().Be('a', "the composite client FK must stay NO ACTION");
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnectionStringBuilder maintenance = new(
            Configuration.DatabaseOptions.Value.DatabaseConnection
        )
        {
            Database = "postgres",
            Pooling = false,
        };

        await using NpgsqlConnection connection = new(maintenance.ConnectionString);
        await connection.OpenAsync();
        await connection.ExecuteAsync($"""DROP DATABASE IF EXISTS "{_databaseName}" WITH (FORCE);""");
    }
}

/// <summary>One seeded application with every row id the aggregate-deletion fixtures assert on.</summary>
internal sealed record SeededApplication(int ApplicationId, int[] ClientIds);

/// <summary>Seeds and snapshots populated CMS aggregates by raw SQL in a disposable database.</summary>
internal static class AggregateDeleteSeed
{
    public static async Task<long> InsertTenantAsync(NpgsqlConnection connection, string? name = null) =>
        await connection.ExecuteScalarAsync<long>(
            """INSERT INTO "dmscs"."Tenant" ("Name") VALUES (@Name) RETURNING "Id";""",
            new { Name = name ?? $"tenant-{Guid.NewGuid():N}" }
        );

    public static async Task<VendorApiClient[]> CurrentVendorClientsAsync(
        NpgsqlConnection connection,
        int vendorId
    ) =>
        [
            .. await connection.QueryAsync<VendorApiClient>(
                """
                SELECT ac."Id", ac."ClientId", ac."ClientUuid", ac."ApplicationId"
                FROM "dmscs"."ApiClient" ac
                JOIN "dmscs"."Application" a ON a."Id" = ac."ApplicationId"
                WHERE a."VendorId" = @VendorId ORDER BY ac."Id";
                """,
                new { VendorId = vendorId }
            ),
        ];

    public static async Task<int> InsertClientAsync(
        NpgsqlConnection connection,
        int applicationId,
        NpgsqlTransaction? transaction = null
    ) =>
        await connection.ExecuteScalarAsync<int>(
            """
            INSERT INTO "dmscs"."ApiClient" ("ApplicationId", "Name", "IsApproved", "ClientId", "ClientUuid")
            VALUES (@ApplicationId, @Name, true, @ClientId, @ClientUuid) RETURNING "Id";
            """,
            new
            {
                ApplicationId = applicationId,
                Name = $"late-{Guid.NewGuid():N}"[..30],
                ClientId = Guid.NewGuid().ToString(),
                ClientUuid = Guid.NewGuid(),
            },
            transaction
        );

    public static async Task<int> InsertVendorAsync(NpgsqlConnection connection, long? tenantId) =>
        await connection.ExecuteScalarAsync<int>(
            """INSERT INTO "dmscs"."Vendor" ("Company", "TenantId") VALUES (@Company, @TenantId) RETURNING "Id";""",
            new { Company = $"Vendor {Guid.NewGuid():N}", TenantId = tenantId }
        );

    /// <summary>A data store and a profile that several applications link to and that must survive.</summary>
    public static async Task<(int DataStoreId, int ProfileId)> InsertSharedResourcesAsync(
        NpgsqlConnection connection,
        long? tenantId
    )
    {
        int dataStoreId = await connection.ExecuteScalarAsync<int>(
            """
            INSERT INTO "dmscs"."DataStore" ("DataStoreType", "Name", "TenantId")
            VALUES ('Production', @Name, @TenantId) RETURNING "Id";
            """,
            new { Name = $"Data Store {Guid.NewGuid():N}", TenantId = tenantId }
        );
        int profileId = await connection.ExecuteScalarAsync<int>(
            """
            INSERT INTO "dmscs"."Profile" ("ProfileName", "Definition", "TenantId")
            VALUES (@Name, '<Profile/>', @TenantId) RETURNING "Id";
            """,
            new { Name = $"Profile {Guid.NewGuid():N}", TenantId = tenantId }
        );
        return (dataStoreId, profileId);
    }

    /// <summary>
    /// Inserts an application with its education organizations, a profile link and clients. Each
    /// client is (inheritsApplicationEducationOrganizations, its own mapped education organizations);
    /// mapped organizations must be among the application's.
    /// </summary>
    public static async Task<SeededApplication> InsertApplicationAsync(
        NpgsqlConnection connection,
        int vendorId,
        long[] applicationEducationOrganizationIds,
        (int DataStoreId, int ProfileId) shared,
        params (bool Inherits, long[] MappedEducationOrganizationIds)[] clients
    )
    {
        int applicationId = await connection.ExecuteScalarAsync<int>(
            """
            INSERT INTO "dmscs"."Application" ("ApplicationName", "VendorId", "ClaimSetName", "CreatedBy")
            VALUES (@Name, @VendorId, 'Test Claim Set', 'seed') RETURNING "Id";
            """,
            new { Name = $"Application {Guid.NewGuid():N}", VendorId = vendorId }
        );

        foreach (long educationOrganizationId in applicationEducationOrganizationIds)
        {
            await connection.ExecuteAsync(
                """
                INSERT INTO "dmscs"."ApplicationEducationOrganization" ("ApplicationId", "EducationOrganizationId", "CreatedBy")
                VALUES (@ApplicationId, @EducationOrganizationId, 'seed');
                """,
                new { ApplicationId = applicationId, EducationOrganizationId = educationOrganizationId }
            );
        }

        await connection.ExecuteAsync(
            """INSERT INTO "dmscs"."ApplicationProfile" ("ApplicationId", "ProfileId") VALUES (@ApplicationId, @ProfileId);""",
            new { ApplicationId = applicationId, shared.ProfileId }
        );

        List<int> clientIds = [];
        foreach ((bool inherits, long[] mapped) in clients)
        {
            int clientId = await connection.ExecuteScalarAsync<int>(
                """
                INSERT INTO "dmscs"."ApiClient"
                    ("ApplicationId", "Name", "IsApproved", "ClientId", "ClientUuid", "InheritsApplicationEducationOrganizations", "CreatedBy")
                VALUES (@ApplicationId, @Name, true, @ClientId, @ClientUuid, @Inherits, 'seed') RETURNING "Id";
                """,
                new
                {
                    ApplicationId = applicationId,
                    Name = $"client-{Guid.NewGuid():N}"[..30],
                    ClientId = Guid.NewGuid().ToString(),
                    ClientUuid = Guid.NewGuid(),
                    Inherits = inherits,
                }
            );
            clientIds.Add(clientId);

            await connection.ExecuteAsync(
                """INSERT INTO "dmscs"."ApiClientDataStore" ("ApiClientId", "DataStoreId") VALUES (@ClientId, @DataStoreId);""",
                new { ClientId = clientId, shared.DataStoreId }
            );

            foreach (long educationOrganizationId in mapped)
            {
                await connection.ExecuteAsync(
                    """
                    INSERT INTO "dmscs"."ApiClientEducationOrganization"
                        ("ApiClientId", "ApplicationId", "EducationOrganizationId", "CreatedBy")
                    VALUES (@ClientId, @ApplicationId, @EducationOrganizationId, 'seed');
                    """,
                    new
                    {
                        ClientId = clientId,
                        ApplicationId = applicationId,
                        EducationOrganizationId = educationOrganizationId,
                    }
                );
            }
        }

        return new SeededApplication(applicationId, [.. clientIds]);
    }

    /// <summary>
    /// Standard populated application: education organizations 1001-1003; client I inherits all
    /// three, client N is narrowed to 1002.
    /// </summary>
    public static Task<SeededApplication> InsertStandardApplicationAsync(
        NpgsqlConnection connection,
        int vendorId,
        (int DataStoreId, int ProfileId) shared
    ) =>
        InsertApplicationAsync(
            connection,
            vendorId,
            [1001, 1002, 1003],
            shared,
            (true, [1001, 1002, 1003]),
            (false, [1002])
        );

    /// <summary>Rows owned by the application, by captured ids; zero after a complete deletion.</summary>
    public static async Task<int> CountOwnedRowsAsync(
        NpgsqlConnection connection,
        SeededApplication seeded
    ) =>
        await connection.ExecuteScalarAsync<int>(
            """
            SELECT (SELECT COUNT(*) FROM "dmscs"."Application" WHERE "Id" = @ApplicationId)
                 + (SELECT COUNT(*) FROM "dmscs"."ApiClient" WHERE "Id" = ANY(@ClientIds) OR "ApplicationId" = @ApplicationId)
                 + (SELECT COUNT(*) FROM "dmscs"."ApplicationEducationOrganization" WHERE "ApplicationId" = @ApplicationId)
                 + (SELECT COUNT(*) FROM "dmscs"."ApiClientEducationOrganization" WHERE "ApiClientId" = ANY(@ClientIds) OR "ApplicationId" = @ApplicationId)
                 + (SELECT COUNT(*) FROM "dmscs"."ApiClientDataStore" WHERE "ApiClientId" = ANY(@ClientIds))
                 + (SELECT COUNT(*) FROM "dmscs"."ApplicationProfile" WHERE "ApplicationId" = @ApplicationId);
            """,
            new { seeded.ApplicationId, seeded.ClientIds }
        );

    /// <summary>
    /// A complete, ordered snapshot (including audit columns) of every aggregate table, leaving out
    /// the rows owned by <paramref name="excluded"/>. Equal snapshots mean nothing else changed.
    /// </summary>
    public static Task<string> SnapshotAsync(
        NpgsqlConnection connection,
        params SeededApplication[] excluded
    ) => SnapshotAsync(connection, [], excluded);

    /// <summary>As above, also leaving out the vendors in <paramref name="excludedVendorIds"/>.</summary>
    public static async Task<string> SnapshotAsync(
        NpgsqlConnection connection,
        int[] excludedVendorIds,
        params SeededApplication[] excluded
    )
    {
        int[] applicationIds = [.. excluded.Select(application => application.ApplicationId)];
        int[] clientIds = [.. excluded.SelectMany(application => application.ClientIds)];

        (string Table, string Filter)[] tables =
        [
            ("Vendor", "t.\"Id\" <> ALL(@VendorIds)"),
            ("VendorNamespacePrefix", "t.\"VendorId\" <> ALL(@VendorIds)"),
            ("DataStore", "TRUE"),
            ("Profile", "TRUE"),
            ("Application", "t.\"Id\" <> ALL(@ApplicationIds)"),
            ("ApplicationEducationOrganization", "t.\"ApplicationId\" <> ALL(@ApplicationIds)"),
            ("ApplicationProfile", "t.\"ApplicationId\" <> ALL(@ApplicationIds)"),
            ("ApiClient", "t.\"Id\" <> ALL(@ClientIds)"),
            ("ApiClientDataStore", "t.\"ApiClientId\" <> ALL(@ClientIds)"),
            ("ApiClientEducationOrganization", "t.\"ApiClientId\" <> ALL(@ClientIds)"),
        ];

        List<string> parts = [];
        foreach ((string table, string filter) in tables)
        {
            string json = await connection.ExecuteScalarAsync<string>(
                $"""
                SELECT COALESCE(jsonb_agg(to_jsonb(t) ORDER BY to_jsonb(t)::text), '[]'::jsonb)::text
                FROM "dmscs"."{table}" t WHERE {filter};
                """,
                new
                {
                    ApplicationIds = applicationIds,
                    ClientIds = clientIds,
                    VendorIds = excludedVendorIds,
                }
            ) ?? "[]";
            parts.Add($"{table}:{json}");
        }

        return string.Join('\n', parts);
    }
}
