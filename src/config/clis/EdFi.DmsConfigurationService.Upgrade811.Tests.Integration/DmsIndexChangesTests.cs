// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using Dapper;
using FluentAssertions;
using Microsoft.Data.SqlClient;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture(DatabaseProvider.Postgresql, "ds-5.2-tpdm-sample-homograph", 44)]
[TestFixture(DatabaseProvider.Mssql, "ds-5.2-tpdm-sample-homograph", 44)]
[TestFixture(DatabaseProvider.Postgresql, "ds-6.1-sample-homograph", 63)]
[TestFixture(DatabaseProvider.Mssql, "ds-6.1-sample-homograph", 63)]
[Category("DmsIndexChanges")]
[NonParallelizable]
internal class Given_the_pilot_index_changes(DatabaseProvider provider, string schemaSet, int sourceCount)
{
    private readonly DmsTestDatabase _source = new(provider);
    private readonly DmsTestDatabase _target = new(provider);
    private DmsIndexChanges _changes = null!;
    private DmsReleaseIndex OldIndex =>
        _changes.SourceOnly.Single(i => i.Table == "CommunityOrganizationAddressPeriod");
    private DmsReleaseIndex NewIndex => _changes.TargetOnly.Single(i => i.Table == "ContactExtensionAddress");
    private bool Postgres => provider == DatabaseProvider.Postgresql;

    [OneTimeSetUp]
    public void SetUp()
    {
        _changes = DmsReleaseInventory.Load().SchemaSets[schemaSet].LoadIndexChanges(provider)!;
        _source.CreateEmpty("8.1.0", schemaSet);
        _source.Provision("source");
        _target.CreateEmpty("8.1.1-alpha.0.52", schemaSet);
        _target.Provision("target");
    }

    [OneTimeTearDown]
    public void TearDown()
    {
        _source.Dispose();
        _target.Dispose();
    }

    [Test]
    public void It_recognizes_the_independent_release_catalogs_without_writes()
    {
        _changes.SourceOnly.Should().HaveCount(sourceCount);
        _changes.TargetOnly.Should().HaveCount(sourceCount + 3);
        var replacement = _changes.TargetOnly.Single(i => i.Table == OldIndex.Table);
        (replacement.FirstKey, replacement.SecondKey).Should().Be((OldIndex.SecondKey, OldIndex.FirstKey));
        _changes
            .SourceOnly.Should()
            .NotContain(i => i.Schema == NewIndex.Schema && i.Table == NewIndex.Table);
        foreach (var (db, state) in new[] { (_source, UpgradeState.Pending), (_target, UpgradeState.Target) })
        {
            using var tx = db.Connection.BeginTransaction();
            if (Postgres)
            {
                db.Connection.Execute(
                    "SET TRANSACTION READ ONLY; SET LOCAL quote_all_identifiers = on",
                    transaction: tx
                );
            }
            long LogRecords() =>
                db.Connection.ExecuteScalar<long>(
                    """
                    SELECT COALESCE(SUM(database_transaction_log_record_count),0) FROM sys.dm_tran_database_transactions
                    WHERE transaction_id = CURRENT_TRANSACTION_ID() AND database_id = DB_ID()
                    """,
                    transaction: tx
                );
            long before = Postgres ? 0 : LogRecords();
            var inspection = _changes.Inspect(db.Connection, provider, tx);
            inspection.State.Should().Be(state, "{0}", inspection.Detail);
            if (!Postgres)
            {
                LogRecords().Should().Be(before);
                if (state is UpgradeState.Target)
                {
                    db.Connection.Execute(
                        """
                        CREATE USER target_reader WITHOUT LOGIN;
                        GRANT VIEW DEFINITION TO target_reader;
                        CREATE TABLE dbo.operator_settings (id int);
                        DENY VIEW DEFINITION ON OBJECT::dbo.operator_settings TO target_reader;
                        EXECUTE AS USER = 'target_reader';
                        """,
                        transaction: tx
                    );
                    try
                    {
                        _changes.Inspect(db.Connection, provider, tx).State.Should().Be(UpgradeState.Target);
                    }
                    finally
                    {
                        db.Connection.Execute("REVERT", transaction: tx);
                    }
                }
            }
        }
    }

