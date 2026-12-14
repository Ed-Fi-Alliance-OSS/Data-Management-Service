// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using Dapper;
using FluentAssertions;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture(DatabaseProvider.Postgresql)]
[TestFixture(DatabaseProvider.Mssql)]
internal class Given_a_cms_before_table_creation(DatabaseProvider provider)
    : CmsScriptPrivilegeFixture(provider, CmsJournal.ProjectionClaim)
{
    [Test]
    public void It_requires_table_creation_for_pending_0041_before_replacing_the_0040_key()
    {
        var db = Cms.Connection;
        if (Postgres)
        {
            db.Execute(
                $"""
                ALTER TABLE dmscs."DataStore" OWNER TO {Role};
                GRANT REFERENCES ON dmscs."Tenant" TO {Role};
                """
            );
        }
        AssertBlockedWithoutWrites("0041", Postgres ? "CREATE on schema dmscs" : "CREATE TABLE");
        if (Postgres)
        {
            db.Execute($"GRANT CREATE ON SCHEMA dmscs TO {Role}");
        }
        else
        {
            db.Execute(
                $"""
                GRANT CREATE TABLE TO {Role};
                REVOKE ALTER ON SCHEMA::dmscs FROM {Role};
                GRANT ALTER ON OBJECT::dmscs.DataStore TO {Role};
                """
            );
            AssertBlockedWithoutWrites("0041", "ALTER on schema dmscs");
            db.Execute($"GRANT ALTER ON SCHEMA::dmscs TO {Role}");
        }

        AssertPendingAndApply(CmsJournal.Manage);
        db.Query<string>(KeyColumns).Should().Equal("TenantId", "NameComparisonKey");

        db.Execute(
            Postgres
                ? $"REASSIGN OWNED BY {Role} TO CURRENT_USER; DROP OWNED BY {Role};"
                : $"""
                REVOKE CREATE TABLE FROM {Role};
                REVOKE ALTER, REFERENCES ON SCHEMA::dmscs FROM {Role};
                REVOKE ALTER ON OBJECT::dmscs.DataStore FROM {Role};
                REVOKE INSERT ON {Cms.JournalTable} FROM {Role};
                """
        );
        Run(UpgradeMode.DryRun, 0).Should().Contain("cms [Target]");
    }

    [TestCase(CmsJournal.Manage, "Tenant", false)]
    [TestCase(CmsJournal.Manage, "DataStore", true)]
    [TestCase(CmsJournal.Snapshots, "DataStore", false)]
    public void It_requires_references_on_the_parent_id_when_a_script_creates_foreign_keys(
        string pending,
        string parent,
        bool replayManage
    )
    {
        var db = Cms.Connection;
        if (pending == CmsJournal.Snapshots || replayManage)
        {
            Cms.DeployThrough(CmsJournal.Manage);
        }
        if (replayManage)
        {
            Cms.DeleteJournal(CmsJournal.Manage);
            if (Postgres)
            {
                // The 0041 comparison also locks the existing table in ACCESS EXCLUSIVE mode.
                db.Execute($"""ALTER TABLE dmscs."DataStoreManage" OWNER TO {Role}""");
            }
        }
        if (Postgres)
        {
            db.Execute($"GRANT CREATE ON SCHEMA dmscs TO {Role}");
            db.Execute(
                parent == "Tenant"
                    ? $"""ALTER TABLE dmscs."DataStore" OWNER TO {Role}"""
                    : $"""GRANT REFERENCES ("Id") ON dmscs."Tenant" TO {Role}"""
            );
        }
        else
        {
            // Keep schema REFERENCES for the new snapshot-to-target foreign key.
            db.Execute($"GRANT CREATE TABLE TO {Role}; DENY REFERENCES ON OBJECT::dmscs.{parent} TO {Role};");
        }

        AssertBlockedWithoutWrites(pending, $"REFERENCES on dmscs.{parent}(Id)");
        db.Execute(
            Postgres
                ? $"""GRANT REFERENCES ("Id") ON dmscs."{parent}" TO {Role}"""
                : $"GRANT REFERENCES ON OBJECT::dmscs.{parent} (Id) TO {Role}"
        );
        AssertPendingAndApply(pending);
    }

    [Test]
    public void It_requires_table_creation_for_0042_when_the_snapshot_tables_are_absent()
    {
        Cms.DeployThrough(CmsJournal.Manage);
        var db = Cms.Connection;
        if (Postgres)
        {
            db.Execute($"""GRANT REFERENCES ("Id") ON dmscs."DataStore", dmscs."Tenant" TO {Role}""");
            AssertBlockedWithoutWrites("0042", "CREATE on schema dmscs");
            db.Execute($"GRANT CREATE ON SCHEMA dmscs TO {Role}");
        }
        else
        {
            AssertBlockedWithoutWrites("0042", "CREATE TABLE");
            db.Execute($"GRANT CREATE TABLE TO {Role}");
            Run(UpgradeMode.DryRun, 0).Should().Contain("cms [Pending]");
            db.Execute($"REVOKE ALTER ON SCHEMA::dmscs FROM {Role}");
            AssertBlockedWithoutWrites("0042", "ALTER on schema dmscs");
            db.Execute(
                $"""
                GRANT ALTER ON SCHEMA::dmscs TO {Role};
                REVOKE REFERENCES ON SCHEMA::dmscs FROM {Role};
                GRANT REFERENCES ON OBJECT::dmscs.Tenant (Id) TO {Role};
                GRANT REFERENCES ON OBJECT::dmscs.DataStore (Id) TO {Role};
                """
            );
            AssertBlockedWithoutWrites(CmsJournal.Snapshots, "REFERENCES on schema dmscs");
            db.Execute($"GRANT REFERENCES ON SCHEMA::dmscs TO {Role}");
        }
        AssertPendingAndApply(CmsJournal.Snapshots);
    }

    [Test]
    public void It_requires_only_the_permissions_used_by_0042_on_replay()
    {
        Cms.DeployThrough(CmsJournal.Snapshots);
        Cms.DeleteJournal(CmsJournal.Snapshots);
        var db = Cms.Connection;
        if (Postgres)
        {
            // Inherited ownership must suffice even when the migration role does not own either table directly.
            var owner = $"snapshot_owner_{Guid.NewGuid():N}";
            db.Execute($"CREATE ROLE {owner} ROLE {Role}");
            try
            {
                db.Execute(
                    $"""
                    ALTER TABLE dmscs."EducationOrganizationSnapshotTarget" OWNER TO {owner};
                    ALTER TABLE dmscs."EducationOrganizationSnapshot" OWNER TO {owner};
                    """
                );
                AssertBlockedWithoutWrites("0042", "CREATE on schema dmscs");
                db.Execute($"GRANT CREATE ON SCHEMA dmscs TO {Role}");
                foreach (
                    var table in new[]
                    {
                        "EducationOrganizationSnapshotTarget",
                        "EducationOrganizationSnapshot",
                    }
                )
                {
                    db.Execute($"""ALTER TABLE dmscs."{table}" OWNER TO CURRENT_USER""");
                    AssertBlockedWithoutWrites("0042", $"ownership of dmscs.{table}.");
                    db.Execute($"""ALTER TABLE dmscs."{table}" OWNER TO {owner}""");
                }
                AssertPendingAndApply(CmsJournal.Snapshots);
            }
            finally
            {
                db.Execute($"REASSIGN OWNED BY {owner} TO CURRENT_USER; DROP ROLE {owner}");
            }
        }
        else
        {
            db.Execute($"REVOKE ALTER, REFERENCES ON SCHEMA::dmscs FROM {Role}");
            AssertPendingAndApply(CmsJournal.Snapshots);
        }
        Run(UpgradeMode.DryRun, 0).Should().Contain("cms [Target]");
    }
}

