// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using Dapper;
using FluentAssertions;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture]
[Category("DmsPrimaryUpgrade")]
[NonParallelizable]
internal class Given_a_pilot_primary_upgrade
{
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
            ? "RAISE EXCEPTION 'interrupted'"
            : $"DROP INDEX \"{removed.Schema}\".\"{removed.Name}\"";
        string msFault = rejectDdl
            ? "THROW 50001, 'interrupted', 1"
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
            complete.Log.Should().NotContain("[Pending]");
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
