// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Globalization;
using System.Xml.Linq;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using EdFi.DataManagementService.Core.External.Model;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Data.SqlClient;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Mssql.Tests.Integration;

[TestFixture]
[Category("DatabaseIntegration")]
[Category("MssqlIntegration")]
[Category(MssqlCiShards.Shard3)]
public class Given_Mssql_Natural_Key_Lookup_Database : NaturalKeyLookupDatabaseTests
{
    private static readonly XNamespace Showplan = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    /// <summary>The capture's assignment select; no other statement of the capture command assigns this variable.</summary>
    private const string CaptureAssignmentMarker = "@dms_composite_target_documentid = d.[DocumentId]";

    private const string DescriptorTable = "[dms].[Descriptor]";
    private const string DocumentTable = "[dms].[Document]";
    private const string AttendanceEventTable = "[edfi].[StudentSchoolAttendanceEvent]";
    private const string StudentProgramAssociationTable = "[edfi].[StudentProgramAssociation]";

    private const long AttendanceSchoolId = 255901;
    private const int AttendanceSchoolYear = 2026;
    private const string AttendanceSessionName = "DMS-1724 Attendance";
    private const string AttendanceCategoryNamespace = "uri://ed-fi.org/AttendanceEventCategoryDescriptor";
    private const string BusyCategoryCodeValue = "DMS-1724 Busy";
    private const string QuietCategoryCodeValue = "DMS-1724 Quiet";
    private const string StudentPrefix = "ATT-";
    private const string HeavyStudentUniqueId = "ATT-HEAVY";
    private const string LightStudentUniqueId = "ATT-LIGHT";
    private const string MissStudentUniqueId = "ATT-MISS";
    private const string BusyDayStudentPrefix = "ATT-B-";

    // The busy partial key holds this many students at stage 1, the heavy student among them; the heavy and the
    // miss student each hold this many events on other dates. Stage 2 grows both sides by the growth factor.
    private const int StageOneRowsPerSide = 10;
    private const int GrowthFactor = 100;

    // One page per seek for B-tree depth growth: the category descriptor, School, Session and Student lookups,
    // the root and dms.Document.
    private const int ReadsAllowance = 6;

    private static readonly DateOnly BusyDate = new(2026, 9, 1);
    private static readonly DateOnly QuietDate = new(2026, 10, 15);

    private static readonly QualifiedResourceName StudentSchoolAttendanceEvent = new(
        "Ed-Fi",
        "StudentSchoolAttendanceEvent"
    );

    private MssqlGeneratedDdlTestDatabase _database = null!;

    protected override SqlDialect Dialect => SqlDialect.Mssql;

    protected override DbConnection CreateConnection() => new SqlConnection(_database.ConnectionString);

    private protected override INaturalKeyLookupCommandBuilder CreateBuilder() =>
        new MssqlNaturalKeyLookupCommandBuilder();

    protected override async Task<(IAsyncDisposable Database, MappingSet MappingSet)> ProvisionAsync(
        string fixtureRelativePath
    )
    {
        MssqlConnectionStringGuard.RequireConfiguredForCiOrSkipLocally(
            "Natural-key lookup database tests require a reachable SQL Server admin connection."
        );
        var fixture = MssqlGeneratedDdlFixtureLoader.LoadFromRepositoryRelativePath(
            fixtureRelativePath,
            strict: true
        );
        _database = await MssqlReadCommittedSnapshotDatabase.CreateProvisionedAsync(fixture);

        return (_database, fixture.MappingSet);
    }

    [Test]
    public async Task It_seeks_the_natural_key_index_with_every_key_column_and_every_lookup()
    {
        await ClearProcedureCacheAsync();
        (await CaptureInOwnTransactionAsync(StudentProgramAssociation, SeededAssociationIdentity))
            .Should()
            .Equal(AssociationDocumentId);
        var cached = await ReadCachedCaptureStatementAsync(StudentProgramAssociationTable)
            ?? throw new InvalidOperationException("The capture left no cached statement.");
        var plan = await ReadCachedPlanAsync(cached);
        var rootExecutions = await ReadActualRootAccessExecutionsAsync(
            StudentProgramAssociation,
            SeededAssociationIdentity,
            StudentProgramAssociationTable
        );
        Report("student-program-association", ("reads", cached.LastLogicalReads));

        using (new AssertionScope())
        {
            CaptureShapeProblems(
                    plan,
                    StudentProgramAssociationTable,
                    "[UX_StudentProgramAssociation_NK]",
                    keyColumnCount: 4,
                    lookupTables:
                    [
                        "[edfi].[EducationOrganizationIdentity]",
                        "[edfi].[Program]",
                        "[edfi].[Student]",
                        DescriptorTable,
                    ],
                    dependencies: [(DescriptorTable, "[edfi].[Program]")]
                )
                .Should()
                .BeEmpty("the capture must seek every lookup, then the root once, then dms.Document");
            rootExecutions.Should().Equal([1L], "the root seek must run once for the one request it serves");
        }
    }

