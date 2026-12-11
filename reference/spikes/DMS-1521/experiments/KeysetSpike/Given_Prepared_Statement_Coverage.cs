// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Reflection;
using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Backend.RelationalModel.Build;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Core.External.Model;
using FluentAssertions;
using Npgsql;

namespace KeysetSpike;

/// <summary>
/// Real PostgreSQL hydration batches for the compiled DS 5.2 <c>StudentSchoolAssociation</c> read
/// plan, built the way standalone production hydration builds them (with both document-version
/// fences), and the bindings production attaches to them.
/// </summary>
internal static class CoverageSamples
{
    public const int Pid = 4242;

    /// <summary>The executions of a scored replay window.</summary>
    public const int WindowExecutions = 20;

    /// <summary>A scored window whose every execution ran on the inspecting backend.</summary>
    public static IReadOnlyList<int> ReplayPids => [.. Enumerable.Repeat(Pid, WindowExecutions)];

    /// <summary>The table the descriptor projections read.</summary>
    public const string DescriptorTable = "\"dms\".\"Descriptor\"";

    private const string Ds52FixtureDirectory = "src/dms/backend/Fixtures/authoritative/ds-5.2";

    private static readonly Lazy<ResourceReadPlan> _plan = new(CompilePlan);

    private static readonly HydrationExecutionOptions _options = new(
        IncludeDescriptorProjection: true,
        IncludeDocumentReferenceLookup: true,
        UseSingleDocumentFastPath: false
    );

    public static ResourceReadPlan Plan => _plan.Value;

    public static HydrationExecutionOptions Options => _options;

    /// <summary>A traditional query page over the plan's root table, ordered by document id.</summary>
    public static PageKeysetSpec.Query QueryKeyset() =>
        new(
            new PageDocumentIdSqlCompiler(SqlDialect.Pgsql).Compile(
                new PageDocumentIdQuerySpec(
                    RootTable: _plan.Value.Model.Root.Table,
                    Predicates: [],
                    UnifiedAliasMappingsByColumn: new Dictionary<DbColumnName, ColumnStorage.UnifiedAlias>(),
                    Mode: new PageCandidateMode.Traditional(
                        IncludeTotalCountSql: false,
                        OrderingMode: PageOrderingMode.DocumentId
                    )
                )
            ),
            new Dictionary<string, object?>
            {
                [PageCandidateParameterNames.Offset] = 50L,
                [PageCandidateParameterNames.Limit] = 25L,
            },
            PageOrderingMode.DocumentId
        );

    public static PageKeysetSpec.SelectedPage SelectedPageKeyset() => new([30L, 10L, 20L]);

    /// <summary>The resource query batch (P1) and its binding.</summary>
    public static (string Batch, IReadOnlyList<SpikeParameterSpec> Parameters) ResourceQuery() =>
        For(QueryKeyset());

    /// <summary>The selected-page batch (P3) and its binding.</summary>
    public static (string Batch, IReadOnlyList<SpikeParameterSpec> Parameters) SelectedPage() =>
        For(SelectedPageKeyset());

    /// <summary>A batch and the binding production attaches to it, for any keyset.</summary>
    public static (string Batch, IReadOnlyList<SpikeParameterSpec> Parameters) For(PageKeysetSpec keyset) =>
        (BuildConsistent(keyset), Bind(keyset));

    /// <summary>
    /// The prepared-statement inventory a correct window would show: one entry per distinct
    /// (converted text, types), readers with generic plans, everything else custom-only.
    /// </summary>
    public static List<PreparedEntry> Inventory(string batch, IReadOnlyList<SpikeParameterSpec> parameters)
    {
        List<PreparedEntry> entries = [];
        foreach (SpikePgsqlStatement statement in SpikePgsqlPlanCapture.Split(batch))
        {
            PreparedText converted = PreparedStatementCoverage.Convert(statement.Sql);
            List<string> types =
            [
                .. converted.ParameterNames.Select(name =>
                    name == PreparedStatementCoverage.KeysetParameterName
                        ? PreparedStatementCoverage.KeysetTypeName
                        : ServerType(parameters.Single(parameter => parameter.BareName == name))
                ),
            ];
            if (
                entries.Any(entry =>
                    entry.Statement == converted.Text && entry.ParameterTypes.SequenceEqual(types)
                )
            )
            {
                continue;
            }

            bool reader = IsReader(statement.Sql);
            entries.Add(new PreparedEntry(converted.Text, types, reader ? 5 : 0, reader ? 2 : 7, Pid));
        }

        return entries;
    }

