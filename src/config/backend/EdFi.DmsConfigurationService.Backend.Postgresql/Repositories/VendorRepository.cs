// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using Dapper;
using EdFi.DmsConfigurationService.Backend.Repositories;
using EdFi.DmsConfigurationService.Backend.Services;
using EdFi.DmsConfigurationService.DataModel.Infrastructure;
using EdFi.DmsConfigurationService.DataModel.Model;
using EdFi.DmsConfigurationService.DataModel.Model.Application;
using EdFi.DmsConfigurationService.DataModel.Model.Vendor;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace EdFi.DmsConfigurationService.Backend.Postgresql.Repositories
{
    public class VendorRepository(
        IOptions<DatabaseOptions> databaseOptions,
        ILogger<VendorRepository> logger,
        IAuditContext auditContext,
        ITenantContextProvider tenantContextProvider
    ) : IVendorRepository
    {
        private TenantContext TenantContext => tenantContextProvider.Context;

        private long? TenantId => TenantContext is TenantContext.Multitenant mt ? mt.TenantId : null;

        public async Task<VendorInsertResult> InsertVendor(VendorInsertCommand command)
        {
            await using var connection = new NpgsqlConnection(databaseOptions.Value.DatabaseConnection);
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            try
            {
                // Create-only: a company that already exists in the caller's tenant violates
                // UX_Vendor_TenantId_Company, caught below, and nothing is written.
                var sql = """
                    INSERT INTO "dmscs"."Vendor" ("Company", "ContactName", "ContactEmailAddress", "CreatedBy", "TenantId")
                    VALUES (@Company, @ContactName, @ContactEmailAddress, @CreatedBy, @TenantId)
                    RETURNING "Id";
                    """;

                int id = await connection.ExecuteScalarAsync<int>(
                    sql,
                    new
                    {
                        command.Company,
                        command.ContactName,
                        command.ContactEmailAddress,
                        CreatedBy = auditContext.GetCurrentUser(),
                        TenantId,
                    }
                );

                sql = """
                    INSERT INTO "dmscs"."VendorNamespacePrefix" ("VendorId", "NamespacePrefix", "CreatedBy")
                    VALUES (@VendorId, @NamespacePrefix, @CreatedBy);
                    """;

                var currentUser = auditContext.GetCurrentUser();
                var namespacePrefixes = command
                    .NamespacePrefixes.Split(
                        ',',
                        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
                    )
                    .Select(p => new
                    {
                        VendorId = id,
                        NamespacePrefix = p.Trim(),
                        CreatedBy = currentUser,
                    });

                await connection.ExecuteAsync(sql, namespacePrefixes);
                await transaction.CommitAsync();

                return new VendorInsertResult.Success(id);
            }
            catch (PostgresException ex)
                when (ex.SqlState == PostgresErrorCodes.UniqueViolation
                    && ex.ConstraintName == "UX_Vendor_TenantId_Company"
                )
            {
                logger.LogWarning(ex, "Company Name must be unique");
                await transaction.RollbackAsync();
                return new VendorInsertResult.FailureDuplicateCompanyName();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Insert vendor failure");
                await transaction.RollbackAsync();
                return new VendorInsertResult.FailureUnknown(ex.Message);
            }
        }

        private static readonly IReadOnlyDictionary<string, string> OrderByColumns = new Dictionary<
            string,
            string
        >(StringComparer.OrdinalIgnoreCase)
        {
            ["id"] = "Id",
            ["company"] = "Company",
            ["contactName"] = "ContactName",
            ["contactEmailAddress"] = "ContactEmailAddress",
        };

        private static string BuildOrderByClause(VendorQuery query, string? tableAlias = null)
        {
            if (query.OrderBy is not null && OrderByColumns.TryGetValue(query.OrderBy, out var col))
            {
                return PostgresqlIdentifier.OrderBy(col, query.IsDescending, tableAlias);
            }

            return PostgresqlIdentifier.OrderBy("Id", isDescending: false, tableAlias);
        }

        private static string BuildFilterClause(VendorQuery query)
        {
            var conditions = new List<string>();
            if (query.Id.HasValue)
            {
                conditions.Add("\"Id\" = @Id");
            }
            if (query.Company is not null)
            {
                conditions.Add("\"Company\" = @Company");
            }
            if (query.ContactName is not null)
            {
                conditions.Add("\"ContactName\" = @ContactName");
            }
            if (query.ContactEmailAddress is not null)
            {
                conditions.Add("\"ContactEmailAddress\" = @ContactEmailAddress");
            }
            if (query.NamespacePrefixes is not null)
            {
                conditions.Add(
                    "EXISTS (SELECT 1 FROM \"dmscs\".\"VendorNamespacePrefix\" np WHERE np.\"VendorId\" = \"Id\" AND np.\"NamespacePrefix\" = @NamespacePrefixes)"
                );
            }
            return conditions.Count > 0 ? " AND " + string.Join(" AND ", conditions) : string.Empty;
        }

        public async Task<VendorQueryResult> QueryVendor(VendorQuery query)
        {
            await using var connection = new NpgsqlConnection(databaseOptions.Value.DatabaseConnection);
            try
            {
                string orderByClause = BuildOrderByClause(query);
                string filterClause = BuildFilterClause(query);
                string outerOrderByClause = BuildOrderByClause(query, "v");
                var sql = $"""
                    SELECT v."Id", v."Company", v."ContactName", v."ContactEmailAddress", v."TenantId", p."NamespacePrefix"
                    FROM (SELECT * FROM "dmscs"."Vendor" WHERE {TenantContext.TenantWhereClause()}{filterClause} {orderByClause} {query.BuildPagingClause()}) AS v
                    LEFT OUTER JOIN "dmscs"."VendorNamespacePrefix" p ON v."Id" = p."VendorId"
                    {outerOrderByClause};
                    """;
                var vendors = await connection.QueryAsync<VendorResponse, string, VendorResponse>(
                    sql,
                    (vendor, namespacePrefix) =>
                    {
                        vendor.NamespacePrefixes = namespacePrefix;
                        return vendor;
                    },
                    param: new
                    {
                        query.Limit,
                        query.Offset,
                        TenantId,
                        query.Id,
                        query.Company,
                        query.ContactName,
                        query.ContactEmailAddress,
                        query.NamespacePrefixes,
                    },
                    splitOn: "NamespacePrefix"
                );

                var returnVendors = vendors
                    .GroupBy(v => v.Id)
                    .Select(g =>
                    {
                        var grouped = g.First();
                        grouped.NamespacePrefixes = string.Join(',', g.Select(x => x.NamespacePrefixes));
                        return grouped;
                    })
                    .ToList();
                return new VendorQueryResult.Success(returnVendors);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Query vendor failure");
                return new VendorQueryResult.FailureUnknown(ex.Message);
            }
        }

        public async Task<VendorGetResult> GetVendor(int id)
        {
            await using var connection = new NpgsqlConnection(databaseOptions.Value.DatabaseConnection);
            try
            {
                var sql = $"""
                    SELECT v."Id", v."Company", v."ContactName", v."ContactEmailAddress", v."TenantId", p."NamespacePrefix"
                    FROM "dmscs"."Vendor" v LEFT OUTER JOIN "dmscs"."VendorNamespacePrefix" p ON v."Id" = p."VendorId"
                    WHERE v."Id" = @Id AND {TenantContext.TenantWhereClause("v")};
                    """;
                var vendors = await connection.QueryAsync<VendorResponse, string, VendorResponse>(
                    sql,
                    (vendor, namespacePrefix) =>
                    {
                        vendor.NamespacePrefixes = namespacePrefix;
                        return vendor;
                    },
                    param: new { Id = id, TenantId },
                    splitOn: "NamespacePrefix"
                );

                if (!vendors.Any())
                {
                    return new VendorGetResult.FailureNotFound();
                }

                var returnVendors = vendors
                    .GroupBy(v => v.Id)
                    .Select(g =>
                    {
                        var grouped = g.First();
                        grouped.NamespacePrefixes = string.Join(',', g.Select(x => x.NamespacePrefixes));
                        return grouped;
                    });

                return new VendorGetResult.Success(returnVendors.Single());
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Get vendor failure");
                return new VendorGetResult.FailureUnknown(ex.Message);
            }
        }

        public async Task<VendorUpdateResult> UpdateVendor(VendorUpdateCommand command)
        {
            var sql = $"""
                UPDATE "dmscs"."Vendor"
                SET "Company"=@Company, "ContactName"=@ContactName, "ContactEmailAddress"=@ContactEmailAddress,
                    "LastModifiedAt"=@LastModifiedAt, "ModifiedBy"=@ModifiedBy
                WHERE "Id" = @Id AND {TenantContext.TenantWhereClause()};
                """;

            await using var connection = new NpgsqlConnection(databaseOptions.Value.DatabaseConnection);
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            try
            {
                var affectedRows = await connection.ExecuteAsync(
                    sql,
                    new
                    {
                        command.Id,
                        command.Company,
                        command.ContactName,
                        command.ContactEmailAddress,
                        LastModifiedAt = auditContext.GetCurrentTimestamp(),
                        ModifiedBy = auditContext.GetCurrentUser(),
                        TenantId,
                    }
                );

                if (affectedRows == 0)
                {
                    return new VendorUpdateResult.FailureNotExists();
                }

                sql = "DELETE FROM \"dmscs\".\"VendorNamespacePrefix\" WHERE \"VendorId\" = @VendorId";
                await connection.ExecuteAsync(sql, new { VendorId = command.Id });

                sql = """
                    INSERT INTO "dmscs"."VendorNamespacePrefix" ("VendorId", "NamespacePrefix", "CreatedBy")
                    VALUES (@VendorId, @NamespacePrefix, @CreatedBy);
                    """;

                var currentUser = auditContext.GetCurrentUser();
                var namespacePrefixes = command
                    .NamespacePrefixes.Split(
                        ',',
                        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
                    )
                    .Select(p => new
                    {
                        VendorId = command.Id,
                        NamespacePrefix = p.Trim(),
                        CreatedBy = currentUser,
                    });

                await connection.ExecuteAsync(sql, namespacePrefixes);
                await transaction.CommitAsync();

                return new VendorUpdateResult.Success();
            }
            catch (PostgresException ex)
                when (ex.SqlState == PostgresErrorCodes.UniqueViolation
                    && ex.ConstraintName == "UX_Vendor_TenantId_Company"
                )
            {
                logger.LogWarning(ex, "Company Name must be unique");
                await RollbackSafelyAsync(transaction);
                return new VendorUpdateResult.FailureDuplicateCompanyName();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Update vendor failure");
                await RollbackSafelyAsync(transaction);
                return new VendorUpdateResult.FailureUnknown(ex.Message);
            }
        }

        /// <summary>
        /// Reads the vendor's update-relevant state and every ApiClient it owns in one
        /// transaction that row-locks the Vendor row, so the snapshot waits out any in-flight
        /// vendor update and the client list belongs to that same snapshot. Applications and
        /// clients are reached only through the tenant-scoped vendor row, so they need no
        /// further tenant predicate. Namespace prefixes are ordered deterministically because
        /// the table records no insertion order.
        /// </summary>
        public async Task<VendorUpdateStateResult> GetVendorUpdateState(int vendorId)
        {
            await using var connection = new NpgsqlConnection(databaseOptions.Value.DatabaseConnection);
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            try
            {
                var vendorSql = $"""
                    SELECT v."Company", v."ContactName", v."ContactEmailAddress"
                    FROM "dmscs"."Vendor" v
                    WHERE v."Id" = @Id AND {TenantContext.TenantWhereClause("v")}
                    FOR UPDATE OF v;
                    """;
                var vendor = await connection.QuerySingleOrDefaultAsync<(
                    string Company,
                    string? ContactName,
                    string? ContactEmailAddress
                )?>(vendorSql, new { Id = vendorId, TenantId }, transaction);

                if (vendor is null)
                {
                    await transaction.CommitAsync();
                    return new VendorUpdateStateResult.FailureNotExists();
                }

                var namespacePrefixes = await connection.QueryAsync<string>(
                    """
                    SELECT "NamespacePrefix" FROM "dmscs"."VendorNamespacePrefix"
                    WHERE "VendorId" = @VendorId
                    ORDER BY "NamespacePrefix";
                    """,
                    new { VendorId = vendorId },
                    transaction
                );

                VendorApiClient[] clients =
                [
                    .. await connection.QueryAsync<VendorApiClient>(
                        """
                        SELECT ac."Id", ac."ClientId", ac."ClientUuid", ac."ApplicationId"
                        FROM "dmscs"."ApiClient" ac
                        JOIN "dmscs"."Application" a ON a."Id" = ac."ApplicationId"
                        WHERE a."VendorId" = @VendorId
                        ORDER BY ac."ApplicationId", ac."Id";
                        """,
                        new { VendorId = vendorId },
                        transaction
                    ),
                ];

                await transaction.CommitAsync();

                return new VendorUpdateStateResult.Success(
                    new VendorUpdateState(
                        vendor.Value.Company,
                        vendor.Value.ContactName,
                        vendor.Value.ContactEmailAddress,
                        string.Join(',', namespacePrefixes),
                        clients
                    )
                );
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Get vendor update state failure");
                await RollbackSafelyAsync(transaction);
                return new VendorUpdateStateResult.FailureUnknown(ex.Message);
            }
        }

        /// <summary>
        /// Rolls the transaction back without letting a rollback failure replace the intended
        /// failure result; the disposal of the transaction remains the backstop.
        /// </summary>
        private async Task RollbackSafelyAsync(NpgsqlTransaction transaction)
        {
            try
            {
                await transaction.RollbackAsync();
            }
            catch (Exception rollbackException)
            {
                logger.LogError(rollbackException, "Transaction rollback failed");
            }
        }

        /// <summary>
        /// Each lock is its own statement, so the statement after it takes a new snapshot and sees
        /// whatever committed while it waited. Locking the vendor row FOR UPDATE waits for, and
        /// then blocks, the FOR KEY SHARE lock that inserting an application under the vendor
        /// takes on it; locking the application rows does the same for an ApiClient inserted into
        /// or moved onto one of them.
        /// </summary>
        public async Task<VendorDeleteResult> DeleteVendor(
            int id,
            IReadOnlyCollection<VendorApiClient> cleanedClients
        )
        {
            await using var connection = new NpgsqlConnection(databaseOptions.Value.DatabaseConnection);
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            try
            {
                int? vendorId = await connection.QuerySingleOrDefaultAsync<int?>(
                    $"""
                    SELECT v."Id" FROM "dmscs"."Vendor" v
                    WHERE v."Id" = @Id AND {TenantContext.TenantWhereClause("v")}
                    FOR UPDATE OF v;
                    """,
                    new { Id = id, TenantId },
                    transaction
                );
                if (vendorId is null)
                {
                    await transaction.CommitAsync();
                    return new VendorDeleteResult.FailureNotExists();
                }

                await connection.ExecuteAsync(
                    """
                    SELECT "Id" FROM "dmscs"."Application" WHERE "VendorId" = @Id ORDER BY "Id" FOR UPDATE;
                    """,
                    new { Id = id },
                    transaction
                );

                var currentClients = await connection.QueryAsync<(int Id, Guid ClientUuid)>(
                    """
                    SELECT ac."Id", ac."ClientUuid"
                    FROM "dmscs"."ApiClient" ac
                    JOIN "dmscs"."Application" a ON a."Id" = ac."ApplicationId"
                    WHERE a."VendorId" = @Id
                    FOR UPDATE OF ac;
                    """,
                    new { Id = id },
                    transaction
                );

                HashSet<(int, Guid)> cleaned =
                [
                    .. cleanedClients.Select(client => (client.Id, client.ClientUuid)),
                ];
                if (!currentClients.All(cleaned.Contains))
                {
                    await RollbackSafelyAsync(transaction);
                    return new VendorDeleteResult.FailureClientsChanged();
                }

                // Only after the guard. Restores and pg_upgrade can reverse the cascade order
                // assumed by script 0038, so the restrictive client references are removed before
                // the parent. This cleanup rolls back with everything else if a later step fails.
                await connection.ExecuteAsync(
                    """
                    DELETE FROM "dmscs"."ApiClientEducationOrganization"
                    WHERE "ApplicationId" IN (
                        SELECT "Id" FROM "dmscs"."Application" WHERE "VendorId" = @Id
                    );
                    """,
                    new { Id = id },
                    transaction
                );

                await connection.ExecuteAsync(
                    $"""
                    DELETE FROM "dmscs"."VendorNamespacePrefix" WHERE "VendorId" IN (
                        SELECT "Id" FROM "dmscs"."Vendor" WHERE "Id" = @Id AND {TenantContext.TenantWhereClause()}
                    );
                    """,
                    new { Id = id, TenantId },
                    transaction
                );

                // Only the vendor row decides the outcome; a missing parent row undoes the cleanup.
                var affectedRows = await connection.ExecuteAsync(
                    $"""
                    DELETE FROM "dmscs"."Vendor" WHERE "Id" = @Id AND {TenantContext.TenantWhereClause()};
                    """,
                    new { Id = id, TenantId },
                    transaction
                );
                if (affectedRows == 0)
                {
                    await RollbackSafelyAsync(transaction);
                    return new VendorDeleteResult.FailureNotExists();
                }

                await transaction.CommitAsync();
                return new VendorDeleteResult.Success();
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DeadlockDetected)
            {
                // Either participant of a deadlock can be the victim, for example a client write that
                // holds its client row while the delete holds the application rows. The transaction
                // rolled back, so the delete can be retried.
                logger.LogWarning(ex, "Delete vendor transaction was chosen as a deadlock victim");
                await RollbackSafelyAsync(transaction);
                return new VendorDeleteResult.FailureClientsChanged();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Delete vendor failure");
                await RollbackSafelyAsync(transaction);
                return new VendorDeleteResult.FailureUnknown(ex.Message);
            }
        }

        public async Task<VendorApplicationsResult> GetVendorApplications(int vendorId)
        {
            await using var connection = new NpgsqlConnection(databaseOptions.Value.DatabaseConnection);
            try
            {
                // First get applications with edOrgs
                string sqlEdOrgs = $"""
                    SELECT
                        v."Id" AS "VendorId", a."Id", a."ApplicationName", a."ClaimSetName",
                        -- Enabled: application is enabled only if it has ApiClients and ALL are approved (application-wide)
                        (SELECT COALESCE(BOOL_AND(ac."IsApproved"), false) FROM "dmscs"."ApiClient" ac WHERE ac."ApplicationId" = a."Id") AS "Enabled",
                        eo."EducationOrganizationId"
                    FROM "dmscs"."Vendor" v
                    LEFT OUTER JOIN "dmscs"."Application" a ON v."Id" = a."VendorId"
                    LEFT OUTER JOIN "dmscs"."ApplicationEducationOrganization" eo ON a."Id" = eo."ApplicationId"
                    WHERE v."Id" = @VendorId AND {TenantContext.TenantWhereClause("v")};
                    """;

                bool vendorExists = false;
                Dictionary<int, ApplicationResponse> response = [];

                await connection.QueryAsync<ApplicationResponse, long?, ApplicationResponse>(
                    sqlEdOrgs,
                    (application, educationOrganizationId) =>
                    {
                        vendorExists = application.VendorId == vendorId;
                        if (application.Id == 0)
                        {
                            // vendor exists without applications
                            return application;
                        }

                        if (response.TryGetValue(application.Id, out ApplicationResponse? thisApplication))
                        {
                            if (educationOrganizationId is not null)
                            {
                                thisApplication.EducationOrganizationIds.Add(educationOrganizationId.Value);
                            }
                        }
                        else
                        {
                            if (educationOrganizationId is not null)
                            {
                                application.EducationOrganizationIds.Add(educationOrganizationId.Value);
                            }
                            response.Add(application.Id, application);
                        }

                        return application;
                    },
                    param: new { VendorId = vendorId, TenantId },
                    splitOn: "EducationOrganizationId"
                );

                // Now get data store IDs for each application through ApiClient
                if (response.Any())
                {
                    string sqlDataStores = """
                            SELECT
                                a."Id" AS "ApplicationId",
                                acdi."DataStoreId"
                            FROM "dmscs"."Application" a
                            INNER JOIN "dmscs"."ApiClient" ac ON a."Id" = ac."ApplicationId"
                            INNER JOIN "dmscs"."ApiClientDataStore" acdi ON ac."Id" = acdi."ApiClientId"
                            WHERE a."VendorId" = @VendorId;
                        """;

                    await connection.QueryAsync<int, int, int>(
                        sqlDataStores,
                        (applicationId, dataStoreId) =>
                        {
                            if (
                                response.TryGetValue(applicationId, out ApplicationResponse? application)
                                && !application.DataStoreIds.Contains(dataStoreId)
                            )
                            {
                                application.DataStoreIds.Add(dataStoreId);
                            }
                            return applicationId;
                        },
                        param: new { VendorId = vendorId },
                        splitOn: "DataStoreId"
                    );

                    // Get Profile IDs for each application
                    string sqlProfiles = """
                            SELECT
                                ap."ApplicationId",
                                ap."ProfileId"
                            FROM "dmscs"."ApplicationProfile" ap
                            INNER JOIN "dmscs"."Application" a ON ap."ApplicationId" = a."Id"
                            WHERE a."VendorId" = @VendorId;
                        """;

                    await connection.QueryAsync<int, int, int>(
                        sqlProfiles,
                        (applicationId, profileId) =>
                        {
                            if (
                                response.TryGetValue(applicationId, out ApplicationResponse? application)
                                && !application.ProfileIds.Contains(profileId)
                            )
                            {
                                application.ProfileIds.Add(profileId);
                            }
                            return applicationId;
                        },
                        param: new { VendorId = vendorId },
                        splitOn: "ProfileId"
                    );
                }

                if (!vendorExists)
                {
                    return new VendorApplicationsResult.FailureNotExists();
                }

                return new VendorApplicationsResult.Success(response.Values.OrderBy(a => a.ApplicationName));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Get vendor applications failure");
                return new VendorApplicationsResult.FailureUnknown(ex.Message);
            }
        }
    }
}
