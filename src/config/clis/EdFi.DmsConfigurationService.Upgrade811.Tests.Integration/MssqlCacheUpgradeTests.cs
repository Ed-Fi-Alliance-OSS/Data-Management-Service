// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.Data.SqlClient;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture]
internal class Given_a_transactional_cache_conversion : MssqlCacheFixture
{
    private readonly DmsSchemaIdentity _schema = new(DmsTestDatabase.CacheInventory());

    [SetUp]
    public void CreateV1() => CreateCache();

    private void Populate() =>
        Connection.Execute(
            """
            INSERT INTO dms.DocumentCache (DocumentId, DocumentJson, StreamEtag) VALUES
                (-11, N'{ "rows" : [ { "id" : 1.00 }, { "text" : "\u0061" } ] }', 'AbC '),
                (42, @large, REPLICATE('a',64))
            """,
            new { large = $$"""{"data":"{{new string('z', 100_000)}}"}""" }
        );

    private List<(long Id, string Json, string EtagHex)> ReadCache() =>
        Connection
            .Query<(long, string, string)>(
                """
                SELECT DocumentId, CONVERT(nvarchar(max), DocumentJson),
                       CONVERT(varchar(128), CONVERT(varbinary(64), StreamEtag), 2)
                FROM dms.DocumentCache ORDER BY DocumentId
                """
            )
            .AsList();

    [TestCase(false)]
    [TestCase(true)]
    public void It_commits_the_verified_native_cache_and_preserves_every_row(bool populated)
    {
        if (populated)
        {
            Populate();
        }
        var original = ReadCache();
        var writer = new DmsPrimaryUpgrade(_schema);
        var result = writer.Apply(Primary);
        result.State.Should().Be(UpgradeState.Target, result.Detail);
        Inspect(Primary).State.Should().Be(UpgradeState.Target);
        var stored = ReadCache();
        stored.Select(r => (r.Id, r.EtagHex)).Should().Equal(original.Select(r => (r.Id, r.EtagHex)));
        foreach (var (before, after) in original.Zip(stored))
        {
            using var source = JsonDocument.Parse(before.Json);
            using var target = JsonDocument.Parse(after.Json);
            JsonElement.DeepEquals(source.RootElement, target.RootElement).Should().BeTrue();
        }
        Connection
            .QuerySingle<(short, string)>(
                "SELECT SingletonId, MssqlPhysicalSchemaVersion FROM dms.MssqlPhysicalSchema"
            )
            .Should()
            .Be(((short)1, "v2"));
    }

    [TestCase(
        "UPDATE dms.DocumentCache SET DocumentJson = N'{\"private\":true}' WHERE DocumentId = -11",
        "DocumentId -11: The native json round trip changed"
    )]
    [TestCase(
        "DELETE FROM dms.DocumentCache WHERE DocumentId = 42",
        "DocumentId 42: the cache ID set changed"
    )]
    [TestCase(
        "INSERT INTO dms.DocumentCache (DocumentId, DocumentJson, StreamEtag) VALUES (98, N'{}', 'added')",
        "DocumentId 98: the cache ID set changed"
    )]
    [TestCase(
        "UPDATE dms.DocumentCache SET StreamEtag = 'abc ' WHERE DocumentId = -11",
        "DocumentId -11: the StreamEtag bytes changed"
    )]
    [TestCase(
        "UPDATE dms.DocumentCache SET StreamEtag = 'AbC' WHERE DocumentId = -11",
        "DocumentId -11: the StreamEtag bytes changed"
    )]
    [TestCase("DELETE FROM dms.MssqlPhysicalSchema", "v2 singleton")]
    [TestCase(
        "ALTER TABLE dms.DocumentCache NOCHECK CONSTRAINT CK_DocumentCache_IsJsonObject",
        "enabled, trusted"
    )]
    public void It_rolls_back_the_conversion_and_marker_on_failed_verification(string mutation, string reason)
    {
        Populate();
        var before = ReadCache();
        var writer = new DmsPrimaryUpgrade(_schema, beforeComparison: tx =>
            tx.Connection!.Execute(mutation, transaction: tx)
        );
        var result = writer.Apply(Primary);
        result.State.Should().Be(UpgradeState.Blocked);
        result.Detail.Should().Contain(reason).And.NotContain("private");
        Inspect(Primary)
            .State.Should()
            .Be(UpgradeState.Pending, "all three source catalog checks must still pass");
        ReadCache().Should().Equal(before);
    }

