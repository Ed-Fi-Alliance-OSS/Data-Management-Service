// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using Dapper;
using EdFi.DmsConfigurationService.Backend.Deploy;
using FluentAssertions;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture(DatabaseProvider.Postgresql)]
[TestFixture(DatabaseProvider.Mssql)]
[Category("FreshTargetComparison")]
[NonParallelizable]
internal class Given_a_migrated_database_and_a_fresh_release_target(DatabaseProvider provider)
{
    [Test]
    public void It_matches_the_pinned_cms_journal_and_affected_objects_on_both_databases()
    {
        using var fresh = new CmsTestDatabase(provider);
        using var migrated = new CmsTestDatabase(provider);
        fresh.Create();
        migrated.Create(provider == DatabaseProvider.Mssql ? "COLLATE Latin1_General_100_CS_AS" : "");
        CmsUpgrade.Deploy(fresh.Selection).Should().BeOfType<DatabaseDeployResult.DatabaseDeploySuccess>();
        migrated.DeployThrough(CmsTestDatabase.BaselineEnd);
        CmsJournal.Inspect(migrated.Connection, provider).State.Should().Be(UpgradeState.Pending);
        CmsUpgrade.Deploy(migrated.Selection).Should().BeOfType<DatabaseDeployResult.DatabaseDeploySuccess>();

        // Both catalogs must satisfy the pinned reference, with inherited collations resolved locally.
        foreach (var database in new[] { fresh, migrated })
        {
            var result = CmsJournal.Inspect(database.Connection, provider);
            result.State.Should().Be(UpgradeState.Target, "{0}", result.Detail);
        }
        string[] Journal(CmsTestDatabase db) =>
            db.Connection.Query<string>($"SELECT ScriptName FROM {db.JournalTable}").ToArray();
        Journal(migrated).Should().BeEquivalentTo(Journal(fresh));
    }

    [Test]
    public void It_qualifies_the_migrated_shipped_catalog_and_identifies_physical_drift()
    {
        const string schemaSet = "ds-5.2-tpdm-sample-homograph";
        using var fresh = new DmsTestDatabase(provider);
        using var migrated = new DmsTestDatabase(provider);
        fresh.CreateEmpty("fresh target", schemaSet);
        migrated.CreateEmpty("upgraded source", schemaSet);
        fresh.Provision("target");
        migrated.Provision("source");

        var identity = new DmsSchemaIdentity(DmsReleaseInventory.Load());
        var catalogOnlyFresh = identity.InspectPrimary(fresh.Connection, fresh.Primary);
        catalogOnlyFresh
            .Result.State.Should()
            .Be(UpgradeState.Pending, "{0}", catalogOnlyFresh.Result.Detail);
        catalogOnlyFresh.MissingSchoolYears.Should().Equal(Enumerable.Range(2038, 13));
        var source = identity.InspectPrimary(migrated.Connection, migrated.Primary).Result;
        bool postgres = provider == DatabaseProvider.Postgresql;
        source.State.Should().Be(UpgradeState.Pending, "{0}", source.Detail);
        var result = new DmsPrimaryUpgrade(identity).Apply(migrated.Primary);
        result.State.Should().Be(UpgradeState.Target, "{0}", result.Detail);
        DmsTargetComparison
            .Compare(fresh.Primary, migrated.Primary)
            .Should()
            .Contain(reason => reason.Contains("fresh target") && reason.Contains("2038"));

        fresh.SeedRequiredSchoolYears();
        identity
            .InspectPrimary(fresh.Connection, fresh.Primary)
            .Result.State.Should()
            .Be(UpgradeState.Target);
        DmsTargetComparison.Compare(fresh.Primary, migrated.Primary).Should().BeEmpty();

        migrated.Connection.Execute(
            postgres
                ? """
                DROP INDEX dms."UX_Descriptor_UriLowered_ResourceKeyId";
                CREATE UNIQUE INDEX "UX_Descriptor_UriLowered_ResourceKeyId" ON dms."Descriptor"
                    ((("Namespace" || '#' || "CodeValue") COLLATE "pg_c_utf8"), "ResourceKeyId");
                ALTER TABLE dms."Descriptor" DISABLE TRIGGER "TR_Descriptor_Stamp_Document";
                DROP INDEX auth."IX_EducationOrganizationIdToEducationOrganizationId_Target";
                CREATE INDEX "IX_EducationOrganizationIdToEducationOrganizationId_Target"
                    ON auth."EducationOrganizationIdToEducationOrganizationId" ("TargetEducationOrganizationId");
                """
                : """
                ALTER INDEX UX_Descriptor_UriLowered_ResourceKeyId ON dms.Descriptor DISABLE;
                DISABLE TRIGGER dms.TR_Descriptor_Stamp_Document ON dms.Descriptor;
                DROP INDEX IX_EducationOrganizationIdToEducationOrganizationId_Target ON auth.EducationOrganizationIdToEducationOrganizationId;
                CREATE INDEX IX_EducationOrganizationIdToEducationOrganizationId_Target
                    ON auth.EducationOrganizationIdToEducationOrganizationId(TargetEducationOrganizationId);
                """
        );
        migrated.Connection.Execute("""ALTER SEQUENCE dms."ChangeVersionSequence" INCREMENT BY 2""");
        var differences = DmsTargetComparison.Compare(fresh.Primary, migrated.Primary);
        differences.Should().Contain("SchemaTools sequences differ for dms.ChangeVersionSequence");
        differences
            .Should()
            .Contain(s =>
                s.Contains("IX_EducationOrganizationIdToEducationOrganizationId_Target included columns")
                && s.Contains("SourceEducationOrganizationId")
                && s.Contains("found (none)")
            );
        differences.Should().Contain(s => s.Contains("TR_Descriptor_Stamp_Document state"));
        if (postgres)
        {
            differences
                .Should()
                .Contain(s =>
                    s.Contains("UX_Descriptor_UriLowered_ResourceKeyId keys") && s.Contains("lower(")
                );
        }
        else
        {
            differences
                .Should()
                .Contain(s =>
                    s.Contains(
                        "UX_Descriptor_UriLowered_ResourceKeyId state: expected enabled, found disabled"
                    )
                );
        }

        migrated.Connection.Execute(
            postgres
                ? """ALTER TABLE dms."DocumentCache" DROP CONSTRAINT "CK_DocumentCache_JsonObject" """
                : "ALTER TABLE dms.DocumentCache NOCHECK CONSTRAINT CK_DocumentCache_IsJsonObject"
        );
        var missingCheck = postgres ? "validated object check" : "trusted CK_DocumentCache_IsJsonObject";
        DmsTargetComparison
            .Compare(fresh.Primary, migrated.Primary)
            .Should()
            .Contain(reason => reason.Contains(missingCheck));
    }
}
