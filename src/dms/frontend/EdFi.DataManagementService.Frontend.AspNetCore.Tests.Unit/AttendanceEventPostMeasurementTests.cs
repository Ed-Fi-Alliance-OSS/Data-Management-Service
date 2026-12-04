// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipelines;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.External.Interface;
using EdFi.DataManagementService.Core.Middleware;
using EdFi.DataManagementService.Core.Model;
using EdFi.DataManagementService.Core.Pipeline;
using EdFi.DataManagementService.Core.Profile;
using EdFi.DataManagementService.Core.Startup;
using FakeItEasy;
using FluentAssertions;
using Json.Schema;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using FrontendSettings = EdFi.DataManagementService.Frontend.AspNetCore.Configuration.AppSettings;

namespace EdFi.DataManagementService.Frontend.AspNetCore.Tests.Unit;

[TestFixture]
[NonParallelizable]
public class Given_The_Attendance_Event_Post
{
    private const string DmsPath = "ed-fi/studentSectionAttendanceEvents";
    private const int Warmup = 2000;
    private const int Iterations = 5000;

    [Test]
    public async Task It_exposes_one_unread_body_through_the_request_pipe_and_stream()
    {
        var http = new DefaultHttpContext();
        var reader = SetRequestBody(http.Request, [10, 20, 30]);
        try
        {
            var installedReader = http.Features.Get<IRequestBodyPipeFeature>()?.Reader;
            installedReader.Should().BeSameAs(reader);
            http.Request.BodyReader.Should().BeSameAs(reader);
            var read = await reader.ReadAsync();
            read.Buffer.ToArray().Should().Equal(10, 20, 30);
            reader.AdvanceTo(read.Buffer.GetPosition(1));

            byte[] remaining = new byte[2];
            await http.Request.Body.ReadExactlyAsync(remaining);
            remaining.Should().Equal(20, 30);
        }
        finally
        {
            await reader.CompleteAsync();
        }
    }