    /// <summary>
    /// A lookup keeps its first plan whatever the statistics say later, so the plan it gets on an empty table
    /// must already be the right one. The hint names a constraint of the target, hence every target is checked:
    /// the server refuses a statement whose hint does not fit. One entry binds its values as parameters and
    /// several bind a JSON list, so both forms are checked.
    /// </summary>
    [TestCase(1, "FROM (VALUES (1, ")]
    [TestCase(2, "FROM OPENJSON(")]
    public async Task It_seeks_every_lookup_target_by_its_full_key_before_the_tables_have_data(
        int entryCount,
        string expectedKeySource
    )
    {
        await using var connection = new SqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        await using (var statisticsOn = new SqlCommand("SET STATISTICS XML ON;", connection))
        {
            await statisticsOn.ExecuteNonQueryAsync();
        }

        await using var transaction = await connection.BeginTransactionAsync();
        IRelationalWriteSession session = new RelationalWriteSession(connection, transaction);
        MssqlNaturalKeyLookupCommandBuilder builder = new();
        var probes = MappingSet.NaturalKeyProbeTargets.Values.ToArray();
        probes.Should().NotBeEmpty();

        using AssertionScope scope = new();

        foreach (var probe in probes)
        {
            var target = NaturalKeyLookupTarget.ForProbe(
                probe,
                MappingSet.ResourceKeyIdByResource[probe.Resource]
            );
            var entry = new NaturalKeyLookupEntry([.. probe.KeyColumns.Select(LookupValue)]);
            var command = builder.BuildCommand(
                new NaturalKeyLookupRequest(
                    MappingSet,
                    [new NaturalKeyLookupGroup(1, target, [.. Enumerable.Repeat(entry, entryCount)])]
                )
            );
            command.CommandText.Should().Contain(expectedKeySource);
            var accesses = (await ReadExecutedPlansAsync(session, command))
                .SelectMany(TableAccesses)
                .ToArray();
            var targetTable = $"[{probe.Table.Schema.Value}].[{probe.Table.Name}]";
            // The key of an abstract target does not hold its resource key, so the row found is read as well.
            var targetAccess = accesses
                .Should()
                .ContainSingle(
                    access => access.Table == targetTable && !IsKeyLookup(access.RelOp),
                    targetTable
                )
                .Subject;

            targetAccess.Index.Should().Be($"[{probe.RefKeyName}]", targetTable);
            SeekColumns(targetAccess.RelOp)
                .Should()
                .Equal(probe.KeyColumns.Select(key => key.Column.Value).Distinct(), targetTable);

            var descriptorAccesses = accesses.Where(access => access.Table == DescriptorTable).ToArray();
            descriptorAccesses
                .Should()
                .HaveCount(
                    probe.KeyColumns.Count(key => key.Binding is NaturalKeyProbeKeyBinding.Descriptor),
                    targetTable
                );

            foreach (var descriptorAccess in descriptorAccesses)
            {
                descriptorAccess
                    .Index.Should()
                    .Be($"[{DescriptorProbeTarget.UriLoweredIndexName}]", targetTable);
                SeekColumns(descriptorAccess.RelOp)
                    .Should()
                    .Equal([DescriptorProbeTarget.MssqlUriLoweredColumn, "ResourceKeyId"], targetTable);
            }
        }

        await transaction.RollbackAsync();
    }

    [Test]
    public async Task It_keeps_the_capture_reads_flat_as_the_attendance_event_table_grows()
    {
        try
        {
            var seed = await SeedAttendanceStageOneAsync();
            var hit = AttendanceIdentity(BusyCategoryCodeValue, BusyDate, HeavyStudentUniqueId);
            var miss = AttendanceIdentity(BusyCategoryCodeValue, BusyDate, MissStudentUniqueId);
            var light = AttendanceIdentity(QuietCategoryCodeValue, QuietDate, LightStudentUniqueId);

            await PrepareStageAsync(hit);
            var stageOneHit = await MeasureAttendanceCaptureAsync(hit);
            var stageOneMiss = await MeasureAttendanceCaptureAsync(miss);

            await LoadAttendanceStageTwoAsync(seed);

            await PrepareStageAsync(hit);
            var stageTwoHit = await MeasureAttendanceCaptureAsync(hit);
            var stageTwoMiss = await MeasureAttendanceCaptureAsync(miss);
            var stageTwoLight = await MeasureAttendanceCaptureAsync(light);
            var rootExecutions = await ReadActualRootAccessExecutionsAsync(
                StudentSchoolAttendanceEvent,
                hit,
                AttendanceEventTable
            );

            Report(
                "attendance",
                ("stage-1-hit", stageOneHit.LogicalReads),
                ("stage-1-miss", stageOneMiss.LogicalReads),
                ("stage-2-hit", stageTwoHit.LogicalReads),
                ("stage-2-miss", stageTwoMiss.LogicalReads),
                ("stage-2-light", stageTwoLight.LogicalReads)
            );

            using (new AssertionScope())
            {
                // On a populated table the capture still finds the stored document, and the miss
                // finds nothing.
                stageOneHit.Captured.Should().Equal(seed.HitDocumentId);
                stageTwoHit.Captured.Should().Equal(seed.HitDocumentId);
                stageOneMiss.Captured.Should().BeEmpty();
                stageTwoMiss.Captured.Should().BeEmpty();
                stageTwoLight.Captured.Should().Equal(seed.LightDocumentId);

                // Growth of reads: the gate.
                stageTwoHit
                    .LogicalReads.Should()
                    .BeLessThanOrEqualTo(
                        stageOneHit.LogicalReads + ReadsAllowance,
                        "the hit's reads must not grow with the table"
                    );
                stageTwoMiss
                    .LogicalReads.Should()
                    .BeLessThanOrEqualTo(
                        stageOneMiss.LogicalReads + ReadsAllowance,
                        "the miss's reads must not grow with the table"
                    );

                // Shape.
                CaptureShapeProblems(
                        stageTwoHit.Plan,
                        AttendanceEventTable,
                        "[UX_StudentSchoolAttendanceEvent_NK]",
                        keyColumnCount: 5,
                        lookupTables:
                        [
                            DescriptorTable,
                            "[edfi].[School]",
                            "[edfi].[Session]",
                            "[edfi].[Student]",
                        ],
                        dependencies: []
                    )
                    .Should()
                    .BeEmpty("the capture must seek every lookup, then the root once, then dms.Document");
                rootExecutions
                    .Should()
                    .Equal([1L], "the root seek must run once for the one request it serves");

                // Skew: a heavy student's busy-day event reads what a light student's quiet-day event reads.
                Math.Abs(stageTwoHit.LogicalReads - stageTwoLight.LogicalReads)
                    .Should()
                    .BeLessThanOrEqualTo(ReadsAllowance, "skew in the data must not change the reads");
            }
        }
        finally
        {
            await DeleteAttendanceAsync();
        }
    }

