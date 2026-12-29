// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.Harness.Tests.Unit.Measurement;
using EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;
using EdFi.DataManagementService.Performance.TrackedIndex.Measurement;
using EdFi.DataManagementService.Performance.TrackedIndex.Results;
using FluentAssertions;
using Npgsql;
using NpgsqlTypes;

namespace EdFi.DataManagementService.Performance.Harness.Tests.Unit.Results;

internal static class FailureSamples
{
    public const string Secret = "s3cret-placeholder";

    /// <summary>
    /// What <see cref="WithSecrets"/> may leave in a file.
    /// </summary>
    public const string Causes =
        """[{"type":"AggregateException","code":null},{"type":"TimeoutException","code":null},"""
        + """{"type":"IOException","code":"0x80131620"},{"type":"PostgresException","code":"57014"}]""";

    private const string Message = $"Failed at Host=127.0.0.1;Password={Secret}";

    /// <summary>
    /// Every message quotes a connection string, and that of an aggregate repeats those of its causes.
    /// </summary>
    public static AggregateException WithSecrets() =>
        new(
            Message,
            new TimeoutException(Message, new IOException(Message)),
            new PostgresException(Message, "ERROR", "ERROR", "57014")
        );
}

/// <summary>
/// Files written by the real measurements from raw samples that are all different, in a directory of their
/// own.
/// </summary>
public abstract class ShapeArtifactTests
{
    internal const string RunId = "2026-01-01-test";

    // What a serializer could change without anyone noticing.
    private const string Awkward = "  \"quoted\" \\ <&'+> é \u2028 \r\n\t😀 1.00 1e3  ";

    internal static readonly PerfReadConfiguration[] Configurations = [.. PerfReadConfiguration.All];

    protected string Directory { get; private set; } = "";

    [SetUp]
    public void CreateDirectory() =>
        Directory = System.IO.Directory.CreateTempSubdirectory("perf-shape-").FullName;

    [TearDown]
    public void DeleteDirectory() => System.IO.Directory.Delete(Directory, recursive: true);

    internal static PerfTrackedChangeStatementInput ReadInput(
        PerfReadConfiguration configuration,
        string sql = "SELECT \"x\"\nFROM t WHERE a = @Claim AND b > @Min"
    ) =>
        new(
            ReadDecisions.StudentProbe,
            "Strategy",
            ReturnsPage: false,
            new RelationalCommand(
                sql,
                [
                    new RelationalParameter(
                        "@Claim",
                        configuration.Provider == PerfProvider.Postgresql ? new[] { 255_901L } : 255_901L
                    ),
                    new RelationalParameter("@Min", 5L),
                ]
            )
        );

    internal static PerfShapeArtifact<
        PerfTrackedChangeReadEvidence,
        PerfReadObservation,
        PerfReadShapeDecision
    > ReadArtifact(PerfReadConfiguration configuration, string runId = RunId) =>
        PerfShapeArtifact.ForRead(runId, configuration, ReadInput(configuration));

    internal static PerfTrackedChangeReadEvidence ReadSample(
        PerfReadConfiguration configuration,
        PerfVariant variant,
        int number,
        double elapsedMs
    )
    {
        bool isPostgresql = configuration.Provider == PerfProvider.Postgresql;
        bool isCandidate = variant == PerfVariant.Candidate;
        const string table = "StudentSchoolAssociation";
        int reads = isCandidate ? 40 : 100;
        string plan;
        if (isPostgresql)
        {
            string buffers = $""", "Shared Hit Blocks": {reads - 1}, "Shared Read Blocks": 1""";
            string scan = isCandidate
                ? PlanSamples.Scan(
                    "Index Only Scan",
                    "tracked_changes_edfi",
                    table,
                    "c",
                    $$""", "Index Name": "{{PlanSamples.SchoolIndex}}", "Index Cond": "(c.\"OldSchoolId_Unified\" = x.y)"{{buffers}}"""
                )
                : PlanSamples.Scan("Seq Scan", "tracked_changes_edfi", table, "c", buffers);
            plan =
                $$"""[{"Execution Time": {{number}}, "Text": {{JsonSerializer.Serialize(Awkward)}}, "Plan": {{scan}}}]""";
        }
        else
        {
            string scan = isCandidate
                ? PlanSamples.RelOp("Index Seek", table, PlanSamples.SchoolIndex, "c", "OldSchoolId_Unified")
                : PlanSamples.RelOp("Clustered Index Scan", table, "PK", "c");
            plan = Showplan(number, scan);
        }

        return new PerfTrackedChangeReadEvidence(
            ReadDecisions.StudentProbe,
            elapsedMs,
            new PerfTrackedChangeStatementResult(50_000, "hash"),
            reads,
            plan,
            isPostgresql ? null : Statistics(reads, number)
        );
    }