    public static bool IsReader(string sql) =>
        sql.Contains(PreparedStatementCoverage.CarrierMarker, StringComparison.Ordinal);

    public static PreparedEntry Reader(List<PreparedEntry> entries, string containing) =>
        entries.First(entry =>
            IsReader(entry.Statement) && entry.Statement.Contains(containing, StringComparison.Ordinal)
        );

    /// <summary>The type the server reports for a production binding; an untyped one infers bigint here.</summary>
    private static string ServerType(SpikeParameterSpec parameter)
    {
        string expected = ParityCheck.ExpectedType(parameter);
        return expected == PreparedStatementCoverage.InferredType ? "bigint" : expected;
    }

    private static IReadOnlyList<SpikeParameterSpec> Bind(PageKeysetSpec keyset)
    {
        using NpgsqlCommand command = new();
        HydrationBatchBuilder.AddParameters(command, keyset);
        return [.. command.Parameters.Select(SpikeParameterSpec.From)];
    }

    /// <summary>
    /// Production's standalone batch. <c>BuildConsistent</c> is internal to Backend.Plans and this
    /// spike has no InternalsVisibleTo, so it is invoked by its exact signature and fails loudly if
    /// that signature changes.
    /// </summary>
    private static string BuildConsistent(PageKeysetSpec keyset)
    {
        MethodInfo method = typeof(HydrationBatchBuilder).GetMethod(
            "BuildConsistent",
            BindingFlags.NonPublic | BindingFlags.Static,
            [
                typeof(ResourceReadPlan),
                typeof(PageKeysetSpec),
                typeof(SqlDialect),
                typeof(HydrationExecutionOptions),
            ]
        ) ?? throw new InvalidOperationException("HydrationBatchBuilder.BuildConsistent was not found.");
        return (string)method.Invoke(null, [_plan.Value, keyset, SqlDialect.Pgsql, _options])!;
    }

    private static ResourceReadPlan CompilePlan()
    {
        string fixtureDirectory = FixturePathResolver.ResolveRepositoryRelativePath(
            TestContext.CurrentContext.TestDirectory,
            Ds52FixtureDirectory
        );
        // The loader caches its schema set and model building attaches its nodes, so build from a
        // clone, as the DDL pipeline does.
        EffectiveSchemaSet schema = DdlPipelineHelpers.CloneEffectiveSchemaSet(
            EffectiveSchemaFixtureLoader.LoadFromFixtureDirectory(fixtureDirectory)
        );
        DerivedRelationalModelSet modelSet = new DerivedRelationalModelSetBuilder(
            RelationalModelSetPasses.CreateDefault()
        ).Build(schema, SqlDialect.Pgsql, new PgsqlDialectRules());

        return new MappingSetCompiler().Compile(modelSet).ReadPlansByResource[
            new QualifiedResourceName("Ed-Fi", "StudentSchoolAssociation")
        ];
    }
}

[TestFixture]
public class Given_Prepared_Statement_Coverage
{
    private string _batch = null!;
    private IReadOnlyList<SpikeParameterSpec> _parameters = null!;
    private List<PreparedEntry> _inventory = null!;

    [SetUp]
    public void Setup()
    {
        (_batch, _parameters) = CoverageSamples.ResourceQuery();
        _inventory = CoverageSamples.Inventory(_batch, _parameters);
    }

