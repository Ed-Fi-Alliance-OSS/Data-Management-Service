// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Globalization;
using System.Xml.Linq;
using EdFi.DataManagementService.Backend.ChangeQueries;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using EdFi.DataManagementService.Core.External.Model;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Mssql.Tests.Integration;

/// <summary>
/// SQL Server plan evidence for the two descriptor identity probes a Change Query <c>/deletes</c> runs:
/// the shared-descriptor recreation anti-join, and a regular resource's descriptor identity joins, with
/// Grade standing for the latter because its identity carries two descriptors. Both probes compare
/// <c>ResourceKeyId</c> and the lowered whole URI, which is exactly the key of
/// <c>UX_Descriptor_UriLowered_ResourceKeyId</c>, so no dedicated index exists for them and this fixture
/// is what shows the predicate and the index actually meet.
/// </summary>
/// <remarks>
/// <para>
/// The SQL under measurement is compiled by the production tracked-change planner, so the plan describes
/// what <c>/deletes</c> really executes. Every case runs at both supported database compatibility
/// levels: 170 for newly created databases and 160 for databases restored from SQL Server 2022-built
/// templates. The levels choose different anti-join plans, and the key lookup this fixture rules out
/// appeared only at 160.
/// </para>
/// <para>
/// The seek is the optimizer's choice only in the regime the evidence measured, where a descriptor type's
/// tombstones outnumber its live descriptors, so many tombstones are expected to survive the anti-join
/// and the page's row goal makes probing per tombstone cheap. When a type has few tombstones against many
/// live descriptors, SQL Server estimates that nearly all of them were recreated and merge-joins a
/// wide-window page over one scan of the same index instead, at both levels. That plan also reads
/// <c>dms.Descriptor</c> only through the index and, with the anti-join testing the clustered key, has no
/// key lookup; this fixture seeds the seek regime because that is where the seek assertion means
/// something.
/// </para>
/// <para>
/// Tombstones are written straight into the tracked-change tables, as the delete triggers would have
/// written them, so the seed reaches plan-relevant volume without building every referenced resource.
/// Live Grade rows are therefore absent, which leaves the Grade descriptor probes as the only
/// <c>dms.Descriptor</c> reads in that statement.
/// </para>
/// </remarks>
[TestFixture]
[NonParallelizable]
[Category("DatabaseIntegration")]
[Category("MssqlIntegration")]
[Category("TrackedChangeDeletesQueryPlan")]
[Category(MssqlCiShards.Shard1)]
public class Given_A_Mssql_Tracked_Change_Deletes_Descriptor_Probe_Plan
{
    private const string FixtureRelativePath = "src/dms/backend/Fixtures/authoritative/ds-5.2";
    private const string DescriptorIdentityIndex = "[UX_Descriptor_UriLowered_ResourceKeyId]";
    private const int MaximumPageSize = 500;
    private const int PageLimit = 25;

    /// <summary>
    /// Live descriptors per seeded type, about 100k across the three types: large enough that reading all
    /// of <c>dms.Descriptor</c> costs more than probing it once per page row.
    /// </summary>
    private const int LiveDescriptorsPerType = 35_000;

    /// <summary>
    /// Shared-descriptor tombstones, half of them GradeTypeDescriptor, so the probed type has about three
    /// tombstones per live descriptor: the regime in which the page statement seeks. A quarter of all of
    /// them name a live descriptor, so the recreation probe finds matches as well as misses.
    /// </summary>
    private const int DescriptorTombstoneCount = 200_000;

    /// <summary>
    /// Grade tombstones, each naming a live GradeTypeDescriptor and a live GradingPeriodDescriptor.
    /// </summary>
    private const int GradeTombstoneCount = 10_000;

    /// <summary>
    /// Seeded tombstones sit in their own change-version range, clear of anything the stamp triggers
    /// assign to the live rows, so each window shape names an exact, known slice.
    /// </summary>
    private const long ChangeVersionBase = 1_000_000_000L;
    private const long TombstoneDocumentIdBase = 2_000_000_000L;

