// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using Dapper;
using EdFi.DmsConfigurationService.Backend.Deploy;
using FluentAssertions;
using Npgsql;

namespace EdFi.DmsConfigurationService.Backend.Postgresql.Tests.Integration;

[TestFixture]
public class Given_CMS_PostgreSQL_database_shape
{
    private static readonly string[] ExpectedTableNames =
    [
        "ApiClient",
        "ApiClientDataStore",
        "ApiClientEducationOrganization",
        "ApiClientOwnershipToken",
        "Application",
        "ApplicationEducationOrganization",
        "ApplicationProfile",
        "AuthorizationStrategy",
        "ClaimSet",
        "ClaimsHierarchy",
        "DataStore",
        "DataStoreContext",
        "DataStoreDerivative",
        "DataStoreManage",
        "EducationOrganizationSnapshot",
        "EducationOrganizationSnapshotTarget",
        "Job",
        "JobSchedule",
        "OpenIddictApplication",
        "OpenIddictApplicationScope",
        "OpenIddictAuthorization",
        "OpenIddictClientRole",
        "OpenIddictKey",
        "OpenIddictRole",
        "OpenIddictScope",
        "OpenIddictToken",
        "OwnershipToken",
        "Profile",
        "ResourceClaim",
        "Tenant",
        "Vendor",
        "VendorNamespacePrefix",
    ];

    private static readonly Dictionary<string, string[]> ExpectedRepresentativeColumns = new()
    {
        ["Vendor"] = ["Id", "TenantId", "Company", "ContactName", "ContactEmailAddress"],
        ["ClaimSet"] = ["Id", "TenantId", "ClaimSetName", "IsSystemReserved"],
        ["AuthorizationStrategy"] = ["Id", "TenantId", "AuthorizationStrategyName", "DisplayName"],
        ["ResourceClaim"] = ["Id", "TenantId", "ResourceName", "ClaimName"],
        ["DataStore"] = ["Id", "TenantId", "DataStoreType", "Name", "ConnectionString"],
        ["OpenIddictApplication"] = ["Id", "ClientId", "ClientSecret", "ProtocolMappers"],
        ["OpenIddictToken"] = ["Id", "ApplicationId", "ReferenceId", "ExpirationDate", "Payload"],
        ["Tenant"] = ["Id", "Name"],
        ["Profile"] = ["Id", "TenantId", "ProfileName"],
    };

