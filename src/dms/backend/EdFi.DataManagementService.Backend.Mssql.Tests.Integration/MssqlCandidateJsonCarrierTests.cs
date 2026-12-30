// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using EdFi.DataManagementService.Core.External.Model;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Mssql.Tests.Integration;

/// <summary>
/// Runs the SQL Server read-acceleration candidate command, as the repository builds and binds it, against
/// SQL Server. The page is selected into the JSON batch variable <c>@page_keyset</c>; the command returns
/// the selected keys read back from that carrier, the optional total count, and the metadata of the
/// selected documents in <c>DocumentId</c> order.
/// </summary>
[TestFixture]
[Category(MssqlCiShards.Shard2)]
public class Given_A_Mssql_Candidate_Metadata_Batch_On_A_Json_Carrier
{
    private const string TestSchema = "candjson";
    private const string FillStatementEnd = "FOR JSON PATH);";
    private const string CarrierProbe =
        "\nSELECT CASE WHEN @page_keyset IS NULL THEN N'<null>' ELSE @page_keyset END;";

    private const string DeleteEverySelectedRow = """

        DELETE FROM candjson.School;
        DELETE FROM dms.Document;
        """;

    /// <summary>
    /// Sparse ids whose content versions run counter to them, so an anchored page is not the id page.
    /// </summary>
    private static readonly (
        long DocumentId,
        Guid DocumentUuid,
        long ContentVersion,
        int SchoolId
    )[] _documents =
    [
        (501L, Guid.Parse("22222222-8888-8888-8888-222222222222"), 73L, 910001),
        (509L, Guid.Parse("33333333-9999-9999-9999-333333333333"), 61L, 910002),
        (517L, Guid.Parse("44444444-aaaa-aaaa-aaaa-444444444444"), 67L, 910003),
    ];

    private string _databaseName = null!;
    private string _connectionString = null!;
    private ResourceReadPlan _plan = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        if (!MssqlTestDatabaseHelper.IsConfigured())
        {
            Assert.Ignore("MSSQL connection string not configured.");
        }

        _databaseName = MssqlTestDatabaseHelper.GenerateUniqueDatabaseName();
        MssqlTestDatabaseHelper.CreateDatabase(_databaseName);
        _connectionString = MssqlTestDatabaseHelper.BuildConnectionString(_databaseName);
        _plan = HydrationTestHelper.BuildSchoolReadPlan(TestSchema, SqlDialect.Mssql);