    private static string Showplan(int number, string relOp) => $"""
        <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan">
        <!-- {number}{Awkward} -->{relOp}</ShowPlanXML>
        """;

    private static string Statistics(int reads, int number) => $"""
        Table 'StudentSchoolAssociation'. Scan count 1, logical reads {reads}, physical reads 0.{Awkward}
         SQL Server Execution Times:
           CPU time = {number} ms,  elapsed time = 3 ms.
        """;

    /// <summary>
    /// Measures an insert whose candidate takes 1.9 times the baseline.
    /// </summary>
    internal static Task<PerfWriteShapeDecision> MeasureWriteAsync(
        PerfReadConfiguration configuration,
        Func<PerfScheduledExecution, PerfTrackedChangeWriteSample, Task> recordAsync,
        bool isNoisy = false
    )
    {
        PerfTrackedChangeWriteInput input = WriteEvidenceSamples.Input;
        bool isPostgresql = configuration.Provider == PerfProvider.Postgresql;
        int number = 0;
        return PerfWriteShapeDecision.MeasureAsync(
            configuration,
            input.Shape,
            variant =>
            {
                PerfScheduledExecution execution = PerfPairedProtocol.Schedule(1)[number++ % 50];
                int reads = 500 + number;
                return Task.FromResult(
                    new PerfTrackedChangeWriteSample(
                        new PerfTrackedChangeWriteEvidence(
                            input.Shape.Id,
                            variant,
                            input.InsertSql,
                            (isNoisy ? PairedSamples.Noisy(execution) : 10)
                                * (variant == PerfVariant.Candidate ? 1.9 : 1),
                            3,
                            reads,
                            isPostgresql
                                ? $$$"""[{"Execution Time": 1, "Plan": {"Shared Hit Blocks": {{{reads}}}, "Shared Read Blocks": 0}}]"""
                                : Showplan(number, """<RelOp PhysicalOp="Clustered Index Insert" />"""),
                            isPostgresql ? null : Statistics(reads, number)
                        ),
                        1_000.25 + number
                    )
                );
            },
            recordAsync
        );
    }

    /// <summary>
    /// Measures the read shape, whose candidate takes 0.7 of the baseline, and collects what was captured.
    /// </summary>
    internal static Task<PerfReadShapeDecision> MeasureReadAsync(
        PerfReadConfiguration configuration,
        Func<PerfScheduledExecution, PerfTrackedChangeReadEvidence, Task> recordAsync,
        List<(PerfScheduledExecution, PerfTrackedChangeReadEvidence)>? captured = null,
        int noisyAttempts = 0,
        Action<int>? beforeCapture = null
    )
    {
        int number = 0;
        return PerfReadShapeDecision.MeasureAsync(
            configuration,
            ReadDecisions.StudentProbe,
            () => Task.CompletedTask,
            variant =>
            {
                beforeCapture?.Invoke(number);
                PerfScheduledExecution execution = PerfPairedProtocol.Schedule(1)[number % 50];
                double noise = number / 50 < noisyAttempts ? PairedSamples.Noisy(execution) : 10;
                number++;
                // A time that needs all of a double's digits.
                return Task.FromResult(
                    ReadSample(
                        configuration,
                        variant,
                        number,
                        noise * (variant == PerfVariant.Candidate ? 0.7 : 1) * (1 + (number / 3e6))
                    )
                );
            },
            async (execution, evidence) =>
            {
                captured?.Add((execution, evidence));
                await recordAsync(execution, evidence);
            }
        );
    }