    [TestCase("reverse")]
    [TestCase("include")]
    [TestCase("unique")]
    [TestCase("predicate")]
    [TestCase("descending")]
    public void It_blocks_a_different_source_definition(string change)
    {
        var i = OldIndex;
        using var tx = _source.Connection.BeginTransaction();
        Execute(Drop(i), tx);
        string keys = change switch
        {
            "reverse" => $"\"{i.SecondKey}\", \"{i.FirstKey}\"",
            "descending" => $"\"{i.FirstKey}\" DESC, \"{i.SecondKey}\"",
            _ => $"\"{i.FirstKey}\", \"{i.SecondKey}\"",
        };
        string extra = change switch
        {
            "include" => " INCLUDE (\"Ordinal\")",
            "predicate" => " WHERE \"Ordinal\" > 1",
            _ => "",
        };
        string kind = change == "unique" ? "UNIQUE " : "";
        Execute($"CREATE {kind}INDEX \"{i.Name}\" ON {Table(i)} ({keys}){extra}", tx);
        AssertBlocked(tx, i);
    }

    [Test]
    public void It_blocks_a_reserved_destination_name()
    {
        var i = NewIndex;
        using var tx = _source.Connection.BeginTransaction();
        Execute(
            Postgres
                ? $"CREATE TABLE \"{i.Schema}\".\"{i.Name}\" (id int)"
                : $"CREATE STATISTICS \"{i.Name}\" ON {Table(i)} (\"{i.FirstKey}\")",
            tx
        );
        AssertBlocked(tx, i);
    }

    [Test]
    public void It_blocks_a_missing_destination_table()
    {
        var i = NewIndex;
        using var tx = _source.Connection.BeginTransaction();
        Execute(
            Postgres
                ? $"ALTER TABLE {Table(i)} RENAME TO \"DifferentName\""
                : $"EXEC sp_rename '{i.Schema}.{i.Table}', 'DifferentName'",
            tx
        );
        AssertBlocked(tx, i);
    }

    [Test]
    public void It_blocks_a_missing_destination_key()
    {
        var i = NewIndex;
        using var tx = _source.Connection.BeginTransaction();
        Execute(
            Postgres
                ? $"ALTER TABLE {Table(i)} RENAME COLUMN \"{i.FirstKey}\" TO \"DifferentKey\""
                : $"EXEC sp_rename '{i.Schema}.{i.Table}.{i.FirstKey}', 'DifferentKey', 'COLUMN'",
            tx
        );
        AssertBlocked(tx, i);
    }

    [Test]
    public void It_blocks_an_incomplete_source_even_when_other_source_definitions_match()
    {
        using var tx = _source.Connection.BeginTransaction();
        Execute(Drop(OldIndex), tx);
        AssertBlocked(tx, OldIndex);
    }

    [Test]
    public void It_blocks_an_obsolete_definition_remaining_alongside_the_complete_target()
    {
        var i = OldIndex;
        using var tx = _target.Connection.BeginTransaction();
        Execute($"CREATE INDEX \"{i.Name}\" ON {Table(i)} (\"{i.FirstKey}\", \"{i.SecondKey}\")", tx);
        AssertBlocked(tx, i);
    }

    [Test]
    public void It_preserves_a_constraint_backed_source_name()
    {
        var i = OldIndex;
        using var tx = _source.Connection.BeginTransaction();
        Execute(Drop(i), tx);
        Execute(
            $"ALTER TABLE {Table(i)} ADD CONSTRAINT \"{i.Name}\" UNIQUE (\"{i.FirstKey}\", \"{i.SecondKey}\")",
            tx
        );
        AssertBlocked(tx, i);
    }

    [Test]
    public void It_blocks_a_source_index_that_is_in_use_or_disabled()
    {
        var i = OldIndex;
        using var tx = _source.Connection.BeginTransaction();
        Execute(
            Postgres
                ? $"ALTER TABLE {Table(i)} CLUSTER ON \"{i.Name}\""
                : $"ALTER INDEX \"{i.Name}\" ON {Table(i)} DISABLE",
            tx
        );
        AssertBlocked(tx, i);
    }

    [Test]
    public void It_blocks_dropping_an_index_referenced_by_an_operator_view()
    {
        var i = OldIndex;
        using var tx = _source.Connection.BeginTransaction();
        Execute(
            Postgres
                ? $"CREATE VIEW edfi.operator_view AS SELECT '\"{i.Schema}\".\"{i.Name}\"'::regclass AS idx"
                : $"CREATE VIEW edfi.operator_view AS SELECT \"{i.FirstKey}\" FROM {Table(i)} WITH (INDEX(\"{i.Name}\"))",
            tx
        );
        AssertBlocked(tx, i);
    }

