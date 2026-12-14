// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Npgsql;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture]
[Category("DmsPrimaryUpgrade")]
[NonParallelizable]
internal class Given_a_pilot_primary_upgrade
{
    private const string CmsOnlyNotice = "CMS only. No DMS primaries were selected.";

    [TestCase(DatabaseProvider.Postgresql)]
    [TestCase(DatabaseProvider.Mssql)]
    public void It_reports_a_cms_only_selection_and_upgrades_the_selected_cms(DatabaseProvider provider)
    {
        using var cms = new CmsTestDatabase(provider);
        cms.Create();
        cms.DeployThrough(CmsTestDatabase.BaselineEnd);
        var selection = new UpgradeSelection(cms.Selection, []);
        string id = provider == DatabaseProvider.Postgresql ? "schemaversionsid" : "Id";
        (int Id, string Script, DateTime Applied)[] Journal() =>
            cms
                .Connection.Query<(int, string, DateTime)>(
                    $"SELECT {id}, ScriptName, Applied FROM {cms.JournalTable} ORDER BY {id}"
                )
                .ToArray();

        var baseline = Journal();
        var dryRun = Run("dry-run", selection);
        dryRun.Exit.Should().Be(0, dryRun.Log);
        dryRun.Log.Should().Contain(CmsOnlyNotice).And.Contain("cms [Pending]");
        Journal().Should().Equal(baseline);

        var apply = Run("apply", selection);
        apply.Exit.Should().Be(0, apply.Log);
        apply.Log.Should().Contain(CmsOnlyNotice).And.Contain("cms [Pending]").And.Contain("cms [Target]");
        Journal()
            .Select(row => row.Script)
            .Should()
            .BeEquivalentTo(CmsJournal.DeployableResourceNames(provider));

        var rerun = Run("dry-run", selection);
        rerun.Exit.Should().Be(0, rerun.Log);
        rerun.Log.Should().Contain(CmsOnlyNotice).And.Contain("cms [Target]").And.NotContain("[Pending]");
    }

    [TestCase(DatabaseProvider.Postgresql)]
    [TestCase(DatabaseProvider.Mssql)]
    public void It_reports_readable_indexes_alongside_a_blocked_cache(DatabaseProvider provider)
    {
        const string schemaSet = "ds-5.2-tpdm-sample-homograph";
        using var primary = new DmsTestDatabase(provider);
        primary.CreateEmpty("district", schemaSet);
        primary.Provision("source");
        primary.Connection.Execute(
            provider == DatabaseProvider.Postgresql
                ? """ALTER TABLE dms."DocumentCache" DROP CONSTRAINT "CK_DocumentCache_JsonObject" """
                : "ALTER TABLE dms.DocumentCache DROP CONSTRAINT CK_DocumentCache_IsJsonObject"
        );
        var inventory = DmsReleaseInventory.Load();
        var changes = inventory.SchemaSets[schemaSet].LoadIndexChanges(provider)!;
        var identity = new DmsSchemaIdentity(inventory);
        using var cms = new CmsTestDatabase(provider);
        cms.Create();
        cms.DeployThrough(CmsTestDatabase.BaselineEnd);

        void Verify(UpgradeState indexState, string indexDetail)
        {
            var result = identity.InspectPrimary(primary.Connection, primary.Primary).Result;
            result.State.Should().Be(UpgradeState.Blocked);
            result.Detail.Should().Contain("object check").And.Contain(indexDetail);
            AssertSelectionRemainsBlocked(cms, primary.Primary, result.Detail);
            changes.Inspect(primary.Connection, provider).State.Should().Be(indexState);
            primary.Connection.ExecuteScalar<int>("""SELECT COUNT(*) FROM dms."Document" """).Should().Be(0);
        }

        Verify(UpgradeState.Pending, "The complete source index set requires migration.");
        using (var transaction = primary.Connection.BeginTransaction())
        {
            changes.Apply(primary.Connection, provider, transaction).Should().BeNull();
            transaction.Commit();
        }
        Verify(UpgradeState.Target, "All target indexes are present and obsolete indexes are absent.");
        var obsolete = changes.SourceOnly[0];
        primary.Connection.Execute(
            $"""CREATE INDEX "{obsolete.Name}" ON "{obsolete.Schema}"."{obsolete.Table}" ("{obsolete.SecondKey}")"""
        );
        Verify(UpgradeState.Blocked, obsolete.QualifiedName);
    }

