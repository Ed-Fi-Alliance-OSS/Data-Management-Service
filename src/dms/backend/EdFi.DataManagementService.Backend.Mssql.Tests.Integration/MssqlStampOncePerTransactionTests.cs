// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Xml.Linq;
using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Mssql.Tests.Integration;

/// <summary>
/// SQL Server counterpart of
/// <c>Given_A_Provisioned_Postgresql_Database_With_A_Transaction_Scoped_Stamp_Marker</c>: the consecutive
/// statements of one transaction that touch one document stamp it once (DMS-1723), with SQL issued
/// directly against the tables of the focused stable-key fixture. Every stored column of the fixture's
/// roots is an identity column, so each root update here is a key change.
/// </summary>
[TestFixture]
[Category("DatabaseIntegration")]
[Category("MssqlIntegration")]
[Category(MssqlCiShards.Shard4)]
public class Given_A_Provisioned_Mssql_Database_With_A_Transaction_Scoped_Stamp_Marker
{
    private const string FixtureRelativePath =
        "src/dms/backend/EdFi.DataManagementService.Backend.Ddl.Tests.Unit/Fixtures/focused/stable-key-extension-child-collections";

    private MssqlGeneratedDdlTestDatabase _database = null!;

    // Built from the same DDL, for the transaction that changes two DMS databases.
    private MssqlGeneratedDdlTestDatabase _otherDatabase = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        if (!MssqlTestDatabaseHelper.IsConfigured())
        {
            Assert.Ignore(
                "SQL Server integration tests require a MssqlAdmin connection string in appsettings.Test.json"
            );
        }

