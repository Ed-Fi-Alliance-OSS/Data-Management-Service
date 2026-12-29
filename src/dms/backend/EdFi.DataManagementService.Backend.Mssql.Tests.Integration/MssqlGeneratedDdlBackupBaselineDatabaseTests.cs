// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Mssql.Tests.Integration;

internal sealed record MssqlGeneratedDdlBackupMutableCounts(
    long DocumentCount,
    long SchoolCount,
    long SchoolAddressCount
);

internal sealed record MssqlGeneratedDdlBackupDocumentState(long DocumentId, long ContentVersion);

[TestFixture]
[Category(MssqlCiShards.Shard4)]
public class Given_MssqlGeneratedDdlBackupBaselineFilePaths
{
    [Test]
    public void It_builds_a_backup_path_next_to_a_linux_container_data_file()
    {
        var backupPath = MssqlDatabaseFileMetadata.BuildBackupPath(
            databaseName: "dmsfp123",
            sourceDataFilePhysicalName: "/var/opt/mssql/data/dmsfp123.mdf"
        );

        backupPath.Should().Be("/var/opt/mssql/data/dmsfp123_baseline.bak");
    }

    [Test]
    public void It_builds_a_restore_path_next_to_a_windows_container_data_file()
    {
        MssqlDatabaseFileMetadata file = new(
            FileId: 1,
            LogicalName: "dmsfp123",
            Type: "D",
            PhysicalName: @"C:\SqlData\dmsfp123.mdf"
        );

        var restorePath = file.BuildRestorePath("dmsfp456");

        restorePath.Should().Be(@"C:\SqlData\dmsfp456_1_dmsfp123.mdf");
    }

    [Test]
    public void It_builds_distinct_restore_paths_for_the_same_logical_file_in_different_databases()
    {
        MssqlDatabaseFileMetadata file = new(
            FileId: 2,
            LogicalName: "dmsfp123_log",
            Type: "L",
            PhysicalName: "/var/opt/mssql/data/dmsfp123_log.ldf"
        );

        var firstRestorePath = file.BuildRestorePath("dmsfp111");
        var secondRestorePath = file.BuildRestorePath("dmsfp222");

        firstRestorePath.Should().Be("/var/opt/mssql/data/dmsfp111_2_dmsfp123_log.ldf");
        secondRestorePath.Should().Be("/var/opt/mssql/data/dmsfp222_2_dmsfp123_log.ldf");
    }
}

[TestFixture]
[Category("DatabaseIntegration")]
[Category("MssqlIntegration")]
[Category(MssqlCiShards.Shard4)]
public class Given_MssqlGeneratedDdlBackupBaselineDatabase
{
    private const string FixtureRelativePath =
        "src/dms/backend/EdFi.DataManagementService.Backend.Ddl.Tests.Unit/Fixtures/focused/stable-key-extension-child-collections";

    private MssqlGeneratedDdlFixture _fixture = null!;

    [SetUp]
    public void Setup()
    {
        if (!MssqlTestDatabaseHelper.IsConfigured())
        {
            Assert.Ignore(
                "SQL Server integration tests require a MssqlAdmin connection string in appsettings.Test.json"
            );
        }

        _fixture = MssqlGeneratedDdlFixtureLoader.LoadFromRepositoryRelativePath(FixtureRelativePath);
    }

