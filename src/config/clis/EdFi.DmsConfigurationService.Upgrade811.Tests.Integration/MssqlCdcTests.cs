// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using Dapper;
using FluentAssertions;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture]
internal class Given_sql_server_cdc_discovery : MssqlCacheFixture
{
    private const string EnableCdc = "EXEC sys.sp_cdc_enable_db";
    private const string CaptureCache = """
        EXEC sys.sp_cdc_enable_table @source_schema = 'dms', @source_name = 'DocumentCache',
             @role_name = NULL, @supports_net_changes = 0
        """;
    private const string CaptureOther = """
        CREATE TABLE dbo.OtherSource (Id bigint PRIMARY KEY);
        EXEC sys.sp_cdc_enable_table @source_schema = 'dbo', @source_name = 'OtherSource',
             @role_name = NULL, @supports_net_changes = 0
        """;

    [TestCase(false)]
    [TestCase(true)]
    public void It_confirms_absent_capture_on_a_pending_primary(bool enabled)
    {
        CreateCache();
        if (enabled)
        {
            Connection.Execute(EnableCdc);
        }
        VerifyBothModes(
            UpgradeState.Pending,
            false,
            enabled ? "enabled with no capture instances" : "CDC is disabled"
        );
    }

    [Test]
    public void It_reports_established_capture_on_other_tables()
    {
        CreateCache();
        Connection.Execute(EnableCdc);
        Connection.Execute(CaptureOther);
        VerifyBothModes(
            UpgradeState.Pending,
            true,
            "CDC capture is established",
            "dms.DocumentCache is tracked by 0 of 1"
        );
    }

    [Test]
    public void It_identifies_the_cache_instances_that_capture_the_payload()
    {
        CreateCache();
        Connection.Execute(EnableCdc);
        Connection.Execute(CaptureCache);
        Connection.Execute(
            """
            EXEC sys.sp_cdc_enable_table @source_schema = 'dms', @source_name = 'DocumentCache',
                 @role_name = NULL, @supports_net_changes = 0, @capture_instance = 'cache_keys',
                 @captured_column_list = 'DocumentId'
            """
        );
        Connection.Execute(CaptureOther);
        var captureIds = Connection
            .Query<int>("SELECT object_id FROM cdc.change_tables ORDER BY object_id")
            .ToArray();

        VerifyBothModes(
            UpgradeState.Pending,
            true,
            "dms.DocumentCache is tracked by 2 of 3",
            "DocumentJson is captured by 1 of 2"
        );
        Connection
            .Query<int>("SELECT object_id FROM cdc.change_tables ORDER BY object_id")
            .Should()
            .Equal(captureIds);
    }

    [TestCase(true, false)]
    [TestCase(true, true)]
    [TestCase(false, false)]
    public void It_keeps_restricted_cdc_visibility_independent_of_physical_schema_proof(
        bool native,
        bool readInstances
    )
    {
        if (native)
        {
            CreateCache("json NOT NULL", NativeCheck);
            Connection.Execute(Marker);
        }
        else
        {
            CreateCache();
        }
        Connection.Execute(EnableCdc);
        Connection.Execute(CaptureCache);
        Connection.Execute(
            """
            CREATE USER cdc_reader WITHOUT LOGIN;
            GRANT SELECT ON SCHEMA::dms TO cdc_reader;
            GRANT VIEW DEFINITION TO cdc_reader;
            DENY SELECT ON dms.DocumentCache TO cdc_reader;
            DENY SELECT ON cdc.captured_columns TO cdc_reader;
            """
        );
        if (readInstances)
        {
            Connection.Execute("GRANT SELECT ON cdc.change_tables TO cdc_reader");
        }
        Connection.Execute("EXECUTE AS USER = 'cdc_reader'");
        try
        {
            VerifyBothModes(
                native ? UpgradeState.Target : UpgradeState.Blocked,
                true,
                "CDC status is uncertain",
                readInstances
                    ? "dms.DocumentCache is tracked by 1 of 1"
                    : "CDC capture is established on dms.DocumentCache",
                native
                    ? "v2 marker match the target"
                    : "absence of dms.MssqlPhysicalSchema cannot be verified"
            );
        }
        finally
        {
            Connection.Execute("REVERT");
        }
    }