    private static readonly ConstraintExpectation[] ExpectedRepresentativeConstraints =
    [
        new("PK_Vendor", "Vendor", "p", ["Id"], false),
        new("FK_Application_Vendor", "Application", "f", ["VendorId"], false),
        new(
            "UX_Application_VendorId_ApplicationName",
            "Application",
            "u",
            ["VendorId", "ApplicationName"],
            false
        ),
        new("UX_Vendor_TenantId_Company", "Vendor", "u", ["TenantId", "Company"], true),
        new("FK_Vendor_Tenant", "Vendor", "f", ["TenantId"], false),
        new("UX_ClaimSet_ClaimSetName", "ClaimSet", "u", ["ClaimSetName"], false),
        new(
            "UX_AuthorizationStrategy_AuthorizationStrategyName",
            "AuthorizationStrategy",
            "u",
            ["AuthorizationStrategyName"],
            false
        ),
        new("UX_ResourceClaim_ClaimName", "ResourceClaim", "u", ["ClaimName"], false),
        new("UX_Tenant_Name", "Tenant", "u", ["Name"], false),
        new("UX_Profile_TenantId_ProfileName", "Profile", "u", ["TenantId", "ProfileName"], true),
        new("FK_Profile_Tenant", "Profile", "f", ["TenantId"], false),
        new(
            "PK_OpenIddictApplicationScope",
            "OpenIddictApplicationScope",
            "p",
            ["ApplicationId", "ScopeId"],
            false
        ),
        new(
            "FK_OpenIddictApplicationScope_OpenIddictScope",
            "OpenIddictApplicationScope",
            "f",
            ["ScopeId"],
            false
        ),
        new("UX_OpenIddictApplication_ClientId", "OpenIddictApplication", "u", ["ClientId"], false),
        new(
            "UX_DataStoreDerivative_DataStoreId_DerivativeType",
            "DataStoreDerivative",
            "u",
            ["DataStoreId", "DerivativeType"],
            false
        ),
        new("CK_DataStoreDerivative_DerivativeType", "DataStoreDerivative", "c", ["DerivativeType"], false),
        new("UX_DataStore_TenantId_Name", "DataStore", "u", ["TenantId", "NameComparisonKey"], true),
        new("UX_ApiClient_ApplicationId_Name", "ApiClient", "u", ["ApplicationId", "Name"], false),
        new("UX_ApiClient_ClientId", "ApiClient", "u", ["ClientId"], false),
        new("UX_ApiClient_ClientUuid", "ApiClient", "u", ["ClientUuid"], false),
        new("UX_ApiClient_Id_ApplicationId", "ApiClient", "u", ["Id", "ApplicationId"], false),
        new(
            "PK_ApiClientEducationOrganization",
            "ApiClientEducationOrganization",
            "p",
            ["ApiClientId", "EducationOrganizationId"],
            false
        ),
        new(
            "FK_ApiClientEducationOrganization_ApplicationEducationOrg",
            "ApiClientEducationOrganization",
            "f",
            ["ApplicationId", "EducationOrganizationId"],
            false
        ),
        new(
            "FK_ApiClientEducationOrganization_ApiClient",
            "ApiClientEducationOrganization",
            "f",
            ["ApiClientId", "ApplicationId"],
            false
        ),
    ];

    private static readonly string[] ExpectedNonUniqueLookupIndexes =
    [
        "IX_Vendor_TenantId",
        "IX_ClaimSet_TenantId",
        "IX_AuthorizationStrategy_TenantId",
        "IX_ResourceClaim_TenantId",
        "IX_DataStore_TenantId",
        "IX_Profile_TenantId",
        "IX_OpenIddictToken_ApplicationId",
        "IX_OpenIddictToken_Subject",
        "IX_OpenIddictToken_ReferenceId",
        "IX_OpenIddictToken_ExpirationDate",
        "IX_ApiClientEducationOrganization_EducationOrganizationId",
    ];

    /// <summary>
    /// The only dmscs columns that may remain bigint after DMS-1337 narrowed the 11 spec-named
    /// resource identifiers to int. Asserted as an exact set, so both a regression of an in-scope
    /// column back to BIGINT and an unintended new BIGINT column fail the test.
    /// EducationOrganizationId is an Ed-Fi education organization id, not a CMS resource id, and the
    /// draft Management API v3 spec declares it int64. Tenant.Id has no Admin API counterpart and
    /// ClaimsHierarchy.Id is an internal concurrency token; both are out of scope, as are the
    /// TenantId foreign keys that reference Tenant.Id. Job.Id, Job.FencingToken, JobSchedule.Id, and
    /// JobSchedule.FencingToken (DMS-1437) are internal job-infrastructure identifiers with no Admin API
    /// counterpart, and Job.SourceScheduleId references JobSchedule.Id.
    /// EducationOrganizationSnapshot holds Ed-Fi education organization and parent ids, which are int64,
    /// and both snapshot tables hold internal generation counters with no Admin API counterpart.
    /// </summary>
    private static readonly (string TableName, string ColumnName)[] ExpectedBigintColumns =
    [
        ("ApiClientEducationOrganization", "EducationOrganizationId"),
        ("ApplicationEducationOrganization", "EducationOrganizationId"),
        ("AuthorizationStrategy", "TenantId"),
        ("ClaimSet", "TenantId"),
        ("ClaimsHierarchy", "Id"),
        ("DataStore", "TenantId"),
        ("DataStoreManage", "TenantId"),
        ("EducationOrganizationSnapshot", "EducationOrganizationId"),
        ("EducationOrganizationSnapshot", "Generation"),
        ("EducationOrganizationSnapshot", "ParentId"),
        ("EducationOrganizationSnapshot", "TenantId"),
        ("EducationOrganizationSnapshotTarget", "ActiveGeneration"),
        ("EducationOrganizationSnapshotTarget", "LastGeneration"),
        ("EducationOrganizationSnapshotTarget", "LeaseGeneration"),
        ("EducationOrganizationSnapshotTarget", "TenantId"),
        ("Job", "FencingToken"),
        ("Job", "Id"),
        ("Job", "SourceScheduleId"),
        ("Job", "TenantId"),
        ("JobSchedule", "FencingToken"),
        ("JobSchedule", "Id"),
        ("JobSchedule", "TenantId"),
        ("OwnershipToken", "TenantId"),
        ("Profile", "TenantId"),
        ("ResourceClaim", "TenantId"),
        ("Tenant", "Id"),
        ("Vendor", "TenantId"),
    ];