    private PreparedCoverageVerdict Evaluate(IReadOnlyList<PreparedEntry> entries) =>
        PreparedStatementCoverage.Evaluate(
            _batch,
            _parameters,
            entries,
            CoverageSamples.Pid,
            CoverageSamples.ReplayPids,
            CoverageSamples.WindowExecutions
        );

    [Test]
    public void It_counts_the_window_when_the_shared_fences_collapse_to_one_identity()
    {
        IReadOnlyList<SpikePgsqlStatement> readers =
        [
            .. SpikePgsqlPlanCapture
                .Split(_batch)
                .Where(statement => CoverageSamples.IsReader(statement.Sql)),
        ];
        List<IGrouping<string, SpikePgsqlStatement>> shared =
        [
            .. readers
                .GroupBy(statement => PreparedStatementCoverage.Convert(statement.Sql).Text)
                .Where(group => group.Count() > 1),
        ];

        shared.Should().ContainSingle("the leading and trailing version fences share one text");
        shared[0].Select(statement => statement.Number).Should().HaveCount(2);
        shared[0].First().Sql.Should().Be(shared[0].Last().Sql);

        PreparedCoverageVerdict verdict = Evaluate(_inventory);

        verdict.Reasons.Should().BeEmpty();
        verdict.Counts.Should().BeTrue();
        verdict.ExpectedReaders.Should().HaveCount(readers.Count - 1);
        verdict
            .ExpectedReaders.Select(reader => reader.Statement)
            .Should()
            .NotContain(shared[0].Last().Number, "the trailing fence deduplicates onto the leading one");
    }

    [Test]
    public void It_counts_the_selected_page_window_built_from_its_own_inventory()
    {
        (string batch, IReadOnlyList<SpikeParameterSpec> parameters) = CoverageSamples.SelectedPage();

        PreparedCoverageVerdict verdict = PreparedStatementCoverage.Evaluate(
            batch,
            parameters,
            CoverageSamples.Inventory(batch, parameters),
            CoverageSamples.Pid,
            CoverageSamples.ReplayPids,
            CoverageSamples.WindowExecutions
        );

        verdict.Reasons.Should().BeEmpty();
        verdict.ExpectedReaders.Should().NotBeEmpty();
        verdict
            .ExpectedReaders.Should()
            .HaveCount(
                SpikePgsqlPlanCapture.Split(batch).Count(statement => CoverageSamples.IsReader(statement.Sql))
                    - 1,
                "the selected-page batch also carries two identical version fences"
            );
        batch.Should().NotContain("set_config('dms.page_keyset'");
    }

    [Test]
    public void It_fails_a_missing_descriptor_projection_and_names_it()
    {
        PreparedEntry descriptor = CoverageSamples.Reader(_inventory, CoverageSamples.DescriptorTable);
        ExpectedReader expected = Evaluate(_inventory)
            .ExpectedReaders.Single(reader => reader.Text == descriptor.Statement);

        PreparedCoverageVerdict verdict = Evaluate([.. _inventory.Where(entry => entry != descriptor)]);

        verdict.Counts.Should().BeFalse();
        verdict
            .Reasons.Should()
            .ContainSingle()
            .Which.Should()
            .StartWith(
                $"Missing reader (statement {expected.Statement}, {KeysetSpikeRunner.Sha256(descriptor.Statement)[..12]} "
            );
    }

