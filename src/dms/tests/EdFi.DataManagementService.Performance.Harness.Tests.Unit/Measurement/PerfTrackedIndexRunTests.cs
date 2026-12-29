// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.Harness.Tests.Unit.Results;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;
using EdFi.DataManagementService.Performance.TrackedIndex.Measurement;
using EdFi.DataManagementService.Performance.TrackedIndex.Results;
using FluentAssertions;

namespace EdFi.DataManagementService.Performance.Harness.Tests.Unit.Measurement;

/// <summary>
/// Writes a stand-in for the file of each shape and returns a decision that passes. It records what it is
/// asked for and can fail at any of it.
/// </summary>
internal sealed class FakeTrackedIndexSession(PerfTrackedIndexRunSettings settings) : IPerfTrackedIndexSession
{
    private readonly Dictionary<string, PerfReadShapeDecision> _reads = ReadDecisions
        .Shapes(settings.Configuration)
        .ToDictionary(shape => shape.ShapeId);
    private int _checks;

    public List<string> Calls { get; } = [];

    /// <summary>
    /// Runs before a call is answered, and can throw instead of it.
    /// </summary>
    public Action<string> Before { get; init; } = _ => { };

    public Func<PerfTrackedIndexSetup, PerfTrackedIndexSetup> ChangeSetup { get; init; } = setup => setup;

    public double WriteRatio { get; init; } = 1.5;

    public PerfTrackedChangeIndexExpectations Expectations => ReadDecisions.Expectations;

    public Task PreflightAsync()
    {
        Call("preflight");
        return Task.CompletedTask;
    }

    public Task<PerfTrackedIndexSetup> PrepareAsync(string runId)
    {
        Call("prepare");
        return Task.FromResult(ChangeSetup(SetupSamples.SetupOf(runId, settings)));
    }

    public async Task MeasureWritesAsync(
        PerfTrackedIndexPackage package,
        IReadOnlyList<PerfTrackedWriteShape> shapes,
        Action<PerfWriteShapeDecision> completed
    )
    {
        shapes.Select(shape => shape.ResourceName).Distinct().Should().ContainSingle();
        await package.WriteWriteSetupAsync(shapes[0].ResourceName, new { shapes[0].ResourceName });
        foreach (PerfTrackedWriteShape shape in shapes)
        {
            await WriteShapeAsync(package, shape.Id);
            completed(WriteDecisions.Decide(settings.Configuration, WriteRatio, shape));
        }
    }

    public async Task<PerfReadShapeDecision> MeasureReadAsync(PerfTrackedIndexPackage package, string shapeId)
    {
        await WriteShapeAsync(package, shapeId);
        return _reads[shapeId];
    }

    public Task RequireUnchangedAsync(PerfTrackedIndexSetup setup)
    {
        Call($"check {++_checks}");
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Call("dispose");
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// As the real one does, a shape that fails leaves only a file that ends in <c>.partial</c>.
    /// </summary>
    private async Task WriteShapeAsync(PerfTrackedIndexPackage package, string shapeId)
    {
        string path = Path.Combine(
            package.WorkingDirectory,
            PerfShapeArtifact.FileOf(settings.Configuration, shapeId)
        );
        await File.WriteAllTextAsync($"{path}.1.partial", shapeId);
        Call(shapeId);
        File.Move($"{path}.1.partial", path);
    }

    private void Call(string what)
    {
        Calls.Add(what);
        Before(what);
    }
}

[TestFixture]
public class Given_A_Tracked_Index_Run
{
    private const string SmokeWrite = "Tombstone-StudentSchoolAssociation";
    private const string SmokeRead = "view-Student-District";

    private string _results = null!;