[TestFixture]
internal class Given_a_sql_server_cms_replaying_the_managed_table()
    : CmsScriptPrivilegeFixture(DatabaseProvider.Mssql, CmsJournal.ProjectionClaim)
{
    [Test]
    public void It_checks_read_access_for_the_0041_replay_row_count()
    {
        Cms.DeployThrough(CmsJournal.Manage);
        Cms.DeleteJournal(CmsJournal.Manage);
        var db = Cms.Connection;
        db.Execute(
            $"""
            GRANT CREATE TABLE TO {Role};
            DENY SELECT ON OBJECT::dmscs.DataStoreManage (Name) TO {Role};
            """
        );
        AssertBlockedWithoutWrites(CmsJournal.Manage, "SELECT on dmscs.DataStoreManage");
        db.Execute($"REVOKE SELECT ON OBJECT::dmscs.DataStoreManage (Name) FROM {Role}");
        AssertPendingAndApply(CmsJournal.Manage);
        db.Execute($"DENY SELECT ON OBJECT::dmscs.DataStoreManage TO {Role}");
        Run(UpgradeMode.DryRun, 0).Should().Contain("cms [Target]");
    }
}

[TestFixture]
internal class Given_a_postgresql_cms_replaying_a_table_lock()
    : CmsScriptPrivilegeFixture(DatabaseProvider.Postgresql, CmsJournal.ProjectionClaim)
{
    [TestCase(CmsJournal.Uniqueness, "DataStore")]
    [TestCase(CmsJournal.Manage, "DataStoreManage")]
    public void It_requires_a_table_level_lock_privilege_but_accepts_inherited_grants(
        string script,
        string table
    )
    {
        Cms.DeployThrough(script);
        Cms.DeleteJournal(script);
        var db = Cms.Connection;
        db.Execute(
            $"""
            GRANT CREATE ON SCHEMA dmscs TO {Role};
            GRANT REFERENCES ("Id") ON dmscs."Tenant", dmscs."DataStore" TO {Role};
            GRANT UPDATE ("Name") ON dmscs."{table}" TO {Role};
            """
        );
        AssertBlockedWithoutWrites(script, $"ACCESS EXCLUSIVE on dmscs.{table}");

        var group = $"lockers_{Guid.NewGuid():N}";
        db.Execute($"CREATE ROLE {group} ROLE {Role}");
        try
        {
            var rights = new List<string> { "UPDATE", "DELETE", "TRUNCATE" };
            if (db.ExecuteScalar<int>("SHOW server_version_num") >= 170000)
            {
                rights.Add("MAINTAIN");
            }
            foreach (var right in rights)
            {
                db.Execute($"""GRANT {right} ON dmscs."{table}" TO {group}""");
                Run(UpgradeMode.DryRun, 0).Should().Contain("cms [Pending]").And.Contain(script);
                db.Execute($"""REVOKE {right} ON dmscs."{table}" FROM {group}""");
            }
            db.Execute($"""GRANT {rights[^1]} ON dmscs."{table}" TO {group}""");
            AssertPendingAndApply(script);
        }
        finally
        {
            db.Execute($"DROP OWNED BY {group}; DROP ROLE {group}");
        }
        Run(UpgradeMode.DryRun, 0).Should().Contain("cms [Target]");
    }
}
