// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using EdFi.DmsConfigurationService.Backend.Deploy;
using FluentAssertions;
using Npgsql;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture(DatabaseProvider.Postgresql)]
[TestFixture(DatabaseProvider.Mssql)]
[NonParallelizable]
internal class Given_a_pending_cms_upgrade(DatabaseProvider provider)
{
    private readonly CmsTestDatabase _cms = new(provider);
    private readonly ConnectedDatabaseInspector _inspector = new(
        (connection, db) => CmsJournal.Inspect(connection, db.Provider)
    );

    [SetUp]
    public void CreateSource()
    {
        _cms.Create(provider == DatabaseProvider.Mssql ? "COLLATE Latin1_General_100_CS_AS" : "");
        _cms.DeployThrough(CmsTestDatabase.BaselineEnd);
    }

    [TearDown]
    public void DropDatabase() => _cms.Dispose();

    private string[] Journal() =>
        _cms
            .Connection.Query<string>($"SELECT ScriptName FROM {_cms.JournalTable} ORDER BY ScriptName")
            .ToArray();

    private void RegisterClientAndStore()
    {
        _cms.Connection.Execute(
            """
            INSERT INTO dmscs."Vendor" ("Company") VALUES ('Pilot');
            INSERT INTO dmscs."Application" ("VendorId", "ApplicationName", "ClaimSetName")
                SELECT "Id", 'Pilot app', 'District' FROM dmscs."Vendor" WHERE "Company" = 'Pilot';
            INSERT INTO dmscs."ApiClient" ("ApplicationId", "Name", "ClientId", "ClientUuid", "IsApproved")
                SELECT "Id", 'Operator', @clientId, @uuid, @approved FROM dmscs."Application" WHERE "ApplicationName" = 'Pilot app';
            INSERT INTO dmscs."Tenant" ("Name") VALUES ('District');
            INSERT INTO dmscs."DataStore" ("TenantId", "Name", "Provider", "DataStoreType", "ConnectionString")
                SELECT "Id", ' District Primary ', @provider, 'SQL', @primary FROM dmscs."Tenant" WHERE "Name" = 'District';
            INSERT INTO dmscs."DataStoreDerivative" ("DataStoreId", "DerivativeType", "ConnectionString")
                SELECT "Id", 'Snapshot', @snapshot FROM dmscs."DataStore" WHERE "Name" = ' District Primary ';
            INSERT INTO dmscs."ApiClientDataStore" ("ApiClientId", "DataStoreId")
                SELECT c."Id", d."Id" FROM dmscs."ApiClient" c CROSS JOIN dmscs."DataStore" d
                WHERE c."ClientId" = @clientId AND d."Name" = ' District Primary ';
            """,
            new
            {
                clientId = Guid.NewGuid().ToString(),
                uuid = Guid.NewGuid(),
                approved = true,
                provider = provider.ToString(),
                primary = RandomNumberGenerator.GetBytes(48),
                snapshot = RandomNumberGenerator.GetBytes(64),
            }
        );
    }