    [Test]
    public void It_blocks_when_the_principal_cannot_verify_or_change_the_source_indexes()
    {
        using var tx = _source.Connection.BeginTransaction();
        string role = $"idx_reader_{Guid.NewGuid():N}";
        Execute(Postgres ? $"CREATE ROLE {role}" : $"CREATE USER {role} WITHOUT LOGIN", tx);
        foreach (var schema in _changes.TargetOnly.Select(i => i.Schema).Distinct())
        {
            Execute(
                Postgres
                    ? $"GRANT USAGE ON SCHEMA {schema} TO {role}"
                    : $"GRANT VIEW DEFINITION, ALTER ON SCHEMA::{schema} TO {role}",
                tx
            );
        }
        Execute(Postgres ? $"SET LOCAL ROLE {role}" : $"EXECUTE AS USER='{role}'", tx);
        try
        {
            var result = _changes.Inspect(_source.Connection, provider, tx);
            result.State.Should().Be(UpgradeState.Blocked, "{0}", result.Detail);
            result
                .Detail.Should()
                .Contain(Postgres ? "Cannot change release indexes on" : "sys.sql_expression_dependencies");
        }
        finally
        {
            Execute(Postgres ? "RESET ROLE" : "REVERT", tx);
        }
    }

    [Test]
    public void It_accepts_an_unrelated_operator_index_on_the_affected_table()
    {
        using var tx = _source.Connection.BeginTransaction();
        var i = OldIndex;
        Execute($"CREATE INDEX operator_index ON {Table(i)} (\"{i.FirstKey}\")", tx);
        var result = _changes.Inspect(_source.Connection, provider, tx);
        result.State.Should().Be(UpgradeState.Pending, "{0}", result.Detail);
        Execute(
            Postgres
                ? $"DROP INDEX \"{i.Schema}\".operator_index"
                : $"DROP INDEX operator_index ON {Table(i)}",
            tx
        );
    }

    private static string Table(DmsReleaseIndex i) => $"\"{i.Schema}\".\"{i.Table}\"";

    private string Drop(DmsReleaseIndex i) =>
        Postgres ? $"DROP INDEX \"{i.Schema}\".\"{i.Name}\"" : $"DROP INDEX \"{i.Name}\" ON {Table(i)}";

    private static void Execute(string sql, DbTransaction tx) => tx.Connection!.Execute(sql, transaction: tx);

    private void AssertBlocked(DbTransaction tx, DmsReleaseIndex i)
    {
        var result = _changes.Inspect(tx.Connection!, provider, tx);
        result.State.Should().Be(UpgradeState.Blocked, "{0}", result.Detail);
        result.Detail.Should().Contain(i.QualifiedName);
    }
}

[TestFixture("ds-5.2-tpdm-sample-homograph")]
[TestFixture("ds-6.1-sample-homograph")]
[Category("DmsIndexChanges")]
[NonParallelizable]
internal class Given_a_sql_server_index_dependency_reader(string schemaSet)
{
    private readonly DmsTestDatabase _source = new(DatabaseProvider.Mssql);
    private DmsIndexChanges _changes = null!;
    private DmsReleaseIndex _index = null!;

    [OneTimeSetUp]
    public void SetUp()
    {
        _changes = DmsReleaseInventory.Load().SchemaSets[schemaSet].LoadIndexChanges(DatabaseProvider.Mssql)!;
        _index = _changes.SourceOnly.Single(i => i.Table == "CommunityOrganizationAddressPeriod");
        _source.CreateEmpty("8.1.0", schemaSet, "COLLATE Latin1_General_100_CI_AS");
        _source.Provision("source");
        _source.Connection.Execute(
            """
            CREATE USER upgrade_reader WITHOUT LOGIN;
            GRANT VIEW DEFINITION TO upgrade_reader;
            GRANT SELECT ON sys.sql_expression_dependencies TO upgrade_reader;
            """
        );
        foreach (var schema in _changes.TargetOnly.Select(i => i.Schema).Distinct())
        {
            _source.Connection.Execute($"GRANT ALTER ON SCHEMA::[{schema}] TO upgrade_reader");
        }
    }

