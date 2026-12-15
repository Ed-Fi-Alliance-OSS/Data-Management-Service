// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Globalization;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using EdFi.DataManagementService.Core.External.Model;
using FluentAssertions;
using Npgsql;
using NUnit.Framework;
using static EdFi.DataManagementService.Backend.DescriptorReadHandler;

namespace EdFi.DataManagementService.Backend.Postgresql.Tests.Integration;

/// <summary>
/// The PostgreSQL descriptor page batch selects its page once and carries the selected ids in the
/// transaction-local setting <c>dms.page_keyset</c>. These run the real batch, for both row projections,
/// in transactions the test owns: several pages in one transaction each read only their own page, the
/// setting never outlives its transaction on a pooled connection, the batch writes nothing to the
/// catalog, and it runs on a read-only transaction.
/// </summary>
[TestFixture]
[NonParallelizable]
[Category("DatabaseIntegration")]
[Category("PostgresqlIntegration")]
public class Given_A_Postgresql_Descriptor_Page_On_The_Transaction_Local_Carrier
{
    private const string FixtureRelativePath = "src/dms/backend/Fixtures/authoritative/ds-5.2";
    private const int MaximumPageSize = 500;
    private const string LeadingMarker = "-- Descriptor acquisition: leading document versions";
    private const string BoundaryMarker = "-- Descriptor page selection boundary";
    private const string CarrierSql = "SELECT current_setting('dms.page_keyset', true);";

    private static readonly string[] FenceColumns = ["DocumentId", "ContentVersion"];

    private static readonly string[] CandidateOwnerColumns =
    [
        "DocumentId",
        "DocumentUuid",
        "ContentVersion",
        "ContentLastModifiedAt",
        "ResourceKeyId",
        "Namespace",
        "CodeValue",
    ];

    private static readonly string[] FullRowOwnerColumns =
    [
        .. CandidateOwnerColumns,
        "ShortDescription",
        "Description",
        "EffectiveBeginDate",
        "EffectiveEndDate",
    ];

    /// <summary>
    /// The page table prelude the descriptor batch ran before this change, kept as the control that the
    /// catalog and read-only assertions below can detect what they claim to rule out.
    /// </summary>
    private const string PageTablePrelude = """
        DROP TABLE IF EXISTS "descriptor_page";
        CREATE TEMP TABLE "descriptor_page" ("DocumentId" bigint PRIMARY KEY) ON COMMIT DROP;
        """;

    private static readonly QualifiedResourceName SchoolTypeDescriptorResource = new(
        "Ed-Fi",
        "SchoolTypeDescriptor"
    );

    private static readonly DescriptorReadSeed[] Seeds =
    [
        .. Enumerable
            .Range(1, 5)
            .Select(static index => new DescriptorReadSeed(
                DocumentUuid: new DocumentUuid(Guid.Parse($"30000000-0000-0000-0000-0000000003{index:D2}")),
                Namespace: "uri://ed-fi.org/SchoolTypeDescriptor/Carrier",
                CodeValue: $"Carrier{index}",
                ShortDescription: $"Carrier {index}"
            )),
    ];

    private PostgresqlGeneratedDdlTestDatabase _database = null!;
    private MappingSet _mappingSet = null!;
    private long[] _documentIds = [];
    private IReadOnlyDictionary<long, long> _contentVersionsByDocumentId = null!;

    public static IEnumerable<string> Projections => ["candidate", "full-row"];

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        var fixture = PostgresqlGeneratedDdlFixtureLoader.LoadFromRepositoryRelativePath(FixtureRelativePath);
        _mappingSet = fixture.MappingSet;
        _database = await PostgresqlGeneratedDdlTestDatabase.CreateProvisionedAsync(fixture.GeneratedDdl);

        List<long> documentIds = [];
        foreach (var seed in Seeds)
        {
            documentIds.Add(
                await PostgresqlDescriptorReadTestSupport.SeedDescriptorAsync(
                    _database,
                    _mappingSet,
                    SchoolTypeDescriptorResource,
                    seed
                )
            );
        }
        _documentIds = [.. documentIds.Order()];

