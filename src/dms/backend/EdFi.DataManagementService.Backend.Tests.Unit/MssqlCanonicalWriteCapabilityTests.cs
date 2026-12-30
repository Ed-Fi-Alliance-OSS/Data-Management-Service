// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Mssql;
using EdFi.DataManagementService.Core.External.Backend;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

[TestFixture]
public class Given_Mssql_CanonicalWriteCapability
{
    private const string ValidDefinition = """
        UPDATE d SET d.ContentVersion = NEXT VALUE FOR dms.ChangeVersion;
        SET @dmsCanonicalStampRows += ROWCOUNT_BIG();
        INSERT INTO tracked_changes_edfi.School SELECT 1;
        SET @dmsCanonicalHistoryRows += ROWCOUNT_BIG();
        DECLARE @dmsCanonicalToken nvarchar(32) = TRY_CONVERT(nvarchar(32), SESSION_CONTEXT(N'edfi.dms.canonical_write'));
        IF (EXISTS (SELECT 1 FROM inserted) OR EXISTS (SELECT 1 FROM deleted)) AND @dmsCanonicalToken IS NOT NULL AND LEN(@dmsCanonicalToken) = 32 AND @dmsCanonicalToken NOT LIKE '%[^0-9a-f]%'
        BEGIN
            RAISERROR(N'DMS1017|1|%s|%I64d|%I64d', 10, 1, @dmsCanonicalToken, @dmsCanonicalStampRows, @dmsCanonicalHistoryRows);
        END;
        """;

    [Test]
    public void It_accepts_only_complete_executable_stamp_history_and_message_sites()
    {
        MssqlCanonicalWriteCapabilityValidator
            .HasExpectedExecutableSites(ValidDefinition, historyInsertSites: 1)
            .Should()
            .BeTrue();
    }

    [Test]
    public void It_accepts_two_stamping_statements_only_when_each_is_followed_by_its_capture()
    {
        const string Capture = "SET @dmsCanonicalStampRows += ROWCOUNT_BIG();";
        const string OtherBranch =
            "UPDATE d SET d.ContentVersion = NEXT VALUE FOR dms.ChangeVersion WHERE d.DocumentId = @firstDocumentId;";

        MssqlCanonicalWriteCapabilityValidator
            .HasExpectedExecutableSites(
                $"IF @firstDocumentId = @lastDocumentId BEGIN {OtherBranch} {Capture} END ELSE BEGIN {ValidDefinition} END",
                historyInsertSites: 1,
                stampSites: 2
            )
            .Should()
            .BeTrue();
        MssqlCanonicalWriteCapabilityValidator
            .HasExpectedExecutableSites(
                $"IF @firstDocumentId = @lastDocumentId BEGIN {OtherBranch} END {Capture} {ValidDefinition}",
                historyInsertSites: 1,
                stampSites: 2
            )
            .Should()
            .BeFalse();
    }

    [Test]
    public void It_rejects_a_message_guard_that_stays_silent_for_updates_without_stamped_rows()
    {
        // A statement that touches rows but changes no stored value (for example a decimal that
        // rounds back to the stored scale) must still acknowledge a zero-count observation.
        string definition = ValidDefinition.Replace(
            "EXISTS (SELECT 1 FROM inserted) OR EXISTS (SELECT 1 FROM deleted)",
            "EXISTS (SELECT 1 FROM @stamped) OR (EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted))",
            StringComparison.Ordinal
        );

        MssqlCanonicalWriteCapabilityValidator
            .HasExpectedExecutableSites(definition, historyInsertSites: 1)
            .Should()
            .BeFalse();
    }

    [TestCase("AssetError")]
    [TestCase("WithLog")]
    [TestCase("WithNowait")]
    public void It_accepts_option_text_in_business_identifiers_and_values(string column)
    {
        string definition = ValidDefinition.Replace(
            "INSERT INTO tracked_changes_edfi.School SELECT 1;",
            $"INSERT INTO tracked_changes_edfi.School ([{column}]) SELECT N'{column}';",
            StringComparison.Ordinal
        );

        MssqlCanonicalWriteCapabilityValidator
            .HasExpectedExecutableSites(definition, historyInsertSites: 1)
            .Should()
            .BeTrue();
    }