    [Test]
    public void It_preserves_the_blocked_cache_when_index_metadata_cannot_be_read()
    {
        const DatabaseProvider provider = DatabaseProvider.Postgresql;
        using var primary = new DmsTestDatabase(provider);
        primary.CreateEmpty("district", "ds-5.2-tpdm-sample-homograph");
        primary.Provision("source");
        primary.SeedRequiredSchoolYears();
        primary.Connection.Execute("REVOKE EXECUTE ON FUNCTION pg_catalog.pg_get_indexdef(oid) FROM PUBLIC");
        var options = new NpgsqlConnectionStringBuilder(primary.Primary.ConnectionString)
        {
            Options = "-c role=pg_read_all_data",
        };
        var reader = new DatabaseSelection(
            primary.Primary.Label,
            provider,
            options.ConnectionString,
            primary.Primary.SchemaSet
        );
        using var connection = ConnectedDatabaseInspector.CreateConnection(reader);
        connection.Open();
        var identity = new DmsSchemaIdentity(DmsReleaseInventory.Load());
        // With a healthy cache, the index permission failure must reach the caller.
        var read = () => identity.InspectPrimary(connection, reader);
        read.Should()
            .Throw<PostgresException>()
            .Where(e =>
                e.SqlState == PostgresErrorCodes.InsufficientPrivilege
                && e.MessageText.Contains("pg_get_indexdef")
            );

        primary.Connection.Execute(
            """ALTER TABLE dms."DocumentCache" DROP CONSTRAINT "CK_DocumentCache_JsonObject" """
        );
        using (var transaction = connection.BeginTransaction())
        {
            var result = identity.InspectPrimary(connection, reader, transaction).Result;
            result.State.Should().Be(UpgradeState.Blocked);
            result.Detail.Should().Contain("validated object check");
            // PostgreSQL aborts the transaction on the failed index read, proving the query was attempted.
            var probe = () => connection.ExecuteScalar<int>("SELECT 1", transaction: transaction);
            probe
                .Should()
                .Throw<PostgresException>()
                .Where(e => e.SqlState == PostgresErrorCodes.InFailedSqlTransaction);
            transaction.Rollback();
        }
        var inspection = identity.Inspect(connection, reader);
        inspection.State.Should().Be(UpgradeState.Blocked);
        inspection.Detail.Should().Contain("validated object check");
        using var cms = new CmsTestDatabase(provider);
        cms.Create();
        cms.DeployThrough(CmsTestDatabase.BaselineEnd);
        AssertSelectionRemainsBlocked(cms, reader, inspection.Detail);
    }

    private static void AssertSelectionRemainsBlocked(
        CmsTestDatabase cms,
        DatabaseSelection primary,
        string detail
    )
    {
        string[] Journal() =>
            cms
                .Connection.Query<string>($"SELECT ScriptName FROM {cms.JournalTable} ORDER BY ScriptName")
                .ToArray();
        var baseline = Journal();
        foreach (string verb in new[] { "dry-run", "apply" })
        {
            var (exit, log) = Run(verb, new UpgradeSelection(cms.Selection, [primary]));
            exit.Should().Be(1, log);
            log.Should().Contain("cms [Pending]").And.Contain($"{primary.Label} [Blocked] {detail}");
            Journal().Should().Equal(baseline);
        }
    }