    [Test]
    public async Task It_restores_isolated_databases_from_one_backup()
    {
        await using var baselineDatabase = await MssqlGeneratedDdlBackupBaselineDatabase.CreateAsync(
            CreateFixtureSignature("isolated-restores"),
            _fixture.GeneratedDdl
        );
        await using var firstLease = await baselineDatabase.AcquireRestoredDatabaseAsync();
        await using var secondLease = await baselineDatabase.AcquireRestoredDatabaseAsync();

        firstLease.Database.DatabaseName.Should().NotBe(secondLease.Database.DatabaseName);

        var firstDocumentState = await InsertSchoolDocumentAsync(
            firstLease.Database,
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            100
        );
        var firstCollectionItemId = await InsertSchoolAddressAsync(
            firstLease.Database,
            firstDocumentState.DocumentId,
            1,
            "Austin"
        );

        var secondMutableCountsBeforeInsert = await ReadMutableCountsAsync(secondLease.Database);
        var secondDocumentState = await InsertSchoolDocumentAsync(
            secondLease.Database,
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            100
        );
        var secondCollectionItemId = await InsertSchoolAddressAsync(
            secondLease.Database,
            secondDocumentState.DocumentId,
            1,
            "Austin"
        );

        secondMutableCountsBeforeInsert.Should().Be(new MssqlGeneratedDdlBackupMutableCounts(0, 0, 0));
        secondDocumentState.Should().Be(firstDocumentState);
        secondCollectionItemId.Should().Be(firstCollectionItemId);
    }

    [Test]
    public async Task It_drops_the_restored_database_when_the_lease_is_disposed()
    {
        await using var baselineDatabase = await MssqlGeneratedDdlBackupBaselineDatabase.CreateAsync(
            CreateFixtureSignature("drop-restored-database"),
            _fixture.GeneratedDdl
        );
        var lease = await baselineDatabase.AcquireRestoredDatabaseAsync();
        var databaseName = lease.Database.DatabaseName;

        (await DatabaseExistsAsync(databaseName)).Should().BeTrue();

        await lease.DisposeAsync();

        (await DatabaseExistsAsync(databaseName)).Should().BeFalse();
    }

    [Test]
    public async Task It_rejects_the_same_fixture_signature_with_different_generated_ddl()
    {
        var fixtureSignature = CreateFixtureSignature("hash-mismatch");
        await using var baselineDatabase = await MssqlGeneratedDdlBackupBaselineDatabase.CreateAsync(
            fixtureSignature,
            _fixture.GeneratedDdl
        );

        Func<Task> act = async () =>
            await MssqlGeneratedDdlBackupBaselineDatabase.CreateAsync(
                fixtureSignature,
                _fixture.GeneratedDdl + Environment.NewLine + "-- changed generated DDL hash"
            );

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Test]
    public async Task It_uses_unique_database_file_paths_for_concurrent_restored_leases()
    {
        await using var baselineDatabase = await MssqlGeneratedDdlBackupBaselineDatabase.CreateAsync(
            CreateFixtureSignature("concurrent-restore-file-paths"),
            _fixture.GeneratedDdl
        );
        MssqlGeneratedDdlBackupBaselineLease? firstLease = null;
        MssqlGeneratedDdlBackupBaselineLease? secondLease = null;

        try
        {
            MssqlGeneratedDdlBackupBaselineLease[] leases = await Task.WhenAll(
                baselineDatabase.AcquireRestoredDatabaseAsync(),
                baselineDatabase.AcquireRestoredDatabaseAsync()
            );
            firstLease = leases[0];
            secondLease = leases[1];

            IReadOnlyList<MssqlDatabaseFileMetadata> firstFiles =
                await MssqlGeneratedDdlBackupBaselineDatabase.ReadDatabaseFilesAsync(
                    firstLease.Database.DatabaseName
                );
            IReadOnlyList<MssqlDatabaseFileMetadata> secondFiles =
                await MssqlGeneratedDdlBackupBaselineDatabase.ReadDatabaseFilesAsync(
                    secondLease.Database.DatabaseName
                );

            firstFiles
                .Select(file => file.PhysicalName)
                .Should()
                .NotIntersectWith(secondFiles.Select(file => file.PhysicalName));
        }
        finally
        {
            if (secondLease is not null)
            {
                await secondLease.DisposeAsync();
            }

            if (firstLease is not null)
            {
                await firstLease.DisposeAsync();
            }
        }
    }