    [OneTimeTearDown]
    public void TearDown() => _source.Dispose();

    [Test]
    public void It_checks_index_dependencies_with_a_native_cache_as_a_non_dbo_login_without_writes()
    {
        const DatabaseProvider provider = DatabaseProvider.Mssql;
        using var cms = new CmsTestDatabase(provider);
        cms.Create();
        cms.DeployThrough(CmsTestDatabase.BaselineEnd);
        using var primary = new DmsTestDatabase(provider);
        primary.CreateEmpty("district", schemaSet);
        primary.Provision("source");
        primary.SeedRequiredSchoolYears();
        var db = primary.Connection;
        using (var tx = db.BeginTransaction())
        {
            MssqlCacheUpgrade.Convert(db, tx);
            tx.Commit();
        }

        var login = $"index_reader_{Guid.NewGuid():N}";
        var password = $"Ix7!{Guid.NewGuid():N}";
        db.Execute($"CREATE LOGIN {login} WITH PASSWORD = '{password}'");
        try
        {
            db.Execute(
                $"""
                CREATE USER {login} FOR LOGIN {login};
                GRANT SELECT, VIEW DEFINITION TO {login};
                GRANT SELECT ON sys.sql_expression_dependencies TO {login};
                """
            );
            foreach (var schema in _changes.TargetOnly.Select(i => i.Schema).Distinct())
            {
                db.Execute($"GRANT ALTER ON SCHEMA::[{schema}] TO {login}");
            }
            var options = new SqlConnectionStringBuilder(primary.Primary.ConnectionString)
            {
                IntegratedSecurity = false,
                UserID = login,
                Password = password,
            };
            using (var reader = new SqlConnection(options.ConnectionString))
            {
                reader.Open();
                reader.QuerySingle<string>("SELECT USER_NAME()").Should().Be(login);
            }

            var baseline = Journal(cms);
            var names = _changes
                .SourceOnly.Concat(_changes.TargetOnly)
                .Select(i => i.QualifiedName)
                .ToArray();
            (string Name, bool Disabled)[] ReleaseIndexes() =>
                db.Query<(string, bool)>(
                        """
                        SELECT CONCAT(s.name, '.', t.name, '.', i.name), i.is_disabled FROM sys.indexes i
                        JOIN sys.tables t ON t.object_id = i.object_id
                        JOIN sys.schemas s ON s.schema_id = t.schema_id
                        WHERE CONCAT(s.name, '.', t.name, '.', i.name) IN @names
                        ORDER BY s.name, t.name, i.name
                        """,
                        new { names }
                    )
                    .ToArray();
            var sourceIndexes = ReleaseIndexes();
            sourceIndexes.Should().BeEquivalentTo(_changes.SourceOnly.Select(i => (i.QualifiedName, false)));

            var selection = new UpgradeSelection(
                cms.Selection,
                [new DatabaseSelection("district", provider, options.ConnectionString, schemaSet)]
            );
            var identity = new DmsSchemaIdentity(DmsReleaseInventory.Load());
            using var output = new StringWriter();
            var command = UpgradeCommand.CreatePreflight(output, output, identity, new(identity));
            string DryRun(int expectedExit)
            {
                output.GetStringBuilder().Clear();
                int exit = command.Run(UpgradeMode.DryRun, selection);
                string diagnostic = output.ToString();
                TestContext.Out.Write(diagnostic);
                Journal(cms).Should().Equal(baseline);
                ReleaseIndexes().Should().Equal(sourceIndexes);
                exit.Should().Be(expectedExit, "{0}", diagnostic);
                diagnostic.Should().Contain("cms [Pending]");
                return diagnostic;
            }
            DryRun(0)
                .Should()
                .Contain("district [Pending]")
                .And.Contain("v2 marker match the target")
                .And.Contain("complete source index set requires migration");

            db.Execute("CREATE SCHEMA reporting AUTHORIZATION dbo");
            db.Execute(
                $"""
                CREATE ROLE reporting_readers;
                ALTER ROLE reporting_readers ADD MEMBER {login};
                CREATE TABLE reporting.settings (id int);
                DENY VIEW DEFINITION ON OBJECT::reporting.settings TO {login};
                """
            );
            const string restricted =
                "Cannot verify all source index dependencies with the current catalog permissions.";
            DryRun(1).Should().Contain("district [Blocked]").And.Contain(restricted);
            db.Execute(
                $"""
                REVOKE VIEW DEFINITION ON OBJECT::reporting.settings FROM {login};
                DENY VIEW DEFINITION ON SCHEMA::reporting TO reporting_readers;
                """
            );
            // Check the schema restriction before any index-dependent reporting object exists.
            DryRun(1).Should().Contain("district [Blocked]").And.Contain(restricted);

            db.Execute($"CREATE SYNONYM reporting.operator_synonym FOR [{_index.Schema}].[{_index.Table}]");
            db.Execute(
                $"""
                CREATE VIEW reporting.operator_view AS
                SELECT [{_index.FirstKey}] FROM reporting.operator_synonym WITH (INDEX([{_index.Name}]))
                """
            );
            db.Execute(
                """
                CREATE USER operator_reader WITHOUT LOGIN;
                GRANT SELECT ON OBJECT::reporting.operator_view TO operator_reader;
                """
            );
            using (var migrationReader = new SqlConnection(options.ConnectionString))
            {
                migrationReader
                    .QuerySingle<int>(
                        "SELECT COUNT(*) FROM sys.synonyms WHERE name = 'operator_synonym' AND schema_id = SCHEMA_ID('reporting')"
                    )
                    .Should()
                    .Be(0);
            }
            using var operatorReader = new SqlConnection(primary.Primary.ConnectionString);
            operatorReader.Open();
            operatorReader.Execute("EXECUTE AS USER = 'operator_reader'");
            operatorReader.QuerySingle<string>("SELECT USER_NAME()").Should().Be("operator_reader");
            const string readView = "SELECT COUNT_BIG(*) FROM reporting.operator_view";
            operatorReader.QuerySingle<long>(readView).Should().Be(0);

            DryRun(1).Should().Contain("district [Blocked]").And.Contain(restricted);
            operatorReader.QuerySingle<long>(readView).Should().Be(0);
            db.Execute("REVOKE VIEW DEFINITION ON SCHEMA::reporting FROM reporting_readers");
            DryRun(1).Should().Contain("district [Blocked]").And.Contain(_index.QualifiedName);
        }
        finally
        {
            // Disconnect any closing reader session before removing the login for this disposable primary.
            db.Execute($"ALTER DATABASE CURRENT SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP LOGIN {login}");
        }
    }