    private sealed record AttendanceSeed(
        long SessionDocumentId,
        int BusyCategoryDescriptorId,
        long HitDocumentId,
        long LightDocumentId
    );

    private sealed record CachedCaptureStatement(
        byte[] PlanHandle,
        int StatementStartOffset,
        int StatementEndOffset,
        long PlanGenerationNum,
        long ExecutionCount,
        long LastLogicalReads
    );

    private sealed record MeasuredCapture(IReadOnlyList<long> Captured, long LogicalReads, XDocument Plan);

    private static DocumentIdentity AttendanceIdentity(
        string categoryCodeValue,
        DateOnly eventDate,
        string studentUniqueId
    ) =>
        new([
            new DocumentIdentityElement(
                new JsonPath("$.attendanceEventCategoryDescriptor"),
                $"{AttendanceCategoryNamespace}#{categoryCodeValue}"
            ),
            new DocumentIdentityElement(
                new JsonPath("$.eventDate"),
                eventDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            ),
            new DocumentIdentityElement(new JsonPath("$.schoolReference.schoolId"), Text(AttendanceSchoolId)),
            new DocumentIdentityElement(
                new JsonPath("$.sessionReference.schoolId"),
                Text(AttendanceSchoolId)
            ),
            new DocumentIdentityElement(
                new JsonPath("$.sessionReference.schoolYear"),
                Text(AttendanceSchoolYear)
            ),
            new DocumentIdentityElement(
                new JsonPath("$.sessionReference.sessionName"),
                AttendanceSessionName
            ),
            new DocumentIdentityElement(new JsonPath("$.studentReference.studentUniqueId"), studentUniqueId),
        ]);

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    private short ResourceKeyId(string resourceName) =>
        MappingSet.ResourceKeyIdByResource[new QualifiedResourceName("Ed-Fi", resourceName)];

    /// <summary>
    /// Runs the production capture on its own connection, in a transaction rolled back as soon as it returns, so
    /// the capture's row lock never outlives it.
    /// </summary>
    private async Task<List<long>> CaptureInOwnTransactionAsync(
        QualifiedResourceName resource,
        DocumentIdentity identity
    )
    {
        await using var connection = new SqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        var captured = await CaptureAsync(connection, transaction, resource, identity);
        await transaction.RollbackAsync();

        return captured;
    }

    private async Task ClearProcedureCacheAsync() =>
        await _database.ExecuteNonQueryAsync("ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;");

    /// <summary>
    /// Compiles each stage against its own statistics: full-scan statistics, an empty plan cache, then one
    /// warm-up capture of <paramref name="warmUp"/>, which compiles the plan and creates the cached row the
    /// measured captures compare against.
    /// </summary>
    private async Task PrepareStageAsync(DocumentIdentity warmUp)
    {
        await _database.ExecuteNonQueryAsync($"UPDATE STATISTICS {AttendanceEventTable} WITH FULLSCAN;");
        await ClearProcedureCacheAsync();
        await CaptureInOwnTransactionAsync(StudentSchoolAttendanceEvent, warmUp);
    }

    /// <summary>
    /// Runs one capture and returns its result, the reads of that execution and the cached plan. The cached row
    /// must keep its plan and statement and count exactly one more execution, or the reads belong to another
    /// execution.
    /// </summary>
    private async Task<MeasuredCapture> MeasureAttendanceCaptureAsync(DocumentIdentity identity)
    {
        var before = await ReadCachedCaptureStatementAsync(AttendanceEventTable)
            ?? throw new InvalidOperationException("Run the warm-up capture before measuring.");

        var captured = await CaptureInOwnTransactionAsync(StudentSchoolAttendanceEvent, identity);

        var after = await ReadCachedCaptureStatementAsync(AttendanceEventTable)
            ?? throw new InvalidOperationException("The measured capture left no cached statement.");

        if (
            !before.PlanHandle.AsSpan().SequenceEqual(after.PlanHandle)
            || before.StatementStartOffset != after.StatementStartOffset
            || before.StatementEndOffset != after.StatementEndOffset
            || before.PlanGenerationNum != after.PlanGenerationNum
            || after.ExecutionCount != before.ExecutionCount + 1
        )
        {
            throw new InvalidOperationException(
                $"The cached capture changed under the measurement: before {before}, after {after}."
            );
        }

        return new MeasuredCapture(captured, after.LastLogicalReads, await ReadCachedPlanAsync(after));
    }

