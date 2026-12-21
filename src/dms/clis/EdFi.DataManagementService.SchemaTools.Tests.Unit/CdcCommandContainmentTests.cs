// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using EdFi.DataManagementService.Backend.Cdc;
using EdFi.DataManagementService.Backend.Cdc.Tests.Unit;
using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Core.DocumentCache.Cdc;
using EdFi.DataManagementService.Core.Startup;
using EdFi.DataManagementService.SchemaTools.Cdc;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using CoreProvider = EdFi.DataManagementService.Core.DocumentCache.Cdc.CdcProvider;
using Ddl = EdFi.DataManagementService.Backend.Ddl;

namespace EdFi.DataManagementService.SchemaTools.Tests.Unit;

public partial class Given_Cdc_command_configuration
{
    private const string PreparationSentinel = "private-cms-schema-connection-sentinel";

    private static IEnumerable<TestCaseData> PreparationFailures()
    {
        foreach (
            var operation in new[]
            {
                CdcCommandOperation.Status,
                CdcCommandOperation.Watch,
                CdcCommandOperation.Stop,
                CdcCommandOperation.Start,
                CdcCommandOperation.Restart,
                CdcCommandOperation.Resume,
                CdcCommandOperation.IncreaseRecordSize,
            }
        )
        {
            foreach (
                string boundary in new[]
                {
                    "schema-load",
                    "schema-result",
                    "ddl-inventory",
                    "cms",
                    "target",
                    "membership",
                    "runtime-schema",
                }
            )
            {
                foreach (bool terminal in new[] { false, true })
                {
                    yield return new TestCaseData(operation, boundary, terminal, false);
                    if (operation == CdcCommandOperation.IncreaseRecordSize)
                    {
                        yield return new TestCaseData(operation, boundary, terminal, true);
                    }
                }
            }
        }
        foreach (
            string boundary in new[] { "configuration-unavailable", "failed-shutdown", "uncertain-stop" }
        )
        {
            yield return new TestCaseData(CdcCommandOperation.IncreaseRecordSize, boundary, true, true);
        }
    }