    [Test]
    public async Task It_keeps_two_backups_of_one_database_apart()
    {
        await using MssqlGeneratedDdlTestDatabase source =
            await MssqlGeneratedDdlTestDatabase.CreateProvisionedAsync(_fixture.GeneratedDdl);
        await using var first = await MssqlGeneratedDdlBackupBaselineDatabase.CloneSource.BackUpAsync(
            source.DatabaseName,
            300
        );
        await InsertSchoolDocumentAsync(source, Guid.Parse("11111111-1111-1111-1111-111111111111"), 100);
        await using var second = await MssqlGeneratedDdlBackupBaselineDatabase.CloneSource.BackUpAsync(
            source.DatabaseName,
            300
        );
        await using (MssqlGeneratedDdlTestDatabase later = await second.RestoreAsync())
        {
            (await ReadMutableCountsAsync(later)).SchoolCount.Should().Be(1);
        }

        Func<Task> disposeSecond = () => second.DisposeAsync().AsTask();
        await disposeSecond();
        await disposeSecond();

        Func<Task> restoreSecond = async () =>
        {
            await using MssqlGeneratedDdlTestDatabase unexpected = await second.RestoreAsync();
        };
        await restoreSecond.Should().ThrowAsync<SqlException>();
        await using MssqlGeneratedDdlTestDatabase earlier = await first.RestoreAsync();
        (await ReadMutableCountsAsync(earlier)).SchoolCount.Should().Be(0);
    }

    [Test]
    public async Task It_backs_up_no_database_of_another_run()
    {
        string foreignName = $"foreign{Guid.NewGuid():N}";
        Func<Task> backUp = async () =>
        {
            await using var unexpected =
                await MssqlGeneratedDdlBackupBaselineDatabase.CloneSource.BackUpAsync(foreignName, 300);
        };

        await backUp
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithMessage($"'{foreignName}' is not a database of this run.*");
    }

    private static async Task<MssqlGeneratedDdlBackupMutableCounts> ReadMutableCountsAsync(
        MssqlGeneratedDdlTestDatabase database
    )
    {
        return new(
            await ReadTableCountAsync(database, "[dms].[Document]"),
            await ReadTableCountAsync(database, "[edfi].[School]"),
            await ReadTableCountAsync(database, "[edfi].[SchoolAddress]")
        );
    }

    private static Task<long> ReadTableCountAsync(
        MssqlGeneratedDdlTestDatabase database,
        string qualifiedTableName
    )
    {
        return database.ExecuteScalarAsync<long>($"""SELECT COUNT(*) FROM {qualifiedTableName};""");
    }

    private static async Task<MssqlGeneratedDdlBackupDocumentState> InsertSchoolDocumentAsync(
        MssqlGeneratedDdlTestDatabase database,
        Guid documentUuid,
        int schoolId
    )
    {
        var resourceKeyId = await database.ExecuteScalarAsync<short>(
            """
            SELECT [ResourceKeyId]
            FROM [dms].[ResourceKey]
            WHERE [ProjectName] = @projectName
              AND [ResourceName] = @resourceName;
            """,
            new SqlParameter("@projectName", "Ed-Fi"),
            new SqlParameter("@resourceName", "School")
        );

        await database.ExecuteNonQueryAsync(
            """
            INSERT INTO [dms].[Document] ([DocumentUuid], [ResourceKeyId])
            VALUES (@documentUuid, @resourceKeyId);
            """,
            new SqlParameter("@documentUuid", documentUuid),
            new SqlParameter("@resourceKeyId", resourceKeyId)
        );

        var documentRows = await database.QueryRowsAsync(
            """
            SELECT [DocumentId], [ContentVersion]
            FROM [dms].[Document]
            WHERE [DocumentUuid] = @documentUuid;
            """,
            new SqlParameter("@documentUuid", documentUuid)
        );
        var documentRow = documentRows.Should().ContainSingle().Which;
        var documentState = new MssqlGeneratedDdlBackupDocumentState(
            Convert.ToInt64(documentRow["DocumentId"]),
            Convert.ToInt64(documentRow["ContentVersion"])
        );

        await database.ExecuteNonQueryAsync(
            """
            INSERT INTO [edfi].[School] ([DocumentId], [SchoolId])
            VALUES (@documentId, @schoolId);
            """,
            new SqlParameter("@documentId", documentState.DocumentId),
            new SqlParameter("@schoolId", schoolId)
        );

        return documentState;
    }

