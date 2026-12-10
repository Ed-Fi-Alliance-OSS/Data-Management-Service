// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using MssqlDeploy = EdFi.DmsConfigurationService.Backend.Mssql.Deploy.DatabaseDeploy;
using PostgresqlDeploy = EdFi.DmsConfigurationService.Backend.Postgresql.Deploy.DatabaseDeploy;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture]
internal class Given_the_reference_cms_script_inventory
{
    [TestCase(DatabaseProvider.Postgresql)]
    [TestCase(DatabaseProvider.Mssql)]
    public void It_loads_the_release_provider_and_matches_every_deployable_resource(DatabaseProvider provider)
    {
        var assembly =
            provider == DatabaseProvider.Postgresql
                ? typeof(PostgresqlDeploy).Assembly
                : typeof(MssqlDeploy).Assembly;
        using var inventory = JsonDocument.Parse(
            File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReleaseData", "Cms", "inventory.json"))
        );
        var reference = inventory.RootElement.GetProperty("providers").GetProperty(provider.ToString());
        using var providerFile = File.OpenRead(assembly.Location);
        Convert
            .ToHexStringLower(SHA256.HashData(providerFile))
            .Should()
            .Be(reference.GetProperty("target").GetProperty("sha256").GetString());
        var expected = reference
            .GetProperty("baselineScripts")
            .EnumerateObject()
            .Concat(reference.GetProperty("additionalScripts").EnumerateObject())
            .ToDictionary(script => script.Name, script => script.Value.GetString(), StringComparer.Ordinal);
        var names = CmsJournal.DeployableResourceNames(provider);

        names.Should().BeEquivalentTo(expected.Keys);
        foreach (string name in names)
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            Convert
                .ToHexStringLower(SHA256.HashData(stream))
                .Should()
                .Be(expected[name], "the bytes of {0} are pinned", name);
        }
    }
}
