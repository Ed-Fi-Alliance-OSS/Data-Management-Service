// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using EdFi.DataManagementService.Core.Backend;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Core.External.Model;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Mssql.Tests.Integration;

/// <summary>
/// SQL Server keys a cached plan on a batch's parameter declarations, so a write whose declarations follow its
/// values compiles again for each new combination of string lengths, decimal scales and nulls. These tests
/// repeat real resource and descriptor writes with varied values and read the plan cache to show each write
/// batch keeps one cached plan, and send declared parameters to the server to show what it received and
/// stored.
/// </summary>
[TestFixture]
[NonParallelizable] // Both plan cache queries can hit SQL Server error 952 while another fixture drops its database.
[Category("DatabaseIntegration")]
[Category("MssqlIntegration")]
[Category(MssqlCiShards.Shard2)]
public class Given_MssqlWriteParameterDeclarations
{
    private const string FixtureRelativePath =
        "src/dms/backend/EdFi.DataManagementService.Backend.Ddl.Tests.Unit/Fixtures/focused/stable-key-update-semantics";

    private const string DescriptorNamespace = "uri://ed-fi.org/AddressTypeDescriptor";
    private const string SeededAddressTypeDescriptorUri = DescriptorNamespace + "#Physical";
    private const int MeasuredCycleCount = 6;

    /// <summary>
    /// The first warm-up cycle compiles the POST capture against empty resource tables, and SQL Server recompiles
    /// a statement compiled against an empty table once that table gains rows. The second warm-up cycle absorbs
    /// that one-time, data-driven recompile, so the measured window sees only what the declarations cause.
    /// </summary>
    private const int WarmUpCycleCount = 2;

    private static readonly ResourceInfo _schoolResourceInfo = new(
        ProjectName: new ProjectName("Ed-Fi"),
        ResourceName: new ResourceName("School"),
        IsDescriptor: false,
        ResourceVersion: new SemVer("1.0.0"),
        AllowIdentityUpdates: false
    );

    private static readonly ResourceInfo _addressTypeDescriptorResourceInfo = new(
        ProjectName: new ProjectName("Ed-Fi"),
        ResourceName: new ResourceName("AddressTypeDescriptor"),
        IsDescriptor: true,
        ResourceVersion: new SemVer("1.0.0"),
        AllowIdentityUpdates: false
    );

    /// <summary>String lengths per cycle, warm-up cycles first. Each field caps them at its own width.</summary>
    private static readonly int[] _lengthsByCycle = [9, 14, 30, 2, 17, 29, 3, 24];

    private MappingSet _mappingSet = null!;
    private MssqlGeneratedDdlTestDatabase _database = null!;
    private ServiceProvider _serviceProvider = null!;
    private RelationalWriteSessionCommandRecorder _sessionRecorder = null!;
    private RecordingRelationalCommandExecutorTexts _executorRecorder = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        if (!MssqlTestDatabaseHelper.IsConfigured())
        {
            Assert.Ignore(
                "SQL Server integration tests require a MssqlAdmin connection string in appsettings.Test.json"
            );
        }

        var fixture = MssqlGeneratedDdlFixtureLoader.LoadFromRepositoryRelativePath(FixtureRelativePath);
        _mappingSet = fixture.MappingSet;
        _database = await MssqlGeneratedDdlTestDatabase.CreateProvisionedAsync(fixture.GeneratedDdl);
        _serviceProvider = CreateServiceProvider();
        _sessionRecorder = _serviceProvider.GetRequiredService<RelationalWriteSessionCommandRecorder>();
        _executorRecorder = _serviceProvider.GetRequiredService<RecordingRelationalCommandExecutorTexts>();