    [Test]
    [Explicit("Run eng/performance/dms-1732/run.sh in Release.")]
    public async Task It_measures_the_path_to_the_identifier_guard()
    {
        string inputs = Environment.GetEnvironmentVariable("DMS1732_INPUT_DIR")!;
        string schema = Environment.GetEnvironmentVariable("DMS1732_SCHEMA_DIR")!;
        byte[] canonical = await File.ReadAllBytesAsync(Path.Combine(inputs, "canonical.json"));
        byte[] mixed = await File.ReadAllBytesAsync(Path.Combine(inputs, "mixed.json"));
        ValidateInputs(schema, canonical, mixed);

        await using var host = CreateHost(schema);
        var api = host.Services.GetRequiredService<IApiService>();
        var options = host.Services.GetRequiredService<IOptions<FrontendSettings>>();
        host.Services.GetRequiredService<ILogger<ApiService>>().IsEnabled(LogLevel.Debug).Should().BeFalse();
        var boundary = InstallMeasurementBoundary((ApiService)api);

        await TestContext.Out.WriteLineAsync(
            $"runtime={Environment.Version}, serverGC={System.Runtime.GCSettings.IsServerGC}"
        );
        await Measure("canonical", canonical, 0, Warmup);
        await Measure("mixed", mixed, 0, Warmup);
        for (int run = 1; run <= 6; run++)
        {
            if (run % 2 == 1)
            {
                await Measure("canonical", canonical, run, Iterations);
                await Measure("mixed", mixed, run, Iterations);
            }
            else
            {
                await Measure("mixed", mixed, run, Iterations);
                await Measure("canonical", canonical, run, Iterations);
            }
        }

        async Task Measure(string spelling, byte[] bytes, int run, int count)
        {
            long totalTicks = 0;
            long totalBytes = 0;
            for (int i = 0; i < count; i++)
            {
                var http = new DefaultHttpContext
                {
                    RequestServices = host.Services,
                    TraceIdentifier = "attendance",
                };
                http.Request.Method = HttpMethods.Post;
                http.Request.Path = "/data/" + DmsPath;
                http.Request.ContentType = "application/json";
                http.Request.ContentLength = bytes.Length;
                var reader = SetRequestBody(http.Request, bytes);

                try
                {
                    boundary.Reached = false;
                    long startBytes = GC.GetTotalAllocatedBytes(precise: true);
                    long startTicks = Stopwatch.GetTimestamp();
                    var response = await AspNetCoreFrontend.Upsert(http, api, DmsPath, options);
                    if (!boundary.Reached)
                    {
                        throw new InvalidOperationException(
                            $"Request stopped before the ID guard: {((IStatusCodeHttpResult)response).StatusCode}."
                        );
                    }

                    totalTicks += boundary.EndTicks - startTicks;
                    totalBytes += boundary.EndBytes - startBytes;
                }
                finally
                {
                    await reader.CompleteAsync();
                }
            }
            if (run > 0)
            {
                double us = 1_000_000d * totalTicks / Stopwatch.Frequency / count;
                await TestContext.Out.WriteLineAsync(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{run},{spelling},{count},{us:F3},{(double)totalBytes / count:F2}"
                    )
                );
            }
        }
    }

    private sealed record RequestBodyPipeFeature(PipeReader Reader) : IRequestBodyPipeFeature;

    private static PipeReader SetRequestBody(HttpRequest request, byte[] bytes)
    {
        var reader = PipeReader.Create(new ReadOnlySequence<byte>(bytes));
        request.Body = reader.AsStream(leaveOpen: true);
        request.HttpContext.Features.Set<IRequestBodyPipeFeature>(new RequestBodyPipeFeature(reader));
        return reader;
    }

    private static void ValidateInputs(string schema, byte[] canonical, byte[] mixed)
    {
        using var schemaStream = File.OpenRead(Path.Combine(schema, "ApiSchema.json"));
        var resource = JsonNode.Parse(schemaStream)!["projectSchema"]!["resourceSchemas"]![
            "studentSectionAttendanceEvents"
        ]!;
        var insert = JsonSchema.FromText(resource["jsonSchemaForInsert"]!.ToJsonString());
        insert
            .Evaluate(JsonNode.Parse(canonical), new EvaluationOptions { RequireFormatValidation = true })
            .IsValid.Should()
            .BeTrue();

        canonical.Should().NotEqual(mixed);
        var expected = new Utf8JsonReader(canonical);
        var actual = new Utf8JsonReader(mixed);
        while (expected.Read())
        {
            actual.Read().Should().BeTrue();
            actual.TokenType.Should().Be(expected.TokenType);
            if (expected.TokenType == JsonTokenType.PropertyName)
            {
                string.Equals(actual.GetString(), expected.GetString(), StringComparison.OrdinalIgnoreCase)
                    .Should()
                    .BeTrue();
            }
            else
            {
                actual.ValueSpan.SequenceEqual(expected.ValueSpan).Should().BeTrue();
            }
        }
        actual.Read().Should().BeFalse();
    }

    private static WebApplicationFactory<Program> CreateHost(string schema) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration(
                (_, config) =>
                    config.AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["AppSettings:ApiSchema:UseCustomPath"] = "true",
                            ["AppSettings:ApiSchema:Path"] = schema,
                            ["AppSettings:MaskRequestBodyInLogs"] = "true",
                            ["AppSettings:StartupStatusFilePath"] = Path.Combine(schema, "status.json"),
                            ["Serilog:MinimumLevel:Default"] = "Warning",
                        }
                    )
            );
            builder.ConfigureServices(services =>
            {
                TestMockHelper.AddEssentialMocks(services);
                // The measured pipeline has no database target.
                services.Remove(
                    services.Single(d => d.ImplementationType == typeof(ValidateStartupInstancesTask))
                );
                services.AddSingleton<IApplicationContextProvider, ApplicationProvider>();
                var cms = A.Fake<IProfileCmsProvider>();
                A.CallTo(() => cms.GetApplicationProfileInfoAsync(1, null))
                    .Returns(Task.FromResult<ApplicationProfileInfo?>(null));
                services.AddSingleton(cms);
            });
        });

    private static GuardBoundary InstallMeasurementBoundary(ApiService api)
    {
        // Take the configured instances from this host's real upsert pipeline so the
        // comparison automatically includes any body middleware inserted before the ID guard.
        const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
        var pipeline =
            (Lazy<PipelineProvider>)typeof(ApiService).GetField("_upsertSteps", fields)!.GetValue(api)!;
        var list = typeof(PipelineProvider)
            .GetFields(fields)
            .Single(f => f.FieldType == typeof(List<IPipelineStep>));
        var steps = (List<IPipelineStep>)list.GetValue(pipeline.Value)!;
        var guard = steps.Single(s => s is RejectResourceIdentifierMiddleware);
        int start = steps.FindIndex(s => s is ValidateContentTypeMiddleware);
        var body = steps.GetRange(start, steps.IndexOf(guard) - start);
        body.Should().ContainSingle(s => s is ProfileResolutionMiddleware);
        var boundary = new GuardBoundary();
        var schemaSteps = steps
            .Where(s => s is ParsePathMiddleware or ProvideApiSchemaMiddleware or ValidateEndpointMiddleware)
            .ToList();
        steps.Clear();
        steps.AddRange(schemaSteps);
        steps.AddRange(body);
        steps.Add(boundary);
        TestContext.Out.WriteLine(string.Join(" -> ", steps.Select(s => s.GetType().Name)));
        return boundary;
    }

    private sealed class GuardBoundary : IPipelineStep
    {
        private static readonly FrontendResponse Success = new(204, null, []);

        public bool Reached { get; set; }
        public long EndTicks { get; private set; }
        public long EndBytes { get; private set; }

        public Task Execute(RequestInfo requestInfo, Func<Task> next)
        {
            EndTicks = Stopwatch.GetTimestamp();
            EndBytes = GC.GetTotalAllocatedBytes(precise: true);
            Reached = true;
            requestInfo.FrontendResponse = Success;
            return Task.CompletedTask;
        }
    }

    private sealed class ApplicationProvider : IApplicationContextProvider
    {
        private static readonly Task<ApplicationContextResult> Result =
            Task.FromResult<ApplicationContextResult>(
                new ApplicationContextResult.Success(new(1, 1, "attendance", Guid.Empty, [1], null, []))
            );

        public Task<ApplicationContextResult> GetApplicationByClientIdAsync(
            string clientId,
            string? tenant,
            CancellationToken cancellationToken = default
        ) => Result;

        public Task<ApplicationContextResult> ReloadApplicationByClientIdAsync(
            string clientId,
            string? tenant,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();
    }
}
