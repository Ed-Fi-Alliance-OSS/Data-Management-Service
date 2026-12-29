// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Measurement;
using EdFi.DataManagementService.Performance.TrackedIndex.Results;
using FluentAssertions;
using Npgsql;

namespace EdFi.DataManagementService.Performance.Harness.Tests.Unit.Measurement;

[TestFixture]
public class Given_A_Tracked_Index_Diagnosis
{
    private const string Slow = "Deletes-Contact-BothFull-District-Count";
    private const string Fast = "view-Student-District";

    private string _results = null!;

    [SetUp]
    public void SetUp() => _results = Directory.CreateTempSubdirectory("perf-diagnosis-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_results, recursive: true);

    /// <summary>
    /// Records what it is asked for and can fail at any of it.
    /// </summary>
    private sealed class FakeSession(PerfTrackedIndexDiagnosisSettings settings)
        : IPerfTrackedIndexDiagnosisSession
    {
        public List<string> Calls { get; } = [];

        public Action<string> Before { get; init; } = _ => { };

        public Task PreflightAsync()
        {
            Call("preflight");
            return Task.CompletedTask;
        }

        public Task<PerfTrackedIndexDiagnosisTarget> PrepareAsync()
        {
            Call("prepare");
            return Task.FromResult(
                new PerfTrackedIndexDiagnosisTarget(
                    new PerfCodeIdentity(new string('1', 40), new string('1', 40), ["changed.cs"]),
                    "18.6",
                    [
                        .. settings.ShapeIds.Select(id => new PerfTrackedChangeStatementInput(
                            id,
                            "strategy",
                            false,
                            new RelationalCommand($"SELECT @id -- {id}", [new RelationalParameter("@id", 7L)])
                        )),
                    ]
                )
            );
        }

        public Task<string> EstimateAsync(PerfTrackedChangeStatementInput statement)
        {
            Call($"estimate {statement.ShapeId}");
            return Task.FromResult($"estimated {statement.ShapeId}");
        }

        public Task<PerfTrackedChangeReadEvidence> ExecuteAsync(PerfTrackedChangeStatementInput statement)
        {
            Call($"execute {statement.ShapeId}");
            return Task.FromResult(
                new PerfTrackedChangeReadEvidence(
                    statement.ShapeId,
                    12.5,
                    new PerfTrackedChangeStatementResult(3, "hash"),
                    99,
                    $"actual {statement.ShapeId}",
                    null
                )
            );
        }

        public ValueTask DisposeAsync()
        {
            Call("dispose");
            return ValueTask.CompletedTask;
        }

        private void Call(string what)
        {
            Calls.Add(what);
            Before(what);
        }
    }

    private PerfTrackedIndexDiagnosisSettings Settings(
        bool execute,
        PerfReadConfiguration? configuration = null
    ) =>
        new(
            configuration ?? ReadDecisions.Postgresql,
            PerfTrackedChangeIndexSeedContract.Full,
            [Slow, Fast],
            execute,
            _results
        );

    private static FakeSession FailingAt(
        PerfTrackedIndexDiagnosisSettings settings,
        string call,
        Exception failure
    ) =>
        new(settings)
        {
            Before = what =>
            {
                if (what == call)
                {
                    throw failure;
                }
            },
        };

    private static NpgsqlException Timeout() => new("Exception while reading", new TimeoutException());

    private static string[] FilesIn(string directory) =>
        [.. Directory.EnumerateFiles(directory).Select(file => Path.GetFileName(file)!)];

    [Test]
    public async Task It_saves_estimated_plans_and_executes_nothing()
    {
        PerfTrackedIndexDiagnosisSettings settings = Settings(execute: false);
        FakeSession session = new(settings);

        string directory = await PerfTrackedIndexDiagnosis.RunAsync(settings, session, _ => { });

        session
            .Calls.Should()
            .Equal("preflight", "prepare", $"estimate {Slow}", $"estimate {Fast}", "dispose");
        Path.GetFileName(directory).Should().StartWith("tracked-index-diagnosis-postgresql-full-");
        FilesIn(directory)
            .Should()
            .BeEquivalentTo("diagnosis.json", $"{Slow}.estimated.json", $"{Fast}.estimated.json");
        (await File.ReadAllTextAsync(Path.Combine(directory, $"{Slow}.estimated.json")))
            .Should()
            .Be($"estimated {Slow}");
    }

    [Test]
    public async Task It_describes_what_the_plans_belong_to()
    {
        PerfTrackedIndexDiagnosisSettings settings = Settings(execute: false);

        string directory = await PerfTrackedIndexDiagnosis.RunAsync(settings, new FakeSession(settings), _ =>
        { });

        JsonNode description = JsonNode.Parse(
            await File.ReadAllTextAsync(Path.Combine(directory, "diagnosis.json"))
        )!;
        description["scale"]!.GetValue<string>().Should().Be("full");
        description["code"]!["dirtyPaths"]!.ToJsonString().Should().Be("""["changed.cs"]""");
        JsonNode statement = description["statements"]![0]!;
        statement["shapeId"]!.GetValue<string>().Should().Be(Slow);
        statement["sql"]!.GetValue<string>().Should().Be($"SELECT @id -- {Slow}");
        statement["parameters"]![0]!["value"]!.GetValue<long>().Should().Be(7);
    }

    [Test]
    public async Task It_saves_every_estimated_plan_first_and_goes_on_after_a_timeout()
    {
        PerfTrackedIndexDiagnosisSettings settings = Settings(execute: true);
        FakeSession session = FailingAt(settings, $"execute {Slow}", Timeout());

        string directory = await PerfTrackedIndexDiagnosis.RunAsync(settings, session, _ => { });

        session
            .Calls.Should()
            .Equal(
                "preflight",
                "prepare",
                $"estimate {Slow}",
                $"estimate {Fast}",
                $"execute {Slow}",
                $"execute {Fast}",
                "dispose"
            );
        FilesIn(directory)
            .Should()
            .BeEquivalentTo(
                "diagnosis.json",
                $"{Slow}.estimated.json",
                $"{Slow}.execution.json",
                $"{Fast}.estimated.json",
                $"{Fast}.actual.json",
                $"{Fast}.execution.json"
            );
        JsonNode slow = JsonNode.Parse(
            await File.ReadAllTextAsync(Path.Combine(directory, $"{Slow}.execution.json"))
        )!;
        slow["outcome"]!.GetValue<string>().Should().Be("TimedOut");
        slow["elapsedMs"].Should().BeNull();
        slow["causes"]!
            .ToJsonString()
            .Should()
            .Be("""[{"type":"NpgsqlException","code":null},{"type":"TimeoutException","code":null}]""");
        JsonNode fast = JsonNode.Parse(
            await File.ReadAllTextAsync(Path.Combine(directory, $"{Fast}.execution.json"))
        )!;
        fast["outcome"]!.GetValue<string>().Should().Be("Completed");
        fast["elapsedMs"]!.GetValue<double>().Should().Be(12.5);
        fast["value"]!.GetValue<long>().Should().Be(3);
    }

    [Test]
    public async Task It_stops_at_any_other_failure_and_keeps_the_estimated_plans()
    {
        PerfTrackedIndexDiagnosisSettings settings = Settings(execute: true, ReadDecisions.Mssql170);
        FakeSession session = FailingAt(
            settings,
            $"execute {Slow}",
            new PerfObservationException("wrong result")
        );

        await FluentActions
            .Awaiting(() => PerfTrackedIndexDiagnosis.RunAsync(settings, session, _ => { }))
            .Should()
            .ThrowAsync<PerfObservationException>();

        session.Calls.TakeLast(2).Should().Equal($"execute {Slow}", "dispose");
        FilesIn(Directory.EnumerateDirectories(_results).Single())
            .Should()
            .BeEquivalentTo("diagnosis.json", $"{Slow}.estimated.sqlplan", $"{Fast}.estimated.sqlplan");
    }

    [Test]
    public async Task It_makes_nothing_when_the_preflight_fails()
    {
        PerfTrackedIndexDiagnosisSettings settings = Settings(execute: false);
        FakeSession session = FailingAt(settings, "preflight", new InvalidOperationException());

        await FluentActions
            .Awaiting(() => PerfTrackedIndexDiagnosis.RunAsync(settings, session, _ => { }))
            .Should()
            .ThrowAsync<InvalidOperationException>();

        session.Calls.Should().Equal("preflight", "dispose");
        Directory.EnumerateFileSystemEntries(_results).Should().BeEmpty();
    }

    [Test]
    public async Task It_never_passes_for_a_package()
    {
        PerfTrackedIndexDiagnosisSettings settings = Settings(execute: true);
        string directory = await PerfTrackedIndexDiagnosis.RunAsync(settings, new FakeSession(settings), _ =>
        { });

        await FluentActions
            .Awaiting(() => PerfTrackedIndexPackage.ReadAsync(directory))
            .Should()
            .ThrowAsync<PerfObservationException>();
    }

    [Test]
    public void It_takes_only_the_time_limits_for_a_timeout()
    {
        PerfTrackedIndexDiagnosis.IsTimeout(Timeout()).Should().BeTrue();
        PerfTrackedIndexDiagnosis.IsTimeout(Postgres("57014")).Should().BeTrue();
        PerfTrackedIndexDiagnosis.IsTimeout(Postgres("53100")).Should().BeFalse();
        PerfTrackedIndexDiagnosis
            .IsTimeout(new NpgsqlException("lost", new IOException()))
            .Should()
            .BeFalse();
        PerfTrackedIndexDiagnosis.IsTimeout(new InvalidOperationException()).Should().BeFalse();

        static PostgresException Postgres(string state) => new("message", "ERROR", "ERROR", state);
    }
}

[TestFixture]
public class Given_The_Settings_Of_A_Tracked_Index_Diagnosis
{
    private static readonly string _results = Path.GetTempPath();