    [Test]
    public void It_fails_a_substituted_reader_even_when_the_counts_are_equal()
    {
        PreparedEntry removed = CoverageSamples.Reader(_inventory, CoverageSamples.DescriptorTable);
        PreparedEntry substitute = new(
            "SELECT k.\"DocumentId\" FROM unnest(COALESCE($1, CAST(string_to_array("
                + PreparedStatementCoverage.CarrierMarker
                + ", ',') AS bigint[]))) AS k(\"DocumentId\")",
            [PreparedStatementCoverage.KeysetTypeName],
            5,
            2,
            CoverageSamples.Pid
        );
        List<PreparedEntry> substituted =
        [
            .. _inventory.Select(entry => entry == removed ? substitute : entry),
        ];

        substituted.Should().HaveCount(_inventory.Count);
        substituted
            .Count(entry => CoverageSamples.IsReader(entry.Statement))
            .Should()
            .Be(_inventory.Count(entry => CoverageSamples.IsReader(entry.Statement)));

        PreparedCoverageVerdict verdict = Evaluate(substituted);
        string substituteHash = KeysetSpikeRunner.Sha256(substitute.Statement).Substring(0, 12);

        verdict.Counts.Should().BeFalse();
        verdict.Reasons.Should().HaveCount(2);
        verdict.Reasons.Should().ContainSingle(reason => reason.StartsWith("Missing reader (statement "));
        verdict
            .Reasons.Should()
            .ContainSingle(reason =>
                reason.StartsWith("Unexpected keyset reader prepared under (bigint[]): ")
                && reason.Contains(substituteHash)
            );
    }

    [Test]
    public void It_fails_a_reader_without_a_generic_plan()
    {
        PreparedEntry fence = CoverageSamples.Reader(_inventory, "\"ContentVersion\"");
        PreparedCoverageVerdict verdict = Evaluate([
            .. _inventory.Select(entry =>
                entry == fence ? entry with { GenericPlans = 0, CustomPlans = 7 } : entry
            ),
        ]);

        verdict.Counts.Should().BeFalse();
        verdict
            .Reasons.Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("No generic plan for reader (statement ");
    }

    [Test]
    public void It_fails_a_reader_prepared_under_two_parameter_type_lists()
    {
        PreparedEntry reader = CoverageSamples.Reader(_inventory, CoverageSamples.DescriptorTable);
        PreparedCoverageVerdict verdict = Evaluate([
            .. _inventory,
            reader with
            {
                ParameterTypes = ["text[]"],
            },
        ]);

        verdict.Counts.Should().BeFalse();
        verdict
            .Reasons.Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("Prepared-statement split for reader (statement ")
            .And.EndWith("prepared under 2 parameter-type lists (bigint[]) and (text[]).");
    }

    /// <summary>
    /// A batch that opens with a newline, followed by a version fence that a matching fence repeats
    /// later in the batch. Npgsql 8.0.4 keeps the first statement's leading whitespace and skips the
    /// whitespace after each <c>;</c>, so it prepares the leading fence as a newline plus the trailing
    /// fence's text: two prepared identities, each its own expected reader.
    /// </summary>
    private static (
        string Batch,
        IReadOnlyList<SpikeParameterSpec> Parameters,
        PreparedEntry LeadingFence,
        List<PreparedEntry> Inventory
    ) NewlineLedFencedBatch()
    {
        (string batch, IReadOnlyList<SpikeParameterSpec> parameters) = CoverageSamples.SelectedPage();
        batch.Should().StartWith(FencePrefix, "the selected-page batch opens with its leading fence");

        // Every reader of the unled batch, the trailing fence among them, prepared as Npgsql sends it.
        List<PreparedEntry> inventory = CoverageSamples.Inventory(batch, parameters);
        PreparedEntry trailingFence = inventory.Single(entry =>
            entry.Statement.StartsWith(FencePrefix, StringComparison.Ordinal)
        );
        PreparedEntry leadingFence = trailingFence with { Statement = "\n" + trailingFence.Statement };

        return ("\n" + batch, parameters, leadingFence, inventory);
    }

    private const string FencePrefix =
        "SELECT d.\"DocumentId\", d.\"ContentVersion\" FROM \"dms\".\"Document\" d INNER JOIN ";