    internal static string[] Lines(string path)
    {
        using GZipStream gzip = new(File.OpenRead(path), CompressionMode.Decompress);
        using StreamReader reader = new(gzip, Encoding.UTF8);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    internal static void Write(string path, IEnumerable<string> lines)
    {
        using GZipStream gzip = new(File.Create(path), CompressionLevel.Fastest);
        gzip.Write(Encoding.UTF8.GetBytes(string.Concat(lines.Select(line => line + "\n"))));
    }

    internal string[] Files() => System.IO.Directory.GetFiles(Directory, "*", SearchOption.AllDirectories);
}

[TestFixture]
public class Given_A_Written_Shape_Artifact : ShapeArtifactTests
{
    [Test]
    public async Task It_gives_back_every_raw_read_and_the_same_decision(
        [Range(0, 2)] int configurationIndex,
        [Range(0, 2)] int noisyAttempts
    )
    {
        PerfReadConfiguration configuration = Configurations[configurationIndex];
        var artifact = ReadArtifact(configuration);
        List<(PerfScheduledExecution Execution, PerfTrackedChangeReadEvidence Evidence)> captured = [];

        PerfReadShapeDecision written = await artifact.WriteAsync(Directory, record =>
            MeasureReadAsync(configuration, record, captured, noisyAttempts)
        );

        string path = Files().Should().ContainSingle().Subject;
        path.Should().Be(artifact.PathIn(Directory));
        // Read here without the reader under test, as any other tool would.
        JsonElement[] lines = [.. Lines(path).Select(line => JsonDocument.Parse(line).RootElement)];
        captured.Should().HaveCount(noisyAttempts == 0 ? 40 : 80);
        lines.Should().HaveCount(captured.Count + 2);
        foreach (((var execution, var evidence), JsonElement line) in captured.Zip(lines.Skip(1)))
        {
            JsonElement stored = line.GetProperty("execution");
            stored.GetProperty("attempt").GetInt32().Should().Be(execution.Attempt);
            stored.GetProperty("sequence").GetInt32().Should().Be(execution.Sequence);
            stored.GetProperty("pair").GetInt32().Should().Be(execution.Pair);
            stored.GetProperty("variant").GetString().Should().Be(execution.Variant.ToString());
            JsonElement sample = line.GetProperty("sample");
            sample.GetProperty("elapsedMs").GetDouble().Should().Be(evidence.ElapsedMs);
            sample.GetProperty("reads").GetInt64().Should().Be(evidence.Reads);
            sample.GetProperty("actualPlan").GetString().Should().Be(evidence.ActualPlan);
            sample.GetProperty("statisticsText").GetString().Should().Be(evidence.StatisticsText);
            sample.GetProperty("result").GetProperty("value").GetInt64().Should().Be(50_000);
            sample.GetProperty("result").GetProperty("rowsSha256").GetString().Should().Be("hash");
        }

        JsonElement result = lines[^1].GetProperty("result");
        result.GetProperty("attempts").GetArrayLength().Should().Be(written.Comparison.Attempts.Count);
        result.GetProperty("elapsedRatio").GetDouble().Should().Be(written.ElapsedRatio);
        result.GetProperty("readsRatio").GetDouble().Should().Be(0.4);
        result.GetProperty("showsBenefit").GetBoolean().Should().Be(noisyAttempts < 2);
        result.GetProperty("failures").GetArrayLength().Should().Be(noisyAttempts < 2 ? 0 : 1);
        result
            .GetProperty("seekedIndexes")
            .EnumerateArray()
            .Select(index => index.GetString())
            .Should()
            .Equal(PlanSamples.SchoolIndex);

        (await artifact.ReadAsync(Directory)).Should().BeEquivalentTo(written);
    }