    /// <summary>
    /// The 10 persisted in-scope tables whose identity/primary-key column must report integer.
    /// Of the 11 spec-named resources only 10 are persisted: actions has no table, because
    /// ClaimSetRepository.GetActions() returns a hard-coded Action[] - see ExpectedTableNames,
    /// which contains no Action entry. Action.Id is already int and is covered by the model
    /// identifier contract test instead, since it reaches neither the database nor OpenAPI.
    /// </summary>
    private static readonly string[] InScopeIdentityTables =
    [
        "ApiClient",
        "Application",
        "AuthorizationStrategy",
        "ClaimSet",
        "DataStore",
        "DataStoreContext",
        "DataStoreDerivative",
        "Profile",
        "ResourceClaim",
        "Vendor",
    ];

    /// <summary>
    /// Indexes that earlier scripts created and a later upgrade removed. IX_DataStoreDerivative_DataStoreId
    /// is redundant with the backing index of UX_DataStoreDerivative_DataStoreId_DerivativeType, whose
    /// leading key is the same column, so the unique constraint serves the parent lookup and the
    /// child-side foreign-key maintenance on its own.
    /// </summary>
    private static readonly string[] RemovedRedundantIndexNames =
    [
        "idx_Company",
        "idx_ClaimSetName",
        "idx_vendor_applicationname",
        "idx_datastore_context_unique",
        "ix_profile_name",
        "IX_DataStoreDerivative_DataStoreId",
    ];

    /// <summary>
    /// The only unique indexes that are not constraint-backed. PostgreSQL cannot declare a partial
    /// unique constraint, so a uniqueness rule that applies to a subset of rows is a partial unique
    /// index; every other logical uniqueness rule is a UX_* constraint. JobSchedule (DMS-1437) keys
    /// tenant schedules on (TenantId, ScheduleType) and single-tenant schedules, whose TenantId is
    /// NULL and so would never collide in a plain unique index, on ScheduleType alone. Job keys a
    /// scheduled occurrence on (SourceScheduleId, ScheduledOccurrence) only when both are set, so
    /// manual jobs, which leave both NULL, never collide. DataStoreManage reserves names and targets
    /// only for non-deleted rows and enforces unique catalog links only when DataStoreId is set.
    /// </summary>
    private static readonly string[] ExpectedPartialUniqueIndexNames =
    [
        "UX_DataStoreManage_ActiveTarget",
        "UX_DataStoreManage_DataStoreId",
        "UX_DataStoreManage_TenantId_Name",
        "UX_Job_SourceScheduleId_ScheduledOccurrence",
        "UX_JobSchedule_SingleTenant_Type",
        "UX_JobSchedule_Tenant_Type",
    ];

