// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using Dapper;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[Category("DmsSchoolYears")]
[NonParallelizable]
internal abstract class SchoolYearMigrationFixture(DatabaseProvider provider)
{
    private const string SchemaSet52 = "ds-5.2-tpdm-sample-homograph";
    private const string SchemaSet61 = "ds-6.1-sample-homograph";
    private bool Postgres => provider == DatabaseProvider.Postgresql;

    protected readonly DmsTestDatabase _targetPrimary = new(provider);
    protected readonly DmsTestDatabase _secondTargetPrimary = new(provider);

    [OneTimeSetUp]
    public void ProvisionTargets()
    {
        _targetPrimary.CreateEmpty("district", SchemaSet52);
        _targetPrimary.Provision("target");
        _secondTargetPrimary.CreateEmpty("last", SchemaSet52);
        _secondTargetPrimary.Provision("target");
    }

    [OneTimeTearDown]
    public void DropTargets()
    {
        _secondTargetPrimary.Dispose();
        _targetPrimary.Dispose();
    }

    private void ResetTargetPrimary(DmsTestDatabase db)
    {
        db.Connection.Execute(
            """
            DELETE FROM dms."DocumentCacheState";
            INSERT INTO dms."DocumentCacheState" ("StateId", "ProjectionLifecycleState", "CacheAheadRecoveryRequired")
            VALUES (1, 'Disabled', @False);
            DELETE FROM dms."DocumentProjectionWork";
            DELETE FROM edfi."SchoolYearType";
            DELETE FROM homograph."SchoolYearType";
            DELETE FROM dms."Document";
            """,
            new { False = false }
        );
    }

    protected sealed record SchoolYearSnapshot(
        long DocumentId,
        Guid DocumentUuid,
        short ResourceKeyId,
        short? CreatedByOwnershipTokenId,
        long DocumentContentVersion,
        int SchoolYear,
        string SchoolYearDescription,
        bool CurrentSchoolYear,
        long RowContentVersion,
        DateTime ContentCreatedAt,
        DateTime ContentLastModifiedAt
    );

    private sealed record HomographSchoolYearSnapshot(
        long DocumentId,
        Guid DocumentUuid,
        short ResourceKeyId,
        long DocumentContentVersion,
        string SchoolYear,
        long RowContentVersion,
        DateTime ContentCreatedAt,
        DateTime ContentLastModifiedAt
    );

    private sealed record ProjectionWorkSnapshot(
        long DocumentId,
        long RequiredContentVersion,
        DateTime FirstEnqueuedAt,
        DateTime LastEnqueuedAt
    );

    [TestCase("Tracking")]
    [TestCase("Disabled")]
    public void It_migrates_only_missing_edfi_school_years_and_preserves_existing_rows_gaps_and_homograph(
        string lifecycleState
    ) => VerifySchoolYearMigration(lifecycleState, _targetPrimary.Primary);