        (
            await UpsertAsync(
                CreateDescriptorUpsertRequest("Physical", "Physical", new DocumentUuid(Guid.NewGuid()))
            )
        )
            .Should()
            .BeOfType<UpsertResult.InsertSuccess>();
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_serviceProvider is not null)
        {
            await _serviceProvider.DisposeAsync();
        }

        if (_database is not null)
        {
            await _database.DisposeAsync();
        }
    }

    [Test]
    public async Task It_keeps_one_cached_plan_per_write_batch_when_values_vary()
    {
        for (var cycle = 0; cycle < WarmUpCycleCount; cycle++)
        {
            await RunCycleAsync(cycle);
        }

        var warm = await ReadPlanCacheAsync();
        var lastCycle = WarmUpCycleCount + MeasuredCycleCount - 1;

        for (var cycle = WarmUpCycleCount; cycle <= lastCycle; cycle++)
        {
            if (cycle == lastCycle)
            {
                // The bodies of one measured cycle, through both transports, are the batches under test.
                _sessionRecorder.Reset();
                _executorRecorder.Reset();
            }

            await RunCycleAsync(cycle);
        }

        var measured = await ReadPlanCacheAsync();
        string[] bodies =
        [
            .. _sessionRecorder
                .Commands.Select(command => command.CommandText)
                .Concat(_executorRecorder.CommandTexts)
                .Distinct(StringComparer.Ordinal),
        ];

        WriteDiagnostics(bodies, warm, measured);
        AssertTheExpectedBatchesWereRecorded(bodies);

        foreach (var body in bodies)
        {
            var label = Label(body);

            measured
                .Batches.Where(batch => batch.Body == body)
                .Select(batch => batch.Declarations)
                .Should()
                .ContainSingle($"{label} must keep exactly one cached plan and declaration list");

            var statements = measured.Statements.Where(statement => statement.Body == body).ToArray();
            statements.Should().NotBeEmpty($"{label} must have run");

            foreach (var statement in statements)
            {
                var warmStatement = warm.Statements.SingleOrDefault(candidate =>
                    candidate.PlanHandle == statement.PlanHandle && candidate.Offset == statement.Offset
                );

                warmStatement
                    .Should()
                    .NotBeNull($"{label} statement at offset {statement.Offset} must reuse its warm-up plan");
                statement
                    .PlanGenerationNum.Should()
                    .Be(
                        warmStatement!.PlanGenerationNum,
                        $"{label} statement at offset {statement.Offset} must not recompile"
                    );
                (statement.ExecutionCount - warmStatement.ExecutionCount)
                    .Should()
                    .BeGreaterThanOrEqualTo(
                        MeasuredCycleCount,
                        $"{label} statement at offset {statement.Offset} must run in every measured cycle"
                    );
            }
        }
    }

    private static IEnumerable<TestCaseData> DeclarationCases()
    {
        foreach (var scale in new[] { 2, 0 })
        {
            foreach (var value in new[] { "1", "1.2", "1.235", "-1.235", "2.5", "-2.5", null })
            {
                yield return DecimalCase(5, scale, value);
            }
        }

        yield return DecimalCase(38, 30, "1.25");
        yield return new TestCaseData(
            new RelationalScalarType(ScalarKind.DateTime),
            new DateTime(1700, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            "1700-01-01T00:00:00",
            "datetime2(7)",
            "datetime2",
            27,
            7
        ).SetName("{m}(datetime2(7), 1700-01-01T00:00:00Z)");

        static TestCaseData DecimalCase(int precision, int scale, string? value) =>
            new TestCaseData(
                new RelationalScalarType(ScalarKind.Decimal, Decimal: (precision, scale)),
                value is null ? null : decimal.Parse(value, CultureInfo.InvariantCulture),
                value,
                $"decimal({precision},{scale})",
                "decimal",
                precision,
                scale
            ).SetName($"{{m}}(decimal({precision},{scale}), {value ?? "null"})");
    }

    /// <summary>
    /// What SQL Server received is the column's type whatever the value, and what it stored is what its own
    /// conversion of the same literal to the column's type gives.
    /// </summary>
    [TestCaseSource(nameof(DeclarationCases))]
    public async Task It_sends_and_stores_the_column_type(
        RelationalScalarType scalarType,
        object? value,
        string? literal,
        string columnType,
        string expectedBaseType,
        int expectedPrecision,
        int expectedScale
    )
    {
        await using var connection = new SqlConnection(_database.ConnectionString);
        await connection.OpenAsync();

        if (value is null)
        {
            (await ReadNullDeclarationAsync(connection, scalarType))
                .Should()
                .Be($"(@v {columnType})", "a null must be declared as the column's type");
        }
        else
        {
            await using var received = CreateCommand(
                connection,
                """
                SELECT
                    CONVERT(nvarchar(128), SQL_VARIANT_PROPERTY(CAST(@v AS sql_variant), 'BaseType')),
                    CONVERT(int, SQL_VARIANT_PROPERTY(CAST(@v AS sql_variant), 'Precision')),
                    CONVERT(int, SQL_VARIANT_PROPERTY(CAST(@v AS sql_variant), 'Scale'));
                """,
                scalarType,
                value
            );
            await using var reader = await received.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue();
            (reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2))
                .Should()
                .Be((expectedBaseType, expectedPrecision, expectedScale));
        }

        await using var stored = CreateCommand(
            connection,
            $"""
            CREATE TABLE #stored (v {columnType} NULL);
            INSERT INTO #stored (v) VALUES (@v);
            SELECT
                CASE WHEN (v IS NULL AND @literal IS NULL) OR v = CAST(@literal AS {columnType}) THEN 1 ELSE 0 END,
                CONVERT(nvarchar(80), v)
            FROM #stored;
            DROP TABLE #stored;
            """,
            scalarType,
            value
        );
        stored.Parameters.Add(
            new SqlParameter("@literal", SqlDbType.NVarChar, 80) { Value = (object?)literal ?? DBNull.Value }
        );
        await using var storedReader = await stored.ExecuteReaderAsync();
        (await storedReader.ReadAsync()).Should().BeTrue();
        var storedText = await storedReader.IsDBNullAsync(1) ? "null" : storedReader.GetString(1);
        storedReader
            .GetInt32(0)
            .Should()
            .Be(
                1,
                $"{literal ?? "null"} stored as {storedText}, which must equal SQL Server's own {columnType} conversion"
            );
    }

    /// <summary>
    /// A null has no variant properties, so its declaration is read from the cached text of a batch that
    /// carries a unique marker.
    /// </summary>
    private static async Task<string> ReadNullDeclarationAsync(
        SqlConnection connection,
        RelationalScalarType scalarType
    )
    {
        var marker = $"dms1721-null-declaration-{Guid.NewGuid():N}";

        await using (
            var probe = CreateCommand(connection, $"/* {marker} */ SELECT @v AS v;", scalarType, null)
        )
        {
            await probe.ExecuteScalarAsync();
        }

        await using var cache = new SqlCommand(
            """
            SELECT st.[text]
            FROM sys.dm_exec_cached_plans AS cp
            CROSS APPLY sys.dm_exec_sql_text(cp.plan_handle) AS st
            CROSS APPLY sys.dm_exec_plan_attributes(cp.plan_handle) AS pa
            WHERE pa.attribute = N'dbid' AND CONVERT(int, pa.[value]) = DB_ID()
                AND st.[text] COLLATE Latin1_General_BIN2 LIKE N'%' + @marker + N'%'
                AND st.[text] COLLATE Latin1_General_BIN2 NOT LIKE N'%dm[_]exec[_]%';
            """,
            connection
        );
        cache.Parameters.Add(new SqlParameter("@marker", SqlDbType.NVarChar, 100) { Value = marker });
        List<string> texts = [];
        await using var reader = await cache.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            texts.Add(reader.GetString(0));
        }

        texts.Should().ContainSingle($"the probe batch marked {marker} must be cached once");
        return CachedBatchText.Split(texts[0]).Declarations;
    }

    private static SqlCommand CreateCommand(
        SqlConnection connection,
        string commandText,
        RelationalScalarType scalarType,
        object? value
    )
    {
        var command = new SqlCommand(commandText, connection);
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@v";
        parameter.Value = value ?? DBNull.Value;
        MssqlParameterDeclarations.For(scalarType)(parameter);
        command.Parameters.Add(parameter);
        return command;
    }

    // ── One write cycle ──────────────────────────────────────────────────

    /// <summary>
    /// A school POST, a PUT of that school, a descriptor POST and a PUT of that descriptor. Every string's
    /// length follows the cycle, and the school's optional <c>shortName</c> is present on one write of each
    /// cycle and absent on the other. Row counts never change, so every cycle issues the same batch bodies.
    /// </summary>
    private async Task RunCycleAsync(int cycle)
    {
        var length = _lengthsByCycle[cycle];
        var shortNameOnPost = cycle % 2 == 0;
        var schoolId = 300_000 + cycle;
        var schoolDocumentUuid = new DocumentUuid(Guid.NewGuid());

        var created = await UpsertAsync(
            CreateSchoolUpsertRequest(
                schoolId,
                CreateSchoolBody(schoolId, 'p', length, cycle, shortNameOnPost),
                schoolDocumentUuid
            )
        );
        created.Should().BeOfType<UpsertResult.InsertSuccess>($"cycle {cycle} school POST must create");

        var updated = await UpdateAsync(
            CreateUpdateRequest(
                _schoolResourceInfo,
                CreateSchoolDocumentInfo(schoolId),
                CreateSchoolBody(schoolId, 'u', 31 - length, cycle, !shortNameOnPost),
                schoolDocumentUuid
            )
        );
        updated.Should().BeOfType<UpdateResult.UpdateSuccess>($"cycle {cycle} school PUT must update");

        var codeValue = Text('c', Math.Min(50, length + 20), cycle);
        var descriptorDocumentUuid = new DocumentUuid(Guid.NewGuid());
        var descriptorCreated = await UpsertAsync(
            CreateDescriptorUpsertRequest(codeValue, Text('s', length, cycle), descriptorDocumentUuid)
        );
        descriptorCreated
            .Should()
            .BeOfType<UpsertResult.InsertSuccess>($"cycle {cycle} descriptor POST must create");

        var descriptorUpdated = await UpdateAsync(
            CreateUpdateRequest(
                _addressTypeDescriptorResourceInfo,
                CreateDescriptorDocumentInfo(codeValue),
                CreateDescriptorBody(codeValue, Text('t', Math.Min(75, 2 * length + 5), cycle)),
                descriptorDocumentUuid
            )
        );
        descriptorUpdated
            .Should()
            .BeOfType<UpdateResult.UpdateSuccess>($"cycle {cycle} descriptor PUT must update");
    }

    /// <summary>A string of exactly <paramref name="length"/> characters that differs between cycles.</summary>
    private static string Text(char fill, int length, int cycle)
    {
        var prefix = cycle.ToString(CultureInfo.InvariantCulture);
        return length <= prefix.Length ? prefix[..length] : prefix + new string(fill, length - prefix.Length);
    }

    private static JsonObject CreateSchoolBody(
        int schoolId,
        char fill,
        int length,
        int cycle,
        bool includeShortName
    )
    {
        JsonObject body = new()
        {
            ["schoolId"] = schoolId,
            ["addresses"] = new JsonArray(
                new JsonObject
                {
                    ["city"] = Text(fill, Math.Min(30, length), cycle),
                    ["addressTypeDescriptor"] = SeededAddressTypeDescriptorUri,
                    ["periods"] = new JsonArray(
                        new JsonObject { ["periodName"] = Text(fill, Math.Min(30, 31 - length), cycle) }
                    ),
                }
            ),
        };

        if (includeShortName)
        {
            body["shortName"] = Text(fill, Math.Min(30, length), cycle);
        }

        return body;
    }

    private static DocumentInfo CreateSchoolDocumentInfo(int schoolId) =>
        new(
            DocumentIdentity: new DocumentIdentity([
                new DocumentIdentityElement(
                    new JsonPath("$.schoolId"),
                    schoolId.ToString(CultureInfo.InvariantCulture)
                ),
            ]),
            DocumentReferences: [],
            DocumentReferenceArrays: [],
            DescriptorReferences:
            [
                new DescriptorReference(
                    _addressTypeDescriptorResourceInfo,
                    CreateDescriptorIdentity(SeededAddressTypeDescriptorUri),
                    new JsonPath("$.addresses[0].addressTypeDescriptor")
                ),
            ],
            SuperclassIdentity: null
        );

    private UpsertRequest CreateSchoolUpsertRequest(int schoolId, JsonNode body, DocumentUuid documentUuid) =>
        new(
            ResourceInfo: _schoolResourceInfo,
            DocumentInfo: CreateSchoolDocumentInfo(schoolId),
            MappingSet: _mappingSet,
            EdfiDoc: body,
            Headers: [],
            TraceId: new TraceId("mssql-write-declaration-school-post"),
            DocumentUuid: documentUuid
        )
        {
            ActionAuthorization =
                UpsertActionAuthorizationTestSupport.NoFurtherAuthorizationRequiredForCreateAndUpdate,
        };

    private static DocumentIdentity CreateDescriptorIdentity(string uri) =>
        new([new DocumentIdentityElement(DocumentIdentity.DescriptorIdentityJsonPath, uri)]);

    private static DocumentInfo CreateDescriptorDocumentInfo(string codeValue) =>
        new(
            DocumentIdentity: CreateDescriptorIdentity($"{DescriptorNamespace}#{codeValue}"),
            DocumentReferences: [],
            DocumentReferenceArrays: [],
            DescriptorReferences: [],
            SuperclassIdentity: null
        );

    private static JsonObject CreateDescriptorBody(string codeValue, string shortDescription) =>
        new()
        {
            ["namespace"] = DescriptorNamespace,
            ["codeValue"] = codeValue,
            ["shortDescription"] = shortDescription,
        };

    private UpsertRequest CreateDescriptorUpsertRequest(
        string codeValue,
        string shortDescription,
        DocumentUuid documentUuid
    ) =>
        new(
            ResourceInfo: _addressTypeDescriptorResourceInfo,
            DocumentInfo: CreateDescriptorDocumentInfo(codeValue),
            MappingSet: _mappingSet,
            EdfiDoc: CreateDescriptorBody(codeValue, shortDescription),
            Headers: [],
            TraceId: new TraceId("mssql-write-declaration-descriptor-post"),
            DocumentUuid: documentUuid
        )
        {
            ActionAuthorization =
                UpsertActionAuthorizationTestSupport.NoFurtherAuthorizationRequiredForCreateAndUpdate,
        };

    private UpdateRequest CreateUpdateRequest(
        ResourceInfo resourceInfo,
        DocumentInfo documentInfo,
        JsonNode body,
        DocumentUuid documentUuid
    ) =>
        new(
            ResourceInfo: resourceInfo,
            DocumentInfo: documentInfo,
            MappingSet: _mappingSet,
            EdfiDoc: body,
            Headers: [],
            TraceId: new TraceId("mssql-write-declaration-put"),
            DocumentUuid: documentUuid
        );

    private async Task<UpsertResult> UpsertAsync(UpsertRequest request)
    {
        using var scope = CreateSelectedScope();
        return await scope
            .ServiceProvider.GetRequiredService<RelationalDocumentStoreRepository>()
            .UpsertDocument(request);
    }

    private async Task<UpdateResult> UpdateAsync(UpdateRequest request)
    {
        using var scope = CreateSelectedScope();
        return await scope
            .ServiceProvider.GetRequiredService<RelationalDocumentStoreRepository>()
            .UpdateDocumentById(request);
    }

    private IServiceScope CreateSelectedScope()
    {
        var scope = _serviceProvider.CreateScope();
        scope
            .ServiceProvider.GetRequiredService<IDataStoreSelection>()
            .SetSelectedDataStore(
                new DataStore(
                    Id: 1,
                    DataStoreType: "test",
                    Name: "MssqlWriteParameterDeclarations",
                    ConnectionString: _database.ConnectionString,
                    RouteContext: []
                )
            );
        return scope;
    }

    private static ServiceProvider CreateServiceProvider()
    {
        ServiceCollection services = [];

        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<RelationalWriteSessionCommandRecorder>();
        services.AddSingleton<RecordingRelationalCommandExecutorTexts>();
        services.AddScoped<IDataStoreSelection, DataStoreSelection>();
        services.Configure<DatabaseOptions>(options => options.IsolationLevel = IsolationLevel.ReadCommitted);
        services.AddTestReadableProfileProjector();
        services.AddScoped<RelationalDocumentStoreRepository>();
        services.AddSingleton(new DeadlockRetrySettings());
        services.AddMssqlBackendIntegrationTestServices();

        // Every in-session command goes through the write session.
        services.AddScoped<IRelationalWriteSessionFactory>(
            serviceProvider => new RecordingRelationalWriteSessionFactory(
                ActivatorUtilities.CreateInstance<MssqlRelationalWriteSessionFactory>(serviceProvider),
                serviceProvider.GetRequiredService<RelationalWriteSessionCommandRecorder>()
            )
        );

        // A descriptor POST resolves its target on the provider's command executor before any write session
        // opens, so that transport is recorded too.
        services.Replace(
            ServiceDescriptor.Scoped<IRelationalCommandExecutor>(
                serviceProvider => new RecordingRelationalCommandExecutor(
                    ActivatorUtilities.CreateInstance<MssqlRelationalCommandExecutor>(serviceProvider),
                    serviceProvider.GetRequiredService<RecordingRelationalCommandExecutorTexts>()
                )
            )
        );

        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }
        );
    }

    // ── Plan cache ───────────────────────────────────────────────────────

    /// <summary>
    /// Reads this database's cached write batches (one row per cached plan) and their statements (one row per
    /// statement of a cached plan). Both reads filter the server-wide cache by <c>DB_ID()</c>. The query
    /// filters batch texts under a binary collation and excludes itself before reading plan attributes.
    /// </summary>
    private async Task<PlanCacheSnapshot> ReadPlanCacheAsync()
    {
        await using var connection = new SqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            """
            SELECT cp.plan_handle, st.[text]
            INTO #plans
            FROM sys.dm_exec_cached_plans AS cp
            CROSS APPLY sys.dm_exec_sql_text(cp.plan_handle) AS st
            WHERE (
                    st.[text] COLLATE Latin1_General_BIN2 LIKE N'%[[]dms]%'
                    OR st.[text] COLLATE Latin1_General_BIN2 LIKE N'%[[]edfi]%'
                )
                AND st.[text] COLLATE Latin1_General_BIN2 NOT LIKE N'%dm[_]exec[_]%';

            SELECT p.plan_handle
            INTO #databasePlans
            FROM #plans AS p
            CROSS APPLY sys.dm_exec_plan_attributes(p.plan_handle) AS pa
            WHERE pa.attribute = N'dbid' AND CONVERT(int, pa.[value]) = DB_ID();

            SELECT p.plan_handle, p.[text]
            FROM #plans AS p
            JOIN #databasePlans AS d ON d.plan_handle = p.plan_handle;

            SELECT qs.plan_handle, qs.statement_start_offset, qs.execution_count, qs.plan_generation_num, p.[text]
            FROM #plans AS p
            JOIN #databasePlans AS d ON d.plan_handle = p.plan_handle
            JOIN sys.dm_exec_query_stats AS qs ON qs.plan_handle = p.plan_handle;

            DROP TABLE #databasePlans;
            DROP TABLE #plans;
            """,
            connection
        )
        {
            CommandTimeout = 120,
        };

        List<CachedBatch> batches = [];
        List<CachedStatement> statements = [];
        await using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            var (declarations, body) = CachedBatchText.Split(reader.GetString(1));
            batches.Add(new CachedBatch(Convert.ToHexString((byte[])reader.GetValue(0)), declarations, body));
        }

        (await reader.NextResultAsync()).Should().BeTrue();

        while (await reader.ReadAsync())
        {
            statements.Add(
                new CachedStatement(
                    Convert.ToHexString((byte[])reader.GetValue(0)),
                    reader.GetInt32(1),
                    reader.GetInt64(2),
                    reader.GetInt64(3),
                    CachedBatchText.Split(reader.GetString(4)).Body
                )
            );
        }

        return new PlanCacheSnapshot(batches, statements);
    }

    private static void AssertTheExpectedBatchesWereRecorded(IReadOnlyList<string> bodies)
    {
        (string Batch, Func<string, bool> Matches)[] expected =
        [
            ("first-phase capture composite", body => body.Contains("@nk", StringComparison.Ordinal)),
            ("school create DML composite", body =>
                body.Contains("INSERT INTO [edfi].[School]", StringComparison.Ordinal)
                && body.Contains("INSERT INTO [edfi].[SchoolAddress]", StringComparison.Ordinal)
                && body.Contains("[dms].[Document]", StringComparison.Ordinal)
            ),
            ("school update DML composite", body =>
                body.Contains("UPDATE [edfi].[School]", StringComparison.Ordinal)
            ),
            ("descriptor POST probe", body => body.Contains("@descriptorUri", StringComparison.Ordinal)),
            ("descriptor insert", body =>
                body.Contains("INSERT INTO [dms].[Descriptor]", StringComparison.Ordinal)
            ),
            ("descriptor update", body =>
                body.Contains("UPDATE [dms].[Descriptor]", StringComparison.Ordinal)
            ),
        ];

        foreach (var (batch, matches) in expected)
        {
            bodies.Should().Contain(body => matches(body), $"the measured cycle must issue the {batch}");
        }
    }

    private static string Label(string body)
    {
        var firstLine = body.Split(
            '\n',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
        )[0];
        return $"batch '{(firstLine.Length > 90 ? firstLine[..90] + "…" : firstLine)}'";
    }

    private static void WriteDiagnostics(
        IReadOnlyList<string> bodies,
        PlanCacheSnapshot warm,
        PlanCacheSnapshot measured
    )
    {
        StringBuilder diagnostics = new();
        diagnostics.AppendLine(
            CultureInfo.InvariantCulture,
            $"Recorded {bodies.Count} batch bodies in one measured cycle."
        );

        foreach (var body in bodies)
        {
            diagnostics.AppendLine(Label(body));

            foreach (var batch in measured.Batches.Where(batch => batch.Body == body))
            {
                diagnostics.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"  plan {batch.PlanHandle[..16]}… {batch.Declarations}"
                );
            }

            foreach (var statement in measured.Statements.Where(statement => statement.Body == body))
            {
                var warmStatement = warm.Statements.SingleOrDefault(candidate =>
                    candidate.PlanHandle == statement.PlanHandle && candidate.Offset == statement.Offset
                );
                diagnostics.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"  offset {statement.Offset}: executions {warmStatement?.ExecutionCount.ToString(CultureInfo.InvariantCulture) ?? "-"} -> {statement.ExecutionCount}, "
                        + $"plan generation {warmStatement?.PlanGenerationNum.ToString(CultureInfo.InvariantCulture) ?? "-"} -> {statement.PlanGenerationNum}"
                );
            }
        }

        TestContext.Out.WriteLine(diagnostics.ToString());
    }

    private sealed record PlanCacheSnapshot(
        IReadOnlyList<CachedBatch> Batches,
        IReadOnlyList<CachedStatement> Statements
    );

    private sealed record CachedBatch(string PlanHandle, string Declarations, string Body);

    private sealed record CachedStatement(
        string PlanHandle,
        int Offset,
        long ExecutionCount,
        long PlanGenerationNum,
        string Body
    );

    /// <summary>The command texts the provider's command executor ran, in order.</summary>
    private sealed class RecordingRelationalCommandExecutorTexts
    {
        private readonly List<string> _commandTexts = [];

        public IReadOnlyList<string> CommandTexts => _commandTexts;

        public void Record(string commandText) => _commandTexts.Add(commandText);

        public void Reset() => _commandTexts.Clear();
    }

    private sealed class RecordingRelationalCommandExecutor(
        IRelationalCommandExecutor inner,
        RecordingRelationalCommandExecutorTexts recorder
    ) : IRelationalCommandExecutor
    {
        public SqlDialect Dialect => inner.Dialect;

        public Task<TResult> ExecuteReaderAsync<TResult>(
            RelationalCommand command,
            Func<IRelationalCommandReader, CancellationToken, Task<TResult>> readAsync,
            CancellationToken cancellationToken = default
        )
        {
            recorder.Record(command.CommandText);
            return inner.ExecuteReaderAsync(command, readAsync, cancellationToken);
        }
    }
}

/// <summary>
/// Splits a cached batch text into its declaration list and its body. SqlClient sends a parameterized command
/// through <c>sp_executesql</c>, whose cached text is the declaration list in parentheses followed by the
/// command text unchanged; a batch without parameters is cached as its text alone.
/// </summary>
file static class CachedBatchText
{
    public static (string Declarations, string Body) Split(string text)
    {
        if (!text.StartsWith("(@", StringComparison.Ordinal))
        {
            return ("", text);
        }

        var depth = 0;

        for (var index = 0; index < text.Length; index++)
        {
            switch (text[index])
            {
                case '(':
                    depth++;
                    break;
                case ')' when --depth == 0:
                    return (text[..(index + 1)], text[(index + 1)..]);
            }
        }

        throw new InvalidOperationException(
            "A cached sp_executesql text has an unbalanced declaration list."
        );
    }
}