    [Test]
    public void It_holds_the_rechecked_identity_and_cache_against_writes_through_verification()
    {
        Populate();
        Connection.Execute("SET LOCK_TIMEOUT 0");
        var blockedWrites = new List<string>();
        var competingWrites = new[]
        {
            "UPDATE dms.SchemaComponent SET ProjectVersion = 'changed'",
            "DELETE FROM dms.DocumentCache WHERE DocumentId = 42",
        };
        var writer = new DmsPrimaryUpgrade(_schema, beforeComparison: _ =>
        {
            foreach (string sql in competingWrites)
            {
                try
                {
                    Connection.Execute(sql);
                }
                catch (SqlException ex) when (ex.Number == 1222) // Lock request timed out on the other session.
                {
                    blockedWrites.Add(sql);
                }
            }
        });
        var result = writer.Apply(Primary);
        result.State.Should().Be(UpgradeState.Target, result.Detail);
        blockedWrites.Should().Equal(competingWrites);
        Inspect(Primary).State.Should().Be(UpgradeState.Target);
    }

    [Test]
    public void It_rolls_back_an_interruption_immediately_before_commit()
    {
        Populate();
        var before = ReadCache();
        bool verified = false;
        var writer = new DmsPrimaryUpgrade(_schema, beforeCommit: _ =>
        {
            verified = true;
            throw new IOException("private test fault");
        });
        var result = writer.Apply(Primary);
        verified.Should().BeTrue();
        result.State.Should().Be(UpgradeState.Blocked);
        result.Detail.Should().Contain("before commit").And.NotContain("private");
        Inspect(Primary).State.Should().Be(UpgradeState.Pending);
        ReadCache().Should().Equal(before);
    }

    [TestCase("UPDATE dms.SchemaComponent SET ProjectVersion = 'other'", "SchemaComponent")]
    [TestCase(FilterCacheRows, "FILTER predicate")]
    [TestCase(
        "CREATE INDEX extra_document ON dms.DocumentCache (DocumentId) INCLUDE (DocumentJson)",
        "an index"
    )]
    [TestCase(
        "UPDATE dms.DocumentCache SET DocumentJson = N'{\"x\":1,\"x\":2}' WHERE DocumentId = -11",
        "DocumentId -11"
    )]
    public void It_rechecks_preconditions_after_preflight_before_altering_the_cache(
        string change,
        string reason
    )
    {
        Populate();
        Inspect(Primary).State.Should().Be(UpgradeState.Pending);
        Connection.Execute(change);
        var before = ReadCache();
        var commands = new List<string>();
        var result = SqlClientCommandTrace.Observe(
            command =>
            {
                if (command.Connection!.Database == Connection.Database)
                {
                    commands.Add(command.CommandText);
                }
            },
            () => new DmsPrimaryUpgrade(_schema).Apply(Primary)
        );
        result.State.Should().Be(UpgradeState.Blocked);
        result.Detail.Should().Contain(reason);
        commands.Should().NotContain(sql => sql.Contains("ALTER TABLE dms.DocumentCache"));
        Connection
            .ExecuteScalar<string>(
                """
                SELECT TYPE_NAME(user_type_id) FROM sys.columns
                WHERE object_id = OBJECT_ID(N'dms.DocumentCache') AND name = N'DocumentJson'
                """
            )
            .Should()
            .Be("nvarchar");
        Connection.ExecuteScalar<int?>("SELECT OBJECT_ID(N'dms.MssqlPhysicalSchema')").Should().BeNull();
        ReadCache().Should().Equal(before);
    }

    [Test]
    public void It_reports_unknown_if_the_acknowledgement_is_lost_after_an_actual_commit()
    {
        Populate();
        int attempts = 0;
        var writer = new DmsPrimaryUpgrade(_schema, commit: tx =>
        {
            attempts++;
            tx.Commit();
            throw new IOException("private connection details");
        });
        var result = writer.Apply(Primary);
        attempts.Should().Be(1);
        result.State.Should().Be(UpgradeState.CommitOutcomeUnknown);
        result.Detail.Should().Contain("commit outcome is unknown").And.NotContain("private");
        Inspect(Primary).State.Should().Be(UpgradeState.Target);
    }
}
