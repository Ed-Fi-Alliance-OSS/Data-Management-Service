// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Globalization;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Core.External.Model;
using FluentAssertions;
using Npgsql;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Postgresql.Tests.Integration;

/// <summary>
/// PostgreSQL hydration carries a query keyset's selected ids in the transaction-local setting
/// <c>dms.page_keyset</c> instead of a temp table. These run the real batches: several keysets in one
/// transaction each read only their own page, the setting never outlives its transaction on a pooled
/// connection, the batches write nothing to the catalog, and they run on a read-only transaction.
/// </summary>
[TestFixture]
[NonParallelizable]
public class Given_Postgresql_Page_Keysets_On_The_Transaction_Local_Carrier
{
    private const string TestSchema = "hydcarrier";
    private const long FirstDocumentId = 9_401_001L;
    private const int DocumentCount = 30;

    /// <summary>
    /// The keyset prelude PostgreSQL hydration ran before this change, kept as the control that the
    /// catalog and read-only assertions below can detect what they claim to rule out.
    /// </summary>
    private const string TempTablePrelude = """
        DROP TABLE IF EXISTS "page";
        CREATE TEMP TABLE "page" ("DocumentId" bigint PRIMARY KEY, "Ordinal" int NULL) ON COMMIT DROP;
        """;

    private static readonly long[] _documentIds =
    [
        .. Enumerable.Range(0, DocumentCount).Select(static index => FirstDocumentId + index),
    ];

    private NpgsqlDataSource _dataSource = null!;
    private ResourceReadPlan _plan = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dataSource = NpgsqlDataSource.Create(Configuration.DatabaseConnectionString);
        _plan = HydrationTestHelper.BuildSchoolReadPlan(TestSchema, SqlDialect.Pgsql);

        await using var connection = await _dataSource.OpenConnectionAsync();
        var ids = string.Join(", ", _documentIds);
        var documents = string.Join(
            ",\n",
            _documentIds.Select(static id => $"({id}, '{Guid.NewGuid()}', {id % 1000})")
        );
        var schools = string.Join(",\n", _documentIds.Select(static id => $"({id}, {id % 100000})"));
        var addresses = string.Join(
            ",\n",
            _documentIds.Select(static id => $"({id + 1_000_000}, {id}, 0, 'City {id}')")
        );