    [TestCase(", 10, 1,", ", 16, 1,")]
    [TestCase("DMS1017|", "dms1017|")]
    [TestCase("LEN(@dmsCanonicalToken) = 32", "LEN(@dmsCanonicalToken) = 320")]
    [TestCase("LEN(@dmsCanonicalToken) = 32", "LEN(@dmsCanonicalToken) = 32 + 1")]
    [TestCase("AND LEN(@dmsCanonicalToken)", "OR LEN(@dmsCanonicalToken)")]
    [TestCase("NOT LIKE '%[^0-9a-f]%'", "LIKE '%[^0-9a-f]%'")]
    [TestCase("RAISERROR(N'", "IF 1 = 0 RAISERROR(N'")]
    [TestCase(", 10, 1,", ", 10, 2,")]
    [TestCase(
        "@dmsCanonicalStampRows, @dmsCanonicalHistoryRows);",
        "@dmsCanonicalHistoryRows, @dmsCanonicalStampRows);"
    )]
    [TestCase("@dmsCanonicalToken, @dmsCanonicalStampRows,", "@dmsCanonicalStampRows, @dmsCanonicalToken,")]
    [TestCase("@dmsCanonicalHistoryRows);", "@dmsCanonicalHistoryRows) WITH SETERROR;")]
    [TestCase("@dmsCanonicalHistoryRows);", "@dmsCanonicalHistoryRows) WITH LOG;")]
    [TestCase("@dmsCanonicalHistoryRows);", "@dmsCanonicalHistoryRows) WITH NOWAIT;")]
    [TestCase("@dmsCanonicalHistoryRows);", "@dmsCanonicalHistoryRows) WITH NOWAIT, SETERROR;")]
    public void It_rejects_drift_in_the_actual_protocol_statement(string original, string replacement)
    {
        string definition = ValidDefinition.Replace(original, replacement, StringComparison.Ordinal);
        definition.Should().NotBe(ValidDefinition, "each regression case must change the definition");
        MssqlCanonicalWriteCapabilityValidator
            .HasExpectedExecutableSites(definition, historyInsertSites: 1)
            .Should()
            .BeFalse();
    }

    [Test]
    public void It_does_not_accept_an_inactive_valid_guard_in_place_of_the_message_guard()
    {
        string definition =
            ValidDefinition.Replace(
                "LEN(@dmsCanonicalToken) = 32",
                "LEN(@dmsCanonicalToken) = 320",
                StringComparison.Ordinal
            ) + "\nIF 1 = 0 BEGIN IF LEN(@dmsCanonicalToken) = 32 SELECT 1; END;";

        MssqlCanonicalWriteCapabilityValidator
            .HasExpectedExecutableSites(definition, historyInsertSites: 1)
            .Should()
            .BeFalse();
    }

    [Test]
    public void It_accepts_sql_keyword_case_and_whitespace_variations_with_exact_protocol_literals()
    {
        string definition = ValidDefinition
            .Replace("RAISERROR", "raiserror", StringComparison.Ordinal)
            .Replace("LEN(", "len (", StringComparison.Ordinal)
            .Replace(" = 32 AND", " = 32\nAND", StringComparison.Ordinal);

        MssqlCanonicalWriteCapabilityValidator
            .HasExpectedExecutableSites(definition, historyInsertSites: 1)
            .Should()
            .BeTrue();
    }

    [Test]
    public void It_rejects_comment_only_markers()
    {
        string definition = """
            -- SET @dmsCanonicalStampRows += ROWCOUNT_BIG();
            /* SET @dmsCanonicalHistoryRows += ROWCOUNT_BIG(); */
            /* RAISERROR(N'DMS1017|1|%s|%I64d|%I64d', 10, 1, @token, 0, 0); */
            /* IF EXISTS (SELECT 1 FROM inserted) OR EXISTS (SELECT 1 FROM deleted) */
            """;

        MssqlCanonicalWriteCapabilityValidator
            .HasExpectedExecutableSites(definition, historyInsertSites: 1)
            .Should()
            .BeFalse();
    }

    [Test]
    public void It_preserves_quoted_comment_markers_while_removing_comments()
    {
        string cleaned = MssqlCanonicalWriteCapabilityValidator.RemoveComments(
            "SELECT N'-- /* value */'; -- ignore\nSELECT 1 /* nested /* comment */ end */"
        );

        cleaned.Should().Contain("N'-- /* value */'");
        cleaned.Should().Contain("SELECT 1");
        cleaned.Should().NotContain("ignore");
        cleaned.Should().NotContain("nested");
    }