    [TestCase("named index", "synonym")]
    [TestCase("named index", "database-qualified synonym")]
    [TestCase("named forceseek", "synonym")]
    [TestCase("numeric index", "table")]
    [TestCase("numeric index", "synonym")]
    [TestCase("numeric forceseek", "table")]
    [TestCase("numeric forceseek", "synonym")]
    public void It_blocks_the_whole_selection_for_an_index_hint(string hintKind, string reference)
    {
        var db = _source.Connection;
        string table = $"[{_index.Schema}].[{_index.Table}]";
        int indexId = EnabledSourceIndexId();
        string database = reference == "database-qualified synonym" ? $"[{db.Database}]." : "";
        string source = reference == "table" ? table : "dbo.operator_synonym";
        db.Execute($"CREATE SYNONYM dbo.operator_synonym FOR {database}{table}");
        try
        {
            string view = $"VIEW dbo.operator_view AS SELECT t.[{_index.FirstKey}] FROM {source} AS t";
            string hint = hintKind switch
            {
                "named index" => $"INDEX([{_index.Name}])",
                "named forceseek" => $"FORCESEEK([{_index.Name}] ([{_index.FirstKey}]))",
                "numeric index" => $"INDEX /* local index ID */ ({indexId})",
                "numeric forceseek" => $"FORCESEEK({indexId} ([{_index.FirstKey}]))",
                _ => throw new ArgumentOutOfRangeException(nameof(hintKind)),
            };
            string predicate = $"WHERE t.[{_index.FirstKey}] = 1";
            db.Execute($"CREATE {view} WITH ({hint}) {predicate}");
            AssertHintBlocksUpgrade($"{view} {predicate}", () =>
                db.QuerySingle<int>("SELECT COUNT(*) FROM dbo.operator_view").Should().Be(0)
            );
        }
        finally
        {
            db.Execute("DROP VIEW IF EXISTS dbo.operator_view; DROP SYNONYM dbo.operator_synonym;");
        }
    }