    private string _databaseName = string.Empty;
    private string _databaseConnectionString = string.Empty;
    private NpgsqlDataSource? _dataSource;
    private int _dbUpDeployCount;
    private string[] _replayedDeployScriptNames = [];
    private string[] _tableNames = [];
    private ColumnShape[] _columns = [];
    private ConstraintShape[] _constraints = [];
    private IndexShape[] _indexes = [];

    [OneTimeSetUp]
    public async Task OneTimeSetup()
    {
        _databaseConnectionString = CreateIsolatedDatabaseConnectionString();

        DeploySuccessfully(_databaseConnectionString);
        _dbUpDeployCount++;

        _replayedDeployScriptNames = await ReplayEmbeddedDeployScriptsAsync(_databaseConnectionString);

        DeploySuccessfully(_databaseConnectionString);
        _dbUpDeployCount++;

        _dataSource = NpgsqlDataSource.Create(_databaseConnectionString);

        await using var connection = await _dataSource.OpenConnectionAsync();
        _tableNames = (await connection.QueryAsync<string>(TableNamesSql)).ToArray();
        _columns = (await connection.QueryAsync<ColumnShape>(ColumnsSql)).ToArray();
        _constraints = (await connection.QueryAsync<ConstraintShape>(ConstraintsSql)).ToArray();
        _indexes = (await connection.QueryAsync<IndexShape>(IndexesSql)).ToArray();
    }

    [OneTimeTearDown]
    public async Task OneTimeTeardown()
    {
        if (_dataSource is not null)
        {
            await _dataSource.DisposeAsync();
        }

        if (string.IsNullOrEmpty(_databaseName))
        {
            return;
        }

        await using var connection = new NpgsqlConnection(CreateMaintenanceConnectionString());
        await connection.OpenAsync();
        await connection.ExecuteAsync($"""DROP DATABASE IF EXISTS "{_databaseName}" WITH (FORCE);""");
    }

    [Test]
    public void It_should_run_the_install_path_and_replay_embedded_scripts_against_the_fresh_database()
    {
        _dbUpDeployCount.Should().Be(2);
        _replayedDeployScriptNames.Should().BeEquivalentTo(DeployScriptResourceNames());
    }

    [Test]
    public void It_should_create_only_quoted_PascalCase_dmscs_tables()
    {
        _tableNames.Should().BeEquivalentTo(ExpectedTableNames);

        foreach (string expectedTableName in ExpectedTableNames)
        {
            _tableNames.Should().Contain(expectedTableName);
            _tableNames.Should().NotContain(expectedTableName.ToLowerInvariant());
        }
    }

    [Test]
    public void It_should_create_representative_columns_with_quoted_PascalCase_names()
    {
        foreach ((string tableName, string[] expectedColumnNames) in ExpectedRepresentativeColumns)
        {
            string[] actualColumnNames = _columns
                .Where(column => column.TableName == tableName)
                .Select(column => column.ColumnName)
                .ToArray();

            actualColumnNames.Should().Contain(expectedColumnNames);
            actualColumnNames
                .Should()
                .NotContain(expectedColumnNames.Select(column => column.ToLowerInvariant()));
        }
    }

    [Test]
    public void It_should_declare_only_the_allowlisted_bigint_columns()
    {
        (string TableName, string ColumnName)[] actualBigintColumns = _columns
            .Where(column => column.DataType == "bigint")
            .Select(column => (column.TableName, column.ColumnName))
            .OrderBy(column => column.TableName, StringComparer.Ordinal)
            .ThenBy(column => column.ColumnName, StringComparer.Ordinal)
            .ToArray();

        actualBigintColumns
            .Should()
            .BeEquivalentTo(
                ExpectedBigintColumns,
                "the 11 spec-named resource identifiers are int32 and only education-organization, "
                    + "tenant and claims-hierarchy columns may remain bigint"
            );
    }

    [Test]
    public void It_should_declare_in_scope_identity_columns_as_integer()
    {
        foreach (string tableName in InScopeIdentityTables)
        {
            ColumnShape idColumn = _columns
                .Should()
                .ContainSingle(column => column.TableName == tableName && column.ColumnName == "Id")
                .Which;

            idColumn
                .DataType.Should()
                .Be("integer", $"{tableName}.Id is a spec-named resource identifier declared as int32");
        }
    }

