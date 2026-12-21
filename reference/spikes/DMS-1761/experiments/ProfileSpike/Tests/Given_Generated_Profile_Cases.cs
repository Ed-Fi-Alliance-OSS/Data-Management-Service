// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Tests.Integration.Common;
using EdFi.DataManagementService.Core.Security;
using EdFi.DataManagementService.Tests.Integration.Fixtures;
using EdFi.DataManagementService.Tests.Integration.Mssql;
using EdFi.DataManagementService.Tests.Integration.Postgresql;
using Microsoft.Extensions.DependencyInjection;
using ProfileSpike.Runner;

namespace ProfileSpike.Tests;

/// <summary>
/// Runs the generated cases through the in-process DMS host on PostgreSQL. The harness boots its
/// host for a small existing fixture, and this class points the host at the corpus schema, leases
/// the database from a baseline built from that same schema, and serves the corpus profiles and
/// claims. One host and one database serve every case; each case writes its own document.
/// </summary>
[TestFixture]
[Explicit("DMS-1761 spike")]
[Category("Dms1761Spike")]
public class Given_Postgresql_Generated_Profile_Cases : PostgresqlApiIntegrationTestBase
{
    private readonly ExceptionCapture _capture = new();
    private CorpusFiles _corpus = null!;
    private PostgresqlGeneratedDdlBaselineDatabase? _baseline;
    private PostgresqlGeneratedDdlTestDatabase? _database;

    protected override FixtureKey Fixture => FixtureKey.ProfileRootOnlyMerge;

    protected override IReadOnlyDictionary<string, string> AdditionalHostSettings =>
        CorpusRun.HostSettings(_corpus);

    [OneTimeSetUp]
    public void PrepareCorpus() => _corpus = CorpusRun.PrepareCorpus();

    [OneTimeTearDown]
    public async Task DisposeBaseline()
    {
        if (_baseline is not null)
        {
            await _baseline.DisposeAsync();
        }
    }

    protected override IClaimSetProvider CreateClaimSetProvider(FixtureContext fixture) =>
        new CorpusClaimSetProvider(_corpus);

    protected override void ConfigureAdditionalServices(IServiceCollection services) =>
        CorpusRun.RegisterDoubles(services, _corpus, _capture);

    protected override async Task<string> LeaseDatabaseAsync(FixtureContext fixture)
    {
        _baseline ??= await PostgresqlGeneratedDdlBaselineDatabase.CreateAsync(
            CorpusRun.Signature(_corpus),
            CorpusRun.Ddl(_corpus, SqlDialect.Pgsql)
        );
        _database = await _baseline.CreateIsolatedDatabaseAsync();
        return _database.ConnectionString;
    }

    protected override async Task ReleaseDatabaseAsync(string leasedConnectionString)
    {
        if (_database is not null)
        {
            await _database.DisposeAsync();
            _database = null;
        }
    }

    [Test]
    public Task It_runs_the_generated_cases() =>
        CorpusRun.ExecuteAsync(Harness, _corpus, _capture, "postgresql");
}

/// <summary>The same run on SQL Server.</summary>
[TestFixture]
[Explicit("DMS-1761 spike")]
[Category("Dms1761Spike")]
public class Given_Mssql_Generated_Profile_Cases : MssqlApiIntegrationTestBase
{
    private readonly ExceptionCapture _capture = new();
    private CorpusFiles _corpus = null!;
    private IMssqlGeneratedDdlBaselineDatabase? _baseline;
    private IMssqlGeneratedDdlBaselineLease? _lease;

    protected override FixtureKey Fixture => FixtureKey.ProfileRootOnlyMerge;

    protected override IReadOnlyDictionary<string, string> AdditionalHostSettings =>
        CorpusRun.HostSettings(_corpus);

    [OneTimeSetUp]
    public void PrepareCorpus() => _corpus = CorpusRun.PrepareCorpus();

    [OneTimeTearDown]
    public async Task DisposeBaseline()
    {
        if (_baseline is not null)
        {
            await _baseline.DisposeAsync();
        }
    }

    protected override IClaimSetProvider CreateClaimSetProvider(FixtureContext fixture) =>
        new CorpusClaimSetProvider(_corpus);

    protected override void ConfigureAdditionalServices(IServiceCollection services) =>
        CorpusRun.RegisterDoubles(services, _corpus, _capture);

    protected override async Task<string> LeaseDatabaseAsync(FixtureContext fixture)
    {
        _baseline ??= await MssqlGeneratedDdlBaselineDatabaseFactory.CreateAsync(
            CorpusRun.Signature(_corpus),
            CorpusRun.Ddl(_corpus, SqlDialect.Mssql)
        );
        _lease = await _baseline.AcquireRestoredDatabaseAsync();
        return _lease.Database.ConnectionString;
    }

    protected override async Task ReleaseDatabaseAsync(string leasedConnectionString)
    {
        if (_lease is not null)
        {
            await _lease.DisposeAsync();
            _lease = null;
        }
    }

    [Test]
    public Task It_runs_the_generated_cases() => CorpusRun.ExecuteAsync(Harness, _corpus, _capture, "mssql");
}