    [Test]
    public void It_blocks_an_index_hint_in_a_database_ddl_trigger_before_any_writes()
    {
        var db = _source.Connection;
        // Replacing indexes does not fire CREATE_VIEW. The next view creation would fail after the drop.
        string trigger = $"""
            TRIGGER operator_trigger ON DATABASE FOR CREATE_VIEW AS
            DECLARE @rows bigint;
            SELECT @rows = COUNT_BIG(*) FROM [{_index.Schema}].[{_index.Table}]
            """;
        db.Execute($"CREATE {trigger} WITH (INDEX([{_index.Name}]))");
        try
        {
            AssertHintBlocksUpgrade(trigger, () =>
            {
                db.Execute("CREATE VIEW dbo.trigger_probe AS SELECT 1 AS id");
                db.Execute("DROP VIEW dbo.trigger_probe");
            });
        }
        finally
        {
            db.Execute("DROP TRIGGER operator_trigger ON DATABASE; DROP VIEW IF EXISTS dbo.trigger_probe;");
        }
    }

    private void AssertHintBlocksUpgrade(string unhintedModule, Action exerciseModule)
    {
        using var cms = new CmsTestDatabase(DatabaseProvider.Mssql);
        cms.Create();
        cms.DeployThrough(CmsTestDatabase.BaselineEnd);
        var baseline = Journal(cms);
        int indexId = EnabledSourceIndexId();
        exerciseModule();

        var identity = new DmsSchemaIdentity(DmsReleaseInventory.Load());
        var selection = new UpgradeSelection(cms.Selection, [_source.Primary]);
        using var output = new StringWriter();
        var command = UpgradeCommand.CreatePreflight(output, output, identity, new(identity));
        foreach (var mode in new[] { UpgradeMode.DryRun, UpgradeMode.Apply })
        {
            output.GetStringBuilder().Clear();
            command.Run(mode, selection).Should().Be(1, "{0}", output);
            output
                .ToString()
                .Should()
                .Contain("cms [Pending]")
                .And.Contain("8.1.0 [Blocked]")
                .And.Contain(_index.QualifiedName);
            Journal(cms).Should().Equal(baseline);
            EnabledSourceIndexId().Should().Be(indexId);
            exerciseModule();
        }

        _source.Connection.Execute($"ALTER {unhintedModule}");
        output.GetStringBuilder().Clear();
        command.Run(UpgradeMode.DryRun, selection).Should().Be(0, "{0}", output);
        output.ToString().Should().Contain("8.1.0 [Pending]");
    }

    [Test]
    public void It_preserves_views_with_an_index_name_in_a_comment_or_a_longer_index_hint()
    {
        const DatabaseProvider provider = DatabaseProvider.Mssql;
        using var cms = new CmsTestDatabase(provider);
        cms.Create();
        cms.DeployThrough(CmsTestDatabase.BaselineEnd);
        using var primary = new DmsTestDatabase(provider);
        primary.CreateEmpty("district", schemaSet);
        primary.Provision("source");
        var db = primary.Connection;
        string table = $"[{_index.Schema}].[{_index.Table}]";
        string operatorIndex = $"{_index.Name}_operator";
        db.Execute($"CREATE INDEX [{operatorIndex}] ON {table} ([{_index.FirstKey}])");
        db.Execute(
            $"CREATE VIEW dbo.commented AS SELECT [{_index.FirstKey}] FROM {table} /* formerly {_index.Name} */"
        );
        db.Execute(
            $"CREATE VIEW dbo.hinted AS SELECT [{_index.FirstKey}] FROM {table} WITH (INDEX([{operatorIndex}]))"
        );
        void VerifyViews()
        {
            db.QuerySingle<int>("SELECT COUNT(*) FROM dbo.commented").Should().Be(0);
            db.QuerySingle<int>("SELECT COUNT(*) FROM dbo.hinted").Should().Be(0);
        }
        VerifyViews();
        var identity = new DmsSchemaIdentity(DmsReleaseInventory.Load());
        var selection = new UpgradeSelection(cms.Selection, [primary.Primary]);
        using var output = new StringWriter();
        var command = UpgradeCommand.CreatePreflight(output, output, identity, new(identity));
        command.Run(UpgradeMode.DryRun, selection).Should().Be(0, "{0}", output);
        output.ToString().Should().Contain("district [Pending]");
        output.GetStringBuilder().Clear();
        command.Run(UpgradeMode.Apply, selection).Should().Be(0, "{0}", output);
        _changes.Inspect(db, provider).State.Should().Be(UpgradeState.Target);
        VerifyViews();
    }