    protected void VerifySchoolYearMigration(string lifecycleState, DatabaseSelection primary)
    {
        using var cms = new CmsTestDatabase(provider);
        cms.Create();
        CmsUpgrade.Deploy(cms.Selection);
        ResetTargetPrimary(_targetPrimary);
        _targetPrimary.Connection.Execute(
            """UPDATE dms."DocumentCacheState" SET "ProjectionLifecycleState" = @lifecycleState WHERE "StateId" = 1""",
            new { lifecycleState }
        );

        _targetPrimary.SeedEdFiSchoolYear(2022, "Legacy 2022", currentSchoolYear: false);
        _targetPrimary.SeedEdFiSchoolYear(2041, "Custom Current 2041", currentSchoolYear: true);
        _targetPrimary.SeedEdFiSchoolYear(2051, "Future 2051", currentSchoolYear: false);
        _targetPrimary.SeedHomographSchoolYear("2044");
        _targetPrimary.Connection.Execute("""DELETE FROM dms."DocumentProjectionWork" """);

        var originalEdFi = ReadEdFiSchoolYears(_targetPrimary.Connection);
        var originalHomograph = ReadHomographSchoolYears(_targetPrimary.Connection);
        ReadProjectionWork(_targetPrimary.Connection).Should().BeEmpty();

        var inventory = DmsReleaseInventory.Load();
        var identity = new DmsSchemaIdentity(inventory);
        var selection = new UpgradeSelection(cms.Selection, [primary]);

        var inspected = identity.InspectPrimary(_targetPrimary.Connection, _targetPrimary.Primary);
        inspected.Result.State.Should().Be(UpgradeState.Pending, inspected.Result.Detail);
        inspected.ConvertCache.Should().BeFalse();
        inspected.PendingIndexes.Should().BeNull();
        int[] expectedMissing = [2038, 2039, 2040, 2042, 2043, 2044, 2045, 2046, 2047, 2048, 2049, 2050];
        inspected.MissingSchoolYears.Should().Equal(expectedMissing);

        var journal = ReadJournal(cms);
        var dryRun = RunCommand(UpgradeMode.DryRun, selection, identity, _targetPrimary.Connection.Database);
        dryRun.Exit.Should().Be(0, dryRun.Output + dryRun.Error);
        dryRun
            .Output.Should()
            .Contain("cms [Target]")
            .And.Contain("district [Pending]")
            .And.Contain("2038, 2039, 2040, 2042, 2043, 2044, 2045, 2046, 2047, 2048, 2049, 2050");
        ReadEdFiSchoolYears(_targetPrimary.Connection).Should().Equal(originalEdFi);
        ReadHomographSchoolYears(_targetPrimary.Connection).Should().Equal(originalHomograph);
        ReadProjectionWork(_targetPrimary.Connection).Should().BeEmpty();
        ReadJournal(cms).Should().Equal(journal);
        if (!Postgres)
        {
            dryRun
                .Sql.Exists(s => s.Contains("FROM dms.DocumentCache", StringComparison.OrdinalIgnoreCase))
                .Should()
                .BeFalse();
        }

        var apply = RunCommand(UpgradeMode.Apply, selection, identity, _targetPrimary.Connection.Database);
        apply.Exit.Should().Be(0, apply.Output + apply.Error);
        apply
            .Output.Should()
            .Contain("district [Target]")
            .And.Contain("Missing Ed-Fi school years (2038-2050): none.");
        if (!Postgres)
        {
            apply.Sql.Exists(s => s.StartsWith("DROP INDEX", StringComparison.Ordinal)).Should().BeFalse();
            apply.Sql.Exists(s => s.Contains("ALTER TABLE dms.DocumentCache")).Should().BeFalse();
            apply
                .Sql.Exists(s => s.Contains("FROM dms.DocumentCache", StringComparison.OrdinalIgnoreCase))
                .Should()
                .BeFalse();
        }

        var afterEdFi = ReadEdFiSchoolYears(_targetPrimary.Connection);
        afterEdFi.Select(r => r.SchoolYear).Should().Equal([2022, .. Enumerable.Range(2038, 13), 2051]);
        foreach (var existing in originalEdFi)
        {
            afterEdFi.Single(r => r.SchoolYear == existing.SchoolYear).Should().Be(existing);
        }
        ReadHomographSchoolYears(_targetPrimary.Connection).Should().Equal(originalHomograph);

        var edFiKeyId = _targetPrimary.Connection.QuerySingle<short>(
            """
            SELECT "ResourceKeyId" FROM dms."ResourceKey"
            WHERE "ProjectName" = 'Ed-Fi' AND "ResourceName" = 'SchoolYearType'
            """
        );
        var homographKeyId = _targetPrimary.Connection.QuerySingle<short>(
            """
            SELECT "ResourceKeyId" FROM dms."ResourceKey"
            WHERE "ProjectName" = 'Homograph' AND "ResourceName" = 'SchoolYearType'
            """
        );
        edFiKeyId.Should().Be(inventory.SchemaSets[SchemaSet52].SchoolYearResourceKeyId!.Value);
        edFiKeyId.Should().NotBe(homographKeyId);

        var added = afterEdFi.Where(r => expectedMissing.Contains(r.SchoolYear)).ToArray();
        added.Should().HaveCount(12);
        added.Select(r => r.DocumentUuid).Should().OnlyHaveUniqueItems();
        foreach (var row in added)
        {
            row.DocumentUuid.Should().NotBe(Guid.Empty);
            row.ResourceKeyId.Should().Be(edFiKeyId);
            row.CreatedByOwnershipTokenId.Should().BeNull();
            row.SchoolYearDescription.Should().Be($"{row.SchoolYear - 1}-{row.SchoolYear}");
            row.CurrentSchoolYear.Should().BeFalse();
            row.DocumentContentVersion.Should().BeGreaterThan(0);
            row.RowContentVersion.Should().Be(row.DocumentContentVersion);
            row.ContentCreatedAt.Should().Be(row.ContentLastModifiedAt);
        }

        var afterWork = ReadProjectionWork(_targetPrimary.Connection);
        if (lifecycleState == "Tracking")
        {
            afterWork
                .Select(w => (w.DocumentId, w.RequiredContentVersion))
                .Should()
                .BeEquivalentTo(added.Select(a => (a.DocumentId, a.DocumentContentVersion)));
        }
        else
        {
            afterWork.Should().BeEmpty();
        }

        // Second dry-run and apply are target-only no-ops that preserve IDs, versions and projection work.
        foreach (var mode in new[] { UpgradeMode.DryRun, UpgradeMode.Apply })
        {
            var rerun = RunCommand(mode, selection, identity, _targetPrimary.Connection.Database);
            rerun.Exit.Should().Be(0, rerun.Output + rerun.Error);
            rerun
                .Output.Should()
                .Contain("district [Target]")
                .And.Contain("Missing Ed-Fi school years (2038-2050): none.")
                .And.NotContain("[Pending]");
            ReadEdFiSchoolYears(_targetPrimary.Connection).Should().Equal(afterEdFi);
            ReadHomographSchoolYears(_targetPrimary.Connection).Should().Equal(originalHomograph);
            ReadProjectionWork(_targetPrimary.Connection).Should().Equal(afterWork);
        }
    }