    [TestCase(DatabaseProvider.Postgresql, "ds-5.2-tpdm-sample-homograph", true)]
    [TestCase(DatabaseProvider.Postgresql, "ds-6.1-sample-homograph", false)]
    [TestCase(DatabaseProvider.Mssql, "ds-5.2-tpdm-sample-homograph", true)]
    [TestCase(DatabaseProvider.Mssql, "ds-6.1-sample-homograph", false)]
    public void It_preflights_the_whole_selection_and_recovers_each_transaction_boundary(
        DatabaseProvider provider,
        string schemaSet,
        bool rejectDdl
    )
    {
        using var cms = new CmsTestDatabase(provider);
        using var source = new DmsTestDatabase(provider);
        using var fresh = new DmsTestDatabase(provider);
        cms.Create();
        cms.DeployThrough(CmsTestDatabase.BaselineEnd);
        source.CreateEmpty("first", schemaSet);
        source.Provision("source");
        fresh.CreateEmpty("last", schemaSet);
        fresh.Provision("target");
        var selection = new UpgradeSelection(cms.Selection, [source.Primary, fresh.Primary]);
        var inventory = DmsReleaseInventory.Load();
        var identity = new DmsSchemaIdentity(inventory);
        var catalogOnlyTarget = identity.InspectPrimary(fresh.Connection, fresh.Primary);
        catalogOnlyTarget.Result.State.Should().Be(UpgradeState.Pending, catalogOnlyTarget.Result.Detail);
        catalogOnlyTarget.ConvertCache.Should().BeFalse();
        catalogOnlyTarget.PendingIndexes.Should().BeNull();
        catalogOnlyTarget.MissingSchoolYears.Should().Equal(Enumerable.Range(2038, 13));
        fresh.SeedRequiredSchoolYears();
        var changes = inventory.SchemaSets[schemaSet].LoadIndexChanges(provider)!;
        bool postgres = provider == DatabaseProvider.Postgresql;
        var index = changes.SourceOnly[0];
        string table = $"\"{index.Schema}\".\"{index.Table}\"";
        source.Connection.Execute($"CREATE INDEX operator_index ON {table} (\"{index.SecondKey}\")");
        SeedCache(source.Connection, postgres);
        var original = ReadRow(source.Connection, postgres);
        string[] Journal() =>
            cms
                .Connection.Query<string>($"SELECT ScriptName FROM {cms.JournalTable} ORDER BY ScriptName")
                .ToArray();
        var baselineJournal = Journal();

        // A different definition under an obsolete release name on the last primary blocks even the CMS.
        fresh.Connection.Execute($"CREATE INDEX \"{index.Name}\" ON {table} (\"{index.SecondKey}\")");
        foreach (string verb in new[] { "dry-run", "apply" })
        {
            var blocked = Run(verb, selection);
            blocked.Exit.Should().Be(1, blocked.Log);
            blocked
                .Log.Should()
                .Contain("cms [Pending]")
                .And.Contain("first [Pending]")
                .And.Contain("last [Blocked]")
                .And.Contain(index.QualifiedName);
            Journal().Should().Equal(baselineJournal);
            if (!postgres)
            {
                MssqlCacheSchema
                    .Inspect(source.Connection, MssqlCacheTarget.NativeJson)
                    .State.Should()
                    .Be(UpgradeState.Pending);
            }
            changes.Inspect(source.Connection, provider).State.Should().Be(UpgradeState.Pending);
            ReadRow(source.Connection, postgres).Should().Be(original);
        }
        fresh.Connection.Execute(
            postgres
                ? $"DROP INDEX \"{index.Schema}\".\"{index.Name}\""
                : $"DROP INDEX \"{index.Name}\" ON {table}"
        );
        var dry = Run("dry-run", selection);
        dry.Exit.Should().Be(0, dry.Log);
        dry.Log.Should().Contain("first [Pending]").And.Contain("last [Target]");

        // Exercise both a failing CREATE and a successful DDL batch that leaves the wrong catalog.
        var failAt = changes.TargetOnly[^2];
        var removed = changes.TargetOnly[0];
        string pgFault = rejectDdl
            ? "RAISE EXCEPTION 'private index error'"
            : $"DROP INDEX \"{removed.Schema}\".\"{removed.Name}\"";
        string msFault = rejectDdl
            ? "THROW 50001, 'private index error', 1"
            : $"DROP INDEX \"{removed.Name}\" ON \"{removed.Schema}\".\"{removed.Table}\"";
        source.Connection.Execute(
            postgres
                ? $"""
                CREATE FUNCTION public.interrupt_upgrade() RETURNS event_trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF EXISTS (SELECT FROM pg_event_trigger_ddl_commands() e
                               JOIN pg_class i ON i.oid = e.objid WHERE i.relname = '{failAt.Name}') THEN
                        {pgFault};
                    END IF;
                END $$;
                CREATE EVENT TRIGGER interrupt_upgrade ON ddl_command_end WHEN TAG IN ('CREATE INDEX')
                EXECUTE FUNCTION public.interrupt_upgrade()
                """
                : $"""
                CREATE TRIGGER interrupt_upgrade ON DATABASE FOR CREATE_INDEX AS
                IF CHARINDEX('{failAt.Name}', EVENTDATA().value('(/EVENT_INSTANCE/TSQLCommand/CommandText)[1]', 'nvarchar(max)')) > 0
                    {msFault};
                """
        );
        var failed = Run("apply", selection);
        failed.Exit.Should().Be(1, failed.Log);
        failed
            .Log.Should()
            .Contain("first [Stopped]")
            .And.Contain(rejectDdl ? failAt.QualifiedName : removed.QualifiedName)
            .And.Contain("Completed in this apply: cms")
            .And.Contain("rerun dry-run over the whole selection");
        if (rejectDdl)
        {
            string code = postgres ? "PostgreSQL SQLSTATE P0001" : "SQL Server error 50001";
            failed
                .Log.Should()
                .Contain($"CREATE INDEX failed before commit at {failAt.QualifiedName}. {code}.")
                .And.NotContain("private index error");
        }
        changes.Inspect(source.Connection, provider).State.Should().Be(UpgradeState.Pending);
        source
            .Connection.ExecuteScalar<int>("""SELECT COUNT(*) FROM edfi."SchoolYearType" """)
            .Should()
            .Be(0);
        source.Connection.ExecuteScalar<int>("""SELECT COUNT(*) FROM dms."Document" """).Should().Be(1);
        source
            .Connection.ExecuteScalar<int>("""SELECT COUNT(*) FROM dms."DocumentProjectionWork" """)
            .Should()
            .Be(0);
        if (!postgres)
        {
            MssqlCacheSchema
                .Inspect(source.Connection, MssqlCacheTarget.NativeJson)
                .State.Should()
                .Be(UpgradeState.Pending);
        }
        ReadRow(source.Connection, postgres).Should().Be(original);
        source.Connection.Execute(
            postgres
                ? "DROP EVENT TRIGGER interrupt_upgrade; DROP FUNCTION public.interrupt_upgrade()"
                : "DROP TRIGGER interrupt_upgrade ON DATABASE"
        );

        dry = Run("dry-run", selection);
        dry.Exit.Should().Be(0, dry.Log);
        dry.Log.Should().Contain("cms [Target]").And.Contain("first [Pending]").And.Contain("last [Target]");
        if (rejectDdl)
        {
            using var output = new StringWriter();
            using var errors = new StringWriter();
            var lostAck = new DmsPrimaryUpgrade(identity, commit: tx =>
            {
                tx.Commit();
                throw new IOException("lost acknowledgement");
            });
            UpgradeCommand
                .CreatePreflight(output, errors, identity, lostAck)
                .Run(UpgradeMode.Apply, selection)
                .Should()
                .Be(1);
            errors.ToString().Should().Contain("first [Stopped]").And.Contain("commit outcome is unknown");
        }
        else
        {
            var retry = Run("apply", selection);
            retry.Exit.Should().Be(0, retry.Log);
            retry.Log.Should().Contain("first [Pending]").And.Contain("first [Target]");
        }
        DmsTargetComparison.Compare(fresh.Primary, source.Primary).Should().BeEmpty();
        var stored = ReadRow(source.Connection, postgres);
        (stored.Id, stored.Uuid, stored.Version, stored.Etag)
            .Should()
            .Be((original.Id, original.Uuid, original.Version, original.Etag));
        using var before = JsonDocument.Parse(original.Json);
        using var after = JsonDocument.Parse(stored.Json);
        JsonElement.DeepEquals(before.RootElement, after.RootElement).Should().BeTrue();
        source
            .Connection.ExecuteScalar<int>(
                postgres
                    ? "SELECT count(*) FROM pg_indexes WHERE schemaname = @Schema AND tablename = @Table AND indexname = 'operator_index'"
                    : "SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(@QualifiedTable) AND name = 'operator_index'",
                new
                {
                    index.Schema,
                    index.Table,
                    QualifiedTable = table,
                }
            )
            .Should()
            .Be(1);
        foreach (string verb in new[] { "dry-run", "apply" })
        {
            var complete = Run(verb, selection);
            complete.Exit.Should().Be(0, complete.Log);
            complete
                .Log.Should()
                .Contain("cms [Target]")
                .And.Contain("first [Target]")
                .And.Contain("last [Target]");
            complete.Log.Should().NotContain("[Pending]").And.NotContain(CmsOnlyNotice);
            ReadRow(source.Connection, postgres).Should().Be(stored);
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void It_only_applies_the_pending_sql_server_component(bool nativeCache)
    {
        const DatabaseProvider provider = DatabaseProvider.Mssql;
        const string schemaSet = "ds-5.2-tpdm-sample-homograph";
        using var cms = new CmsTestDatabase(provider);
        using var source = new DmsTestDatabase(provider);
        cms.Create();
        CmsUpgrade.Deploy(cms.Selection);
        source.CreateEmpty("mixed", schemaSet);
        source.Provision("source");
        source.SeedRequiredSchoolYears();
        SeedCache(source.Connection, false);
        var inventory = DmsReleaseInventory.Load();
        var changes = inventory.SchemaSets[schemaSet].LoadIndexChanges(provider)!;
        using (var transaction = source.Connection.BeginTransaction())
        {
            if (nativeCache)
            {
                MssqlCacheUpgrade.Convert(source.Connection, transaction);
                MssqlCacheUpgrade.VerifyRows(source.Connection, transaction).Should().BeNull();
            }
            else
            {
                changes.Apply(source.Connection, provider, transaction).Should().BeNull();
            }
            transaction.Commit();
        }

        var selection = new UpgradeSelection(cms.Selection, [source.Primary]);
        var identity = new DmsSchemaIdentity(inventory);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var command = UpgradeCommand.CreatePreflight(output, error, identity, new(identity));
        foreach (
            var (mode, pending) in new[]
            {
                (UpgradeMode.DryRun, true),
                (UpgradeMode.Apply, true),
                (UpgradeMode.Apply, false),
            }
        )
        {
            var sql = new List<string>();
            output.GetStringBuilder().Clear();
            SqlClientCommandTrace
                .Observe(
                    cmd =>
                    {
                        if (cmd.Connection!.Database == source.Connection.Database)
                        {
                            sql.Add(cmd.CommandText);
                        }
                    },
                    () => command.Run(mode, selection)
                )
                .Should()
                .Be(0, output.ToString() + error);
            output.ToString().Should().Contain(pending ? "mixed [Pending]" : "mixed [Target]");
            bool writing = mode == UpgradeMode.Apply && pending;
            sql.Exists(s => s.StartsWith("DROP INDEX", StringComparison.Ordinal))
                .Should()
                .Be(writing && nativeCache);
            sql.Exists(s => s.Contains("ALTER TABLE dms.DocumentCache")).Should().Be(writing && !nativeCache);
            sql.Exists(s => s.Contains("FROM dms.DocumentCache", StringComparison.OrdinalIgnoreCase))
                .Should()
                .Be(pending && !nativeCache);
            sql.Exists(s => s.Contains("INSERT INTO edfi.\"SchoolYearType\"", StringComparison.Ordinal))
                .Should()
                .BeFalse();
        }
        changes.Inspect(source.Connection, provider).State.Should().Be(UpgradeState.Target);
        MssqlCacheSchema
            .Inspect(source.Connection, MssqlCacheTarget.NativeJson)
            .State.Should()
            .Be(UpgradeState.Target);
    }

    private static void SeedCache(DbConnection connection, bool postgres)
    {
        string json = postgres ? "'{\"amount\":1.00}'::jsonb" : "N'{ \"amount\" : 1.00 }'";
        connection.Execute(
            $"""
            INSERT INTO dms."Document" ("DocumentUuid", "ResourceKeyId")
            SELECT @Uuid, "ResourceKeyId" FROM dms."ResourceKey"
            WHERE "ProjectName" = 'Ed-Fi' AND "ResourceName" = 'AcademicHonorCategoryDescriptor';
            INSERT INTO dms."DocumentCache" ("DocumentId", "DocumentUuid", "ProjectName", "ResourceName", "ResourceVersion",
                "ContentVersion", "StreamEtag", "LastModifiedAt", "ContentCreatedAt", "DocumentJson")
            SELECT d."DocumentId", d."DocumentUuid", k."ProjectName", k."ResourceName", k."ResourceVersion",
                d."ContentVersion", 'EtAg ', CURRENT_TIMESTAMP, CURRENT_TIMESTAMP, {json}
            FROM dms."Document" d JOIN dms."ResourceKey" k ON k."ResourceKeyId" = d."ResourceKeyId"
            """,
            new { Uuid = Guid.NewGuid() }
        );
    }

    private static (long Id, Guid Uuid, long Version, string Etag, string Json) ReadRow(
        DbConnection db,
        bool postgres
    ) =>
        db.QuerySingle<(long, Guid, long, string, string)>(
            postgres
                ? """SELECT "DocumentId", "DocumentUuid", "ContentVersion", encode(convert_to("StreamEtag", 'UTF8'), 'hex'), "DocumentJson"::text FROM dms."DocumentCache" """
                : """SELECT DocumentId, DocumentUuid, ContentVersion, CONVERT(varchar(128), CONVERT(varbinary(64), StreamEtag), 2), CONVERT(nvarchar(max), DocumentJson) FROM dms.DocumentCache"""
        );

    private static (int Exit, string Log) Run(string verb, UpgradeSelection selection)
    {
        string settings = Path.GetTempFileName();
        try
        {
            var start = new ProcessStartInfo("dotnet")
            {
                ArgumentList = { typeof(UpgradeCommand).Assembly.Location, verb, "--settings", settings },
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            object Entry(DatabaseSelection db, string variable)
            {
                start.Environment[variable] = db.ConnectionString;
                string provider = db.Provider == DatabaseProvider.Postgresql ? "postgresql" : "mssql";
                return db.SchemaSet is null
                    ? new
                    {
                        label = db.Label,
                        provider,
                        connectionStringEnvironmentVariable = variable,
                    }
                    : new
                    {
                        label = db.Label,
                        provider,
                        connectionStringEnvironmentVariable = variable,
                        schemaSet = db.SchemaSet,
                    };
            }
            File.WriteAllText(
                settings,
                JsonSerializer.Serialize(
                    new
                    {
                        cms = Entry(selection.Cms, "PILOT_CMS"),
                        primaries = selection
                            .Primaries.Select((db, i) => Entry(db, $"PILOT_DMS_{i}"))
                            .ToArray(),
                    }
                )
            );
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            return (process.ExitCode, stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult());
        }
        finally
        {
            File.Delete(settings);
        }
    }
}
