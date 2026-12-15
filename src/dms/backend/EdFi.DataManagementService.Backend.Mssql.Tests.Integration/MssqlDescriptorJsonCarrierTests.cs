// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Globalization;
using System.Text.RegularExpressions;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using EdFi.DataManagementService.Core.External.Model;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using NUnit.Framework;
using static EdFi.DataManagementService.Backend.DescriptorReadHandler;

namespace EdFi.DataManagementService.Backend.Mssql.Tests.Integration;

/// <summary>
/// The SQL Server descriptor page batch selects its page once into the JSON batch variable
/// <c>@page_keyset</c>, and the boundary and every acquisition read that variable. These run the real
/// batch, for both row projections, in transactions the test owns: every page shape returns exactly the
/// count (if planned), boundary, leading fence, owner rows and trailing fence; the batch creates and fills
/// no table; the boundary reports what selection chose even when the selected rows are deleted before it
/// is read; and a zero limit runs without paging.
/// </summary>
[TestFixture]
[NonParallelizable]
[Category("DatabaseIntegration")]
[Category("MssqlIntegration")]
[Category(MssqlCiShards.Shard4)]
public class Given_A_Mssql_Descriptor_Page_On_A_Json_Carrier
{
    private const string FixtureRelativePath = "src/dms/backend/Fixtures/authoritative/ds-5.2";
    private const int MaximumPageSize = 500;
    private const string FillStatement = "FOR JSON PATH);";
    private const string BoundaryMarker = "-- Descriptor page selection boundary";

    private static readonly QualifiedResourceName SchoolTypeDescriptorResource = new(
        "Ed-Fi",
        "SchoolTypeDescriptor"
    );