    /// <summary>
    /// The plan cache's row for the capture assignment over <paramref name="rootTable"/> in this database, or
    /// <see langword="null"/> when none is cached.
    /// </summary>
    private async Task<CachedCaptureStatement?> ReadCachedCaptureStatementAsync(string rootTable)
    {
        var rows = await _database.QueryRowsAsync(
            """
            SELECT
                qs.[plan_handle],
                qs.[statement_start_offset],
                qs.[statement_end_offset],
                qs.[plan_generation_num],
                qs.[execution_count],
                qs.[last_logical_reads],
                SUBSTRING(
                    t.[text],
                    qs.[statement_start_offset] / 2 + 1,
                    (
                        CASE qs.[statement_end_offset]
                            WHEN -1 THEN DATALENGTH(t.[text])
                            ELSE qs.[statement_end_offset]
                        END - qs.[statement_start_offset]
                    ) / 2 + 1
                ) AS [StatementText]
            FROM [sys].[dm_exec_query_stats] qs
            CROSS APPLY [sys].[dm_exec_plan_attributes](qs.[plan_handle]) a
            CROSS APPLY [sys].[dm_exec_sql_text](qs.[sql_handle]) t
            WHERE a.[attribute] = N'dbid' AND CONVERT(int, a.[value]) = DB_ID();
            """
        );

        var captures = rows.Where(row =>
                row["StatementText"] is string text
                && text.Contains(CaptureAssignmentMarker, StringComparison.Ordinal)
                && text.Contains($"{rootTable} root", StringComparison.Ordinal)
            )
            .ToList();

        return captures.Count switch
        {
            0 => null,
            1 => new CachedCaptureStatement(
                (byte[])captures[0]["plan_handle"]!,
                Convert.ToInt32(captures[0]["statement_start_offset"], CultureInfo.InvariantCulture),
                Convert.ToInt32(captures[0]["statement_end_offset"], CultureInfo.InvariantCulture),
                Convert.ToInt64(captures[0]["plan_generation_num"], CultureInfo.InvariantCulture),
                Convert.ToInt64(captures[0]["execution_count"], CultureInfo.InvariantCulture),
                Convert.ToInt64(captures[0]["last_logical_reads"], CultureInfo.InvariantCulture)
            ),
            _ => throw new InvalidOperationException(
                $"Expected one cached capture over {rootTable}, but found {captures.Count}."
            ),
        };
    }

    private async Task<XDocument> ReadCachedPlanAsync(CachedCaptureStatement statement)
    {
        var plan = await _database.ExecuteScalarAsync<string>(
            """
            SELECT [query_plan]
            FROM [sys].[dm_exec_text_query_plan](@planHandle, @statementStartOffset, @statementEndOffset);
            """,
            new SqlParameter("@planHandle", statement.PlanHandle),
            new SqlParameter("@statementStartOffset", statement.StatementStartOffset),
            new SqlParameter("@statementEndOffset", statement.StatementEndOffset)
        );

        return XDocument.Parse(plan);
    }

    /// <summary>
    /// Runs the sealed capture command once more under <c>SET STATISTICS XML ON</c>, in a transaction rolled
    /// back right after, and returns the actual executions of each operator that reads
    /// <paramref name="rootTable"/>, summed over its threads. A cached plan does not show how often a seek under
    /// nested loops ran.
    /// </summary>
    private async Task<IReadOnlyList<long>> ReadActualRootAccessExecutionsAsync(
        QualifiedResourceName resource,
        DocumentIdentity identity,
        string rootTable
    )
    {
        var capture = BuildCaptureCommand(resource, identity);

        await using var connection = new SqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        await using (var statisticsOn = new SqlCommand("SET STATISTICS XML ON;", connection))
        {
            await statisticsOn.ExecuteNonQueryAsync();
        }

        await using var transaction = await connection.BeginTransactionAsync();
        var executedPlans = await ReadExecutedPlansAsync(
            new RelationalWriteSession(connection, transaction),
            capture.Command.Command
        );
        await transaction.RollbackAsync();

        return
        [
            .. executedPlans
                .SelectMany(plan => TableAccesses(plan))
                .Where(access => access.Table == rootTable)
                .Select(access =>
                    access
                        .RelOp.Elements(Showplan + "RunTimeInformation")
                        .Elements(Showplan + "RunTimeCountersPerThread")
                        .Sum(counters =>
                            long.Parse(
                                counters.Attribute("ActualExecutions")!.Value,
                                CultureInfo.InvariantCulture
                            )
                        )
                ),
        ];
    }

    /// <summary>
    /// Runs the command on a session with <c>STATISTICS XML</c> on and returns the plans of its statements.
    /// </summary>
    private static async Task<IReadOnlyList<XDocument>> ReadExecutedPlansAsync(
        IRelationalWriteSession session,
        RelationalCommand relationalCommand
    )
    {
        List<XDocument> executedPlans = [];
        await using var command = session.CreateCommand(relationalCommand);
        await using var reader = await command.ExecuteReaderAsync();

        do
        {
            while (await reader.ReadAsync())
            {
                if (
                    reader.FieldCount == 1
                    && reader.GetFieldType(0) == typeof(string)
                    && !await reader.IsDBNullAsync(0)
                    && reader.GetString(0).StartsWith("<ShowPlanXML", StringComparison.Ordinal)
                )
                {
                    executedPlans.Add(XDocument.Parse(reader.GetString(0)));
                }
            }
        } while (await reader.NextResultAsync());

        return executedPlans;
    }

