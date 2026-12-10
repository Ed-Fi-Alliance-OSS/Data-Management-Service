// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using Dapper;
using FluentAssertions;
using Microsoft.Data.SqlClient;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture]
internal class Given_original_and_converted_cache_documents
{
    [TestCase("""{"a":1,"a":2}""")]
    [TestCase("""{"nested":{"a":1,"a":2}}""")]
    [TestCase("""{"rows":[{"a":1,"\u0061":2}]}""")]
    [TestCase("""{"unfinished":""")]
    public void It_rejects_invalid_originals_and_duplicate_names_before_semantic_comparison(string original)
    {
        MssqlCacheDocuments.Compare(original, "{}").Should().Contain("valid JSON with unique property names");
    }

    [TestCase("[]")]
    [TestCase("42")]
    [TestCase("null")]
    public void It_requires_an_object_root(string original)
    {
        MssqlCacheDocuments.Compare(original, original).Should().Contain("object root");
    }

    [Test]
    public void It_compares_decoded_strings_numeric_values_and_unordered_object_members()
    {
        const string original = """{"rows":[{"id":1.00},{"id":2}],"letter":"\u0061"}""";
        const string converted = """{ "letter":"a", "rows":[{"id":1e0},{"id":2.000}] }""";
        MssqlCacheDocuments.Compare(original, converted).Should().BeNull();
    }

    [Test]
    public void It_rejects_undecodable_strings_and_property_names()
    {
        string rawSurrogate = "{\"name\":\"" + (char)0xd800 + "\"}";
        foreach (string original in new[] { rawSurrogate, """{"\ud800":1}""", """{"name":"\ud800"}""" })
        {
            MssqlCacheDocuments.Compare(original, original).Should().Contain("decoded as Unicode");
        }
    }

    [Test]
    public void It_requires_the_same_array_order()
    {
        MssqlCacheDocuments.Compare("""{"rows":[1,2]}""", """{"rows":[2,1]}""").Should().Contain("changed");
    }
}

[TestFixture]
internal class Given_v1_cache_documents() : DmsIdentityFixture(DatabaseProvider.Mssql)
{
    [SetUp]
    public void CreateV1Cache() => MssqlCacheFixture.CreateCache(Connection);

    private void Populate() =>
        Connection.Execute(
            """
            INSERT INTO dms.DocumentCache SELECT value, N'{"rows":[{"id":1},{"id":2}]}', 'etag'
            FROM GENERATE_SERIES(1, 300)
            """
        );

    [Test]
    public void It_accepts_empty_and_multibatch_caches_including_large_escaped_values_and_128_levels()
    {
        Inspect(Primary).State.Should().Be(UpgradeState.Pending);
        Populate();
        string large = $$"""{ "n" : 1e0, "text" : "\u0061\"{{new string('x', 100_000)}}" }""";
        string deep = string.Concat(Enumerable.Repeat("{\"nested\":", 128)) + "1" + new string('}', 128);
        Connection.Execute(
            "INSERT INTO dms.DocumentCache VALUES (@min, @large, 'large'), (@max, @deep, 'deep')",
            new
            {
                min = long.MinValue,
                large,
                max = long.MaxValue,
                deep,
            }
        );
        Connection
            .ExecuteScalar<string>(
                "SELECT CONVERT(nvarchar(max), CONVERT(json, DocumentJson)) FROM dms.DocumentCache WHERE DocumentId = @min",
                new { min = long.MinValue }
            )
            .Should()
            .NotBe(large, "the pinned engine changes harmless escapes, whitespace and numeric spelling");

        var commands = new List<(string Sql, int Timeout)>();
        var inspection = SqlClientCommandTrace.Observe(
            command =>
            {
                if (command.Connection == Connection)
                {
                    commands.Add((command.CommandText, command.CommandTimeout));
                }
            },
            () => MssqlCacheDocuments.Inspect(Connection)
        );
        inspection.State.Should().Be(UpgradeState.Pending, inspection.Detail);
        commands.Should().Contain(command => command.Sql.Contains("SELECT TOP (@BatchSize) DocumentId"));
        int conversions = commands.Count(command => command.Sql.Contains("CONVERT(json, DocumentJson)"));
        conversions.Should().BeInRange(2, 299, "documents are checked in bounded batches");
        commands.Should().OnlyContain(command => command.Timeout == 0);
    }