    private static readonly DescriptorReadSeed[] Seeds =
    [
        .. Enumerable
            .Range(1, 5)
            .Select(static index => new DescriptorReadSeed(
                DocumentUuid: new DocumentUuid(Guid.Parse($"30000000-0000-0000-0000-0000000004{index:D2}")),
                Namespace: "uri://ed-fi.org/SchoolTypeDescriptor/JsonCarrier",
                CodeValue: $"JsonCarrier{index}",
                ShortDescription: $"Json carrier {index}"
            )),
    ];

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
    /// Statements that would create, fill or declare a table. String literals are stripped first, so a
    /// JSON path or namespace value cannot match.
    /// </summary>
    private static readonly (string Description, Regex Pattern)[] ForbiddenStatements =
    [
        ("a temp table name", new Regex("#", RegexOptions.CultureInvariant)),
        (
            "a table variable",
            new Regex(
                @"\bDECLARE\s+@\w+\s+(?:AS\s+)?TABLE\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
            )
        ),
        ("CREATE", new Regex(@"\bCREATE\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("DROP", new Regex(@"\bDROP\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("INSERT", new Regex(@"\bINSERT\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("OUTPUT", new Regex(@"\bOUTPUT\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
    ];

    private static readonly Regex StringLiteral = new(@"N?'(?:[^']|'')*'", RegexOptions.CultureInvariant);

    private MssqlGeneratedDdlFixture _fixture = null!;
    private MappingSet _mappingSet = null!;
    private IMssqlGeneratedDdlBaselineLease _databaseLease = null!;
    private MssqlGeneratedDdlTestDatabase _database = null!;
    private long[] _documentIds = [];
    private IReadOnlyDictionary<long, long> _contentVersionsByDocumentId = null!;

    public static IEnumerable<string> Projections => ["candidate", "full-row"];

    public static IEnumerable<string> Shapes =>
        ["non-empty", "empty", "zero-limit", "anchored-zero-limit", "anchored", "cursor"];

    public static IEnumerable<TestCaseData> ShapesAndProjections =>
        from shape in Shapes
        from projection in Projections
        select new TestCaseData(shape, projection);

    public static IEnumerable<TestCaseData> DeletionShapesAndProjections =>
        from shape in new[] { "non-empty", "anchored" }
        from projection in Projections
        select new TestCaseData(shape, projection);

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        if (!MssqlTestDatabaseHelper.IsConfigured())
        {
            Assert.Ignore(
                "SQL Server integration tests require a MssqlAdmin connection string in appsettings.Test.json"
            );
        }

        _fixture = MssqlGeneratedDdlFixtureLoader.LoadFromRepositoryRelativePath(FixtureRelativePath);
        _mappingSet = _fixture.MappingSet;
        _databaseLease = await MssqlBackendBaselineCache.AcquireLeaseAsync(
            FixtureRelativePath,
            strict: true,
            _fixture.GeneratedDdl
        );
        _database = _databaseLease.Database;
        await _database.ResetAsync();

        List<long> documentIds = [];
        foreach (var seed in Seeds)
        {
            documentIds.Add(
                await MssqlDescriptorReadTestSupport.SeedDescriptorAsync(
                    _database,
                    _mappingSet,
                    SchoolTypeDescriptorResource,
                    seed
                )
            );
        }
        _documentIds = [.. documentIds.Order()];

        // Touching the lowest DocumentId stamps it with the highest ContentVersion, so an anchored page
        // that selects it beside a higher DocumentId has a boundary that is not its highest DocumentId's.
        await _database.ExecuteNonQueryAsync(
            "UPDATE [dms].[Descriptor] SET [ShortDescription] = N'Touched' WHERE [DocumentId] = @documentId;",
            new SqlParameter("@documentId", _documentIds[0])
        );

        var rows = await _database.QueryRowsAsync(
            "SELECT [DocumentId], [ContentVersion] FROM [dms].[Descriptor];"
        );
        _contentVersionsByDocumentId = rows.ToDictionary(
            static row => Convert.ToInt64(row["DocumentId"], CultureInfo.InvariantCulture),
            static row => Convert.ToInt64(row["ContentVersion"], CultureInfo.InvariantCulture)
        );
        _contentVersionsByDocumentId[_documentIds[0]]
            .Should()
            .Be(
                _contentVersionsByDocumentId.Values.Max(),
                "the touched descriptor holds the highest version"
            );
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_databaseLease is not null)
        {
            await _databaseLease.DisposeAsync();
            _database = null!;
        }
    }

    [TestCaseSource(nameof(ShapesAndProjections))]
    public async Task It_returns_exactly_the_count_boundary_fences_and_owner_rows_of_each_page_shape(
        string shape,
        string projection
    )
    {
        var expected = Expected(shape);

        var batch = await ExecuteInRolledBackTransactionAsync(Plan(shape), projection);

        AssertPage(batch, expected.DocumentIds, expected.HighestSelectedAnchor, expected.TotalCount);
    }

    [TestCaseSource(nameof(ShapesAndProjections))]
    public void It_creates_declares_and_fills_no_table_for_any_page_shape(string shape, string projection)
    {
        var commandText = BuildQueryCommand(
            SqlDialect.Mssql,
            Plan(shape),
            Projection(projection)
        ).CommandText;
        var withoutLiterals = StringLiteral.Replace(commandText, "");

        foreach (var (description, pattern) in ForbiddenStatements)
        {
            pattern.IsMatch(withoutLiterals).Should().BeFalse($"the batch contains no {description}");
        }
    }

    /// <summary>
    /// The production batch with one test-only <c>DELETE</c> of the selected ids spliced in after the page
    /// is selected into the carrier and before the boundary is read. The boundary still reports the
    /// highest selected key, because it reads the carrier, and every acquisition finds no row.
    /// </summary>
    [TestCaseSource(nameof(DeletionShapesAndProjections))]
    public async Task It_reports_the_selected_boundary_after_the_selected_rows_are_deleted_before_it_is_read(
        string shape,
        string projection
    )
    {
        var expected = Expected(shape);
        expected.DocumentIds.Should().NotBeEmpty();
        var selectedIds = string.Join(", ", expected.DocumentIds);
        if (shape == "anchored")
        {
            expected
                .HighestSelectedAnchor.Should()
                .NotBe(
                    _contentVersionsByDocumentId[expected.DocumentIds.Max()],
                    "the highest selected DocumentId does not hold the highest selected version"
                );
        }

        await using var connection = new SqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();

        var batch = await ExecuteAsync(connection, transaction, Plan(shape), projection, commandText =>
        {
            Occurrences(commandText, BoundaryMarker).Should().Be(1);
            var fill = commandText.IndexOf(FillStatement, StringComparison.Ordinal);
            fill.Should().BeGreaterThanOrEqualTo(0, "the batch fills the carrier");
            var boundary = commandText.IndexOf(BoundaryMarker, StringComparison.Ordinal);
            boundary.Should().BeGreaterThan(fill, "the boundary is read after the carrier is filled");
            return commandText.Insert(
                boundary,
                $"DELETE FROM [dms].[Descriptor] WHERE [DocumentId] IN ({selectedIds});\nDELETE FROM [dms].[Document] WHERE [DocumentId] IN ({selectedIds});\n"
            );
        });

        await using var remaining = new SqlCommand(
            $"SELECT (SELECT COUNT(*) FROM [dms].[Document] WHERE [DocumentId] IN ({selectedIds})) + (SELECT COUNT(*) FROM [dms].[Descriptor] WHERE [DocumentId] IN ({selectedIds}));",
            connection,
            transaction
        );
        var remainingCount = (int)(await remaining.ExecuteScalarAsync())!;
        await transaction.RollbackAsync();

        batch.HighestSelectedAnchor.Should().Be(expected.HighestSelectedAnchor);
        batch.LeadingDocumentIds.Should().BeEmpty();
        batch.OwnerDocumentIds.Should().BeEmpty();
        batch.TrailingDocumentIds.Should().BeEmpty();
        remainingCount.Should().Be(0, "the spliced delete removed every selected row");
    }

    /// <summary>
    /// SQL Server rejects <c>FETCH NEXT 0 ROWS</c>, so a zero limit selects from an empty relation: the
    /// batch runs, reports no boundary and no rows, and returns the count only when one is planned.
    /// </summary>
    [Test]
    public async Task It_runs_a_zero_limit_page_with_and_without_a_count(
        [Values(true, false)] bool totalCount,
        [ValueSource(nameof(Projections))] string projection
    )
    {
        var batch = await ExecuteInRolledBackTransactionAsync(
            Page(limit: 0, offset: 0, totalCount: totalCount),
            projection
        );

        AssertPage(batch, [], null, totalCount ? _documentIds.Length : null);
    }

    private (long[] DocumentIds, long? HighestSelectedAnchor, long? TotalCount) Expected(string shape)
    {
        long total = _documentIds.Length;
        switch (shape)
        {
            case "non-empty":
                return (_documentIds[1..3], _documentIds[2], total);
            case "empty":
            case "zero-limit":
            case "anchored-zero-limit":
                return ([], null, total);
            case "anchored":
                long[] anchored =
                [
                    .. _documentIds
                        .OrderBy(id => _contentVersionsByDocumentId[id])
                        .ThenBy(static id => id)
                        .Skip(3)
                        .Take(2)
                        .Order(),
                ];
                return (anchored, anchored.Max(id => _contentVersionsByDocumentId[id]), null);
            case "cursor":
                return (_documentIds[..3], _documentIds[2], null);
            default:
                throw new ArgumentOutOfRangeException(nameof(shape), shape, null);
        }
    }

    private PageKeysetSpec.Query Plan(string shape) =>
        shape switch
        {
            "non-empty" => Page(limit: 2, offset: 1, totalCount: true),
            "empty" => Page(limit: 2, offset: 100, totalCount: true),
            "zero-limit" => Page(limit: 0, offset: 0, totalCount: true),
            "anchored-zero-limit" => Page(
                limit: 0,
                offset: 0,
                totalCount: true,
                orderingMode: PageOrderingMode.ContentVersion
            ),
            "anchored" => Page(limit: 2, offset: 3, orderingMode: PageOrderingMode.ContentVersion),
            "cursor" => Plan(
                new CollectionPaging.Cursor(
                    new CursorRange(_documentIds[0], _documentIds[^1]),
                    new PageSize(3)
                ),
                PageOrderingMode.DocumentId
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null),
        };

    private PageKeysetSpec.Query Page(
        int limit,
        int offset,
        bool totalCount = false,
        PageOrderingMode orderingMode = PageOrderingMode.DocumentId
    ) =>
        Plan(
            new CollectionPaging.Traditional(
                new PaginationParameters(
                    Limit: limit,
                    Offset: offset,
                    TotalCount: totalCount,
                    MaximumPageSize: MaximumPageSize
                )
            ),
            orderingMode
        );

    private PageKeysetSpec.Query Plan(CollectionPaging paging, PageOrderingMode orderingMode) =>
        new DescriptorQueryPageKeysetPlanner(SqlDialect.Mssql).Plan(
            _mappingSet,
            SchoolTypeDescriptorResource,
            DescriptorQueryRequestPreprocessor.Preprocess(_mappingSet, SchoolTypeDescriptorResource, []),
            paging,
            orderingMode: orderingMode
        );

    private static DescriptorRowProjection Projection(string projection) =>
        projection == "full-row"
            ? DescriptorRowProjection.FullRow
            : DescriptorRowProjection.CandidateMetadata;

    private sealed record DescriptorPageBatch(
        long? TotalCount,
        long? HighestSelectedAnchor,
        long[] LeadingDocumentIds,
        long[] OwnerDocumentIds,
        long[] TrailingDocumentIds
    );

    private async Task<DescriptorPageBatch> ExecuteInRolledBackTransactionAsync(
        PageKeysetSpec.Query plannedQuery,
        string projection
    )
    {
        await using var connection = new SqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var batch = await ExecuteAsync(connection, transaction, plannedQuery, projection);
        await transaction.RollbackAsync();
        return batch;
    }

    /// <summary>
    /// Runs the production descriptor page command, bound by the session command factory the backend
    /// uses, and reads every result set it returns. Each result set's columns are checked against its
    /// position, empty sets included, so a fence and the owner rows cannot trade places unnoticed, and
    /// nothing may follow the trailing fence.
    /// </summary>
    private static async Task<DescriptorPageBatch> ExecuteAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        PageKeysetSpec.Query plannedQuery,
        string projection,
        Func<string, string>? rewriteCommandText = null
    )
    {
        var command = BuildQueryCommand(SqlDialect.Mssql, plannedQuery, Projection(projection));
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
                // A statement that returns no result set, such as the spliced DELETE, is not reported.
                if (reader.FieldCount == 0)
                {
                    continue;
                }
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
        sets[2]
            .Columns.Should()
            .Equal(projection == "full-row" ? FullRowOwnerColumns : CandidateOwnerColumns);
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
        long? expectedTotalCount
    )
    {
        batch.TotalCount.Should().Be(expectedTotalCount);
        batch.HighestSelectedAnchor.Should().Be(expectedHighestSelectedAnchor);
        batch.LeadingDocumentIds.Should().Equal(expectedDocumentIds);
        batch.OwnerDocumentIds.Should().Equal(expectedDocumentIds);
        batch.TrailingDocumentIds.Should().Equal(expectedDocumentIds);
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
}