    [Test]
    public async Task It_gives_back_every_raw_insert_and_the_same_decision(
        [Range(0, 2)] int configurationIndex,
        [Values] bool isNoisy
    )
    {
        PerfReadConfiguration configuration = Configurations[configurationIndex];
        PerfTrackedChangeWriteInput input = WriteEvidenceSamples.Input;
        var artifact = PerfShapeArtifact.ForWrite(RunId, configuration, input);
        List<(PerfScheduledExecution Execution, PerfTrackedChangeWriteSample Sample)> captured = [];

        PerfWriteShapeDecision written = await artifact.WriteAsync(Directory, record =>
            MeasureWriteAsync(
                configuration,
                (execution, sample) =>
                {
                    captured.Add((execution, sample));
                    return record(execution, sample);
                },
                isNoisy
            )
        );

        JsonElement[] lines =
        [
            .. Lines(artifact.PathIn(Directory)).Select(line => JsonDocument.Parse(line).RootElement),
        ];
        lines.Should().HaveCount(captured.Count + 2);
        foreach (((var execution, var sample), JsonElement line) in captured.Zip(lines.Skip(1)))
        {
            line.GetProperty("execution").GetProperty("sequence").GetInt32().Should().Be(execution.Sequence);
            JsonElement stored = line.GetProperty("sample");
            stored.GetProperty("resetMs").GetDouble().Should().Be(sample.ResetMs);
            JsonElement evidence = stored.GetProperty("evidence");
            evidence.GetProperty("variant").GetString().Should().Be(execution.Variant.ToString());
            evidence.GetProperty("insertedRows").GetInt64().Should().Be(3);
            evidence.GetProperty("actualPlan").GetString().Should().Be(sample.Evidence.ActualPlan);
            evidence.GetProperty("statisticsText").GetString().Should().Be(sample.Evidence.StatisticsText);
        }

        // 1.9 is above the ceiling of PostgreSQL and below that of SQL Server.
        string expected = configuration.Provider == PerfProvider.Postgresql ? "Failed" : "Passed";
        if (isNoisy)
        {
            expected = "Blocked";
        }

        lines[^1].GetProperty("result").GetProperty("status").GetString().Should().Be(expected);
        lines[^1].GetProperty("result").GetProperty("elapsedRatio").GetDouble().Should().Be(1.9);
        lines[0].GetProperty("header").GetProperty("sql").GetString().Should().Be(input.InsertSql);
        (await artifact.ReadAsync(Directory)).Should().BeEquivalentTo(written);
    }

    [Test]
    public async Task It_names_its_run_configuration_and_typed_statement()
    {
        foreach (PerfReadConfiguration configuration in Configurations)
        {
            var artifact = ReadArtifact(configuration);
            await artifact.WriteAsync(Directory, record => MeasureReadAsync(configuration, record));
            (string pinned, string claim) = configuration switch
            {
                { Provider: PerfProvider.Postgresql } => (
                    """{"provider":"Postgresql","compatibilityLevel":null}""",
                    """{"name":"@Claim","valueType":"Int64[]","sqlDbType":null,"size":null,"value":[255901]}"""
                ),
                _ => (
                    $$"""{"provider":"Mssql","compatibilityLevel":{{configuration.CompatibilityLevel}}}""",
                    """{"name":"@Claim","valueType":"Int64","sqlDbType":"BigInt","size":0,"value":255901}"""
                ),
            };
            string min =
                configuration.Provider == PerfProvider.Postgresql
                    ? "\"sqlDbType\":null,\"size\":null"
                    : "\"sqlDbType\":\"BigInt\",\"size\":0";

            Lines(artifact.PathIn(Directory))[0]
                .Should()
                .Be(
                    $$$"""{"header":{"format":"tracked-change-index-shape","version":1,"runId":"{{{RunId}}}","configuration":{{{pinned}}},"shapeId":"view-Student-District","sql":"SELECT \"x\"\nFROM t WHERE a = @Claim AND b > @Min","parameters":[{{{claim}}},{"name":"@Min","valueType":"Int64",{{{min}}},"value":5}]}}"""
                );
        }

        Files().Should().HaveCount(3);
    }
}

[TestFixture]
public class Given_The_Parameters_Of_A_Postgresql_Statement : ShapeArtifactTests
{
    [Test]
    public async Task It_stores_them_alike_before_and_after_Npgsql_starts_to_infer_types()
    {
        PerfReadConfiguration configuration = ReadDecisions.Postgresql;
        var before = ReadArtifact(configuration);
        await before.WriteAsync(Directory, record => MeasureReadAsync(configuration, record));

        // Building a data source is what makes it infer them, without connecting to anything.
        await using NpgsqlDataSource dataSource = new NpgsqlDataSourceBuilder("Host=unused").Build();
        await using NpgsqlCommand command = dataSource.CreateCommand();
        new NpgsqlParameter { Value = 5L }
            .NpgsqlDbType.Should()
            .Be(NpgsqlDbType.Bigint);

        await ReadArtifact(configuration).ReadAsync(Directory);
        Lines(before.PathIn(Directory))[0].Should().NotContain("Bigint");
    }