    private static Dictionary<string, string?> Variables() =>
        new()
        {
            [PerfEnvironmentVariables.TrackedIndexConfiguration] = "postgresql",
            [PerfEnvironmentVariables.TrackedIndexScale] = "full",
            [PerfEnvironmentVariables.TrackedIndexShapes] =
                " view-Student-District ; Deletes-Contact-BothFull-District-Count;",
            [PerfEnvironmentVariables.TrackedIndexPlans] = "estimated",
            [PerfEnvironmentVariables.ResultsDirectory] = _results,
        };

    [Test]
    public void It_takes_the_full_data_and_only_the_named_shapes()
    {
        Dictionary<string, string?> variables = Variables();

        PerfTrackedIndexDiagnosisSettings settings = PerfTrackedIndexDiagnosisSettings.Load(
            variables.GetValueOrDefault
        );

        settings.Configuration.Should().Be(ReadDecisions.Postgresql);
        settings.Contract.Should().BeSameAs(PerfTrackedChangeIndexSeedContract.Full);
        settings.ShapeIds.Should().Equal("view-Student-District", "Deletes-Contact-BothFull-District-Count");
        settings.Execute.Should().BeFalse();
        settings.ResultsDirectory.Should().Be(_results);

        variables[PerfEnvironmentVariables.TrackedIndexPlans] = "actual";
        PerfTrackedIndexDiagnosisSettings.Load(variables.GetValueOrDefault).Execute.Should().BeTrue();
    }