    [Test]
    public void It_reports_no_seed_work_when_the_required_range_is_already_complete()
    {
        ResetTargetPrimary(_targetPrimary);

        var identity = new DmsSchemaIdentity(DmsReleaseInventory.Load());
        var before = identity.InspectPrimary(_targetPrimary.Connection, _targetPrimary.Primary);
        before.Result.State.Should().Be(UpgradeState.Pending, before.Result.Detail);
        before.MissingSchoolYears.Should().Equal(Enumerable.Range(2038, 13));

        _targetPrimary.SeedRequiredSchoolYears();
        // A complete range requires no inserts and therefore does not depend on DocumentCacheState.
        _targetPrimary.Connection.Execute("""DELETE FROM dms."DocumentCacheState" """);

        var after = identity.InspectPrimary(_targetPrimary.Connection, _targetPrimary.Primary);
        after.Result.State.Should().Be(UpgradeState.Target, after.Result.Detail);
        after.MissingSchoolYears.Should().BeEmpty();
        after.Result.Detail.Should().Contain("Missing Ed-Fi school years (2038-2050): none.");
    }

    [TestCase(null)]
    [TestCase(351)]
    public void It_requires_the_correct_pin_even_when_no_school_years_are_missing(short? resourceKeyId)
    {
        ResetTargetPrimary(_targetPrimary);
        _targetPrimary.SeedRequiredSchoolYears();
        var inspection = DmsSchoolYears.Inspect(
            _targetPrimary.Connection,
            provider,
            DmsReleaseInventory.Load().SchoolYears!,
            resourceKeyId
        );
        inspection.Result.State.Should().Be(UpgradeState.Blocked);
        inspection
            .Result.Detail.Should()
            .Contain("Ed-Fi SchoolYearType ResourceKeyId")
            .And.Contain("2038-2050): none.");
    }

    [Test]
    public void It_blocks_a_swapped_school_year_key_in_preflight_and_the_primary_transaction()
    {
        using var cms = new CmsTestDatabase(provider);
        cms.Create();
        cms.DeployThrough(CmsTestDatabase.BaselineEnd);
        ResetTargetPrimaries();
        var identity = new DmsSchemaIdentity(DmsReleaseInventory.Load());
        var last = _secondTargetPrimary;
        var selection = new UpgradeSelection(cms.Selection, [_targetPrimary.Primary, last.Primary]);
        var pending = RunCommand(UpgradeMode.DryRun, selection, identity);
        pending.Exit.Should().Be(0, pending.Output + pending.Error);
        pending.Output.Should().Contain("last [Pending]");

        // Exchange two valid Ed-Fi mappings without changing the count or the EffectiveSchema stamp.
        const string swap = """
            UPDATE dms."ResourceKey" SET "ResourceName" = 'SwapSchool'
            WHERE "ProjectName" = 'Ed-Fi' AND "ResourceName" = 'School';
            UPDATE dms."ResourceKey" SET "ResourceName" = 'School'
            WHERE "ProjectName" = 'Ed-Fi' AND "ResourceName" = 'SchoolYearType';
            UPDATE dms."ResourceKey" SET "ResourceName" = 'SchoolYearType'
            WHERE "ProjectName" = 'Ed-Fi' AND "ResourceName" = 'SwapSchool';
            """;
        last.Connection.Execute(swap).Should().Be(3);
        try
        {
            const string reason =
                "Ed-Fi SchoolYearType ResourceKeyId is 244 in dms.ResourceKey, expected 250";
            AssertLastPrimaryBlocksSelection(cms, selection, identity, reason);
            var recheck = new DmsPrimaryUpgrade(identity).Apply(last.Primary);
            recheck.State.Should().Be(UpgradeState.Blocked);
            recheck.Detail.Should().Contain(reason).And.Contain("2038, 2039");
            last.Connection.ExecuteScalar<int>("""SELECT COUNT(*) FROM dms."Document" """).Should().Be(0);
            ReadEdFiSchoolYears(last.Connection).Should().BeEmpty();
        }
        finally
        {
            last.Connection.Execute(swap);
        }
    }