    [Test]
    public void It_reports_the_newline_led_fence_missing_when_only_the_other_fence_identity_is_prepared()
    {
        (
            string batch,
            IReadOnlyList<SpikeParameterSpec> parameters,
            PreparedEntry leadingFence,
            List<PreparedEntry> inventory
        ) = NewlineLedFencedBatch();

        PreparedCoverageVerdict verdict = PreparedStatementCoverage.Evaluate(
            batch,
            parameters,
            inventory,
            CoverageSamples.Pid,
            CoverageSamples.ReplayPids,
            CoverageSamples.WindowExecutions
        );

        verdict.Counts.Should().BeFalse();
        verdict
            .Reasons.Should()
            .ContainSingle()
            .Which.Should()
            .StartWith(
                $"Missing reader (statement 1, {KeysetSpikeRunner.Sha256(leadingFence.Statement)[..12]} "
            );
    }

    [Test]
    public void It_counts_the_newline_led_window_when_both_fence_identities_have_generic_plans()
    {
        (
            string batch,
            IReadOnlyList<SpikeParameterSpec> parameters,
            PreparedEntry leadingFence,
            List<PreparedEntry> inventory
        ) = NewlineLedFencedBatch();
        List<PreparedEntry> entries = [leadingFence, .. inventory];
        List<PreparedEntry> fences =
        [
            .. entries.Where(entry =>
                entry.Statement.TrimStart().StartsWith(FencePrefix, StringComparison.Ordinal)
            ),
        ];

        fences.Should().HaveCount(2);
        fences.Should().OnlyContain(entry => entry.GenericPlans > 0);
        fences
            .Should()
            .OnlyContain(entry =>
                entry.ParameterTypes.SequenceEqual(new[] { PreparedStatementCoverage.KeysetTypeName })
            );

        PreparedCoverageVerdict verdict = PreparedStatementCoverage.Evaluate(
            batch,
            parameters,
            entries,
            CoverageSamples.Pid,
            CoverageSamples.ReplayPids,
            CoverageSamples.WindowExecutions
        );

        verdict.Reasons.Should().BeEmpty();
        verdict.Counts.Should().BeTrue();
        verdict
            .ExpectedReaders.Should()
            .HaveCount(
                SpikePgsqlPlanCapture
                    .Split(batch)
                    .Count(statement => CoverageSamples.IsReader(statement.Sql)),
                "the two fences are distinct prepared identities, so no reader collapses"
            );
        verdict.ExpectedReaders[0].Text.Should().Be(leadingFence.Statement);
    }

    [Test]
    public void It_rejects_a_reader_prepared_twice_under_one_raw_identity()
    {
        PreparedEntry reader = CoverageSamples.Reader(_inventory, CoverageSamples.DescriptorTable);

        PreparedCoverageVerdict verdict = Evaluate([.. _inventory, reader]);

        verdict.Counts.Should().BeFalse();
        verdict
            .Reasons.Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("Prepared-statement split for reader (statement ")
            .And.EndWith(
                "2 entries share its raw text and parameter types (bigint[]); their plan counts are not combined."
            );
    }

    [Test]
    public void It_fails_a_reader_whose_keyset_position_is_not_bigint_array()
    {
        PreparedEntry reader = CoverageSamples.Reader(_inventory, CoverageSamples.DescriptorTable);
        PreparedCoverageVerdict verdict = Evaluate([
            .. _inventory.Select(entry =>
                entry == reader ? entry with { ParameterTypes = ["integer[]"] } : entry
            ),
        ]);

        verdict.Counts.Should().BeFalse();
        verdict
            .Reasons.Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("Type mismatch for reader (statement ")
            .And.EndWith("expected (bigint[]), prepared (integer[]).");
    }