    [TestCaseSource(nameof(PreparationFailures))]
    public async Task It_dispatches_containment_and_stop_before_fallible_preparation(
        CdcCommandOperation operation,
        string boundary,
        bool terminal,
        bool pendingIncrease
    )
    {
        var request = await RequestAsync();
        var services = new ServiceCollection();
        services.AddDmsCdcControlPlane();
        services.Configure<CdcBindingStateStoreOptions>(options => options.RootPath = _root);
        await using var scope = services.BuildServiceProvider();
        var bindings = scope.GetRequiredService<ICdcBindingLifecycleService>();
        await RetainBindingAsync(bindings, request, terminal);
        var original = await bindings.ExactMatchBindingAsync(request.Binding);
        var acknowledgement = new CdcCommandAcknowledgement(
            Guid.NewGuid(),
            request.Binding.ToCompleteBindingIdentity(),
            request.ConnectorPolicy.MaxRecordBytes,
            20000000,
            33554432,
            "operator",
            true,
            []
        );
        string acknowledgementPath = Path.Combine(_root, "acknowledgement-input.txt");
        await File.WriteAllTextAsync(
            acknowledgementPath,
            JsonSerializer.Serialize(acknowledgement, CdcCommandHost.JsonOptions)
        );
        if (pendingIncrease)
        {
            await using var session = await new LocalCdcWorkflowJournalStore(_root).AcquireAsync(
                TimeSpan.FromSeconds(1),
                TimeSpan.FromMilliseconds(1),
                default
            );
            var journal = await session.ReadAsync(request.TargetIdentity, default);
            var increaseScope = new CdcRecordSizeIncreaseScope(
                acknowledgement.OperationId,
                acknowledgement.BindingIdentity,
                acknowledgement.PreviousMaxRecordBytes,
                acknowledgement.RequestedMaxRecordBytes
            );
            var confirmation = session.BeginRecordSizeAcknowledgement(journal.WorkflowId, increaseScope);
            await confirmation.ConfirmAndRunAsync(
                new(
                    increaseScope,
                    new(confirmation.InvocationId, "operator", DateTimeOffset.UtcNow, true, []),
                    true
                ),
                _ => Task.FromResult(true),
                default
            );
        }
        List<string> trace = [];
        using var http = new ContainmentHandler(request.Binding.ConnectorName, trace)
        {
            AfterStop = _ =>
                boundary is "failed-shutdown" or "uncertain-stop"
                    ? Task.FromException(new HttpRequestException(PreparationSentinel))
                    : Task.CompletedTask,
            AfterStatus = _ =>
                boundary == "failed-shutdown"
                    ? Task.FromException(new HttpRequestException(PreparationSentinel))
                    : Task.CompletedTask,
            ConfigurationUnavailable =
                boundary is "configuration-unavailable" or "failed-shutdown" or "uncertain-stop",
            Configuration = pendingIncrease
                ? new Dictionary<string, string>
                {
                    ["producer.override.max.request.size"] = "10000000",
                    ["producer.override.buffer.memory"] = "33554432",
                }
                : null!,
        };
        var worker = A.Fake<ICdcWorkerInspectionTransport>();
        A.CallTo(() => worker.InspectAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .ReturnsLazily(() =>
            {
                trace.Add("worker");
                return new CdcTransportResult<CdcWorkerInspection>.Observed(
                    new(
                        "worker-process",
                        request.WorkerMetricsEndpoint,
                        new Dictionary<string, string>
                        {
                            ["bootstrap.servers"] = request.ConnectorPolicy.KafkaBootstrapServers,
                            ["group.id"] = request.WorkerPolicy.WorkerKey.Value,
                            ["offset.storage.topic"] = request.WorkerPolicy.OffsetStorageTopic.Value,
                            ["connector.client.config.override.policy"] = "All",
                        },
                        request.WorkerPolicy.QualifiedImageDigest,
                        request.WorkerPolicy.HeapBytes,
                        "worker:8083"
                    )
                );
            });
        var realLoader = new ApiSchemaFileLoader(
            new ApiSchemaInputNormalizer(NullLogger<ApiSchemaInputNormalizer>.Instance),
            NullLogger<ApiSchemaFileLoader>.Instance
        );
        var loader = A.Fake<IApiSchemaFileLoader>();
        A.CallTo(() => loader.Load(A<string>._, A<IReadOnlyList<string>>._))
            .ReturnsLazily(
                (string core, IReadOnlyList<string> extensions) =>
                {
                    trace.Add("schema-load");
                    if (boundary == "schema-load")
                    {
                        throw new IOException(PreparationSentinel);
                    }
                    if (boundary == "schema-result")
                    {
                        return new ApiSchemaFileLoadResult.FileReadErrorResult(
                            PreparationSentinel,
                            PreparationSentinel
                        );
                    }
                    var loaded = realLoader.Load(core, extensions);
                    return loaded;
                }
            );
        if (boundary == "ddl-inventory")
        {
            // Corrupt only a temporary synthetic copy. Loading/hashing still succeeds; relational
            // model derivation rejects the unsupported scalar type while constructing emitted inventory.
            var schema = JsonNode.Parse(await File.ReadAllTextAsync(_settings["Cdc:Schemas:0"]!))!;
            schema["projectSchema"]!["resourceSchemas"]!["widgets"]!["jsonSchemaForInsert"]!["properties"]![
                "widgetId"
            ]!["type"] = PreparationSentinel;
            string path = Path.Combine(_root, "invalid-schema.txt");
            await File.WriteAllTextAsync(path, schema.ToJsonString());
            _settings["Cdc:Schemas:0"] = path;
            var normalized = realLoader
                .Load(path, [])
                .Should()
                .BeOfType<ApiSchemaFileLoadResult.SuccessResult>()
                .Subject;
            var effective = SchemaBuilder().Build(normalized.NormalizedNodes);
            Action emit = () =>
                DdlPipelineHelpers.BuildDdlEmissionForDialect(
                    effective,
                    provider == CoreProvider.Postgresql ? SqlDialect.Pgsql : SqlDialect.Mssql
                );
            emit.Should().Throw<Exception>();
        }
        if (boundary == "membership")
        {
            _settings["DataManagement:DocumentCache:Targets:0:DataStoreId"] = "99";
        }
        // Unreachable CMS and a failed schema path must not be consulted by explicit shutdown.
        _settings["ConfigurationServiceSettings:BaseUrl"] = "http://127.0.0.1:1";
        _settings["Cdc:Timing:PollMilliseconds"] = "1";
        var runner = new CdcCommandRunner(loader, SchemaBuilder())
        {
            CreateConnectClient = () => new HttpClient(http, disposeHandler: false),
            CreateWorker = _ => worker,
            CreateProjectionRuntime = (_, _, _, _) =>
            {
                trace.Add("runtime-" + boundary);
                if (boundary == "cms")
                {
                    throw new HttpRequestException(PreparationSentinel);
                }
                if (boundary == "runtime-schema")
                {
                    throw new InvalidOperationException(PreparationSentinel);
                }
                return Task.FromResult<CdcTransportResult<ICdcProjectionRuntime>>(
                    new CdcTransportResult<ICdcProjectionRuntime>.Unavailable(
                        new(CdcDeploymentComponent.Projection, CdcDeploymentFailure.Unavailable)
                    )
                );
            },
        };
        string settingsPath = Path.Combine(_root, "settings.txt");
        await File.WriteAllTextAsync(
            settingsPath,
            JsonSerializer.Serialize(_settings.AsEnumerable().ToDictionary(p => p.Key, p => p.Value))
        );
        using var output = new StringWriter();
        var result = await runner.RunAsync(
            new(operation, settingsPath, _root, 2, 0, false, acknowledgementPath, true),
            output,
            default
        );
        var after = await bindings.ExactMatchBindingAsync(request.Binding);
        after
            .State.Should()
            .BeEquivalentTo(original.State!, options => options.Excluding(value => value.ObservedAt));
        JsonSerializer
            .Serialize(result, CdcCommandHost.JsonOptions)
            .Should()
            .NotContain(PreparationSentinel)
            .And.NotContain("secret-database")
            .And.NotContain("secret-sentinel");
        output.ToString().Should().NotContain(PreparationSentinel);
        if (operation == CdcCommandOperation.Stop)
        {
            result.Succeeded.Should().BeTrue();
            result
                .Data.Should()
                .BeOfType<CdcManagedLifecycleResult>()
                .Which.TargetShutdownVerified.Should()
                .BeTrue();
            trace
                .Should()
                .NotContain(t =>
                    t.StartsWith("schema", StringComparison.Ordinal)
                    || t.StartsWith("runtime", StringComparison.Ordinal)
                );
            trace.Should().Contain("worker").And.Contain("stop").And.Contain("status");
            await using (
                var shutdownSession = await new LocalCdcWorkflowJournalStore(_root).AcquireAsync(
                    TimeSpan.FromSeconds(1),
                    TimeSpan.FromMilliseconds(1),
                    default
                )
            )
            {
                await CdcWorkerStartup.RequireManagedShutdownAsync(shutdownSession, request, default);
            }
        }
        else
        {
            result.Succeeded.Should().BeFalse();
            var target = operation switch
            {
                CdcCommandOperation.Start or CdcCommandOperation.Restart or CdcCommandOperation.Resume =>
                    result.Data.Should().BeOfType<CdcManagedLifecycleResult>().Subject.Observation,
                CdcCommandOperation.IncreaseRecordSize => result
                    .Data.Should()
                    .BeOfType<CdcRecordSizeIncreaseResult>()
                    .Subject.Observation,
                _ => result
                    .Data.Should()
                    .BeOfType<CdcControllerStatusResult>()
                    .Subject.Targets.Should()
                    .ContainSingle()
                    .Subject,
            };
            target.Should().NotBeNull();
            // Terminal size retries return immediately after containment. Other paths still reject
            // this fixture's incomplete establishment provenance before projection preparation.
            if (operation != CdcCommandOperation.IncreaseRecordSize || !terminal)
            {
                target.Diagnostics.Should().Contain(d => d.Component == CdcDeploymentComponent.WorkflowState);
            }
            target.Status.Readiness.Should().Be(CdcReadiness.NotReady);
            target.Status.SourceHistory.IncidentLatched.Should().Be(terminal);
            if (terminal)
            {
                target
                    .Containment.Should()
                    .Be(
                        boundary == "failed-shutdown"
                            ? CdcConnectorContainmentState.Failed
                            : CdcConnectorContainmentState.Stopped
                    );
                target.IncidentPersistence.Should().Be(CdcIncidentPersistenceState.Persisted);
                target.Status.SourceHistory.Continuity.Should().Be(CdcSourceHistoryContinuity.Lost);
                trace[0].Should().Be("stop");
                trace[1].Should().Be("status");
                if (boundary == "failed-shutdown")
                {
                    result
                        .Diagnostics.Should()
                        .Contain(d =>
                            d.Component == CdcDeploymentComponent.Connect
                            && d.Failure == CdcDeploymentFailure.Unavailable
                        );
                }
                else if (boundary == "uncertain-stop")
                {
                    // The REST adapter reconciles the lost stop response before containment's
                    // independent read-back, so no unresolved transport failure remains.
                    trace.Count(t => t == "status").Should().Be(2);
                    result
                        .Diagnostics.Should()
                        .ContainSingle()
                        .Which.Failure.Should()
                        .Be(CdcDeploymentFailure.ValidationFailed);
                }
                trace.Count(t => t == "stop").Should().Be(operation == CdcCommandOperation.Watch ? 2 : 1);
            }
            else
            {
                target.Containment.Should().Be(CdcConnectorContainmentState.NotRequired);
                target.Status.SourceHistory.Continuity.Should().NotBe(CdcSourceHistoryContinuity.Lost);
                trace.Should().NotContain("stop");
            }
            trace.Should().NotContain(t => t.StartsWith("runtime", StringComparison.Ordinal));
            if (operation == CdcCommandOperation.Watch)
            {
                output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().HaveCount(2);
            }
        }
        trace.Should().NotContain("unexpected-http");
        await using var finalSession = await new LocalCdcWorkflowJournalStore(_root).AcquireAsync(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromMilliseconds(1),
            default
        );
        var finalJournal = await finalSession.ReadAsync(request.TargetIdentity, default);
        finalJournal.Operations.Should().NotContain(o => o.Effect == CdcWorkflowEffect.ResumeConnector);
        var increases = finalJournal
            .Operations.Where(o => o.Effect == CdcWorkflowEffect.IncreaseRecordSize)
            .ToArray();
        increases.Should().HaveCount(pendingIncrease ? 1 : 0);
        if (pendingIncrease)
        {
            increases[0].Completions.Should().BeEmpty();
            increases[0].RecordSizeIncrease.Single().Acknowledgements.Should().HaveCount(terminal ? 1 : 2);
            if (terminal)
            {
                trace.Should().NotContain("configuration");
            }
            else
            {
                trace[0].Should().Be("configuration");
            }
        }
    }

    private static async Task RetainBindingAsync(
        ICdcBindingLifecycleService bindings,
        CdcDeploymentRequest request,
        bool terminal,
        TimeProvider clock = null!
    )
    {
        (await bindings.CreateBindingIfAbsentAsync(request.Binding))
            .Status.Should()
            .Be(CdcControlPlaneOperationStatus.Succeeded);
        if (terminal)
        {
            (
                await bindings.LatchSourceHistoryLossAsync(
                    new(
                        CdcJsonContract.CurrentContractVersion,
                        CdcIncidentType.SourceHistoryContinuityLost,
                        (clock ?? TimeProvider.System).GetUtcNow(),
                        request.Binding.ToCompleteBindingIdentity(),
                        CdcIncidentFailureCategory.ConnectOffsetMissing,
                        new(
                            request.Binding.ConnectorName,
                            null,
                            null,
                            null,
                            null,
                            null,
                            null,
                            null,
                            null,
                            null,
                            null,
                            null,
                            [CdcIncidentUnavailableFact.ConnectOffset]
                        )
                    )
                )
            )
                .Status.Should()
                .Be(CdcControlPlaneOperationStatus.Succeeded);
        }
    }

    private static IEnumerable<TestCaseData> JournalFailures()
    {
        foreach (var operation in new[] { CdcCommandOperation.Status, CdcCommandOperation.Watch })
        {
            foreach (
                string failure in new[]
                {
                    "missing",
                    "unreadable",
                    "corrupt",
                    "source-missing",
                    "source-incomplete",
                }
            )
            {
                foreach (
                    string binding in new[]
                    {
                        "terminal",
                        "no-incident",
                        "missing",
                        "topic-mismatch",
                        "partition-mismatch",
                        "target-mismatch",
                        "provider-mismatch",
                    }
                )
                {
                    yield return new TestCaseData(operation, failure, binding);
                }
            }
        }
        foreach (
            var operation in new[]
            {
                CdcCommandOperation.Enable,
                CdcCommandOperation.Validate,
                CdcCommandOperation.Start,
                CdcCommandOperation.Restart,
                CdcCommandOperation.Resume,
                CdcCommandOperation.StartWorker,
            }
        )
        {
            yield return new TestCaseData(operation, "missing", "terminal");
            yield return new TestCaseData(operation, "corrupt", "terminal");
        }
    }

    [TestCaseSource(nameof(JournalFailures))]
    public async Task It_contains_retained_incidents_through_the_request_builder_despite_journal_failure(
        CdcCommandOperation operation,
        string failure,
        string binding
    )
    {
        var request = await RequestAsync();
        var services = new ServiceCollection();
        services.AddDmsCdcControlPlane();
        services.Configure<CdcBindingStateStoreOptions>(options => options.RootPath = _root);
        await using var scope = services.BuildServiceProvider();
        var bindings = scope.GetRequiredService<ICdcBindingLifecycleService>();
        if (binding != "missing")
        {
            await RetainBindingAsync(bindings, request, binding != "no-incident");
        }
        var original = await bindings.ReadBindingAsync(request.Binding.ToBindingIdentity());
        string journalPath = Directory
            .GetFiles(Path.Combine(_root, "workflows"), "*.json", SearchOption.AllDirectories)
            .Single();
        string journal = await File.ReadAllTextAsync(journalPath);
        switch (failure)
        {
            case "missing":
                File.Delete(journalPath);
                break;
            case "unreadable":
                // A directory in place of the journal deterministically denies file reads on all hosts.
                File.Delete(journalPath);
                Directory.CreateDirectory(journalPath);
                break;
            case "corrupt":
                await File.WriteAllTextAsync(journalPath, "{\"private\":\"" + PreparationSentinel);
                break;
            default:
                var document = JsonNode.Parse(journal)!;
                var operations = document["operations"]!.AsArray();
                var source = operations.Single(o => o!["effect"]!.GetValue<string>() == "AssociateSource")!;
                if (failure == "source-missing")
                {
                    operations.Remove(source);
                }
                else
                {
                    source["completions"] = new JsonArray();
                }
                await File.WriteAllTextAsync(journalPath, document.ToJsonString());
                break;
        }
        switch (binding)
        {
            case "topic-mismatch":
                _settings["Cdc:TopicPrefix"] = "other";
                break;
            case "partition-mismatch":
                _settings["Cdc:PartitionCount"] = "2";
                break;
            case "target-mismatch":
                _settings["Cdc:DataStoreId"] = "99";
                break;
            case "provider-mismatch":
                _settings["Cdc:Provider"] = provider == CoreProvider.Postgresql ? "mssql" : "postgresql";
                _settings["AppSettings:Datastore"] = _settings["Cdc:Provider"];
                _settings["Cdc:SetupConnectionString"] =
                    provider == CoreProvider.Postgresql
                        ? "Server=localhost;Database=secret-database;User ID=setup;Password=secret-sentinel"
                        : "Host=localhost;Database=secret-database;Username=setup;Password=secret-sentinel";
                break;
        }
        var survivingFiles = Directory
            .GetFiles(_root, "*", SearchOption.AllDirectories)
            .Where(path => !path.EndsWith("controller.lock", StringComparison.Ordinal))
            .ToDictionary(path => path, File.ReadAllText);
        List<string> trace = [];
        using var http = new ContainmentHandler(request.Binding.ConnectorName, trace);
        var runtime = A.Fake<ICdcProjectionRuntime>();
        var runner = new CdcCommandRunner(
            new ApiSchemaFileLoader(
                new ApiSchemaInputNormalizer(NullLogger<ApiSchemaInputNormalizer>.Instance),
                NullLogger<ApiSchemaFileLoader>.Instance
            ),
            SchemaBuilder()
        )
        {
            CreateConnectClient = () => new HttpClient(http, disposeHandler: false),
            CreateWorker = _ => A.Fake<ICdcWorkerInspectionTransport>(),
            CreateProjectionRuntime = (_, _, _, _) =>
            {
                trace.Add("runtime");
                return Task.FromResult<CdcTransportResult<ICdcProjectionRuntime>>(
                    new CdcTransportResult<ICdcProjectionRuntime>.Observed(runtime)
                );
            },
        };
        _settings["Cdc:Timing:PollMilliseconds"] = "1";
        string settingsPath = Path.Combine(_root, "settings.txt");
        await File.WriteAllTextAsync(
            settingsPath,
            JsonSerializer.Serialize(_settings.AsEnumerable().ToDictionary(p => p.Key, p => p.Value))
        );
        using var output = new StringWriter();
        var result = await runner.RunAsync(
            new(operation, settingsPath, _root, 2, 0, false, "", false),
            output,
            default
        );
        result.Succeeded.Should().BeFalse();
        bool observation = operation is CdcCommandOperation.Status or CdcCommandOperation.Watch;
        bool matching = binding is "terminal" or "no-incident";
        if (observation && matching)
        {
            var status = result.Data.Should().BeOfType<CdcControllerStatusResult>().Subject;
            var target = status.Targets.Should().ContainSingle().Subject;
            target.Diagnostics.Should().Contain(d => d.Component == CdcDeploymentComponent.WorkflowState);
            target.Status.Readiness.Should().Be(CdcReadiness.NotReady);
            target.Status.SourceHistory.IncidentLatched.Should().Be(binding == "terminal");
            if (binding == "terminal")
            {
                target.Containment.Should().Be(CdcConnectorContainmentState.Stopped);
                target.Status.SourceHistory.Continuity.Should().Be(CdcSourceHistoryContinuity.Lost);
                trace.Take(2).Should().Equal("stop", "status");
                trace.Count(t => t == "stop").Should().Be(operation == CdcCommandOperation.Watch ? 2 : 1);
                trace.Count(t => t == "status").Should().Be(2 * trace.Count(t => t == "stop"));
            }
            else
            {
                target.Containment.Should().Be(CdcConnectorContainmentState.NotRequired);
                target.Status.SourceHistory.Continuity.Should().NotBe(CdcSourceHistoryContinuity.Lost);
                trace.Should().NotContain("stop");
            }
            trace.Should().NotContain("runtime");
            if (operation == CdcCommandOperation.Watch)
            {
                var passes = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
                passes.Should().HaveCount(2);
                foreach (string pass in passes)
                {
                    var passStatus = JsonSerializer.Deserialize<CdcControllerStatusResult>(
                        pass,
                        CdcCommandHost.JsonOptions
                    )!;
                    passStatus.Targets.Single().Status.Readiness.Should().Be(CdcReadiness.NotReady);
                    passStatus.Targets.Single().Containment.Should().Be(target.Containment);
                }
            }
        }
        else
        {
            trace.Should().BeEmpty();
            result
                .Diagnostics.Should()
                .Contain(d =>
                    d.Component
                    == (matching ? CdcDeploymentComponent.WorkflowState : CdcDeploymentComponent.Request)
                );
        }
        trace.Should().NotContain("unexpected-http");
        JsonSerializer
            .Serialize(result, CdcCommandHost.JsonOptions)
            .Should()
            .NotContain(PreparationSentinel)
            .And.NotContain("secret-database")
            .And.NotContain("secret-sentinel");
        output.ToString().Should().NotContain(PreparationSentinel).And.NotContain("secret-sentinel");
        var after = await bindings.ReadBindingAsync(request.Binding.ToBindingIdentity());
        after
            .State.Should()
            .BeEquivalentTo(original.State!, options => options.Excluding(value => value.ObservedAt));
        foreach (var file in survivingFiles)
        {
            (await File.ReadAllTextAsync(file.Key)).Should().Be(file.Value);
        }
        Directory
            .GetFiles(_root, "*", SearchOption.AllDirectories)
            .Where(path =>
                path != settingsPath && !path.EndsWith("controller.lock", StringComparison.Ordinal)
            )
            .Should()
            .BeEquivalentTo(survivingFiles.Keys);
        File.Exists(journalPath).Should().Be(failure is not ("missing" or "unreadable"));
        Directory.Exists(journalPath).Should().Be(failure == "unreadable");
    }

    [TestCase(CdcCommandOperation.Status, false)]
    [TestCase(CdcCommandOperation.Watch, false)]
    [TestCase(CdcCommandOperation.Status, true)]
    [TestCase(CdcCommandOperation.Watch, true)]
    public async Task It_returns_terminal_containment_after_the_command_deadline_but_honors_caller_cancellation(
        CdcCommandOperation operation,
        bool cancelCaller
    )
    {
        _settings["Cdc:Timing:CallMilliseconds"] = "600";
        _settings["Cdc:Timing:WaitMilliseconds"] = "1000";
        _settings["Cdc:Timing:PollMilliseconds"] = "1";
        var request = await RequestAsync();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var services = new ServiceCollection().AddSingleton<TimeProvider>(clock);
        services.AddDmsCdcControlPlane();
        services.Configure<CdcBindingStateStoreOptions>(options => options.RootPath = _root);
        await using var scope = services.BuildServiceProvider();
        var bindings = scope.GetRequiredService<ICdcBindingLifecycleService>();
        await RetainBindingAsync(bindings, request, true, clock);
        List<string> trace = [];
        using var caller = new CancellationTokenSource();
        CancellationToken commandToken = default;
        var stopStarted = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new ContainmentHandler(request.Binding.ConnectorName, trace)
        {
            AfterStop = ct =>
            {
                var pending = releaseStop.Task.WaitAsync(ct);
                stopStarted.SetResult(ct);
                return pending;
            },
        };
        using var transportClient = new HttpClient(http, disposeHandler: false);
        var runner = new CdcCommandRunner(A.Fake<IApiSchemaFileLoader>(), SchemaBuilder())
        {
            Clock = clock,
            CreateRequest = (_, _, _, _, _, ct, _, _) =>
            {
                commandToken = ct;
                clock.Advance(TimeSpan.FromMilliseconds(700));
                return Task.FromResult(request);
            },
            CreateConnectClient = () => new HttpClient(http, disposeHandler: false),
            ConfigureStatus = _ =>
                new(
                    new LocalCdcWorkflowJournalStore(_root),
                    bindings,
                    new CdcConnectRestAdapter(transportClient, clock),
                    _ =>
                        throw new InvalidOperationException(
                            "Expired observation must not start ordinary validation."
                        ),
                    clock
                ),
            CreateProjectionRuntime = (_, _, _, ct) =>
            {
                trace.Add("runtime");
                ct.ThrowIfCancellationRequested();
                throw new IOException(PreparationSentinel);
            },
        };
        string settingsPath = Path.Combine(_root, "deadline-settings.txt");
        await File.WriteAllTextAsync(
            settingsPath,
            JsonSerializer.Serialize(_settings.AsEnumerable().ToDictionary(p => p.Key, p => p.Value))
        );
        using var output = new StringWriter();
        // Guard a missing stop or stalled pass without adding a deadline to containment.
        var hangGuard = TimeSpan.FromSeconds(30);
        var command = runner.RunAsync(
            new(operation, settingsPath, _root, 3, 0, false, "", false),
            output,
            caller.Token
        );
        try
        {
            (await Task.WhenAny(stopStarted.Task, command).WaitAsync(hangGuard))
                .Should()
                .BeSameAs(stopStarted.Task);
            var stopToken = await stopStarted.Task;
            command.IsCompleted.Should().BeFalse();
            commandToken.IsCancellationRequested.Should().BeFalse();
            stopToken.IsCancellationRequested.Should().BeFalse();
            if (cancelCaller)
            {
                await caller.CancelAsync();
                stopToken.IsCancellationRequested.Should().BeTrue();
                var cancelled = await FluentActions
                    .Awaiting(() => command.WaitAsync(hangGuard))
                    .Should()
                    .ThrowAsync<OperationCanceledException>();
                cancelled.Which.CancellationToken.Should().Be(caller.Token);
                trace.Should().NotContain("status");
            }
            else
            {
                // The command has 300 ms left. The accepted stop has its own 600 ms budget.
                var tick = TimeSpan.FromTicks(1);
                clock.Advance(TimeSpan.FromMilliseconds(300) - tick);
                commandToken.IsCancellationRequested.Should().BeFalse();
                clock.Advance(tick);
                commandToken.IsCancellationRequested.Should().BeTrue();
                clock.Advance(TimeSpan.FromMilliseconds(300) - tick);
                stopToken.IsCancellationRequested.Should().BeFalse();
                command.IsCompleted.Should().BeFalse();
                clock.Advance(tick);
                stopToken.IsCancellationRequested.Should().BeTrue();
                AssertContainment(await command.WaitAsync(hangGuard));
                caller.IsCancellationRequested.Should().BeFalse();
            }
            trace.Count(stage => stage == "stop").Should().Be(1);
        }
        finally
        {
            releaseStop.TrySetResult();
            if (!command.IsCompleted)
            {
                await caller.CancelAsync();
                try
                {
                    await command.WaitAsync(hangGuard);
                }
                catch (OperationCanceledException)
                {
                    // Join a cancelled command before disposing its transport.
                }
            }
        }
        // The completed pass releases its controller lock, including when it outlives the command.
        await using var session = await new LocalCdcWorkflowJournalStore(_root).AcquireAsync(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromMilliseconds(1),
            default
        );

        void AssertContainment(CdcCommandResult result)
        {
            result.Succeeded.Should().BeFalse();
            var status = result.Data.Should().BeOfType<CdcControllerStatusResult>().Subject.Targets.Single();
            status.Status.SourceHistory.Continuity.Should().Be(CdcSourceHistoryContinuity.Lost);
            status.Status.Readiness.Should().Be(CdcReadiness.NotReady);
            status.IncidentPersistence.Should().Be(CdcIncidentPersistenceState.Persisted);
            status.Containment.Should().Be(CdcConnectorContainmentState.Stopped);
            trace.Should().NotContain("runtime");
            trace.IndexOf("status").Should().BeGreaterThan(trace.IndexOf("stop"));
            result
                .Diagnostics.Should()
                .Contain(d =>
                    d.Component == CdcDeploymentComponent.Connect && d.Failure == CdcDeploymentFailure.Timeout
                );
            JsonSerializer
                .Serialize(result, CdcCommandHost.JsonOptions)
                .Should()
                .NotContain(PreparationSentinel);
            if (operation == CdcCommandOperation.Watch)
            {
                output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().HaveCount(1);
            }
        }
    }

    private static EffectiveSchemaSetBuilder SchemaBuilder() =>
        new(
            new EffectiveSchemaHashProvider(NullLogger<EffectiveSchemaHashProvider>.Instance),
            new ResourceKeySeedProvider(NullLogger<ResourceKeySeedProvider>.Instance)
        );

    private sealed class ContainmentHandler(string connector, List<string> trace) : HttpMessageHandler
    {
        private bool _stopped;
        internal IReadOnlyDictionary<string, string> Configuration { get; init; } = null!;
        internal bool ConfigurationUnavailable { get; init; }
        internal Func<CancellationToken, Task> AfterStop { get; init; } = _ => Task.CompletedTask;
        internal Func<CancellationToken, Task> AfterStatus { get; init; } = _ => Task.CompletedTask;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Put && path == $"/connectors/{connector}/stop")
            {
                _stopped = true;
                trace.Add("stop");
                await AfterStop(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Get && path == $"/connectors/{connector}/status")
            {
                trace.Add("status");
                await AfterStatus(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(
                            new
                            {
                                name = connector,
                                connector = new
                                {
                                    state = _stopped ? "STOPPED" : "RUNNING",
                                    worker_id = "worker:8083",
                                },
                                tasks = Array.Empty<object>(),
                            }
                        )
                    ),
                };
            }
            if (
                request.Method == HttpMethod.Get
                && path == $"/connectors/{connector}/config"
                && Configuration is not null
            )
            {
                trace.Add("configuration");
                if (ConfigurationUnavailable)
                {
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(Configuration)),
                };
            }
            trace.Add("unexpected-http");
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        }
    }
}