    [TestCase("missing-cache-state", "DocumentCacheState")]
    [TestCase("unsupported-lifecycle", "ProjectionLifecycleState")]
    [TestCase("disabled-stamp-trigger", "TR_SchoolYearType_Stamp")]
    [TestCase("disabled-enqueue-trigger", "TR_Document_EnqueueProjection")]
    public void It_blocks_every_database_when_a_school_year_prerequisite_fails_on_the_last_primary(
        string fault,
        string expectedReason
    )
    {
        using var cms = new CmsTestDatabase(provider);
        cms.Create();
        cms.DeployThrough(CmsTestDatabase.BaselineEnd);
        ResetTargetPrimaries();

        Action restore = () => { };
        try
        {
            switch (fault)
            {
                case "missing-cache-state":
                    _secondTargetPrimary.Connection.Execute("""DELETE FROM dms."DocumentCacheState" """);
                    break;
                case "unsupported-lifecycle":
                    _secondTargetPrimary.Connection.Execute(
                        """
                        ALTER TABLE dms."DocumentCacheState" DROP CONSTRAINT "CK_DocumentCacheState_Lifecycle";
                        UPDATE dms."DocumentCacheState" SET "ProjectionLifecycleState" = 'tracking' WHERE "StateId" = 1;
                        """
                    );
                    restore = () =>
                        _secondTargetPrimary.Connection.Execute(
                            Postgres
                                ? """
                                UPDATE dms."DocumentCacheState" SET "ProjectionLifecycleState" = 'Disabled' WHERE "StateId" = 1;
                                ALTER TABLE dms."DocumentCacheState" ADD CONSTRAINT "CK_DocumentCacheState_Lifecycle"
                                    CHECK ("ProjectionLifecycleState" IN ('Disabled', 'Resetting', 'Rebuilding', 'Tracking'));
                                """
                                : """
                                UPDATE dms.DocumentCacheState SET ProjectionLifecycleState = 'Disabled' WHERE StateId = 1;
                                ALTER TABLE dms.DocumentCacheState ADD CONSTRAINT CK_DocumentCacheState_Lifecycle
                                    CHECK (([ProjectionLifecycleState] = 'Disabled' AND DATALENGTH([ProjectionLifecycleState]) = 8)
                                        OR ([ProjectionLifecycleState] = 'Resetting' AND DATALENGTH([ProjectionLifecycleState]) = 9)
                                        OR ([ProjectionLifecycleState] = 'Rebuilding' AND DATALENGTH([ProjectionLifecycleState]) = 10)
                                        OR ([ProjectionLifecycleState] = 'Tracking' AND DATALENGTH([ProjectionLifecycleState]) = 8));
                                """
                        );
                    break;
                case "disabled-stamp-trigger":
                    _secondTargetPrimary.Connection.Execute(
                        Postgres
                            ? """ALTER TABLE edfi."SchoolYearType" DISABLE TRIGGER "TR_SchoolYearType_Stamp" """
                            : "DISABLE TRIGGER edfi.TR_SchoolYearType_Stamp ON edfi.SchoolYearType"
                    );
                    restore = () =>
                        _secondTargetPrimary.Connection.Execute(
                            Postgres
                                ? """ALTER TABLE edfi."SchoolYearType" ENABLE TRIGGER "TR_SchoolYearType_Stamp" """
                                : "ENABLE TRIGGER edfi.TR_SchoolYearType_Stamp ON edfi.SchoolYearType"
                        );
                    break;
                case "disabled-enqueue-trigger":
                    _secondTargetPrimary.Connection.Execute(
                        Postgres
                            ? """ALTER TABLE dms."Document" DISABLE TRIGGER "TR_Document_EnqueueProjectionInsert" """
                            : "DISABLE TRIGGER dms.TR_Document_EnqueueProjectionWork ON dms.Document"
                    );
                    restore = () =>
                        _secondTargetPrimary.Connection.Execute(
                            Postgres
                                ? """ALTER TABLE dms."Document" ENABLE TRIGGER "TR_Document_EnqueueProjectionInsert" """
                                : "ENABLE TRIGGER dms.TR_Document_EnqueueProjectionWork ON dms.Document"
                        );
                    break;
            }

            var identity = new DmsSchemaIdentity(DmsReleaseInventory.Load());
            var selection = new UpgradeSelection(
                cms.Selection,
                [_targetPrimary.Primary, _secondTargetPrimary.Primary]
            );
            AssertLastPrimaryBlocksSelection(cms, selection, identity, expectedReason);

            // Also confirm the transaction rechecks prerequisites after an earlier successful preflight.
            _targetPrimary.Connection.Execute("""DELETE FROM dms."DocumentCacheState" """);
            var recheck = new DmsPrimaryUpgrade(identity).Apply(_targetPrimary.Primary);
            recheck.State.Should().Be(UpgradeState.Blocked);
            recheck.Detail.Should().Contain("DocumentCacheState");
            _targetPrimary
                .Connection.ExecuteScalar<int>("""SELECT COUNT(*) FROM edfi."SchoolYearType" """)
                .Should()
                .Be(0);
            _targetPrimary
                .Connection.ExecuteScalar<int>("""SELECT COUNT(*) FROM dms."Document" """)
                .Should()
                .Be(0);
        }
        finally
        {
            restore();
            ResetTargetPrimaries();
        }
    }

    protected void ResetTargetPrimaries()
    {
        ResetTargetPrimary(_targetPrimary);
        ResetTargetPrimary(_secondTargetPrimary);
    }

    protected (int Id, string ScriptName, DateTime Applied)[] ReadJournal(CmsTestDatabase cms)
    {
        string id = Postgres ? "schemaversionsid" : "Id";
        return cms
            .Connection.Query<(int, string, DateTime)>(
                $"SELECT {id}, ScriptName, Applied FROM {cms.JournalTable} ORDER BY {id}"
            )
            .ToArray();
    }

