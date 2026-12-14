// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture]
internal class Given_the_pilot_dms_release_inventory
{
    [Test]
    public void It_embeds_the_reviewed_sql_server_cache_catalog_query()
    {
        using var references = JsonDocument.Parse(
            File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReleaseData", "Dms", "references.json"))
        );
        var expected = references.RootElement.GetProperty("mssqlDocumentCacheCatalog").GetProperty("sha256");
        using var query = typeof(MssqlCacheSchema).Assembly.GetManifestResourceStream(
            "MssqlDocumentCacheCatalog.sql"
        );
        query.Should().NotBeNull();
        Convert.ToHexStringLower(SHA256.HashData(query!)).Should().Be(expected.GetString());
    }

    [Test]
    public void It_selects_the_native_target_independently_of_the_cdc_worker_capability()
    {
        var inventory = DmsReleaseInventory.Load();

        inventory.MssqlCacheTarget.Should().Be(MssqlCacheTarget.NativeJson);
        inventory.SchoolYears.Should().Be(new DmsSchoolYearRange(2038, 2050));
        inventory.CdcWorker.MssqlNativeDocumentCache.Should().BeFalse();
        inventory
            .CdcWorker.Image.Should()
            .Be(
                "edfialliance/ed-fi-kafka-connect@sha256:bfabcabfd28868d32ab0271b42b7d147b9566c89bfe1747716368208e8291921"
            );
    }

    [Test]
    public void It_selects_the_legacy_target_when_the_release_excludes_the_conversion()
    {
        using var stream = File.OpenRead(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "dms-legacy-inventory.json")
        );
        var legacy = DmsReleaseInventory.Read(stream);

        legacy.MssqlCacheTarget.Should().Be(MssqlCacheTarget.Legacy);
        legacy.SchoolYears.Should().BeNull();
        legacy.SchemaSets.Should().ContainKey("ds-5.2-sample");
        legacy.SchemaSets.Values.Should().OnlyContain(set => !set.SchoolYearResourceKeyId.HasValue);
    }

    [Test]
    public void It_accepts_only_the_two_pilot_sets_and_ships_both_index_inventories()
    {
        var sets = DmsReleaseInventory.Load().SchemaSets;
        sets.Keys.Should().BeEquivalentTo("ds-5.2-tpdm-sample-homograph", "ds-6.1-sample-homograph");
        foreach (var (name, set) in sets)
        {
            set.IndexInventory.Should().Be(name);
            foreach (var provider in Enum.GetValues<DatabaseProvider>())
            {
                var changes = set.LoadIndexChanges(provider)!;
                changes.SourceOnly.Should().HaveCount(name.StartsWith("ds-5.2") ? 44 : 63);
                changes.TargetOnly.Should().HaveCount(changes.SourceOnly.Length + 3);
            }
        }
    }

    [TestCase(
        "ds-5.2-tpdm-sample-homograph",
        "fd0c20a48db4f695dcb40d9fa67bdfc6fb87a2ec8ac6cbaf3ded20fa038751f1",
        250,
        "ed-fi,homograph,sample,tpdm"
    )]
    [TestCase(
        "ds-6.1-sample-homograph",
        "bb9270317c2ea6eb30e1399dcae310d07c1934969792a380547276a1d8161112",
        351,
        "ed-fi,homograph,sample"
    )]
    public void It_approves_the_schema_identity_observed_on_both_builds_and_providers(
        string schemaSet,
        string hash,
        short schoolYearResourceKeyId,
        string endpoints
    )
    {
        var inventory = DmsReleaseInventory.Load();
        var set = inventory.SchemaSets[schemaSet];

        inventory.RelationalMappingVersion.Should().Be("v3");
        set.SourceEffectiveSchemaHash.Should().Be(hash);
        set.TargetEffectiveSchemaHash.Should().Be(hash);
        set.SchoolYearResourceKeyId.Should().Be(schoolYearResourceKeyId);
        set.SchemaComponents.Select(c => c.ProjectEndpointName).Should().Equal(endpoints.Split(','));
    }
}
