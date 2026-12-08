// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using FluentAssertions;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture]
internal class Given_the_rehearsal_dms_release_inventory
{
    [Test]
    public void It_selects_the_native_target_independently_of_the_cdc_worker_capability()
    {
        var inventory = DmsReleaseInventory.Load();

        inventory.MssqlCacheTarget.Should().Be(MssqlCacheTarget.NativeJson);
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
        legacy.SchemaSets["ds-5.2"].Should().BeEquivalentTo(DmsReleaseInventory.Load().SchemaSets["ds-5.2"]);
    }

    [TestCase("ds-5.2", "a0d39468ef30d3e99273065256bfffa42b799404ca5fbc09a8648f349d9217e1", "ed-fi")]
    [TestCase(
        "ds-5.2-tpdm",
        "6f7cac1476c6ede6140762df73f04c9b71f3af95f57b0ed03e0e6fa44a799d78",
        "ed-fi,tpdm"
    )]
    [TestCase(
        "ds-5.2-sample",
        "503320012a2bca91fc6c2aab1006ecb1ca004a108fd3d8fdefe5280fff9cf4ed",
        "ed-fi,sample"
    )]
    [TestCase(
        "ds-5.2-tpdm-sample-homograph",
        "fd0c20a48db4f695dcb40d9fa67bdfc6fb87a2ec8ac6cbaf3ded20fa038751f1",
        "ed-fi,homograph,sample,tpdm"
    )]
    [TestCase("ds-6.1", "d7662d02379c6b987e0ef6a68fb0942e2bcf34478c1188c430c079b224f72efc", "ed-fi")]
    [TestCase(
        "ds-6.1-sample-homograph",
        "bb9270317c2ea6eb30e1399dcae310d07c1934969792a380547276a1d8161112",
        "ed-fi,homograph,sample"
    )]
    public void It_approves_the_schema_identity_observed_on_both_builds_and_providers(
        string schemaSet,
        string hash,
        string endpoints
    )
    {
        var inventory = DmsReleaseInventory.Load();
        var set = inventory.SchemaSets[schemaSet];

        inventory.RelationalMappingVersion.Should().Be("v3");
        set.SourceEffectiveSchemaHash.Should().Be(hash);
        set.TargetEffectiveSchemaHash.Should().Be(hash);
        set.SchemaComponents.Select(c => c.ProjectEndpointName).Should().Equal(endpoints.Split(','));
    }
}
