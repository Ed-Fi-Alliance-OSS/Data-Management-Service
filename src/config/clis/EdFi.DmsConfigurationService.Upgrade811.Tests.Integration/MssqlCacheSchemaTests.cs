// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using Dapper;
using FluentAssertions;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

internal abstract class MssqlCacheFixture() : DmsIdentityFixture(DatabaseProvider.Mssql)
{
    protected const string Check = "CK_DocumentCache_IsJsonObject";
    private const string LegacyPredicate =
        "ISJSON([DocumentJson]) = 1 AND LEFT(LTRIM([DocumentJson]), 1) = '{'";
    protected const string NativeCheck = "ISJSON([DocumentJson], OBJECT) = 1";
    internal const string FilterCacheRows = """
        EXEC(N'CREATE FUNCTION dbo.VisibleDocument(@id bigint) RETURNS TABLE WITH SCHEMABINDING
               AS RETURN SELECT 1 AS visible WHERE @id <> 249');
        EXEC(N'CREATE SECURITY POLICY dbo.CachePolicy
               ADD FILTER PREDICATE dbo.VisibleDocument(DocumentId) ON dms.DocumentCache WITH (STATE = ON)')
        """;
    protected const string Marker = """
        CREATE TABLE dms.MssqlPhysicalSchema (
            SingletonId smallint NOT NULL,
            MssqlPhysicalSchemaVersion varchar(2) NOT NULL,
            CONSTRAINT PK_MssqlPhysicalSchema PRIMARY KEY CLUSTERED (SingletonId),
            CONSTRAINT CK_MssqlPhysicalSchema_Singleton CHECK (SingletonId = 1)
        );
        INSERT INTO dms.MssqlPhysicalSchema VALUES (1, 'v2')
        """;

    protected void CreateCache(
        string carrier = "nvarchar(max) NOT NULL",
        string predicate = LegacyPredicate
    ) => CreateCache(Connection, carrier, predicate);

    internal static void CreateCache(
        DbConnection connection,
        string carrier = "nvarchar(max) NOT NULL",
        string predicate = LegacyPredicate
    )
    {
        connection.Execute(
            $"""
            CREATE TABLE dms.DocumentCache (
                DocumentId bigint PRIMARY KEY, DocumentJson {carrier}, StreamEtag varchar(64) NOT NULL,
                CONSTRAINT {Check} CHECK ({predicate})
            )
            """
        );
    }

    protected DatabaseInspection InspectConnected(DmsReleaseInventory inventory) =>
        new ConnectedDatabaseInspector(new DmsSchemaIdentity(inventory).Inspect).InspectConnected(
            Connection,
            Connection.Database,
            Primary
        );
}

[TestFixture]
internal class Given_a_sql_server_document_cache : MssqlCacheFixture
{
    private (DatabaseInspection Result, List<string> Commands) Trace(DmsReleaseInventory inventory) =>
        SqlClientCommandTrace.Capture(Connection, () => InspectConnected(inventory));

    [Test]
    public void It_checks_the_engine_before_classifying_the_same_v1_shape()
    {
        CreateCache();
        var major = Connection.ExecuteScalar<int>(
            "SELECT CONVERT(int, SERVERPROPERTY('ProductMajorVersion'))"
        );
        var (result, commands) = Trace(DmsTestDatabase.CacheInventory());
        int guard = commands.FindIndex(sql => sql.Contains("ProductMajorVersion"));
        guard.Should().BeGreaterThanOrEqualTo(0);
        if (major < 17)
        {
            result.State.Should().Be(UpgradeState.Blocked);
            result.Detail.Should().Contain("major version 17");
            commands.Skip(guard + 1).Should().BeEmpty();
            commands.Should().NotContain(sql => sql.Contains("@require_native_document_cache"));
        }
        else
        {
            result.State.Should().Be(UpgradeState.Pending, result.Detail);
            commands
                .FindIndex(sql => sql.Contains("@require_native_document_cache"))
                .Should()
                .BeGreaterThan(guard);
        }
    }