    [Test]
    public void It_reports_capture_alongside_an_unreadable_schema_fingerprint()
    {
        CreateCache();
        Connection.Execute(EnableCdc);
        Connection.Execute(CaptureCache);
        Connection.Execute("ALTER TABLE dms.EffectiveSchema DROP COLUMN ResourceKeySeedHash");
        VerifyBothModes(
            UpgradeState.Blocked,
            true,
            "Unable to read the required DMS schema information",
            "dms.DocumentCache is tracked by 1 of 1",
            "DocumentJson is captured by 1 of 1"
        );
    }

    [Test]
    public void It_does_not_report_absence_from_an_empty_permission_filtered_tracking_catalog()
    {
        CreateCache("json NOT NULL", NativeCheck);
        Connection.Execute(Marker);
        Connection.Execute(EnableCdc);
        Connection.Execute(CaptureOther);
        Connection.Execute(
            """
            CREATE USER dms_reader WITHOUT LOGIN;
            GRANT SELECT ON SCHEMA::dms TO dms_reader;
            GRANT VIEW DEFINITION ON SCHEMA::dms TO dms_reader;
            EXECUTE AS USER = 'dms_reader'
            """
        );
        try
        {
            VerifyBothModes(UpgradeState.Target, true, "district CDC status is uncertain");
        }
        finally
        {
            Connection.Execute("REVERT");
        }
    }

    private void VerifyBothModes(UpgradeState expected, bool hold, params string[] details)
    {
        var release = DmsTestDatabase.CacheInventory();
        var cms = new DatabaseSelection("CMS", DatabaseProvider.Postgresql, "");
        foreach (var mode in new[] { UpgradeMode.DryRun, UpgradeMode.Apply })
        {
            using var output = new StringWriter();
            var writers = new List<DatabaseSelection>();
            var preflight = new SelectionPreflight(
                output,
                database =>
                    database == cms ? new(UpgradeState.Target, "verified CMS") : InspectConnected(release),
                pending =>
                {
                    writers.AddRange(pending);
                    return 0;
                }
            );
            var (exit, commands) = SqlClientCommandTrace.Capture(Connection, () =>
                preflight.Run(mode, new(cms, [Primary]))
            );
            exit.Should().Be(expected == UpgradeState.Blocked ? 1 : 0);
            writers
                .Should()
                .Equal(
                    mode == UpgradeMode.Apply && expected == UpgradeState.Pending
                        ? [Primary]
                        : Array.Empty<DatabaseSelection>()
                );
            string report = output.ToString();
            report
                .Should()
                .Contain($"district [{expected}]")
                .And.Contain(release.CdcWorker.Image)
                .And.Contain("mssqlNativeDocumentCache=false");
            foreach (var detail in details)
            {
                report.Should().Contain(detail);
            }
            if (hold)
            {
                report
                    .Should()
                    .Contain("Hold publication")
                    .And.Contain("JDBC driver")
                    .And.Contain("converter")
                    .And.Contain("capture instances and jobs")
                    .And.Contain("LSN range against committed offsets")
                    .And.Contain("schema history")
                    .And.Contain("STRING payload in both snapshot and live events");
            }
            else
            {
                report.Should().Contain("CDC capture is absent").And.NotContain("Hold publication");
            }
            commands.Should().Contain(sql => sql.Contains("is_cdc_enabled"));
            commands
                .Where(sql => sql.Contains("cdc.") || sql.Contains("is_cdc_enabled"))
                .Should()
                .OnlyContain(sql => sql.StartsWith("SELECT", StringComparison.Ordinal));
            if (expected == UpgradeState.Target)
            {
                string.Join("\n", commands)
                    .Should()
                    .NotMatchRegex(@"(?i)\b(FROM|JOIN)\s+\[?dms\]?\.\[?DocumentCache\b");
            }
        }
    }
}