    [Test]
    public void It_requires_bigint_array_for_the_keyset_even_when_the_recorded_binding_is_untyped()
    {
        IReadOnlyList<SpikeParameterSpec> untypedKeyset =
        [
            .. _parameters.Select(parameter =>
                parameter.BareName == PreparedStatementCoverage.KeysetParameterName
                    ? parameter with
                    {
                        ProviderTypeCode = (int)NpgsqlTypes.NpgsqlDbType.Unknown,
                    }
                    : parameter
            ),
        ];
        untypedKeyset
            .Select(ParityCheck.ExpectedType)
            .Should()
            .Contain(PreparedStatementCoverage.InferredType, "an untyped binding would accept any type");
        PreparedEntry reader = CoverageSamples.Reader(_inventory, CoverageSamples.DescriptorTable);

        PreparedCoverageVerdict verdict = PreparedStatementCoverage.Evaluate(
            _batch,
            untypedKeyset,
            [
                .. _inventory.Select(entry =>
                    entry == reader ? entry with { ParameterTypes = ["integer[]"] } : entry
                ),
            ],
            CoverageSamples.Pid,
            CoverageSamples.ReplayPids,
            CoverageSamples.WindowExecutions
        );

        verdict.Counts.Should().BeFalse();
        verdict
            .Reasons.Should()
            .ContainSingle()
            .Which.Should()
            .EndWith("expected (bigint[]), prepared (integer[]).");
    }

    [Test]
    public void It_ignores_unrelated_entries()
    {
        PreparedEntry selecting = _inventory.Single(entry =>
            entry.Statement.Contains("set_config('dms.page_keyset', ")
        );
        selecting.GenericPlans.Should().Be(0, "the selecting statement is custom-only");

        PreparedCoverageVerdict verdict = Evaluate([
            .. _inventory,
            new PreparedEntry("SELECT 1", [], 0, 3, CoverageSamples.Pid),
        ]);
        PreparedCoverageVerdict withoutSelecting = Evaluate([
            .. _inventory.Where(entry => entry != selecting),
        ]);

        verdict.Counts.Should().BeTrue();
        withoutSelecting.Counts.Should().BeTrue();
        verdict.ObservedEntries.Should().Be(_inventory.Count + 1);
    }

    [Test]
    public void It_fails_entries_from_two_backends_as_ambiguous()
    {
        PreparedEntry other = _inventory[^1];
        PreparedCoverageVerdict verdict = Evaluate([
            .. _inventory.Select(entry => entry == other ? entry with { BackendPid = 5151 } : entry),
        ]);

        verdict.Counts.Should().BeFalse();
        verdict
            .Reasons.Should()
            .ContainSingle()
            .Which.Should()
            .Be(
                $"Ambiguous: the entries come from backends {CoverageSamples.Pid}, 5151, not one connection."
            );
    }

    [Test]
    public void It_fails_entries_from_a_backend_other_than_the_inspecting_one()
    {
        PreparedCoverageVerdict verdict = PreparedStatementCoverage.Evaluate(
            _batch,
            _parameters,
            _inventory,
            99,
            [.. Enumerable.Repeat(99, CoverageSamples.WindowExecutions)],
            CoverageSamples.WindowExecutions
        );

        verdict.Counts.Should().BeFalse();
        verdict
            .Reasons.Should()
            .ContainSingle()
            .Which.Should()
            .Be($"The entries come from backend {CoverageSamples.Pid}, not the inspecting backend 99.");
    }

    /// <summary>
    /// The final inventory alone qualifies, but an earlier execution of the window ran on another backend,
    /// whose prepared statements the inspection never reads. The window counts only when every replay ran
    /// on the inspecting backend.
    /// </summary>
    [Test]
    public void It_fails_a_qualifying_inventory_when_an_earlier_replay_ran_on_another_backend()
    {
        List<int> replayPids = [.. CoverageSamples.ReplayPids];
        replayPids[3] = 5151;

        PreparedCoverageVerdict verdict = PreparedStatementCoverage.Evaluate(
            _batch,
            _parameters,
            _inventory,
            CoverageSamples.Pid,
            replayPids,
            CoverageSamples.WindowExecutions
        );
        PreparedCoverageVerdict matching = Evaluate(_inventory);

        verdict.Counts.Should().BeFalse();
        verdict
            .Reasons.Should()
            .ContainSingle()
            .Which.Should()
            .Be($"Replay execution 4 ran on backend 5151, not the inspecting backend {CoverageSamples.Pid}.");
        verdict.ReplayBackendPids.Should().Equal(replayPids);
        matching.Reasons.Should().BeEmpty();
        matching.Counts.Should().BeTrue();
    }