    protected void AssertLastPrimaryBlocksSelection(
        CmsTestDatabase cms,
        UpgradeSelection selection,
        DmsSchemaIdentity identity,
        string expectedReason
    )
    {
        var baselineJournal = ReadJournal(cms);

        foreach (var mode in new[] { UpgradeMode.DryRun, UpgradeMode.Apply })
        {
            var run = RunCommand(mode, selection, identity);
            run.Exit.Should().Be(1, run.Output + run.Error);
            run.Output.Should()
                .Contain("cms [Pending]")
                .And.Contain("district [Pending]")
                .And.Contain("last [Blocked]")
                .And.Contain("2038, 2039")
                .And.Contain(expectedReason);
            ReadJournal(cms).Should().Equal(baselineJournal);
            _targetPrimary
                .Connection.ExecuteScalar<int>("""SELECT COUNT(*) FROM edfi."SchoolYearType" """)
                .Should()
                .Be(0);
            _targetPrimary
                .Connection.ExecuteScalar<int>("""SELECT COUNT(*) FROM dms."Document" """)
                .Should()
                .Be(0);
            _secondTargetPrimary
                .Connection.ExecuteScalar<int>("""SELECT COUNT(*) FROM edfi."SchoolYearType" """)
                .Should()
                .Be(0);
        }
    }

    [Test]
    public void It_reports_the_rejected_school_year_and_rolls_back_before_the_next_primary()
    {
        using var cms = new CmsTestDatabase(provider);
        cms.Create();
        CmsUpgrade.Deploy(cms.Selection);
        ResetTargetPrimaries();
        var connection = _targetPrimary.Connection;
        connection.Execute(
            """
            UPDATE dms."DocumentCacheState" SET "ProjectionLifecycleState" = 'Tracking' WHERE "StateId" = 1;
            ALTER TABLE edfi."SchoolYearType" ADD CONSTRAINT private_year_rule CHECK ("SchoolYear" <> 2047);
            """
        );
        try
        {
            var selection = new UpgradeSelection(
                cms.Selection,
                [_targetPrimary.Primary, _secondTargetPrimary.Primary]
            );
            var failed = RunCommand(UpgradeMode.Apply, selection, new(DmsReleaseInventory.Load()));
            string code = Postgres ? "PostgreSQL SQLSTATE 23514" : "SQL Server error 547";
            failed.Exit.Should().Be(1, failed.Output + failed.Error);
            failed
                .Error.Should()
                .Contain(
                    $"district [Stopped] School-year migration failed before commit at school year 2047. {code}."
                )
                .And.Contain("Still pending after the stopped database: last");
            (failed.Output + failed.Error).Should().NotContain("private_year_rule");
            foreach (var db in new[] { _targetPrimary, _secondTargetPrimary })
            {
                db.Connection.ExecuteScalar<int>("""SELECT COUNT(*) FROM dms."Document" """).Should().Be(0);
                db.Connection.ExecuteScalar<int>("""SELECT COUNT(*) FROM edfi."SchoolYearType" """)
                    .Should()
                    .Be(0);
                ReadProjectionWork(db.Connection).Should().BeEmpty();
            }
        }
        finally
        {
            connection.Execute("""ALTER TABLE edfi."SchoolYearType" DROP CONSTRAINT private_year_rule""");
        }
    }