    [Test]
    public void It_verifies_the_legacy_release_without_native_or_cdc_commands()
    {
        CreateCache();
        Connection.Execute(
            "CREATE INDEX cache_include ON dms.DocumentCache(DocumentId) INCLUDE (DocumentJson)"
        );
        var (result, commands) = Trace(DmsTestDatabase.CacheInventory(MssqlCacheTarget.Legacy));
        result.State.Should().Be(UpgradeState.Target, result.Detail);
        result.CdcGuidance.Should().BeNull();
        commands.Should().Contain(sql => sql.Contains("sys.check_constraints"));
        string trace = string.Join("\n", commands).ToLowerInvariant();
        trace
            .Should()
            .NotContain("productmajorversion")
            .And.NotContain("@require_native_document_cache")
            .And.NotContain("n'json'")
            .And.NotContain("sql_expression_dependencies")
            .And.NotContain("cdc.")
            .And.NotContain("is_cdc_enabled")
            .And.NotContain("is_tracked_by_cdc");
    }

    [Test]
    public void It_recognizes_v2_with_the_same_logical_hash_without_reading_cache_rows()
    {
        CreateCache();
        Inspect(Primary).State.Should().Be(UpgradeState.Pending);
        Connection.Execute("INSERT INTO dms.DocumentCache VALUES (23, N'{\"school\":17}', '0123')");
        Connection.Execute($"ALTER TABLE dms.DocumentCache DROP CONSTRAINT {Check}");
        Connection.Execute("ALTER TABLE dms.DocumentCache ALTER COLUMN DocumentJson json NOT NULL");
        Connection.Execute($"ALTER TABLE dms.DocumentCache ADD CONSTRAINT {Check} CHECK ({NativeCheck})");
        Connection.Execute(Marker);
        Connection.Execute(
            """
            CREATE USER cache_reader WITHOUT LOGIN;
            GRANT SELECT ON SCHEMA::dms TO cache_reader;
            GRANT VIEW DEFINITION TO cache_reader;
            DENY SELECT ON dms.DocumentCache TO cache_reader;
            EXECUTE AS USER = 'cache_reader'
            """
        );
        try
        {
            var (result, commands) = Trace(DmsTestDatabase.CacheInventory());
            result.State.Should().Be(UpgradeState.Target, result.Detail);
            string trace = string.Join("\n", commands);
            trace.Should().Contain("FROM [dms].[MssqlPhysicalSchema]");
            trace
                .Should()
                .NotMatchRegex(@"(?i)\b(FROM|JOIN)\s+\[?dms\]?\.\[?DocumentCache\b")
                .And.NotContain("sys.sql_expression_dependencies");
        }
        finally
        {
            Connection.Execute("REVERT");
        }
    }

    [TestCase("ALTER TABLE dms.DocumentCache DROP CONSTRAINT CK_DocumentCache_IsJsonObject")]
    [TestCase("ALTER TABLE dms.DocumentCache NOCHECK CONSTRAINT CK_DocumentCache_IsJsonObject")]
    [TestCase(
        "ALTER TABLE dms.DocumentCache NOCHECK CONSTRAINT CK_DocumentCache_IsJsonObject; ALTER TABLE dms.DocumentCache CHECK CONSTRAINT CK_DocumentCache_IsJsonObject"
    )]
    [TestCase(
        "ALTER TABLE dms.DocumentCache DROP CONSTRAINT CK_DocumentCache_IsJsonObject; ALTER TABLE dms.DocumentCache ADD CONSTRAINT CK_DocumentCache_IsJsonObject CHECK (ISJSON(DocumentJson) = 1)"
    )]
    [TestCase("ALTER TABLE dms.DocumentCache ALTER COLUMN DocumentJson nvarchar(max) NULL")]
    [TestCase(Marker)]
    public void It_rejects_a_mixed_or_unqualified_v1_on_both_inventories(string change)
    {
        CreateCache();
        Connection.Execute(change);
        Inspect(Primary).State.Should().Be(UpgradeState.Blocked);
        InspectConnected(DmsTestDatabase.CacheInventory(MssqlCacheTarget.Legacy))
            .State.Should()
            .Be(UpgradeState.Blocked);
    }

