// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Core.Profile;
using EdFi.DataManagementService.Tests.Integration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using ProfileSpike.Corpus;
using Serilog;
using Serilog.Extensions.Logging;

namespace ProfileSpike.Runner;

/// <summary>
/// What the dialect fixtures share: choosing the corpus, building its DDL, wiring the host doubles,
/// and running the controls and the cases.
/// </summary>
/// <remarks>
/// Environment variables:
/// <list type="bullet">
/// <item><c>DMS1761_CORPUS</c>: replay this corpus directory instead of generating one.</item>
/// <item><c>DMS1761_RESULTS</c>: where to write results; defaults under the test work directory.</item>
/// <item><c>DMS1761_CASE_FILTER</c>: a regular expression a case id must match.</item>
/// <item><c>DMS1761_SAMPLE</c>: run one case in N, chosen by the case id's hash.</item>
/// <item><c>DMS1761_CASE_LIMIT</c>: stop after this many cases.</item>
/// <item><c>DMS1761_MAX_SETUP_ERRORS</c>: setup errors a healthy run may have; default 0.</item>
/// </list>
/// </remarks>
public static class CorpusRun
{
    public static CorpusFiles PrepareCorpus()
    {
        string? frozen = Environment.GetEnvironmentVariable("DMS1761_CORPUS");
        if (!string.IsNullOrWhiteSpace(frozen))
        {
            return CorpusFiles.Load(frozen);
        }

        string directory = Path.Combine(Path.GetTempPath(), "dms-1761-corpus", Guid.NewGuid().ToString("N"));
        CorpusWriter.Write(directory);
        return CorpusFiles.Load(directory);
    }

    public static string Signature(CorpusFiles corpus) => $"dms1761-{corpus.Sha256[..16]}";

    public static string Ddl(CorpusFiles corpus, SqlDialect dialect)
    {
        EffectiveSchemaSet schemaSet = EffectiveSchemaFixtureLoader.LoadFromFixtureDirectory(
            corpus.Directory
        );
        (_, string ddl) = DdlPipelineHelpers.BuildDdlForDialect(schemaSet, dialect, strict: true);
        return ddl;
    }

    public static IReadOnlyDictionary<string, string> HostSettings(CorpusFiles corpus) =>
        new Dictionary<string, string>
        {
            ["AppSettings:ApiSchema:Path"] = corpus.Directory,
            // A run can deliberately trigger many backend failures. Keep later cases reaching DMS.
            ["CircuitBreaker:MinimumThroughput"] = int.MaxValue.ToString(CultureInfo.InvariantCulture),
        };

    public static void RegisterDoubles(
        IServiceCollection services,
        CorpusFiles corpus,
        ExceptionCapture capture
    )
    {
        services.RemoveAll<IProfileCmsProvider>();
        services.AddSingleton<IProfileCmsProvider>(new CorpusProfileCmsProvider(corpus));

        Serilog.Core.Logger logger = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Sink(capture)
            .CreateLogger();
        services.AddSingleton<ILoggerProvider>(new SerilogLoggerProvider(logger, dispose: true));
    }

    public static async Task ExecuteAsync(
        ApiIntegrationHarness harness,
        CorpusFiles corpus,
        ExceptionCapture capture,
        string dialect
    )
    {
        List<CorpusCase> selected = Select(corpus.Cases);
        Assert.That(selected, Is.Not.Empty, "No generated cases matched the selection.");
        await TestContext.Progress.WriteLineAsync($"Corpus: {corpus.Directory}");
        HttpClient http = harness.HttpClient;

        var seedClock = Stopwatch.StartNew();
        foreach (JsonObject seed in corpus.Seed["requests"]!.AsArray().Cast<JsonObject>())
        {
            (HttpStatusCode status, string body, _) = await CaseRunner.SendAsync(
                http,
                HttpMethod.Post,
                seed["path"]!.GetValue<string>(),
                seed["body"]!.AsObject(),
                CaseRunner.PlainJson
            );
            if (status is not (HttpStatusCode.Created or HttpStatusCode.OK))
            {
                Assert.Fail($"Seeding {seed["path"]} answered {(int)status}: {body}");
            }
        }
        seedClock.Stop();

        List<CaseResult> controls = await RunControlsAsync(http, capture, corpus);

        var results = new List<CaseResult>(selected.Count);
        var caseClock = Stopwatch.StartNew();
        foreach (CorpusCase corpusCase in selected)
        {
            results.Add(await CaseRunner.RunAsync(http, capture, corpusCase));
            if (results.Count % 250 == 0)
            {
                await TestContext.Progress.WriteLineAsync(
                    $"{dialect}: {results.Count}/{selected.Count} cases, {caseClock.Elapsed.TotalSeconds:F0} s"
                );
            }
        }
        caseClock.Stop();

        string revision = Revision();
        string resultsDirectory = Environment.GetEnvironmentVariable("DMS1761_RESULTS")
            is { Length: > 0 } configured
            ? Path.Combine(configured, dialect)
            : Path.Combine(TestContext.CurrentContext.WorkDirectory, "dms-1761-results", dialect);
        string markdown = RunReport.Write(
            resultsDirectory,
            dialect,
            revision,
            corpus,
            results,
            controls,
            seedClock.Elapsed,
            caseClock.Elapsed
        );
        int findings = results.Count(result => result.Outcome != Outcome.Pass);
        await TestContext.Progress.WriteLineAsync(
            $"{dialect}: {findings} of {results.Count} cases did not pass. See {Path.Combine(resultsDirectory, "summary.md")}"
        );
        await TestContext.Out.WriteLineAsync(markdown);

        // Green means the harness is healthy, not that DMS is free of findings.
        int maxSetupErrors = int.TryParse(
            Environment.GetEnvironmentVariable("DMS1761_MAX_SETUP_ERRORS"),
            out int budget
        )
            ? budget
            : 0;
        Assert.Multiple(() =>
        {
            Assert.That(
                controls[0].Outcome,
                Is.EqualTo(Outcome.HiddenLost),
                "An unprofiled write must trip the hidden-data oracle."
            );
            Assert.That(
                controls[1].Outcome,
                Is.EqualTo(Outcome.NotExercised),
                "An update without its marker change must be reported as not exercised."
            );
            Assert.That(
                controls[2].Outcome == Outcome.HiddenLost
                    && controls[2].Failures.Any(failure => failure.Kind == "present")
                    && controls[2].Failures.All(failure => failure.Origin == "hidden"),
                Is.True,
                "An unprofiled write must trip the kept-item expectation for the item the filter hides."
            );
            Assert.That(
                results.Count(result => result.Outcome == Outcome.SetupError),
                Is.LessThanOrEqualTo(maxSetupErrors),
                "Setup errors over budget."
            );
        });
    }