        var rows = await _database.QueryRowsAsync(
            """SELECT "DocumentId", "ContentVersion" FROM "dms"."Descriptor";"""
        );
        _contentVersionsByDocumentId = rows.ToDictionary(
            static row => Convert.ToInt64(row["DocumentId"], CultureInfo.InvariantCulture),
            static row => Convert.ToInt64(row["ContentVersion"], CultureInfo.InvariantCulture)
        );
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_database is not null)
        {
            await _database.DisposeAsync();
            _database = null!;
        }
    }

    /// <summary>
    /// Measured as a delta inside the transaction: the transaction-level view also reports this
    /// backend's counts that are not yet flushed, such as the fixture's own setup.
    /// </summary>
    [Test]
    public async Task It_writes_nothing_to_the_catalog_for_any_descriptor_page_shape_or_projection()
    {
        await using var connection = new NpgsqlConnection(_database.ConnectionString);
        await connection.OpenAsync();

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var before = await CatalogWritesAsync(connection, transaction);
            await RunEveryShapeAndProjectionAsync(connection, transaction);
            (await CatalogWritesAsync(connection, transaction)).Should().Be(before);
            await transaction.RollbackAsync();
        }

        await using var control = await connection.BeginTransactionAsync();
        var controlBefore = await CatalogWritesAsync(connection, control);
        await ExecuteSqlAsync(connection, PageTablePrelude, control);
        (await CatalogWritesAsync(connection, control))
            .Should()
            .BeGreaterThan(controlBefore, "the control proves the counters see a page table");
        await control.RollbackAsync();
    }

    [TestCaseSource(nameof(Projections))]
    public async Task It_reads_each_descriptor_page_s_own_ids_when_several_run_in_one_transaction(
        string projection
    )
    {
        await using var connection = new NpgsqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // A zero-limit or empty page that read the previous page's carrier would return that page's
        // fence ids and owner rows instead of none.
        var first = await ExecuteAsync(connection, transaction, Page(limit: 2, offset: 1), projection);
        var zeroLimit = await ExecuteAsync(connection, transaction, Page(limit: 0, offset: 0), projection);
        var second = await ExecuteAsync(connection, transaction, Page(limit: 2, offset: 3), projection);
        var pastTheEnd = await ExecuteAsync(connection, transaction, Page(limit: 2, offset: 100), projection);
        await transaction.CommitAsync();

        AssertPage(first, _documentIds[1..3], _documentIds[2]);
        AssertPage(zeroLimit, [], null);
        AssertPage(second, _documentIds[3..5], _documentIds[4]);
        AssertPage(pastTheEnd, [], null);
    }

    [Test]
    public async Task It_leaves_no_page_keyset_on_a_pooled_connection_after_commit_failure_or_an_empty_page()
    {
        var pooled = new NpgsqlConnectionStringBuilder(_database.ConnectionString)
        {
            ApplicationName = "descriptor-page-keyset-pooled-" + Guid.NewGuid().ToString("N"),
            Pooling = true,
            MinPoolSize = 0,
            MaxPoolSize = 1,
            NoResetOnClose = true,
        }.ConnectionString;
        await using var dataSource = NpgsqlDataSource.Create(pooled);
        int? backendProcessId = null;

        async Task<string?> CarrierAfterAsync(Func<NpgsqlConnection, Task> act)
        {
            await using (var connection = await dataSource.OpenConnectionAsync())
            {
                await act(connection);
            }

            await using var reused = await dataSource.OpenConnectionAsync();
            backendProcessId ??= reused.ProcessID;
            reused.ProcessID.Should().Be(backendProcessId.Value, "the pool holds one physical connection");
            await using var command = new NpgsqlCommand(CarrierSql, reused);
            return (string?)await command.ExecuteScalarAsync();
        }

        var afterCommit = await CarrierAfterAsync(async connection =>
        {
            await using var transaction = await connection.BeginTransactionAsync();
            AssertPage(
                await ExecuteAsync(connection, transaction, Page(limit: 2, offset: 0), "full-row"),
                _documentIds[..2],
                _documentIds[1]
            );
            await transaction.CommitAsync();
        });

        var afterFailure = await CarrierAfterAsync(async connection =>
        {
            await using var transaction = await connection.BeginTransactionAsync();

            // The boundary statement has already set the carrier when the batch fails.
            var act = () =>
                ExecuteAsync(connection, transaction, Page(limit: 2, offset: 0), "full-row", commandText =>
                {
                    Occurrences(commandText, LeadingMarker).Should().Be(1);
                    var leading = commandText.IndexOf(LeadingMarker, StringComparison.Ordinal);
                    leading
                        .Should()
                        .BeGreaterThan(commandText.IndexOf(BoundaryMarker, StringComparison.Ordinal));
                    return commandText.Insert(leading, "SELECT 1 / 0;\n");
                });

            (await act.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("22012");
            await transaction.RollbackAsync();
        });

        var afterEmptyPage = await CarrierAfterAsync(async connection =>
        {
            await using var transaction = await connection.BeginTransactionAsync();
            AssertPage(
                await ExecuteAsync(connection, transaction, Page(limit: 2, offset: 100), "full-row"),
                [],
                null
            );
            await transaction.CommitAsync();
        });

        afterCommit.Should().BeEmpty();
        afterFailure.Should().BeEmpty();
        afterEmptyPage.Should().BeEmpty();
    }

    [Test]
    public async Task It_runs_every_descriptor_page_shape_and_projection_on_a_read_only_transaction()
    {
        var dedicated = new NpgsqlConnectionStringBuilder(_database.ConnectionString)
        {
            Pooling = false,
        }.ConnectionString;
        await using var connection = new NpgsqlConnection(dedicated);
        await connection.OpenAsync();
        await ExecuteSqlAsync(connection, "SET SESSION default_transaction_read_only = on;");

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await using var show = new NpgsqlCommand("SHOW transaction_read_only;", connection, transaction);
            ((string?)await show.ExecuteScalarAsync()).Should().Be("on");

            await RunEveryShapeAndProjectionAsync(connection, transaction);
            await transaction.CommitAsync();
        }

        await using var control = await connection.BeginTransactionAsync();
        var act = () => ExecuteSqlAsync(connection, PageTablePrelude, control);
        (await act.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("25006");
    }

    /// <summary>
    /// Every page shape under both projections: a non-empty, an empty and a zero-limit page with a total
    /// count, a <c>ContentVersion</c>-anchored page whose boundary is the highest selected version, and
    /// an anchored zero-limit page with a total count that follows it and must clear its ids.
    /// </summary>
    private async Task RunEveryShapeAndProjectionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction
    )
    {
        long[] anchoredPage =
        [
            .. _documentIds
                .OrderBy(id => _contentVersionsByDocumentId[id])
                .ThenBy(static id => id)
                .Take(2)
                .Order(),
        ];

        foreach (var projection in Projections)
        {
            AssertPage(
                await ExecuteAsync(
                    connection,
                    transaction,
                    Page(limit: 2, offset: 1, totalCount: true),
                    projection
                ),
                _documentIds[1..3],
                _documentIds[2],
                expectedTotalCount: _documentIds.Length
            );
            AssertPage(
                await ExecuteAsync(
                    connection,
                    transaction,
                    Page(limit: 2, offset: 100, totalCount: true),
                    projection
                ),
                [],
                null,
                expectedTotalCount: _documentIds.Length
            );
            AssertPage(
                await ExecuteAsync(
                    connection,
                    transaction,
                    Page(limit: 0, offset: 0, totalCount: true),
                    projection
                ),
                [],
                null,
                expectedTotalCount: _documentIds.Length
            );
            AssertPage(
                await ExecuteAsync(
                    connection,
                    transaction,
                    Page(limit: 2, offset: 0, orderingMode: PageOrderingMode.ContentVersion),
                    projection
                ),
                anchoredPage,
                anchoredPage.Max(id => _contentVersionsByDocumentId[id])
            );
            AssertPage(
                await ExecuteAsync(
                    connection,
                    transaction,
                    Page(
                        limit: 0,
                        offset: 0,
                        totalCount: true,
                        orderingMode: PageOrderingMode.ContentVersion
                    ),
                    projection
                ),
                [],
                null,
                expectedTotalCount: _documentIds.Length
            );
        }
    }

    private PageKeysetSpec.Query Page(
        int limit,
        int offset,
        bool totalCount = false,
        PageOrderingMode orderingMode = PageOrderingMode.DocumentId
    ) =>
        new DescriptorQueryPageKeysetPlanner(SqlDialect.Pgsql).Plan(
            _mappingSet,
            SchoolTypeDescriptorResource,
            DescriptorQueryRequestPreprocessor.Preprocess(_mappingSet, SchoolTypeDescriptorResource, []),
            new CollectionPaging.Traditional(
                new PaginationParameters(
                    Limit: limit,
                    Offset: offset,
                    TotalCount: totalCount,
                    MaximumPageSize: MaximumPageSize
                )
            ),
            orderingMode: orderingMode
        );

    private sealed record DescriptorPageBatch(
        long? TotalCount,
        long? HighestSelectedAnchor,
        long[] LeadingDocumentIds,
        long[] OwnerDocumentIds,
        long[] TrailingDocumentIds
    );

    /// <summary>
    /// Runs the production descriptor page command, bound by the session command factory the backend
    /// uses, and reads every result set it returns. Each result set's columns are checked against its
    /// position, empty sets included, so a fence and the owner rows cannot trade places unnoticed.
    /// </summary>
    private static async Task<DescriptorPageBatch> ExecuteAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PageKeysetSpec.Query plannedQuery,
        string projection,
        Func<string, string>? rewriteCommandText = null
    )
    {
        bool fullRow = projection == "full-row";
        var command = BuildQueryCommand(
            SqlDialect.Pgsql,
            plannedQuery,
            fullRow ? DescriptorRowProjection.FullRow : DescriptorRowProjection.CandidateMetadata
        );
        await using var dbCommand = SessionRelationalCommandFactory.CreateCommand(
            connection,
            transaction,
            command
        );
        if (rewriteCommandText is not null)
        {
            dbCommand.CommandText = rewriteCommandText(command.CommandText);
        }

        List<(string[] Columns, List<long?> Values)> resultSets = [];
        await using (var reader = await dbCommand.ExecuteReaderAsync())
        {
            do
            {
                string[] columns = [.. Enumerable.Range(0, reader.FieldCount).Select(reader.GetName)];
                List<long?> values = [];
                while (await reader.ReadAsync())
                {
                    values.Add(
                        await reader.IsDBNullAsync(0)
                            ? null
                            : Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture)
                    );
                }
                resultSets.Add((columns, values));
            } while (await reader.NextResultAsync());
        }

        bool counted = plannedQuery.Plan.TotalCountSql is not null;
        resultSets
            .Should()
            .HaveCount(counted ? 5 : 4, "count (if planned), boundary, leading, owner, trailing");
        if (counted)
        {
            resultSets[0].Columns.Should().ContainSingle("the count is one column");
            resultSets[0].Values.Should().ContainSingle("the count is one row");
        }
        var sets = counted ? resultSets[1..] : resultSets;
        sets[0].Columns.Should().Equal("HighestSelectedAnchor");
        sets[0].Values.Should().ContainSingle("the boundary is one row for any selection");
        sets[1].Columns.Should().Equal(FenceColumns, "the leading fence reads document versions");
        sets[2].Columns.Should().Equal(fullRow ? FullRowOwnerColumns : CandidateOwnerColumns);
        sets[3].Columns.Should().Equal(FenceColumns, "the trailing fence reads document versions");

        return new DescriptorPageBatch(
            counted ? resultSets[0].Values[0] : null,
            sets[0].Values[0],
            [.. sets[1].Values.Select(static id => id!.Value)],
            [.. sets[2].Values.Select(static id => id!.Value)],
            [.. sets[3].Values.Select(static id => id!.Value)]
        );
    }

    private static void AssertPage(
        DescriptorPageBatch batch,
        long[] expectedDocumentIds,
        long? expectedHighestSelectedAnchor,
        long? expectedTotalCount = null
    )
    {
        batch.TotalCount.Should().Be(expectedTotalCount);
        batch.HighestSelectedAnchor.Should().Be(expectedHighestSelectedAnchor);
        batch.LeadingDocumentIds.Should().Equal(expectedDocumentIds);
        batch.OwnerDocumentIds.Should().Equal(expectedDocumentIds);
        batch.TrailingDocumentIds.Should().Equal(expectedDocumentIds);
    }

    private static async Task<long> CatalogWritesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction
    )
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT COALESCE(sum(n_tup_ins + n_tup_upd + n_tup_del), 0)::bigint
            FROM pg_stat_xact_sys_tables
            WHERE relname IN ('pg_class', 'pg_attribute', 'pg_type', 'pg_depend', 'pg_index', 'pg_constraint', 'pg_statistic');
            """,
            connection,
            transaction
        );

        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static int Occurrences(string text, string value)
    {
        int count = 0;
        for (
            int index = text.IndexOf(value, StringComparison.Ordinal);
            index >= 0;
            index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal)
        )
        {
            count++;
        }
        return count;
    }

    private static async Task ExecuteSqlAsync(
        NpgsqlConnection connection,
        string sql,
        NpgsqlTransaction? transaction = null
    )
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync();
    }
}