    private const string GradeTypeNamespace = "uri://ed-fi.org/GradeTypeDescriptor";
    private const string GradingPeriodNamespace = "uri://ed-fi.org/GradingPeriodDescriptor";
    private const string AcademicSubjectNamespace = "uri://ed-fi.org/AcademicSubjectDescriptor";

    private static readonly XNamespace _showplan = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    private static readonly QualifiedResourceName _gradeTypeDescriptorResource = new(
        "Ed-Fi",
        "GradeTypeDescriptor"
    );
    private static readonly QualifiedResourceName _gradingPeriodDescriptorResource = new(
        "Ed-Fi",
        "GradingPeriodDescriptor"
    );
    private static readonly QualifiedResourceName _academicSubjectDescriptorResource = new(
        "Ed-Fi",
        "AcademicSubjectDescriptor"
    );
    private static readonly QualifiedResourceName _gradeResource = new("Ed-Fi", "Grade");

    private MssqlGeneratedDdlFixture _fixture = null!;
    private IMssqlGeneratedDdlBaselineLease _lease = null!;
    private MssqlGeneratedDdlTestDatabase _database = null!;
    private int _originalCompatibilityLevel;

    public enum ProbeShape
    {
        /// <summary>
        /// <c>GET /ed-fi/gradeTypeDescriptors/deletes</c>: tombstones of one descriptor type, less those
        /// recreated under the same lowered URI.
        /// </summary>
        DescriptorDeletes,

        /// <summary>
        /// <c>GET /ed-fi/grades/deletes</c>: each tombstone's two descriptor identity values resolved to
        /// live descriptor ids for the recreation join.
        /// </summary>
        GradeDeletes,
    }

    /// <summary>
    /// The planner emits a change-version predicate only for a supplied bound, so each shape compiles to
    /// different SQL or, for the two-bound shapes, to the same SQL under different parameter values.
    /// </summary>
    public enum WindowShape
    {
        NoBounds,
        MinOnly,
        MaxOnly,
        BothFull,
        BothNarrow,
    }

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        MssqlConnectionStringGuard.RequireConfiguredForCiOrSkipLocally(
            "SQL Server integration tests require a MssqlAdmin connection string in appsettings.Test.json"
        );

        _fixture = MssqlGeneratedDdlFixtureLoader.LoadFromRepositoryRelativePath(
            FixtureRelativePath,
            strict: true
        );
        _lease = await MssqlBackendBaselineCache.AcquireLeaseAsync(
            FixtureRelativePath,
            strict: true,
            _fixture.GeneratedDdl
        );
        _database = _lease.Database;
        _originalCompatibilityLevel = await ReadCompatibilityLevelAsync();

        // One seed for every case: the cases differ only in compatibility level and window, and both are
        // applied per case without touching the data.
        await SeedLiveDescriptorsAsync(_gradeTypeDescriptorResource, GradeTypeNamespace);
        await SeedLiveDescriptorsAsync(_gradingPeriodDescriptorResource, GradingPeriodNamespace);
        await SeedLiveDescriptorsAsync(_academicSubjectDescriptorResource, AcademicSubjectNamespace);
        await SeedDescriptorTombstonesAsync();
        await SeedGradeTombstonesAsync();