    /// <summary>The columns an operator seeks by equality, in index order.</summary>
    private static IEnumerable<string> SeekColumns(XElement relOp) =>
        relOp
            .Elements(Showplan + "IndexScan")
            .Descendants(Showplan + "SeekKeys")
            .Elements(Showplan + "Prefix")
            .Where(prefix => prefix.Attribute("ScanType")?.Value == "EQ")
            .Elements(Showplan + "RangeColumns")
            .Elements(Showplan + "ColumnReference")
            .Select(column => column.Attribute("Column")!.Value);

    private static object LookupValue(NaturalKeyProbeKeyColumn keyColumn) =>
        keyColumn.Binding switch
        {
            NaturalKeyProbeKeyBinding.Descriptor => "uri://ed-fi.org/Descriptor#Value",
            NaturalKeyProbeKeyBinding.Scalar scalar => scalar.ScalarType.Kind switch
            {
                ScalarKind.String => "Value",
                ScalarKind.Int16 => (short)1,
                ScalarKind.Int32 => 1,
                ScalarKind.Int64 => 1L,
                ScalarKind.Decimal => 1m,
                ScalarKind.Boolean => true,
                ScalarKind.Date => BusyDate,
                ScalarKind.DateTime => BusyDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                ScalarKind.Time => TimeOnly.MinValue,
                _ => throw new InvalidOperationException($"No lookup value for {scalar.ScalarType.Kind}."),
            },
            _ => throw new InvalidOperationException($"No lookup value for {keyColumn.Binding}."),
        };

    private static bool IsKeyLookup(XElement relOp) =>
        relOp.Element(Showplan + "IndexScan")?.Attribute("Lookup")?.Value is "1" or "true";

    /// <summary>
    /// Every operator that reads a table, in plan order. Showplan XML lists a nested-loops join's outer input
    /// before its inner input, so this is the order in which the operators first run.
    /// </summary>
    private static IReadOnlyList<(
        XElement RelOp,
        string PhysicalOp,
        string Table,
        string? Index
    )> TableAccesses(XDocument plan) =>
        [
            .. plan.Descendants(Showplan + "RelOp")
                .Select(relOp =>
                    (
                        RelOp: relOp,
                        Object: relOp
                            .Elements()
                            .Where(element => element.Name.LocalName is "IndexScan" or "TableScan")
                            .Elements(Showplan + "Object")
                            .FirstOrDefault()
                    )
                )
                .Where(access => access.Object is not null)
                .Select(access =>
                    (
                        access.RelOp,
                        PhysicalOp: access.RelOp.Attribute("PhysicalOp")!.Value,
                        Table: $"{access.Object!.Attribute("Schema")?.Value}.{access.Object.Attribute("Table")?.Value}",
                        Index: access.Object.Attribute("Index")?.Value
                    )
                ),
        ];

    /// <summary>
    /// What keeps <paramref name="plan"/> from the capture's required shape: one seek of the root's natural-key
    /// index on every key column, a seek for every lookup, a clustered seek of <c>dms.Document</c>, no scan or
    /// hash join, and the lookups ahead of the root, a descriptor ahead of the reference that uses it, and
    /// <c>dms.Document</c> last.
    /// </summary>
    private static List<string> CaptureShapeProblems(
        XDocument plan,
        string rootTable,
        string naturalKeyIndex,
        int keyColumnCount,
        IReadOnlyList<string> lookupTables,
        IReadOnlyList<(string Before, string After)> dependencies
    )
    {
        List<string> problems = [];
        var accesses = TableAccesses(plan);

        int FirstAccess(string table) => accesses.ToList().FindIndex(access => access.Table == table);

        foreach (
            var forbidden in plan.Descendants(Showplan + "RelOp")
                .Select(relOp => relOp.Attribute("PhysicalOp")!.Value)
                .Where(physicalOp =>
                    physicalOp is "Index Scan" or "Clustered Index Scan" or "Table Scan" or "Hash Match"
                )
        )
        {
            problems.Add($"The plan has a {forbidden}.");
        }

        var rootAccesses = accesses.Where(access => access.Table == rootTable).ToList();

        if (rootAccesses.Count != 1)
        {
            problems.Add($"The plan reads {rootTable} {rootAccesses.Count} times instead of once.");
        }

        foreach (var root in rootAccesses)
        {
            var prefixes = root
                .RelOp.Descendants(Showplan + "SeekKeys")
                .Elements(Showplan + "Prefix")
                .ToList();
            var seekColumnCount = prefixes
                .Elements(Showplan + "RangeColumns")
                .Elements(Showplan + "ColumnReference")
                .Count();

            if (
                root.PhysicalOp != "Index Seek"
                || root.Index != naturalKeyIndex
                || seekColumnCount != keyColumnCount
                || prefixes.Exists(prefix => prefix.Attribute("ScanType")?.Value != "EQ")
                || root.RelOp.Descendants(Showplan + "StartRange").Any()
                || root.RelOp.Descendants(Showplan + "EndRange").Any()
            )
            {
                problems.Add(
                    $"{rootTable} is read by {root.PhysicalOp} on {root.Index} with {seekColumnCount} equality "
                        + $"seek columns, not by one Index Seek on {naturalKeyIndex} with {keyColumnCount}."
                );
            }
        }

        foreach (var lookupTable in lookupTables)
        {
            var lookups = accesses.Where(access => access.Table == lookupTable).ToList();

            if (lookups.Count == 0)
            {
                problems.Add($"The plan never reads the lookup table {lookupTable}.");
            }

            problems.AddRange(
                lookups
                    .Where(access => access.PhysicalOp is not ("Index Seek" or "Clustered Index Seek"))
                    .Select(access => $"{lookupTable} is read by {access.PhysicalOp}, not a seek.")
            );

            if (FirstAccess(lookupTable) > FirstAccess(rootTable))
            {
                problems.Add($"{lookupTable} is read after {rootTable}.");
            }
        }

        var documentAccesses = accesses.Where(access => access.Table == DocumentTable).ToList();

        if (
            documentAccesses.Count == 0
            || documentAccesses.Exists(access => access.PhysicalOp != "Clustered Index Seek")
        )
        {
            problems.Add($"{DocumentTable} is not read only by clustered seeks.");
        }

        if (accesses.Count > 0 && accesses[^1].Table != DocumentTable)
        {
            problems.Add($"{DocumentTable} is not the last table read; {accesses[^1].Table} is.");
        }

        problems.AddRange(
            dependencies
                .Where(dependency => FirstAccess(dependency.Before) > FirstAccess(dependency.After))
                .Select(dependency => $"{dependency.Before} is read after {dependency.After}, which uses it.")
        );

        return problems;
    }

