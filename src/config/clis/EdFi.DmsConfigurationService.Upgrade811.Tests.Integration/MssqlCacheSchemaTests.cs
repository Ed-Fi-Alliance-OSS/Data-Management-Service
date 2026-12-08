// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Diagnostics;
using Dapper;
using FluentAssertions;
using Microsoft.Data.SqlClient.Diagnostics;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture]
internal class Given_a_sql_server_document_cache : DmsIdentityFixture
{
    public Given_a_sql_server_document_cache()
        : base(DatabaseProvider.Mssql) { }

    private const string Check = "CK_DocumentCache_IsJsonObject";
    private const string LegacyPredicate =
        "ISJSON([DocumentJson]) = 1 AND LEFT(LTRIM([DocumentJson]), 1) = '{'";
    private const string NativeCheck = "ISJSON([DocumentJson], OBJECT) = 1";
    private const string Marker = """
        CREATE TABLE dms.MssqlPhysicalSchema (
            SingletonId smallint NOT NULL,
            MssqlPhysicalSchemaVersion varchar(2) NOT NULL,
            CONSTRAINT PK_MssqlPhysicalSchema PRIMARY KEY CLUSTERED (SingletonId),
            CONSTRAINT CK_MssqlPhysicalSchema_Singleton CHECK (SingletonId = 1)
        );
        INSERT INTO dms.MssqlPhysicalSchema VALUES (1, 'v2')
        """;

    private void CreateCache(string carrier = "nvarchar(max) NOT NULL", string predicate = LegacyPredicate)
    {
        Connection.Execute(
            $"""
            CREATE TABLE dms.DocumentCache (
                DocumentId bigint PRIMARY KEY, DocumentJson {carrier}, CONSTRAINT {Check} CHECK ({predicate})
            )
            """
        );
    }

    private static DmsReleaseInventory LegacyInventory()
    {
        using var stream = File.OpenRead(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "dms-legacy-inventory.json")
        );
        return DmsReleaseInventory.Read(stream);
    }

    private DatabaseInspection InspectConnected(DmsReleaseInventory inventory) =>
        new ConnectedDatabaseInspector(new DmsSchemaIdentity(inventory).Inspect).InspectConnected(
            Connection,
            Connection.Database,
            Primary
        );

    // Observe the commands SqlClient actually sends on this fixture's connection.
    private sealed class Observer<T>(Action<T> onNext) : IObserver<T>
    {
        public void OnNext(T value) => onNext(value);

        public void OnCompleted() { }

        public void OnError(Exception error) => throw error;
    }

    private (DatabaseInspection Result, List<string> Commands) Trace(DmsReleaseInventory inventory)
    {
        var commands = new List<string>();
        IDisposable? events = null;
        using var listeners = DiagnosticListener.AllListeners.Subscribe(
            new Observer<DiagnosticListener>(listener =>
            {
                if (listener.Name == "SqlClientDiagnosticListener")
                {
                    events = listener.Subscribe(
                        new Observer<KeyValuePair<string, object?>>(item =>
                        {
                            if (
                                item.Value is SqlClientCommandBefore before
                                && before.Command.Connection == Connection
                            )
                            {
                                commands.Add(before.Command.CommandText);
                            }
                        })
                    );
                }
            })
        );
        try
        {
            return (InspectConnected(inventory), commands);
        }
        finally
        {
            events?.Dispose();
        }
    }

    [Test]
    public void It_checks_the_engine_before_classifying_the_same_v1_shape()
    {
        CreateCache();
        var major = Connection.ExecuteScalar<int>(
            "SELECT CONVERT(int, SERVERPROPERTY('ProductMajorVersion'))"
        );
        var (result, commands) = Trace(DmsReleaseInventory.Load());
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
        var (result, commands) = Trace(LegacyInventory());
        result.State.Should().Be(UpgradeState.Target, result.Detail);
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
        Connection.Execute("INSERT INTO dms.DocumentCache VALUES (23, N'{\"school\":17}')");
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
            var (result, commands) = Trace(DmsReleaseInventory.Load());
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
        InspectConnected(LegacyInventory()).State.Should().Be(UpgradeState.Blocked);
    }

    [Test]
    public void It_rejects_an_alias_of_the_legacy_type()
    {
        Connection.Execute("CREATE TYPE dbo.cache_text FROM nvarchar(max) NOT NULL");
        CreateCache("dbo.cache_text NOT NULL");
        Inspect(Primary).State.Should().Be(UpgradeState.Blocked);
        InspectConnected(LegacyInventory()).State.Should().Be(UpgradeState.Blocked);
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
            var result = InspectConnected(DmsReleaseInventory.Load());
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
        InspectConnected(LegacyInventory()).State.Should().Be(UpgradeState.Blocked);
    }
}