[TestFixture(Ddl.CdcProvider.Postgresql)]
[TestFixture(Ddl.CdcProvider.SqlServer)]
[Platform(Exclude = "Win", Reason = "Local CDC state requires Unix owner-only permissions.")]
internal partial class Given_Cdc_command_managed_start(Ddl.CdcProvider provider)
    : CdcReadinessTestBase(provider)
{
    private string _settingsPath = null!;
    private bool _stopped;
    private ICdcWorkerStartupTransport _infrastructure = null!;
    private ICdcBindingLifecycleService _bindings = null!;
    private ICdcKafkaArtifactCleanupAdapter _cleanupKafka = null!;
    private ICdcProviderArtifactCleanupAdapter _cleanupProvider = null!;
    private bool _cleanupOnline;

    [SetUp]
    public async Task SetupCommand()
    {
        _cleanupKafka = null!;
        _cleanupProvider = null!;
        ShortTiming(1000);
        _infrastructure = A.Fake<ICdcWorkerStartupTransport>();
        A.CallTo(() => _infrastructure.StartBrokerAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .Invokes(() => Trace("broker-start"));
        A.CallTo(() => _infrastructure.StartWorkerAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .Invokes(() => Trace("worker-start"));
        _bindings = _services.GetRequiredService<ICdcBindingLifecycleService>();
        _stopped = false;
        A.CallTo(() => _connect.StopAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .ReturnsLazily(() =>
            {
                Trace("stop");
                _stopped = true;
                return Observed(new CdcTransportAcknowledgement());
            });
        A.CallTo(() => _connect.ResumeAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .ReturnsLazily(() =>
            {
                Trace("resume");
                _stopped = false;
                return Observed(new CdcTransportAcknowledgement());
            });
        A.CallTo(() => _connect.ReadStatusAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .ReturnsLazily(() =>
            {
                Trace("status");
                var live = Status();
                return Observed(
                    _stopped
                        ? new CdcConnectStatus(
                            live.Runtime with
                            {
                                ConnectorState = CdcConnectorRuntimeState.Stopped,
                                SoleTaskState = CdcConnectorRuntimeState.Stopped,
                                TaskCount = 0,
                                RunningTaskCount = 0,
                            },
                            live.WorkerId,
                            []
                        )
                        : live
                );
            });
        _settingsPath = Path.Combine(_root, "command-settings.json");
        await File.WriteAllTextAsync(
            _settingsPath,
            JsonSerializer.Serialize(
                new Dictionary<string, string>
                {
                    ["AppSettings:Datastore"] =
                        Provider == Ddl.CdcProvider.Postgresql ? "postgresql" : "mssql",
                    ["Cdc:Provider"] = Provider == Ddl.CdcProvider.Postgresql ? "postgresql" : "sqlserver",
                    ["Cdc:DeploymentKey"] = Target.DeploymentKey,
                    ["Cdc:InstanceKey"] = Target.InstanceKey,
                    ["Cdc:DataStoreId"] = Target.DataStoreId,
                    ["Cdc:Generation"] = Target.Generation.ToString(),
                    ["Cdc:LagThresholdMilliseconds"] = "1000",
                    ["Cdc:Compose:Project"] = "test",
                    ["Cdc:Compose:File"] = "/unused-compose",
                    ["Cdc:Compose:EnvironmentFile"] = "/unused-env",
                    ["Cdc:Compose:BrokerSizeOverrideFile"] = "/unused-size",
                    ["Cdc:DurabilityProfile"] = "LocalSingleBroker",
                    ["Cdc:AuthorizationProfile"] = "AuthorizationDisabledLocal",
                    ["Cdc:KafkaAdminBootstrapServers"] = "127.0.0.1:1",
                    ["Cdc:SetupConnectionString"] =
                        Provider == Ddl.CdcProvider.Postgresql ? "Host=localhost" : "Server=localhost",
                }
            )
        );
        (await CommandAsync(CdcCommandOperation.Stop)).Succeeded.Should().BeTrue();
        await using (
            var shutdownSession = await new LocalCdcWorkflowJournalStore(_root).AcquireAsync(
                TimeSpan.FromSeconds(1),
                TimeSpan.FromMilliseconds(1),
                default
            )
        )
        {
            await CdcWorkerStartup.RequireManagedShutdownAsync(shutdownSession, _request, default);
        }
        _trace.Clear();
        _disposals = 0;
        Fake.ClearRecordedCalls(_runtime);
        Fake.ClearRecordedCalls(_connect);
    }

    private CdcCommandRunner CreateCommandRunner(
        TimeProvider? clock = null,
        CdcCommandRunner.KafkaClientFactory? createKafka = null
    )
    {
        // Only the command clock advances when the wrapper tests deadline propagation.
        TimeProvider retirementClock = clock is null
            ? TimeProvider.System
            : new FakeTimeProvider(clock.GetUtcNow());
        return new CdcCommandRunner(
            A.Fake<IApiSchemaFileLoader>(),
            new(A.Fake<IEffectiveSchemaHashProvider>(), A.Fake<IResourceKeySeedProvider>())
        )
        {
            Clock = clock ?? TimeProvider.System,
            CreateKafka = createKafka ?? CdcKafkaAdminAdapter.Create,
            CreateRequest = (_, _, _, _, _, _, _, _) => Task.FromResult(_request),
            CreateProjectionRuntime = (_, _, _, _) =>
            {
                Trace("initialize");
                return Task.FromResult(Observed(_runtime));
            },
            CreateStartupTransport = _ => _infrastructure,
            ConfigureKafkaProvisioning = _ =>
                new(_root, _kafka, _runtime, new CdcKafkaProducerInspection(_connect, _worker)),
            ConfigureValidation = _ =>
                new(_root, _provider, _templates, _kafka, _connect, _worker, _metrics, _positions),
            ConfigureStatus = _ =>
                new(_root, _provider, _templates, _kafka, _connect, _worker, _metrics, [_positions]),
            ConfigureRetirement = original =>
                _cleanupKafka is null
                    ? original
                    : new CdcBindingRetirement(
                        _store,
                        _bindings,
                        _connect,
                        _cleanupKafka,
                        _cleanupProvider,
                        retirementClock
                    )
                    {
                        WorkerStartup = original.WorkerStartup,
                    },
            ConfigureManagedLifecycle = _ =>
                new(_root, _provider, _templates, _kafka, _connect, _worker, _metrics, [_positions]),
        };
    }

    private Task<CdcCommandResult> CommandAsync(
        CdcCommandOperation operation = CdcCommandOperation.Start,
        CancellationToken token = default,
        string settingsPath = "",
        string snippetId = ""
    )
    {
        var runner = CreateCommandRunner();
        if (snippetId.Length > 0)
        {
            return CdcRunbookSnippets.InvokeAsync(
                snippetId,
                runner,
                _settingsPath,
                _root,
                Target.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture)
            );
        }
        return runner.RunAsync(
            new(
                operation,
                string.IsNullOrEmpty(settingsPath) ? _settingsPath : settingsPath,
                _root,
                1,
                Target.Generation,
                operation == CdcCommandOperation.Retire,
                "",
                false
            ),
            TextWriter.Null,
            token
        );
    }

    private async Task PrepareEarlyCleanupAsync(bool reserved)
    {
        string settings = await File.ReadAllTextAsync(_settingsPath);
        Directory.Delete(_root, true);
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(
                _root,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
        }
        await File.WriteAllTextAsync(_settingsPath, settings);
        var provisioner = A.Fake<ICdcManagedDatabaseProvisioner>();
        A.CallTo(() => provisioner.CreateDatabase()).Returns(true);
        A.CallTo(() => provisioner.ReadSourceFingerprintAsync(A<CancellationToken>._))
            .Returns(_request.Binding.PhysicalSourceFingerprint);
        var receipt = await new CdcManagedDatabaseProvisioning(_store).ProvisionAsync(
            Target,
            provisioner,
            purpose: CdcWorkflowPurpose.InitialCdcProvisioning
        );
        if (reserved)
        {
            await using var session = await _store.AcquireAsync(
                TimeSpan.FromSeconds(1),
                TimeSpan.FromMilliseconds(1),
                default
            );
            await session.RecordIntentAsync(
                Target,
                receipt.WorkflowId,
                Guid.NewGuid(),
                CdcWorkflowEffect.ReserveBinding,
                [],
                default
            );
            (await _bindings.CreateBindingIfAbsentAsync(_request.Binding))
                .Status.Should()
                .Be(CdcControlPlaneOperationStatus.Succeeded);
            await session.RecordIntentAsync(
                Target,
                receipt.WorkflowId,
                Guid.NewGuid(),
                CdcWorkflowEffect.CreateProvider,
                [],
                default
            );
        }
        _cleanupOnline = false;
        A.CallTo(() => _infrastructure.StartWorkerAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .Invokes(() =>
            {
                Trace("worker-start");
                _cleanupOnline = true;
            });
        A.CallTo(() => _connect.ReadConfigurationAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .ReturnsLazily(() =>
            {
                Trace("cleanup-config");
                return _cleanupOnline
                    ? new CdcTransportResult<IReadOnlyDictionary<string, string>>.Absent()
                    : new CdcTransportResult<IReadOnlyDictionary<string, string>>.Unavailable(
                        new(CdcDeploymentComponent.Connect, CdcDeploymentFailure.Unavailable)
                    );
            });
        A.CallTo(() => _connect.ReadOffsetEvidenceAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .Returns(new CdcTransportResult<CdcConnectOffsetEvidence>.Absent());
        _cleanupKafka = A.Fake<ICdcKafkaArtifactCleanupAdapter>(o => o.Strict());
        _cleanupProvider = A.Fake<ICdcProviderArtifactCleanupAdapter>(o => o.Strict());
        A.CallTo(() =>
                _cleanupKafka.InspectRetirementOffsetsAsync(
                    A<CdcArtifactCleanupScope>._,
                    A<CancellationToken>._
                )
            )
            .ReturnsLazily(() =>
            {
                Trace("cleanup-offsets");
                _cleanupOnline.Should().BeTrue();
                return Observed(CdcRetirementOffsetState.Absent);
            });
        foreach (var adapter in new ICdcArtifactCleanupAdapter[] { _cleanupKafka, _cleanupProvider })
        {
            A.CallTo(() =>
                    adapter.DeleteAsync(
                        A<CdcArtifactCleanupScope>._,
                        A<CdcGovernedArtifactKind>._,
                        A<CancellationToken>._
                    )
                )
                .ReturnsLazily(
                    (CdcArtifactCleanupScope scope, CdcGovernedArtifactKind kind, CancellationToken _) =>
                    {
                        Trace("cleanup-" + kind);
                        _cleanupOnline.Should().BeTrue();
                        scope.RequireAbsence.Should().Be(!reserved);
                        return Observed(
                            new CdcGovernedArtifact(
                                kind,
                                scope.Inventory.Single(a => a.Kind == kind).Name,
                                CdcCleanupState.NotFound,
                                "Verified"
                            )
                        );
                    }
                );
        }
        A.CallTo(() =>
                _cleanupProvider.DeleteOwnedSqlServerJobsAsync(
                    A<CdcArtifactCleanupScope>._,
                    A<LocalCdcWorkflowJournalStore.Session>._,
                    A<CancellationToken>._
                )
            )
            .ReturnsLazily(() =>
            {
                Trace("cleanup-jobs");
                _cleanupOnline.Should().BeTrue();
                return Observed(new CdcTransportAcknowledgement());
            });
        _trace.Clear();
    }

    [TestCase(false, "broker-start")]
    [TestCase(false, "cleanup-offsets")]
    [TestCase(true, "worker-start")]
    public async Task It_CdcBindingRetirement_retries_interrupted_cleanup_from_Retiring(
        bool reserved,
        string boundary
    )
    {
        await PrepareEarlyCleanupAsync(reserved);
        bool failed = false;
        _onCall = call =>
        {
            if (!failed && call == boundary)
            {
                failed = true;
                throw new IOException("interrupted");
            }
        };
        await RunWrapperBridgeAsync("local", false, "", cleanup: true, retryCleanup: true);
        failed.Should().BeTrue();
        ReadJournal().Operations.Last().Completions.Should().ContainSingle();
    }

    [Test]
    public async Task It_CdcBindingRetirement_allows_exposure_only_cleanup_and_preserves_history()
    {
        await PrepareEarlyCleanupAsync(false);
        await using (
            var session = await _store.AcquireAsync(
                TimeSpan.FromSeconds(1),
                TimeSpan.FromMilliseconds(1),
                default
            )
        )
        {
            var journal = await session.ReadAsync(Target, default);
            await session.RecordSourceExposureAsync(
                Target,
                journal.WorkflowId,
                _request.Binding.PhysicalSourceFingerprint,
                default
            );
        }
        string historyPath = Directory
            .GetFiles(Path.Combine(_root, "source-history"), "*.json", SearchOption.AllDirectories)
            .Single();
        string originalHistory = await File.ReadAllTextAsync(historyPath);

        (await CommandAsync(CdcCommandOperation.Retire)).Succeeded.Should().BeTrue();

        (await File.ReadAllTextAsync(historyPath)).Should().Be(originalHistory);
        ReadJournal()
            .Operations.Should()
            .NotContain(operation => operation.Effect == CdcWorkflowEffect.ReserveBinding);
        _trace.Should().NotContain("resume").And.NotContain("initialize");
    }

    [TestCase(false, "receipt")]
    [TestCase(false, "history")]
    [TestCase(false, "corrupt-history")]
    [TestCase(false, "orphan-incident")]
    [TestCase(true, "binding")]
    [TestCase(true, "registration")]
    [TestCase(false, "unavailable")]
    public async Task It_CdcBindingRetirement_rejects_unsafe_early_cleanup(bool reserved, string failure)
    {
        await PrepareEarlyCleanupAsync(reserved);
        if (failure == "orphan-incident" && !OperatingSystem.IsWindows())
        {
            string directory = Path.Combine(
                _root,
                "incidents",
                _request.Binding.DeploymentKey,
                _request.Binding.InstanceKey
            );
            Directory.CreateDirectory(
                directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
            string path = Path.Combine(directory, _request.Binding.Generation + ".json");
            await File.WriteAllTextAsync(path, "{}");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        if (failure is "receipt" or "history" or "corrupt-history" or "binding")
        {
            string directory = failure switch
            {
                "receipt" => "workflows",
                "binding" => "bindings",
                _ => "source-history",
            };
            string path = Directory
                .GetFiles(Path.Combine(_root, directory), "*.json", SearchOption.AllDirectories)
                .Single();
            if (failure == "corrupt-history")
            {
                await File.WriteAllTextAsync(path, "{");
            }
            else
            {
                File.Delete(path);
            }
        }
        if (failure == "registration")
        {
            await using var session = await _store.AcquireAsync(
                TimeSpan.FromSeconds(1),
                TimeSpan.FromMilliseconds(1),
                default
            );
            var journal = await session.ReadAsync(Target, default);
            await session.RecordIntentAsync(
                Target,
                journal.WorkflowId,
                Guid.NewGuid(),
                CdcWorkflowEffect.RegisterConnector,
                [],
                default
            );
        }
        if (failure == "unavailable")
        {
            A.CallTo(() =>
                    _cleanupKafka.InspectRetirementOffsetsAsync(
                        A<CdcArtifactCleanupScope>._,
                        A<CancellationToken>._
                    )
                )
                .Returns(
                    new CdcTransportResult<CdcRetirementOffsetState>.Unavailable(
                        new(CdcDeploymentComponent.Kafka, CdcDeploymentFailure.Unavailable)
                    )
                );
        }
        (await CommandAsync(CdcCommandOperation.Retire)).Succeeded.Should().BeFalse();
        if (failure != "unavailable")
        {
            _trace.Should().NotContain("broker-start").And.NotContain("worker-start");
        }
        _trace.Should().NotContain("resume").And.NotContain("initialize");
        await using var released = await _store.AcquireAsync(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromMilliseconds(1),
            default
        );
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task It_CdcBindingRetirement_holds_original_authorization_through_cleanup_startup(
        bool cancel,
        bool worker
    )
    {
        await PrepareEarlyCleanupAsync(false);
        using var caller = new CancellationTokenSource();
        Func<CdcDeploymentRequest, CancellationToken, Task> effect = async (
            CdcDeploymentRequest _,
            CancellationToken ct
        ) =>
        {
            var contender = new LocalCdcWorkflowJournalStore(_root);
            await FluentActions
                .Awaiting(async () =>
                {
                    await using var other = await contender.AcquireAsync(
                        TimeSpan.FromMilliseconds(25),
                        TimeSpan.FromMilliseconds(1),
                        default
                    );
                })
                .Should()
                .ThrowAsync<CdcWorkflowStateException>()
                .Where(e => e.Failure == CdcWorkflowStateFailure.LockTimeout);
            _cleanupOnline = true;
            if (cancel)
            {
                await caller.CancelAsync();
                ct.ThrowIfCancellationRequested();
            }
        };
        if (worker)
        {
            A.CallTo(() =>
                    _infrastructure.StartWorkerAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._)
                )
                .ReturnsLazily(effect);
        }
        else
        {
            A.CallTo(() =>
                    _infrastructure.StartBrokerAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._)
                )
                .ReturnsLazily(effect);
        }
        if (cancel)
        {
            await FluentActions
                .Awaiting(() => CommandAsync(CdcCommandOperation.Retire, caller.Token))
                .Should()
                .ThrowAsync<OperationCanceledException>();
        }
        else
        {
            (await CommandAsync(CdcCommandOperation.Retire)).Succeeded.Should().BeTrue();
        }
        await using var released = await _store.AcquireAsync(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromMilliseconds(1),
            default
        );
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task It_distinguishes_retirement_deadline_and_caller_cancellation_during_client_initialization(
        bool cancelCaller,
        bool creationFailed
    )
    {
        using var caller = new CancellationTokenSource();
        var clock = new FakeTimeProvider();
        var client = A.Fake<IAdminClient>();
        var runner = CreateCommandRunner(clock, (_, authorization, _) =>
        {
            clock.Advance(TimeSpan.FromDays(1));
            if (cancelCaller)
            {
                caller.Cancel();
            }
            return creationFailed
                ? new CdcTransportResult<CdcKafkaAdminAdapter>.Unavailable(
                    CdcKafkaAdminAdapter.ClassifyException(
                        new KafkaException(new Error(ErrorCode.SaslAuthenticationFailed))
                    )
                )
                : new CdcTransportResult<CdcKafkaAdminAdapter>.Observed(
                    new(client, authorization, ownsClient: true)
                );
        });
        using var output = new StringWriter();
        int code = await InvokeRetireJsonAsync(runner, output, caller.Token);
        code.Should().Be(cancelCaller ? 130 : 1);
        if (!creationFailed)
        {
            A.CallTo(() => client.Dispose()).MustHaveHappenedOnceExactly();
        }
        using var document = JsonDocument.Parse(output.ToString());
        var diagnostic = document.RootElement.GetProperty("diagnostics")[0];
        if (!cancelCaller)
        {
            diagnostic.GetProperty("operation").GetString().Should().Be("ClientInitialization");
            diagnostic.GetProperty("component").GetString().Should().Be("Kafka");
            diagnostic.GetProperty("failure").GetString().Should().Be("Timeout");
            diagnostic.TryGetProperty("retirementStep", out _).Should().BeFalse();
            diagnostic.TryGetProperty("kafkaErrorCode", out var kafkaErrorCode).Should().Be(creationFailed);
            if (creationFailed)
            {
                kafkaErrorCode.GetString().Should().Be(nameof(ErrorCode.SaslAuthenticationFailed));
            }
        }
    }

    [Test]
    public async Task It_returns_target_status_when_the_deadline_expires_during_Kafka_initialization()
    {
        var clock = new FakeTimeProvider();
        var runner = CreateCommandRunner(clock, (_, authorization, _) =>
        {
            clock.Advance(TimeSpan.FromDays(1));
            return Observed(new CdcKafkaAdminAdapter(A.Fake<IAdminClient>(), authorization));
        });
        using var output = new StringWriter();
        int code = await CdcCommandHost.InvokeAsync(
            ["cdc", "status", "--settings", _settingsPath, "--state-path", _root, "--json"],
            runner,
            output,
            TextWriter.Null,
            default
        );

        code.Should().Be(1);
        using var document = JsonDocument.Parse(output.ToString());
        var result = document.RootElement;
        result
            .GetProperty("binding")
            .Deserialize<CdcBinding>(CdcCommandHost.JsonOptions)
            .Should()
            .Be(_request.Binding);
        var target = result.GetProperty("data").GetProperty("targets").EnumerateArray().Single();
        target
            .GetProperty("status")
            .GetProperty("targetIdentity")
            .Deserialize<CdcTargetIdentity>(CdcCommandHost.JsonOptions)
            .Should()
            .Be(_request.TargetIdentity);
        target
            .GetProperty("diagnostics")
            .EnumerateArray()
            .Should()
            .Contain(d => d.GetProperty("failure").GetString() == "Timeout");
    }

    [Test]
    public async Task It_reports_the_setup_deadline_before_Kafka_client_initialization()
    {
        var clock = new FakeTimeProvider();
        int kafkaCalls = 0;
        var runner = new CdcCommandRunner(
            A.Fake<IApiSchemaFileLoader>(),
            new(A.Fake<IEffectiveSchemaHashProvider>(), A.Fake<IResourceKeySeedProvider>())
        )
        {
            Clock = clock,
            CreateRequest = (_, _, _, _, _, _, _, _) => Task.FromResult(_request),
            CreateWorker = config =>
            {
                clock.Advance(config.Timing.WaitTimeout);
                return _worker;
            },
            CreateKafka = (_, _, _) =>
            {
                kafkaCalls++;
                throw new InvalidOperationException("Unexpected Kafka initialization.");
            },
        };
        using var output = new StringWriter();
        (await InvokeRetireJsonAsync(runner, output, default)).Should().Be(1);
        kafkaCalls.Should().Be(0);
        using var document = JsonDocument.Parse(output.ToString());
        var diagnostic = document.RootElement.GetProperty("diagnostics").EnumerateArray().Single();
        diagnostic.GetProperty("component").GetString().Should().Be("WorkflowState");
        diagnostic.GetProperty("failure").GetString().Should().Be("Timeout");
        diagnostic.TryGetProperty("operation", out _).Should().BeFalse();
        diagnostic.TryGetProperty("retirementStep", out _).Should().BeFalse();
        diagnostic.TryGetProperty("kafkaErrorCode", out _).Should().BeFalse();
    }

    [Test]
    public async Task It_labels_missing_retirement_bootstrap_servers_as_invalid_initialization_input()
    {
        var settings = JsonSerializer.Deserialize<Dictionary<string, string>>(
            await File.ReadAllTextAsync(_settingsPath)
        )!;
        settings.Remove("Cdc:KafkaAdminBootstrapServers");
        await File.WriteAllTextAsync(_settingsPath, JsonSerializer.Serialize(settings));
        using var output = new StringWriter();
        int code = await InvokeRetireJsonAsync(CreateCommandRunner(), output, default);

        code.Should().Be(2);
        using var document = JsonDocument.Parse(output.ToString());
        var diagnostic = document.RootElement.GetProperty("diagnostics").EnumerateArray().Single();
        diagnostic.GetProperty("component").GetString().Should().Be("Request");
        diagnostic.GetProperty("failure").GetString().Should().Be("InvalidInput");
        diagnostic.GetProperty("operation").GetString().Should().Be("ClientInitialization");
        diagnostic.TryGetProperty("retirementStep", out _).Should().BeFalse();
        diagnostic.TryGetProperty("kafkaErrorCode", out _).Should().BeFalse();
    }

    private Task<int> InvokeRetireJsonAsync(
        CdcCommandRunner runner,
        TextWriter output,
        CancellationToken token
    ) =>
        CdcCommandHost.InvokeAsync(
            [
                "cdc",
                "retire",
                "--settings",
                _settingsPath,
                "--state-path",
                _root,
                "--generation",
                Target.Generation.ToString(),
                "--destructive-cleanup",
                "--json",
            ],
            runner,
            output,
            TextWriter.Null,
            token
        );

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_retains_the_native_lookup_error_when_the_command_deadline_expires(bool finalPass)
    {
        await PrepareEarlyCleanupAsync(true);
        var clock = new FakeTimeProvider(ObservationTime.GetUtcNow());
        var client = A.Fake<IAdminClient>(options => options.Strict());
        using var adapter = new CdcKafkaAdminAdapter(client, A.Fake<ICdcKafkaAuthorizationInspection>());
        var topic = _request.Binding.TopicName;
        A.CallTo(() => client.GetMetadata(topic, A<TimeSpan>._))
            .Returns(
                new Metadata(
                    [],
                    [new(topic, [new(0, 0, [0], [0], new(ErrorCode.NoError))], new(ErrorCode.NoError))],
                    0,
                    "private-broker"
                )
            );
        // Queue the broker reply on the adapter's scheduler. It runs once the adapter has
        // started waiting, and its continuation cannot deliver the result before the deadline.
        var calls = new TaskFactory(new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler);
        A.CallTo(() =>
                client.DescribeConfigsAsync(A<IEnumerable<ConfigResource>>._, A<DescribeConfigsOptions>._)
            )
            .ReturnsLazily(() =>
            {
                var reply = new TaskCompletionSource<List<DescribeConfigsResult>>(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                _ = calls.StartNew(() =>
                {
                    reply.SetException(
                        new KafkaException(new Error(ErrorCode.TopicAuthorizationFailed, "private-record"))
                    );
                    clock.Advance(TimeSpan.FromDays(1));
                });
                return reply.Task;
            });
        A.CallTo(() =>
                _cleanupKafka.DeleteAsync(
                    A<CdcArtifactCleanupScope>._,
                    CdcGovernedArtifactKind.PublicTopic,
                    A<CancellationToken>._
                )
            )
            .ReturnsLazily(
                (CdcArtifactCleanupScope scope, CdcGovernedArtifactKind kind, CancellationToken ct) =>
                {
                    if (
                        finalPass
                        && ReadJournal().Operations.Last().Retirement.Single().Steps.Last().Kind
                            != CdcRetirementStepKind.DeleteState
                    )
                    {
                        return Task.FromResult(
                            Observed(
                                new CdcGovernedArtifact(kind, topic, CdcCleanupState.NotFound, "Verified")
                            )
                        );
                    }
                    return calls.StartNew(() => adapter.DeleteAsync(scope, kind, ct)).Unwrap();
                }
            );

        string json;
        if (finalPass)
        {
            using var output = new StringWriter();
            (await InvokeRetireJsonAsync(CreateCommandRunner(clock), output, default)).Should().Be(1);
            json = output.ToString();
        }
        else
        {
            await RunWrapperBridgeAsync("local", false, "", cleanup: true, retirementClock: clock);
            json = await File.ReadAllTextAsync(Path.Combine(_root, "wrapper-bridge.json.cli"));
        }
        ReadJournal().Operations.Last().Completions.Should().BeEmpty();
        using var document = JsonDocument.Parse(json);
        var diagnostic = document.RootElement.GetProperty("diagnostics").EnumerateArray().Single();
        diagnostic.GetProperty("component").GetString().Should().Be("Kafka");
        diagnostic.GetProperty("failure").GetString().Should().Be("Timeout");
        diagnostic.GetProperty("operation").GetString().Should().Be("TopicLookup");
        diagnostic.GetProperty("retirementStep").GetString().Should().Be("PublicTopic");
        diagnostic.GetProperty("kafkaErrorCode").GetString().Should().Be("TopicAuthorizationFailed");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_reports_the_public_topic_lookup_during_final_verification_or_readback_timeout(
        bool finalVerification
    )
    {
        await PrepareEarlyCleanupAsync(true);
        var clock = new FakeTimeProvider(ObservationTime.GetUtcNow());
        var config = CdcCommandConfiguration.Load(_settingsPath);
        using var settings = (IDisposable)config.Settings;
        var client = A.Fake<IAdminClient>(options => options.Strict());
        using var adapter = new CdcKafkaAdminAdapter(client, A.Fake<ICdcKafkaAuthorizationInspection>());
        string topic = _request.Binding.TopicName;
        bool deleted = false;
        bool? canceledBeforeAdvance = null;
        bool? canceledAfterAdvance = null;
        A.CallTo(() => client.GetMetadata(topic, A<TimeSpan>._))
            .ReturnsLazily(() =>
            {
                bool final =
                    ReadJournal().Operations.Last().Retirement.Single().Steps.Last().Kind
                    == CdcRetirementStepKind.DeleteState;
                var code = final ? ErrorCode.TopicAuthorizationFailed : ErrorCode.NoError;
                return new Metadata(
                    [new(0, "private-broker", 9092)],
                    [new(topic, [new(0, 0, [0], [0], new(ErrorCode.NoError))], new(code, "private-record"))],
                    0,
                    "private-host"
                );
            });
        A.CallTo(() =>
                client.DescribeConfigsAsync(A<IEnumerable<ConfigResource>>._, A<DescribeConfigsOptions>._)
            )
            .ReturnsLazily(
                (IEnumerable<ConfigResource> resources, DescribeConfigsOptions _) =>
                {
                    if (deleted)
                    {
                        return Task.FromException<List<DescribeConfigsResult>>(
                            new KafkaException(
                                new Error(ErrorCode.TopicAuthorizationFailed, "private-record")
                            )
                        );
                    }
                    return Task.FromResult(
                        new List<DescribeConfigsResult>
                        {
                            new() { ConfigResource = resources.Single(), Entries = [] },
                        }
                    );
                }
            );
        A.CallTo(() => client.DeleteTopicsAsync(A<IEnumerable<string>>._, A<DeleteTopicsOptions>._))
            .ReturnsLazily(() =>
            {
                deleted = true;
                throw new DeleteTopicsException([
                    new() { Topic = topic, Error = new(ErrorCode.PolicyViolation, "private-delete") },
                ]);
            });
        A.CallTo(() =>
                _cleanupKafka.DeleteAsync(
                    A<CdcArtifactCleanupScope>._,
                    CdcGovernedArtifactKind.PublicTopic,
                    A<CancellationToken>._
                )
            )
            .ReturnsLazily(
                async (CdcArtifactCleanupScope scope, CdcGovernedArtifactKind kind, CancellationToken ct) =>
                {
                    if (
                        finalVerification
                        && ReadJournal().Operations.Last().Retirement.Single().Steps.Last().Kind
                            != CdcRetirementStepKind.DeleteState
                    )
                    {
                        return Observed(
                            new CdcGovernedArtifact(kind, topic, CdcCleanupState.NotFound, "Verified")
                        );
                    }
                    var result = await adapter.DeleteAsync(scope, kind, ct);
                    if (!finalVerification)
                    {
                        canceledBeforeAdvance = ct.IsCancellationRequested;
                        clock.Advance(config.Timing.WaitTimeout);
                        canceledAfterAdvance = ct.IsCancellationRequested;
                        ct.ThrowIfCancellationRequested();
                    }
                    return result;
                }
            );
        if (finalVerification)
        {
            var result = await CommandAsync(CdcCommandOperation.Retire);
            var failure = result.Diagnostics.Should().ContainSingle().Subject;
            failure.RetirementStep.Should().Be(CdcRetirementStepKind.PublicTopic);
            failure.Operation.Should().Be(CdcKafkaOperation.TopicLookup);
            failure.KafkaErrorCode.Should().Be(ErrorCode.TopicAuthorizationFailed);
        }
        else
        {
            await RunWrapperBridgeAsync("local", false, "", cleanup: true, retirementClock: clock);
            canceledBeforeAdvance.Should().BeFalse();
            canceledAfterAdvance.Should().BeTrue();
            // Keep only the two sanitized diagnostic views for comparing the real command and export.
            string path = Path.Combine(
                TestContext.CurrentContext.WorkDirectory,
                $"cdc-controller-retirement-diagnostics-{Provider}-{Guid.NewGuid():N}.json"
            );
            string bridgePath = Path.Combine(_root, "wrapper-bridge.json");
            using var cli = JsonDocument.Parse(await File.ReadAllTextAsync(bridgePath + ".cli"));
            var diagnostics = cli.RootElement.GetProperty("diagnostics");
            diagnostics.GetArrayLength().Should().Be(2);
            diagnostics[0].GetProperty("operation").GetString().Should().Be("TopicAbsenceReadback");
            diagnostics[0].GetProperty("failure").GetString().Should().Be("Timeout");
            diagnostics[0].GetProperty("kafkaErrorCode").GetString().Should().Be("TopicAuthorizationFailed");
            diagnostics[1].GetProperty("failure").GetString().Should().Be("Unavailable");
            diagnostics[1].GetProperty("operation").GetString().Should().Be("TopicDeleteRequest");
            diagnostics[1].GetProperty("kafkaErrorCode").GetString().Should().Be("PolicyViolation");
            foreach (var diagnostic in diagnostics.EnumerateArray())
            {
                diagnostic.GetProperty("component").GetString().Should().Be("Kafka");
                diagnostic.GetProperty("retirementStep").GetString().Should().Be("PublicTopic");
            }
            using var report = JsonDocument.Parse(await File.ReadAllTextAsync(bridgePath + ".report"));
            await File.WriteAllTextAsync(
                path,
                JsonSerializer.Serialize(
                    new
                    {
                        CliDiagnostics = diagnostics,
                        ExportedChildFailure = report
                            .RootElement[0]
                            .GetProperty("Operations")[0]
                            .GetProperty("ChildFailures")[0],
                    }
                )
            );
            TestContext.AddTestAttachment(path, "Retirement diagnostic comparison");
        }
        var retirement = ReadJournal().Operations.Last();
        retirement.Effect.Should().Be(CdcWorkflowEffect.Retire);
        retirement.Completions.Should().BeEmpty();
        (await _bindings.ExactMatchBindingAsync(_request.Binding))
            .Status.Should()
            .Be(CdcControlPlaneOperationStatus.Succeeded);
    }

    [TestCase("local", false)]
    [TestCase("published", false)]
    [TestCase("local", true)]
    [TestCase("published", true)]
    public async Task It_CdcBindingRetirement_cleans_early_failure_through_the_offline_wrapper(
        string flavor,
        bool reserved
    )
    {
        await PrepareEarlyCleanupAsync(reserved);
        await RunWrapperBridgeAsync(flavor, false, "", cleanup: true);
        var completed = ReadJournal().Operations.Last();
        (await CommandAsync(CdcCommandOperation.Retire)).Succeeded.Should().BeTrue();
        ReadJournal().Operations.Last().Should().BeEquivalentTo(completed);
        ReadJournal().Operations.Last().Effect.Should().Be(CdcWorkflowEffect.Retire);
        ReadJournal().Operations.Last().Completions.Should().ContainSingle();
        (await _bindings.ExactMatchBindingAsync(_request.Binding))
            .Status.Should()
            .Be(CdcControlPlaneOperationStatus.BindingMissing);
        await using var session = await _store.AcquireAsync(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromMilliseconds(1),
            default
        );
        var history = await session.ReadSourcePublicationHistoryAsync(
            Target,
            _request.Binding.PhysicalSourceFingerprint,
            default
        );
        history
            .Transitions.Last()
            .Status.Should()
            .Be(
                reserved
                    ? EdFi.DataManagementService
                        .Core
                        .DocumentCache
                        .DocumentCacheDownstreamPublicationStatus
                        .Historical
                    : EdFi.DataManagementService
                        .Core
                        .DocumentCache
                        .DocumentCacheDownstreamPublicationStatus
                        .InternalOnly
            );
        _trace.Should().NotContain("initialize").And.NotContain("resume").And.NotContain("start");
    }

    [TestCase("broker-start", false, false)]
    [TestCase("worker-start", false, false)]
    [TestCase("broker-start", true, false)]
    [TestCase("worker-start", true, false)]
    [TestCase("worker-start", false, true)]
    public async Task It_CdcWorkerStartup_keeps_the_command_session_until_launch_finishes(
        string boundary,
        bool cancel,
        bool fail
    )
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var caller = new CancellationTokenSource();
        async Task Pause(CancellationToken token)
        {
            Trace(boundary);
            entered.SetResult();
            await release.Task.WaitAsync(token);
            if (fail)
            {
                throw new IOException("controlled infrastructure failure");
            }
        }
        if (boundary == "broker-start")
        {
            A.CallTo(() =>
                    _infrastructure.StartBrokerAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._)
                )
                .ReturnsLazily((CdcDeploymentRequest _, CancellationToken token) => Pause(token));
        }
        else
        {
            A.CallTo(() =>
                    _infrastructure.StartWorkerAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._)
                )
                .ReturnsLazily((CdcDeploymentRequest _, CancellationToken token) => Pause(token));
        }
        var command = CommandAsync(CdcCommandOperation.StartWorker, caller.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var contender = _store.AcquireAsync(TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(1), default);
        try
        {
            contender
                .IsCompleted.Should()
                .BeFalse(
                    "startup must retain authorization through the first broker and final worker effect"
                );
            if (cancel)
            {
                await caller.CancelAsync();
                await FluentActions.Awaiting(() => command).Should().ThrowAsync<OperationCanceledException>();
            }
            else
            {
                release.SetResult();
                (await command).Succeeded.Should().Be(!fail);
            }
        }
        finally
        {
            await caller.CancelAsync();
            release.TrySetResult();
            try
            {
                await command;
            }
            catch (OperationCanceledException)
            {
                // Join the cancelled command even when a preceding assertion failed.
            }
            await using var competing = await contender;
        }
        if (cancel && boundary == "broker-start")
        {
            _trace.Should().NotContain("worker-start");
        }
    }

    [TestCase(CdcWorkflowEffect.ResumeConnector)]
    [TestCase(CdcWorkflowEffect.Retire)]
    public async Task It_CdcWorkerStartup_rejects_a_shutdown_consumed_before_command_lock_acquisition(
        CdcWorkflowEffect effect
    )
    {
        Task<CdcCommandResult> command;
        await using (
            var session = await _store.AcquireAsync(
                TimeSpan.FromSeconds(1),
                TimeSpan.FromMilliseconds(1),
                default
            )
        )
        {
            command = CommandAsync(CdcCommandOperation.StartWorker);
            command.IsCompleted.Should().BeFalse();
            var journal = await session.ReadAsync(Target, default);
            await session.RecordIntentAsync(Target, journal.WorkflowId, Guid.NewGuid(), effect, [], default);
        }
        (await command).Succeeded.Should().BeFalse();
        _trace.Should().NotContain("broker-start").And.NotContain("worker-start");
    }

    [TestCase("local", false, "")]
    [TestCase("published", false, "")]
    [TestCase("local", true, "")]
    [TestCase("published", true, "")]
    [TestCase("local", false, "backlog")]
    [TestCase("published", false, "lag")]
    [TestCase("local", false, "persistent")]
    public async Task It_CdcWorkerStartup_controls_the_retained_wrapper_first_launch(
        string flavor,
        bool reject,
        string catchUp
    )
    {
        await RunWrapperBridgeAsync(flavor, reject, catchUp);
    }

    private async Task RunWrapperBridgeAsync(
        string flavor,
        bool reject,
        string catchUp,
        bool cleanup = false,
        bool retryCleanup = false,
        FakeTimeProvider? retirementClock = null
    )
    {
        int postResumePasses = 0;
        bool persistent = catchUp == "persistent";
        if (catchUp.Length > 0)
        {
            _backlog = catchUp != "lag";
            _lag = catchUp == "lag" ? 1001 : 1;
            _onCall = call =>
            {
                if (call == "metrics" && _trace.Contains("resume"))
                {
                    postResumePasses++;
                    if (postResumePasses > 3 && !persistent)
                    {
                        _backlog = false;
                        _lag = 1;
                    }
                }
            };
        }
        if (reject)
        {
            await using var session = await _store.AcquireAsync(
                TimeSpan.FromSeconds(1),
                TimeSpan.FromMilliseconds(1),
                default
            );
            var journal = await session.ReadAsync(Target, default);
            await session.RecordIntentAsync(
                Target,
                journal.WorkflowId,
                Guid.NewGuid(),
                CdcWorkflowEffect.ResumeConnector,
                [],
                default
            );
        }
        string repository = TestContext.CurrentContext.TestDirectory;
        while (!Directory.Exists(Path.Combine(repository, "eng", "docker-compose")))
        {
            repository = Directory.GetParent(repository)!.FullName;
        }
        string bridge = Path.Combine(_root, "wrapper-bridge.json");
        await File.WriteAllTextAsync(
            bridge,
            JsonSerializer.Serialize(
                new
                {
                    Cleanup = cleanup,
                    RetryCleanup = retryCleanup,
                    RetirementTimeout = retirementClock is not null,
                    Flavor = flavor,
                    Reject = reject,
                    CatchUpTimeout = persistent,
                    SettingsPath = _settingsPath,
                    StateRoot = _root,
                    Binding = _request.Binding,
                    Provider = Provider == Ddl.CdcProvider.Postgresql ? "postgresql" : "mssql",
                    IdentityProvider = Provider == Ddl.CdcProvider.Postgresql ? "self-contained" : "keycloak",
                    WorkerKey = _request.WorkerPolicy.WorkerKey.Value,
                    OffsetTopic = _request.WorkerPolicy.OffsetStorageTopic.Value,
                }
            )
        );
        var info = new System.Diagnostics.ProcessStartInfo("pwsh")
        {
            WorkingDirectory = repository,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        info.Environment["DMS_T57_BRIDGE"] = bridge;
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-Command");
        info.ArgumentList.Add(
            "$r = Invoke-Pester -Path eng/docker-compose/tests/CdcLifecycleOrdering.Tests.ps1 -FullName '*production controller session bridge*' -Output Detailed -PassThru; if ($r.PassedCount -ne 1 -or $r.FailedCount -ne 0) { exit 1 }"
        );
        // The wrapper atomically moves each completed request into place. Arm the watcher before
        // launching it and close the channel on exit, including when no request was published.
        var requests = Channel.CreateUnbounded<string>();
        using var watcher = new FileSystemWatcher(_root, Path.GetFileName(bridge) + ".request");
        watcher.Created += (_, args) => requests.Writer.TryWrite(args.FullPath);
        watcher.Renamed += (_, args) => requests.Writer.TryWrite(args.FullPath);
        watcher.Error += (_, args) => requests.Writer.TryComplete(args.GetException());
        watcher.EnableRaisingEvents = true;
        using var process = System.Diagnostics.Process.Start(info)!;
        process.Exited += (_, _) => requests.Writer.TryComplete();
        process.EnableRaisingEvents = true;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        int commands = 0;
        // One independent hang guard must cancel stalled bridge I/O and in-process commands even
        // when the retirement clock is frozen. Expiry fails the test and tears down PowerShell.
#pragma warning disable EDFI1001
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45), TimeProvider.System);
#pragma warning restore EDFI1001
        try
        {
            await foreach (string request in requests.Reader.ReadAllAsync(timeout.Token))
            {
                // A single move can raise more than one notification.
                if (!File.Exists(request))
                {
                    continue;
                }
                var arguments = JsonSerializer.Deserialize<string[]>(
                    await File.ReadAllTextAsync(request, timeout.Token)
                )!;
                File.Delete(request);
                var operation = arguments[1] switch
                {
                    "retire" => CdcCommandOperation.Retire,
                    "start-worker" => CdcCommandOperation.StartWorker,
                    _ => CdcCommandOperation.Start,
                };
                arguments[4].Should().Be("--state-path");
                arguments[5].Should().Be(_root);
                if (retirementClock is not null)
                {
                    using var json = new StringWriter();
                    int code = await CdcCommandHost.InvokeAsync(
                        arguments,
                        CreateCommandRunner(retirementClock),
                        json,
                        TextWriter.Null,
                        timeout.Token
                    );
                    code.Should().Be(1);
                    string outputJson = json.ToString();
                    outputJson
                        .Should()
                        .NotContain("private-broker")
                        .And.NotContain("private-record")
                        .And.NotContain("private-delete");
                    await File.WriteAllTextAsync(bridge + ".cli", outputJson, timeout.Token);
                    await File.WriteAllTextAsync(bridge + ".exit", code.ToString(), timeout.Token);
                    await File.WriteAllTextAsync(bridge + ".response.tmp", outputJson, timeout.Token);
                    File.Move(bridge + ".response.tmp", bridge + ".response");
                    commands++;
                    continue;
                }
                var result = await CommandAsync(operation, timeout.Token, arguments[3]);
                if (operation == CdcCommandOperation.Start && catchUp.Length > 0)
                {
                    result.Succeeded.Should().Be(!persistent, JsonSerializer.Serialize(result));
                    result
                        .Data.Should()
                        .BeOfType<CdcManagedLifecycleResult>()
                        .Which.Ready.Should()
                        .Be(!persistent);
                    postResumePasses.Should().BeGreaterThan(3);
                    ReadJournal().Operations.Last().Completions.Should().ContainSingle();
                }
                await File.WriteAllTextAsync(
                    bridge + ".response.tmp",
                    JsonSerializer.Serialize(result, CdcCommandHost.JsonOptions),
                    timeout.Token
                );
                File.Move(bridge + ".response.tmp", bridge + ".response");
                commands++;
            }
            await process.WaitForExitAsync(timeout.Token);
            process.ExitCode.Should().Be(0, await output + await error);
            timeout.Token.ThrowIfCancellationRequested();
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(true);
                await process.WaitForExitAsync();
            }
            await Task.WhenAll(output, error);
        }
        commands.Should().Be(reject || cleanup && !retryCleanup ? 1 : 2);
        if (reject)
        {
            _trace
                .Should()
                .NotContain("broker-start")
                .And.NotContain("worker-start")
                .And.NotContain("resume");
        }
        else if (!retryCleanup)
        {
            _trace.Count(t => t == "broker-start").Should().Be(1);
            _trace.Count(t => t == "worker-start").Should().Be(1);
        }
    }

    private void LoseHistory(string evidence)
    {
        if (evidence == "offset")
        {
            _offsetState = CdcConnectOffsetState.Missing;
        }
        else
        {
            // Successful provider inspection observes a recreated same-named slot/capture identity.
            _identity = new('b', 64);
        }
    }

    [TestCase(CdcCommandOperation.Start, "healthy")]
    [TestCase(CdcCommandOperation.Start, "unknown")]
    [TestCase(CdcCommandOperation.Status, "offset")]
    [TestCase(CdcCommandOperation.Watch, "offset")]
    [TestCase(CdcCommandOperation.Status, "provider")]
    [TestCase(CdcCommandOperation.Watch, "provider")]
    [TestCase(CdcCommandOperation.Status, "healthy")]
    [TestCase(CdcCommandOperation.Watch, "healthy")]
    [TestCase(CdcCommandOperation.Status, "unknown")]
    [TestCase(CdcCommandOperation.Watch, "unknown")]
    public async Task It_observes_continuity_before_failed_runtime_preparation(
        CdcCommandOperation operation,
        string evidence
    )
    {
        bool terminal = evidence is "offset" or "provider";
        if (terminal)
        {
            LoseHistory(evidence);
        }
        else if (evidence == "unknown")
        {
            A.CallTo(() =>
                    _connect.ReadOffsetEvidenceAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._)
                )
                .Returns(
                    new CdcTransportResult<CdcConnectOffsetEvidence>.Unavailable(
                        new(CdcDeploymentComponent.Connect, CdcDeploymentFailure.Unavailable)
                    )
                );
        }
        _stopped = false;
        var before = ReadJournal();
        (await _bindings.ExactMatchBindingAsync(_request.Binding)).State!.Incident.Should().BeNull();
        _onCall = name =>
        {
            if (name == "initialize")
            {
                throw new HttpRequestException("private-cms-preparation-failure");
            }
        };

        var result = await CommandAsync(operation);

        result.Succeeded.Should().BeFalse();
        var target =
            operation == CdcCommandOperation.Start
                ? result.Data.Should().BeOfType<CdcManagedLifecycleResult>().Subject.Observation
                : result.Data.Should().BeOfType<CdcControllerStatusResult>().Subject.Targets.Single();
        target.Status.Readiness.Should().Be(CdcReadiness.NotReady);
        target.Diagnostics.Should().Contain(d => d.Component == CdcDeploymentComponent.Projection);
        _trace.Should().Contain("provider").And.Contain("initialize");
        _trace.IndexOf("provider").Should().BeLessThan(_trace.IndexOf("initialize"));
        if (evidence != "unknown")
        {
            _trace.IndexOf("offset").Should().BeInRange(0, _trace.IndexOf("initialize") - 1);
        }
        if (Provider == Ddl.CdcProvider.SqlServer)
        {
            _trace.IndexOf("schema-history").Should().BeInRange(0, _trace.IndexOf("initialize") - 1);
        }
        var retained = await _bindings.ExactMatchBindingAsync(_request.Binding);
        if (terminal)
        {
            retained.State!.State.Should().Be(CdcBindingState.IncidentLatched);
            retained.State.Incident.Should().NotBeNull();
            target.Status.SourceHistory.Continuity.Should().Be(CdcSourceHistoryContinuity.Lost);
            target.IncidentPersistence.Should().Be(CdcIncidentPersistenceState.Persisted);
            target.Containment.Should().Be(CdcConnectorContainmentState.Stopped);
            _stopped.Should().BeTrue();
            _trace.IndexOf("stop").Should().BeInRange(0, _trace.IndexOf("initialize") - 1);
            _trace
                .IndexOf("status")
                .Should()
                .BeInRange(_trace.IndexOf("stop") + 1, _trace.IndexOf("initialize") - 1);
        }
        else
        {
            retained.State!.Incident.Should().BeNull();
            target
                .Status.SourceHistory.Continuity.Should()
                .Be(
                    evidence == "healthy"
                        ? CdcSourceHistoryContinuity.Healthy
                        : CdcSourceHistoryContinuity.Unknown
                );
            target.IncidentPersistence.Should().Be(CdcIncidentPersistenceState.NotRequired);
            target.Containment.Should().Be(CdcConnectorContainmentState.NotRequired);
            _trace.Should().NotContain("stop");
        }
        _trace.Should().NotContain("start").And.NotContain("resume");
        _disposals.Should().Be(0);
        ReadJournal().Should().BeEquivalentTo(before);
        JsonSerializer.Serialize(result, CdcCommandHost.JsonOptions).Should().NotContain("private-cms");
        await using var session = await _store.AcquireAsync(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromMilliseconds(1),
            default
        );
    }

    [TestCase("offset")]
    [TestCase("provider")]
    public async Task It_latches_and_contains_new_history_loss_through_managed_start_dispatch(string evidence)
    {
        LoseHistory(evidence);
        var before = ReadJournal();
        var result = await CommandAsync();
        result.Succeeded.Should().BeFalse();
        var retained = await _bindings.ExactMatchBindingAsync(_request.Binding);
        retained.State!.State.Should().Be(CdcBindingState.IncidentLatched);
        var lifecycle = result.Data.Should().BeOfType<CdcManagedLifecycleResult>().Subject;
        lifecycle.Observation.IncidentPersistence.Should().Be(CdcIncidentPersistenceState.Persisted);
        lifecycle.Observation.Containment.Should().Be(CdcConnectorContainmentState.Stopped);
        lifecycle.Observation.Status.SourceHistory.Continuity.Should().Be(CdcSourceHistoryContinuity.Lost);
        _trace.Should().Contain("stop");
        _trace.Skip(_trace.IndexOf("stop") + 1).Should().Contain("status");
        _trace.Should().NotContain("start").And.NotContain("resume");
        _disposals.Should().Be(1);
        ReadJournal().Should().BeEquivalentTo(before);
        _offsetState = CdcConnectOffsetState.Streaming;
        _identity = new('a', 64);
        _trace.Clear();
        (await CommandAsync()).Succeeded.Should().BeFalse();
        (await CommandAsync(CdcCommandOperation.Restart)).Succeeded.Should().BeFalse();
        (await _bindings.ExactMatchBindingAsync(_request.Binding))
            .State!.State.Should()
            .Be(CdcBindingState.IncidentLatched);
        _trace.Should().NotContain("start").And.NotContain("resume");
        A.CallTo(() => _connect.RestartAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._))
            .MustNotHaveHappened();
        _disposals.Should().Be(3);
        JsonSerializer.Serialize(result, CdcCommandHost.JsonOptions).Should().NotContain("private-source");
    }

    [TestCase("offset")]
    [TestCase("provider")]
    public async Task It_keeps_explicit_validate_observational_when_history_is_lost(string evidence)
    {
        LoseHistory(evidence);
        var before = ReadJournal();
        var result = await CommandAsync(CdcCommandOperation.Validate);
        result.Succeeded.Should().BeFalse();
        result
            .Data.Should()
            .BeOfType<CdcEstablishedValidationObservation>()
            .Which.Continuity.Should()
            .Be(CdcSourceHistoryContinuity.Lost);
        (await _bindings.ExactMatchBindingAsync(_request.Binding))
            .State!.State.Should()
            .Be(CdcBindingState.BindingPresent);
        _trace.Should().NotContain("stop").And.NotContain("start").And.NotContain("resume");
        ReadJournal().Should().BeEquivalentTo(before);
        _disposals.Should().Be(1);
    }

    [Test]
    public async Task It_starts_projection_after_locked_preflight_and_drains_queued_work_before_handoff()
    {
        _backlog = true;
        A.CallTo(() => _runtime.StartProcessingAsync(A<CancellationToken>._))
            .ReturnsLazily(async () =>
            {
                Trace("start");
                _stopped.Should().BeTrue();
                _trace.Should().Contain(["provider", "offset", "config", "brokers", "status"]);
                ReadJournal().Operations.Last().Effect.Should().Be(CdcWorkflowEffect.StopConnector);
                // Processing starts under the same exclusive session that authorized startup.
                await FluentActions
                    .Awaiting(async () =>
                    {
                        await using var competing = await _store.AcquireAsync(
                            TimeSpan.FromMilliseconds(30),
                            TimeSpan.FromMilliseconds(1),
                            default
                        );
                    })
                    .Should()
                    .ThrowAsync<CdcWorkflowStateException>()
                    .Where(e => e.Failure == CdcWorkflowStateFailure.LockTimeout);
                _backlog = false;
            });
        var result = await CommandAsync();
        result.Succeeded.Should().BeTrue(JsonSerializer.Serialize(result));
        result.Data.Should().BeOfType<CdcManagedLifecycleResult>().Which.Ready.Should().BeTrue();
        _trace.Count(t => t == "start").Should().Be(1);
        _trace
            .Skip(_trace.IndexOf("start") + 1)
            .TakeWhile(t => t != "resume")
            .Should()
            .Contain(["provider", "offset", "status"]);
        _trace.Count(t => t == "resume").Should().Be(1);
        _disposals.Should().Be(1);
        _barriers.Should().Be(0);
    }

    [Test]
    public async Task It_rechecks_history_after_processing_starts_before_resuming()
    {
        _onCall = name =>
        {
            if (name == "start")
            {
                _offsetState = CdcConnectOffsetState.Missing;
            }
        };
        var result = await CommandAsync();
        result.Succeeded.Should().BeFalse();
        var lifecycle = result.Data.Should().BeOfType<CdcManagedLifecycleResult>().Subject;
        lifecycle.Observation.IncidentPersistence.Should().Be(CdcIncidentPersistenceState.Persisted);
        lifecycle.Observation.Containment.Should().Be(CdcConnectorContainmentState.Stopped);
        _trace.Should().Contain("start").And.Contain("stop").And.NotContain("resume");
        _disposals.Should().Be(1);
    }

    [TestCase("running")]
    [TestCase("unavailable")]
    public async Task It_rejects_invalid_start_preflight_before_processing(string evidence)
    {
        if (evidence == "running")
        {
            _stopped = false;
        }
        else
        {
            A.CallTo(() =>
                    _connect.ReadOffsetEvidenceAsync(A<CdcDeploymentRequest>._, A<CancellationToken>._)
                )
                .Returns(
                    new CdcTransportResult<CdcConnectOffsetEvidence>.Unavailable(
                        new(CdcDeploymentComponent.Connect, CdcDeploymentFailure.Unavailable)
                    )
                );
        }
        var before = ReadJournal();
        (await CommandAsync()).Succeeded.Should().BeFalse();
        _trace.Should().NotContain("start").And.NotContain("resume").And.NotContain("stop");
        (await _bindings.ExactMatchBindingAsync(_request.Binding))
            .State!.State.Should()
            .Be(CdcBindingState.BindingPresent);
        ReadJournal().Should().BeEquivalentTo(before);
        _disposals.Should().Be(1);
    }

    [TestCase("offset")]
    [TestCase("start")]
    public async Task It_preserves_caller_cancellation_and_disposes_the_start_runtime(string boundary)
    {
        using var caller = new CancellationTokenSource();
        _onCall = name =>
        {
            if (name == boundary)
            {
                caller.Cancel();
                caller.Token.ThrowIfCancellationRequested();
            }
        };
        await FluentActions
            .Awaiting(() => CommandAsync(token: caller.Token))
            .Should()
            .ThrowAsync<OperationCanceledException>();
        _trace.Should().NotContain("resume");
        _disposals.Should().Be(boundary == "offset" ? 0 : 1);
        await using var session = await _store.AcquireAsync(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromMilliseconds(1),
            default
        );
    }
}