        var fixture = MssqlGeneratedDdlFixtureLoader.LoadFromRepositoryRelativePath(
            FixtureRelativePath,
            strict: true
        );
        _database = await MssqlGeneratedDdlTestDatabase.CreateProvisionedAsync(fixture.GeneratedDdl);
        _otherDatabase = await MssqlGeneratedDdlTestDatabase.CreateProvisionedAsync(fixture.GeneratedDdl);
    }

    [SetUp]
    public async Task Setup()
    {
        foreach (var database in new[] { _database, _otherDatabase })
        {
            await database.ResetAsync();
            await database.ExecuteNonQueryAsync(
                "UPDATE [dms].[DocumentCacheState] SET [ProjectionLifecycleState] = 'Tracking';"
            );
        }
    }

    [OneTimeTearDown]
    public async Task TearDown()
    {
        if (_database is not null)
        {
            await _database.DisposeAsync();
        }

        if (_otherDatabase is not null)
        {
            await _otherDatabase.DisposeAsync();
        }
    }

    [Test]
    public async Task It_allocates_one_version_for_a_transaction_that_creates_a_document_with_all_its_rows()
    {
        // A sequence that was never read reports its start value as current, so use it once first.
        await SeedSchoolAsync(_database, schoolId: 699, addressCount: 0);
        var allocatedBefore = await ReadAllocatedVersionAsync(_database);
        long documentId;

        await using (var connection = await OpenDedicatedConnectionAsync(_database))
        {
            await ExecuteAsync(connection, "BEGIN TRANSACTION;");
            documentId = await InsertDocumentAsync(connection, "Ed-Fi", "School");
            await InsertSchoolAsync(connection, documentId, 700);
            var firstAddress = await InsertSchoolAddressAsync(connection, documentId, 1, "City-1");
            await InsertSchoolAddressAsync(connection, documentId, 2, "City-2");
            await InsertSchoolAddressPeriodAsync(connection, firstAddress, documentId, 1, "Period-1");
            await InsertSchoolExtensionAsync(connection, documentId, "Campus-700");
            await InsertSchoolExtensionAddressAsync(connection, firstAddress, documentId, "Zone-1");
            await ExecuteAsync(connection, "COMMIT;");
        }

        (await ReadAllocatedVersionAsync(_database) - allocatedBefore)
            .Should()
            .Be(1L, "the document row allocates the only version; every later insert finds the marker");

        var stamps = await ReadStampsAsync(_database, documentId);
        stamps.OwnerVersion.Should().Be(stamps.DocumentVersion);
        stamps.OwnerCreatedAt.Should().Be(stamps.OwnerLastModifiedAt);
        (await ReadRequiredProjectionVersionAsync(documentId)).Should().Be(stamps.DocumentVersion);
    }

    [Test]
    public async Task It_allocates_one_version_for_a_transaction_that_changes_every_non_root_table_of_a_document()
    {
        var documentId = await SeedSchoolAsync(_database, schoolId: 710, addressCount: 3);
        var before = await ReadStampsAsync(_database, documentId);
        await _database.WaitForUtcClockToAdvanceAsync();
        var allocatedBefore = await ReadAllocatedVersionAsync(_database);

        await using (var connection = await OpenDedicatedConnectionAsync(_database))
        {
            await ExecuteAsync(connection, "BEGIN TRANSACTION;");

            foreach (
                var statement in new[]
                {
                    "UPDATE [edfi].[SchoolAddress] SET [City] = [City] + N'-x' WHERE [School_DocumentId] = @documentId AND [Ordinal] = 1;",
                    "UPDATE [edfi].[SchoolAddressPeriod] SET [PeriodName] = [PeriodName] + N'-x' WHERE [School_DocumentId] = @documentId;",
                    "UPDATE [sample].[SchoolExtension] SET [CampusCode] = [CampusCode] + N'-x' WHERE [DocumentId] = @documentId;",
                    "UPDATE [sample].[SchoolExtensionAddress] SET [Zone] = [Zone] + N'-x' WHERE [School_DocumentId] = @documentId;",
                    "INSERT INTO [edfi].[SchoolAddress] ([Ordinal], [School_DocumentId], [City]) VALUES (9, @documentId, N'City-new');",
                    "DELETE FROM [edfi].[SchoolAddress] WHERE [School_DocumentId] = @documentId AND [Ordinal] = 9;",
                }
            )
            {
                await ExecuteAsync(connection, statement, new SqlParameter("@documentId", documentId));
            }

            await ExecuteAsync(connection, "COMMIT;");
        }

        (await ReadAllocatedVersionAsync(_database) - allocatedBefore).Should().Be(1L);

        var after = await ReadStampsAsync(_database, documentId);
        after.DocumentVersion.Should().BeGreaterThan(before.DocumentVersion);
        after.OwnerVersion.Should().Be(after.DocumentVersion);
        after.OwnerLastModifiedAt.Should().BeAfter(before.OwnerLastModifiedAt);
        after.OwnerCreatedAt.Should().Be(before.OwnerCreatedAt);
        (await ReadRequiredProjectionVersionAsync(documentId)).Should().Be(after.DocumentVersion);
    }

    [Test]
    public async Task It_stamps_again_in_the_next_transaction_on_the_same_connection()
    {
        var documentId = await SeedSchoolAsync(_database, schoolId: 720, addressCount: 1);
        var allocatedBefore = await ReadAllocatedVersionAsync(_database);

        await using var connection = await OpenDedicatedConnectionAsync(_database);

        await ExecuteAsync(connection, "BEGIN TRANSACTION;");
        await ChangeAddressCityAsync(connection, documentId, "first");
        await ExecuteAsync(connection, "COMMIT;");

        var afterFirst = await ReadStampsAsync(_database, documentId);

        await ExecuteAsync(connection, "BEGIN TRANSACTION;");
        await ChangeAddressCityAsync(connection, documentId, "second");
        await ExecuteAsync(connection, "COMMIT;");

        var afterSecond = await ReadStampsAsync(_database, documentId);

        (await ReadAllocatedVersionAsync(_database) - allocatedBefore).Should().Be(2L);
        afterSecond.DocumentVersion.Should().BeGreaterThan(afterFirst.DocumentVersion);
        afterSecond.OwnerVersion.Should().Be(afterSecond.DocumentVersion);
    }

    [Test]
    public async Task It_records_the_version_of_a_key_change_as_the_marker()
    {
        var documentId = await SeedSchoolAsync(_database, schoolId: 730, addressCount: 1);
        var allocatedBefore = await ReadAllocatedVersionAsync(_database);

        await using (var connection = await OpenDedicatedConnectionAsync(_database))
        {
            await ExecuteAsync(connection, "BEGIN TRANSACTION;");
            await ChangeSchoolIdAsync(connection, documentId, 1730);
            await ChangeAddressCityAsync(connection, documentId, "after-key-change");
            await ExecuteAsync(connection, "COMMIT;");
        }

        (await ReadAllocatedVersionAsync(_database) - allocatedBefore).Should().Be(1L);

        var after = await ReadStampsAsync(_database, documentId);
        after.OwnerVersion.Should().Be(after.DocumentVersion);
        (await ReadTrackedChangeVersionsAsync(documentId)).Should().Equal(after.DocumentVersion);
    }

    [Test]
    public async Task It_allocates_a_fresh_version_for_a_key_change_after_the_document_was_stamped()
    {
        var documentId = await SeedSchoolAsync(_database, schoolId: 740, addressCount: 1);
        var allocatedBefore = await ReadAllocatedVersionAsync(_database);
        long versionOfFirstStamp;

        await using (var connection = await OpenDedicatedConnectionAsync(_database))
        {
            await ExecuteAsync(connection, "BEGIN TRANSACTION;");
            await ChangeAddressCityAsync(connection, documentId, "before-key-change");
            versionOfFirstStamp = await ReadDocumentVersionAsync(connection, documentId);
            await ChangeSchoolIdAsync(connection, documentId, 1740);
            await ChangeAddressCityAsync(connection, documentId, "after-key-change");
            await ExecuteAsync(connection, "COMMIT;");
        }

        // A tracked-change row is keyed by its version alone, so the key change takes a version of its
        // own. The collection change after it finds the marker the key change recorded.
        (await ReadAllocatedVersionAsync(_database) - allocatedBefore).Should().Be(2L);

        var after = await ReadStampsAsync(_database, documentId);
        after.DocumentVersion.Should().BeGreaterThan(versionOfFirstStamp);
        after.OwnerVersion.Should().Be(after.DocumentVersion);
        (await ReadTrackedChangeVersionsAsync(documentId)).Should().Equal(after.DocumentVersion);
    }

    [Test]
    public async Task It_allocates_a_fresh_version_for_a_root_delete_after_the_document_was_stamped()
    {
        var documentId = await SeedSchoolAsync(_database, schoolId: 750, addressCount: 2);
        var allocatedBefore = await ReadAllocatedVersionAsync(_database);
        long versionOfFirstStamp;

        await using (var connection = await OpenDedicatedConnectionAsync(_database))
        {
            await ExecuteAsync(connection, "BEGIN TRANSACTION;");
            await ChangeAddressCityAsync(connection, documentId, "before-delete");
            versionOfFirstStamp = await ReadDocumentVersionAsync(connection, documentId);
            await ExecuteAsync(
                connection,
                "DELETE FROM [edfi].[School] WHERE [DocumentId] = @documentId;",
                new SqlParameter("@documentId", documentId)
            );
            await ExecuteAsync(connection, "COMMIT;");
        }

        // The tombstone takes its own version, and the collection rows the delete cascades to do not
        // move the document past it.
        (await ReadAllocatedVersionAsync(_database) - allocatedBefore).Should().Be(2L);

        var tombstoneVersions = await ReadTrackedChangeVersionsAsync(documentId);
        tombstoneVersions.Should().ContainSingle().Which.Should().BeGreaterThan(versionOfFirstStamp);
        (
            await _database.ExecuteScalarAsync<long>(
                "SELECT [ContentVersion] FROM [dms].[Document] WHERE [DocumentId] = @documentId;",
                new SqlParameter("@documentId", documentId)
            )
        )
            .Should()
            .Be(tombstoneVersions.Single());
    }

    [Test]
    public async Task It_stamps_again_after_a_rollback_to_a_savepoint_that_held_the_stamp()
    {
        // Session context is not rolled back with the savepoint, so the marker still names the version
        // that was rolled back. The version check against dms.Document is what rejects it.
        var documentId = await SeedSchoolAsync(_database, schoolId: 760, addressCount: 1);
        var before = await ReadStampsAsync(_database, documentId);
        var allocatedBefore = await ReadAllocatedVersionAsync(_database);

        await using (var connection = await OpenDedicatedConnectionAsync(_database))
        {
            await ExecuteAsync(connection, "BEGIN TRANSACTION;");
            await ExecuteAsync(connection, "SAVE TRANSACTION before_stamp;");
            await ChangeAddressCityAsync(connection, documentId, "rolled-back");
            await ExecuteAsync(connection, "ROLLBACK TRANSACTION before_stamp;");

            (await ReadDocumentVersionAsync(connection, documentId)).Should().Be(before.DocumentVersion);

            await ChangeAddressCityAsync(connection, documentId, "kept");
            await ChangeAddressCityAsync(connection, documentId, "kept-again");
            await ExecuteAsync(connection, "COMMIT;");
        }

        // One version for the stamp that was rolled back, one for the stamp after it, none for the
        // statement that then finds the new marker.
        (await ReadAllocatedVersionAsync(_database) - allocatedBefore).Should().Be(2L);

        var after = await ReadStampsAsync(_database, documentId);
        after.DocumentVersion.Should().BeGreaterThan(before.DocumentVersion);
        after.OwnerVersion.Should().Be(after.DocumentVersion);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task It_stamps_the_next_update_after_a_root_update_was_rolled_back_to_a_savepoint(
        bool nextUpdateChangesTheRoot
    )
    {
        var documentId = await SeedSchoolAsync(_database, schoolId: 765, addressCount: 1);
        var before = await ReadStampsAsync(_database, documentId);
        var allocatedBefore = await ReadAllocatedVersionAsync(_database);
        long rolledBackVersion;

        await using (var connection = await OpenDedicatedConnectionAsync(_database))
        {
            await ExecuteAsync(connection, "BEGIN TRANSACTION;");
            await ExecuteAsync(connection, "SAVE TRANSACTION before_stamp;");
            await ChangeSchoolIdAsync(connection, documentId, 1765);
            rolledBackVersion = await ReadDocumentVersionAsync(connection, documentId);
            rolledBackVersion.Should().BeGreaterThan(before.DocumentVersion);
            await ExecuteAsync(connection, "ROLLBACK TRANSACTION before_stamp;");
            (await ReadDocumentVersionAsync(connection, documentId)).Should().Be(before.DocumentVersion);

            if (nextUpdateChangesTheRoot)
            {
                await ChangeSchoolIdAsync(connection, documentId, 2765);
            }
            else
            {
                await ChangeAddressCityAsync(connection, documentId, "kept");
            }
            await ExecuteAsync(connection, "COMMIT;");
        }

        (await ReadAllocatedVersionAsync(_database) - allocatedBefore).Should().Be(2L);

        var after = await ReadStampsAsync(_database, documentId);
        after.DocumentVersion.Should().BeGreaterThan(rolledBackVersion);
        after.OwnerVersion.Should().Be(after.DocumentVersion);
        (await ReadRequiredProjectionVersionAsync(documentId)).Should().Be(after.DocumentVersion);

        // The key-change row of the first update went with the savepoint.
        long[] keyChangeVersions = nextUpdateChangesTheRoot ? [after.DocumentVersion] : [];
        (await ReadTrackedChangeVersionsAsync(documentId)).Should().Equal(keyChangeVersions);
    }

    [Test]
    public async Task It_stamps_each_time_a_transaction_returns_to_a_document_after_another()
    {
        var firstDocumentId = await SeedSchoolAsync(_database, schoolId: 770, addressCount: 1);
        var secondDocumentId = await SeedSchoolAsync(_database, schoolId: 771, addressCount: 1);
        var allocatedBefore = await ReadAllocatedVersionAsync(_database);

        await using (var connection = await OpenDedicatedConnectionAsync(_database))
        {
            await ExecuteAsync(connection, "BEGIN TRANSACTION;");
            await ChangeAddressCityAsync(connection, firstDocumentId, "a-1");
            await ChangeAddressCityAsync(connection, secondDocumentId, "b-1");
            await ChangeAddressCityAsync(connection, firstDocumentId, "a-2");
            await ExecuteAsync(connection, "COMMIT;");
        }

        // The marker holds one document.
        (await ReadAllocatedVersionAsync(_database) - allocatedBefore).Should().Be(3L);

        foreach (var documentId in new[] { firstDocumentId, secondDocumentId })
        {
            var stamps = await ReadStampsAsync(_database, documentId);
            stamps.OwnerVersion.Should().Be(stamps.DocumentVersion);
        }
    }

    [Test]
    public async Task It_records_no_marker_for_a_collection_statement_over_several_documents()
    {
        var firstDocumentId = await SeedSchoolAsync(_database, schoolId: 780, addressCount: 1);
        var secondDocumentId = await SeedSchoolAsync(_database, schoolId: 781, addressCount: 1);

        // A marker left for either document would hide that document's next change, so each of them is
        // the first to change after the statement, in a transaction of its own.
        foreach (var followUpDocumentId in new[] { firstDocumentId, secondDocumentId })
        {
            await using var connection = await OpenDedicatedConnectionAsync(_database);
            await ExecuteAsync(connection, "BEGIN TRANSACTION;");
            var allocatedBefore = await ReadAllocatedVersionAsync(connection);

            await ExecuteAsync(
                connection,
                "UPDATE [edfi].[SchoolAddress] SET [City] = [City] + N'-both' WHERE [School_DocumentId] IN (@first, @second);",
                new SqlParameter("@first", firstDocumentId),
                new SqlParameter("@second", secondDocumentId)
            );
            (await ReadAllocatedVersionAsync(connection) - allocatedBefore)
                .Should()
                .Be(2L, "the statement stamps each of its two documents once");

            await ChangeAddressCityAsync(connection, followUpDocumentId, "a-1");
            await ChangeAddressCityAsync(connection, followUpDocumentId, "a-2");
            (await ReadAllocatedVersionAsync(connection) - allocatedBefore)
                .Should()
                .Be(3L, "the first change after the statement is stamped, and the second finds its marker");
            (await CountSchoolsWhoseVersionDiffersAsync(connection)).Should().Be(0L);

            await ExecuteAsync(connection, "ROLLBACK;");
        }
    }

    [Test]
    public async Task It_stamps_only_the_documents_whose_collection_rows_a_statement_changes()
    {
        var firstDocumentId = await SeedSchoolAsync(_database, schoolId: 782, addressCount: 2);
        var secondDocumentId = await SeedSchoolAsync(_database, schoolId: 783, addressCount: 1);
        await using var connection = await OpenDedicatedConnectionAsync(_database);
        var movedRow = await InsertSchoolAddressAsync(connection, firstDocumentId, 9, "City-moved");

        // Each statement runs in a transaction of its own and updates rows of both documents. The trigger has
        // a path for no changed document, for one, and for several.
        (await ReadStampedDocumentsAsync("[City] = [City]")).Should().BeEmpty();
        (
            await ReadStampedDocumentsAsync(
                "[City] = CASE WHEN [School_DocumentId] = @first THEN [City] + N'-x' ELSE [City] END"
            )
        )
            .Should()
            .Equal(firstDocumentId);
        (
            await ReadStampedDocumentsAsync(
                "[City] = CASE WHEN [School_DocumentId] = @second THEN [City] + N'-x' ELSE [City] END"
            )
        )
            .Should()
            .Equal(secondDocumentId);
        (await ReadStampedDocumentsAsync("[City] = [City] + N'-x'"))
            .Should()
            .Equal(firstDocumentId, secondDocumentId);

        // A row that goes to another document changes both.
        (
            await ReadStampedDocumentsAsync(
                "[School_DocumentId] = CASE WHEN [CollectionItemId] = @moved THEN @second ELSE [School_DocumentId] END"
            )
        )
            .Should()
            .Equal(firstDocumentId, secondDocumentId);

        async Task<IReadOnlyList<long>> ReadStampedDocumentsAsync(string assignment)
        {
            await ExecuteAsync(connection, "BEGIN TRANSACTION;");
            var firstBefore = await ReadDocumentVersionAsync(connection, firstDocumentId);
            var secondBefore = await ReadDocumentVersionAsync(connection, secondDocumentId);
            var allocatedBefore = await ReadAllocatedVersionAsync(connection);

            await ExecuteAsync(
                connection,
                $"UPDATE [edfi].[SchoolAddress] SET {assignment} WHERE [School_DocumentId] IN (@first, @second);",
                new SqlParameter("@first", firstDocumentId),
                new SqlParameter("@second", secondDocumentId),
                new SqlParameter("@moved", movedRow)
            );

            List<long> stamped = [];
            if (await ReadDocumentVersionAsync(connection, firstDocumentId) != firstBefore)
            {
                stamped.Add(firstDocumentId);
            }
            if (await ReadDocumentVersionAsync(connection, secondDocumentId) != secondBefore)
            {
                stamped.Add(secondDocumentId);
            }
            (await ReadAllocatedVersionAsync(connection) - allocatedBefore).Should().Be(stamped.Count);
            (await CountSchoolsWhoseVersionDiffersAsync(connection)).Should().Be(0L);

            await ExecuteAsync(connection, "ROLLBACK;");
            return stamped;
        }
    }

    [Test]
    public async Task It_records_no_marker_for_a_statement_over_several_roots()
    {
        // The trigger fires once for the statement and stamps both roots as a set, which records no
        // marker. A later change of either root is therefore stamped again. A marker left for one of
        // them would hide that root's next change, so each is the first to change after the statement,
        // in a transaction of its own.
        var firstDocumentId = await SeedSchoolAsync(_database, schoolId: 790, addressCount: 1);
        var secondDocumentId = await SeedSchoolAsync(_database, schoolId: 791, addressCount: 1);

        foreach (var followUpDocumentId in new[] { firstDocumentId, secondDocumentId })
        {
            await using var connection = await OpenDedicatedConnectionAsync(_database);
            await ExecuteAsync(connection, "BEGIN TRANSACTION;");

            var allocatedBefore = await ReadAllocatedVersionAsync(connection);
            await ExecuteAsync(
                connection,
                "UPDATE [edfi].[School] SET [SchoolId] = [SchoolId] + 1000 WHERE [DocumentId] IN (@first, @second);",
                new SqlParameter("@first", firstDocumentId),
                new SqlParameter("@second", secondDocumentId)
            );
            var allocatedAfterStatement = await ReadAllocatedVersionAsync(connection);
            (allocatedAfterStatement - allocatedBefore).Should().Be(2L);

            await ChangeAddressCityAsync(connection, followUpDocumentId, "follow-up");
            (await ReadAllocatedVersionAsync(connection) - allocatedAfterStatement).Should().Be(1L);
            (await CountSchoolsWhoseVersionDiffersAsync(connection)).Should().Be(0L);

            await ExecuteAsync(connection, "ROLLBACK;");
        }
    }

    [Test]
    public async Task It_gives_each_root_that_one_statement_changes_a_version_of_its_own()
    {
        var changed = await SeedSchoolsAsync(firstSchoolId: 910, count: 3);
        var untouchedValue = await SeedSchoolAsync(_database, schoolId: 913, addressCount: 1);
        var notUpdated = await SeedSchoolAsync(_database, schoolId: 914, addressCount: 1);
        long[] seeded = [.. changed, untouchedValue, notUpdated];
        Dictionary<long, Stamps> before = [];
        foreach (var documentId in seeded)
        {
            before[documentId] = await ReadStampsAsync(_database, documentId);
        }
        await _database.WaitForUtcClockToAdvanceAsync();
        var allocatedBefore = await ReadAllocatedVersionAsync(_database);

        // The statement updates four rows and changes the stored value of three of them.
        var updatedRows = await _database.ExecuteNonQueryAsync(
            $"""
            UPDATE [edfi].[School]
            SET [SchoolId] = CASE WHEN [DocumentId] = @untouchedValue THEN [SchoolId] ELSE [SchoolId] + 1000 END
            WHERE [DocumentId] IN ({string.Join(", ", changed)}, @untouchedValue);
            """,
            new SqlParameter("@untouchedValue", untouchedValue)
        );

        updatedRows.Should().Be(4);
        (await ReadAllocatedVersionAsync(_database) - allocatedBefore).Should().Be(3L);

        List<long> versions = [];
        foreach (var documentId in changed)
        {
            var after = await ReadStampsAsync(_database, documentId);
            after.DocumentVersion.Should().BeGreaterThan(allocatedBefore);
            after.OwnerVersion.Should().Be(after.DocumentVersion);
            after.OwnerLastModifiedAt.Should().BeAfter(before[documentId].OwnerLastModifiedAt);
            after.OwnerCreatedAt.Should().Be(before[documentId].OwnerCreatedAt);
            (await ReadRequiredProjectionVersionAsync(documentId)).Should().Be(after.DocumentVersion);
            versions.Add(after.DocumentVersion);
        }
        versions.Should().OnlyHaveUniqueItems();

        foreach (var documentId in new[] { untouchedValue, notUpdated })
        {
            (await ReadStampsAsync(_database, documentId)).Should().Be(before[documentId]);
        }
    }

    [Test]
    public async Task It_writes_one_key_change_row_for_each_root_that_one_statement_changes()
    {
        var changed = await SeedSchoolsAsync(firstSchoolId: 920, count: 3);
        var untouchedValue = await SeedSchoolAsync(_database, schoolId: 923, addressCount: 1);

        await _database.ExecuteNonQueryAsync(
            $"""
            UPDATE [edfi].[School]
            SET [SchoolId] = CASE WHEN [DocumentId] = @untouchedValue THEN [SchoolId] ELSE [SchoolId] + 1000 END
            WHERE [DocumentId] IN ({string.Join(", ", changed)}, @untouchedValue);
            """,
            new SqlParameter("@untouchedValue", untouchedValue)
        );

        var documents = await ReadDocumentsAsync(changed);
        documents.Select(document => document.Version).Should().OnlyHaveUniqueItems();
        (await ReadTrackedSchoolsAsync([.. changed, untouchedValue]))
            .Should()
            .Equal(
                documents.Select(
                    (document, index) =>
                        new TrackedSchool(
                            document.DocumentId,
                            document.Uuid,
                            920 + index,
                            1920 + index,
                            document.Version
                        )
                )
            );
    }

    [TestCase(1)]
    [TestCase(3)]
    public async Task It_writes_one_tombstone_for_each_root_that_one_statement_deletes(int count)
    {
        var deleted = await SeedSchoolsAsync(firstSchoolId: 930, count);
        var kept = await SeedSchoolAsync(_database, schoolId: 939, addressCount: 1);
        var keptBefore = await ReadStampsAsync(_database, kept);
        var allocatedBefore = await ReadAllocatedVersionAsync(_database);

        var deletedRows = await _database.ExecuteNonQueryAsync(
            $"DELETE FROM [edfi].[School] WHERE [DocumentId] IN ({string.Join(", ", deleted)});"
        );

        deletedRows.Should().Be(count);
        (await ReadAllocatedVersionAsync(_database) - allocatedBefore)
            .Should()
            .Be(count, "the rows the delete cascades to allocate nothing");

        var documents = await ReadDocumentsAsync(deleted);
        documents
            .Select(document => document.Version)
            .Should()
            .OnlyHaveUniqueItems()
            .And.OnlyContain(version => version > allocatedBefore);
        (await ReadTrackedSchoolsAsync([.. deleted, kept]))
            .Should()
            .Equal(
                documents.Select(
                    (document, index) =>
                        new TrackedSchool(
                            document.DocumentId,
                            document.Uuid,
                            930 + index,
                            null,
                            document.Version
                        )
                )
            );
        (await ReadStampsAsync(_database, kept)).Should().Be(keptBefore);
    }

    [Test]
    public async Task It_allocates_nothing_for_a_stamp_only_root_update_after_the_document_was_stamped()
    {
        var documentId = await SeedSchoolAsync(_database, schoolId: 800, addressCount: 1);
        var allocatedBefore = await ReadAllocatedVersionAsync(_database);
        var maintenanceTimestamp = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        await using (var connection = await OpenDedicatedConnectionAsync(_database))
        {
            await ExecuteAsync(connection, "BEGIN TRANSACTION;");
            await ChangeAddressCityAsync(connection, documentId, "stamped");
            await ExecuteAsync(
                connection,
                "UPDATE [edfi].[School] SET [ContentLastModifiedAt] = @timestamp WHERE [DocumentId] = @documentId;",
                new SqlParameter("@timestamp", System.Data.SqlDbType.DateTime2)
                {
                    Value = maintenanceTimestamp,
                },
                new SqlParameter("@documentId", documentId)
            );
            await ExecuteAsync(connection, "COMMIT;");
        }

        (await ReadAllocatedVersionAsync(_database) - allocatedBefore).Should().Be(1L);

        var after = await ReadStampsAsync(_database, documentId);
        after.OwnerVersion.Should().Be(after.DocumentVersion);
        after.OwnerLastModifiedAt.Should().Be(maintenanceTimestamp);
    }

    [Test]
    public async Task It_checks_the_marker_version_with_a_primary_key_seek_on_the_document_table()
    {
        var documentId = await SeedSchoolAsync(_database, schoolId: 810, addressCount: 1);

        var newlyProvisioned = await ReadDocumentAccessOfTwoSkippedFiringsAsync(documentId);

        await _database.ExecuteNonQueryAsync(
            """
            INSERT INTO [dms].[Document] ([DocumentUuid], [ResourceKeyId])
            SELECT NEWID(), source.[ResourceKeyId]
            FROM [dms].[Document] source
            CROSS JOIN (
                SELECT TOP (20000) 1 AS [n] FROM sys.all_columns a CROSS JOIN sys.all_columns b
            ) numbers
            WHERE source.[DocumentId] = @documentId;
            UPDATE STATISTICS [dms].[Document] WITH FULLSCAN;
            """,
            new SqlParameter("@documentId", documentId)
        );

        var loaded = await ReadDocumentAccessOfTwoSkippedFiringsAsync(documentId);

        // One version check in the collection trigger and one in the root trigger, each a seek.
        string[] expected =
        [
            "Clustered Index Seek on [PK_Document]",
            "Clustered Index Seek on [PK_Document]",
        ];
        newlyProvisioned.Should().Equal(expected);
        loaded.Should().Equal(expected);
    }

    // Direct SQL only: the API creates both rows in one transaction. The root insert copies the version
    // the document row committed with and records it as the marker, so the collection insert after it
    // allocates nothing. The design documents tell such SQL to raise the version itself (the next test).
    [Test]
    public async Task It_keeps_the_committed_version_for_a_root_inserted_in_a_later_transaction_than_its_document_row()
    {
        await using var connection = await OpenDedicatedConnectionAsync(_database);
        var documentId = await InsertDocumentAsync(connection, "Ed-Fi", "School");
        var committedVersion = await ReadDocumentVersionAsync(connection, documentId);
        await SeedSchoolAsync(_database, schoolId: 819, addressCount: 0);
        var allocatedBefore = await ReadAllocatedVersionAsync(connection);

        await ExecuteAsync(connection, "BEGIN TRANSACTION;");
        await InsertSchoolAsync(connection, documentId, 820);
        await InsertSchoolAddressAsync(connection, documentId, 1, "City-1");
        await ExecuteAsync(connection, "COMMIT;");

        (await ReadAllocatedVersionAsync(connection) - allocatedBefore).Should().Be(0L);

        var stamps = await ReadStampsAsync(_database, documentId);
        stamps.DocumentVersion.Should().Be(committedVersion);
        stamps.OwnerVersion.Should().Be(committedVersion);
    }

    [Test]
    public async Task It_stamps_a_root_inserted_in_a_later_transaction_when_the_version_is_raised_before_the_insert()
    {
        await using var connection = await OpenDedicatedConnectionAsync(_database);
        var documentId = await InsertDocumentAsync(connection, "Ed-Fi", "School");
        await SeedSchoolAsync(_database, schoolId: 829, addressCount: 0);
        var allocatedBefore = await ReadAllocatedVersionAsync(connection);

        await ExecuteAsync(connection, "BEGIN TRANSACTION;");
        await ExecuteAsync(
            connection,
            """
            UPDATE [dms].[Document] SET [ContentVersion] = NEXT VALUE FOR [dms].[ChangeVersionSequence]
            WHERE [DocumentId] = @documentId;
            """,
            new SqlParameter("@documentId", documentId)
        );
        await InsertSchoolAsync(connection, documentId, 830);
        await InsertSchoolAddressAsync(connection, documentId, 1, "City-1");
        await ExecuteAsync(connection, "COMMIT;");

        (await ReadAllocatedVersionAsync(connection) - allocatedBefore).Should().Be(1L);

        var stamps = await ReadStampsAsync(_database, documentId);
        stamps.DocumentVersion.Should().Be(allocatedBefore + 1);
        stamps.OwnerVersion.Should().Be(stamps.DocumentVersion);
        (await ReadRequiredProjectionVersionAsync(documentId)).Should().Be(stamps.DocumentVersion);
    }

    [Test]
    public async Task It_stamps_the_same_document_id_in_each_of_two_databases_changed_by_one_transaction()
    {
        // Session context belongs to the connection, and one transaction can change two DMS databases.
        // Both databases hold the same document id. The second database's document is given, ahead of
        // the transaction, exactly the version the first database's stamp will record in the marker; a
        // marker that did not name its database would then match the second database's firing.
        var documentId = await SeedSchoolAsync(_database, schoolId: 840, addressCount: 1);
        (await SeedSchoolAsync(_otherDatabase, schoolId: 840, addressCount: 1))
            .Should()
            .Be(documentId, "both databases are built and seeded alike");

        await using (var otherConnection = await OpenDedicatedConnectionAsync(_otherDatabase))
        {
            await ChangeAddressCityAsync(otherConnection, documentId, "ahead");
        }

        var otherBefore = await ReadStampsAsync(_otherDatabase, documentId);
        var otherAllocatedBefore = await ReadAllocatedVersionAsync(_otherDatabase);
        (await ReadAllocatedVersionAsync(_database) + 1)
            .Should()
            .Be(otherBefore.DocumentVersion, "the first database's next version is the one the second holds");

        await using (var connection = await OpenDedicatedConnectionAsync(_database))
        {
            await ExecuteAsync(connection, "BEGIN TRANSACTION;");
            await ChangeAddressCityAsync(connection, documentId, "first-db");
            (await ReadDocumentVersionAsync(connection, documentId)).Should().Be(otherBefore.DocumentVersion);
            await ExecuteAsync(
                connection,
                $"""
                UPDATE [{_otherDatabase.DatabaseName}].[edfi].[SchoolAddress] SET [City] = N'City-second-db'
                WHERE [School_DocumentId] = @documentId AND [Ordinal] = 1;
                """,
                new SqlParameter("@documentId", documentId)
            );
            await ExecuteAsync(connection, "COMMIT;");
        }

        (await ReadAllocatedVersionAsync(_otherDatabase) - otherAllocatedBefore).Should().Be(1L);

        var otherAfter = await ReadStampsAsync(_otherDatabase, documentId);
        otherAfter.DocumentVersion.Should().BeGreaterThan(otherBefore.DocumentVersion);
        otherAfter.OwnerVersion.Should().Be(otherAfter.DocumentVersion);
    }

    [Test]
    public async Task It_leaves_the_rows_a_writer_adds_to_that_writer()
    {
        var documentId = await SeedSchoolAsync(_database, schoolId: 850, addressCount: 2);
        var before = await ReadStampsAsync(_database, documentId);
        var allocatedBefore = await ReadAllocatedVersionAsync(_database);
        long writerVersion;

        await using (var connection = await OpenDedicatedConnectionAsync(_database))
        {
            await ExecuteAsync(connection, "BEGIN TRANSACTION;");
            writerVersion = await StampAsWriterAsync(connection, documentId);
            await InsertSchoolAddressAsync(connection, documentId, 9, "City-9");
            await ExecuteAsync(connection, "COMMIT;");
        }

        (await ReadAllocatedVersionAsync(_database) - allocatedBefore).Should().Be(1L);

        // This writer left the root's version alone, which shows that no trigger wrote it either.
        var after = await ReadStampsAsync(_database, documentId);
        after.DocumentVersion.Should().Be(writerVersion);
        after.OwnerVersion.Should().Be(before.OwnerVersion);
    }

    /// <summary>
    /// The write path compares values too before it sends an update, and the two comparisons can disagree. The
    /// trigger has the last word: it stamps an update that changes a stored value and no other.
    /// </summary>
    [Test]
    public async Task It_stamps_only_the_updates_that_change_a_value_in_the_transaction_of_a_writer()
    {
        var documentId = await SeedSchoolAsync(_database, schoolId: 855, addressCount: 2);
        long writerVersion;

        await using (var connection = await OpenDedicatedConnectionAsync(_database))
        {
            await ExecuteAsync(connection, "BEGIN TRANSACTION;");
            writerVersion = await StampAsWriterAsync(connection, documentId);
            await ExecuteAsync(
                connection,
                "UPDATE [edfi].[SchoolAddress] SET [City] = [City] WHERE [School_DocumentId] = @documentId;",
                new SqlParameter("@documentId", documentId)
            );
            (await ReadDocumentVersionAsync(connection, documentId)).Should().Be(writerVersion);
            await ChangeAddressCityAsync(connection, documentId, "writer");
            await ExecuteAsync(connection, "COMMIT;");
        }

        var after = await ReadStampsAsync(_database, documentId);
        after.DocumentVersion.Should().BeGreaterThan(writerVersion);
        after.OwnerVersion.Should().Be(after.DocumentVersion);
    }

    [Test]
    public async Task It_stamps_other_documents_that_change_in_the_transaction_of_a_writer()
    {
        var documentId = await SeedSchoolAsync(_database, schoolId: 860, addressCount: 1);
        var otherDocumentId = await SeedSchoolAsync(_database, schoolId: 861, addressCount: 1);
        long writerVersion;

        await using (var connection = await OpenDedicatedConnectionAsync(_database))
        {
            await ExecuteAsync(connection, "BEGIN TRANSACTION;");
            writerVersion = await StampAsWriterAsync(connection, documentId);
            await InsertSchoolAddressAsync(connection, otherDocumentId, 9, "City-9");
            var otherAlone = await ReadDocumentVersionAsync(connection, otherDocumentId);
            otherAlone.Should().BeGreaterThan(writerVersion);

            // One statement over both documents is not the writer's own, so it stamps both.
            await ExecuteAsync(
                connection,
                """
                INSERT INTO [edfi].[SchoolAddress] ([Ordinal], [School_DocumentId], [City])
                VALUES (10, @documentId, N'City-10'), (10, @otherDocumentId, N'City-10');
                """,
                new SqlParameter("@documentId", documentId),
                new SqlParameter("@otherDocumentId", otherDocumentId)
            );
            (await ReadDocumentVersionAsync(connection, otherDocumentId)).Should().BeGreaterThan(otherAlone);
            await ExecuteAsync(connection, "COMMIT;");
        }

        var after = await ReadStampsAsync(_database, documentId);
        after.DocumentVersion.Should().BeGreaterThan(writerVersion);
        after.OwnerVersion.Should().Be(after.DocumentVersion);
        var otherAfter = await ReadStampsAsync(_database, otherDocumentId);
        otherAfter.OwnerVersion.Should().Be(otherAfter.DocumentVersion);
    }

    [TestCase("COMMIT;")]
    [TestCase("ROLLBACK;")]
    public async Task It_stamps_sql_run_by_hand_after_the_transaction_of_a_writer_on_the_same_connection(
        string endOfWriter
    )
    {
        var documentId = await SeedSchoolAsync(_database, schoolId: 870, addressCount: 1);

        await using var connection = await OpenDedicatedConnectionAsync(_database);
        await ExecuteAsync(connection, "BEGIN TRANSACTION;");
        await StampAsWriterAsync(connection, documentId);
        await InsertSchoolAddressAsync(connection, documentId, 8, "City-8");
        await ExecuteAsync(connection, endOfWriter);

        var before = await ReadStampsAsync(_database, documentId);
        await InsertSchoolAddressAsync(connection, documentId, 9, "City-9");

        var after = await ReadStampsAsync(_database, documentId);
        after.DocumentVersion.Should().BeGreaterThan(before.DocumentVersion);
        after.OwnerVersion.Should().Be(after.DocumentVersion);
    }

    [Test]
    public async Task It_gives_a_key_change_a_version_of_its_own_in_the_transaction_of_a_writer()
    {
        var documentId = await SeedSchoolAsync(_database, schoolId: 880, addressCount: 1);
        long writerVersion;

        await using (var connection = await OpenDedicatedConnectionAsync(_database))
        {
            await ExecuteAsync(connection, "BEGIN TRANSACTION;");
            writerVersion = await StampAsWriterAsync(connection, documentId);
            await ChangeSchoolIdAsync(connection, documentId, 1880);
            await ExecuteAsync(connection, "COMMIT;");
        }

        var after = await ReadStampsAsync(_database, documentId);
        after.DocumentVersion.Should().BeGreaterThan(writerVersion);
        after.OwnerVersion.Should().Be(after.DocumentVersion);
        (await ReadTrackedChangeVersionsAsync(documentId)).Should().Equal(after.DocumentVersion);
    }

    [Test]
    public async Task It_stamps_the_rows_removed_in_the_transaction_of_a_writer()
    {
        var documentId = await SeedSchoolAsync(_database, schoolId: 885, addressCount: 2);
        long writerVersion;

        await using (var connection = await OpenDedicatedConnectionAsync(_database))
        {
            await ExecuteAsync(connection, "BEGIN TRANSACTION;");
            writerVersion = await StampAsWriterAsync(connection, documentId);
            await ExecuteAsync(
                connection,
                "DELETE FROM [edfi].[SchoolAddress] WHERE [School_DocumentId] = @documentId AND [Ordinal] = 2;",
                new SqlParameter("@documentId", documentId)
            );
            await ExecuteAsync(connection, "COMMIT;");
        }

        var after = await ReadStampsAsync(_database, documentId);
        after.DocumentVersion.Should().BeGreaterThan(writerVersion);
        after.OwnerVersion.Should().Be(after.DocumentVersion);
    }

    [Test]
    public async Task It_gives_a_tombstone_a_version_of_its_own_in_the_transaction_of_a_writer()
    {
        var documentId = await SeedSchoolAsync(_database, schoolId: 890, addressCount: 2);
        long writerVersion;

        await using (var connection = await OpenDedicatedConnectionAsync(_database))
        {
            await ExecuteAsync(connection, "BEGIN TRANSACTION;");
            writerVersion = await StampAsWriterAsync(connection, documentId);
            await ExecuteAsync(
                connection,
                """
                DELETE FROM [edfi].[School] WHERE [DocumentId] = @documentId;
                DELETE FROM [dms].[Document] WHERE [DocumentId] = @documentId;
                """,
                new SqlParameter("@documentId", documentId)
            );
            await ExecuteAsync(connection, "COMMIT;");
        }

        (await ReadTrackedChangeVersionsAsync(documentId)).Should().Equal(writerVersion + 1);
    }

    [Test]
    public async Task It_stamps_the_document_id_of_a_writer_in_another_database()
    {
        var documentId = await SeedSchoolAsync(_database, schoolId: 900, addressCount: 1);
        (await SeedSchoolAsync(_otherDatabase, schoolId: 900, addressCount: 1))
            .Should()
            .Be(documentId, "both databases are built and seeded alike");
        var otherBefore = await ReadStampsAsync(_otherDatabase, documentId);

        await using (var connection = await OpenDedicatedConnectionAsync(_database))
        {
            await ExecuteAsync(connection, "BEGIN TRANSACTION;");
            await StampAsWriterAsync(connection, documentId);
            await ExecuteAsync(
                connection,
                $"""
                INSERT INTO [{_otherDatabase.DatabaseName}].[edfi].[SchoolAddress] ([Ordinal], [School_DocumentId], [City])
                VALUES (9, @documentId, N'City-9');
                """,
                new SqlParameter("@documentId", documentId)
            );
            await ExecuteAsync(connection, "COMMIT;");
        }

        var otherAfter = await ReadStampsAsync(_otherDatabase, documentId);
        otherAfter.DocumentVersion.Should().BeGreaterThan(otherBefore.DocumentVersion);
        otherAfter.OwnerVersion.Should().Be(otherAfter.DocumentVersion);
    }

    /// <summary>
    /// Does what the write path does before it adds a document's rows: gives the document a version and
    /// announces it to the triggers.
    /// </summary>
    private static Task<long> StampAsWriterAsync(SqlConnection connection, long documentId) =>
        ScalarAsync<long>(
            connection,
            $"""
            DECLARE @version bigint = NEXT VALUE FOR [dms].[ChangeVersionSequence];
            UPDATE [dms].[Document] SET [ContentVersion] = @version WHERE [DocumentId] = @documentId;
            {MssqlWriterStampMarker.BuildSet("@documentId")}
            SELECT @version;
            """,
            new SqlParameter("@documentId", documentId)
        );

    /// <summary>
    /// A connection of its own, outside the pool: a session-context value must not reach another test
    /// through a pooled connection.
    /// </summary>
    private static async Task<SqlConnection> OpenDedicatedConnectionAsync(
        MssqlGeneratedDdlTestDatabase database
    )
    {
        var connectionString = new SqlConnectionStringBuilder(database.ConnectionString)
        {
            Pooling = false,
        }.ConnectionString;
        var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task<long> SeedSchoolAsync(
        MssqlGeneratedDdlTestDatabase database,
        int schoolId,
        int addressCount
    )
    {
        await using var connection = await OpenDedicatedConnectionAsync(database);

        var documentId = await InsertDocumentAsync(connection, "Ed-Fi", "School");
        await InsertSchoolAsync(connection, documentId, schoolId);
        await InsertSchoolExtensionAsync(connection, documentId, $"Campus-{schoolId}");

        for (var ordinal = 1; ordinal <= addressCount; ordinal++)
        {
            var address = await InsertSchoolAddressAsync(
                connection,
                documentId,
                ordinal,
                $"City-{schoolId}-{ordinal}"
            );
            await InsertSchoolAddressPeriodAsync(
                connection,
                address,
                documentId,
                ordinal,
                $"Period-{schoolId}-{ordinal}"
            );
            await InsertSchoolExtensionAddressAsync(
                connection,
                address,
                documentId,
                $"Zone-{schoolId}-{ordinal}"
            );
        }

        return documentId;
    }

    /// <summary>
    /// Seeds schools with consecutive school ids. Their document ids ascend in the same order.
    /// </summary>
    private async Task<IReadOnlyList<long>> SeedSchoolsAsync(int firstSchoolId, int count)
    {
        List<long> documentIds = [];
        for (var index = 0; index < count; index++)
        {
            documentIds.Add(await SeedSchoolAsync(_database, firstSchoolId + index, addressCount: 1));
        }
        return documentIds;
    }

    private static Task ChangeAddressCityAsync(SqlConnection connection, long documentId, string suffix) =>
        ExecuteAsync(
            connection,
            """
            UPDATE [edfi].[SchoolAddress] SET [City] = LEFT([City], 12) + N'-' + @suffix
            WHERE [School_DocumentId] = @documentId AND [Ordinal] = 1;
            """,
            new SqlParameter("@suffix", suffix),
            new SqlParameter("@documentId", documentId)
        );

    /// <summary>
    /// Stamps the document, then runs a collection statement and a root update that keeps the identity,
    /// which both find the marker, and returns how the version check of each firing read
    /// <c>dms.Document</c>, from the plans the statements actually executed
    /// (<c>SET STATISTICS XML ON</c>). The root update names a stored column, because the root trigger
    /// returns ahead of the marker for one that sets only stamps.
    /// </summary>
    private async Task<IReadOnlyList<string>> ReadDocumentAccessOfTwoSkippedFiringsAsync(long documentId)
    {
        const string VersionCheck = "[ContentVersion] = @markerContentVersion";
        XNamespace showPlan = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

        await using var connection = await OpenDedicatedConnectionAsync(_database);
        await ExecuteAsync(connection, "BEGIN TRANSACTION;");
        await ChangeAddressCityAsync(connection, documentId, "stamp");
        await ExecuteAsync(connection, "SET STATISTICS XML ON;");

        List<string> access = [];
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                UPDATE [edfi].[SchoolAddress] SET [City] = LEFT([City], 12) + N'-skip'
                WHERE [School_DocumentId] = @documentId AND [Ordinal] = 1;
                UPDATE [edfi].[School] SET [SchoolId] = [SchoolId] WHERE [DocumentId] = @documentId;
                """;
            command.Parameters.Add(new SqlParameter("@documentId", documentId));

            await using var reader = await command.ExecuteReaderAsync();
            do
            {
                while (await reader.ReadAsync())
                {
                    if (
                        reader.FieldCount != 1
                        || reader.GetFieldType(0) != typeof(string)
                        || await reader.IsDBNullAsync(0)
                        || !reader
                            .GetString(0)
                            .TrimStart()
                            .StartsWith("<ShowPlanXML", StringComparison.Ordinal)
                    )
                    {
                        continue;
                    }

                    access.AddRange(
                        XDocument
                            .Parse(reader.GetString(0))
                            .Descendants(showPlan + "StmtSimple")
                            .Where(statement =>
                                (statement.Attribute("StatementText")?.Value ?? "").Contains(
                                    VersionCheck,
                                    StringComparison.Ordinal
                                )
                            )
                            .SelectMany(statement => statement.Descendants(showPlan + "RelOp"))
                            .SelectMany(relOp =>
                                relOp
                                    .Elements()
                                    .Elements(showPlan + "Object")
                                    .Where(table => table.Attribute("Table")?.Value == "[Document]")
                                    .Select(table =>
                                        $"{relOp.Attribute("PhysicalOp")?.Value} on {table.Attribute("Index")?.Value}"
                                    )
                            )
                    );
                }
            } while (await reader.NextResultAsync());
        }

        await ExecuteAsync(connection, "SET STATISTICS XML OFF;");
        await ExecuteAsync(connection, "ROLLBACK;");
        return access;
    }

    private static Task ChangeSchoolIdAsync(SqlConnection connection, long documentId, int schoolId) =>
        ExecuteAsync(
            connection,
            "UPDATE [edfi].[School] SET [SchoolId] = @schoolId WHERE [DocumentId] = @documentId;",
            new SqlParameter("@schoolId", schoolId),
            new SqlParameter("@documentId", documentId)
        );

    private static Task<long> InsertDocumentAsync(
        SqlConnection connection,
        string projectName,
        string resourceName
    ) =>
        ScalarAsync<long>(
            connection,
            """
            DECLARE @Inserted TABLE ([DocumentId] bigint);
            INSERT INTO [dms].[Document] ([DocumentUuid], [ResourceKeyId])
            OUTPUT INSERTED.[DocumentId] INTO @Inserted ([DocumentId])
            SELECT @documentUuid, [ResourceKeyId]
            FROM [dms].[ResourceKey]
            WHERE [ProjectName] = @projectName AND [ResourceName] = @resourceName;
            SELECT TOP (1) [DocumentId] FROM @Inserted;
            """,
            new SqlParameter("@documentUuid", Guid.NewGuid()),
            new SqlParameter("@projectName", projectName),
            new SqlParameter("@resourceName", resourceName)
        );

    private static Task InsertSchoolAsync(SqlConnection connection, long documentId, int schoolId) =>
        ExecuteAsync(
            connection,
            "INSERT INTO [edfi].[School] ([DocumentId], [SchoolId]) VALUES (@documentId, @schoolId);",
            new SqlParameter("@documentId", documentId),
            new SqlParameter("@schoolId", schoolId)
        );

    private static Task InsertSchoolExtensionAsync(
        SqlConnection connection,
        long documentId,
        string campusCode
    ) =>
        ExecuteAsync(
            connection,
            "INSERT INTO [sample].[SchoolExtension] ([DocumentId], [CampusCode]) VALUES (@documentId, @campusCode);",
            new SqlParameter("@documentId", documentId),
            new SqlParameter("@campusCode", campusCode)
        );

    private static Task<long> InsertSchoolAddressAsync(
        SqlConnection connection,
        long schoolDocumentId,
        int ordinal,
        string city
    ) =>
        ScalarAsync<long>(
            connection,
            """
            DECLARE @Inserted TABLE ([CollectionItemId] bigint);
            INSERT INTO [edfi].[SchoolAddress] ([Ordinal], [School_DocumentId], [City])
            OUTPUT INSERTED.[CollectionItemId] INTO @Inserted ([CollectionItemId])
            VALUES (@ordinal, @schoolDocumentId, @city);
            SELECT TOP (1) [CollectionItemId] FROM @Inserted;
            """,
            new SqlParameter("@ordinal", ordinal),
            new SqlParameter("@schoolDocumentId", schoolDocumentId),
            new SqlParameter("@city", city)
        );

    private static Task InsertSchoolAddressPeriodAsync(
        SqlConnection connection,
        long parentCollectionItemId,
        long schoolDocumentId,
        int ordinal,
        string periodName
    ) =>
        ExecuteAsync(
            connection,
            """
            INSERT INTO [edfi].[SchoolAddressPeriod] ([Ordinal], [ParentCollectionItemId], [School_DocumentId], [PeriodName])
            VALUES (@ordinal, @parentCollectionItemId, @schoolDocumentId, @periodName);
            """,
            new SqlParameter("@ordinal", ordinal),
            new SqlParameter("@parentCollectionItemId", parentCollectionItemId),
            new SqlParameter("@schoolDocumentId", schoolDocumentId),
            new SqlParameter("@periodName", periodName)
        );

    private static Task InsertSchoolExtensionAddressAsync(
        SqlConnection connection,
        long baseCollectionItemId,
        long schoolDocumentId,
        string zone
    ) =>
        ExecuteAsync(
            connection,
            """
            INSERT INTO [sample].[SchoolExtensionAddress] ([BaseCollectionItemId], [School_DocumentId], [Zone])
            VALUES (@baseCollectionItemId, @schoolDocumentId, @zone);
            """,
            new SqlParameter("@baseCollectionItemId", baseCollectionItemId),
            new SqlParameter("@schoolDocumentId", schoolDocumentId),
            new SqlParameter("@zone", zone)
        );

    /// <summary>
    /// The last version the sequence handed out. Sequence state is not transactional, so the value is
    /// current inside an open transaction too.
    /// </summary>
    private static async Task<long> ReadAllocatedVersionAsync(MssqlGeneratedDdlTestDatabase database)
    {
        await using var connection = await OpenDedicatedConnectionAsync(database);
        return await ReadAllocatedVersionAsync(connection);
    }

    private static Task<long> ReadAllocatedVersionAsync(SqlConnection connection) =>
        ScalarAsync<long>(
            connection,
            """
            SELECT CAST([current_value] AS bigint)
            FROM sys.sequences
            WHERE [name] = N'ChangeVersionSequence' AND SCHEMA_NAME([schema_id]) = N'dms';
            """
        );

    private static Task<long> ReadDocumentVersionAsync(SqlConnection connection, long documentId) =>
        ScalarAsync<long>(
            connection,
            "SELECT [ContentVersion] FROM [dms].[Document] WHERE [DocumentId] = @documentId;",
            new SqlParameter("@documentId", documentId)
        );

    private static Task<long> CountSchoolsWhoseVersionDiffersAsync(SqlConnection connection) =>
        ScalarAsync<long>(
            connection,
            """
            SELECT COUNT_BIG(*)
            FROM [edfi].[School] school
            INNER JOIN [dms].[Document] doc ON doc.[DocumentId] = school.[DocumentId]
            WHERE school.[ContentVersion] <> doc.[ContentVersion];
            """
        );

    private async Task<long> ReadRequiredProjectionVersionAsync(long documentId)
    {
        return await _database.ExecuteScalarAsync<long>(
            "SELECT [RequiredContentVersion] FROM [dms].[DocumentProjectionWork] WHERE [DocumentId] = @documentId;",
            new SqlParameter("@documentId", documentId)
        );
    }

    private async Task<IReadOnlyList<long>> ReadTrackedChangeVersionsAsync(long documentId)
    {
        var rows = await _database.QueryRowsAsync(
            """
            SELECT [ChangeVersion] FROM [tracked_changes_edfi].[School]
            WHERE [DocumentId] = @documentId
            ORDER BY [ChangeVersion];
            """,
            new SqlParameter("@documentId", documentId)
        );
        return [.. rows.Select(row => Convert.ToInt64(row["ChangeVersion"]))];
    }

    private async Task<IReadOnlyList<DocumentRow>> ReadDocumentsAsync(IReadOnlyList<long> documentIds)
    {
        var rows = await _database.QueryRowsAsync(
            $"""
            SELECT [DocumentId], [DocumentUuid], [ContentVersion]
            FROM [dms].[Document]
            WHERE [DocumentId] IN ({string.Join(", ", documentIds)})
            ORDER BY [DocumentId];
            """
        );
        return
        [
            .. rows.Select(row => new DocumentRow(
                Convert.ToInt64(row["DocumentId"]),
                (Guid)row["DocumentUuid"]!,
                Convert.ToInt64(row["ContentVersion"])
            )),
        ];
    }

    /// <summary>
    /// The tombstones and key-change rows of the documents, in document order.
    /// </summary>
    private async Task<IReadOnlyList<TrackedSchool>> ReadTrackedSchoolsAsync(IReadOnlyList<long> documentIds)
    {
        var rows = await _database.QueryRowsAsync(
            $"""
            SELECT [DocumentId], [Id], [OldSchoolId], [NewSchoolId], [ChangeVersion]
            FROM [tracked_changes_edfi].[School]
            WHERE [DocumentId] IN ({string.Join(", ", documentIds)})
            ORDER BY [DocumentId], [ChangeVersion];
            """
        );
        return
        [
            .. rows.Select(row => new TrackedSchool(
                Convert.ToInt64(row["DocumentId"]),
                (Guid)row["Id"]!,
                Convert.ToInt32(row["OldSchoolId"]),
                (int?)row["NewSchoolId"],
                Convert.ToInt64(row["ChangeVersion"])
            )),
        ];
    }

    private static async Task<Stamps> ReadStampsAsync(MssqlGeneratedDdlTestDatabase database, long documentId)
    {
        var row = (
            await database.QueryRowsAsync(
                """
                SELECT
                    doc.[ContentVersion] AS [DocumentVersion],
                    school.[ContentVersion] AS [OwnerVersion],
                    school.[ContentLastModifiedAt] AS [OwnerLastModifiedAt],
                    school.[ContentCreatedAt] AS [OwnerCreatedAt]
                FROM [dms].[Document] doc
                INNER JOIN [edfi].[School] school ON school.[DocumentId] = doc.[DocumentId]
                WHERE doc.[DocumentId] = @documentId;
                """,
                new SqlParameter("@documentId", documentId)
            )
        ).Single();

        return new Stamps(
            Convert.ToInt64(row["DocumentVersion"]),
            Convert.ToInt64(row["OwnerVersion"]),
            Convert.ToDateTime(row["OwnerLastModifiedAt"]),
            Convert.ToDateTime(row["OwnerCreatedAt"])
        );
    }

    private static async Task ExecuteAsync(
        SqlConnection connection,
        string sql,
        params SqlParameter[] parameters
    )
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(
        SqlConnection connection,
        string sql,
        params SqlParameter[] parameters
    )
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddRange(parameters);
        var result = await command.ExecuteScalarAsync();
        return (T)Convert.ChangeType(result!, typeof(T));
    }

    private sealed record DocumentRow(long DocumentId, Guid Uuid, long Version);

    private sealed record TrackedSchool(
        long DocumentId,
        Guid Id,
        int OldSchoolId,
        int? NewSchoolId,
        long ChangeVersion
    );

    private sealed record Stamps(
        long DocumentVersion,
        long OwnerVersion,
        DateTime OwnerLastModifiedAt,
        DateTime OwnerCreatedAt
    );
}