    [SetUp]
    public void SetUp() => _results = Directory.CreateTempSubdirectory("perf-run-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_results, recursive: true);

    private PerfTrackedIndexRunSettings Settings(
        PerfTrackedIndexPlan plan,
        PerfReadConfiguration? configuration = null
    ) => new(configuration ?? ReadDecisions.Mssql170, plan, _results, "container");

    private static Task<string> CollectAsync(
        PerfTrackedIndexRunSettings settings,
        FakeTrackedIndexSession session,
        List<string>? reports = null
    ) => PerfTrackedIndexRun.CollectAsync(settings, session, (reports ?? []).Add);

    [Test]
    public async Task It_measures_every_insert_before_every_read_and_decides()
    {
        foreach (PerfReadConfiguration configuration in PerfReadConfiguration.All)
        {
            PerfTrackedIndexRunSettings settings = Settings(PerfTrackedIndexPlan.Full, configuration);
            FakeTrackedIndexSession session = new(settings);
            List<string> reports = [];

            string directory = await CollectAsync(settings, session, reports);

            string[] expected =
            [
                "preflight",
                "prepare",
                .. PerfTrackedChangeIndexScenarios.WriteShapes.Select(shape => shape.Id),
                "check 1",
                .. PerfTrackedChangeIndexScenarios.ShapeIds,
                "check 2",
                "dispose",
            ];
            session.Calls.Should().Equal(expected);
            session.Calls.Should().HaveCount(10 + 268 + 5);
            reports.Should().Contain(report => report.StartsWith("[1/278]")).And.HaveCount(278 + 5);

            Directory.EnumerateFileSystemEntries(_results).Should().Contain(directory);
            Path.GetFileName(directory).Should().Contain($"-{configuration.ArtifactName()}-full-");
            PerfTrackedIndexManifest manifest = await PerfTrackedIndexPackage.ReadAsync(directory);
            manifest.Configuration.Should().Be(configuration);
            manifest.Scale.Should().Be("full");
            manifest.Files.Should().HaveCount(1 + 5 + 278);
            manifest.Decision!.Writes.Should().Be(PerfWriteStatus.Passed);
            manifest.Decision.Reads.Should().Be(PerfReadStatus.Passed);
            manifest.Decision.ReadFailures.Should().BeEmpty();
            manifest.Decision.StoragePassed.Should().BeTrue();
            manifest
                .Decision.Storage.Should()
                .HaveCount(5)
                .And.OnlyContain(table => table.AddedIndexSize == 100);
        }
    }

    [Test]
    public async Task It_completes_with_a_gate_that_failed()
    {
        PerfTrackedIndexRunSettings settings = Settings(PerfTrackedIndexPlan.Full);

        string directory = await CollectAsync(
            settings,
            new FakeTrackedIndexSession(settings) { WriteRatio = 3 }
        );

        (await PerfTrackedIndexPackage.ReadAsync(directory))
            .Decision!.Writes.Should()
            .Be(PerfWriteStatus.Failed);
    }

    [Test]
    public async Task It_takes_the_same_path_with_two_shapes_as_a_smoke_and_decides_nothing()
    {
        PerfTrackedIndexRunSettings settings = Settings(PerfTrackedIndexPlan.Smoke);
        FakeTrackedIndexSession session = new(settings);

        string directory = await CollectAsync(settings, session);

        session
            .Calls.Should()
            .Equal("preflight", "prepare", SmokeWrite, "check 1", SmokeRead, "check 2", "dispose");
        Path.GetFileName(directory).Should().Contain("-smoke-");
        PerfTrackedIndexManifest manifest = await PerfTrackedIndexPackage.ReadAsync(directory);
        manifest.Scale.Should().Be("smoke");
        manifest.Decision.Should().BeNull();
        manifest
            .Files.Select(file => file.Path)
            .Should()
            .Equal(
                "setup.json",
                "mssql-170/write-setup-StudentSchoolAssociation.json",
                $"mssql-170/{SmokeWrite}.ndjson.gz",
                $"mssql-170/{SmokeRead}.ndjson.gz"
            );
    }

    [Test]
    public async Task It_makes_nothing_when_the_preflight_fails()
    {
        PerfTrackedIndexRunSettings settings = Settings(PerfTrackedIndexPlan.Full);
        FakeTrackedIndexSession session = FailingAt(settings, "preflight");

        await FluentActions
            .Awaiting(() => CollectAsync(settings, session))
            .Should()
            .ThrowAsync<TimeoutException>();

        session.Calls.Should().Equal("preflight", "dispose");
        Directory.EnumerateFileSystemEntries(_results).Should().BeEmpty();
    }

    [TestCase("prepare", 0, "setup")]
    [TestCase(SmokeWrite, 0, "inserts into StudentSchoolAssociation")]
    [TestCase("KeyChange-StudentSchoolAssociation", 1, "inserts into StudentSchoolAssociation")]
    [TestCase("check 1", 10, "check after the inserts")]
    [TestCase(SmokeRead, 11, SmokeRead)]
    [TestCase("check 2", 278, "check after the reads")]
    public async Task It_stops_at_any_failure_and_keeps_what_was_completed(
        string call,
        int completed,
        string stage
    )
    {
        PerfTrackedIndexRunSettings settings = Settings(PerfTrackedIndexPlan.Full);
        FakeTrackedIndexSession session = FailingAt(settings, call);

        await FluentActions
            .Awaiting(() => CollectAsync(settings, session))
            .Should()
            .ThrowAsync<TimeoutException>();

        session.Calls.TakeLast(2).Should().Equal(call, "dispose");
        string directory = Directory.EnumerateFileSystemEntries(_results).Should().ContainSingle().Subject;
        directory.Should().EndWith(".incomplete");
        string[] files =
        [
            .. Directory
                .EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Select(Path.GetFileName)!,
        ];
        files.Count(file => file.EndsWith(".ndjson.gz")).Should().Be(completed);
        files
            .Count(file => file.EndsWith(".partial"))
            .Should()
            .Be(call == "prepare" || call.StartsWith("check") ? 0 : 1);
        files.Should().NotContain("manifest.json");
        JsonNode failure = JsonNode.Parse(
            await File.ReadAllTextAsync(Path.Combine(directory, "failure.json"))
        )!;
        failure["stage"]!.GetValue<string>().Should().Be(stage);
        failure["causes"]!.ToJsonString().Should().Be("""[{"type":"TimeoutException","code":null}]""");
        await FluentActions
            .Awaiting(() => PerfTrackedIndexPackage.ReadAsync(directory))
            .Should()
            .ThrowAsync<PerfObservationException>();
    }

    [Test]
    public async Task It_records_the_kind_of_every_cause_and_no_message()
    {
        PerfTrackedIndexRunSettings settings = Settings(PerfTrackedIndexPlan.Smoke);
        FakeTrackedIndexSession session = new(settings)
        {
            Before = call =>
            {
                if (call == SmokeWrite)
                {
                    throw FailureSamples.WithSecrets();
                }
            },
        };

        // Whoever runs it still gets everything.
        (
            await FluentActions
                .Awaiting(() => CollectAsync(settings, session))
                .Should()
                .ThrowAsync<AggregateException>()
        )
            .Which.ToString()
            .Should()
            .Contain(FailureSamples.Secret);

        string directory = Directory.EnumerateDirectories(_results).Single();
        string json = await File.ReadAllTextAsync(Path.Combine(directory, "failure.json"));
        json.Should().NotContain(FailureSamples.Secret).And.NotContain("Password");
        JsonNode.Parse(json)!["causes"]!.ToJsonString().Should().Be(FailureSamples.Causes);
    }

    [Test]
    public async Task It_measures_nothing_for_evidence_with_code_or_data_that_cannot_be_evidence()
    {
        PerfTrackedIndexRunSettings settings = Settings(PerfTrackedIndexPlan.Full);
        foreach (
            Func<PerfTrackedIndexSetup, PerfTrackedIndexSetup> change in new Func<
                PerfTrackedIndexSetup,
                PerfTrackedIndexSetup
            >[]
            {
                setup => setup with { Code = setup.Code with { DirtyPaths = ["changed.cs"] } },
                setup => setup with { Code = setup.Code with { BuiltFrom = new string('2', 40) } },
                setup => setup with { Data = setup.Data with { FloorFailures = ["Too small."] } },
                setup => setup with { Data = setup.Data with { Scale = "smoke" } },
                setup => setup with { Configuration = ReadDecisions.Postgresql },
                setup => setup with { RunId = "another" },
            }
        )
        {
            FakeTrackedIndexSession session = new(settings) { ChangeSetup = change };

            await FluentActions
                .Awaiting(() => CollectAsync(settings, session))
                .Should()
                .ThrowAsync<PerfObservationException>();

            session.Calls.Should().Equal("preflight", "prepare", "dispose");
        }
    }

    [Test]
    public async Task It_accepts_uncommitted_code_for_a_smoke()
    {
        PerfTrackedIndexRunSettings settings = Settings(PerfTrackedIndexPlan.Smoke);
        FakeTrackedIndexSession session = new(settings)
        {
            ChangeSetup = setup => setup with { Code = setup.Code with { DirtyPaths = ["changed.cs"] } },
        };

        await PerfTrackedIndexPackage.ReadAsync(await CollectAsync(settings, session));
    }

    [Test]
    public async Task It_does_not_finish_with_a_file_missing_or_left_over()
    {
        PerfTrackedIndexRunSettings settings = Settings(PerfTrackedIndexPlan.Smoke);
        foreach (string change in new[] { "remove", "add" })
        {
            FakeTrackedIndexSession session = new(settings)
            {
                Before = call =>
                {
                    if (call == "check 2")
                    {
                        string shape = Directory
                            .EnumerateFiles(_results, $"{SmokeRead}.ndjson.gz", SearchOption.AllDirectories)
                            .Single(path => path.Contains(".incomplete"));
                        if (change == "remove")
                        {
                            File.Delete(shape);
                        }
                        else
                        {
                            File.Copy(shape, $"{shape}.2.partial");
                        }
                    }
                },
            };

            await FluentActions
                .Awaiting(() => CollectAsync(settings, session))
                .Should()
                .ThrowAsync<PerfObservationException>();

            string directory = Directory.EnumerateDirectories(_results).Single();
            directory.Should().EndWith(".incomplete");
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task It_never_replaces_a_directory_of_its_name()
    {
        PerfTrackedIndexRunSettings settings = Settings(PerfTrackedIndexPlan.Smoke);
        string existing = "";
        FakeTrackedIndexSession session = new(settings)
        {
            Before = call =>
            {
                if (call == "check 2")
                {
                    existing = Directory.EnumerateDirectories(_results).Single().Replace(".incomplete", "");
                    Directory.CreateDirectory(existing);
                }
            },
        };

        await FluentActions
            .Awaiting(() => CollectAsync(settings, session))
            .Should()
            .ThrowAsync<IOException>();

        Directory.EnumerateFileSystemEntries(existing).Should().BeEmpty();
        Directory.Exists($"{existing}.incomplete").Should().BeTrue();
    }

    [Test]
    public async Task It_reports_databases_that_could_not_be_released()
    {
        PerfTrackedIndexRunSettings settings = Settings(PerfTrackedIndexPlan.Smoke);

        // The evidence was complete before, so it stays.
        await FluentActions
            .Awaiting(() => CollectAsync(settings, FailingAt(settings, "dispose")))
            .Should()
            .ThrowAsync<TimeoutException>()
            .WithMessage("dispose*");
        await PerfTrackedIndexPackage.ReadAsync(Directory.EnumerateDirectories(_results).Single());

        // A failure before it is reported too.
        AggregateException both = (
            await FluentActions
                .Awaiting(() => CollectAsync(settings, FailingAt(settings, SmokeRead, "dispose")))
                .Should()
                .ThrowAsync<AggregateException>()
        ).Which;
        both.InnerExceptions.Should().HaveCount(2);
    }

    private static FakeTrackedIndexSession FailingAt(
        PerfTrackedIndexRunSettings settings,
        params string[] calls
    ) =>
        new(settings)
        {
            Before = call =>
            {
                if (calls.Contains(call))
                {
                    throw new TimeoutException($"{call} took too long");
                }
            },
        };

    [TestCase("shape changed")]
    [TestCase("shape missing")]
    [TestCase("setup missing")]
    [TestCase("partial left")]
    [TestCase("file added")]
    [TestCase("no manifest")]
    [TestCase("not JSON")]
    [TestCase("version")]
    [TestCase("unknown part")]
    [TestCase("run")]
    [TestCase("configuration")]
    [TestCase("called full")]
    [TestCase("decided")]
    [TestCase("file not listed")]
    [TestCase("setup of another run")]
    [TestCase("renamed")]
    public async Task It_reads_only_an_intact_package(string damage)
    {
        PerfTrackedIndexRunSettings settings = Settings(PerfTrackedIndexPlan.Smoke);
        string directory = await CollectAsync(settings, new FakeTrackedIndexSession(settings));
        await PerfTrackedIndexPackage.ReadAsync(directory);
        string shape = Path.Combine(directory, "mssql-170", $"{SmokeRead}.ndjson.gz");
        string setup = Path.Combine(directory, "setup.json");
        string manifest = Path.Combine(directory, "manifest.json");

        switch (damage)
        {
            case "shape changed":
                await File.WriteAllTextAsync(shape, SmokeRead.ToUpperInvariant());
                break;
            case "shape missing":
                File.Delete(shape);
                break;
            case "setup missing":
                File.Delete(setup);
                break;
            case "partial left":
                await File.WriteAllTextAsync($"{shape}.1.partial", "");
                break;
            case "file added":
                await File.WriteAllTextAsync(Path.Combine(directory, "note.txt"), "");
                break;
            case "no manifest":
                File.Delete(manifest);
                break;
            case "not JSON":
                await File.WriteAllTextAsync(manifest, "{");
                break;
            case "version":
                Change(root => root["version"] = 2);
                break;
            case "unknown part":
                Change(root => root["note"] = "x");
                break;
            case "run":
                Change(root => root["runId"] = "another");
                break;
            case "configuration":
                Change(root => root["configuration"]!["compatibilityLevel"] = 160);
                break;
            case "called full":
                Change(root => root["scale"] = "full");
                break;
            case "decided":
                Change(root =>
                    root["decision"] = JsonSerializer.SerializeToNode(
                        new PerfTrackedIndexRunDecision(
                            PerfWriteStatus.Passed,
                            PerfReadStatus.Passed,
                            [],
                            true,
                            50,
                            []
                        ),
                        PerfShapeArtifact.Json
                    )
                );
                break;
            case "file not listed":
                Change(root => root["files"]!.AsArray().RemoveAt(3));
                break;
            case "setup of another run":
                string other = SetupSamples.SetupOf("another", settings).Serialize();
                await File.WriteAllTextAsync(setup, other);
                byte[] bytes = await File.ReadAllBytesAsync(setup);
                Change(root =>
                {
                    root["files"]![0]!["bytes"] = bytes.Length;
                    root["files"]![0]!["sha256"] = Convert.ToHexStringLower(
                        System.Security.Cryptography.SHA256.HashData(bytes)
                    );
                });
                break;
            case "renamed":
                Directory.Move(directory, $"{directory}-2");
                directory += "-2";
                break;
        }

        await FluentActions
            .Awaiting(() => PerfTrackedIndexPackage.ReadAsync(directory))
            .Should()
            .ThrowAsync<PerfObservationException>();

        void Change(Action<JsonNode> change)
        {
            JsonNode root = JsonNode.Parse(File.ReadAllText(manifest))!;
            change(root);
            File.WriteAllText(manifest, root.ToJsonString(PerfShapeArtifact.IndentedJson));
        }
    }
}

[TestFixture]
public class Given_The_Settings_Of_A_Tracked_Index_Run
{
    private static readonly string _results = Path.GetTempPath();

    private static Dictionary<string, string?> Variables() =>
        new()
        {
            [PerfEnvironmentVariables.TrackedIndexConfiguration] = "mssql-160",
            [PerfEnvironmentVariables.TrackedIndexScale] = "full",
            [PerfEnvironmentVariables.ResultsDirectory] = _results,
            [PerfEnvironmentVariables.TrackedIndexContainer] = " container ",
        };

    [Test]
    public void It_names_one_configuration_and_plan()
    {
        Dictionary<string, string?> variables = Variables();

        PerfTrackedIndexRunSettings
            .Load(variables.GetValueOrDefault)
            .Should()
            .Be(
                new PerfTrackedIndexRunSettings(
                    ReadDecisions.Mssql160,
                    PerfTrackedIndexPlan.Full,
                    _results,
                    "container"
                )
            );

        variables[PerfEnvironmentVariables.TrackedIndexScale] = "smoke";
        PerfTrackedIndexRunSettings
            .Load(variables.GetValueOrDefault)
            .Plan.Should()
            .BeSameAs(PerfTrackedIndexPlan.Smoke);
    }

    [Test]
    public void It_measures_the_whole_protocol_unless_it_is_a_smoke()
    {
        PerfTrackedIndexPlan.Full.Writes.Should().HaveCount(10);
        PerfTrackedIndexPlan.Full.Reads.Should().HaveCount(268).And.OnlyHaveUniqueItems();
        PerfTrackedIndexPlan.Smoke.Writes.Should().ContainSingle();
        PerfTrackedIndexPlan.Smoke.Reads.Should().ContainSingle().Which.Should().StartWith("view-");
        PerfTrackedChangeIndexScenarios.ShapeIds.Should().Contain(PerfTrackedIndexPlan.Smoke.Reads);
    }

    [TestCase(PerfEnvironmentVariables.TrackedIndexConfiguration, null)]
    [TestCase(PerfEnvironmentVariables.TrackedIndexConfiguration, "mssql")]
    [TestCase(PerfEnvironmentVariables.TrackedIndexConfiguration, "postgresql,mssql-160")]
    [TestCase(PerfEnvironmentVariables.TrackedIndexScale, null)]
    [TestCase(PerfEnvironmentVariables.TrackedIndexScale, "FULL")]
    [TestCase(PerfEnvironmentVariables.ResultsDirectory, null)]
    [TestCase(PerfEnvironmentVariables.ResultsDirectory, "results")]
    [TestCase(PerfEnvironmentVariables.TrackedIndexContainer, " ")]
    [TestCase("GITHUB_ACTIONS", "true")]
    public void It_refuses_a_missing_or_unknown_value(string name, string? value)
    {
        Dictionary<string, string?> variables = Variables();
        variables[name] = value;

        FluentActions
            .Invoking(() => PerfTrackedIndexRunSettings.Load(variables.GetValueOrDefault))
            .Should()
            .Throw<PerfConfigurationException>();
    }
}