        await ExecuteSql(
            """
            IF NOT EXISTS (SELECT * FROM sys.schemas WHERE name = 'dms') EXEC('CREATE SCHEMA [dms]');
            IF NOT EXISTS (SELECT * FROM sys.schemas WHERE name = 'candjson') EXEC('CREATE SCHEMA [candjson]');

            CREATE TABLE dms.Document (
                DocumentId bigint PRIMARY KEY,
                DocumentUuid uniqueidentifier NOT NULL,
                ResourceKeyId smallint NOT NULL DEFAULT 7,
                ContentVersion bigint NOT NULL
            );

            CREATE TABLE candjson.School (
                DocumentId bigint PRIMARY KEY,
                ContentVersion bigint NOT NULL,
                ContentLastModifiedAt datetime2(7) NOT NULL,
                SchoolId int NOT NULL
            );

            -- Read only by the hydration batch the collision case also runs; left empty.
            CREATE TABLE candjson.SchoolAddress (
                CollectionItemId bigint PRIMARY KEY NONCLUSTERED,
                School_DocumentId bigint NOT NULL REFERENCES candjson.School(DocumentId),
                Ordinal int NOT NULL,
                City varchar(100) NOT NULL,
                UNIQUE CLUSTERED (School_DocumentId, Ordinal)
            );

            CREATE TABLE candjson.SchoolAddressPeriod (
                CollectionItemId bigint PRIMARY KEY NONCLUSTERED,
                School_DocumentId bigint NOT NULL,
                ParentCollectionItemId bigint NOT NULL REFERENCES candjson.SchoolAddress(CollectionItemId),
                Ordinal int NOT NULL,
                BeginDate varchar(10) NOT NULL,
                UNIQUE CLUSTERED (School_DocumentId, ParentCollectionItemId, Ordinal)
            );
            """
        );
    }

    [SetUp]
    public async Task Setup()
    {
        var rows = string.Join(
            "\n",
            _documents.Select(document => $"""
                INSERT INTO dms.Document (DocumentId, DocumentUuid, ContentVersion)
                VALUES ({document.DocumentId}, '{document.DocumentUuid}', {document.ContentVersion});
                INSERT INTO candjson.School (DocumentId, ContentVersion, ContentLastModifiedAt, SchoolId)
                VALUES ({document.DocumentId}, {document.ContentVersion}, '2026-06-02T09:00:00', {document.SchoolId});
                """
            )
        );

        await ExecuteSql($"DELETE FROM candjson.School;\nDELETE FROM dms.Document;\n{rows}");
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        if (_databaseName is not null && MssqlTestDatabaseHelper.IsConfigured())
        {
            MssqlTestDatabaseHelper.DropDatabaseIfExists(_databaseName);
        }
    }

    [TestCaseSource(nameof(Shapes))]
    public async Task It_returns_the_selected_keys_count_and_metadata_of_each_page_shape(Shape shape)
    {
        var keyset = shape.Keyset(_plan);

        var result = await RunCandidateCommandAsync(keyset);
        string[] expectedKeyColumns = shape.Anchored ? ["DocumentId", "ContentVersion"] : ["DocumentId"];

        result.KeyColumns.Should().Equal(expectedKeyColumns);
        result.Keys.Should().BeEquivalentTo(shape.ExpectedKeys(_documents));
        result.TotalCount.Should().Be(shape.IncludeTotalCount ? _documents.Length : null);
        result.Metadata.Should().Equal(ExpectedMetadata(shape.ExpectedDocumentIds(_documents)));
    }

    /// <summary>
    /// Every selected row is deleted inside the batch, after the carrier is filled and before the keys and
    /// metadata are read. The keys still report what selection chose, because they are read from the carrier.
    /// </summary>
    [TestCase(PageOrderingMode.DocumentId)]
    [TestCase(PageOrderingMode.ContentVersion)]
    public async Task It_reports_the_selected_keys_when_every_selected_row_is_deleted_after_the_fill(
        PageOrderingMode ordering
    )
    {
        var shape = new Shape("all", Cursor: true, ordering, IncludeTotalCount: false, Size: 25L);

        var result = await RunCandidateCommandAsync(shape.Keyset(_plan), commandText =>
        {
            CountOf(commandText, FillStatementEnd).Should().Be(1, "the fill is the splice point");
            return commandText.Replace(
                FillStatementEnd,
                FillStatementEnd + DeleteEverySelectedRow,
                StringComparison.Ordinal
            );
        });

        result.Keys.Should().BeEquivalentTo(shape.ExpectedKeys(_documents)).And.HaveCount(3);
        result.Metadata.Should().BeEmpty();
    }

    /// <summary>
    /// A query field planned as <c>@page_keyset</c>, in either case, executes on the hydration batch (which
    /// binds the field's own name), on the candidate command (which binds it as <c>@page_keyset_2</c>
    /// beside the declared carrier), and on the candidate batch built directly from the planned query (which
    /// keeps the field's name and declares its carrier under a free one).
    /// </summary>
    [TestCase("page_keyset")]
    [TestCase("Page_Keyset")]
    public async Task It_executes_a_query_whose_field_collides_with_the_carrier_on_both_commands(
        string fieldName
    )
    {
        var plannedQuery = new RelationalQueryPageKeysetPlanner(SqlDialect.Mssql).Plan(
            _plan.Model.Root,
            CreatePreprocessingResult(fieldName, schoolId: 910002),
            new CollectionPaging.Traditional(
                new PaginationParameters(Limit: 25, Offset: 0, TotalCount: true, MaximumPageSize: 500)
            )
        );

        var candidate = await RunCandidateCommandAsync(plannedQuery);

        candidate.Keys.Should().BeEquivalentTo([new[] { 509L }]);
        candidate.TotalCount.Should().Be(1);
        candidate.Metadata.Should().Equal(ExpectedMetadata([509L]));

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        var hydrated = await HydrationExecutor.ExecuteAsync(
            connection,
            _plan,
            plannedQuery,
            SqlDialect.Mssql,
            CancellationToken.None
        );

        hydrated.DocumentMetadata.Select(static metadata => metadata.DocumentId).Should().Equal(509L);
        hydrated.TotalCount.Should().Be(1);

        var direct = new RelationalCommand(
            HydrationBatchBuilder.BuildCandidateMetadataBatch(_plan, plannedQuery, SqlDialect.Mssql),
            RelationalDocumentStoreRepository.BuildQueryCandidateSelectionParameters(
                plannedQuery,
                SqlDialect.Mssql
            )
        );
        var directResult = await RunAsync(direct, includeTotalCount: true, probeCarrier: false);

        directResult.KeyColumns.Should().Equal("DocumentId");
        directResult.Keys.Should().BeEquivalentTo([new[] { 509L }]);
        directResult.TotalCount.Should().Be(1);
        directResult.Metadata.Should().Equal(ExpectedMetadata([509L]));
    }

    /// <summary>
    /// Records what the carrier holds after an empty fill, which the design leaves unmeasured: a scalar
    /// <c>FOR JSON PATH</c> over no rows. The probe statement exists only in this test's command, after the
    /// three production result sets, which are asserted first.
    /// </summary>
    [TestCase("empty", 25L)]
    [TestCase("zero-size", 0L)]
    public async Task It_records_the_carrier_value_of_an_empty_page(string description, long limit)
    {
        var keyset = new Shape(
            description,
            Cursor: false,
            PageOrderingMode.DocumentId,
            IncludeTotalCount: true,
            limit
        )
        {
            Offset = 10L,
        }.Keyset(_plan);
        var command = RelationalDocumentStoreRepository.BuildQueryCandidateSelectionCommand(
            SqlDialect.Mssql,
            _plan,
            keyset
        );

        var result = await RunAsync(
            new RelationalCommand(command.CommandText + CarrierProbe, command.Parameters),
            includeTotalCount: true,
            probeCarrier: true
        );

        result.KeyColumns.Should().Equal("DocumentId");
        result.Keys.Should().BeEmpty();
        result.TotalCount.Should().Be(_documents.Length);
        result.Metadata.Should().BeEmpty();
        await TestContext.Out.WriteLineAsync(
            $"Empty FOR JSON PATH carrier value ({description} page): {result.CarrierValue}"
        );
        result.CarrierValue.Should().BeOneOf("<null>", "[]");
    }

    private static IEnumerable<TestCaseData> Shapes()
    {
        Shape[] shapes =
        [
            new(
                "traditional.documentid.count",
                Cursor: false,
                PageOrderingMode.DocumentId,
                IncludeTotalCount: true,
                2L
            ),
            new(
                "traditional.documentid.nocount.offset1",
                Cursor: false,
                PageOrderingMode.DocumentId,
                IncludeTotalCount: false,
                2L
            )
            {
                Offset = 1L,
            },
            new(
                "traditional.documentid.count.empty",
                Cursor: false,
                PageOrderingMode.DocumentId,
                IncludeTotalCount: true,
                25L
            )
            {
                Offset = 10L,
            },
            new(
                "traditional.documentid.count.limit0",
                Cursor: false,
                PageOrderingMode.DocumentId,
                IncludeTotalCount: true,
                0L
            ),
            new(
                "cursor.documentid.pagesize2",
                Cursor: true,
                PageOrderingMode.DocumentId,
                IncludeTotalCount: false,
                2L
            ),
            new(
                "cursor.documentid.pagesize0",
                Cursor: true,
                PageOrderingMode.DocumentId,
                IncludeTotalCount: false,
                0L
            ),
            new(
                "traditional.contentversion.count",
                Cursor: false,
                PageOrderingMode.ContentVersion,
                IncludeTotalCount: true,
                2L
            ),
            new(
                "traditional.contentversion.count.limit0",
                Cursor: false,
                PageOrderingMode.ContentVersion,
                IncludeTotalCount: true,
                0L
            ),
            new(
                "cursor.contentversion.pagesize2",
                Cursor: true,
                PageOrderingMode.ContentVersion,
                IncludeTotalCount: false,
                2L
            ),
            new(
                "cursor.contentversion.pagesize0",
                Cursor: true,
                PageOrderingMode.ContentVersion,
                IncludeTotalCount: false,
                0L
            ),
            new(
                "cursor.contentversion.empty",
                Cursor: true,
                PageOrderingMode.ContentVersion,
                IncludeTotalCount: false,
                25L
            )
            {
                CursorMinimum = 100L,
                CursorMaximum = 200L,
            },
        ];

        return shapes.Select(static shape => new TestCaseData(shape).SetArgDisplayNames(shape.Name));
    }

    private async Task<CandidateResult> RunCandidateCommandAsync(
        PageKeysetSpec.Query keyset,
        Func<string, string>? spliceCommandText = null
    )
    {
        var command = RelationalDocumentStoreRepository.BuildQueryCandidateSelectionCommand(
            SqlDialect.Mssql,
            _plan,
            keyset
        );

        if (spliceCommandText is not null)
        {
            command = new RelationalCommand(spliceCommandText(command.CommandText), command.Parameters);
        }

        return await RunAsync(command, keyset.Plan.TotalCountSql is not null, probeCarrier: false);
    }

    /// <summary>
    /// Executes the command bound the way the repository's session executor binds it, and reads its result
    /// sets in the order the repository's candidate reader does.
    /// </summary>
    private async Task<CandidateResult> RunAsync(
        RelationalCommand relationalCommand,
        bool includeTotalCount,
        bool probeCarrier
    )
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using var command = SessionRelationalCommandFactory.CreateCommand(
            connection,
            transaction,
            relationalCommand
        );
        await using var reader = await command.ExecuteReaderAsync();

        string[] keyColumns = [.. Enumerable.Range(0, reader.FieldCount).Select(reader.GetName)];
        List<long[]> keys = [];

        while (await reader.ReadAsync())
        {
            keys.Add([.. Enumerable.Range(0, reader.FieldCount).Select(reader.GetInt64)]);
        }

        long? totalCount = null;

        if (includeTotalCount)
        {
            (await reader.NextResultAsync()).Should().BeTrue("the total count follows the selected keys");
            (await reader.ReadAsync()).Should().BeTrue();
            totalCount = Convert.ToInt64(reader.GetValue(0));
        }

        (await reader.NextResultAsync()).Should().BeTrue("the metadata follows the selected keys and count");
        List<MetadataRow> metadata = [];

        while (await reader.ReadAsync())
        {
            metadata.Add(
                new MetadataRow(
                    reader.GetInt64(reader.GetOrdinal("DocumentId")),
                    reader.GetGuid(reader.GetOrdinal("DocumentUuid")),
                    reader.GetInt64(reader.GetOrdinal("ContentVersion")),
                    Convert.ToInt16(reader.GetValue(reader.GetOrdinal("ResourceKeyId")))
                )
            );
        }

        string? carrierValue = null;

        if (probeCarrier)
        {
            (await reader.NextResultAsync()).Should().BeTrue("the test-only probe follows the metadata");
            (await reader.ReadAsync()).Should().BeTrue();
            carrierValue = reader.GetString(0);
        }

        (await reader.NextResultAsync()).Should().BeFalse("the command returns no other result set");
        await reader.CloseAsync();
        await transaction.CommitAsync();

        return new CandidateResult(keyColumns, keys, totalCount, metadata, carrierValue);
    }

    private static IReadOnlyList<MetadataRow> ExpectedMetadata(IEnumerable<long> documentIds) =>
        [
            .. documentIds
                .Order()
                .Select(documentId => _documents.Single(document => document.DocumentId == documentId))
                .Select(static document => new MetadataRow(
                    document.DocumentId,
                    document.DocumentUuid,
                    document.ContentVersion,
                    7
                )),
        ];

    private static RelationalQueryPreprocessingResult CreatePreprocessingResult(
        string fieldName,
        int schoolId
    ) =>
        new(
            new RelationalQueryPreprocessingOutcome.Continue(),
            [
                new PreprocessedRelationalQueryElement(
                    new QueryElement(fieldName, [new JsonPath("$.schoolId")], $"{schoolId}", "number"),
                    new SupportedRelationalQueryField(
                        fieldName,
                        new RelationalQueryFieldPath(new JsonPathExpression("$.schoolId", []), "number"),
                        new RelationalQueryFieldTarget.RootColumn(new DbColumnName("SchoolId"))
                    ),
                    new PreprocessedRelationalQueryValue.Raw($"{schoolId}")
                ),
            ]
        );

    private async Task ExecuteSql(string sql)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static int CountOf(string text, string value) =>
        (text.Length - text.Replace(value, string.Empty, StringComparison.Ordinal).Length) / value.Length;

    public sealed record Shape(
        string Name,
        bool Cursor,
        PageOrderingMode Ordering,
        bool IncludeTotalCount,
        long Size
    )
    {
        public long Offset { get; init; }

        public long CursorMinimum { get; init; } = 1L;

        public long CursorMaximum { get; init; } = long.MaxValue;

        public bool Anchored => Ordering is PageOrderingMode.ContentVersion;

        public PageKeysetSpec.Query Keyset(ResourceReadPlan plan)
        {
            PageCandidateMode mode = Cursor
                ? new PageCandidateMode.Cursor(OrderingMode: Ordering)
                : new PageCandidateMode.Traditional(
                    IncludeTotalCountSql: IncludeTotalCount,
                    OrderingMode: Ordering
                );
            Dictionary<string, object?> parameterValues = Cursor
                ? new()
                {
                    [PageCandidateParameterNames.CursorInclusiveMinimum] = CursorMinimum,
                    [PageCandidateParameterNames.CursorInclusiveMaximum] = CursorMaximum,
                    [PageCandidateParameterNames.PageSize] = Size,
                }
                : new()
                {
                    [PageCandidateParameterNames.Offset] = Offset,
                    [PageCandidateParameterNames.Limit] = Size,
                };

            return new PageKeysetSpec.Query(
                new PageDocumentIdSqlCompiler(SqlDialect.Mssql).Compile(
                    new PageDocumentIdQuerySpec(
                        RootTable: plan.Model.Root.Table,
                        Predicates: [],
                        UnifiedAliasMappingsByColumn: new Dictionary<
                            DbColumnName,
                            ColumnStorage.UnifiedAlias
                        >(),
                        Mode: mode
                    )
                ),
                parameterValues,
                Ordering
            );
        }

        /// <summary>
        /// The documents this page selects from the seed rows, ordered by its anchor.
        /// </summary>
        public IReadOnlyList<long> ExpectedDocumentIds(
            IReadOnlyList<(long DocumentId, Guid DocumentUuid, long ContentVersion, int SchoolId)> documents
        )
        {
            var ordered = documents
                .Select(static document => (document.DocumentId, Anchor: document.ContentVersion))
                .Select(document =>
                    (document.DocumentId, Key: Anchored ? document.Anchor : document.DocumentId)
                )
                .Where(document =>
                    !Cursor || (document.Key >= CursorMinimum && document.Key <= CursorMaximum)
                )
                .OrderBy(static document => document.Key)
                .Select(static document => document.DocumentId);

            return [.. (Cursor ? ordered : ordered.Skip((int)Offset)).Take((int)Size)];
        }

        public IReadOnlyList<long[]> ExpectedKeys(
            IReadOnlyList<(long DocumentId, Guid DocumentUuid, long ContentVersion, int SchoolId)> documents
        ) =>
            [
                .. ExpectedDocumentIds(documents)
                    .Select(documentId => documents.Single(document => document.DocumentId == documentId))
                    .Select(document =>
                        Anchored
                            ? new[] { document.DocumentId, document.ContentVersion }
                            : [document.DocumentId]
                    ),
            ];

        public override string ToString() => Name;
    }

    private sealed record CandidateResult(
        IReadOnlyList<string> KeyColumns,
        IReadOnlyList<long[]> Keys,
        long? TotalCount,
        IReadOnlyList<MetadataRow> Metadata,
        string? CarrierValue
    );

    private sealed record MetadataRow(
        long DocumentId,
        Guid DocumentUuid,
        long ContentVersion,
        short ResourceKeyId
    );
}