    [Test]
    public async Task It_coalesces_concurrent_validation_and_retains_stable_verdicts_per_target_inventory()
    {
        var cache = new MssqlCanonicalWriteCapabilityCache();
        CanonicalWriteContext context = CreateContext("schema-v1");
        EffectiveDataStoreTarget target = EffectiveDataStoreTarget.Primary("Server=localhost;Database=dms");
        int calls = 0;
        var releaseValidation = new TaskCompletionSource<CanonicalWriteCapability>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        Task<CanonicalWriteCapability>[] firstWave = Enumerable
            .Range(0, 8)
            .Select(_ => cache.GetOrValidateAsync(context, target, () =>
                {
                    Interlocked.Increment(ref calls);
                    return releaseValidation.Task;
                }))
            .ToArray();
        releaseValidation.SetResult(new CanonicalWriteCapability(true, null));

        CanonicalWriteCapability[] results = await Task.WhenAll(firstWave);
        calls.Should().Be(1);
        results.Should().OnlyContain(result => result.IsAvailable);

        CanonicalWriteCapability retained = await cache.GetOrValidateAsync(context, target, () =>
            throw new AssertionException("A stable capability verdict should be retained.")
        );
        retained.IsAvailable.Should().BeTrue();

        int distinctCalls = 0;
        await cache.GetOrValidateAsync(CreateContext("schema-v2"), target, () =>
        {
            distinctCalls++;
            return Task.FromResult(new CanonicalWriteCapability(true, null));
        });
        await cache.GetOrValidateAsync(
            context,
            EffectiveDataStoreTarget.Primary("Server=localhost;Database=other"),
            () =>
            {
                distinctCalls++;
                return Task.FromResult(new CanonicalWriteCapability(true, null));
            }
        );
        distinctCalls.Should().Be(2, "a different inventory and target require independent validations");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_cancels_only_the_waiter_and_retains_the_owners_verdict_or_failure_cooldown(
        bool validationFails
    )
    {
        var time = new FakeTimeProvider();
        var cache = new MssqlCanonicalWriteCapabilityCache(time);
        CanonicalWriteContext context = CreateContext("schema-waiter-cancellation");
        EffectiveDataStoreTarget target = EffectiveDataStoreTarget.Primary("Server=localhost;Database=dms");
        using var cancellation = new CancellationTokenSource();
        var release = new TaskCompletionSource<CanonicalWriteCapability>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var failure = new InvalidOperationException("Metadata validation failed.");
        int calls = 0;
        Task<CanonicalWriteCapability> Validate() =>
            ++calls == 1 ? release.Task : Task.FromResult(new CanonicalWriteCapability(true, null));
        Task<CanonicalWriteCapability> owner = cache.GetOrValidateAsync(context, target, Validate);
        Task<CanonicalWriteCapability> waiter = cache.GetOrValidateAsync(
            context,
            target,
            Validate,
            cancellation.Token
        );
        try
        {
            calls.Should().Be(1);
            await cancellation.CancelAsync();
            Func<Task> wait = async () => await waiter.WaitAsync(TimeSpan.FromSeconds(10));
            (await wait.Should().ThrowAsync<OperationCanceledException>())
                .Which.CancellationToken.Should()
                .Be(cancellation.Token);
            owner.IsCompleted.Should().BeFalse("the waiter's cancellation must not finish validation");

            Task<CanonicalWriteCapability> follower = cache.GetOrValidateAsync(context, target, Validate);
            calls.Should().Be(1, "a cancelled waiter must not evict the owner's in-flight entry");
            if (validationFails)
            {
                release.SetException(failure);
                Func<Task> ownerWait = async () => await owner.WaitAsync(TimeSpan.FromSeconds(10));
                Func<Task> followerWait = async () => await follower.WaitAsync(TimeSpan.FromSeconds(10));
                (await ownerWait.Should().ThrowAsync<InvalidOperationException>())
                    .Which.Should()
                    .BeSameAs(failure);
                (await followerWait.Should().ThrowAsync<InvalidOperationException>())
                    .Which.Should()
                    .BeSameAs(failure);
                Func<Task> duringCooldown = async () =>
                    await cache.GetOrValidateAsync(context, target, Validate);
                (await duringCooldown.Should().ThrowAsync<InvalidOperationException>())
                    .Which.Should()
                    .BeSameAs(failure);
                calls.Should().Be(1);
                time.Advance(MssqlCanonicalWriteCapabilityCache.FailureCooldown);
            }
            else
            {
                release.SetResult(new CanonicalWriteCapability(true, null));
                (await owner.WaitAsync(TimeSpan.FromSeconds(10))).IsAvailable.Should().BeTrue();
                (await follower.WaitAsync(TimeSpan.FromSeconds(10))).IsAvailable.Should().BeTrue();
            }
            (await cache.GetOrValidateAsync(context, target, Validate)).IsAvailable.Should().BeTrue();
            calls.Should().Be(validationFails ? 2 : 1);
        }
        finally
        {
            release.TrySetCanceled();
        }
    }

    [Test]
    public async Task It_revalidates_a_replaced_model_inventory_with_the_same_mapping_set_key()
    {
        var cache = new MssqlCanonicalWriteCapabilityCache();
        CanonicalWriteContext original = CreateContext("same-schema");
        EffectiveDataStoreTarget target = EffectiveDataStoreTarget.Primary("Server=localhost;Database=dms");
        await cache.GetOrValidateAsync(original, target, () =>
            Task.FromResult(new CanonicalWriteCapability(true, null))
        );
        var replacementModel = original.MappingSet.Model with
        {
            TrackedChangeTablesInNameOrder =
            [
                new TrackedChangeTableInfo(
                    new DbTableName(new DbSchemaName("tracked_changes_edfi"), "School"),
                    TrackedChangeTableKind.Resource,
                    new DbTableName(new DbSchemaName("edfi"), "School"),
                    [],
                    [],
                    [],
                    [],
                    []
                ),
            ],
        };
        var replacement = original with
        {
            MappingSet = original.MappingSet with { Model = replacementModel },
        };

        CanonicalWriteCapability result = await cache.GetOrValidateAsync(replacement, target, () =>
            Task.FromResult(
                new CanonicalWriteCapability(false, CanonicalWriteUnavailableReason.MissingInventory)
            )
        );

        result.IsAvailable.Should().BeFalse();
        result.Reason.Should().Be(CanonicalWriteUnavailableReason.MissingInventory);
    }

    [Test]
    public async Task It_remembers_a_validation_failure_for_a_cooldown_and_then_retries()
    {
        var time = new IndependentTimeProvider();
        var cache = new MssqlCanonicalWriteCapabilityCache(time);
        CanonicalWriteContext context = CreateContext("schema-transient");
        EffectiveDataStoreTarget target = EffectiveDataStoreTarget.Primary("Server=localhost;Database=dms");
        int calls = 0;

        Func<Task<CanonicalWriteCapability>> validate = () =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                throw new InvalidOperationException("transient metadata read failure");
            }

            return Task.FromResult(new CanonicalWriteCapability(true, null));
        };