    [Test]
    public void It_fails_a_window_without_one_replay_backend_observation_per_execution()
    {
        PreparedCoverageVerdict verdict = PreparedStatementCoverage.Evaluate(
            _batch,
            _parameters,
            _inventory,
            CoverageSamples.Pid,
            [.. CoverageSamples.ReplayPids.Skip(1)],
            CoverageSamples.WindowExecutions
        );

        verdict.Counts.Should().BeFalse();
        verdict
            .Reasons.Should()
            .ContainSingle()
            .Which.Should()
            .Be(
                $"Expected one replay backend observation per execution ({CoverageSamples.WindowExecutions}); "
                    + $"recorded {CoverageSamples.WindowExecutions - 1}."
            );
    }

    [Test]
    public void It_fails_an_empty_inventory()
    {
        PreparedCoverageVerdict verdict = Evaluate([]);

        verdict.Counts.Should().BeFalse();
        verdict.Reasons.Should().HaveCount(verdict.ExpectedReaders.Count);
        verdict.Reasons.Should().OnlyContain(reason => reason.StartsWith("Missing reader "));
    }

    [Test]
    public void It_fails_a_batch_without_keyset_readers()
    {
        PreparedCoverageVerdict verdict = PreparedStatementCoverage.Evaluate(
            "SELECT 1;",
            [],
            [new PreparedEntry("SELECT 1", [], 1, 0, CoverageSamples.Pid)],
            CoverageSamples.Pid,
            CoverageSamples.ReplayPids,
            CoverageSamples.WindowExecutions
        );

        verdict.Counts.Should().BeFalse();
        verdict.Reasons.Should().ContainSingle().Which.Should().Contain("no keyset readers");
    }

    [Test]
    public void It_fails_a_reader_reference_the_binding_does_not_carry()
    {
        string batch =
            "SELECT x FROM t WHERE y = @unbound AND z = " + PreparedStatementCoverage.CarrierMarker + ";";
        PreparedCoverageVerdict verdict = PreparedStatementCoverage.Evaluate(
            batch,
            [],
            [
                new PreparedEntry(
                    PreparedStatementCoverage.Convert(batch).Text,
                    ["bigint"],
                    5,
                    0,
                    CoverageSamples.Pid
                ),
            ],
            CoverageSamples.Pid,
            CoverageSamples.ReplayPids,
            CoverageSamples.WindowExecutions
        );

        verdict.Counts.Should().BeFalse();
        verdict
            .Reasons.Should()
            .Contain("Reader statement 1 references @unbound, which the window's binding does not carry.");
    }

    [Test]
    public void It_writes_the_verdict_with_its_reasons_and_expected_readers()
    {
        PreparedCoverageVerdict verdict = Evaluate(_inventory);

        System.Text.Json.Nodes.JsonObject json = verdict.ToJson();

        json["counts"]!.GetValue<bool>().Should().BeTrue();
        json["reasons"]!.AsArray().Should().BeEmpty();
        json["inspectingBackendPid"]!.GetValue<int>().Should().Be(CoverageSamples.Pid);
        json["executions"]!.GetValue<int>().Should().Be(CoverageSamples.WindowExecutions);
        json["replayBackendPids"]!
            .AsArray()
            .Select(pid => pid!.GetValue<int>())
            .Should()
            .Equal(CoverageSamples.ReplayPids);
        json["expectedReaders"]!.AsArray().Should().HaveCount(verdict.ExpectedReaders.Count);
        json["expectedReaders"]![0]!["parameterTypes"]!
            .AsArray()
            .Select(type => type!.GetValue<string>())
            .Should()
            .Equal(PreparedStatementCoverage.KeysetTypeName);
    }
}

