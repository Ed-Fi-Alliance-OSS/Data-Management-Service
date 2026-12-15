// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using Dapper;
using FluentAssertions;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture(DatabaseProvider.Postgresql)]
[TestFixture(DatabaseProvider.Mssql)]
internal class Given_a_cms_journal_and_datastore_name_key(DatabaseProvider provider)
{
    private readonly CmsTestDatabase _database = new(provider);
    private bool Postgres => provider == DatabaseProvider.Postgresql;
    private string DataStore => Postgres ? """dmscs."DataStore" """ : "dmscs.DataStore";

    [SetUp]
    public void CreateDatabase() => _database.Create();

    [TearDown]
    public void DropDatabase() => _database.Dispose();

    private void AddJournal(string name) =>
        _database.Connection.Execute(
            $"INSERT INTO {_database.JournalTable} (ScriptName, Applied) VALUES (@name, CURRENT_TIMESTAMP)",
            new { name }
        );

    private DatabaseInspection Inspect()
    {
        var journal =
            $"SELECT ScriptName FROM {_database.JournalTable} ORDER BY "
            + (Postgres ? "schemaversionsid" : "Id");
        var columns = Postgres
            ? """
                SELECT concat_ws(':', a.attname, a.atttypid, a.attcollation, a.attgenerated,
                                      pg_get_expr(d.adbin, d.adrelid))
                FROM pg_attribute a LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
                WHERE a.attrelid = 'dmscs."DataStore"'::regclass AND a.attnum > 0 AND NOT a.attisdropped
                ORDER BY a.attnum
                """
            : """
                SELECT CONCAT(c.name, ':', c.user_type_id, ':', c.collation_name, ':', cc.definition)
                FROM sys.columns c LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
                WHERE c.object_id = OBJECT_ID(N'dmscs.DataStore') ORDER BY c.column_id;
                """;
        var indexes = Postgres
            ? """SELECT indexdef FROM pg_indexes WHERE schemaname = 'dmscs' AND tablename = 'DataStore' ORDER BY indexname"""
            : """
                SELECT CONCAT(i.name, ':', i.is_disabled, ':', c.name, ':', ic.key_ordinal) FROM sys.indexes i
                JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
                JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                WHERE i.object_id = OBJECT_ID(N'dmscs.DataStore') ORDER BY i.name, ic.index_column_id
                """;
        string[] Snapshot() =>
            _database
                .Connection.Query<string>(journal)
                .Concat(_database.Connection.Query<string>(columns))
                .Concat(_database.Connection.Query<string>(indexes))
                .Concat(
                    Postgres
                        ? []
                        : _database.Connection.Query<string>(
                            "SELECT definition FROM sys.sql_modules WHERE object_id = OBJECT_ID(N'dmscs.DataStoreNameComparisonKey')"
                        )
                )
                .ToArray();
        // Keep the transaction open so any table locks taken during inspection remain observable.
        using var transaction = Postgres ? _database.Connection.BeginTransaction() : null;
        if (Postgres)
        {
            _database.Connection.Execute("SET TRANSACTION READ ONLY");
        }
        var before = Snapshot();
        var result = CmsJournal.Inspect(_database.Connection, provider);
        if (Postgres)
        {
            _database
                .Connection.ExecuteScalar<bool>(
                    """
                    SELECT EXISTS (SELECT FROM pg_catalog.pg_locks
                        WHERE pid = pg_catalog.pg_backend_pid() AND mode = 'AccessExclusiveLock')
                    """
                )
                .Should()
                .BeFalse();
        }
        Snapshot().Should().Equal(before);
        return result;
    }

    [Test]
    public void It_follows_each_full_name_boundary_and_recognizes_committed_scripts_awaiting_the_journal()
    {
        var scripts = new[]
        {
            CmsJournal.NameKey,
            CmsJournal.ProjectionClaim,
            CmsJournal.Uniqueness,
            CmsJournal.Manage,
            CmsJournal.Snapshots,
        };
        _database.DeployThrough(CmsTestDatabase.BaselineEnd);
        void CheckPending(IEnumerable<string> pending)
        {
            var result = Inspect();
            result.State.Should().Be(UpgradeState.Pending, result.Detail);
            var expected = pending.ToArray();
            foreach (var script in scripts)
            {
                result
                    .Detail.Contains(script, StringComparison.Ordinal)
                    .Should()
                    .Be(expected.Contains(script), "{0}", script);
            }
        }
        CheckPending(scripts);
        for (int i = 0; i < scripts.Length; i++)
        {
            _database.DeployThrough(scripts[i]);
            _database.DeleteJournal(scripts[i]);
            CheckPending(scripts.Skip(i));
            _database.DeployThrough(scripts[i]);
            if (i == 1)
            {
                _database.DeleteJournal(CmsJournal.NameKey);
                CheckPending(scripts.Except([CmsJournal.ProjectionClaim]));
                _database.DeployThrough(CmsJournal.ProjectionClaim);
            }
            if (i + 1 < scripts.Length)
            {
                CheckPending(scripts.Skip(i + 1));
            }
        }
        Inspect().State.Should().Be(UpgradeState.Target);
    }