        Func<Task> attempt = async () => await cache.GetOrValidateAsync(context, target, validate);
        await attempt.Should().ThrowAsync<InvalidOperationException>();

        time.UtcNow += TimeSpan.FromDays(1);
        await attempt.Should().ThrowAsync<InvalidOperationException>();
        calls.Should().Be(1, "a forward UTC adjustment must not expire the elapsed cooldown");

        time.Advance(MssqlCanonicalWriteCapabilityCache.FailureCooldown - TimeSpan.FromSeconds(1));
        await attempt.Should().ThrowAsync<InvalidOperationException>();
        calls.Should().Be(1, "writes inside the cooldown must not re-run the capability query");

        time.UtcNow -= TimeSpan.FromDays(2);
        time.Advance(TimeSpan.FromSeconds(1));
        (await cache.GetOrValidateAsync(context, target, validate)).IsAvailable.Should().BeTrue();
        calls.Should().Be(2);
    }

    [Test]
    public async Task It_does_not_remember_caller_cancellation_as_a_validation_failure()
    {
        var cache = new MssqlCanonicalWriteCapabilityCache(new FakeTimeProvider());
        CanonicalWriteContext context = CreateContext("schema-cancelled");
        EffectiveDataStoreTarget target = EffectiveDataStoreTarget.Primary("Server=localhost;Database=dms");

        Func<Task> cancelled = async () =>
            await cache.GetOrValidateAsync(context, target, () => throw new OperationCanceledException());
        await cancelled.Should().ThrowAsync<OperationCanceledException>();

        (
            await cache.GetOrValidateAsync(context, target, () =>
                Task.FromResult(new CanonicalWriteCapability(true, null))
            )
        )
            .IsAvailable.Should()
            .BeTrue();
    }

    [Test]
    public async Task It_bounds_retired_targets_while_retaining_recently_used_verdicts()
    {
        var cache = new MssqlCanonicalWriteCapabilityCache();
        CanonicalWriteContext context = CreateContext("schema");
        EffectiveDataStoreTarget retired = EffectiveDataStoreTarget.Primary(
            "Server=localhost;Database=retired;Password=old"
        );
        EffectiveDataStoreTarget active = EffectiveDataStoreTarget.Primary(
            "Server=localhost;Database=active"
        );
        Task<CanonicalWriteCapability> Available() =>
            Task.FromResult(new CanonicalWriteCapability(true, null));
        await cache.GetOrValidateAsync(context, retired, Available);
        await cache.GetOrValidateAsync(context, active, Available);

        // Model removed targets and credential rotations. A bounded cache must release cold entries
        // without requiring a later request to the removed target.
        for (int i = 0; i < MssqlCanonicalWriteCapabilityCache.MaximumEntries; i++)
        {
            await cache.GetOrValidateAsync(
                context,
                EffectiveDataStoreTarget.Primary($"Server=localhost;Database=rotating;Password=p{i}"),
                Available
            );
            await cache.GetOrValidateAsync(context, active, () =>
                throw new AssertionException("An active target should remain cached.")
            );
        }

        int revalidations = 0;
        await cache.GetOrValidateAsync(context, retired, () =>
        {
            revalidations++;
            return Available();
        });
        revalidations.Should().Be(1, "the removed target's cold verdict must have been evicted");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task It_does_not_let_an_older_validation_retire_the_replacement_inventory(bool failOriginal)
    {
        var cache = new MssqlCanonicalWriteCapabilityCache();
        EffectiveDataStoreTarget target = EffectiveDataStoreTarget.Primary("Server=localhost;Database=dms");
        CanonicalWriteContext original = CreateContext("old");
        CanonicalWriteContext replacement = CreateContext("new");
        var releaseOriginal = new TaskCompletionSource<CanonicalWriteCapability>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        Task<CanonicalWriteCapability> pending = cache.GetOrValidateAsync(original, target, () =>
            releaseOriginal.Task
        );
        await cache.GetOrValidateAsync(replacement, target, () =>
            Task.FromResult(new CanonicalWriteCapability(true, null))
        );

        if (failOriginal)
        {
            releaseOriginal.SetException(new InvalidOperationException("old inventory validation failed"));
            Func<Task> finishOriginal = async () => await pending;
            await finishOriginal.Should().ThrowAsync<InvalidOperationException>();
        }
        else
        {
            releaseOriginal.SetResult(new CanonicalWriteCapability(true, null));
            await pending;
        }

        (
            await cache.GetOrValidateAsync(replacement, target, () =>
                throw new AssertionException("A completed older validation must not evict the replacement.")
            )
        )
            .IsAvailable.Should()
            .BeTrue();
    }

    [Test]
    public async Task It_identifies_invisible_trigger_definitions_as_unavailable_metadata()
    {
        var inventory = new DataTable();
        inventory.Columns.Add("Schema", typeof(string));
        inventory.Columns.Add("Table", typeof(string));
        inventory.Columns.Add("Trigger", typeof(string));
        inventory.Columns.Add("Disabled", typeof(bool));
        inventory.Columns.Add("Definition", typeof(string));
        inventory.Columns.Add("EventCount", typeof(int));
        inventory.Rows.Add("dms", "Descriptor", "TR_Descriptor_Stamp_Document", false, DBNull.Value, 3);
        var connection = new RecordingDbConnection(new RecordingDbCommand(inventory.CreateDataReader()));

        CanonicalWriteCapability capability = await MssqlCanonicalWriteCapabilityValidator.ValidateAsync(
            connection,
            CreateContext("schema").MappingSet.Model,
            CancellationToken.None
        );

        capability.IsAvailable.Should().BeFalse();
        capability.Reason.Should().Be(CanonicalWriteUnavailableReason.MetadataUnavailable);
    }

    private sealed class IndependentTimeProvider : TimeProvider
    {
        private long _timestamp;

        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => UtcNow;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _timestamp;

        public void Advance(TimeSpan elapsed) => _timestamp += elapsed.Ticks;
    }

    private static CanonicalWriteContext CreateContext(string schemaHash)
    {
        var model = new DerivedRelationalModelSet(null!, SqlDialect.Mssql, [], [], [], [], [], []);
        var mappingSet = new MappingSet(
            new MappingSetKey(schemaHash, SqlDialect.Mssql, "v1"),
            model,
            new Dictionary<QualifiedResourceName, ResourceWritePlan>(),
            new Dictionary<QualifiedResourceName, ResourceReadPlan>(),
            new Dictionary<QualifiedResourceName, short>(),
            new Dictionary<short, ResourceKeyEntry>(),
            new Dictionary<QualifiedResourceName, IReadOnlyList<ResolvedSecurableElementPath>>()
        );
        return new CanonicalWriteContext(default, CanonicalWriteOperation.Post, mappingSet, null);
    }
}