[TestFixture]
public class Given_Prepared_Statement_Coverage_Converter
{
    [Test]
    public void It_numbers_placeholders_by_first_occurrence_and_reuses_a_repeated_name()
    {
        PreparedText converted = PreparedStatementCoverage.Convert(
            "SELECT @b, @a, @b, @A FROM t WHERE c = @c"
        );

        converted.Text.Should().Be("SELECT $1, $2, $1, $2 FROM t WHERE c = $3");
        converted.ParameterNames.Should().Equal("b", "a", "c");
    }

    [Test]
    public void It_numbers_each_statement_from_one()
    {
        PreparedStatementCoverage.Convert("SELECT @a, @b").Text.Should().Be("SELECT $1, $2");
        PreparedStatementCoverage.Convert("SELECT @b, @a").Text.Should().Be("SELECT $1, $2");
    }

    [Test]
    public void It_leaves_literals_and_quoted_identifiers_untouched()
    {
        const string sql =
            "SELECT \"@q\", 'it''s @x', '', ',', string_to_array(current_setting('dms.page_keyset', true), ',') "
            + "FROM t WHERE c = @z";

        PreparedText converted = PreparedStatementCoverage.Convert(sql);

        converted.Text.Should().Be(sql[..^2] + "$1");
        converted.ParameterNames.Should().Equal("z");
    }

    [Test]
    public void It_maps_the_keyset_and_a_renamed_query_field_to_distinct_placeholders()
    {
        PreparedText converted = PreparedStatementCoverage.Convert(
            "SELECT 1 WHERE a = ANY(@page_document_ids) AND b = @page_document_ids_2 AND c = ANY(@page_document_ids)"
        );

        converted.Text.Should().Be("SELECT 1 WHERE a = ANY($1) AND b = $2 AND c = ANY($1)");
        converted.ParameterNames.Should().Equal("page_document_ids", "page_document_ids_2");
    }

    [Test]
    public void It_keeps_the_whitespace_around_the_statement()
    {
        PreparedStatementCoverage.Convert("\r\n  SELECT @a \n\t").Text.Should().Be("\r\n  SELECT $1 \n\t");
        PreparedStatementCoverage.Convert("SELECT ';'").Text.Should().Be("SELECT ';'");
    }

    [Test]
    public void It_splits_statements_as_npgsql_sends_them()
    {
        // Npgsql 8.0.4 keeps the first statement's leading whitespace and the whitespace before each
        // ";", drops the ";", and skips the whitespace directly after it.
        IReadOnlyList<SpikePgsqlStatement> statements = SpikePgsqlPlanCapture.Split(
            "\nSELECT @a ;\n\t SELECT ';' ;  \nSELECT @b\n"
        );

        statements
            .Select(statement => statement.Sql)
            .Should()
            .Equal("\nSELECT @a ", "SELECT ';' ", "SELECT @b\n");
    }

    [Test]
    public void It_converts_a_real_reader_reusing_one_placeholder_for_both_keyset_references()
    {
        (string batch, _) = CoverageSamples.ResourceQuery();
        SpikePgsqlStatement reader = SpikePgsqlPlanCapture
            .Split(batch)
            .First(statement => CoverageSamples.IsReader(statement.Sql));

        PreparedText converted = PreparedStatementCoverage.Convert(reader.Sql);

        reader.Sql.Split("@page_document_ids").Should().HaveCount(3, "the relation reads the keyset twice");
        converted.ParameterNames.Should().Equal(PreparedStatementCoverage.KeysetParameterName);
        converted.Text.Should().NotContain("@");
        converted.Text.Should().NotContain("$2");
        converted
            .Text.Should()
            .Contain(
                "COALESCE(CAST($1 AS bigint[]), CAST(string_to_array("
                    + PreparedStatementCoverage.CarrierMarker
                    + ", ',') AS bigint[]))"
            );
        converted.Text.Should().Be(reader.Sql.Replace("@page_document_ids", "$1", StringComparison.Ordinal));
    }
}
