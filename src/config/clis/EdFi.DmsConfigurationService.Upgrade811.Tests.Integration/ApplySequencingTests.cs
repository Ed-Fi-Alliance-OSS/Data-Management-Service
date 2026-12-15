// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using FluentAssertions;
using Npgsql;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture]
[NonParallelizable]
internal class Given_a_pending_cms_and_ordered_primaries
{
    private readonly CmsTestDatabase _cms = new(DatabaseProvider.Mssql);
    private readonly DmsTestDatabase _west = new(DatabaseProvider.Mssql);
    private readonly DmsTestDatabase _east = new(DatabaseProvider.Mssql);
    private readonly DmsTestDatabase _north = new(DatabaseProvider.Mssql);
    private readonly DmsSchemaIdentity _schema = new(DmsTestDatabase.CacheInventory());
    private const string Document = """{ "rows" : [{ "n": 3.00 }] }""";

    private DmsTestDatabase[] Primaries => [_west, _east, _north];
    private readonly List<string> _writes = [];
    private readonly HashSet<string> _cacheReads = [];

    [SetUp]
    public void CreateSelection()
    {
        _cms.Create("COLLATE SQL_Latin1_General_CP1_CI_AS");
        _cms.DeployThrough(CmsTestDatabase.BaselineEnd);
        foreach (var (db, label) in Primaries.Zip(new[] { "west", "east", "north" }))
        {
            db.Create(label);
            MssqlCacheFixture.CreateCache(db.Connection);
            db.Connection.Execute(
                "INSERT INTO dms.DocumentCache (DocumentId, DocumentJson, StreamEtag) VALUES (41, @Document, 'EtAg ')",
                new { Document }
            );
        }
    }

    [TearDown]
    public void DropSelection()
    {
        foreach (var db in Primaries)
        {
            db.Dispose();
        }
        _cms.Dispose();
    }