    /// <summary>Writes each measurement's reads to the test output.</summary>
    private static void Report(string name, params (string Label, long LogicalReads)[] measurements)
    {
        foreach (var (label, logicalReads) in measurements)
        {
            TestContext.Out.WriteLine($"{name} {label}: {logicalReads} logical reads");
        }
    }

    /// <summary>
    /// Commits the attendance prerequisites and the stage-1 events on the test's own connection: two category
    /// descriptors, a term descriptor, school year 2026, a session on School 255901, the heavy, light and miss
    /// students and the busy-day students of both stages.
    /// </summary>
    private async Task<AttendanceSeed> SeedAttendanceStageOneAsync()
    {
        await using var connection = new SqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();

        var busyCategory = await InsertDescriptorAsync(
            connection,
            transaction,
            "AttendanceEventCategoryDescriptor",
            AttendanceCategoryNamespace,
            BusyCategoryCodeValue
        );
        var quietCategory = await InsertDescriptorAsync(
            connection,
            transaction,
            "AttendanceEventCategoryDescriptor",
            AttendanceCategoryNamespace,
            QuietCategoryCodeValue
        );
        var term = await InsertDescriptorAsync(
            connection,
            transaction,
            "TermDescriptor",
            "uri://ed-fi.org/TermDescriptor",
            "DMS-1724 Term"
        );
        var schoolYearDocumentId = await InsertDocumentAsync(connection, transaction, "SchoolYearType");
        await ExecuteAsync(
            connection,
            transaction,
            """
            INSERT INTO [edfi].[SchoolYearType] ([DocumentId], [CurrentSchoolYear], [SchoolYear], [SchoolYearDescription])
            VALUES (@documentId, 1, @schoolYear, N'2025-2026');
            """,
            ("@documentId", schoolYearDocumentId),
            ("@schoolYear", AttendanceSchoolYear)
        );
        var sessionDocumentId = await InsertDocumentAsync(connection, transaction, "Session");
        await ExecuteAsync(
            connection,
            transaction,
            """
            INSERT INTO [edfi].[Session] (
                [DocumentId], [SchoolYear_DocumentId], [SchoolYear_SchoolYear], [School_DocumentId], [School_SchoolId],
                [TermDescriptor_DescriptorId], [BeginDate], [EndDate], [SessionName], [TotalInstructionalDays]
            )
            VALUES (
                @documentId, @schoolYearDocumentId, @schoolYear, @schoolDocumentId, @schoolId,
                @term, '2025-08-01', '2029-07-31', @sessionName, 180
            );
            """,
            ("@documentId", sessionDocumentId),
            ("@schoolYearDocumentId", schoolYearDocumentId),
            ("@schoolYear", AttendanceSchoolYear),
            ("@schoolDocumentId", SchoolDocumentId),
            ("@schoolId", AttendanceSchoolId),
            ("@term", term),
            ("@sessionName", AttendanceSessionName)
        );

        // Every student is seeded before stage 1, so only the events grow; the miss student's reference resolves.
        await ExecuteAsync(
            connection,
            transaction,
            """
            CREATE TABLE #student ([StudentUniqueId] nvarchar(32) NOT NULL PRIMARY KEY, [DocumentUuid] uniqueidentifier NOT NULL DEFAULT NEWID());

            INSERT INTO #student ([StudentUniqueId]) VALUES (@heavy), (@light), (@miss);

            INSERT INTO #student ([StudentUniqueId])
            SELECT TOP (@busyDayStudentCount)
                CONCAT(@busyDayPrefix, FORMAT(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 'D6'))
            FROM [sys].[all_objects] a CROSS JOIN [sys].[all_objects] b;

            INSERT INTO [dms].[Document] ([DocumentUuid], [ResourceKeyId])
            SELECT [DocumentUuid], @resourceKeyId FROM #student;

            INSERT INTO [edfi].[Student] ([DocumentId], [BirthDate], [FirstName], [LastSurname], [StudentUniqueId])
            SELECT d.[DocumentId], '2010-01-01', N'Ada', N'Attendance', s.[StudentUniqueId]
            FROM #student s
            INNER JOIN [dms].[Document] d ON d.[DocumentUuid] = s.[DocumentUuid];

            DROP TABLE #student;
            """,
            ("@heavy", HeavyStudentUniqueId),
            ("@light", LightStudentUniqueId),
            ("@miss", MissStudentUniqueId),
            ("@busyDayStudentCount", StageOneRowsPerSide * GrowthFactor),
            ("@busyDayPrefix", BusyDayStudentPrefix),
            ("@resourceKeyId", ResourceKeyId("Student"))
        );

        // Stage 1: the heavy student and the first busy-day students on the busy partial key, the heavy and the
        // miss student on other dates, and the light student's one event on a quiet category and date.
        await InsertBusyDayEventsAsync(
            connection,
            transaction,
            sessionDocumentId,
            busyCategory,
            1,
            StageOneRowsPerSide - 1
        );
        await InsertEventsAsync(
            connection,
            transaction,
            sessionDocumentId,
            "SELECT @busyCategory, @busyDate, @heavy UNION ALL SELECT @quietCategory, @quietDate, @light",
            ("@busyCategory", busyCategory),
            ("@busyDate", BusyDate.ToDateTime(TimeOnly.MinValue)),
            ("@heavy", HeavyStudentUniqueId),
            ("@quietCategory", quietCategory),
            ("@quietDate", QuietDate.ToDateTime(TimeOnly.MinValue)),
            ("@light", LightStudentUniqueId)
        );
        await InsertOtherDateEventsAsync(
            connection,
            transaction,
            sessionDocumentId,
            busyCategory,
            1,
            StageOneRowsPerSide
        );

        await transaction.CommitAsync();

        return new AttendanceSeed(
            sessionDocumentId,
            busyCategory,
            await ReadEventDocumentIdAsync(busyCategory, BusyDate, HeavyStudentUniqueId),
            await ReadEventDocumentIdAsync(quietCategory, QuietDate, LightStudentUniqueId)
        );
    }