    [TestCase("missing baseline", "baseline")]
    [TestCase("unknown", "unknown")]
    [TestCase("duplicate", "duplicate")]
    [TestCase("non-deploy resource", "unknown")]
    [TestCase("gap", "gap")]
    [TestCase("missing key", "requires the DataStore NameComparisonKey")]
    [TestCase("legacy constraint", "requires the canonical")]
    [TestCase("early canonical", "precedes a required 0039")]
    public void It_blocks_journal_drift(string scenario, string reason)
    {
        _database.DeployThrough(
            scenario switch
            {
                "legacy constraint" => CmsJournal.ProjectionClaim,
                "early canonical" => CmsJournal.Uniqueness,
                _ => CmsTestDatabase.BaselineEnd,
            }
        );
        switch (scenario)
        {
            case "missing baseline":
                _database.DeleteJournal(CmsTestDatabase.BaselineEnd);
                break;
            case "unknown":
                AddJournal(_database.Prefix.ToUpperInvariant() + CmsJournal.NameKey);
                break;
            case "duplicate":
                AddJournal(_database.Prefix + CmsTestDatabase.BaselineEnd);
                break;
            case "non-deploy resource":
                AddJournal("MssqlDocumentCacheCatalog.sql");
                break;
            case "gap":
                AddJournal(_database.Prefix + CmsJournal.Manage);
                break;
            case "missing key":
                AddJournal(_database.Prefix + CmsJournal.NameKey);
                break;
            case "legacy constraint":
                AddJournal(_database.Prefix + CmsJournal.Uniqueness);
                break;
            case "early canonical":
                _database.DeleteJournal(CmsJournal.Uniqueness);
                _database.DeleteJournal(CmsJournal.ProjectionClaim);
                break;
        }
        var result = Inspect();
        result.State.Should().Be(UpgradeState.Blocked);
        result.Detail.Should().Contain(reason);
    }

    [Test]
    public void It_blocks_a_changed_generated_expression()
    {
        _database.DeployThrough(CmsJournal.NameKey);
        _database.Connection.Execute($"""ALTER TABLE {DataStore} DROP COLUMN "NameComparisonKey" """);
        _database.Connection.Execute(
            Postgres
                ? """ALTER TABLE dmscs."DataStore" ADD "NameComparisonKey" text COLLATE "C" GENERATED ALWAYS AS (lower("Name")) STORED"""
                : "ALTER TABLE dmscs.DataStore ADD NameComparisonKey AS CONVERT(varbinary(516), Name) PERSISTED"
        );
        var result = Inspect();
        result.State.Should().Be(UpgradeState.Blocked);
        result.Detail.Should().Contain("column differs");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void It_blocks_wrong_key_order_or_null_tenant_semantics(bool wrongOrder)
    {
        _database.DeployThrough(CmsJournal.NameKey);
        _database.Connection.Execute(
            $"""ALTER TABLE {DataStore} DROP CONSTRAINT "UX_DataStore_TenantId_Name" """
        );
        if (wrongOrder)
        {
            _database.Connection.Execute(
                Postgres
                    ? """ALTER TABLE dmscs."DataStore" ADD CONSTRAINT "UX_DataStore_TenantId_Name" UNIQUE NULLS NOT DISTINCT ("Name","TenantId")"""
                    : "ALTER TABLE dmscs.DataStore ADD CONSTRAINT UX_DataStore_TenantId_Name UNIQUE (Name,TenantId)"
            );
        }
        else
        {
            _database.Connection.Execute(
                Postgres
                    ? """ALTER TABLE dmscs."DataStore" ADD CONSTRAINT "UX_DataStore_TenantId_Name" UNIQUE ("TenantId","Name")"""
                    : "CREATE UNIQUE INDEX UX_DataStore_TenantId_Name ON dmscs.DataStore(TenantId,Name) WHERE TenantId IS NOT NULL"
            );
        }
        var result = Inspect();
        result.State.Should().Be(UpgradeState.Blocked);
        result.Detail.Should().Contain("UX_DataStore_TenantId_Name");
    }

    [Test]
    public void It_checks_the_collation_or_helper_behind_the_approved_column_expression()
    {
        _database.DeployThrough(CmsJournal.NameKey);
        if (Postgres)
        {
            _database.Connection.Execute(
                """ALTER TABLE dmscs."DataStore" ALTER COLUMN "NameComparisonKey" TYPE text COLLATE "POSIX" """
            );
        }
        else
        {
            _database.Connection.Execute("ALTER TABLE dmscs.DataStore DROP COLUMN NameComparisonKey");
            _database.Connection.Execute(
                """
                ALTER FUNCTION dmscs.DataStoreNameComparisonKey (@Name nvarchar(256))
                RETURNS varbinary(516) WITH SCHEMABINDING AS BEGIN RETURN CONVERT(varbinary(516), @Name); END
                """
            );
            _database.Connection.Execute(
                "ALTER TABLE dmscs.DataStore ADD NameComparisonKey AS dmscs.DataStoreNameComparisonKey(Name) PERSISTED"
            );
        }
        var result = Inspect();
        result.State.Should().Be(UpgradeState.Blocked);
        result.Detail.Should().Contain(Postgres ? "column differs" : "helper differs");
    }
}