    [Test]
    public void It_propagates_denied_document_reads_without_retrying_individual_rows()
    {
        Populate();
        Connection.Execute(
            """
            CREATE USER cache_key_reader WITHOUT LOGIN;
            GRANT SELECT ON dms.DocumentCache (DocumentId) TO cache_key_reader;
            DENY SELECT ON dms.DocumentCache (DocumentJson) TO cache_key_reader;
            EXECUTE AS USER = 'cache_key_reader';
            """
        );
        try
        {
            Action inspect = () => MssqlCacheDocuments.Inspect(Connection);
            var (error, commands) = SqlClientCommandTrace.Capture(Connection, () =>
                inspect.Should().Throw<SqlException>().Which
            );
            error.Number.Should().Be(230, "SQL Server denied SELECT on the DocumentJson column");
            commands.Should().ContainSingle(sql => sql.Contains("CONVERT(json, DocumentJson)"));
        }
        finally
        {
            Connection.Execute("REVERT");
        }
    }

    [Test]
    public void It_reports_a_sanitized_read_failure_with_cdc_guidance_when_a_cache_row_is_locked()
    {
        Populate();
        Connection.Execute("SET TRANSACTION ISOLATION LEVEL REPEATABLE READ; SET LOCK_TIMEOUT 100");
        using var writer = new SqlConnection(Primary.ConnectionString);
        writer.Open();
        using var transaction = writer.BeginTransaction();
        var schema = new DmsSchemaIdentity(DmsTestDatabase.CacheInventory());
        int conversions = 0;
        var result = SqlClientCommandTrace.Observe(
            command =>
            {
                if (
                    command.Connection == Connection
                    && command.CommandText.Contains("CONVERT(json, DocumentJson)")
                )
                {
                    conversions++;
                    if (conversions == 1)
                    {
                        // Lock the healthy row after inspection has read its key.
                        writer.Execute(
                            "UPDATE dms.DocumentCache SET StreamEtag = 'locked' WHERE DocumentId = 1",
                            transaction: transaction
                        );
                    }
                }
            },
            () => schema.Inspect(Connection, Primary)
        );
        result.State.Should().Be(UpgradeState.Blocked);
        result.Detail.Should().Be("Unable to read the required DMS schema information.");
        result
            .CdcGuidance.Should()
            .Contain("CDC capture is absent")
            .And.Contain("mssqlNativeDocumentCache=false");
        conversions.Should().Be(1);
    }

    [Test]
    public void It_identifies_the_row_with_a_key_that_exceeds_the_native_json_limit()
    {
        Populate();
        Connection.Execute(
            "UPDATE dms.DocumentCache SET DocumentJson = @document WHERE DocumentId = 250",
            new { document = $$"""{"{{new string('k', 8000)}}":1}""" }
        );
        var result = MssqlCacheDocuments.Inspect(Connection);
        result.State.Should().Be(UpgradeState.Blocked);
        result
            .Detail.Should()
            .Be("DocumentId 250: SQL Server could not round-trip DocumentJson through native json.");
    }

    // SQL Server 17.0.5065.9 emits 1.2345678901 for this fraction and aborts with error 1007 for 1e+300.
    [TestCase(
        249,
        """{"private_key":1.23456789012345678901234567890123456789}""",
        "changed the semantic value"
    )]
    [TestCase(251, """{"private_key":1e+300}""", "could not round-trip")]
    [TestCase(253, """{"rows":[{"private_key":1,"\u0070rivate_key":2}]}""", "unique property names")]
    public void It_blocks_both_modes_and_identifies_a_failing_row_late_in_a_batch(
        long id,
        string document,
        string reason
    )
    {
        Populate();
        Connection.Execute(
            "UPDATE dms.DocumentCache SET DocumentJson = @document WHERE DocumentId = @id",
            new { id, document }
        );
        using var cms = new CmsTestDatabase(DatabaseProvider.Mssql);
        cms.Create();
        cms.DeployThrough(CmsTestDatabase.BaselineEnd);
        string journal = $"SELECT ScriptName FROM {cms.JournalTable} ORDER BY ScriptName";
        var before = cms.Connection.Query<string>(journal).ToArray();
        var cmsInspector = new ConnectedDatabaseInspector(
            (connection, db) => CmsJournal.Inspect(connection, db.Provider)
        );
        foreach (var mode in new[] { UpgradeMode.DryRun, UpgradeMode.Apply })
        {
            using var output = new StringWriter();
            var preflight = new SelectionPreflight(
                output,
                db => db.SchemaSet is null ? cmsInspector.Inspect(db) : Inspect(db),
                _ => throw new AssertionException("A writer was invoked after a cache validation failure.")
            );
            preflight.Run(mode, new(cms.Selection, [Primary])).Should().Be(1);
            output
                .ToString()
                .Should()
                .Contain("cms [Pending]")
                .And.Contain($"district [Blocked] DocumentId {id}")
                .And.Contain(reason)
                .And.NotContain("private_key")
                .And.NotContain("1e+300");
            cms.Connection.Query<string>(journal).Should().Equal(before);
            Connection
                .ExecuteScalar<string>(
                    "SELECT DocumentJson FROM dms.DocumentCache WHERE DocumentId = @id",
                    new { id }
                )
                .Should()
                .Be(document);
        }
    }
}
