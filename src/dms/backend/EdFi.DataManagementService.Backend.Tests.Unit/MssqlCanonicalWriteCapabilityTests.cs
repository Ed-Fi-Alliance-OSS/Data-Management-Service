// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Mssql;
using EdFi.DataManagementService.Core.External.Backend;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

[TestFixture]
public class Given_Mssql_CanonicalWriteCapability
{
    [Test]
    public void It_accepts_only_complete_executable_stamp_history_and_message_sites()
    {
        string definition = """
            UPDATE d SET d.ContentVersion = NEXT VALUE FOR dms.ChangeVersion;
            SET @dmsCanonicalStampRows += ROWCOUNT_BIG();
            INSERT INTO tracked_changes_edfi.School SELECT 1;
            SET @dmsCanonicalHistoryRows += ROWCOUNT_BIG();
            IF (EXISTS (SELECT 1 FROM @stamped) OR (EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted)))
            BEGIN
                DECLARE @dmsCanonicalToken nvarchar(32) = TRY_CONVERT(nvarchar(32), SESSION_CONTEXT(N'edfi.dms.canonical_write'));
                IF @dmsCanonicalToken IS NOT NULL AND LEN(@dmsCanonicalToken) = 32 AND @dmsCanonicalToken NOT LIKE '%[^0-9a-f]%'
                    RAISERROR(N'DMS1017|1|%s|%I64d|%I64d', 10, 1, @dmsCanonicalToken, @dmsCanonicalStampRows, @dmsCanonicalHistoryRows);
            END;
            """;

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
            /* IF EXISTS (SELECT 1 FROM @stamped) OR (EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted)) */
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
        var cache = new MssqlCanonicalWriteCapabilityCache(
            NullLogger<MssqlCanonicalWriteCapabilityCache>.Instance
        );
        CanonicalWriteContext context = CreateContext("schema-v1");
        EffectiveDataStoreTarget target = EffectiveDataStoreTarget.Primary("Server=localhost;Database=dms");
        int calls = 0;
        var releaseValidation = new TaskCompletionSource<CanonicalWriteCapability>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        Task<CanonicalWriteCapability>[] firstWave = Enumerable
            .Range(0, 8)
            .Select(_ =>
                cache.GetOrValidateAsync(
                    context,
                    target,
                    () =>
                    {
                        Interlocked.Increment(ref calls);
                        return releaseValidation.Task;
                    }
                )
            )
            .ToArray();
        releaseValidation.SetResult(new CanonicalWriteCapability(true, null));

        CanonicalWriteCapability[] results = await Task.WhenAll(firstWave);
        calls.Should().Be(1);
        results.Should().OnlyContain(result => result.IsAvailable);

        CanonicalWriteCapability retained = await cache.GetOrValidateAsync(
            context,
            target,
            () => throw new AssertionException("A stable capability verdict should be retained.")
        );
        retained.IsAvailable.Should().BeTrue();

        int distinctCalls = 0;
        await cache.GetOrValidateAsync(
            CreateContext("schema-v2"),
            target,
            () =>
            {
                distinctCalls++;
                return Task.FromResult(new CanonicalWriteCapability(true, null));
            }
        );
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

    [Test]
    public async Task It_revalidates_a_replaced_model_inventory_with_the_same_mapping_set_key()
    {
        var cache = new MssqlCanonicalWriteCapabilityCache(
            NullLogger<MssqlCanonicalWriteCapabilityCache>.Instance
        );
        CanonicalWriteContext original = CreateContext("same-schema");
        EffectiveDataStoreTarget target = EffectiveDataStoreTarget.Primary("Server=localhost;Database=dms");
        await cache.GetOrValidateAsync(
            original,
            target,
            () => Task.FromResult(new CanonicalWriteCapability(true, null))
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

        CanonicalWriteCapability result = await cache.GetOrValidateAsync(
            replacement,
            target,
            () =>
                Task.FromResult(
                    new CanonicalWriteCapability(false, CanonicalWriteUnavailableReason.MissingInventory)
                )
        );

        result.IsAvailable.Should().BeFalse();
        result.Reason.Should().Be(CanonicalWriteUnavailableReason.MissingInventory);
    }

    [Test]
    public async Task It_evicts_transient_validation_failures_for_a_later_retry()
    {
        var cache = new MssqlCanonicalWriteCapabilityCache(
            NullLogger<MssqlCanonicalWriteCapabilityCache>.Instance
        );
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

        Func<Task> first = async () => await cache.GetOrValidateAsync(context, target, validate);
        await first.Should().ThrowAsync<InvalidOperationException>();
        (await cache.GetOrValidateAsync(context, target, validate)).IsAvailable.Should().BeTrue();
        calls.Should().Be(2);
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