    [Test]
    public void It_refuses_one_that_declares_a_type()
    {
        PerfTrackedChangeStatementInput input = ReadInput(ReadDecisions.Postgresql) with
        {
            Command = new RelationalCommand(
                "SELECT @Min",
                [new RelationalParameter("@Min", 5L, parameter => parameter.DbType = DbType.Int32)]
            ),
        };

        FluentActions
            .Invoking(() => PerfShapeArtifact.ForRead(RunId, ReadDecisions.Postgresql, input))
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage("'@Min' is configured*");
    }
}

[TestFixture]
public class Given_A_Damaged_Shape_Artifact : ShapeArtifactTests
{
    private static readonly PerfReadConfiguration _configuration = ReadDecisions.Mssql170;

    [TestCase("missing sample")]
    [TestCase("repeated sample")]
    [TestCase("swapped samples")]
    [TestCase("sample of another variant")]
    [TestCase("sample of another attempt")]
    [TestCase("sample of another shape")]
    [TestCase("changed time")]
    [TestCase("missing plan")]
    [TestCase("unknown property")]
    [TestCase("changed result")]
    [TestCase("missing result")]
    [TestCase("failure instead of a result")]
    [TestCase("something after the result")]
    [TestCase("missing header")]
    public async Task It_is_refused(string damage)
    {
        var artifact = ReadArtifact(_configuration);
        await artifact.WriteAsync(Directory, record => MeasureReadAsync(_configuration, record));
        List<string> lines = [.. Lines(artifact.PathIn(Directory))];
        switch (damage)
        {
            case "missing sample":
                lines.RemoveAt(7);
                break;
            case "repeated sample":
                lines.Insert(7, lines[7]);
                break;
            case "swapped samples":
                (lines[7], lines[8]) = (lines[8], lines[7]);
                break;
            case "sample of another variant":
                Replace(7, "\"variant\":\"Candidate\"", "\"variant\":\"Baseline\"");
                break;
            case "sample of another attempt":
                Replace(7, "\"attempt\":1", "\"attempt\":2");
                break;
            case "sample of another shape":
                Replace(7, "\"shapeId\":\"view-Student-District\"", "\"shapeId\":\"view-Staff-District\"");
                break;
            case "changed time":
                Replace(8, "\"elapsedMs\":", "\"elapsedMs\":9");
                break;
            case "missing plan":
                Replace(7, "\"actualPlan\":", "\"statisticsText\":null,\"otherPlan\":");
                break;
            case "unknown property":
                Replace(7, "\"reads\":", "\"note\":1,\"reads\":");
                break;
            case "changed result":
                Replace(lines.Count - 1, "\"readsRatio\":0.4", "\"readsRatio\":0.3");
                break;
            case "missing result":
                lines.RemoveAt(lines.Count - 1);
                break;
            case "failure instead of a result":
                lines[^1] = """{"failure":[{"type":"Exception","code":null}]}""";
                break;
            case "something after the result":
                lines.Add(lines[^1]);
                break;
            case "missing header":
                lines.RemoveAt(0);
                break;
        }

        Write(artifact.PathIn(Directory), lines);

        await artifact
            .Awaiting(reader => reader.ReadAsync(Directory))
            .Should()
            .ThrowAsync<PerfObservationException>();

        void Replace(int line, string old, string changed)
        {
            lines[line].Should().Contain(old);
            lines[line] = lines[line].Replace(old, changed, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The result line stays what it was, and the samples would still give it.
    /// </summary>
    [Test]
    public async Task It_is_refused_when_a_sample_lost_its_raw_evidence(
        [Range(0, 1)] int configurationIndex,
        [Values(
            "empty plan",
            "plan without operators",
            "other statistics",
            "empty statistics",
            "evidence of other reads",
            "negative reset",
            "failure beside the sample",
            "header beside the sample",
            "failure beside the result",
            "sample beside the result"
        )]
            string damage
    )
    {
        PerfReadConfiguration configuration = Configurations[configurationIndex];
        var artifact = PerfShapeArtifact.ForWrite(RunId, configuration, WriteEvidenceSamples.Input);
        await artifact.WriteAsync(Directory, record => MeasureWriteAsync(configuration, record));
        string path = artifact.PathIn(Directory);
        JsonNode[] lines = [.. Lines(path).Select(line => JsonNode.Parse(line)!)];
        JsonNode sample = lines[7]["sample"]!;
        JsonNode evidence = sample["evidence"]!;
        bool isPostgresql = configuration.Provider == PerfProvider.Postgresql;
        switch (damage)
        {
            case "empty plan":
                evidence["actualPlan"] = "";
                break;
            case "plan without operators":
                evidence["actualPlan"] = isPostgresql
                    ? "[{\"Execution Time\": 1}]"
                    : """<ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" />""";
                break;
            case "other statistics":
                // None belong to PostgreSQL, and SQL Server always has them.
                evidence["statisticsText"] = isPostgresql ? "reads" : null;
                break;
            case "empty statistics":
                evidence["statisticsText"] = "";
                break;
            case "evidence of other reads":
                // The stored number, which the result comes from, is left alone.
                string raw = isPostgresql ? "actualPlan" : "statisticsText";
                string reads = evidence["reads"]!.ToString();
                string text = evidence[raw]!.GetValue<string>();
                text.Should().Contain(reads);
                evidence[raw] = text.Replace(reads, "9", StringComparison.Ordinal);
                break;
            case "negative reset":
                sample["resetMs"] = -1;
                break;
            case "failure beside the sample":
                lines[7]["failure"] = new JsonArray();
                break;
            case "header beside the sample":
                lines[7]["header"] = lines[0]["header"]!.DeepClone();
                break;
            case "failure beside the result":
                lines[^1]["failure"] = new JsonArray();
                break;
            case "sample beside the result":
                lines[^1]["sample"] = sample.DeepClone();
                break;
        }

        Write(path, lines.Select(line => line.ToJsonString(PerfShapeArtifact.Json)));

        await artifact
            .Awaiting(reader => reader.ReadAsync(Directory))
            .Should()
            .ThrowAsync<PerfObservationException>();
    }

    [Test]
    public async Task It_is_refused_when_a_read_lost_its_statistics()
    {
        var artifact = ReadArtifact(_configuration);
        await artifact.WriteAsync(Directory, record => MeasureReadAsync(_configuration, record));
        JsonNode[] lines = [.. Lines(artifact.PathIn(Directory)).Select(line => JsonNode.Parse(line)!)];
        // Parsed and written again, the file is still what it was.
        Write(artifact.PathIn(Directory), lines.Select(line => line.ToJsonString(PerfShapeArtifact.Json)));
        await artifact.ReadAsync(Directory);

        lines[7]["sample"]!["statisticsText"] = null;
        Write(artifact.PathIn(Directory), lines.Select(line => line.ToJsonString(PerfShapeArtifact.Json)));
        await artifact
            .Awaiting(reader => reader.ReadAsync(Directory))
            .Should()
            .ThrowAsync<PerfObservationException>();
    }

    [Test]
    public async Task It_is_refused_as_the_file_of_another_run_statement_or_configuration()
    {
        var artifact = ReadArtifact(_configuration);
        await artifact.WriteAsync(Directory, record => MeasureReadAsync(_configuration, record));

        await Refuses(ReadArtifact(_configuration, "another-run"));
        await Refuses(
            PerfShapeArtifact.ForRead(RunId, _configuration, ReadInput(_configuration, "SELECT @Claim, @Min"))
        );
        var other = ReadArtifact(ReadDecisions.Mssql160);
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(other.PathIn(Directory))!);
        File.Copy(artifact.PathIn(Directory), other.PathIn(Directory));
        await Refuses(other);

        async Task Refuses(
            PerfShapeArtifact<
                PerfTrackedChangeReadEvidence,
                PerfReadObservation,
                PerfReadShapeDecision
            > reader
        ) =>
            await reader
                .Awaiting(it => it.ReadAsync(Directory))
                .Should()
                .ThrowAsync<PerfObservationException>()
                .WithMessage("*not of this run, configuration, shape and statement*");
    }

    [Test]
    public async Task It_is_refused_when_it_was_cut_off_or_changed_on_disk()
    {
        var artifact = ReadArtifact(_configuration);
        await artifact.WriteAsync(Directory, record => MeasureReadAsync(_configuration, record));
        string path = artifact.PathIn(Directory);
        byte[] whole = await File.ReadAllBytesAsync(path);

        IEnumerable<int> tails = Enumerable.Range(1, 40).Select(tail => whole.Length - tail);
        foreach (int length in tails.Concat([0, 5, whole.Length / 2]))
        {
            await File.WriteAllBytesAsync(path, whole[..length]);
            await Refuses($"cut to {length} of {whole.Length} bytes");
        }

        byte[] changed = [.. whole];
        changed[whole.Length / 2] ^= 0x10;
        await File.WriteAllBytesAsync(path, changed);
        await Refuses("one changed bit");

        async Task Refuses(string damage) =>
            await artifact
                .Awaiting(reader => reader.ReadAsync(Directory))
                .Should()
                .ThrowAsync<PerfObservationException>(damage);
    }
}

[TestFixture]
public class Given_A_Shape_Artifact_That_Is_Not_Finished : ShapeArtifactTests
{
    private static readonly PerfReadConfiguration _configuration = ReadDecisions.Postgresql;

    [Test]
    public async Task It_keeps_a_failed_attempt_apart_from_the_next_one()
    {
        var artifact = ReadArtifact(_configuration);
        // The fourth measured sample, after ten warm-ups.
        await artifact
            .Awaiting(it =>
                it.WriteAsync(Directory, record =>
                    MeasureReadAsync(_configuration, record, beforeCapture: number =>
                    {
                        if (number == 13)
                        {
                            throw new InvalidOperationException("stopped", new TimeoutException("600 s"));
                        }
                    })
                )
            )
            .Should()
            .ThrowAsync<InvalidOperationException>();

        string partial = Files().Should().ContainSingle().Subject;
        partial.Should().StartWith(artifact.PathIn(Directory)).And.EndWith(".partial");
        string[] kept = Lines(partial);
        kept.Should().HaveCount(5);
        kept[1..4].Should().OnlyContain(line => line.Contains("\"actualPlan\""));
        kept[^1]
            .Should()
            .Be(
                """{"failure":[{"type":"InvalidOperationException","code":null},{"type":"TimeoutException","code":null}]}"""
            );
        await artifact.Awaiting(it => it.ReadAsync(Directory)).Should().ThrowAsync<FileNotFoundException>();

        List<(PerfScheduledExecution, PerfTrackedChangeReadEvidence)> captured = [];
        await artifact.WriteAsync(Directory, record => MeasureReadAsync(_configuration, record, captured));

        Files().Should().BeEquivalentTo(partial, artifact.PathIn(Directory));
        Lines(artifact.PathIn(Directory)).Should().HaveCount(captured.Count + 2);
        Lines(partial).Should().Equal(kept);
    }

    [Test]
    public async Task It_keeps_no_message_of_a_failure()
    {
        // Whoever measures still gets everything.
        (
            await ReadArtifact(_configuration)
                .Awaiting(it =>
                    it.WriteAsync(Directory, record =>
                        MeasureReadAsync(_configuration, record, beforeCapture: number =>
                        {
                            if (number == 13)
                            {
                                throw FailureSamples.WithSecrets();
                            }
                        })
                    )
                )
                .Should()
                .ThrowAsync<AggregateException>()
        )
            .Which.ToString()
            .Should()
            .Contain(FailureSamples.Secret);

        string[] lines = Lines(Files().Should().ContainSingle().Subject);
        string.Join('\n', lines).Should().NotContain(FailureSamples.Secret).And.NotContain("Password");
        lines[^1].Should().Be($"{{\"failure\":{FailureSamples.Causes}}}");
    }

    [Test]
    public async Task It_has_every_recorded_sample_on_disk_while_it_is_still_written()
    {
        var artifact = ReadArtifact(_configuration);
        int measured = 0;

        await artifact.WriteAsync(Directory, record =>
            MeasureReadAsync(_configuration, async (execution, evidence) =>
            {
                await record(execution, evidence);
                measured++;
                // What would be left if the process ended here.
                File.Exists(artifact.PathIn(Directory)).Should().BeFalse();
                ReadUnfinished(Files().Single()).Should().HaveCount(measured + 1);
            })
        );

        measured.Should().Be(40);
    }

    [Test]
    public async Task It_replaces_no_finished_file_and_measures_nothing_then()
    {
        var artifact = ReadArtifact(_configuration);
        await artifact.WriteAsync(Directory, record => MeasureReadAsync(_configuration, record));
        byte[] finished = await File.ReadAllBytesAsync(artifact.PathIn(Directory));
        bool isMeasured = false;

        await artifact
            .Awaiting(it => it.WriteAsync(Directory, record =>
                {
                    isMeasured = true;
                    return MeasureReadAsync(_configuration, record);
                }))
            .Should()
            .ThrowAsync<IOException>();

        isMeasured.Should().BeFalse();
        (await File.ReadAllBytesAsync(Files().Single())).Should().Equal(finished);
    }

    [Test]
    public async Task It_replaces_no_file_that_was_finished_while_it_measured()
    {
        var artifact = ReadArtifact(_configuration);
        string path = artifact.PathIn(Directory);

        await artifact
            .Awaiting(it => it.WriteAsync(Directory, async record =>
                {
                    PerfReadShapeDecision decision = await MeasureReadAsync(_configuration, record);
                    await File.WriteAllTextAsync(path, "of another process");
                    return decision;
                }))
            .Should()
            .ThrowAsync<IOException>();

        (await File.ReadAllTextAsync(path)).Should().Be("of another process");
        Files().Should().HaveCount(2);
    }

    [Test]
    public async Task It_is_not_published_with_an_insert_of_another_statement()
    {
        PerfTrackedChangeWriteInput input = WriteEvidenceSamples.Input;

        await PerfShapeArtifact
            .ForWrite(RunId, _configuration, input)
            .Awaiting(it =>
                it.WriteAsync(Directory, record =>
                    MeasureWriteAsync(_configuration, (execution, sample) =>
                        record(execution, sample with { Evidence = sample.Evidence with { Sql = "INSERT" } })
                    )
                )
            )
            .Should()
            .ThrowAsync<PerfObservationException>()
            .WithMessage("*ran another statement*");

        Files().Should().ContainSingle().Which.Should().EndWith(".partial");
    }

    [Test]
    public async Task It_is_not_published_without_a_sample_the_decision_was_made_from()
    {
        int offered = 0;
        await RefusesAsync(record =>
            MeasureReadAsync(_configuration, (execution, evidence) =>
                ++offered == 7 ? Task.CompletedTask : record(execution, evidence)
            )
        );
        offered.Should().Be(40);
    }

    [Test]
    public async Task It_is_not_published_with_a_sample_it_cannot_store_as_it_is()
    {
        await RefusesAsync(record =>
            MeasureReadAsync(_configuration, (execution, evidence) =>
                record(execution, evidence with { StatisticsText = "half a pair: \ud83d" })
            )
        );
    }

    private async Task RefusesAsync(
        Func<
            Func<PerfScheduledExecution, PerfTrackedChangeReadEvidence, Task>,
            Task<PerfReadShapeDecision>
        > measureAsync
    )
    {
        var artifact = ReadArtifact(_configuration);
        await artifact
            .Awaiting(it => it.WriteAsync(Directory, measureAsync))
            .Should()
            .ThrowAsync<PerfObservationException>();
        Files().Should().ContainSingle().Which.Should().EndWith(".partial");
    }

    private static List<string> ReadUnfinished(string path)
    {
        using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using GZipStream gzip = new(file, CompressionMode.Decompress);
        using StreamReader reader = new(gzip, Encoding.UTF8);
        List<string> lines = [];
        try
        {
            while (reader.ReadLine() is { } line)
            {
                lines.Add(line);
            }
        }
        catch (InvalidDataException)
        {
            // The end of the stream is missing, as it would be then.
        }

        return lines;
    }
}