    [Test]
    public void It_scopes_numeric_hints_to_their_table_and_ignores_bare_seeks_and_predicate_literals()
    {
        var db = _source.Connection;
        using var tx = db.BeginTransaction();
        string table = $"[{_index.Schema}].[{_index.Table}]";
        int indexId = EnabledSourceIndexId(tx);
        CreateOperatorTable(tx, indexId);
        db.Execute($"CREATE SYNONYM dbo.operator_synonym FOR {table}", transaction: tx);
        db.Execute(
            $"""
            CREATE VIEW dbo.operator_view AS
            SELECT a.[{_index.FirstKey}] FROM dbo.operator_synonym a WITH (FORCESEEK)
            JOIN dbo.operator_table b WITH (INDEX = {indexId}) ON b.k = a.[{_index.FirstKey}]
            WHERE a.[{_index.FirstKey}] = {indexId}
            """,
            transaction: tx
        );
        db.QuerySingle<int>("SELECT COUNT(*) FROM dbo.operator_view", transaction: tx).Should().Be(0);
        var result = InspectAsReader(tx);
        result.State.Should().Be(UpgradeState.Pending, "{0}", result.Detail);
    }

    [Test]
    public void It_blocks_a_matching_hint_when_the_catalog_cannot_bind_the_hinted_cte()
    {
        var db = _source.Connection;
        using var tx = db.BeginTransaction();
        db.Execute("CREATE TABLE dbo.source_rows (id int)", transaction: tx);
        db.Execute(
            $"""
            CREATE PROCEDURE dbo.operator_proc AS
            SELECT id FROM source_rows;
            WITH source_rows AS (SELECT [{_index.FirstKey}] FROM [{_index.Schema}].[{_index.Table}])
            SELECT [{_index.FirstKey}] FROM source_rows WITH (INDEX([{_index.Name}]))
            """,
            transaction: tx
        );
        using (var results = db.QueryMultiple("EXEC dbo.operator_proc", transaction: tx))
        {
            results.Read<int>().Should().BeEmpty();
            results.Read<long>().Should().BeEmpty();
        }
        AssertIndexBlocked(tx);
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void It_resolves_a_query_hint_to_the_exposed_table_in_the_same_statement(
        bool hintReleaseTable,
        bool named
    )
    {
        var db = _source.Connection;
        using var tx = db.BeginTransaction();
        int indexId = EnabledSourceIndexId(tx);
        db.Execute(
            $"CREATE SYNONYM dbo.operator_synonym FOR [{_index.Schema}].[{_index.Table}]",
            transaction: tx
        );
        CreateOperatorTable(tx, indexId);
        db.Execute($"CREATE INDEX [{_index.Name}] ON dbo.operator_table (k)", transaction: tx);
        string operand = named ? $"[{_index.Name.ToLowerInvariant()}]" : indexId.ToString();
        string hint = $"OPTION (TABLE HINT(T, INDEX({operand})))";
        db.Execute(
            $"""
            CREATE PROCEDURE dbo.operator_proc AS
            SELECT COUNT(*) FROM dbo.operator_synonym t {(hintReleaseTable ? hint : "")};
            SELECT COUNT(*) FROM dbo.operator_table t {(hintReleaseTable ? "" : hint)};
            """,
            transaction: tx
        );
        using (var counts = db.QueryMultiple("EXEC dbo.operator_proc", transaction: tx))
        {
            counts.ReadSingle<int>().Should().Be(0);
            counts.ReadSingle<int>().Should().Be(0);
        }
        var result = InspectAsReader(tx);
        if (hintReleaseTable)
        {
            result.State.Should().Be(UpgradeState.Blocked, "{0}", result.Detail);
            result.Detail.Should().Contain(_index.QualifiedName);
        }
        else
        {
            result.State.Should().Be(UpgradeState.Pending, "{0}", result.Detail);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void It_blocks_a_hinted_view_with_denied_definition(bool canSelectView)
    {
        using var tx = _source.Connection.BeginTransaction();
        CreateView(tx, hint: $"WITH (INDEX([{_index.Name}]))");
        if (canSelectView)
        {
            _source.Connection.Execute(
                "GRANT SELECT ON dbo.operator_view TO upgrade_reader",
                transaction: tx
            );
        }
        AssertIndexBlocked(tx);
        _source.Connection.Execute(
            "DENY VIEW DEFINITION ON dbo.operator_view TO upgrade_reader",
            transaction: tx
        );
        AssertIndexBlocked(tx);
    }

    [Test]
    public void It_allows_a_synonym_hint_on_a_matching_index_in_another_database()
    {
        using var other = new CmsTestDatabase(DatabaseProvider.Mssql);
        other.Create();
        string table = $"[{_index.Schema}].[{_index.Table}]";
        other.Connection.Execute($"CREATE SCHEMA [{_index.Schema}]");
        other.Connection.Execute($"CREATE TABLE {table} (k int, INDEX [{_index.Name}] (k))");

        using var tx = _source.Connection.BeginTransaction();
        _source.Connection.Execute(
            $"CREATE SYNONYM dbo.operator_synonym FOR [{other.Connection.Database}].{table}",
            transaction: tx
        );
        _source.Connection.Execute(
            $"CREATE VIEW dbo.operator_view AS SELECT k FROM dbo.operator_synonym WITH (INDEX([{_index.Name}]))",
            transaction: tx
        );
        _source
            .Connection.QuerySingle<int>("SELECT COUNT(*) FROM dbo.operator_view", transaction: tx)
            .Should()
            .Be(0);
        var result = InspectAsReader(tx);
        result.State.Should().Be(UpgradeState.Pending, "{0}", result.Detail);
    }

    [Test]
    public void It_blocks_an_encrypted_view_on_the_affected_table()
    {
        using var tx = _source.Connection.BeginTransaction();
        CreateView(tx, options: "WITH ENCRYPTION");
        AssertIndexBlocked(tx);
    }

    [Test]
    public void It_allows_a_readable_unhinted_view_and_a_check_constraint_on_the_affected_table()
    {
        using var tx = _source.Connection.BeginTransaction();
        CreateView(tx);
        _source.Connection.Execute(
            $"ALTER TABLE [{_index.Schema}].[{_index.Table}] ADD CONSTRAINT CK_operator CHECK ([{_index.FirstKey}] > 0)",
            transaction: tx
        );
        var result = InspectAsReader(tx);
        result.State.Should().Be(UpgradeState.Pending, "{0}", result.Detail);
    }

    private void CreateOperatorTable(DbTransaction tx, int indexId)
    {
        var db = _source.Connection;
        // Give another table an index with the same ID as the obsolete release index.
        db.Execute("CREATE TABLE dbo.operator_table (k bigint PRIMARY KEY)", transaction: tx);
        for (int id = 2; id <= indexId; id++)
        {
            db.Execute($"CREATE INDEX ix_{id} ON dbo.operator_table (k)", transaction: tx);
        }
    }

    private static (int, string, DateTime)[] Journal(CmsTestDatabase cms) =>
        cms
            .Connection.Query<(int, string, DateTime)>(
                $"SELECT Id, ScriptName, Applied FROM {cms.JournalTable} ORDER BY Id"
            )
            .ToArray();

    private int EnabledSourceIndexId(DbTransaction? transaction = null) =>
        _source.Connection.QuerySingle<int>(
            "SELECT index_id FROM sys.indexes WHERE object_id = OBJECT_ID(@table) AND name = @Name AND is_disabled = 0",
            new { table = $"[{_index.Schema}].[{_index.Table}]", _index.Name },
            transaction
        );

    private void CreateView(DbTransaction tx, string options = "", string hint = "") =>
        _source.Connection.Execute(
            $"CREATE VIEW dbo.operator_view {options} AS SELECT [{_index.FirstKey}] FROM [{_index.Schema}].[{_index.Table}] {hint}",
            transaction: tx
        );

    private void AssertIndexBlocked(DbTransaction tx)
    {
        var result = InspectAsReader(tx);
        result.State.Should().Be(UpgradeState.Blocked, "{0}", result.Detail);
        result.Detail.Should().Contain(_index.QualifiedName);
    }

    private DatabaseInspection InspectAsReader(DbTransaction tx)
    {
        _source.Connection.Execute("EXECUTE AS USER = 'upgrade_reader'", transaction: tx);
        try
        {
            return _changes.Inspect(_source.Connection, DatabaseProvider.Mssql, tx);
        }
        finally
        {
            _source.Connection.Execute("REVERT", transaction: tx);
        }
    }
}