    private static async Task<long> InsertSchoolAddressAsync(
        MssqlGeneratedDdlTestDatabase database,
        long schoolDocumentId,
        int ordinal,
        string city
    )
    {
        await database.ExecuteNonQueryAsync(
            """
            INSERT INTO [edfi].[SchoolAddress] ([School_DocumentId], [Ordinal], [City])
            VALUES (@schoolDocumentId, @ordinal, @city);
            """,
            new SqlParameter("@schoolDocumentId", schoolDocumentId),
            new SqlParameter("@ordinal", ordinal),
            new SqlParameter("@city", city)
        );

        return await database.ExecuteScalarAsync<long>(
            """
            SELECT [CollectionItemId]
            FROM [edfi].[SchoolAddress]
            WHERE [School_DocumentId] = @schoolDocumentId
              AND [Ordinal] = @ordinal;
            """,
            new SqlParameter("@schoolDocumentId", schoolDocumentId),
            new SqlParameter("@ordinal", ordinal)
        );
    }

    private static string CreateFixtureSignature(string scenario)
    {
        return $"{FixtureRelativePath}#backup#{scenario}";
    }

    private static async Task<bool> DatabaseExistsAsync(string databaseName)
    {
        await using SqlConnection connection = new(Configuration.MssqlAdminConnectionString!);
        await connection.OpenAsync();
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT CASE
                WHEN EXISTS (
                    SELECT 1
                    FROM sys.databases
                    WHERE [name] = @databaseName
                )
                THEN CAST(1 AS bit)
                ELSE CAST(0 AS bit)
            END;
            """;
        command.Parameters.Add(new SqlParameter("@databaseName", databaseName));

        return (bool)(await command.ExecuteScalarAsync() ?? false);
    }
}

/// <summary>
/// An open transaction keeps the pages of the table it truncated allocated for as long as the test needs.
/// </summary>
[TestFixture(160)]
[TestFixture(170)]
[Category("DatabaseIntegration")]
[Category("MssqlIntegration")]
[Category(MssqlCiShards.Shard4)]
public class Given_MssqlBackupOfAReducedDatabase(int compatibilityLevel)
{
    private const int EmptiedPages = 10_000;

    private const string RetainedLayoutSql = """
        SELECT CAST(CHECKSUM_AGG(CHECKSUM(BINARY_CHECKSUM(*), BINARY_CHECKSUM(%%physloc%%))) AS bigint)
        FROM [dbo].[Retained];
        """;

    private MssqlGeneratedDdlTestDatabase _database = null!;

    [SetUp]
    public async Task Setup()
    {
        if (!MssqlTestDatabaseHelper.IsConfigured())
        {
            Assert.Ignore(
                "SQL Server integration tests require a MssqlAdmin connection string in appsettings.Test.json"
            );
        }

        _database = await MssqlGeneratedDdlTestDatabase.CreateEmptyAsync();
        await _database.ExecuteNonQueryAsync(
            $"""
            ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = {compatibilityLevel};
            CREATE TABLE [dbo].[Emptied] ([Id] int PRIMARY KEY, [Filler] char(8000) NOT NULL);
            CREATE TABLE [dbo].[Retained] ([Id] int PRIMARY KEY, [Filler] char(400) NOT NULL);
            INSERT INTO [dbo].[Emptied]
            SELECT TOP ({EmptiedPages}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), 'x'
            FROM sys.all_columns a CROSS JOIN sys.all_columns b;
            INSERT INTO [dbo].[Retained]
            SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), 'y'
            FROM sys.all_columns a CROSS JOIN sys.all_columns b;
            """
        );
    }

    [TearDown]
    public async Task TearDown()
    {
        if (_database is not null)
        {
            await _database.DisposeAsync();
        }
    }

    [Test]
    public async Task It_waits_until_the_emptied_pages_are_free()
    {
        long layout = await _database.ExecuteScalarAsync<long>(RetainedLayoutSql);
        await using SqlConnection connection = new(_database.ConnectionString);
        await connection.OpenAsync();
        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync())
        {
            await using SqlCommand truncate = new("TRUNCATE TABLE [dbo].[Emptied];", connection, transaction);
            await truncate.ExecuteNonQueryAsync();
            await using SqlCommand dropped = new(
                "SELECT COUNT(*) FROM sys.allocation_units WHERE type = 0;",
                connection,
                transaction
            );
            ((int)(await dropped.ExecuteScalarAsync())!).Should().BePositive();

            await using (
                var tooEarly = await MssqlGeneratedDdlBackupBaselineDatabase.CloneSource.BackUpAsync(
                    _database.DatabaseName,
                    300
                )
            )
            {
                (await tooEarly.ReadDataPagesAsync()).Should().BeGreaterThan(EmptiedPages);
            }

            int backups = await CountBackupsAsync();
            Func<Task> backUp = async () =>
            {
                (var unexpected, _) = await BackUpReducedAsync(TimeSpan.FromSeconds(2));
                await unexpected.DisposeAsync();
            };
            await backUp.Should().ThrowAsync<TimeoutException>().WithMessage("*were not free within*");
            (await CountBackupsAsync())
                .Should()
                .Be(backups, "nothing is backed up before the pages are free");
            await transaction.CommitAsync();
        }

        (var source, long dataPages) = await BackUpReducedAsync(TimeSpan.FromMinutes(2));
        await using (source)
        {
            dataPages.Should().BeLessThan(EmptiedPages / 4).And.Be(await source.ReadDataPagesAsync());
            await using MssqlGeneratedDdlTestDatabase copy = await source.RestoreAsync();
            (await copy.ExecuteScalarAsync<long>(RetainedLayoutSql)).Should().Be(layout);
            (await copy.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM [dbo].[Emptied];")).Should().Be(0);
        }
    }

    [TestCase(0)]
    [TestCase(-1)] // Infinite for a cancellation.
    public async Task It_backs_up_nothing_without_time_to_wait(int milliseconds)
    {
        // Nothing was emptied, so the pages are as free as they will ever be.
        Func<Task> backUp = async () =>
        {
            (var unexpected, _) = await BackUpReducedAsync(TimeSpan.FromMilliseconds(milliseconds));
            await unexpected.DisposeAsync();
        };

        await backUp.Should().ThrowAsync<TimeoutException>();
        (await CountBackupsAsync()).Should().Be(0);
    }

    [Test]
    public async Task It_refuses_a_database_of_another_run_before_asking_the_server()
    {
        // The server would answer with a SqlException, because there is no such database.
        string foreignName = $"foreign{Guid.NewGuid():N}";
        Func<Task> backUp = async () =>
        {
            (var unexpected, _) =
                await MssqlGeneratedDdlBackupBaselineDatabase.CloneSource.BackUpReducedAsync(
                    foreignName,
                    300,
                    TimeSpan.FromMinutes(2)
                );
            await unexpected.DisposeAsync();
        };

        await backUp
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithMessage($"'{foreignName}' is not a database of this run.*");
    }

    private Task<(
        MssqlGeneratedDdlBackupBaselineDatabase.CloneSource Source,
        long DataPages
    )> BackUpReducedAsync(TimeSpan settleTimeout) =>
        MssqlGeneratedDdlBackupBaselineDatabase.CloneSource.BackUpReducedAsync(
            _database.DatabaseName,
            300,
            settleTimeout
        );

    private Task<int> CountBackupsAsync() =>
        _database.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM msdb.dbo.backupset WHERE database_name = DB_NAME();"
        );
}