    [Test]
    public void It_rolls_back_and_recovers_combined_index_cache_and_school_year_changes_atomically()
    {
        using var cms = new CmsTestDatabase(provider);
        using var primary = new DmsTestDatabase(provider);
        cms.Create();
        CmsUpgrade.Deploy(cms.Selection);
        primary.CreateEmpty("combined", SchemaSet61);
        primary.Provision("source");
        primary.Connection.Execute(
            """UPDATE dms."DocumentCacheState" SET "ProjectionLifecycleState" = 'Tracking' WHERE "StateId" = 1"""
        );

        SeedCacheRow(primary.Connection);
        primary.SeedEdFiSchoolYear(2041, "Custom 2041", currentSchoolYear: true);
        primary.Connection.Execute("""DELETE FROM dms."DocumentProjectionWork" """);

        var originalYears = ReadEdFiSchoolYears(primary.Connection);
        var originalDocCount = primary.Connection.ExecuteScalar<int>(
            """SELECT COUNT(*) FROM dms."Document" """
        );
        originalDocCount.Should().Be(2);

        var inventory = DmsReleaseInventory.Load();
        var identity = new DmsSchemaIdentity(inventory);
        var changes = inventory.SchemaSets[SchemaSet61].LoadIndexChanges(provider)!;
        var selection = new UpgradeSelection(cms.Selection, [primary.Primary]);

        bool sawUncommittedChanges = false;
        var failingWriter = new DmsPrimaryUpgrade(identity, beforeCommit: tx =>
        {
            var conn = tx.Connection!;
            conn.Query<int>(
                    """SELECT "SchoolYear" FROM edfi."SchoolYearType" ORDER BY "SchoolYear" """,
                    transaction: tx
                )
                .Should()
                .Equal(Enumerable.Range(2038, 13));
            conn.ExecuteScalar<int>("""SELECT COUNT(*) FROM dms."Document" """, transaction: tx)
                .Should()
                .Be(originalDocCount + 12);
            conn.ExecuteScalar<int>("""SELECT COUNT(*) FROM dms."DocumentProjectionWork" """, transaction: tx)
                .Should()
                .Be(12);
            changes.Inspect(conn, provider, tx).State.Should().Be(UpgradeState.Target);
            if (!Postgres)
            {
                MssqlCacheSchema
                    .Inspect(conn, MssqlCacheTarget.NativeJson, tx)
                    .State.Should()
                    .Be(UpgradeState.Target);
            }
            sawUncommittedChanges = true;
            throw new IOException("injected post-seed pre-commit failure");
        });

        var failed = RunCommand(UpgradeMode.Apply, selection, identity, writer: failingWriter);
        sawUncommittedChanges.Should().BeTrue();
        failed.Exit.Should().Be(1);
        failed.Error.Should().Contain("combined [Stopped]").And.Contain("before commit");

        // Inspect from a separate connection after rollback: no orphan documents, years or projection work.
        ReadEdFiSchoolYears(primary.Connection).Should().Equal(originalYears);
        primary
            .Connection.ExecuteScalar<int>("""SELECT COUNT(*) FROM dms."Document" """)
            .Should()
            .Be(originalDocCount);
        ReadProjectionWork(primary.Connection).Should().BeEmpty();
        changes.Inspect(primary.Connection, provider).State.Should().Be(UpgradeState.Pending);
        if (!Postgres)
        {
            MssqlCacheSchema
                .Inspect(primary.Connection, MssqlCacheTarget.NativeJson)
                .State.Should()
                .Be(UpgradeState.Pending);
        }

        var dryRun = RunCommand(UpgradeMode.DryRun, selection, identity);
        dryRun.Exit.Should().Be(0, dryRun.Output + dryRun.Error);
        dryRun
            .Output.Should()
            .Contain("combined [Pending]")
            .And.Contain("2038, 2039, 2040, 2042, 2043, 2044, 2045, 2046, 2047, 2048, 2049, 2050");

        var retry = RunCommand(UpgradeMode.Apply, selection, identity);
        retry.Exit.Should().Be(0, retry.Output + retry.Error);
        retry
            .Output.Should()
            .Contain("combined [Target]")
            .And.Contain("Missing Ed-Fi school years (2038-2050): none.");

        var migratedYears = ReadEdFiSchoolYears(primary.Connection);
        migratedYears.Select(r => r.SchoolYear).Should().Equal(Enumerable.Range(2038, 13));
        migratedYears.Single(r => r.SchoolYear == 2041).Should().Be(originalYears.Single());
        var added = migratedYears.Where(r => r.SchoolYear != 2041).ToArray();
        added.Should().HaveCount(12);
        added
            .Should()
            .OnlyContain(row =>
                row.ResourceKeyId == inventory.SchemaSets[SchemaSet61].SchoolYearResourceKeyId
            );
        var work = ReadProjectionWork(primary.Connection);
        work.Select(w => (w.DocumentId, w.RequiredContentVersion))
            .Should()
            .BeEquivalentTo(added.Select(a => (a.DocumentId, a.DocumentContentVersion)));
        changes.Inspect(primary.Connection, provider).State.Should().Be(UpgradeState.Target);
        if (!Postgres)
        {
            MssqlCacheSchema
                .Inspect(primary.Connection, MssqlCacheTarget.NativeJson)
                .State.Should()
                .Be(UpgradeState.Target);
        }

        // Target-only rerun preserves all IDs, versions and projection work.
        var final = RunCommand(UpgradeMode.Apply, selection, identity);
        final.Exit.Should().Be(0, final.Output + final.Error);
        final.Output.Should().Contain("combined [Target]").And.NotContain("[Pending]");
        ReadEdFiSchoolYears(primary.Connection).Should().Equal(migratedYears);
        ReadProjectionWork(primary.Connection).Should().Equal(work);
    }