    /// <summary>
    /// Three controls on documents of their own. The hidden-data control sends a profile's visible
    /// projection without the profile, which deletes the hidden item members, so the oracle must
    /// fire. The hidden-item control does the same under a profile whose only hidden data is the
    /// item its filter hides, so the kept-item expectation alone must fire. The marker control
    /// sends the profiled update with the stored marker, so the run must report that nothing
    /// reached storage.
    /// </summary>
    private static async Task<List<CaseResult>> RunControlsAsync(
        HttpClient http,
        ExceptionCapture capture,
        CorpusFiles corpus
    )
    {
        CorpusCase source = corpus.Cases.First(corpusCase =>
            corpusCase.Factors["profile"]!.GetValue<string>() == "item-exclude"
            && corpusCase.Factors["stored"]!.GetValue<string>() == "full"
            && corpusCase.Factors["operation"]!.GetValue<string>() == "resend"
        );

        CaseResult hidden = await CaseRunner.RunAsync(
            http,
            capture,
            source with
            {
                CaseId = $"control-hidden:{source.CaseId}",
                Method = "PUT",
            },
            documentKey: "control-hidden",
            contentType: CaseRunner.PlainJson
        );
        CaseResult marker = await CaseRunner.RunAsync(
            http,
            capture,
            source with
            {
                CaseId = $"control-marker:{source.CaseId}",
                Method = "PUT",
            },
            documentKey: "control-marker",
            marker: source.Stored["marker"]!.GetValue<string>()
        );
        CorpusCase filtered = corpus.Cases.First(corpusCase =>
            corpusCase.Factors["profile"]!.GetValue<string>() == "filter"
            && corpusCase.Factors["stored"]!.GetValue<string>() == "full"
            && corpusCase.Factors["operation"]!.GetValue<string>() == "resend"
        );
        CaseResult hiddenItem = await CaseRunner.RunAsync(
            http,
            capture,
            filtered with
            {
                CaseId = $"control-hidden-item:{filtered.CaseId}",
                Method = "PUT",
            },
            documentKey: "control-hidden-item",
            contentType: CaseRunner.PlainJson
        );
        return [hidden, marker, hiddenItem];
    }

    private static List<CorpusCase> Select(IReadOnlyList<CorpusCase> cases)
    {
        IEnumerable<CorpusCase> selected = cases;
        if (Environment.GetEnvironmentVariable("DMS1761_CASE_FILTER") is { Length: > 0 } filter)
        {
            var regex = new Regex(filter, RegexOptions.CultureInvariant);
            selected = selected.Where(corpusCase => regex.IsMatch(corpusCase.CaseId));
        }
        if (int.TryParse(Environment.GetEnvironmentVariable("DMS1761_SAMPLE"), out int stride) && stride > 1)
        {
            selected = selected.Where(corpusCase =>
                Convert.ToUInt32(CaseGenerator.Sha256Hex(corpusCase.CaseId)[..8], 16) % (uint)stride == 0
            );
        }
        if (
            int.TryParse(Environment.GetEnvironmentVariable("DMS1761_CASE_LIMIT"), out int limit)
            && limit > 0
        )
        {
            selected = selected.Take(limit);
        }
        return [.. selected];
    }

    private static string Revision()
    {
        try
        {
            using var process = Process.Start(
                new ProcessStartInfo("git", "rev-parse HEAD")
                {
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    WorkingDirectory = FixturePathResolver.FindRepositoryRoot(AppContext.BaseDirectory),
                }
            )!;
            string output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            return output.Length > 0 ? output : "unknown";
        }
        catch (Exception exception)
            when (exception
                    is InvalidOperationException
                        or System.ComponentModel.Win32Exception
                        or DirectoryNotFoundException
            )
        {
            return "unknown";
        }
    }
}