    /// <summary>
    /// DMS-1430: the token cleanup sweep compares this column against a bound the repository binds
    /// as an instant. While it was declared timestamp without time zone, both the insert and the
    /// sweep converted through the PostgreSQL session time zone, and those conversions do not
    /// round-trip on a DST-observing server. Only the timestamptz declaration keeps the stored value
    /// and the sweep bound in agreement, so the declared type is asserted here rather than left to
    /// the DDL alone. CreationDate and RedemptionDate remain wall-clock columns: no predicate
    /// compares them and no production path reads them, so converting them is a possible follow-up
    /// rather than part of this fix.
    /// </summary>
    [Test]
    public void It_should_declare_the_OpenIddictToken_expiration_as_an_instant()
    {
        ColumnShape expirationColumn = _columns
            .Should()
            .ContainSingle(column =>
                column.TableName == "OpenIddictToken" && column.ColumnName == "ExpirationDate"
            )
            .Which;

        expirationColumn
            .DataType.Should()
            .Be(
                "timestamp with time zone",
                "the cleanup sweep must compare instants, not session-time-zone wall clocks"
            );
    }

    /// <summary>
    /// DMS-1639: the repository writes and reads this column as a UTC instant. Declared without a
    /// time zone, PostgreSQL would convert the bound instant through the session time zone, and two
    /// instants an hour apart at a daylight-saving fall-back would be stored as the same wall clock.
    /// </summary>
    [Test]
    public void It_should_declare_the_ApiClient_sync_pending_time_as_an_instant()
    {
        ColumnShape pendingColumn = _columns
            .Should()
            .ContainSingle(column =>
                column.TableName == "ApiClient" && column.ColumnName == "IdentityProviderSyncPendingSince"
            )
            .Which;

        pendingColumn
            .DataType.Should()
            .Be("timestamp with time zone", "the sync-pending time must round-trip in any session time zone");
    }

    [Test]
    public void It_should_use_DMS_style_constraint_names_for_representative_core_tenant_and_OpenIddict_tables()
    {
        _constraints.Should().OnlyContain(constraint => HasDmsStyleConstraintName(constraint));

        foreach (ConstraintExpectation expected in ExpectedRepresentativeConstraints)
        {
            ConstraintShape actual = _constraints
                .Should()
                .ContainSingle(constraint => constraint.Name == expected.Name)
                .Which;

            actual.TableName.Should().Be(expected.TableName);
            actual.ConstraintType.Should().Be(expected.ConstraintType);
            ColumnsFor(actual).Should().Equal(expected.Columns);
            actual.NullsNotDistinct.Should().Be(expected.NullsNotDistinct);
        }
    }

    [Test]
    public void It_should_model_global_logical_uniqueness_as_UX_constraints()
    {
        string[] globalUniqueNames =
        [
            "UX_ClaimSet_ClaimSetName",
            "UX_AuthorizationStrategy_AuthorizationStrategyName",
            "UX_ResourceClaim_ClaimName",
            "UX_Tenant_Name",
            "UX_OpenIddictApplication_ClientId",
            "UX_OpenIddictScope_Name",
            "UX_OpenIddictRole_Name",
            "UX_ApiClient_ClientId",
            "UX_ApiClient_ClientUuid",
        ];

        foreach (string constraintName in globalUniqueNames)
        {
            ConstraintShape actual = _constraints
                .Should()
                .ContainSingle(constraint => constraint.Name == constraintName)
                .Which;

            actual.ConstraintType.Should().Be("u");
            ColumnsFor(actual).Should().NotContain("TenantId");
            actual.NullsNotDistinct.Should().BeFalse();
        }
    }

