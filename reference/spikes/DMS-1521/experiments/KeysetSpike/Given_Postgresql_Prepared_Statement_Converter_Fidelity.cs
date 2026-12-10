// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Fixtures;
using EdFi.DataManagementService.Tests.Integration.Fixtures;
using EdFi.DataManagementService.Tests.Integration.Postgresql;
using FluentAssertions;
using Npgsql;

namespace KeysetSpike;

/// <summary>
/// DMS-1694 converter-fidelity probe (spec step 4.2). Prepares real carrier-based hydration batches
/// through Npgsql with production's builder, executor, binding, and pool settings, then checks that
/// <see cref="PreparedStatementCoverage.Convert" /> reproduces every <c>pg_prepared_statements</c>
/// text exactly and that the expected keyset readers, shared fences included, are prepared once
/// under the expected parameter types on the replay's own backend.
/// </summary>
/// <remarks>
/// It needs a provisioned PostgreSQL database, so it is explicit: it runs only during the
/// separately authorized campaign setup, before R1. It starts no container; the integration base
/// leases a database on the server the environment already configures. Plan choice is not its
/// subject: generic-plan counts are reported, not asserted.
/// Before asserting anything it writes <see cref="PreparedProbeArtifact" /> for the case, to
/// <c>DMS1694_PROBE_ARTIFACTS</c> when set and to the test work directory otherwise, attaches it to
/// the test result, and first asserts that the file reproduces every observed text and hash.
/// </remarks>
[TestFixture]
[Explicit("DMS-1694 converter-fidelity probe; run only during the authorized campaign setup, before R1")]
[Category("DMS1694")]
public class Given_Postgresql_Prepared_Statement_Converter_Fidelity : PostgresqlApiIntegrationTestBase
{
    /// <summary>Enough executions for AutoPrepareMinUsages (3) to prepare every statement.</summary>
    private const int Executions = 5;

    private const string ArtifactDirectoryVariable = "DMS1694_PROBE_ARTIFACTS";

    private string _leased = null!;

    protected override FixtureKey Fixture => FixtureKey.AuthoritativeDs52;

    protected override async Task<string> LeaseDatabaseAsync(FixtureContext fixture) =>
        _leased = await base.LeaseDatabaseAsync(fixture);

    [TestCase("resource-query")]
    [TestCase("selected-page")]
    public async Task It_reproduces_every_prepared_statement_of_a_production_batch(string kind)
    {
        PageKeysetSpec keyset =
            kind == "resource-query" ? CoverageSamples.QueryKeyset() : CoverageSamples.SelectedPageKeyset();
        (string batch, IReadOnlyList<SpikeParameterSpec> parameters) = CoverageSamples.For(keyset);

        // The replay target is the runner's: Npgsql with NoResetOnClose, AutoPrepareMinUsages 3 and
        // MaxAutoPrepare 256. One sequential client reuses one physical connection.
        await using ReplayTarget target = new(PerfProvider.Postgresql, _leased);
        List<int> replayPids = [];
        List<string> executed = [];
        for (int execution = 0; execution < Executions; execution++)
        {
            await using DbConnection connection = await target.OpenAsync();
            replayPids.Add(((NpgsqlConnection)connection).ProcessID);
            await ConsistentHydrationExecutor.ExecuteAsync(
                sql =>
                {
                    executed.Add(sql);
                    DbCommand command = connection.CreateCommand();
                    command.CommandText = sql;
                    return command;
                },
                CoverageSamples.Plan,
                keyset,
                SqlDialect.Pgsql,
                CoverageSamples.Options,
                CancellationToken.None
            );
        }

        (_, IReadOnlyList<PreparedEntry> entries, int inspectingPid) =
            await KeysetSpikeRunner.PreparedStatementsAsync(target);

        PreparedCoverageVerdict? verdict = null;
        InvalidOperationException? evaluationError = null;
        try
        {
            verdict = PreparedStatementCoverage.Evaluate(
                batch,
                parameters,
                entries,
                inspectingPid,
                replayPids,
                Executions
            );
        }
        catch (InvalidOperationException exception)
        {
            evaluationError = exception;
        }

        string artifactPath = Path.Combine(
            Environment.GetEnvironmentVariable(ArtifactDirectoryVariable) is { Length: > 0 } directory
                ? directory
                : Path.Combine(TestContext.CurrentContext.WorkDirectory, "dms1694-probe"),
            $"prepared-probe-{kind}.json"
        );
        PreparedProbeArtifact.Write(
            artifactPath,
            PreparedProbeArtifact.Create(
                kind,
                batch,
                replayPids,
                inspectingPid,
                entries,
                verdict,
                evaluationError?.Message
            )
        );
        TestContext.AddTestAttachment(artifactPath, $"{kind} prepared entries and coverage verdict");
        await TestContext.Out.WriteLineAsync($"{kind} probe artifact: {artifactPath}");

        PreparedProbeArtifact
            .Verify(artifactPath, batch, entries)
            .Should()
            .BeEmpty("the artifact reproduces every observed statement text and hash");
        evaluationError.Should().BeNull("the converter accepts every statement of a production batch");

        executed
            .Should()
            .OnlyContain(sql => sql == batch, "production prepared the batch the converter is given");
        replayPids
            .Should()
            .HaveCount(Executions)
            .And.OnlyContain(
                pid => pid == inspectingPid,
                "the replay ran on one physical connection, which the inspection reads"
            );
        entries.Should().NotBeEmpty();
        entries.Should().OnlyContain(entry => entry.BackendPid == inspectingPid);

        IReadOnlyList<SpikePgsqlStatement> statements = SpikePgsqlPlanCapture.Split(batch);
        List<string> converted =
        [
            .. statements
                .Select(statement => PreparedStatementCoverage.Convert(statement.Sql).Text)
                .Distinct(StringComparer.Ordinal),
        ];
        List<string> observed = [.. entries.Select(entry => entry.Statement)];
        observed.Should().OnlyHaveUniqueItems("each distinct statement text is prepared once");
        observed
            .Should()
            .BeEquivalentTo(converted, "the converter reproduces every prepared statement exactly");

        IReadOnlyList<ExpectedReader> readers = PreparedStatementCoverage.ExpectedReaders(batch, parameters);
        int distinctReaderTexts = statements
            .Where(statement => CoverageSamples.IsReader(statement.Sql))
            .Select(statement => PreparedStatementCoverage.Convert(statement.Sql).Text)
            .Distinct(StringComparer.Ordinal)
            .Count();
        readers.Should().NotBeEmpty();
        readers.Should().HaveCount(distinctReaderTexts, "only byte-identical readers share one identity");
        foreach (ExpectedReader reader in readers)
        {
            entries
                .Where(entry => string.Equals(entry.Statement, reader.Text, StringComparison.Ordinal))
                .Should()
                .ContainSingle($"reader statement {reader.Statement} is prepared once")
                .Which.ParameterTypes.Should()
                .Equal(
                    reader.ParameterTypes,
                    $"reader statement {reader.Statement} binds production's types"
                );
        }

        verdict!
            .Reasons.Where(reason => !reason.StartsWith("No generic plan", StringComparison.Ordinal))
            .Should()
            .BeEmpty(
                "only plan choice, which this probe does not control, may keep the window from counting"
            );
    }
}