    private void SeedCacheRow(DbConnection connection)
    {
        string json = Postgres ? "'{\"amount\":1.00}'::jsonb" : "N'{ \"amount\" : 1.00 }'";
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

    protected static List<SchoolYearSnapshot> ReadEdFiSchoolYears(DbConnection connection) =>
        connection
            .Query<SchoolYearSnapshot>(
                """
                SELECT d."DocumentId", d."DocumentUuid", d."ResourceKeyId", d."CreatedByOwnershipTokenId",
                       d."ContentVersion" AS "DocumentContentVersion",
                       s."SchoolYear", s."SchoolYearDescription", s."CurrentSchoolYear",
                       s."ContentVersion" AS "RowContentVersion",
                       s."ContentCreatedAt", s."ContentLastModifiedAt"
                FROM edfi."SchoolYearType" s
                JOIN dms."Document" d ON d."DocumentId" = s."DocumentId"
                ORDER BY s."SchoolYear"
                """
            )
            .AsList();

    private static List<HomographSchoolYearSnapshot> ReadHomographSchoolYears(DbConnection connection) =>
        connection
            .Query<HomographSchoolYearSnapshot>(
                """
                SELECT d."DocumentId", d."DocumentUuid", d."ResourceKeyId",
                       d."ContentVersion" AS "DocumentContentVersion",
                       s."SchoolYear", s."ContentVersion" AS "RowContentVersion",
                       s."ContentCreatedAt", s."ContentLastModifiedAt"
                FROM homograph."SchoolYearType" s
                JOIN dms."Document" d ON d."DocumentId" = s."DocumentId"
                ORDER BY s."SchoolYear"
                """
            )
            .AsList();

    private static List<ProjectionWorkSnapshot> ReadProjectionWork(DbConnection connection) =>
        connection
            .Query<ProjectionWorkSnapshot>(
                """
                SELECT "DocumentId", "RequiredContentVersion", "FirstEnqueuedAt", "LastEnqueuedAt"
                FROM dms."DocumentProjectionWork"
                ORDER BY "DocumentId"
                """
            )
            .AsList();

    protected (int Exit, string Output, string Error, List<string> Sql) RunCommand(
        UpgradeMode mode,
        UpgradeSelection selection,
        DmsSchemaIdentity identity,
        string? traceDatabase = null,
        DmsPrimaryUpgrade? writer = null
    )
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var command = UpgradeCommand.CreatePreflight(output, error, identity, writer ?? new(identity));
        var sql = new List<string>();
        int exit =
            !Postgres && traceDatabase is not null
                ? SqlClientCommandTrace.Observe(
                    cmd =>
                    {
                        if (cmd.Connection!.Database == traceDatabase)
                        {
                            sql.Add(cmd.CommandText);
                        }
                    },
                    () => command.Run(mode, selection)
                )
                : command.Run(mode, selection);
        return (exit, output.ToString(), error.ToString(), sql);
    }
}

[TestFixture]
internal class Given_a_sql_server_school_year_migration() : SchoolYearMigrationFixture(DatabaseProvider.Mssql)
{
    [TestCase(null, null, null)]
    [TestCase("dms.ChangeVersionSequence", null, "UPDATE")]
    [TestCase("dms.DocumentProjectionWork", "UPDATE", "INSERT")]
    [TestCase(
        "dms.DocumentProjectionWork",
        "INSERT, UPDATE (RequiredContentVersion)",
        "UPDATE (LastEnqueuedAt)"
    )]
    [TestCase(
        "dms.DocumentProjectionWork",
        "INSERT, UPDATE (LastEnqueuedAt)",
        "UPDATE (RequiredContentVersion)"
    )]
    public void It_checks_direct_permissions_only_when_the_school_year_ownership_chain_is_broken(
        string? target,
        string? existingPrivilege,
        string? missingPrivilege
    )
    {
        using var cms = new CmsTestDatabase(DatabaseProvider.Mssql);
        cms.Create();
        cms.DeployThrough(CmsTestDatabase.BaselineEnd);
        ResetTargetPrimaries();

        var db = _secondTargetPrimary.Connection;
        db.Execute(
            "UPDATE dms.DocumentCacheState SET ProjectionLifecycleState = 'Tracking' WHERE StateId = 1"
        );
        var login = $"seed_{Guid.NewGuid():N}";
        var password = $"Sy4!{Guid.NewGuid():N}";
        db.Execute($"CREATE LOGIN {login} WITH PASSWORD = '{password}'");
        try
        {
            db.Execute(
                $"""
                CREATE USER {login} FOR LOGIN {login};
                GRANT SELECT, VIEW DEFINITION TO {login};
                GRANT INSERT ON dms.Document TO {login};
                GRANT INSERT ON edfi.SchoolYearType TO {login};
                """
            );
            var options = new SqlConnectionStringBuilder(_secondTargetPrimary.Primary.ConnectionString)
            {
                IntegratedSecurity = false,
                UserID = login,
                Password = password,
            };
            var last = new DatabaseSelection(
                "last",
                DatabaseProvider.Mssql,
                options.ConnectionString,
                _secondTargetPrimary.Primary.SchemaSet
            );
            var selection = new UpgradeSelection(cms.Selection, [_targetPrimary.Primary, last]);
            var identity = new DmsSchemaIdentity(DmsReleaseInventory.Load());
            if (target is not null)
            {
                db.Execute(
                    $"""
                    CREATE USER other_seed_owner WITHOUT LOGIN;
                    ALTER AUTHORIZATION ON OBJECT::{target} TO other_seed_owner;
                    """
                );
                if (existingPrivilege is not null)
                {
                    db.Execute($"GRANT {existingPrivilege} ON {target} TO {login}");
                }
                AssertLastPrimaryBlocksSelection(cms, selection, identity, target);
                db.Execute($"GRANT {missingPrivilege} ON {target} TO {login}");
            }

            var pending = RunCommand(UpgradeMode.DryRun, selection, identity);
            pending.Exit.Should().Be(0, pending.Output + pending.Error);
            pending.Output.Should().Contain("last [Pending]");
            var apply = RunCommand(UpgradeMode.Apply, selection, identity);
            apply.Exit.Should().Be(0, apply.Output + apply.Error);
            db.Query<int>(
                    """
                    SELECT y.SchoolYear FROM edfi.SchoolYearType y
                    JOIN dms.Document d ON d.DocumentId = y.DocumentId
                    JOIN dms.DocumentProjectionWork w ON w.DocumentId = d.DocumentId
                        AND w.RequiredContentVersion = d.ContentVersion
                    ORDER BY y.SchoolYear
                    """
                )
                .Should()
                .Equal(Enumerable.Range(2038, 13));
            var complete = RunCommand(UpgradeMode.DryRun, selection, identity);
            complete.Exit.Should().Be(0, complete.Output + complete.Error);
            complete.Output.Should().Contain("last [Target]");
        }
        finally
        {
            if (target is not null)
            {
                db.Execute(
                    $"ALTER AUTHORIZATION ON OBJECT::{target} TO SCHEMA OWNER; DROP USER IF EXISTS other_seed_owner"
                );
            }
            db.Execute($"DROP USER IF EXISTS {login}; DROP LOGIN {login}");
        }
    }
}

