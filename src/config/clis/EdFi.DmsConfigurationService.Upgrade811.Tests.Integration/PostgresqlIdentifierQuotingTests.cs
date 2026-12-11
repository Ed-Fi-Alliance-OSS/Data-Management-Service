// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using Dapper;
using FluentAssertions;
using Npgsql;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture]
internal class Given_a_postgresql_role_that_quotes_all_identifiers
{
    [TestCase(true)]
    [TestCase(false)]
    public void It_requires_the_connection_override_before_any_database_is_upgraded(bool cmsInheritsDefault)
    {
        using var cms = new CmsTestDatabase(DatabaseProvider.Postgresql);
        cms.Create();
        cms.DeployThrough(CmsTestDatabase.BaselineEnd);
        using var primary = new DmsTestDatabase(DatabaseProvider.Postgresql);
        primary.CreateEmpty("district", "ds-5.2-tpdm-sample-homograph");
        primary.Provision("target");

        foreach (var connection in new[] { cms.Connection, primary.Connection })
        {
            connection.Execute(
                $"ALTER ROLE CURRENT_USER IN DATABASE {connection.Database} SET quote_all_identifiers = on"
            );
        }
        // Check the effective setting on the separate connection DbUp uses to write its journal.
        cms.Connection.Execute(
            $"ALTER TABLE {cms.JournalTable} ADD CHECK (current_setting('quote_all_identifiers') = 'off')"
        );

        var journal = $"SELECT ScriptName FROM {cms.JournalTable} ORDER BY ScriptName";
        var before = cms.Connection.Query<string>(journal).ToArray();
        const string years = """SELECT count(*) FROM edfi."SchoolYearType" """;
        var selection = new UpgradeSelection(
            ConnectionOptions(cms.Selection, overrideQuoting: !cmsInheritsDefault),
            [ConnectionOptions(primary.Primary, overrideQuoting: cmsInheritsDefault)]
        );
        foreach (var mode in new[] { UpgradeMode.DryRun, UpgradeMode.Apply })
        {
            var output = Run(selection, mode, 1);
            output
                .Should()
                .Contain(cmsInheritsDefault ? "cms [Blocked]" : "district [Blocked]")
                .And.Contain("Options=-c quote_all_identifiers=off")
                .And.Contain(cmsInheritsDefault ? "district [Pending]" : "cms [Pending]");
            cms.Connection.Query<string>(journal).Should().Equal(before);
            primary.Connection.ExecuteScalar<int>(years).Should().Be(0);
        }

        var corrected = new UpgradeSelection(
            ConnectionOptions(cms.Selection, overrideQuoting: true),
            [ConnectionOptions(primary.Primary, overrideQuoting: true)]
        );
        Run(corrected, UpgradeMode.DryRun, 0)
            .Should()
            .Contain("cms [Pending]")
            .And.Contain("district [Pending]");
        Run(corrected, UpgradeMode.Apply, 0)
            .Should()
            .Contain("cms [Target]")
            .And.Contain("district [Target]");
        Run(corrected, UpgradeMode.DryRun, 0)
            .Should()
            .Contain("cms [Target]")
            .And.Contain("district [Target]");
        cms.Connection.Query<string>(journal)
            .Should()
            .BeEquivalentTo(CmsJournal.DeployableResourceNames(DatabaseProvider.Postgresql));
        primary.Connection.ExecuteScalar<int>(years).Should().Be(13);
        foreach (var database in new[] { cms.Selection, primary.Primary })
        {
            using var inherited = new NpgsqlConnection(
                ConnectionOptions(database, overrideQuoting: false).ConnectionString
            );
            inherited.ExecuteScalar<string>("SHOW quote_all_identifiers").Should().Be("on");
        }
    }

    private static DatabaseSelection ConnectionOptions(DatabaseSelection database, bool overrideQuoting)
    {
        var builder = new NpgsqlConnectionStringBuilder(database.ConnectionString)
        {
            Options = overrideQuoting ? "-c quote_all_identifiers=off" : null,
        };
        return new(database.Label, database.Provider, builder.ConnectionString, database.SchemaSet);
    }

    private static string Run(UpgradeSelection selection, UpgradeMode mode, int expectedExit)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var schema = new DmsSchemaIdentity(DmsReleaseInventory.Load());
        var command = UpgradeCommand.CreatePreflight(output, error, schema, new(schema));
        command.Run(mode, selection).Should().Be(expectedExit, "{0}\n{1}", output, error);
        error.ToString().Should().BeEmpty();
        return output.ToString();
    }
}
