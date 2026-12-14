// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using FluentAssertions;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture(DatabaseProvider.Postgresql, "ConnectionStrings__PostgresAdmin")]
[TestFixture(DatabaseProvider.Mssql, "ConnectionStrings__MssqlAdmin")]
internal class Given_an_upgrade_test_database_configuration(DatabaseProvider provider, string variable)
{
    private string ReadAdmin(string? settings, string? githubActions)
    {
        var environment = new Dictionary<string, string?>
        {
            [variable] = settings,
            ["GITHUB_ACTIONS"] = githubActions,
        };
        return TestDatabaseConfiguration.AdminConnectionString(provider, name =>
            environment.GetValueOrDefault(name)
        );
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase(" \t ")]
    public void It_fails_in_github_actions_when_the_admin_setting_is_missing_or_blank(string? settings)
    {
        var read = () => ReadAdmin(settings, "true");
        read.Should()
            .ThrowExactly<AssertionException>()
            .WithMessage($"Set {variable} for disposable upgrade databases.");
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase(" \t ")]
    public void It_skips_locally_when_the_admin_setting_is_missing_or_blank(string? settings)
    {
        var read = () => ReadAdmin(settings, null);
        read.Should()
            .ThrowExactly<IgnoreException>()
            .WithMessage($"Set {variable} for disposable upgrade databases.");
    }

    [TestCase(null)]
    [TestCase("true")]
    public void It_returns_the_configured_admin_setting(string? githubActions)
    {
        ReadAdmin("configured-admin", githubActions).Should().Be("configured-admin");
    }
}