    /// <summary>
    /// Commits stage 2: both reads SQL Server can choose for the inline predicate grow to the growth factor
    /// times their stage-1 size, the busy partial key by student and the heavy and miss students by date. The
    /// miss key is never loaded.
    /// </summary>
    private async Task LoadAttendanceStageTwoAsync(AttendanceSeed seed)
    {
        await using var connection = new SqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();

        await InsertBusyDayEventsAsync(
            connection,
            transaction,
            seed.SessionDocumentId,
            seed.BusyCategoryDescriptorId,
            StageOneRowsPerSide,
            StageOneRowsPerSide * GrowthFactor - 1
        );
        await InsertOtherDateEventsAsync(
            connection,
            transaction,
            seed.SessionDocumentId,
            seed.BusyCategoryDescriptorId,
            StageOneRowsPerSide + 1,
            StageOneRowsPerSide * GrowthFactor
        );

        await transaction.CommitAsync();
    }

    private Task InsertBusyDayEventsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        long sessionDocumentId,
        int busyCategory,
        int firstStudent,
        int lastStudent
    ) =>
        InsertEventsAsync(
            connection,
            transaction,
            sessionDocumentId,
            """
            SELECT @busyCategory, @busyDate, [StudentUniqueId]
            FROM [edfi].[Student]
            WHERE [StudentUniqueId] BETWEEN @firstStudent AND @lastStudent
            """,
            ("@busyCategory", busyCategory),
            ("@busyDate", BusyDate.ToDateTime(TimeOnly.MinValue)),
            ("@firstStudent", $"{BusyDayStudentPrefix}{firstStudent:D6}"),
            ("@lastStudent", $"{BusyDayStudentPrefix}{lastStudent:D6}")
        );

    /// <summary>The heavy and the miss student's events on the busy category, on the days after the busy date.</summary>
    private Task InsertOtherDateEventsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        long sessionDocumentId,
        int busyCategory,
        int firstDay,
        int lastDay
    ) =>
        InsertEventsAsync(
            connection,
            transaction,
            sessionDocumentId,
            """
            SELECT @busyCategory, DATEADD(day, n.[Day], @busyDate), s.[StudentUniqueId]
            FROM (
                SELECT TOP (@lastDay - @firstDay + 1)
                    @firstDay - 1 + ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS [Day]
                FROM [sys].[all_objects] a CROSS JOIN [sys].[all_objects] b
            ) n
            CROSS JOIN (VALUES (@heavy), (@miss)) s ([StudentUniqueId])
            """,
            ("@busyCategory", busyCategory),
            ("@busyDate", BusyDate.ToDateTime(TimeOnly.MinValue)),
            ("@firstDay", firstDay),
            ("@lastDay", lastDay),
            ("@heavy", HeavyStudentUniqueId),
            ("@miss", MissStudentUniqueId)
        );

    /// <summary>
    /// Inserts one attendance event, with its document, for each (category, date, student) row
    /// <paramref name="sourceSql"/> selects, all on the seeded session.
    /// </summary>
    private Task InsertEventsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        long sessionDocumentId,
        string sourceSql,
        params (string Name, object Value)[] sourceParameters
    ) =>
        ExecuteAsync(
            connection,
            transaction,
            $"""
            CREATE TABLE #event (
                [Category] int NOT NULL,
                [EventDate] date NOT NULL,
                [StudentUniqueId] nvarchar(32) NOT NULL,
                [DocumentUuid] uniqueidentifier NOT NULL DEFAULT NEWID()
            );

            INSERT INTO #event ([Category], [EventDate], [StudentUniqueId])
            {sourceSql};

            INSERT INTO [dms].[Document] ([DocumentUuid], [ResourceKeyId])
            SELECT [DocumentUuid], @eventResourceKeyId FROM #event;

            INSERT INTO {AttendanceEventTable} (
                [DocumentId], [SchoolId_Unified], [School_DocumentId], [Session_DocumentId], [Session_SchoolYear],
                [Session_SessionName], [Student_DocumentId], [Student_StudentUniqueId],
                [AttendanceEventCategoryDescriptor_DescriptorId], [EventDate]
            )
            SELECT
                d.[DocumentId], @schoolId, @schoolDocumentId, @sessionDocumentId, @schoolYear,
                @sessionName, s.[DocumentId], s.[StudentUniqueId], e.[Category], e.[EventDate]
            FROM #event e
            INNER JOIN [dms].[Document] d ON d.[DocumentUuid] = e.[DocumentUuid]
            INNER JOIN [edfi].[Student] s ON s.[StudentUniqueId] = e.[StudentUniqueId];

            DROP TABLE #event;
            """,
            [
                .. sourceParameters,
                ("@eventResourceKeyId", ResourceKeyId("StudentSchoolAttendanceEvent")),
                ("@schoolId", AttendanceSchoolId),
                ("@schoolDocumentId", SchoolDocumentId),
                ("@sessionDocumentId", sessionDocumentId),
                ("@schoolYear", AttendanceSchoolYear),
                ("@sessionName", AttendanceSessionName),
            ]
        );

    private Task<long> ReadEventDocumentIdAsync(int category, DateOnly eventDate, string studentUniqueId) =>
        _database.ExecuteScalarAsync<long>(
            $"""
            SELECT [DocumentId]
            FROM {AttendanceEventTable}
            WHERE [AttendanceEventCategoryDescriptor_DescriptorId] = @category
                AND [EventDate] = @eventDate
                AND [Student_StudentUniqueId] = @studentUniqueId;
            """,
            new SqlParameter("@category", category),
            new SqlParameter("@eventDate", eventDate.ToDateTime(TimeOnly.MinValue)),
            new SqlParameter("@studentUniqueId", studentUniqueId)
        );

    /// <summary>
    /// Deletes every row the attendance test added, so the inherited tests see the base seed alone again.
    /// </summary>
    private Task DeleteAttendanceAsync() =>
        _database.ExecuteNonQueryAsync(
            $"""
            DECLARE @documents TABLE ([DocumentId] bigint NOT NULL PRIMARY KEY);

            DELETE FROM {AttendanceEventTable} OUTPUT deleted.[DocumentId] INTO @documents;
            DELETE FROM [edfi].[Student] OUTPUT deleted.[DocumentId] INTO @documents
            WHERE [StudentUniqueId] LIKE @studentPrefix;
            DELETE FROM [edfi].[Session] OUTPUT deleted.[DocumentId] INTO @documents
            WHERE [SessionName] = @sessionName;
            DELETE FROM [edfi].[SchoolYearType] OUTPUT deleted.[DocumentId] INTO @documents
            WHERE [SchoolYear] = @schoolYear;
            DELETE FROM {DescriptorTable} OUTPUT deleted.[DocumentId] INTO @documents
            WHERE [CodeValue] LIKE N'DMS-1724 %';
            DELETE d FROM {DocumentTable} d INNER JOIN @documents x ON x.[DocumentId] = d.[DocumentId];
            """,
            new SqlParameter("@studentPrefix", $"{StudentPrefix}%"),
            new SqlParameter("@sessionName", AttendanceSessionName),
            new SqlParameter("@schoolYear", AttendanceSchoolYear)
        );

    private async Task<long> InsertDocumentAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string resourceName
    ) =>
        Convert.ToInt64(
            await ScalarAsync(
                connection,
                transaction,
                $"""
                DECLARE @ids TABLE ([DocumentId] bigint NOT NULL);
                INSERT INTO {DocumentTable} ([DocumentUuid], [ResourceKeyId])
                OUTPUT inserted.[DocumentId] INTO @ids
                VALUES (NEWID(), @resourceKeyId);
                SELECT [DocumentId] FROM @ids;
                """,
                ("@resourceKeyId", ResourceKeyId(resourceName))
            ),
            CultureInfo.InvariantCulture
        );

    private async Task<int> InsertDescriptorAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string descriptorResourceName,
        string descriptorNamespace,
        string codeValue
    )
    {
        var documentId = await InsertDocumentAsync(connection, transaction, descriptorResourceName);

        return Convert.ToInt32(
            await ScalarAsync(
                connection,
                transaction,
                $"""
                DECLARE @ids TABLE ([DescriptorId] int NOT NULL);
                INSERT INTO {DescriptorTable} ([DocumentId], [ResourceKeyId], [Namespace], [CodeValue], [ShortDescription])
                OUTPUT inserted.[DescriptorId] INTO @ids
                VALUES (@documentId, @resourceKeyId, @namespace, @codeValue, @codeValue);
                SELECT [DescriptorId] FROM @ids;
                """,
                ("@documentId", documentId),
                ("@resourceKeyId", ResourceKeyId(descriptorResourceName)),
                ("@namespace", descriptorNamespace),
                ("@codeValue", codeValue)
            ),
            CultureInfo.InvariantCulture
        );
    }

    private static async Task ExecuteAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string sql,
        params (string Name, object Value)[] parameters
    )
    {
        await using var command = CreateCommand(connection, transaction, sql, parameters);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string sql,
        params (string Name, object Value)[] parameters
    )
    {
        await using var command = CreateCommand(connection, transaction, sql, parameters);
        return await command.ExecuteScalarAsync();
    }

    private static SqlCommand CreateCommand(
        SqlConnection connection,
        SqlTransaction transaction,
        string sql,
        (string Name, object Value)[] parameters
    )
    {
        var command = new SqlCommand(sql, connection, transaction) { CommandTimeout = 600 };

        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return command;
    }
}