    [TestCase(PerfEnvironmentVariables.TrackedIndexConfiguration, null)]
    [TestCase(PerfEnvironmentVariables.TrackedIndexScale, null)]
    [TestCase(PerfEnvironmentVariables.ResultsDirectory, "results")]
    [TestCase(PerfEnvironmentVariables.TrackedIndexShapes, null)]
    [TestCase(PerfEnvironmentVariables.TrackedIndexShapes, " ; ")]
    [TestCase(PerfEnvironmentVariables.TrackedIndexShapes, "view-Student-District;view-student-district")]
    [TestCase(PerfEnvironmentVariables.TrackedIndexShapes, "view-Student-District;view-Student-District")]
    [TestCase(PerfEnvironmentVariables.TrackedIndexShapes, "Tombstone-StudentSchoolAssociation")]
    [TestCase(PerfEnvironmentVariables.TrackedIndexPlans, null)]
    [TestCase(PerfEnvironmentVariables.TrackedIndexPlans, "Actual")]
    [TestCase("GITHUB_ACTIONS", "true")]
    public void It_refuses_a_missing_or_unknown_value(string name, string? value)
    {
        Dictionary<string, string?> variables = Variables();
        variables[name] = value;

        FluentActions
            .Invoking(() => PerfTrackedIndexDiagnosisSettings.Load(variables.GetValueOrDefault))
            .Should()
            .Throw<PerfConfigurationException>()
            .WithMessage($"*{(name == "GITHUB_ACTIONS" ? "CI" : name)}*");
    }
}

[TestFixture]
public class Given_The_Cached_Plans_Of_A_Compiled_Statement
{
    private static string Showplan(string parameter) => $"""
        <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan"><ParameterList>
        <ColumnReference Column="@p" {parameter} /></ParameterList></ShowPlanXML>
        """;

    private static readonly string _compiled = Showplan("ParameterCompiledValue=\"(1)\"");

    [Test]
    public void It_returns_the_one_plan_compiled_for_the_values() =>
        PerfTrackedChangeEstimatedPlan
            .RequireMssqlPlan(ReadEvidenceSamples.Count, [(_compiled, 0)])
            .Should()
            .Be(_compiled);

    [Test]
    public void It_refuses_no_plan_several_an_executed_one_and_one_without_the_values()
    {
        (IReadOnlyList<(string, int)> Plans, string Reason)[] refused =
        [
            ([], "0 plans"),
            ([(_compiled, 0), (_compiled, 0)], "2 plans"),
            ([(_compiled, 1)], "was executed"),
            ([(Showplan(""), 0)], "not compiled"),
        ];
        foreach ((IReadOnlyList<(string, int)> plans, string reason) in refused)
        {
            FluentActions
                .Invoking(() =>
                    PerfTrackedChangeEstimatedPlan.RequireMssqlPlan(ReadEvidenceSamples.Count, plans)
                )
                .Should()
                .Throw<PerfObservationException>()
                .WithMessage($"*{reason}*");
        }
    }
}