    [Test]
    public void It_rejects_an_alias_of_the_legacy_type()
    {
        Connection.Execute("CREATE TYPE dbo.cache_text FROM nvarchar(max) NOT NULL");
        CreateCache("dbo.cache_text NOT NULL");
        Inspect(Primary).State.Should().Be(UpgradeState.Blocked);
        InspectConnected(DmsTestDatabase.CacheInventory(MssqlCacheTarget.Legacy))
            .State.Should()
            .Be(UpgradeState.Blocked);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void It_requires_proof_of_marker_absence_even_with_database_view_definition(bool hiddenMarker)
    {
        CreateCache();
        Connection.Execute(
            "CREATE USER catalog_reader WITHOUT LOGIN; GRANT SELECT ON SCHEMA::dms TO catalog_reader; GRANT VIEW DEFINITION TO catalog_reader"
        );
        if (hiddenMarker)
        {
            Connection.Execute(Marker);
            Connection.Execute(
                "DENY VIEW DEFINITION ON dms.MssqlPhysicalSchema TO catalog_reader; DENY SELECT ON dms.MssqlPhysicalSchema TO catalog_reader"
            );
        }
        Connection.Execute("EXECUTE AS USER = 'catalog_reader'");
        try
        {
            var result = InspectConnected(DmsTestDatabase.CacheInventory());
            result.State.Should().Be(UpgradeState.Blocked);
            result.Detail.Should().Contain("absence of dms.MssqlPhysicalSchema").And.Contain("dbo");
        }
        finally
        {
            Connection.Execute("REVERT");
        }
    }

    [TestCase("CREATE INDEX cache_extra ON dms.DocumentCache(DocumentId) INCLUDE (DocumentJson)", "index")]
    [TestCase(
        "ALTER TABLE dms.DocumentCache ADD CONSTRAINT extra_check CHECK (LEN(DocumentJson) > 1)",
        "expression"
    )]
    [TestCase("ALTER TABLE dms.DocumentCache ADD doc_length AS LEN(DocumentJson)", "expression")]
    [TestCase(
        "CREATE VIEW dbo.cache_view WITH SCHEMABINDING AS SELECT DocumentJson FROM dms.DocumentCache",
        "expression"
    )]
    [TestCase(
        "CREATE INDEX cache_filtered ON dms.DocumentCache(DocumentId) WHERE DocumentJson IS NOT NULL",
        "expression"
    )]
    [TestCase(
        "ALTER TABLE dms.DocumentCache ADD CONSTRAINT cache_default DEFAULT N'{}' FOR DocumentJson",
        "default"
    )]
    public void It_blocks_a_dependency_on_the_altered_column(string change, string reason)
    {
        CreateCache();
        Connection.Execute(change);
        var result = Inspect(Primary);
        result.State.Should().Be(UpgradeState.Blocked);
        result.Detail.Should().Contain(reason);
    }

    [TestCase("ALTER TABLE dms.DocumentCache DROP COLUMN StreamEtag")]
    [TestCase("ALTER TABLE dms.DocumentCache ALTER COLUMN StreamEtag varchar(65) NOT NULL")]
    [TestCase("ALTER TABLE dms.DocumentCache ALTER COLUMN StreamEtag varchar(64) NULL")]
    [TestCase(
        "ALTER TABLE dms.DocumentCache DROP COLUMN StreamEtag; ALTER TABLE dms.DocumentCache ADD StreamEtag AS ISNULL(CONVERT(varchar(64), DocumentId), '') PERSISTED"
    )]
    [TestCase(
        "CREATE TYPE dbo.cache_etag FROM varchar(64) NOT NULL; EXEC(N'ALTER TABLE dms.DocumentCache ALTER COLUMN StreamEtag dbo.cache_etag NOT NULL')"
    )]
    public void It_requires_the_released_stored_etag_only_for_conversion(string change)
    {
        CreateCache();
        Connection.Execute(change);
        var result = Inspect(Primary);
        result.State.Should().Be(UpgradeState.Blocked);
        result.Detail.Should().Contain("StreamEtag").And.Contain("varchar(64) NOT NULL");
        InspectConnected(DmsTestDatabase.CacheInventory(MssqlCacheTarget.Legacy))
            .State.Should()
            .Be(UpgradeState.Target);
    }

    [TestCase("PK_MssqlPhysicalSchema")]
    [TestCase("CK_MssqlPhysicalSchema_Singleton")]
    public void It_requires_available_marker_constraint_names(string name)
    {
        CreateCache();
        Connection.Execute($"CREATE TABLE dbo.OperatorData (Id int CONSTRAINT {name} PRIMARY KEY)");
        Inspect(Primary).State.Should().Be(UpgradeState.Pending);
        Connection.Execute("ALTER SCHEMA dms TRANSFER dbo.OperatorData");
        var result = Inspect(Primary);
        result.State.Should().Be(UpgradeState.Blocked);
        result.Detail.Should().Contain($"dms.{name}");
    }

    [Test]
    public void It_accepts_a_disabled_cache_filter()
    {
        CreateCache();
        Connection.Execute(FilterCacheRows);
        Connection.Execute("ALTER SECURITY POLICY dbo.CachePolicy WITH (STATE = OFF)");
        var result = Inspect(Primary);
        result.State.Should().Be(UpgradeState.Pending, result.Detail);
    }

    [Test]
    public void It_accepts_unrelated_operator_objects()
    {
        CreateCache();
        Connection.Execute(
            "CREATE INDEX cache_id ON dms.DocumentCache(DocumentId); ALTER TABLE dms.DocumentCache ADD CONSTRAINT id_positive CHECK (DocumentId > 0)"
        );
        var result = Inspect(Primary);
        result.State.Should().Be(UpgradeState.Pending, result.Detail);
    }

    [TestCase("DROP TABLE dms.MssqlPhysicalSchema")]
    [TestCase("DELETE FROM dms.MssqlPhysicalSchema")]
    [TestCase("UPDATE dms.MssqlPhysicalSchema SET MssqlPhysicalSchemaVersion = 'V2'")]
    [TestCase("ALTER TABLE dms.MssqlPhysicalSchema NOCHECK CONSTRAINT CK_MssqlPhysicalSchema_Singleton")]
    [TestCase("ALTER TABLE dms.DocumentCache NOCHECK CONSTRAINT CK_DocumentCache_IsJsonObject")]
    [TestCase("ALTER TABLE dms.DocumentCache DROP CONSTRAINT CK_DocumentCache_IsJsonObject")]
    [TestCase(
        "ALTER TABLE dms.DocumentCache DROP CONSTRAINT CK_DocumentCache_IsJsonObject; ALTER TABLE dms.DocumentCache ADD CONSTRAINT CK_DocumentCache_IsJsonObject CHECK (ISJSON(DocumentJson) = 1)"
    )]
    public void It_requires_the_native_column_check_and_singleton_together(string change)
    {
        CreateCache("json NOT NULL", NativeCheck);
        Connection.Execute(Marker);
        Connection.Execute(change);
        Inspect(Primary).State.Should().Be(UpgradeState.Blocked);
        InspectConnected(DmsTestDatabase.CacheInventory(MssqlCacheTarget.Legacy))
            .State.Should()
            .Be(UpgradeState.Blocked);
    }
}