    private (int Exit, string Output, string Error) Run(
        UpgradeMode mode,
        DmsPrimaryUpgrade? writer = null,
        DatabaseSelection? extraPrimary = null
    )
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var preflight = UpgradeCommand.CreatePreflight(output, error, _schema, writer ?? new(_schema));
        var primaries = Primaries.Select(db => db.Primary).ToList();
        if (extraPrimary is not null)
        {
            primaries.Add(extraPrimary);
        }
        var labels = Primaries.ToDictionary(db => db.Connection.Database, db => db.Primary.Label);
        labels.Add(_cms.Connection.Database, _cms.Selection.Label);
        _writes.Clear();
        _cacheReads.Clear();
        int exit = SqlClientCommandTrace.Observe(
            command =>
            {
                if (!labels.TryGetValue(command.Connection!.Database, out var label))
                {
                    return;
                }
                string sql = command.CommandText;
                // Observe the real DbUp 0041 script and each cache ALTER on the command's own connection.
                if (
                    sql.Contains("CREATE TABLE dmscs.DataStoreManage (")
                    || sql.Contains("ALTER TABLE dms.DocumentCache ALTER COLUMN DocumentJson")
                )
                {
                    _writes.Add(label);
                }
                if (Regex.IsMatch(sql, @"(?i)\b(FROM|JOIN)\s+\[?dms\]?\.\[?DocumentCache\b"))
                {
                    _cacheReads.Add(label);
                }
            },
            () => preflight.Run(mode, new(_cms.Selection, primaries))
        );
        return (exit, output.ToString(), error.ToString());
    }

    private string[] Journal() =>
        _cms
            .Connection.Query<string>($"SELECT ScriptName FROM {_cms.JournalTable} ORDER BY ScriptName")
            .ToArray();

    private static void VerifyCache(DmsTestDatabase db, bool native, string original = Document)
    {
        db.Connection.ExecuteScalar<string>(
                """
                SELECT TYPE_NAME(user_type_id) FROM sys.columns
                WHERE object_id = OBJECT_ID(N'dms.DocumentCache') AND name = 'DocumentJson'
                """
            )
            .Should()
            .Be(native ? "json" : "nvarchar");
        if (native)
        {
            db.Connection.QuerySingle<(short, string)>(
                    "SELECT SingletonId, MssqlPhysicalSchemaVersion FROM dms.MssqlPhysicalSchema"
                )
                .Should()
                .Be(((short)1, "v2"));
        }
        else
        {
            db.Connection.ExecuteScalar<int?>("SELECT OBJECT_ID(N'dms.MssqlPhysicalSchema')")
                .Should()
                .BeNull();
        }
        var row = db.Connection.QuerySingle<(long Id, string Json, string EtagHex)>(
            """
            SELECT DocumentId, CONVERT(nvarchar(max), DocumentJson),
                   CONVERT(varchar(128), CONVERT(varbinary(64), StreamEtag), 2) FROM dms.DocumentCache
            """
        );
        row.Id.Should().Be(41);
        row.EtagHex.Should().Be("4574416720");
        if (native)
        {
            using var before = JsonDocument.Parse(original);
            using var after = JsonDocument.Parse(row.Json);
            JsonElement.DeepEquals(before.RootElement, after.RootElement).Should().BeTrue();
        }
        else
        {
            row.Json.Should().Be(original);
        }
    }

    [TestCase("read-only", "The SQL Server database is read-only")]
    [TestCase("duplicate", "unique property names")]
    [TestCase("numeric", "changed the semantic value")]
    [TestCase("claim", "dmscs.ResourceClaim.Id")]
    public void It_reinspects_all_databases_before_writing_when_a_fixture_changes(
        string change,
        string reason
    )
    {
        var journal = Journal();
        var dry = Run(UpgradeMode.DryRun);
        dry.Exit.Should().Be(0, dry.Output);
        _writes.Should().BeEmpty();
        _cacheReads.Should().BeEquivalentTo("west", "east", "north");
        Journal().Should().Equal(journal);
        foreach (var db in Primaries)
        {
            dry.Output.Should().Contain($"{db.Primary.Label} [Pending]");
            VerifyCache(db, false);
        }

        var original = Document;
        switch (change)
        {
            case "read-only":
                _north.Connection.Execute("ALTER DATABASE CURRENT SET READ_ONLY");
                break;
            case "claim":
                _cms.Connection.Execute(
                    """
                    INSERT INTO dmscs.ResourceClaim (ResourceName, ClaimName)
                    VALUES (N'private', N'http://ed-fi.org/identity/claims/services/educationOrganizationProjection ')
                    """
                );
                break;
            default:
                original =
                    change == "duplicate"
                        ? """{"rows":[{"private":1,"private":2}]}"""
                        : """{"private":1.23456789012345678901234567890123456789}""";
                _north.Connection.Execute(
                    "UPDATE dms.DocumentCache SET DocumentJson = @original",
                    new { original }
                );
                break;
        }

        foreach (var mode in new[] { UpgradeMode.Apply, UpgradeMode.DryRun })
        {
            var run = Run(mode);
            run.Exit.Should().Be(1);
            run.Output.Should().Contain(reason).And.NotContain("private");
            run.Output.Should().Contain(change == "claim" ? "cms [Blocked]" : "cms [Pending]");
            run.Output.Should().Contain("west [Pending]").And.Contain("east [Pending]");
            run.Output.Should().Contain(change == "claim" ? "north [Pending]" : "north [Blocked]");
            _writes.Should().BeEmpty();
            Journal().Should().Equal(journal);
            VerifyCache(_west, false);
            VerifyCache(_east, false);
            VerifyCache(_north, false, original);
        }
    }

    [Test]
    public void It_blocks_both_modes_before_scanning_a_cache_with_an_enabled_row_filter()
    {
        var journal = Journal();
        const string hiddenDocument = """{"private":1.23456789012345678901234567890123456789}""";
        _north.Connection.Execute(
            "INSERT INTO dms.DocumentCache VALUES (249, @hiddenDocument, 'hidden')",
            new { hiddenDocument }
        );
        _north.Connection.Execute(MssqlCacheFixture.FilterCacheRows);
        _north.Connection.ExecuteScalar<string>("SELECT USER_NAME()").Should().Be("dbo");

        foreach (var mode in new[] { UpgradeMode.DryRun, UpgradeMode.Apply })
        {
            var run = Run(mode);
            run.Exit.Should().Be(1, run.Output);
            run.Output.Should().Contain("north [Blocked]").And.Contain("FILTER predicate");
            _cacheReads.Should().BeEquivalentTo("west", "east");
            _writes.Should().BeEmpty();
            Journal().Should().Equal(journal);
            foreach (var db in Primaries)
            {
                VerifyCache(db, false);
            }
        }
        _north.Connection.Execute("ALTER SECURITY POLICY dbo.CachePolicy WITH (STATE = OFF)");
        _north
            .Connection.ExecuteScalar<string>(
                "SELECT DocumentJson FROM dms.DocumentCache WHERE DocumentId = 249"
            )
            .Should()
            .Be(hiddenDocument);
    }

    [Test]
    public void It_checks_the_last_postgresql_engine_before_deploying_the_cms_or_converting_any_primary()
    {
        using var postgres = new DmsTestDatabase(DatabaseProvider.Postgresql);
        postgres.Create("postgres");
        bool supported = ((NpgsqlConnection)postgres.Connection).PostgreSqlVersion.Major >= 18;
        var journal = Journal();
        foreach (var mode in new[] { UpgradeMode.DryRun, UpgradeMode.Apply })
        {
            var run = Run(mode, extraPrimary: postgres.Primary);
            run.Exit.Should().Be(supported ? 0 : 1, run.Output + run.Error);
            run.Output.Should()
                .Contain(
                    supported
                        ? "postgres [Target]"
                        : "postgres [Blocked] A DMS primary requires PostgreSQL 18"
                );
            bool applied = supported && mode == UpgradeMode.Apply;
            if (applied)
            {
                _writes.Should().Equal("cms", "west", "east", "north");
                Journal().Should().BeEquivalentTo(CmsJournal.DeployableResourceNames(DatabaseProvider.Mssql));
            }
            else
            {
                _writes.Should().BeEmpty();
                Journal().Should().Equal(journal);
            }
            foreach (var db in Primaries)
            {
                VerifyCache(db, applied);
            }
        }
    }

    [TestCase(false, "Cache conversion failed before commit. SQL Server error 50002.")]
    [TestCase(true, "Cache conversion verification failed before commit. SQL Server error 208.")]
    public void It_reports_the_failed_cache_step_and_rolls_back_before_the_next_primary(
        bool failVerification,
        string expected
    )
    {
        DmsPrimaryUpgrade? writer = null;
        if (failVerification)
        {
            writer = new(_schema, beforeComparison: tx =>
                tx.Connection!.Execute("DROP TABLE #OriginalCache", transaction: tx)
            );
        }
        else
        {
            _west.Connection.Execute(
                """
                CREATE TRIGGER reject_conversion ON DATABASE FOR ALTER_TABLE AS
                THROW 50002, 'private conversion error', 1;
                """
            );
        }

        var failed = Run(UpgradeMode.Apply, writer);
        failed.Exit.Should().Be(1, failed.Output + failed.Error);
        failed
            .Error.Should()
            .Contain($"west [Stopped] {expected}")
            .And.Contain("Completed in this apply: cms")
            .And.Contain("Still pending after the stopped database: east, north");
        (failed.Output + failed.Error)
            .Should()
            .NotContain("private conversion error")
            .And.NotContain("#OriginalCache")
            .And.NotContain(Document);
        _writes.Should().Equal("cms", "west");
        foreach (var db in Primaries)
        {
            VerifyCache(db, false);
        }
    }

    [TestCase("before commit", "west", "Final primary checks failed before commit.", "cms", "east, north")]
    [TestCase(
        "after first commit",
        "east",
        "Final primary checks failed before commit.",
        "cms, west",
        "north"
    )]
    [TestCase("verification failure", "east", "StreamEtag bytes changed", "cms, west", "north")]
    [TestCase("lost acknowledgement", "west", "commit outcome is unknown", "cms", "east, north")]
    public void It_stops_reports_and_recovers_from_the_observed_commit_boundary(
        string fault,
        string stopped,
        string reason,
        string completed,
        string pending
    )
    {
        var interrupted = fault switch
        {
            "before commit" or "after first commit" => new DmsPrimaryUpgrade(_schema, beforeCommit: tx =>
            {
                var stopAt = fault == "before commit" ? _west : _east;
                if (tx.Connection!.Database == stopAt.Connection.Database)
                {
                    var failure = new IOException("private connection details");
                    failure.Data["SqlState"] = "42P01";
                    throw failure;
                }
            }),
            "lost acknowledgement" => new DmsPrimaryUpgrade(_schema, commit: tx =>
            {
                tx.Commit();
                throw new IOException();
            }),
            _ => new DmsPrimaryUpgrade(_schema, beforeComparison: tx =>
            {
                if (tx.Connection!.Database == _east.Connection.Database)
                {
                    tx.Connection.Execute(
                        "UPDATE dms.DocumentCache SET StreamEtag = 'changed'",
                        transaction: tx
                    );
                }
            }),
        };

        var failed = Run(UpgradeMode.Apply, interrupted);
        failed.Exit.Should().Be(1);
        failed
            .Error.Should()
            .Contain($"{stopped} [Stopped]")
            .And.Contain(reason)
            .And.Contain($"Completed in this apply: {completed}{Environment.NewLine}")
            .And.Contain($"Still pending after the stopped database: {pending}{Environment.NewLine}")
            .And.Contain("Keep services offline and rerun dry-run over the whole selection.")
            .And.Contain("retry apply for the pending work");
        if (fault == "lost acknowledgement")
        {
            failed.Error.Should().NotContain("before commit");
        }
        failed.Error.Should().NotContain("private").And.NotContain("42P01");
        IEnumerable<string> attempted = stopped == "east" ? ["cms", "west", "east"] : ["cms", "west"];
        _writes.Should().Equal(attempted);
        var targetJournal = Journal();
        targetJournal.Should().BeEquivalentTo(CmsJournal.DeployableResourceNames(DatabaseProvider.Mssql));
        bool westCommitted = fault != "before commit";
        VerifyCache(_west, westCommitted);
        VerifyCache(_east, false);
        VerifyCache(_north, false);

        var dry = Run(UpgradeMode.DryRun);
        dry.Exit.Should().Be(0, dry.Output);
        dry.Output.Should()
            .Contain("cms [Target]")
            .And.Contain(westCommitted ? "west [Target]" : "west [Pending]")
            .And.Contain("east [Pending]")
            .And.Contain("north [Pending]");
        _writes.Should().BeEmpty();

        var retry = Run(UpgradeMode.Apply);
        retry.Exit.Should().Be(0, retry.Output + retry.Error);
        IEnumerable<string> remaining = westCommitted ? ["east", "north"] : ["west", "east", "north"];
        _writes.Should().Equal(remaining);
        foreach (var db in Primaries)
        {
            VerifyCache(db, true);
        }

        var final = Run(UpgradeMode.Apply);
        final.Exit.Should().Be(0, final.Output);
        foreach (var label in new[] { "cms", "west", "east", "north" })
        {
            final.Output.Should().Contain($"{label} [Target]");
        }
        _writes.Should().BeEmpty();
        _cacheReads.Should().BeEmpty();
        Journal().Should().Equal(targetJournal);
    }
}