        await _database.ExecuteNonQueryAsync(
            """
            UPDATE STATISTICS [dms].[Document];
            UPDATE STATISTICS [dms].[Descriptor];
            UPDATE STATISTICS [tracked_changes_edfi].[Descriptor];
            UPDATE STATISTICS [tracked_changes_edfi].[Grade];
            """
        );
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_lease is null)
        {
            return;
        }

        try
        {
            if (_originalCompatibilityLevel != 0)
            {
                await SetCompatibilityLevelAsync(_originalCompatibilityLevel);
            }
        }
        finally
        {
            await _lease.DisposeAsync();
        }
    }

    private static IEnumerable<TestCaseData> ProbeCases()
    {
        foreach (int compatibilityLevel in new[] { 170, 160 })
        {
            foreach (ProbeShape probeShape in Enum.GetValues<ProbeShape>())
            {
                foreach (WindowShape windowShape in Enum.GetValues<WindowShape>())
                {
                    yield return new TestCaseData(compatibilityLevel, probeShape, windowShape);
                }
            }
        }
    }

    /// <summary>
    /// The page statement reaches every probed descriptor through a seek on both keys of the lowered-URI
    /// index, with nothing left to a residual predicate and no trip back to the clustered key.
    /// </summary>
    /// <remarks>
    /// The key-lookup assertion is the one compatibility level 160 can fail. The recreation anti-join
    /// tests a column of the joined descriptor for <c>NULL</c>; when that column is not carried by the
    /// index, a level that does not rewrite the outer join into an anti-semi join reads it from the
    /// clustered key for every recreated tombstone.
    /// </remarks>
    [TestCaseSource(nameof(ProbeCases))]
    public async Task It_seeks_the_lowered_uri_index_on_both_keys_for_every_page_probe(
        int compatibilityLevel,
        ProbeShape probeShape,
        WindowShape windowShape
    )
    {
        CapturedDeletes captured = await CaptureDeletesAsync(compatibilityLevel, probeShape, windowShape);

        IReadOnlyList<DescriptorAccess> accesses = ReadDescriptorAccesses(captured.PagePlan);

        accesses
            .Select(access => access.Alias)
            .Should()
            .BeEquivalentTo(
                ExpectedProbeAliases(probeShape),
                "each descriptor identity probe is read exactly once per tombstone"
            );

        foreach (DescriptorAccess access in accesses)
        {
            access
                .Should()
                .BeEquivalentTo(
                    new
                    {
                        PhysicalOp = "Index Seek",
                        Index = DescriptorIdentityIndex,
                        IsLookup = false,
                        HasResidualPredicate = false,
                    },
                    options => options.ExcludingMissingMembers(),
                    "probe {0} must seek the lowered-URI identity index without a residual predicate",
                    access.Alias
                );
            access
                .SeekKeyColumns.Should()
                .BeEquivalentTo(
                    ["UriLowered", "ResourceKeyId"],
                    "probe {0} compares the whole identity key, so both columns belong in the seek",
                    access.Alias
                );
        }

        ReadKeyLookups(captured.PagePlan)
            .Should()
            .BeEmpty(
                "the lowered-URI index carries every descriptor column the page statement reads, "
                    + "so no probe goes back to the clustered key"
            );
    }

    /// <summary>
    /// The <c>totalCount</c> statement reads <c>dms.Descriptor</c> only through the lowered-URI index. Its
    /// join strategy is the optimizer's to choose: counting tens of thousands of tombstones is served
    /// well by hashing one scan of the index, so a scan is admitted here where the page requires seeks.
    /// </summary>
    [TestCaseSource(nameof(ProbeCases))]
    public async Task It_reads_descriptors_only_through_the_lowered_uri_index_for_the_count(
        int compatibilityLevel,
        ProbeShape probeShape,
        WindowShape windowShape
    )
    {
        CapturedDeletes captured = await CaptureDeletesAsync(compatibilityLevel, probeShape, windowShape);

        IReadOnlyList<DescriptorAccess> accesses = ReadDescriptorAccesses(captured.CountPlan);

        accesses
            .Select(access => access.Alias)
            .Should()
            .BeEquivalentTo(
                ExpectedProbeAliases(probeShape),
                "each descriptor identity probe is read exactly once"
            );
        accesses
            .Should()
            .OnlyContain(
                access => access.Index == DescriptorIdentityIndex && !access.IsLookup,
                "the count statement has everything it needs in the lowered-URI index"
            );
        ReadKeyLookups(captured.CountPlan)
            .Should()
            .BeEmpty("no descriptor probe in the count statement needs the clustered key");
    }

    private async Task<CapturedDeletes> CaptureDeletesAsync(
        int compatibilityLevel,
        ProbeShape probeShape,
        WindowShape windowShape
    )
    {
        await SetCompatibilityLevelAsync(compatibilityLevel);

        ChangeVersionRange window = ToWindow(windowShape, TombstoneCountOf(probeShape));
        RelationalCommand command = PlanDeletes(probeShape, window);

        // Each case compiles its own plan for its own parameter values. The two-bound shapes share SQL
        // text, so without this the second to run would reuse the first one's sniffed plan and the
        // assertion would depend on test order.
        await _database.ExecuteNonQueryAsync("ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;");

        CapturedDeletes captured = await ExecuteWithActualPlansAsync(command);

        foreach (XDocument plan in new[] { captured.CountPlan, captured.PagePlan })
        {
            ReadCardinalityEstimationModelVersions(plan)
                .Should()
                .OnlyContain(
                    version => version == compatibilityLevel.ToString(CultureInfo.InvariantCulture),
                    "the statement must be compiled under the compatibility level the case names"
                );
        }

        captured
            .TotalCount.Should()
            .Be(
                ExpectedTotalCount(probeShape, window),
                "the plan is only evidence if the statement it describes returned the right tombstones"
            );

        return captured;
    }

    private RelationalCommand PlanDeletes(ProbeShape probeShape, ChangeVersionRange window)
    {
        MappingSet mappingSet = _fixture.MappingSet;
        QualifiedResourceName resource = probeShape switch
        {
            ProbeShape.DescriptorDeletes => _gradeTypeDescriptorResource,
            ProbeShape.GradeDeletes => _gradeResource,
            _ => throw new ArgumentOutOfRangeException(nameof(probeShape)),
        };

        ConcreteResourceModel resourceModel = mappingSet.Model.ConcreteResourcesInNameOrder.Single(model =>
            model.RelationalModel.Resource == resource
        );
        TrackedChangeTableInfo trackedTable = probeShape switch
        {
            ProbeShape.DescriptorDeletes => mappingSet.Model.TrackedChangeTablesInNameOrder.Single(table =>
                table.Kind is TrackedChangeTableKind.SharedDescriptor
            ),
            _ => mappingSet.Model.TrackedChangeTablesInNameOrder.Single(table =>
                table.SourceTable == resourceModel.RelationalModel.Root.Table
            ),
        };

        var request = new TestTrackedChangeQueryRequest(
            ResourceInfo: new ResourceInfo(
                ProjectName: new ProjectName(resource.ProjectName),
                ResourceName: new ResourceName(resource.ResourceName),
                IsDescriptor: probeShape is ProbeShape.DescriptorDeletes,
                ResourceVersion: new SemVer("5.2.0"),
                AllowIdentityUpdates: false
            ),
            Operation: ChangeQueryEndpointOperation.Deletes,
            PaginationParameters: new PaginationParameters(
                Limit: PageLimit,
                Offset: 0,
                TotalCount: true,
                MaximumPageSize: MaximumPageSize
            ),
            ChangeVersionRange: window,
            TraceId: new TraceId($"mssql-deletes-descriptor-probe-plan-{probeShape}"),
            AuthorizationContext: new RelationalAuthorizationContext([]),
            AuthorizationStrategyEvaluators: [],
            MappingSet: mappingSet,
            ResourceModel: resourceModel,
            TrackedChangeTable: trackedTable
        );

        IReadOnlyList<ChangeQueryResponseField> fields = ChangeQueryResponseFieldMapper.Map(
            mappingSet,
            resourceModel,
            trackedTable
        );
        TrackedChangeQueryPlan plan = new TrackedChangeQueryPlanner(SqlDialect.Mssql).Plan(
            request,
            fields,
            TrackedChangeAuthorizationSql.None
        );

        plan.IncludesTotalCount.Should().BeTrue();
        return plan.Command
            ?? throw new InvalidOperationException("A /deletes plan always carries a command.");
    }

    /// <summary>
    /// Runs the planned command under <c>SET STATISTICS XML ON</c> and returns the actual plan SQL Server
    /// emitted for each of its two statements, binding parameters exactly as
    /// <c>MssqlRelationalCommandExecutor</c> does so parameter types match production.
    /// </summary>
    private async Task<CapturedDeletes> ExecuteWithActualPlansAsync(RelationalCommand command)
    {
        await using SqlConnection connection = new(_database.ConnectionString);
        await connection.OpenAsync();

        await using (SqlCommand statisticsOn = connection.CreateCommand())
        {
            statisticsOn.CommandText = "SET STATISTICS XML ON;";
            await statisticsOn.ExecuteNonQueryAsync();
        }

        await using SqlCommand sqlCommand = connection.CreateCommand();
        sqlCommand.CommandText = command.CommandText;
        sqlCommand.CommandTimeout = 300;
        foreach (RelationalParameter parameter in command.Parameters)
        {
            SqlParameter dbParameter = sqlCommand.CreateParameter();
            dbParameter.ParameterName = parameter.Name;
            dbParameter.Value = parameter.Value ?? DBNull.Value;
            parameter.ConfigureParameter?.Invoke(dbParameter);
            sqlCommand.Parameters.Add(dbParameter);
        }

        List<XDocument> plans = [];
        long? totalCount = null;

        await using (SqlDataReader reader = await sqlCommand.ExecuteReaderAsync())
        {
            do
            {
                bool isShowplan =
                    reader.FieldCount == 1
                    && reader
                        .GetName(0)
                        .Equals("Microsoft SQL Server 2005 XML Showplan", StringComparison.Ordinal);
                bool isCount = reader.FieldCount == 1 && reader.GetName(0) == "__TotalCount";

                while (await reader.ReadAsync())
                {
                    if (isShowplan)
                    {
                        plans.Add(XDocument.Parse(reader.GetString(0)));
                    }
                    else if (isCount)
                    {
                        totalCount = Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture);
                    }
                }
            } while (await reader.NextResultAsync());
        }

        // The evidence itself, written out so a plan change can be read rather than only reported as a
        // failed assertion.
        await TestContext.Out.WriteLineAsync(command.CommandText);
        foreach (XDocument plan in plans)
        {
            await TestContext.Out.WriteLineAsync(plan.ToString(SaveOptions.DisableFormatting));
        }

        XDocument countPlan = plans.Single(IsCountStatementPlan);
        XDocument pagePlan = plans.Single(plan => !IsCountStatementPlan(plan));

        return new CapturedDeletes(
            countPlan,
            pagePlan,
            totalCount ?? throw new InvalidOperationException("The /deletes command returned no total count.")
        );
    }

    private static bool IsCountStatementPlan(XDocument plan) =>
        plan.Descendants(_showplan + "StmtSimple")
            .Any(statement =>
                ((string?)statement.Attribute("StatementText"))?.Contains(
                    "__TotalCount",
                    StringComparison.Ordinal
                ) == true
            );

    /// <summary>
    /// Every operator that reads <c>dms.Descriptor</c>, whichever access method it uses, so an access the
    /// assertions do not anticipate still shows up as a mismatch instead of passing unseen.
    /// </summary>
    private static IReadOnlyList<DescriptorAccess> ReadDescriptorAccesses(XDocument plan) =>
        [
            .. plan.Descendants(_showplan + "RelOp")
                .SelectMany(relOp =>
                    relOp
                        .Elements()
                        .Select(operation => (Operation: operation, Object: DescriptorObject(operation)))
                        .Where(candidate => candidate.Object is not null)
                        .Select(candidate => new DescriptorAccess(
                            PhysicalOp: (string?)relOp.Attribute("PhysicalOp"),
                            Index: (string?)candidate.Object!.Attribute("Index"),
                            Alias: (string?)candidate.Object.Attribute("Alias"),
                            IsLookup: IsTrue(candidate.Operation.Attribute("Lookup")),
                            HasResidualPredicate: candidate.Operation.Element(_showplan + "Predicate")
                                is not null,
                            SeekKeyColumns:
                            [
                                .. candidate
                                    .Operation.Descendants(_showplan + "RangeColumns")
                                    .Elements(_showplan + "ColumnReference")
                                    .Select(column => (string?)column.Attribute("Column") ?? ""),
                            ]
                        ))
                ),
        ];

    private static XElement? DescriptorObject(XElement operation) =>
        operation
            .Elements(_showplan + "Object")
            .FirstOrDefault(element =>
                (string?)element.Attribute("Schema") == "[dms]"
                && (string?)element.Attribute("Table") == "[Descriptor]"
            );

    /// <summary>
    /// Key lookups anywhere in the plan, not only on <c>dms.Descriptor</c>, since a lookup on any table is
    /// a sign the probe's covering assumption no longer holds.
    /// </summary>
    private static IReadOnlyList<string> ReadKeyLookups(XDocument plan) =>
        [
            .. plan.Descendants(_showplan + "IndexScan")
                .Where(indexScan => IsTrue(indexScan.Attribute("Lookup")))
                .Select(indexScan =>
                    indexScan.Element(_showplan + "Object") is { } lookedUp
                        ? $"{(string?)lookedUp.Attribute("Schema")}.{(string?)lookedUp.Attribute("Table")}"
                            + $" {(string?)lookedUp.Attribute("Index")}"
                        : "(unnamed)"
                ),
        ];

    private static IEnumerable<string?> ReadCardinalityEstimationModelVersions(XDocument plan) =>
        plan.Descendants(_showplan + "StmtSimple")
            .Select(statement => (string?)statement.Attribute("CardinalityEstimationModelVersion"));

    private static bool IsTrue(XAttribute? attribute) =>
        attribute is not null && (attribute.Value == "1" || attribute.Value == "true");

    private static string[] ExpectedProbeAliases(ProbeShape probeShape) =>
        probeShape switch
        {
            ProbeShape.DescriptorDeletes => ["[live]"],
            ProbeShape.GradeDeletes => ["[descriptor_0]", "[descriptor_1]"],
            _ => throw new ArgumentOutOfRangeException(nameof(probeShape)),
        };

    private static int TombstoneCountOf(ProbeShape probeShape) =>
        probeShape switch
        {
            ProbeShape.DescriptorDeletes => DescriptorTombstoneCount,
            ProbeShape.GradeDeletes => GradeTombstoneCount,
            _ => throw new ArgumentOutOfRangeException(nameof(probeShape)),
        };

    private static ChangeVersionRange ToWindow(WindowShape windowShape, int tombstoneCount)
    {
        long first = ChangeVersionBase + 1;
        long last = ChangeVersionBase + tombstoneCount;
        long middle = ChangeVersionBase + (tombstoneCount / 2);

        return windowShape switch
        {
            WindowShape.NoBounds => new ChangeVersionRange(null, null),
            WindowShape.MinOnly => new ChangeVersionRange(middle + 1, null),
            WindowShape.MaxOnly => new ChangeVersionRange(null, middle),
            WindowShape.BothFull => new ChangeVersionRange(first, last),
            WindowShape.BothNarrow => new ChangeVersionRange(middle + 1, middle + 100),
            _ => throw new ArgumentOutOfRangeException(nameof(windowShape)),
        };
    }

    /// <summary>
    /// The count the seed implies, worked out from the seed's own rule rather than by asking the database,
    /// so the statement under measurement is checked against something it did not produce.
    /// </summary>
    private static long ExpectedTotalCount(ProbeShape probeShape, ChangeVersionRange window)
    {
        Func<int, bool> isReturned = probeShape switch
        {
            // Only odd ordinals are GradeTypeDescriptor tombstones, and of those the ones at
            // ordinal % 4 == 1 were recreated and are suppressed.
            ProbeShape.DescriptorDeletes => ordinal => ordinal % 4 == 3,
            // No live Grade exists, so nothing is suppressed.
            ProbeShape.GradeDeletes => _ => true,
            _ => throw new ArgumentOutOfRangeException(nameof(probeShape)),
        };

        return Enumerable
            .Range(1, TombstoneCountOf(probeShape))
            .Where(ordinal => IsInWindow(ChangeVersionBase + ordinal, window))
            .LongCount(isReturned);
    }

    private static bool IsInWindow(long changeVersion, ChangeVersionRange window) =>
        (window.MinChangeVersion is not { } min || changeVersion >= min)
        && (window.MaxChangeVersion is not { } max || changeVersion <= max);

    private async Task<int> ReadCompatibilityLevelAsync()
    {
        var rows = await _database.QueryRowsAsync(
            "SELECT [compatibility_level] AS [Level] FROM sys.databases WHERE [name] = DB_NAME();"
        );
        return Convert.ToInt32(rows[0]["Level"], CultureInfo.InvariantCulture);
    }

    private async Task SetCompatibilityLevelAsync(int compatibilityLevel)
    {
        if (await ReadCompatibilityLevelAsync() == compatibilityLevel)
        {
            return;
        }

        await _database.ExecuteNonQueryAsync(
            $"ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = {compatibilityLevel.ToString(CultureInfo.InvariantCulture)};"
        );

        (await ReadCompatibilityLevelAsync()).Should().Be(compatibilityLevel);
    }

    private async Task SeedLiveDescriptorsAsync(
        QualifiedResourceName descriptorResource,
        string descriptorNamespace
    )
    {
        short resourceKeyId = _fixture.MappingSet.ResourceKeyIdByResource[descriptorResource];

        await _database.ExecuteNonQueryAsync(
            """
            WITH [numbers] AS (
                SELECT TOP (@rowCount) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS [Ordinal]
                FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b
            )
            INSERT INTO [dms].[Document] ([DocumentUuid], [ResourceKeyId])
            SELECT NEWID(), @resourceKeyId FROM [numbers];

            INSERT INTO [dms].[Descriptor] (
                [DocumentId],
                [ResourceKeyId],
                [Namespace],
                [CodeValue],
                [ShortDescription],
                [ContentVersion]
            )
            SELECT
                source.[DocumentId],
                @resourceKeyId,
                @namespace,
                CONCAT(N'live-', ROW_NUMBER() OVER (ORDER BY source.[DocumentId])),
                N'Deletes probe plan descriptor',
                source.[ContentVersion]
            FROM [dms].[Document] AS source
            WHERE source.[ResourceKeyId] = @resourceKeyId;
            """,
            new SqlParameter("resourceKeyId", resourceKeyId),
            new SqlParameter("namespace", descriptorNamespace),
            new SqlParameter("rowCount", LiveDescriptorsPerType)
        );
    }

    /// <summary>
    /// Odd ordinals are GradeTypeDescriptor tombstones and even ones AcademicSubjectDescriptor, so the
    /// resource-key filter has to discard half the table. Ordinals with <c>ordinal % 4 == 1</c> name a
    /// live descriptor, cycling through them as repeated delete-and-recreate would, and are suppressed as
    /// recreated; the rest name a value nothing live carries.
    /// </summary>
    private async Task SeedDescriptorTombstonesAsync()
    {
        await _database.ExecuteNonQueryAsync(
            """
            WITH [numbers] AS (
                SELECT TOP (@rowCount) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS [Ordinal]
                FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b
            )
            INSERT INTO [tracked_changes_edfi].[Descriptor] (
                [OldNamespace],
                [OldCodeValue],
                [ResourceKeyId],
                [Id],
                [ChangeVersion],
                [DocumentId]
            )
            SELECT
                CASE WHEN [Ordinal] % 2 = 1 THEN @probedNamespace ELSE @otherNamespace END,
                CASE
                    WHEN [Ordinal] % 4 = 1 THEN CONCAT(N'live-', (([Ordinal] + 3) / 4 - 1) % @liveCount + 1)
                    ELSE CONCAT(N'gone-', [Ordinal])
                END,
                CASE WHEN [Ordinal] % 2 = 1 THEN @probedResourceKeyId ELSE @otherResourceKeyId END,
                NEWID(),
                @changeVersionBase + [Ordinal],
                @documentIdBase + [Ordinal]
            FROM [numbers];
            """,
            new SqlParameter("rowCount", DescriptorTombstoneCount),
            new SqlParameter("liveCount", LiveDescriptorsPerType),
            new SqlParameter("probedNamespace", GradeTypeNamespace),
            new SqlParameter("otherNamespace", AcademicSubjectNamespace),
            new SqlParameter(
                "probedResourceKeyId",
                _fixture.MappingSet.ResourceKeyIdByResource[_gradeTypeDescriptorResource]
            ),
            new SqlParameter(
                "otherResourceKeyId",
                _fixture.MappingSet.ResourceKeyIdByResource[_academicSubjectDescriptorResource]
            ),
            new SqlParameter("changeVersionBase", ChangeVersionBase),
            new SqlParameter("documentIdBase", TombstoneDocumentIdBase)
        );
    }

    /// <summary>
    /// Every Grade tombstone names a live GradeTypeDescriptor and a live GradingPeriodDescriptor, so both
    /// descriptor probes find a row and the recreation join has a descriptor id to compare.
    /// </summary>
    private async Task SeedGradeTombstonesAsync()
    {
        await _database.ExecuteNonQueryAsync(
            """
            WITH [numbers] AS (
                SELECT TOP (@rowCount) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS [Ordinal]
                FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b
            )
            INSERT INTO [tracked_changes_edfi].[Grade] (
                [OldGradeTypeDescriptor_Namespace],
                [OldGradeTypeDescriptor_CodeValue],
                [OldGradingPeriodGradingPeriod_GradingPeriodDescriptor_Namespace],
                [OldGradingPeriodGradingPeriod_GradingPeriodDescriptor_CodeValue],
                [OldGradingPeriodGradingPeriod_GradingPeriodName],
                [OldSchoolId_Unified],
                [OldSchoolYear_Unified],
                [OldStudentSectionAssociation_BeginDate],
                [OldStudentSectionAssociation_LocalCourseCode],
                [OldStudentSectionAssociation_SectionIdentifier],
                [OldStudentSectionAssociation_SessionName],
                [OldStudentSectionAssociation_StudentUniqueId],
                [OldStudentSectionAssociation_Student_DocumentId],
                [Id],
                [ChangeVersion],
                [DocumentId]
            )
            SELECT
                @gradeTypeNamespace,
                CONCAT(N'live-', ([Ordinal] - 1) % @liveCount + 1),
                @gradingPeriodNamespace,
                CONCAT(N'live-', ([Ordinal] * 7 - 1) % @liveCount + 1),
                CONCAT(N'Period ', [Ordinal] % 4),
                255901,
                2026,
                '2026-08-17',
                CONCAT(N'COURSE-', [Ordinal] % 50),
                CONCAT(N'SECTION-', [Ordinal]),
                N'Fall Semester',
                CONCAT(N'S', [Ordinal]),
                @documentIdBase + [Ordinal],
                NEWID(),
                @changeVersionBase + [Ordinal],
                @documentIdBase + [Ordinal]
            FROM [numbers];
            """,
            new SqlParameter("rowCount", GradeTombstoneCount),
            new SqlParameter("liveCount", LiveDescriptorsPerType),
            new SqlParameter("gradeTypeNamespace", GradeTypeNamespace),
            new SqlParameter("gradingPeriodNamespace", GradingPeriodNamespace),
            new SqlParameter("changeVersionBase", ChangeVersionBase),
            new SqlParameter("documentIdBase", TombstoneDocumentIdBase)
        );
    }

    private sealed record CapturedDeletes(XDocument CountPlan, XDocument PagePlan, long TotalCount);

    private sealed record DescriptorAccess(
        string? PhysicalOp,
        string? Index,
        string? Alias,
        bool IsLookup,
        bool HasResidualPredicate,
        IReadOnlyList<string> SeekKeyColumns
    );
}

file sealed record TestTrackedChangeQueryRequest(
    ResourceInfo ResourceInfo,
    ChangeQueryEndpointOperation Operation,
    PaginationParameters PaginationParameters,
    ChangeVersionRange ChangeVersionRange,
    TraceId TraceId,
    RelationalAuthorizationContext AuthorizationContext,
    IReadOnlyList<AuthorizationStrategyEvaluator> AuthorizationStrategyEvaluators,
    MappingSet MappingSet,
    ConcreteResourceModel ResourceModel,
    TrackedChangeTableInfo TrackedChangeTable
) : IRelationalTrackedChangeQueryRequest;