    [Test]
    public void It_should_remove_the_global_vendor_and_profile_name_constraints_after_the_replay()
    {
        // Replaying 0001 and 0026 re-adds these, so their absence proves 0032 drops them on replay too.
        _constraints
            .Select(constraint => constraint.Name)
            .Should()
            .NotContain(["UX_Vendor_Company", "UX_Profile_ProfileName"]);
    }

    [Test]
    public void It_should_keep_lookup_indexes_non_unique_and_remove_redundant_unique_indexes()
    {
        string[] indexNames = _indexes.Select(index => index.Name).ToArray();

        indexNames.Should().NotContain(RemovedRedundantIndexNames);

        IndexShape[] uniqueIndexesWithoutConstraint = _indexes
            .Where(index => index.IsUnique && !index.IsConstraintBacked)
            .ToArray();

        uniqueIndexesWithoutConstraint
            .Select(index => index.Name)
            .Should()
            .BeEquivalentTo(
                ExpectedPartialUniqueIndexNames,
                "logical uniqueness should be represented by UX_* constraints, except where only a partial "
                    + "unique index can express it"
            );
        uniqueIndexesWithoutConstraint.Should().OnlyContain(index => index.IsPartial);

        foreach (string expectedIndexName in ExpectedNonUniqueLookupIndexes)
        {
            IndexShape actual = _indexes
                .Should()
                .ContainSingle(index => index.Name == expectedIndexName)
                .Which;

            actual.IsUnique.Should().BeFalse();
            actual.IsConstraintBacked.Should().BeFalse();
        }
    }

    private string CreateIsolatedDatabaseConnectionString()
    {
        NpgsqlConnectionStringBuilder builder = new(Configuration.DatabaseOptions.Value.DatabaseConnection)
        {
            Database = $"dms1244_shape_{Guid.NewGuid():N}",
            Pooling = false,
        };

        _databaseName = builder.Database!;
        return builder.ConnectionString;
    }

    private static string CreateMaintenanceConnectionString()
    {
        NpgsqlConnectionStringBuilder builder = new(Configuration.DatabaseOptions.Value.DatabaseConnection)
        {
            Database = "postgres",
            Pooling = false,
        };

        return builder.ConnectionString;
    }

    private static void DeploySuccessfully(string connectionString)
    {
        DatabaseDeployResult result = new Deploy.DatabaseDeploy().DeployDatabase(connectionString);

        if (result is DatabaseDeployResult.DatabaseDeployFailure failure)
        {
            Assert.Fail($"Database deploy failed: {failure.Error}");
        }

        result.Should().BeOfType<DatabaseDeployResult.DatabaseDeploySuccess>();
    }

    private static async Task<string[]> ReplayEmbeddedDeployScriptsAsync(string connectionString)
    {
        string[] scriptNames = DeployScriptResourceNames();

        await using NpgsqlConnection connection = new(connectionString);
        await connection.OpenAsync();

        foreach (string scriptName in scriptNames)
        {
            string script = scriptName.EndsWith(
                SurveyReaderMigrationPreparation.ScriptFileName,
                StringComparison.Ordinal
            )
                ? new Deploy.SurveyReaderMigration().ProvideScript(() => connection.CreateCommand())
                : await ReadDeployScriptAsync(scriptName);
            await connection.ExecuteAsync(script);
        }

        return scriptNames;
    }