        await ExecuteSql(
            connection,
            $"""
            DROP SCHEMA IF EXISTS {TestSchema} CASCADE;
            CREATE SCHEMA {TestSchema};
            CREATE SCHEMA IF NOT EXISTS dms;

            CREATE TABLE IF NOT EXISTS dms."Document" (
                "DocumentId" bigint PRIMARY KEY,
                "DocumentUuid" uuid NOT NULL,
                "ResourceKeyId" smallint NOT NULL DEFAULT 0,
                "ContentVersion" bigint NOT NULL DEFAULT 1
            );

            CREATE TABLE {TestSchema}."School" (
                "DocumentId" bigint PRIMARY KEY,
                "ContentVersion" bigint NOT NULL DEFAULT 1,
                "ContentLastModifiedAt" timestamptz NOT NULL DEFAULT now(),
                "SchoolId" integer NOT NULL
            );

            CREATE TABLE {TestSchema}."SchoolAddress" (
                "CollectionItemId" bigint PRIMARY KEY,
                "School_DocumentId" bigint NOT NULL REFERENCES {TestSchema}."School"("DocumentId"),
                "Ordinal" integer NOT NULL,
                "City" varchar(100) NOT NULL
            );

            CREATE TABLE {TestSchema}."SchoolAddressPeriod" (
                "CollectionItemId" bigint PRIMARY KEY,
                "School_DocumentId" bigint NOT NULL,
                "ParentCollectionItemId" bigint NOT NULL REFERENCES {TestSchema}."SchoolAddress"("CollectionItemId"),
                "Ordinal" integer NOT NULL,
                "BeginDate" varchar(10) NOT NULL
            );

            DELETE FROM dms."Document" WHERE "DocumentId" IN ({ids});
            INSERT INTO dms."Document" ("DocumentId", "DocumentUuid", "ContentVersion") VALUES
            {documents};
            INSERT INTO {TestSchema}."School" ("DocumentId", "SchoolId") VALUES
            {schools};
            INSERT INTO {TestSchema}."SchoolAddress" ("CollectionItemId", "School_DocumentId", "Ordinal", "City") VALUES
            {addresses};
            """
        );
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_dataSource is not null)
        {
            await using var connection = await _dataSource.OpenConnectionAsync();
            await ExecuteSql(
                connection,
                $"""
                DROP SCHEMA IF EXISTS {TestSchema} CASCADE;
                DELETE FROM dms."Document" WHERE "DocumentId" IN ({string.Join(", ", _documentIds)});
                """
            );
            await _dataSource.DisposeAsync();
        }
    }

    [Test]
    public async Task It_reads_each_query_keyset_s_own_page_when_several_run_in_one_transaction()
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // After each query the page's highest selected key is reported and the carrier holds exactly that
        // page's ids, or '' for an empty page; a keyset temp table would leave the carrier unset (NULL).
        var page25 = await HydrateAsync(connection, transaction, Page(limit: 25, offset: 0));
        var afterPage25 = await CarrierAsync(connection, transaction);
        var zeroSize = await HydrateAsync(connection, transaction, Page(limit: 0, offset: 0));
        var afterZeroSize = await CarrierAsync(connection, transaction);
        var page1 = await HydrateAsync(connection, transaction, Page(limit: 1, offset: 7));
        var afterPage1 = await CarrierAsync(connection, transaction);
        var pastTheEnd = await HydrateAsync(connection, transaction, Page(limit: 25, offset: 1000));
        var afterPastTheEnd = await CarrierAsync(connection, transaction);

        await transaction.CommitAsync();

        AssertPage(page25, _documentIds[..25]);
        page25.HighestSelectedAnchor.Should().Be(_documentIds[24]);
        afterPage25.Should().Be(string.Join(',', _documentIds[..25]));

        AssertPage(zeroSize, []);
        zeroSize.HighestSelectedAnchor.Should().BeNull();
        afterZeroSize.Should().Be(string.Empty);

        AssertPage(page1, [_documentIds[7]]);
        page1.HighestSelectedAnchor.Should().Be(_documentIds[7]);
        afterPage1.Should().Be(_documentIds[7].ToString(CultureInfo.InvariantCulture));

        AssertPage(pastTheEnd, []);
        pastTheEnd.HighestSelectedAnchor.Should().BeNull();
        afterPastTheEnd.Should().Be(string.Empty);
    }

    [Test]
    public async Task It_reads_no_documents_for_an_empty_selected_page_after_a_query_keyset_in_one_transaction()
    {
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        var queryPage = await HydrateAsync(connection, transaction, Page(limit: 25, offset: 0));
        var afterQueryPage = await CarrierAsync(connection, transaction);
        var emptySelectedPage = await HydrateAsync(
            connection,
            transaction,
            new PageKeysetSpec.SelectedPage([])
        );
        var afterEmptySelectedPage = await CarrierAsync(connection, transaction);

        await transaction.CommitAsync();

        AssertPage(queryPage, _documentIds[..25]);
        afterQueryPage.Should().Be(string.Join(',', _documentIds[..25]));

        // The empty selected page reads its own empty array, not the query page's carrier, and leaves
        // that carrier as the query set it.
        emptySelectedPage.DocumentMetadata.Should().BeEmpty();
        emptySelectedPage.TableRowsInDependencyOrder.Should().NotBeEmpty();
        emptySelectedPage.TableRowsInDependencyOrder.Should().OnlyContain(rows => rows.Rows.Count == 0);
        afterEmptySelectedPage.Should().Be(afterQueryPage);
    }

    [Test]
    public async Task It_reads_a_selected_page_in_caller_order()
    {
        long[] callerOrder = [_documentIds[20], _documentIds[3], _documentIds[11]];
        await using var connection = await _dataSource.OpenConnectionAsync();

        var page = await HydrationExecutor.ExecuteAsync(
            connection,
            _plan,
            new PageKeysetSpec.SelectedPage(callerOrder),
            SqlDialect.Pgsql,
            CancellationToken.None
        );

        page.DocumentMetadata.Select(static metadata => metadata.DocumentId).Should().Equal(callerOrder);
    }

    [Test]
    public async Task It_leaves_no_page_keyset_on_a_pooled_connection_after_commit_failure_or_an_empty_page()
    {
        var pooled = new NpgsqlConnectionStringBuilder(Configuration.DatabaseConnectionString)
        {
            ApplicationName = "page-keyset-pooled-" + Guid.NewGuid().ToString("N"),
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
            await using var command = new NpgsqlCommand(
                "SELECT current_setting('dms.page_keyset', true);",
                reused
            );
            return (string?)await command.ExecuteScalarAsync();
        }

        var afterCommit = await CarrierAfterAsync(async connection =>
        {
            await using var transaction = await connection.BeginTransactionAsync();
            AssertPage(
                await HydrateAsync(connection, transaction, Page(limit: 25, offset: 0)),
                _documentIds[..25]
            );
            await transaction.CommitAsync();
        });

        var afterFailure = await CarrierAfterAsync(async connection =>
        {
            await using var transaction = await connection.BeginTransactionAsync();
            var keyset = Page(limit: 25, offset: 0);
            var batch = HydrationBatchBuilder.Build(_plan, keyset, SqlDialect.Pgsql);
            var selectingStatementEnd = batch.IndexOf("AS u(\"DocumentId\");", StringComparison.Ordinal);
            selectingStatementEnd.Should().BePositive();
            var failing = batch.Insert(
                selectingStatementEnd + "AS u(\"DocumentId\");".Length,
                "\nSELECT 1 / 0;"
            );
            await using var command = new NpgsqlCommand(failing, connection, transaction);
            HydrationBatchBuilder.AddParameters(command, keyset);

            var act = async () =>
            {
                await using var reader = await command.ExecuteReaderAsync();
                var resultSets = 1;

                while (await reader.NextResultAsync())
                {
                    resultSets++;
                }

                return resultSets;
            };

            (await act.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("22012");
            await transaction.RollbackAsync();
        });

        var afterEmptyPage = await CarrierAfterAsync(async connection =>
        {
            await using var transaction = await connection.BeginTransactionAsync();
            AssertPage(await HydrateAsync(connection, transaction, Page(limit: 0, offset: 0)), []);
            await transaction.CommitAsync();
        });

        afterCommit.Should().BeEmpty();
        afterFailure.Should().BeEmpty();
        afterEmptyPage.Should().BeEmpty();
    }

    /// <summary>
    /// Measured as a delta inside the transaction: since PostgreSQL 15 the transaction-level view also
    /// reports this backend's counts that are not yet flushed, such as the fixture's own setup DDL.
    /// </summary>
    [Test]
    public async Task It_writes_nothing_to_the_catalog_for_the_resource_candidate_and_fallback_batches()
    {
        await using var connection = await _dataSource.OpenConnectionAsync();

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var before = await CatalogInsertsAsync(connection, transaction);
            await RunAllBatchKindsAsync(connection, transaction);
            (await CatalogInsertsAsync(connection, transaction)).Should().Be(before);
            await transaction.RollbackAsync();
        }

        await using (var control = await connection.BeginTransactionAsync())
        {
            var before = await CatalogInsertsAsync(connection, control);
            await ExecuteSql(connection, TempTablePrelude, control);
            (await CatalogInsertsAsync(connection, control))
                .Should()
                .BeGreaterThan(before, "the control proves the counters see a keyset temp table");
            await control.RollbackAsync();
        }
    }

    [Test]
    public async Task It_runs_every_batch_kind_on_a_read_only_transaction()
    {
        var dedicated = new NpgsqlConnectionStringBuilder(Configuration.DatabaseConnectionString)
        {
            Pooling = false,
        }.ConnectionString;
        await using var connection = new NpgsqlConnection(dedicated);
        await connection.OpenAsync();
        await ExecuteSql(connection, "SET SESSION default_transaction_read_only = on;");

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await using var show = new NpgsqlCommand("SHOW transaction_read_only;", connection, transaction);
            ((string?)await show.ExecuteScalarAsync()).Should().Be("on");

            await RunAllBatchKindsAsync(connection, transaction);
            await transaction.CommitAsync();
        }

        await using var control = await connection.BeginTransactionAsync();
        var act = () => ExecuteSql(connection, TempTablePrelude, control);
        (await act.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("25006");
    }

    private async Task RunAllBatchKindsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        AssertPage(
            await HydrateAsync(connection, transaction, Page(limit: 25, offset: 0)),
            _documentIds[..25]
        );
        (await ReadCandidatesAsync(connection, transaction, Page(limit: 25, offset: 5)))
            .Should()
            .Equal(_documentIds[5..30]);
        AssertPage(
            await HydrateAsync(
                connection,
                transaction,
                new PageKeysetSpec.SelectedPage([_documentIds[2], _documentIds[1]])
            ),
            [_documentIds[2], _documentIds[1]]
        );
    }

    private Task<HydratedPage> HydrateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PageKeysetSpec keyset
    ) =>
        HydrationExecutor.ExecuteAsync(
            connection,
            _plan,
            keyset,
            SqlDialect.Pgsql,
            transaction,
            CancellationToken.None
        );

    /// <summary>
    /// Runs the read-acceleration candidate batch the way the repository binds it, returning the
    /// candidate document ids from its metadata result set.
    /// </summary>
    private async Task<IReadOnlyList<long>> ReadCandidatesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PageKeysetSpec.Query keyset
    )
    {
        await using var command = new NpgsqlCommand(
            HydrationBatchBuilder.BuildCandidateMetadataBatch(_plan, keyset, SqlDialect.Pgsql),
            connection,
            transaction
        );
        HydrationBatchBuilder.AddParameters(command, keyset);

        await using var reader = await command.ExecuteReaderAsync();
        (await reader.NextResultAsync()).Should().BeTrue("the metadata follows the selected keys");
        List<long> documentIds = [];

        while (await reader.ReadAsync())
        {
            documentIds.Add(reader.GetInt64(0));
        }

        return [.. documentIds.Order()];
    }

    private static async Task<string?> CarrierAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction
    )
    {
        await using var command = new NpgsqlCommand(
            "SELECT current_setting('dms.page_keyset', true);",
            connection,
            transaction
        );

        // An unset carrier reads as NULL.
        return await command.ExecuteScalarAsync() is string carrier ? carrier : null;
    }

    private static async Task<long> CatalogInsertsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction
    )
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT COALESCE(sum(n_tup_ins), 0)::bigint
            FROM pg_stat_xact_sys_tables
            WHERE relname IN ('pg_class', 'pg_attribute', 'pg_type', 'pg_depend', 'pg_index', 'pg_constraint', 'pg_statistic');
            """,
            connection,
            transaction
        );

        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static void AssertPage(HydratedPage page, IReadOnlyList<long> expectedDocumentIds)
    {
        page.DocumentMetadata.Select(static metadata => metadata.DocumentId)
            .Should()
            .Equal(expectedDocumentIds);
        page.TableRowsInDependencyOrder[0]
            .Rows.Select(static row => (long)row[0]!)
            .Should()
            .BeEquivalentTo(expectedDocumentIds);
        page.TableRowsInDependencyOrder[1]
            .Rows.Select(static row => (long)row[1]!)
            .Should()
            .BeEquivalentTo(expectedDocumentIds);
    }

    private static PageKeysetSpec.Query Page(long limit, long offset) =>
        new(
            new PageDocumentIdSqlPlan(
                PageDocumentIdSql: $"""
                SELECT "DocumentId" FROM {TestSchema}."School"
                ORDER BY "DocumentId"
                LIMIT @limit OFFSET @offset
                """,
                TotalCountSql: null,
                PageParametersInOrder:
                [
                    new QuerySqlParameter(QuerySqlParameterRole.Offset, "offset"),
                    new QuerySqlParameter(QuerySqlParameterRole.Limit, "limit"),
                ],
                TotalCountParametersInOrder: null
            ),
            new Dictionary<string, object?> { ["offset"] = offset, ["limit"] = limit },
            PageOrderingMode.DocumentId
        );

    private static async Task ExecuteSql(
        NpgsqlConnection connection,
        string sql,
        NpgsqlTransaction? transaction = null
    )
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync();
    }
}