    private string RegistrationDigest()
    {
        object registration = _cms.Connection.QuerySingle(
            """
            SELECT d."Id", d."Name", d."TenantId", d."Provider", d."DataStoreType", d."CreatedAt",
                   d."ConnectionString", r."Id" AS DerivativeId, r."DerivativeType",
                   r."ConnectionString" AS DerivativeConnection, c."ClientId", c."ClientUuid",
                   c."Name" AS ClientName, c."IsApproved", c."ApplicationId",
                   a."ApiClientId", a."DataStoreId", a."CreatedAt" AS AssignmentCreatedAt
            FROM dmscs."ApiClientDataStore" a
            JOIN dmscs."DataStore" d ON d."Id" = a."DataStoreId"
            JOIN dmscs."DataStoreDerivative" r ON r."DataStoreId" = d."Id"
            JOIN dmscs."ApiClient" c ON c."Id" = a."ApiClientId"
            """
        );
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(registration)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void It_journals_pending_scripts_preserves_registrations_and_skips_the_deployer_on_rerun(
        bool replay
    )
    {
        RegisterClientAndStore();
        if (replay)
        {
            _cms.DeployThrough(CmsJournal.Uniqueness);
            _cms.DeleteJournal(CmsJournal.Uniqueness);
        }

        var before = RegistrationDigest();
        var sourceJournal = Journal();
        int deployments = 0;
        var writer = new CmsUpgrade(
            db =>
            {
                deployments++;
                return CmsUpgrade.Deploy(db);
            },
            _inspector.Inspect
        );
        using var output = new StringWriter();
        using var error = new StringWriter();
        var preflight = new SelectionPreflight(output, _inspector.Inspect, pending =>
            UpgradeCommand.ApplyPending(pending, output, error, writer.Apply, _ =>
                throw new AssertionException("Unexpected primary.")
            )
        );
        var selection = new UpgradeSelection(_cms.Selection, []);

        preflight.Run(UpgradeMode.DryRun, selection).Should().Be(0);
        deployments.Should().Be(0);
        Journal().Should().Equal(sourceJournal);
        RegistrationDigest().Should().Be(before);

        preflight.Run(UpgradeMode.Apply, selection).Should().Be(0, "{0}", error);
        deployments.Should().Be(1);
        output.ToString().Should().Contain("cms [Target]");
        var targetJournal = Journal();
        targetJournal.Should().BeEquivalentTo(CmsJournal.DeployableResourceNames(provider));
        RegistrationDigest().Should().Be(before);

        foreach (var mode in new[] { UpgradeMode.DryRun, UpgradeMode.Apply })
        {
            output.GetStringBuilder().Clear();
            preflight.Run(mode, selection).Should().Be(0);
            output.ToString().Should().Contain("cms [Target]").And.NotContain("[Pending]");
            deployments.Should().Be(1);
            Journal().Should().Equal(targetJournal);
            RegistrationDigest().Should().Be(before);
        }
    }

    [TestCase("deployer failure")]
    [TestCase("connection setup failure")]
    [TestCase("incomplete journal")]
    [TestCase("catalog drift")]
    public void It_stops_at_the_cms_boundary_before_a_primary_write(string scenario)
    {
        const string privateValue = "private_deployment_detail";
        if (scenario == "deployer failure")
        {
            // Force a real DbUp journal failure whose provider diagnostic contains a private value.
            _cms.Connection.Execute(
                $"ALTER TABLE {_cms.JournalTable} ADD CONSTRAINT {privateValue} CHECK (ScriptName NOT LIKE '%0039%')"
            );
        }

        var events = new List<string>();
        var writer = new CmsUpgrade(
            db =>
            {
                events.Add("deploy");
                if (scenario == "connection setup failure")
                {
                    return CmsUpgrade.Deploy(new(db.Label, db.Provider, $"{privateValue}=invalid"));
                }
                if (scenario == "incomplete journal")
                {
                    return new DatabaseDeployResult.DatabaseDeploySuccess();
                }

                var result = CmsUpgrade.Deploy(db);
                if (scenario == "catalog drift")
                {
                    _cms.Connection.Execute(
                        """ALTER TABLE dmscs."EducationOrganizationSnapshot" DROP CONSTRAINT "CK_EducationOrganizationSnapshot_Generation" """
                    );
                }
                return result;
            },
            db =>
            {
                events.Add("verify");
                return _inspector.Inspect(db);
            }
        );

        using var output = new StringWriter();
        using var error = new StringWriter();
        using var providerOutput = new StringWriter();
        var originalOut = Console.Out;
        var originalError = Console.Error;
        var primary = new DatabaseSelection("district", DatabaseProvider.Mssql, "", "ds-5.2");
        var preflight = new SelectionPreflight(
            output,
            db =>
            {
                events.Add(db.Label);
                return db == primary ? new(UpgradeState.Pending, "cache") : _inspector.Inspect(db);
            },
            pending => UpgradeCommand.ApplyPending(pending, output, error, writer.Apply, _ =>
                {
                    events.Add("primary write");
                    return new(UpgradeState.Target, "converted");
                })
        );

        int exit;
        try
        {
            Console.SetOut(providerOutput);
            Console.SetError(providerOutput);
            exit = preflight.Run(UpgradeMode.Apply, new(_cms.Selection, [primary]));
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
        exit.Should().Be(1);
        IEnumerable<string> expected = scenario is "catalog drift" or "incomplete journal"
            ? ["cms", "district", "deploy", "verify"]
            : ["cms", "district", "deploy"];
        events.Should().Equal(expected);
        var code =
            provider == DatabaseProvider.Postgresql ? "PostgreSQL SQLSTATE 23514" : "SQL Server error 547";
        var reason = scenario switch
        {
            "deployer failure" =>
                $"The CMS database deployer failed. {code}. Script: {_cms.Prefix}{CmsJournal.NameKey}.{Environment.NewLine}",
            "connection setup failure" => $"The CMS database deployer failed.{Environment.NewLine}",
            "incomplete journal" => "Pending CMS scripts",
            "catalog drift" => "CK_EducationOrganizationSnapshot_Generation",
            _ => throw new AssertionException("Unknown test scenario."),
        };
        error
            .ToString()
            .Should()
            .Contain("cms [Stopped]")
            .And.Contain(reason)
            .And.NotContain(privateValue)
            .And.Contain($"Completed in this apply: none{Environment.NewLine}")
            .And.Contain($"Still pending after the stopped database: district{Environment.NewLine}")
            .And.Contain("Keep services offline and rerun dry-run over the whole selection.");
        output.ToString().Should().Contain("district [Pending]").And.NotContain(privateValue);
        providerOutput.ToString().Should().BeEmpty();
    }
}

[TestFixture]
internal class Given_a_cms_deployer_exception_with_an_unrecognized_script
{
    [TestCase("23514", " PostgreSQL SQLSTATE 23514.")]
    [TestCase("42P01", " PostgreSQL SQLSTATE 42P01.")]
    [TestCase("42p01", "")]
    [TestCase("42P0\u0661", "")]
    [TestCase("42P0\n", "")]
    [TestCase("42P0", "")]
    [TestCase("private_invalid_code", "")]
    public void It_reports_only_a_valid_provider_code(string sqlState, string expectedDetail)
    {
        var providerError = new PostgresException("private message", "ERROR", "ERROR", sqlState);
        var failure = new InvalidOperationException("private wrapper", providerError);
        failure.Data["Error occurred in script: "] = $"private.{CmsJournal.NameKey}";
        failure.Data["private field"] = "private value";
        var writer = new CmsUpgrade(
            _ => throw failure,
            _ => throw new AssertionException("Unexpected verification.")
        );

        var result = writer.Apply(new("cms", DatabaseProvider.Postgresql, "private connection"));

        result.State.Should().Be(UpgradeState.Blocked);
        result.Detail.Should().Be($"The CMS database deployer failed.{expectedDetail}");
    }
}
