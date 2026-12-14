// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using Dapper;
using FluentAssertions;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture]
internal class Given_a_sql_server_cms_with_pending_name_key()
    : CmsScriptPrivilegeFixture(DatabaseProvider.Mssql, CmsTestDatabase.BaselineEnd)
{
    [SetUp]
    public void GrantScriptPermissions()
    {
        var db = Cms.Connection;
        db.Execute(
            $"""
            GRANT CREATE TABLE TO {Role};
            GRANT INSERT ON dmscs.ResourceClaim TO {Role};
            GRANT UPDATE ON dmscs.ClaimsHierarchy TO {Role};
            INSERT INTO dmscs.ClaimsHierarchy (Hierarchy) VALUES (N'[]');
            """
        );
    }

    [TestCase(false)]
    [TestCase(true)]
    public void It_requires_create_function_only_when_the_helper_is_absent(bool replay)
    {
        var db = Cms.Connection;
        if (replay)
        {
            Cms.DeployThrough(CmsJournal.NameKey);
            Cms.DeleteJournal(CmsJournal.NameKey);
        }
        else
        {
            AssertBlockedWithoutWrites(CmsJournal.NameKey, "CREATE FUNCTION");
            db.ExecuteScalar<int?>("SELECT OBJECT_ID(N'dmscs.DataStoreNameComparisonKey')").Should().BeNull();
            db.Execute($"GRANT CREATE FUNCTION TO {Role}");
        }

        AssertPendingAndApply(CmsJournal.NameKey);
        db.Execute($"REVOKE CREATE FUNCTION FROM {Role}");
        Run(UpgradeMode.DryRun, 0).Should().Contain("cms [Target]");
    }

    [TestCase(CmsJournal.NameKey)]
    [TestCase(CmsJournal.Uniqueness)]
    public void It_checks_effective_alter_on_datastore_only_when_ddl_remains(string script)
    {
        var db = Cms.Connection;
        if (script == CmsJournal.Uniqueness)
        {
            Cms.DeployThrough(CmsJournal.NameKey);
        }
        db.Execute($"GRANT CREATE FUNCTION TO {Role}; DENY ALTER ON OBJECT::dmscs.DataStore TO {Role}");
        AssertBlockedWithoutWrites(script, "ALTER on dmscs.DataStore");
        db.Execute($"REVOKE ALTER ON OBJECT::dmscs.DataStore FROM {Role}");
        AssertPendingAndApply(script);
    }

    [Test]
    public void It_replays_canonical_uniqueness_without_alter_on_datastore()
    {
        Cms.DeployThrough(CmsJournal.Uniqueness);
        Cms.DeleteJournal(CmsJournal.Uniqueness);
        Cms.Connection.Execute($"DENY ALTER ON OBJECT::dmscs.DataStore TO {Role}");
        AssertPendingAndApply(CmsJournal.Uniqueness);
    }
}

[TestFixture]
internal class Given_a_postgresql_cms_with_pending_name_key_or_uniqueness()
    : CmsScriptPrivilegeFixture(DatabaseProvider.Postgresql, CmsTestDatabase.BaselineEnd)
{
    private void Prepare(string script, bool replay)
    {
        Cms.Connection.Execute(
            $"""
            GRANT CREATE ON SCHEMA dmscs TO {Role};
            GRANT REFERENCES ("Id") ON dmscs."Tenant", dmscs."DataStore" TO {Role};
            GRANT INSERT ON dmscs."ResourceClaim" TO {Role};
            GRANT UPDATE ON dmscs."ClaimsHierarchy" TO {Role};
            INSERT INTO dmscs."ClaimsHierarchy" ("Hierarchy") VALUES ('[]');
            """
        );
        if (replay)
        {
            Cms.DeployThrough(script);
            Cms.DeleteJournal(script);
        }
        else if (script == CmsJournal.Uniqueness)
        {
            // Only the first 0039 is journaled. A blocked 0040 must prevent the claim update too.
            Cms.DeployThrough(CmsJournal.NameKey);
        }
    }

    [TestCase(CmsJournal.NameKey, false)]
    [TestCase(CmsJournal.NameKey, true)]
    [TestCase(CmsJournal.Uniqueness, false)]
    [TestCase(CmsJournal.Uniqueness, true)]
    public void It_requires_temp_even_when_replaying_a_committed_script(string script, bool replay)
    {
        Prepare(script, replay);
        var db = Cms.Connection;
        db.Execute(
            $"""
            ALTER TABLE dmscs."DataStore" OWNER TO {Role};
            REVOKE TEMP ON DATABASE "{db.Database}" FROM PUBLIC;
            """
        );
        AssertBlockedWithoutWrites(script, "TEMP");
        db.Execute($"""GRANT TEMP ON DATABASE "{db.Database}" TO {Role}""");
        AssertPendingAndApply(script);

        db.Execute($"REASSIGN OWNED BY {Role} TO CURRENT_USER; DROP OWNED BY {Role}");
        Run(UpgradeMode.DryRun, 0).Should().Contain("cms [Target]");
    }

    [TestCase(CmsJournal.NameKey, false)]
    [TestCase(CmsJournal.NameKey, true)]
    [TestCase(CmsJournal.Uniqueness, false)]
    public void It_requires_effective_ownership_for_alter_table_even_with_lock_rights(
        string script,
        bool replay
    )
    {
        Prepare(script, replay);
        var db = Cms.Connection;
        db.Execute($"""GRANT UPDATE ON dmscs."DataStore" TO {Role}""");
        AssertBlockedWithoutWrites(script, "ownership of dmscs.DataStore");

        var owner = $"store_owner_{Guid.NewGuid():N}";
        db.Execute($"CREATE ROLE {owner} ROLE {Role}");
        try
        {
            db.Execute($"""ALTER TABLE dmscs."DataStore" OWNER TO {owner}""");
            AssertPendingAndApply(script);
        }
        finally
        {
            db.Execute($"REASSIGN OWNED BY {owner} TO CURRENT_USER; DROP ROLE {owner}");
        }
    }

    [Test]
    public void It_checks_the_0040_lock_even_for_an_owner_replacing_the_legacy_constraint()
    {
        Prepare(CmsJournal.Uniqueness, false);
        var db = Cms.Connection;
        db.Execute(
            $"""
            ALTER TABLE dmscs."DataStore" OWNER TO {Role};
            REVOKE ALL ON dmscs."DataStore" FROM {Role};
            GRANT SELECT, REFERENCES ON dmscs."DataStore" TO {Role};
            """
        );
        AssertBlockedWithoutWrites(CmsJournal.Uniqueness, "ACCESS EXCLUSIVE on dmscs.DataStore");
        db.Execute($"""GRANT DELETE ON dmscs."DataStore" TO {Role}""");
        AssertPendingAndApply(CmsJournal.Uniqueness);
    }
}
