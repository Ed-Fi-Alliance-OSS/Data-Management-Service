// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using FluentAssertions;
using Npgsql;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Postgresql.Tests.Integration;

/// <summary>
/// Proves the transaction-scoped stamp marker (DMS-1723) on PostgreSQL with SQL issued directly against
/// the tables: the consecutive statements of one transaction that touch one document stamp it once.
/// Provisions the focused stable-key fixture (roots <c>edfi.School</c> and <c>edfi.Program</c>, child
/// <c>edfi.SchoolAddress</c>, nested child <c>edfi.SchoolAddressPeriod</c>, root <c>_ext</c>
/// <c>sample.SchoolExtension</c> and collection-aligned <c>_ext</c> <c>sample.SchoolExtensionAddress</c>).
/// Every stored column of the fixture's roots is an identity column, so each root update here is a key
/// change.
/// </summary>
[TestFixture]
[Category("DatabaseIntegration")]
[Category("PostgresqlIntegration")]
public class Given_A_Provisioned_Postgresql_Database_With_A_Transaction_Scoped_Stamp_Marker
{
    private const string FixtureRelativePath =
        "src/dms/backend/EdFi.DataManagementService.Backend.Ddl.Tests.Unit/Fixtures/focused/stable-key-extension-child-collections";

    private PostgresqlGeneratedDdlTestDatabase _database = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        var fixture = PostgresqlGeneratedDdlFixtureLoader.LoadFromRepositoryRelativePath(FixtureRelativePath);
        _database = await PostgresqlGeneratedDdlTestDatabase.CreateProvisionedAsync(fixture.GeneratedDdl);
    }

    [SetUp]
    public async Task Setup()
    {
        await _database.ResetAsync();
        await _database.ExecuteNonQueryAsync(
            """UPDATE "dms"."DocumentCacheState" SET "ProjectionLifecycleState" = 'Tracking';"""
        );
    }

    [OneTimeTearDown]
    public async Task TearDown()
    {
        if (_database is not null)
        {
            await _database.DisposeAsync();
        }
    }

    [Test]
    public async Task It_allocates_one_version_for_a_transaction_that_creates_a_document_with_all_its_rows()
    {
        var allocatedBefore = await ReadAllocatedVersionAsync();
        long documentId;

        await using (var connection = await OpenDedicatedConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            documentId = await InsertDocumentAsync(connection, "Ed-Fi", "School");
            await InsertSchoolAsync(connection, documentId, 700);
            var firstAddress = await InsertSchoolAddressAsync(connection, documentId, 1, "City-1");
            await InsertSchoolAddressAsync(connection, documentId, 2, "City-2");
            await InsertSchoolAddressPeriodAsync(connection, firstAddress, documentId, 1, "Period-1");
            await InsertSchoolExtensionAsync(connection, documentId, "Campus-700");
            await InsertSchoolExtensionAddressAsync(connection, firstAddress, documentId, "Zone-1");
            await transaction.CommitAsync();
        }

        (await ReadAllocatedVersionAsync() - allocatedBefore)
            .Should()
            .Be(1L, "the document row allocates the only version; every later insert finds the marker");

        var stamps = await ReadStampsAsync(documentId);
        stamps.OwnerVersion.Should().Be(stamps.DocumentVersion);
        stamps.OwnerCreatedAt.Should().Be(stamps.OwnerLastModifiedAt);
        (await ReadRequiredProjectionVersionAsync(documentId)).Should().Be(stamps.DocumentVersion);
    }

    [Test]
    public async Task It_allocates_one_version_for_a_transaction_that_changes_every_non_root_table_of_a_document()
    {
        var documentId = await SeedSchoolAsync(schoolId: 710, addressCount: 3);
        var before = await ReadStampsAsync(documentId);
        var allocatedBefore = await ReadAllocatedVersionAsync();

        await using (var connection = await OpenDedicatedConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            foreach (
                var statement in new[]
                {
                    """UPDATE "edfi"."SchoolAddress" SET "City" = "City" || '-x' WHERE "School_DocumentId" = @documentId AND "Ordinal" = 1;""",
                    """UPDATE "edfi"."SchoolAddressPeriod" SET "PeriodName" = "PeriodName" || '-x' WHERE "School_DocumentId" = @documentId;""",
                    """UPDATE "sample"."SchoolExtension" SET "CampusCode" = "CampusCode" || '-x' WHERE "DocumentId" = @documentId;""",
                    """UPDATE "sample"."SchoolExtensionAddress" SET "Zone" = "Zone" || '-x' WHERE "School_DocumentId" = @documentId;""",
                    """INSERT INTO "edfi"."SchoolAddress" ("Ordinal", "School_DocumentId", "City") VALUES (9, @documentId, 'City-new');""",
                    """DELETE FROM "edfi"."SchoolAddress" WHERE "School_DocumentId" = @documentId AND "Ordinal" = 9;""",
                }
            )
            {
                await ExecuteAsync(connection, statement, new NpgsqlParameter("documentId", documentId));
            }

            await transaction.CommitAsync();
        }

        (await ReadAllocatedVersionAsync() - allocatedBefore).Should().Be(1L);

        var after = await ReadStampsAsync(documentId);
        after.DocumentVersion.Should().BeGreaterThan(before.DocumentVersion);
        after.OwnerVersion.Should().Be(after.DocumentVersion);
        after.OwnerLastModifiedAt.Should().BeAfter(before.OwnerLastModifiedAt);
        after.OwnerCreatedAt.Should().Be(before.OwnerCreatedAt);
        (await ReadRequiredProjectionVersionAsync(documentId)).Should().Be(after.DocumentVersion);
    }

    [Test]
    public async Task It_stamps_again_in_the_next_transaction_on_the_same_connection()
    {
        var documentId = await SeedSchoolAsync(schoolId: 720, addressCount: 1);
        var allocatedBefore = await ReadAllocatedVersionAsync();

        await using var connection = await OpenDedicatedConnectionAsync();

        await using (var first = await connection.BeginTransactionAsync())
        {
            await ChangeAddressCityAsync(connection, documentId, "first");
            await first.CommitAsync();
        }

        var afterFirst = await ReadStampsAsync(documentId);

        await using (var second = await connection.BeginTransactionAsync())
        {
            await ChangeAddressCityAsync(connection, documentId, "second");
            await second.CommitAsync();
        }

        var afterSecond = await ReadStampsAsync(documentId);

        (await ReadAllocatedVersionAsync() - allocatedBefore).Should().Be(2L);
        afterSecond.DocumentVersion.Should().BeGreaterThan(afterFirst.DocumentVersion);
        afterSecond.OwnerVersion.Should().Be(afterSecond.DocumentVersion);
    }

    [Test]
    public async Task It_records_the_version_of_a_key_change_as_the_marker()
    {
        var documentId = await SeedSchoolAsync(schoolId: 730, addressCount: 1);
        var allocatedBefore = await ReadAllocatedVersionAsync();

        await using (var connection = await OpenDedicatedConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await ChangeSchoolIdAsync(connection, documentId, 1730);
            await ChangeAddressCityAsync(connection, documentId, "after-key-change");
            await transaction.CommitAsync();
        }

        (await ReadAllocatedVersionAsync() - allocatedBefore).Should().Be(1L);

        var after = await ReadStampsAsync(documentId);
        after.OwnerVersion.Should().Be(after.DocumentVersion);
        (await ReadTrackedChangeVersionsAsync(documentId)).Should().Equal(after.DocumentVersion);
    }

    [Test]
    public async Task It_allocates_a_fresh_version_for_a_key_change_after_the_document_was_stamped()
    {
        var documentId = await SeedSchoolAsync(schoolId: 740, addressCount: 1);
        var allocatedBefore = await ReadAllocatedVersionAsync();
        long versionOfFirstStamp;

        await using (var connection = await OpenDedicatedConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await ChangeAddressCityAsync(connection, documentId, "before-key-change");
            versionOfFirstStamp = await ReadDocumentVersionAsync(connection, documentId);
            await ChangeSchoolIdAsync(connection, documentId, 1740);
            await ChangeAddressCityAsync(connection, documentId, "after-key-change");
            await transaction.CommitAsync();
        }

        // A tracked-change row is keyed by its version alone, so the key change takes a version of its
        // own. The collection change after it finds the marker the key change recorded.
        (await ReadAllocatedVersionAsync() - allocatedBefore).Should().Be(2L);

        var after = await ReadStampsAsync(documentId);
        after.DocumentVersion.Should().BeGreaterThan(versionOfFirstStamp);
        after.OwnerVersion.Should().Be(after.DocumentVersion);
        (await ReadTrackedChangeVersionsAsync(documentId)).Should().Equal(after.DocumentVersion);
    }

    [Test]
    public async Task It_allocates_a_fresh_version_for_a_root_delete_after_the_document_was_stamped()
    {
        var documentId = await SeedSchoolAsync(schoolId: 750, addressCount: 2);
        var allocatedBefore = await ReadAllocatedVersionAsync();
        long versionOfFirstStamp;

        await using (var connection = await OpenDedicatedConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await ChangeAddressCityAsync(connection, documentId, "before-delete");
            versionOfFirstStamp = await ReadDocumentVersionAsync(connection, documentId);
            await ExecuteAsync(
                connection,
                """DELETE FROM "edfi"."School" WHERE "DocumentId" = @documentId;""",
                new NpgsqlParameter("documentId", documentId)
            );
            await transaction.CommitAsync();
        }

        // The tombstone takes its own version, and the collection rows the delete cascades to do not
        // move the document past it.
        (await ReadAllocatedVersionAsync() - allocatedBefore).Should().Be(2L);

        var tombstoneVersions = await ReadTrackedChangeVersionsAsync(documentId);
        tombstoneVersions.Should().ContainSingle().Which.Should().BeGreaterThan(versionOfFirstStamp);
        (
            await _database.ExecuteScalarAsync<long>(
                """SELECT "ContentVersion" FROM "dms"."Document" WHERE "DocumentId" = @documentId;""",
                new NpgsqlParameter("documentId", documentId)
            )
        )
            .Should()
            .Be(tombstoneVersions.Single());
    }

    [Test]
    public async Task It_stamps_again_after_a_rollback_to_a_savepoint_that_held_the_stamp()
    {
        var documentId = await SeedSchoolAsync(schoolId: 760, addressCount: 1);
        var before = await ReadStampsAsync(documentId);
        var allocatedBefore = await ReadAllocatedVersionAsync();

        await using (var connection = await OpenDedicatedConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await transaction.SaveAsync("before_stamp");
            await ChangeAddressCityAsync(connection, documentId, "rolled-back");
            await transaction.RollbackAsync("before_stamp");

            (await ReadDocumentVersionAsync(connection, documentId)).Should().Be(before.DocumentVersion);

            await ChangeAddressCityAsync(connection, documentId, "kept");
            await ChangeAddressCityAsync(connection, documentId, "kept-again");
            await transaction.CommitAsync();
        }

        // One version for the stamp that was rolled back, one for the stamp after it, none for the
        // statement that then finds the new marker.
        (await ReadAllocatedVersionAsync() - allocatedBefore).Should().Be(2L);

        var after = await ReadStampsAsync(documentId);
        after.DocumentVersion.Should().BeGreaterThan(before.DocumentVersion);
        after.OwnerVersion.Should().Be(after.DocumentVersion);
    }

    [Test]
    public async Task It_keeps_the_marker_of_a_stamp_made_inside_a_released_savepoint()
    {
        var documentId = await SeedSchoolAsync(schoolId: 765, addressCount: 1);
        var allocatedBefore = await ReadAllocatedVersionAsync();

        await using (var connection = await OpenDedicatedConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await transaction.SaveAsync("around_stamp");
            await ChangeAddressCityAsync(connection, documentId, "inside");
            await transaction.ReleaseAsync("around_stamp");
            await ChangeAddressCityAsync(connection, documentId, "outside");
            await transaction.CommitAsync();
        }

        (await ReadAllocatedVersionAsync() - allocatedBefore).Should().Be(1L);
    }

    [Test]
    public async Task It_stamps_each_time_a_transaction_returns_to_a_document_after_another()
    {
        var firstDocumentId = await SeedSchoolAsync(schoolId: 770, addressCount: 1);
        var secondDocumentId = await SeedSchoolAsync(schoolId: 771, addressCount: 1);
        var allocatedBefore = await ReadAllocatedVersionAsync();

        await using (var connection = await OpenDedicatedConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await ChangeAddressCityAsync(connection, firstDocumentId, "a-1");
            await ChangeAddressCityAsync(connection, secondDocumentId, "b-1");
            await ChangeAddressCityAsync(connection, firstDocumentId, "a-2");
            await transaction.CommitAsync();
        }

        // The marker holds one document.
        (await ReadAllocatedVersionAsync() - allocatedBefore).Should().Be(3L);

        foreach (var documentId in new[] { firstDocumentId, secondDocumentId })
        {
            var stamps = await ReadStampsAsync(documentId);
            stamps.OwnerVersion.Should().Be(stamps.DocumentVersion);
        }
    }

    [Test]
    public async Task It_records_no_marker_for_a_collection_statement_over_several_documents()
    {
        var firstDocumentId = await SeedSchoolAsync(schoolId: 780, addressCount: 1);
        var secondDocumentId = await SeedSchoolAsync(schoolId: 781, addressCount: 1);

        // A marker left for either document would hide that document's next change, so each of them is
        // the first to change after the statement, in a transaction of its own.
        foreach (var followUpDocumentId in new[] { firstDocumentId, secondDocumentId })
        {
            await using var connection = await OpenDedicatedConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var allocatedBefore = await ReadAllocatedVersionAsync(connection);

            await ExecuteAsync(
                connection,
                """
                UPDATE "edfi"."SchoolAddress" SET "City" = "City" || '-both'
                WHERE "School_DocumentId" IN (@first, @second);
                """,
                new NpgsqlParameter("first", firstDocumentId),
                new NpgsqlParameter("second", secondDocumentId)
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

            await transaction.RollbackAsync();
        }
    }

    [Test]
    public async Task It_leaves_the_marker_of_one_root_after_a_statement_over_several_roots()
    {
        // The root trigger fires once per row, so the statement records a marker for each root in turn
        // and leaves the marker of the last one. Which root that is depends on the scan order, so the
        // test only requires that exactly one of the two follow-up changes finds a marker.
        var firstDocumentId = await SeedSchoolAsync(schoolId: 790, addressCount: 1);
        var secondDocumentId = await SeedSchoolAsync(schoolId: 791, addressCount: 1);

        var allocatedByFollowUp = new List<long>();

        foreach (var followUpDocumentId in new[] { firstDocumentId, secondDocumentId })
        {
            await using var connection = await OpenDedicatedConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();

            var allocatedBefore = await ReadAllocatedVersionAsync(connection);
            await ExecuteAsync(
                connection,
                """UPDATE "edfi"."School" SET "SchoolId" = "SchoolId" + 1000 WHERE "DocumentId" IN (@first, @second);""",
                new NpgsqlParameter("first", firstDocumentId),
                new NpgsqlParameter("second", secondDocumentId)
            );
            var allocatedAfterStatement = await ReadAllocatedVersionAsync(connection);
            (allocatedAfterStatement - allocatedBefore).Should().Be(2L);

            await ChangeAddressCityAsync(connection, followUpDocumentId, "follow-up");
            allocatedByFollowUp.Add(await ReadAllocatedVersionAsync(connection) - allocatedAfterStatement);

            await transaction.RollbackAsync();
        }

        allocatedByFollowUp.Should().BeEquivalentTo(new[] { 0L, 1L });
    }

    [Test]
    public async Task It_allocates_nothing_for_a_stamp_only_root_update_after_the_document_was_stamped()
    {
        var documentId = await SeedSchoolAsync(schoolId: 800, addressCount: 1);
        var allocatedBefore = await ReadAllocatedVersionAsync();
        var maintenanceTimestamp = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        await using (var connection = await OpenDedicatedConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await ChangeAddressCityAsync(connection, documentId, "stamped");
            await ExecuteAsync(
                connection,
                """UPDATE "edfi"."School" SET "ContentLastModifiedAt" = @timestamp WHERE "DocumentId" = @documentId;""",
                new NpgsqlParameter("timestamp", maintenanceTimestamp),
                new NpgsqlParameter("documentId", documentId)
            );
            await transaction.CommitAsync();
        }

        (await ReadAllocatedVersionAsync() - allocatedBefore).Should().Be(1L);

        var after = await ReadStampsAsync(documentId);
        after.OwnerVersion.Should().Be(after.DocumentVersion);
        after.OwnerLastModifiedAt.Should().Be(maintenanceTimestamp);
    }

    [Test]
    public async Task It_checks_the_marker_version_with_one_index_read_of_the_document_table()
    {
        var documentId = await SeedSchoolAsync(schoolId: 810, addressCount: 1);

        var newlyProvisioned = await ReadDocumentScansOfASkippedCollectionFiringAsync(documentId);

        await _database.ExecuteNonQueryAsync(
            """
            INSERT INTO "dms"."Document" ("DocumentUuid", "ResourceKeyId")
            SELECT gen_random_uuid(), source."ResourceKeyId"
            FROM "dms"."Document" source
            CROSS JOIN generate_series(1, 20000)
            WHERE source."DocumentId" = @documentId;
            """,
            new NpgsqlParameter("documentId", documentId)
        );
        await _database.ExecuteNonQueryAsync("""ANALYZE "dms"."Document";""");

        var loaded = await ReadDocumentScansOfASkippedCollectionFiringAsync(documentId);

        loaded.Should().Be((1L, 0L), "the skipped firing reads the document row through an index on its key");

        // On a table of one page the planner may read the page instead, so only the number of reads is
        // fixed there.
        (newlyProvisioned.IndexScans + newlyProvisioned.SequentialScans).Should().Be(1L);
    }

    // Direct SQL only: the API creates both rows in one transaction. The root insert copies the version
    // the document row committed with and records it as the marker, so the collection insert after it
    // allocates nothing. The design documents tell such SQL to raise the version itself (the next test).
    [Test]
    public async Task It_keeps_the_committed_version_for_a_root_inserted_in_a_later_transaction_than_its_document_row()
    {
        await using var connection = await OpenDedicatedConnectionAsync();
        var documentId = await InsertDocumentAsync(connection, "Ed-Fi", "School");
        var committedVersion = await ReadDocumentVersionAsync(connection, documentId);
        await SeedSchoolAsync(schoolId: 819, addressCount: 0);
        var allocatedBefore = await ReadAllocatedVersionAsync(connection);

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await InsertSchoolAsync(connection, documentId, 820);
            await InsertSchoolAddressAsync(connection, documentId, 1, "City-1");
            await transaction.CommitAsync();
        }

        (await ReadAllocatedVersionAsync(connection) - allocatedBefore).Should().Be(0L);

        var stamps = await ReadStampsAsync(documentId);
        stamps.DocumentVersion.Should().Be(committedVersion);
        stamps.OwnerVersion.Should().Be(committedVersion);
    }

    [Test]
    public async Task It_stamps_a_root_inserted_in_a_later_transaction_when_the_version_is_raised_before_the_insert()
    {
        await using var connection = await OpenDedicatedConnectionAsync();
        var documentId = await InsertDocumentAsync(connection, "Ed-Fi", "School");
        await SeedSchoolAsync(schoolId: 829, addressCount: 0);
        var allocatedBefore = await ReadAllocatedVersionAsync(connection);

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await ExecuteAsync(
                connection,
                """
                UPDATE "dms"."Document" SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
                WHERE "DocumentId" = @documentId;
                """,
                new NpgsqlParameter("documentId", documentId)
            );
            await InsertSchoolAsync(connection, documentId, 830);
            await InsertSchoolAddressAsync(connection, documentId, 1, "City-1");
            await transaction.CommitAsync();
        }

        (await ReadAllocatedVersionAsync(connection) - allocatedBefore).Should().Be(1L);

        var stamps = await ReadStampsAsync(documentId);
        stamps.DocumentVersion.Should().Be(allocatedBefore + 1);
        stamps.OwnerVersion.Should().Be(stamps.DocumentVersion);
        (await ReadRequiredProjectionVersionAsync(documentId)).Should().Be(stamps.DocumentVersion);
    }

    // The triggers write the marker transaction-local. A session can set the same names itself, and such
    // a value outlives its transaction, so a firing must not trust it.
    [TestCase(true, TestName = "It_ignores_session_values_that_name_the_document_and_its_current_version")]
    [TestCase(
        false,
        TestName = "It_ignores_session_values_that_also_name_an_earlier_transaction_of_the_connection"
    )]
    public async Task It_ignores_marker_values_the_session_set_itself(bool withoutTransactionValue)
    {
        var documentId = await SeedSchoolAsync(schoolId: 810, addressCount: 1);
        var before = await ReadStampsAsync(documentId);
        var allocatedBefore = await ReadAllocatedVersionAsync();

        await using var connection = await OpenDedicatedConnectionAsync();

        var earlierTransaction = await ScalarAsync<string>(connection, "SELECT pg_current_xact_id()::text;");
        await SetSessionMarkerAsync(
            connection,
            withoutTransactionValue ? null : earlierTransaction,
            documentId.ToString(),
            before.DocumentVersion.ToString()
        );

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await ChangeAddressCityAsync(connection, documentId, "must-be-stamped");
            await transaction.CommitAsync();
        }

        (await ReadAllocatedVersionAsync() - allocatedBefore).Should().Be(1L);

        var after = await ReadStampsAsync(documentId);
        after.DocumentVersion.Should().BeGreaterThan(before.DocumentVersion);
        after.OwnerVersion.Should().Be(after.DocumentVersion);
    }

    [Test]
    public async Task It_reads_session_values_that_are_not_numbers_as_no_marker()
    {
        var documentId = await SeedSchoolAsync(schoolId: 820, addressCount: 1);
        var before = await ReadStampsAsync(documentId);
        var allocatedBefore = await ReadAllocatedVersionAsync();

        await using var connection = await OpenDedicatedConnectionAsync();
        await SetSessionMarkerAsync(connection, "not-a-transaction", "not-a-document", "not-a-version");

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            // A collection change, a key change and a second collection change: every trigger shape
            // reads the marker with these values in the session.
            await ChangeAddressCityAsync(connection, documentId, "first");
            await ChangeSchoolIdAsync(connection, documentId, 1820);
            await ChangeAddressCityAsync(connection, documentId, "second");
            await transaction.CommitAsync();
        }

        (await ReadAllocatedVersionAsync() - allocatedBefore).Should().Be(2L);

        var after = await ReadStampsAsync(documentId);
        after.DocumentVersion.Should().BeGreaterThan(before.DocumentVersion);
        after.OwnerVersion.Should().Be(after.DocumentVersion);
    }

    [Test]
    public async Task It_assigns_no_transaction_id_for_a_statement_over_no_rows()
    {
        await SeedSchoolAsync(schoolId: 830, addressCount: 1);

        await using var connection = await OpenDedicatedConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        await ExecuteAsync(connection, """UPDATE "edfi"."SchoolAddress" SET "City" = "City" WHERE false;""");

        (await ScalarAsync<bool>(connection, "SELECT pg_current_xact_id_if_assigned() IS NULL;"))
            .Should()
            .BeTrue("reading the marker must not turn a transaction that wrote nothing into a writing one");
    }

    [Test]
    public async Task It_leaves_the_rows_a_writer_adds_to_that_writer()
    {
        var documentId = await SeedSchoolAsync(schoolId: 850, addressCount: 2);
        var before = await ReadStampsAsync(documentId);
        var allocatedBefore = await ReadAllocatedVersionAsync();
        long writerVersion;

        await using (var connection = await OpenDedicatedConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            writerVersion = await StampAsWriterAsync(connection, documentId);
            await InsertSchoolAddressAsync(connection, documentId, 9, "City-9");
            await transaction.CommitAsync();
        }

        (await ReadAllocatedVersionAsync() - allocatedBefore).Should().Be(1L);

        // This writer left the root's version alone, which shows that no trigger wrote it either.
        var after = await ReadStampsAsync(documentId);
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
        var documentId = await SeedSchoolAsync(schoolId: 855, addressCount: 2);
        long writerVersion;

        await using (var connection = await OpenDedicatedConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            writerVersion = await StampAsWriterAsync(connection, documentId);
            await ExecuteAsync(
                connection,
                """UPDATE "edfi"."SchoolAddress" SET "City" = "City" WHERE "School_DocumentId" = @documentId;""",
                new NpgsqlParameter("documentId", documentId)
            );
            (await ReadDocumentVersionAsync(connection, documentId)).Should().Be(writerVersion);
            await ChangeAddressCityAsync(connection, documentId, "writer");
            await transaction.CommitAsync();
        }

        var after = await ReadStampsAsync(documentId);
        after.DocumentVersion.Should().BeGreaterThan(writerVersion);
        after.OwnerVersion.Should().Be(after.DocumentVersion);
    }

    [Test]
    public async Task It_stamps_other_documents_that_change_in_the_transaction_of_a_writer()
    {
        var documentId = await SeedSchoolAsync(schoolId: 860, addressCount: 1);
        var otherDocumentId = await SeedSchoolAsync(schoolId: 861, addressCount: 1);
        long writerVersion;

        await using (var connection = await OpenDedicatedConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            writerVersion = await StampAsWriterAsync(connection, documentId);
            await InsertSchoolAddressAsync(connection, otherDocumentId, 9, "City-9");
            var otherAlone = await ReadDocumentVersionAsync(connection, otherDocumentId);
            otherAlone.Should().BeGreaterThan(writerVersion);

            // One statement over both documents is not the writer's own, so it stamps both.
            await ExecuteAsync(
                connection,
                """
                INSERT INTO "edfi"."SchoolAddress" ("Ordinal", "School_DocumentId", "City")
                VALUES (10, @documentId, 'City-10'), (10, @otherDocumentId, 'City-10');
                """,
                new NpgsqlParameter("documentId", documentId),
                new NpgsqlParameter("otherDocumentId", otherDocumentId)
            );
            (await ReadDocumentVersionAsync(connection, otherDocumentId)).Should().BeGreaterThan(otherAlone);
            await transaction.CommitAsync();
        }

        var after = await ReadStampsAsync(documentId);
        after.DocumentVersion.Should().BeGreaterThan(writerVersion);
        after.OwnerVersion.Should().Be(after.DocumentVersion);
        var otherAfter = await ReadStampsAsync(otherDocumentId);
        otherAfter.OwnerVersion.Should().Be(otherAfter.DocumentVersion);
    }

    [TestCase("COMMIT;")]
    [TestCase("ROLLBACK;")]
    public async Task It_stamps_sql_run_by_hand_after_the_transaction_of_a_writer_on_the_same_connection(
        string endOfWriter
    )
    {
        var documentId = await SeedSchoolAsync(schoolId: 870, addressCount: 1);

        await using var connection = await OpenDedicatedConnectionAsync();
        await ExecuteAsync(connection, "BEGIN;");
        await StampAsWriterAsync(connection, documentId);
        await InsertSchoolAddressAsync(connection, documentId, 8, "City-8");
        await ExecuteAsync(connection, endOfWriter);

        var before = await ReadStampsAsync(documentId);
        await InsertSchoolAddressAsync(connection, documentId, 9, "City-9");

        var after = await ReadStampsAsync(documentId);
        after.DocumentVersion.Should().BeGreaterThan(before.DocumentVersion);
        after.OwnerVersion.Should().Be(after.DocumentVersion);
    }

    [Test]
    public async Task It_stamps_again_after_a_rollback_to_a_savepoint_that_held_the_stamp_of_a_writer()
    {
        var documentId = await SeedSchoolAsync(schoolId: 875, addressCount: 1);
        var before = await ReadStampsAsync(documentId);

        await using (var connection = await OpenDedicatedConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await transaction.SaveAsync("before_writer");
            await StampAsWriterAsync(connection, documentId);
            await transaction.RollbackAsync("before_writer");

            await InsertSchoolAddressAsync(connection, documentId, 9, "City-9");
            await transaction.CommitAsync();
        }

        var after = await ReadStampsAsync(documentId);
        after.DocumentVersion.Should().BeGreaterThan(before.DocumentVersion);
        after.OwnerVersion.Should().Be(after.DocumentVersion);
    }

    [Test]
    public async Task It_gives_a_key_change_a_version_of_its_own_in_the_transaction_of_a_writer()
    {
        var documentId = await SeedSchoolAsync(schoolId: 880, addressCount: 1);
        long writerVersion;

        await using (var connection = await OpenDedicatedConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            writerVersion = await StampAsWriterAsync(connection, documentId);
            await ChangeSchoolIdAsync(connection, documentId, 1880);
            await transaction.CommitAsync();
        }

        var after = await ReadStampsAsync(documentId);
        after.DocumentVersion.Should().BeGreaterThan(writerVersion);
        after.OwnerVersion.Should().Be(after.DocumentVersion);
        (await ReadTrackedChangeVersionsAsync(documentId)).Should().Equal(after.DocumentVersion);
    }

    [Test]
    public async Task It_stamps_the_rows_removed_in_the_transaction_of_a_writer()
    {
        var documentId = await SeedSchoolAsync(schoolId: 885, addressCount: 2);
        long writerVersion;

        await using (var connection = await OpenDedicatedConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            writerVersion = await StampAsWriterAsync(connection, documentId);
            await ExecuteAsync(
                connection,
                """DELETE FROM "edfi"."SchoolAddress" WHERE "School_DocumentId" = @documentId AND "Ordinal" = 2;""",
                new NpgsqlParameter("documentId", documentId)
            );
            await transaction.CommitAsync();
        }

        var after = await ReadStampsAsync(documentId);
        after.DocumentVersion.Should().BeGreaterThan(writerVersion);
        after.OwnerVersion.Should().Be(after.DocumentVersion);
    }

    [Test]
    public async Task It_gives_a_tombstone_a_version_of_its_own_in_the_transaction_of_a_writer()
    {
        var documentId = await SeedSchoolAsync(schoolId: 890, addressCount: 2);
        long writerVersion;

        await using (var connection = await OpenDedicatedConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            writerVersion = await StampAsWriterAsync(connection, documentId);
            await ExecuteAsync(
                connection,
                """DELETE FROM "edfi"."School" WHERE "DocumentId" = @documentId;""",
                new NpgsqlParameter("documentId", documentId)
            );
            await ExecuteAsync(
                connection,
                """DELETE FROM "dms"."Document" WHERE "DocumentId" = @documentId;""",
                new NpgsqlParameter("documentId", documentId)
            );
            await transaction.CommitAsync();
        }

        (await ReadTrackedChangeVersionsAsync(documentId)).Should().Equal(writerVersion + 1);
    }

    /// <summary>
    /// Does what the write path does before it adds a document's rows: gives the document a version and
    /// announces it to the triggers.
    /// </summary>
    private static Task<long> StampAsWriterAsync(NpgsqlConnection connection, long documentId) =>
        ScalarAsync<long>(
            connection,
            $"""
            UPDATE "dms"."Document" SET "ContentVersion" = nextval('"dms"."ChangeVersionSequence"')
            WHERE "DocumentId" = @documentId
            RETURNING "ContentVersion",
                {PgsqlWriterStampMarker.BuildSet("\"DocumentId\"", "\"ContentVersion\"")};
            """,
            new NpgsqlParameter("documentId", documentId)
        );

    /// <summary>
    /// A connection of its own, outside the pool: a session-level setting must not reach another test
    /// through a pooled connection.
    /// </summary>
    private async Task<NpgsqlConnection> OpenDedicatedConnectionAsync()
    {
        var connectionString = new NpgsqlConnectionStringBuilder(_database.ConnectionString)
        {
            Pooling = false,
        }.ConnectionString;
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task SetSessionMarkerAsync(
        NpgsqlConnection connection,
        string? transaction,
        string document,
        string version
    )
    {
        if (transaction is not null)
        {
            await ExecuteAsync(
                connection,
                "SELECT set_config('dms.stamped_transaction', @value, false);",
                new NpgsqlParameter("value", transaction)
            );
        }

        await ExecuteAsync(
            connection,
            "SELECT set_config('dms.stamped_document', @value, false);",
            new NpgsqlParameter("value", document)
        );
        await ExecuteAsync(
            connection,
            "SELECT set_config('dms.stamped_version', @value, false);",
            new NpgsqlParameter("value", version)
        );
    }

    private async Task<long> SeedSchoolAsync(int schoolId, int addressCount)
    {
        await using var connection = await OpenDedicatedConnectionAsync();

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

    private static Task ChangeAddressCityAsync(NpgsqlConnection connection, long documentId, string suffix) =>
        ExecuteAsync(
            connection,
            """
            UPDATE "edfi"."SchoolAddress" SET "City" = left("City", 12) || '-' || @suffix
            WHERE "School_DocumentId" = @documentId AND "Ordinal" = 1;
            """,
            new NpgsqlParameter("suffix", suffix),
            new NpgsqlParameter("documentId", documentId)
        );

    /// <summary>
    /// Stamps the document, then runs a collection statement that finds the marker, and returns how often
    /// that firing read <c>dms.Document</c>: through an index, and by a sequential scan. Two unique
    /// indexes start with <c>DocumentId</c>, the primary key and
    /// <c>UX_Document_DocumentId_ResourceKeyId</c>, and the planner uses either. The counters are the
    /// transaction's own, so no other session shows in them. The root trigger's check needs a root
    /// column outside the identity, which this fixture lacks; the <c>ds-5.2</c> fixture covers it.
    /// </summary>
    private async Task<(
        long IndexScans,
        long SequentialScans
    )> ReadDocumentScansOfASkippedCollectionFiringAsync(long documentId)
    {
        const string IndexScans =
            """SELECT idx_scan FROM pg_stat_xact_user_tables WHERE schemaname = 'dms' AND relname = 'Document';""";
        const string SequentialScans =
            """SELECT seq_scan FROM pg_stat_xact_user_tables WHERE schemaname = 'dms' AND relname = 'Document';""";

        await using var connection = await OpenDedicatedConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await ChangeAddressCityAsync(connection, documentId, "stamp");
        var indexScansBefore = await ScalarAsync<long>(connection, IndexScans);
        var sequentialScansBefore = await ScalarAsync<long>(connection, SequentialScans);

        await ChangeAddressCityAsync(connection, documentId, "skip");

        return (
            await ScalarAsync<long>(connection, IndexScans) - indexScansBefore,
            await ScalarAsync<long>(connection, SequentialScans) - sequentialScansBefore
        );
    }

    private static Task ChangeSchoolIdAsync(NpgsqlConnection connection, long documentId, int schoolId) =>
        ExecuteAsync(
            connection,
            """UPDATE "edfi"."School" SET "SchoolId" = @schoolId WHERE "DocumentId" = @documentId;""",
            new NpgsqlParameter("schoolId", schoolId),
            new NpgsqlParameter("documentId", documentId)
        );

    private static async Task<long> InsertDocumentAsync(
        NpgsqlConnection connection,
        string projectName,
        string resourceName
    )
    {
        return await ScalarAsync<long>(
            connection,
            """
            INSERT INTO "dms"."Document" ("DocumentUuid", "ResourceKeyId")
            SELECT @documentUuid, "ResourceKeyId"
            FROM "dms"."ResourceKey"
            WHERE "ProjectName" = @projectName AND "ResourceName" = @resourceName
            RETURNING "DocumentId";
            """,
            new NpgsqlParameter("documentUuid", Guid.NewGuid()),
            new NpgsqlParameter("projectName", projectName),
            new NpgsqlParameter("resourceName", resourceName)
        );
    }

    private static Task InsertSchoolAsync(NpgsqlConnection connection, long documentId, int schoolId) =>
        ExecuteAsync(
            connection,
            """INSERT INTO "edfi"."School" ("DocumentId", "SchoolId") VALUES (@documentId, @schoolId);""",
            new NpgsqlParameter("documentId", documentId),
            new NpgsqlParameter("schoolId", schoolId)
        );

    private static Task InsertSchoolExtensionAsync(
        NpgsqlConnection connection,
        long documentId,
        string campusCode
    ) =>
        ExecuteAsync(
            connection,
            """INSERT INTO "sample"."SchoolExtension" ("DocumentId", "CampusCode") VALUES (@documentId, @campusCode);""",
            new NpgsqlParameter("documentId", documentId),
            new NpgsqlParameter("campusCode", campusCode)
        );

    private static Task<long> InsertSchoolAddressAsync(
        NpgsqlConnection connection,
        long schoolDocumentId,
        int ordinal,
        string city
    ) =>
        ScalarAsync<long>(
            connection,
            """
            INSERT INTO "edfi"."SchoolAddress" ("Ordinal", "School_DocumentId", "City")
            VALUES (@ordinal, @schoolDocumentId, @city)
            RETURNING "CollectionItemId";
            """,
            new NpgsqlParameter("ordinal", ordinal),
            new NpgsqlParameter("schoolDocumentId", schoolDocumentId),
            new NpgsqlParameter("city", city)
        );

    private static Task InsertSchoolAddressPeriodAsync(
        NpgsqlConnection connection,
        long parentCollectionItemId,
        long schoolDocumentId,
        int ordinal,
        string periodName
    ) =>
        ExecuteAsync(
            connection,
            """
            INSERT INTO "edfi"."SchoolAddressPeriod" ("Ordinal", "ParentCollectionItemId", "School_DocumentId", "PeriodName")
            VALUES (@ordinal, @parentCollectionItemId, @schoolDocumentId, @periodName);
            """,
            new NpgsqlParameter("ordinal", ordinal),
            new NpgsqlParameter("parentCollectionItemId", parentCollectionItemId),
            new NpgsqlParameter("schoolDocumentId", schoolDocumentId),
            new NpgsqlParameter("periodName", periodName)
        );

    private static Task InsertSchoolExtensionAddressAsync(
        NpgsqlConnection connection,
        long baseCollectionItemId,
        long schoolDocumentId,
        string zone
    ) =>
        ExecuteAsync(
            connection,
            """
            INSERT INTO "sample"."SchoolExtensionAddress" ("BaseCollectionItemId", "School_DocumentId", "Zone")
            VALUES (@baseCollectionItemId, @schoolDocumentId, @zone);
            """,
            new NpgsqlParameter("baseCollectionItemId", baseCollectionItemId),
            new NpgsqlParameter("schoolDocumentId", schoolDocumentId),
            new NpgsqlParameter("zone", zone)
        );

    /// <summary>
    /// The last version the sequence handed out. Sequence state is not transactional, so the value is
    /// current inside an open transaction too.
    /// </summary>
    private async Task<long> ReadAllocatedVersionAsync()
    {
        await using var connection = await OpenDedicatedConnectionAsync();
        return await ReadAllocatedVersionAsync(connection);
    }

    private static Task<long> ReadAllocatedVersionAsync(NpgsqlConnection connection) =>
        ScalarAsync<long>(
            connection,
            """SELECT CASE WHEN is_called THEN last_value ELSE last_value - 1 END FROM "dms"."ChangeVersionSequence";"""
        );

    private static Task<long> ReadDocumentVersionAsync(NpgsqlConnection connection, long documentId) =>
        ScalarAsync<long>(
            connection,
            """SELECT "ContentVersion" FROM "dms"."Document" WHERE "DocumentId" = @documentId;""",
            new NpgsqlParameter("documentId", documentId)
        );

    private static Task<long> CountSchoolsWhoseVersionDiffersAsync(NpgsqlConnection connection) =>
        ScalarAsync<long>(
            connection,
            """
            SELECT COUNT(*)
            FROM "edfi"."School" school
            INNER JOIN "dms"."Document" doc ON doc."DocumentId" = school."DocumentId"
            WHERE school."ContentVersion" <> doc."ContentVersion";
            """
        );

    private async Task<long> ReadRequiredProjectionVersionAsync(long documentId)
    {
        return await _database.ExecuteScalarAsync<long>(
            """SELECT "RequiredContentVersion" FROM "dms"."DocumentProjectionWork" WHERE "DocumentId" = @documentId;""",
            new NpgsqlParameter("documentId", documentId)
        );
    }

    private async Task<IReadOnlyList<long>> ReadTrackedChangeVersionsAsync(long documentId)
    {
        var rows = await _database.QueryRowsAsync(
            """
            SELECT "ChangeVersion" FROM "tracked_changes_edfi"."School"
            WHERE "DocumentId" = @documentId
            ORDER BY "ChangeVersion";
            """,
            new NpgsqlParameter("documentId", documentId)
        );
        return [.. rows.Select(row => Convert.ToInt64(row["ChangeVersion"]))];
    }

    private async Task<Stamps> ReadStampsAsync(long documentId)
    {
        var row = (
            await _database.QueryRowsAsync(
                """
                SELECT
                    doc."ContentVersion" AS "DocumentVersion",
                    school."ContentVersion" AS "OwnerVersion",
                    school."ContentLastModifiedAt" AS "OwnerLastModifiedAt",
                    school."ContentCreatedAt" AS "OwnerCreatedAt"
                FROM "dms"."Document" doc
                INNER JOIN "edfi"."School" school ON school."DocumentId" = doc."DocumentId"
                WHERE doc."DocumentId" = @documentId;
                """,
                new NpgsqlParameter("documentId", documentId)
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
        NpgsqlConnection connection,
        string sql,
        params NpgsqlParameter[] parameters
    )
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(
        NpgsqlConnection connection,
        string sql,
        params NpgsqlParameter[] parameters
    )
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddRange(parameters);
        var result = await command.ExecuteScalarAsync();
        return (T)Convert.ChangeType(result!, typeof(T));
    }

    private sealed record Stamps(
        long DocumentVersion,
        long OwnerVersion,
        DateTime OwnerLastModifiedAt,
        DateTime OwnerCreatedAt
    );
}