    private static string[] DeployScriptResourceNames()
    {
        return typeof(Deploy.DatabaseDeploy)
            .Assembly.GetManifestResourceNames()
            .Where(name =>
                name.Contains(".Deploy.Scripts.", StringComparison.Ordinal) && name.EndsWith(".sql")
            )
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static async Task<string> ReadDeployScriptAsync(string scriptName)
    {
        Stream stream = typeof(Deploy.DatabaseDeploy).Assembly.GetManifestResourceStream(scriptName)
            ?? throw new InvalidOperationException($"Embedded deploy script not found: {scriptName}");

        using (stream)
        using (StreamReader reader = new(stream))
        {
            return await reader.ReadToEndAsync();
        }
    }

    private static bool HasDmsStyleConstraintName(ConstraintShape constraint)
    {
        return constraint.ConstraintType switch
        {
            "p" => constraint.Name.StartsWith("PK_", StringComparison.Ordinal),
            "f" => constraint.Name.StartsWith("FK_", StringComparison.Ordinal),
            "u" => constraint.Name.StartsWith("UX_", StringComparison.Ordinal),
            "c" => constraint.Name.StartsWith("CK_", StringComparison.Ordinal),
            _ => false,
        };
    }

    private static string[] ColumnsFor(ConstraintShape constraint)
    {
        return constraint
            .ColumnsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToArray();
    }

    private const string TableNamesSql = """
        SELECT table_name
        FROM information_schema.tables
        WHERE table_schema = 'dmscs'
          AND table_type = 'BASE TABLE'
        ORDER BY table_name;
        """;

    private const string ColumnsSql = """
        SELECT table_name AS TableName,
               column_name AS ColumnName,
               data_type AS DataType
        FROM information_schema.columns
        WHERE table_schema = 'dmscs'
        ORDER BY table_name, ordinal_position;
        """;

    private const string ConstraintsSql = """
        SELECT constraint_info.conname AS Name,
               table_info.relname AS TableName,
               constraint_info.contype::text AS ConstraintType,
               COALESCE(string_agg(attribute_info.attname, ',' ORDER BY key_columns.ordinality), '') AS ColumnsCsv,
               COALESCE(index_info.indnullsnotdistinct, false) AS NullsNotDistinct
        FROM pg_constraint constraint_info
        JOIN pg_class table_info
            ON table_info.oid = constraint_info.conrelid
        JOIN pg_namespace schema_info
            ON schema_info.oid = table_info.relnamespace
        LEFT JOIN LATERAL unnest(constraint_info.conkey) WITH ORDINALITY AS key_columns(attnum, ordinality)
            ON true
        LEFT JOIN pg_attribute attribute_info
            ON attribute_info.attrelid = table_info.oid
           AND attribute_info.attnum = key_columns.attnum
        LEFT JOIN pg_index index_info
            ON index_info.indexrelid = constraint_info.conindid
        WHERE schema_info.nspname = 'dmscs'
          AND constraint_info.contype IN ('p', 'f', 'u', 'c')
        GROUP BY constraint_info.oid,
                 constraint_info.conname,
                 table_info.relname,
                 constraint_info.contype,
                 index_info.indnullsnotdistinct
        ORDER BY table_info.relname, constraint_info.conname;
        """;

    private const string IndexesSql = """
        SELECT index_info.relname AS Name,
               index_catalog.indisunique AS IsUnique,
               constraint_info.oid IS NOT NULL AS IsConstraintBacked,
               index_catalog.indpred IS NOT NULL AS IsPartial
        FROM pg_index index_catalog
        JOIN pg_class index_info
            ON index_info.oid = index_catalog.indexrelid
        JOIN pg_class table_info
            ON table_info.oid = index_catalog.indrelid
        JOIN pg_namespace schema_info
            ON schema_info.oid = table_info.relnamespace
        LEFT JOIN pg_constraint constraint_info
            ON constraint_info.conindid = index_catalog.indexrelid
        WHERE schema_info.nspname = 'dmscs'
        ORDER BY table_info.relname, index_info.relname;
        """;

    private sealed record ConstraintExpectation(
        string Name,
        string TableName,
        string ConstraintType,
        string[] Columns,
        bool NullsNotDistinct
    );

    private sealed record ColumnShape(string TableName, string ColumnName, string DataType);

    private sealed record ConstraintShape(
        string Name,
        string TableName,
        string ConstraintType,
        string ColumnsCsv,
        bool NullsNotDistinct
    );

    private sealed record IndexShape(string Name, bool IsUnique, bool IsConstraintBacked, bool IsPartial);
}