[TestFixture]
internal class Given_a_postgresql_school_year_migration()
    : SchoolYearMigrationFixture(DatabaseProvider.Postgresql)
{
    [Test]
    public void It_stamps_and_enqueues_new_school_years_under_the_local_replication_role()
    {
        var primary = _targetPrimary.Primary;
        var options = new NpgsqlConnectionStringBuilder(primary.ConnectionString)
        {
            Options = "-c session_replication_role=local",
        };
        VerifySchoolYearMigration(
            "Tracking",
            new DatabaseSelection(
                primary.Label,
                primary.Provider,
                options.ConnectionString,
                primary.SchemaSet
            )
        );
    }

    [TestCase("dms.\"Document\"", "INSERT", "INSERT", "dms.Document table or required insert privileges")]
    [TestCase(
        "edfi.\"SchoolYearType\"",
        "INSERT",
        "INSERT",
        "edfi.SchoolYearType table or required insert privileges"
    )]
    [TestCase("SEQUENCE dms.\"ChangeVersionSequence\"", "USAGE", "UPDATE", "dms.ChangeVersionSequence")]
    public void It_requires_seed_privileges_only_when_years_are_missing(
        string target,
        string revokedPrivilege,
        string grantedPrivilege,
        string expectedReason
    )
    {
        using var cms = new CmsTestDatabase(DatabaseProvider.Postgresql);
        cms.Create();
        cms.DeployThrough(CmsTestDatabase.BaselineEnd);
        ResetTargetPrimaries();

        string role = $"seed_{Guid.NewGuid():N}";
        var db = _secondTargetPrimary.Connection;
        var options = new NpgsqlConnectionStringBuilder(_secondTargetPrimary.Primary.ConnectionString)
        {
            Options = $"-c role={role}",
        };
        var last = new DatabaseSelection(
            _secondTargetPrimary.Primary.Label,
            DatabaseProvider.Postgresql,
            options.ConnectionString,
            _secondTargetPrimary.Primary.SchemaSet
        );
        var identity = new DmsSchemaIdentity(DmsReleaseInventory.Load());
        db.Execute($"CREATE ROLE {role} IN ROLE pg_read_all_data");
        try
        {
            db.Execute(
                $"""
                GRANT USAGE ON ALL SEQUENCES IN SCHEMA dms TO {role};
                GRANT INSERT ON dms."Document", edfi."SchoolYearType" TO {role};
                REVOKE {revokedPrivilege} ON {target} FROM {role};
                """
            );
            var selection = new UpgradeSelection(cms.Selection, [_targetPrimary.Primary, last]);
            AssertLastPrimaryBlocksSelection(cms, selection, identity, expectedReason);

            db.Execute($"GRANT {grantedPrivilege} ON {target} TO {role}");
            var journal = ReadJournal(cms);
            var pending = RunCommand(UpgradeMode.DryRun, selection, identity);
            pending.Exit.Should().Be(0, pending.Output + pending.Error);
            pending.Output.Should().Contain("last [Pending]");
            ReadJournal(cms).Should().Equal(journal);
            ReadEdFiSchoolYears(_targetPrimary.Connection).Should().BeEmpty();
            ReadEdFiSchoolYears(db).Should().BeEmpty();

            var apply = RunCommand(UpgradeMode.Apply, selection, identity);
            apply.Exit.Should().Be(0, apply.Output + apply.Error);
            var years = ReadEdFiSchoolYears(db);
            years.Select(row => row.SchoolYear).Should().Equal(Enumerable.Range(2038, 13));
            years
                .Should()
                .OnlyContain(row =>
                    row.DocumentContentVersion > 0 && row.RowContentVersion == row.DocumentContentVersion
                );
            db.Execute(
                $"""
                REVOKE INSERT ON dms."Document", edfi."SchoolYearType" FROM {role};
                REVOKE USAGE, UPDATE ON ALL SEQUENCES IN SCHEMA dms FROM {role};
                """
            );
            var complete = RunCommand(UpgradeMode.DryRun, selection, identity);
            complete.Exit.Should().Be(0, complete.Output + complete.Error);
            complete.Output.Should().Contain("last [Target]");
        }
        finally
        {
            db.Execute($"DROP OWNED BY {role}; DROP ROLE {role}");
        }
    }
}
