// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Text.Json;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.Harness.Results;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;
using EdFi.DataManagementService.Performance.TrackedIndex.Measurement;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Results;

/// <summary>
/// The two variants. The baseline is the generated DDL, the candidate is that and the overlay.
/// </summary>
/// <param name="Fixture">The directory of the schema in the repository.</param>
/// <param name="EffectiveSchemaHash">The hash of that schema.</param>
/// <param name="RelationalMappingVersion">The mapping it was derived with.</param>
/// <param name="DdlSha256">The hash of the whole generated DDL.</param>
/// <param name="MeasuredObjectsSha256">
/// The hash of its measured tables, indexes and views, which the source pins.
/// </param>
/// <param name="SharedIndex">The one secondary index both variants have.</param>
/// <param name="Overlay">The exact statements that make the candidate.</param>
/// <param name="OverlayIndexes">What they create.</param>
internal sealed record PerfTrackedIndexVariants(
    string Fixture,
    string EffectiveSchemaHash,
    string RelationalMappingVersion,
    string DdlSha256,
    string MeasuredObjectsSha256,
    PerfTrackedIndexDefinition SharedIndex,
    IReadOnlyList<string> Overlay,
    IReadOnlyList<PerfTrackedIndexDefinition> OverlayIndexes
);

/// <param name="Window">The window.</param>
/// <param name="MinChangeVersion">Its lower bound, or none.</param>
/// <param name="MaxChangeVersion">Its upper bound, or none.</param>
/// <param name="Rows">The rows of each tracked table in it, before any other predicate.</param>
/// <param name="Selectivity">Those rows as a share of the table.</param>
internal sealed record PerfTrackedWindow(
    PerfChangeVersionWindow Window,
    long? MinChangeVersion,
    long? MaxChangeVersion,
    long Rows,
    double Selectivity
);

/// <param name="Cardinality">Which claim it is.</param>
/// <param name="EducationOrganizationId">The one id it holds. The hierarchy supplies the rest.</param>
/// <param name="ResolvedSubjects">The people it reaches through each view.</param>
internal sealed record PerfTrackedClaim(
    PerfSubjectCardinality Cardinality,
    long EducationOrganizationId,
    IReadOnlyDictionary<string, long> ResolvedSubjects
);

/// <summary>
/// The data both variants hold. The source at the recorded commit generates it from the version and seed.
/// </summary>
/// <param name="Scale">The name of the seed contract.</param>
/// <param name="GeneratorVersion">The version of the generator.</param>
/// <param name="Seed">Its seed.</param>
/// <param name="Districts">Local education agencies.</param>
/// <param name="SchoolsPerDistrict">Schools of each.</param>
/// <param name="FloorFailures">Why the data cannot decide an index, empty when it can.</param>
/// <param name="Windows">The five windows.</param>
/// <param name="Claims">The two claims.</param>
/// <param name="ClaimedNamespacePrefix">The prefix the namespace-based descriptor controls claim.</param>
/// <param name="Resources">The measured resources, each with its authorization strategy.</param>
/// <param name="QualifyingRows">The rows that qualify in each endpoint and control cell.</param>
/// <param name="DeleteOverlap">The deletes whose identity is live again.</param>
/// <param name="DescriptorHistory">The shared descriptor history by what its predicates see.</param>
/// <param name="Tables">What the loaded tracked tables hold, counted in the database.</param>
internal sealed record PerfTrackedIndexData(
    string Scale,
    int GeneratorVersion,
    int Seed,
    int Districts,
    int SchoolsPerDistrict,
    IReadOnlyList<string> FloorFailures,
    IReadOnlyList<PerfTrackedWindow> Windows,
    IReadOnlyList<PerfTrackedClaim> Claims,
    string ClaimedNamespacePrefix,
    IReadOnlyList<PerfTrackedChangeResource> Resources,
    IReadOnlyDictionary<string, long> QualifyingRows,
    IReadOnlyList<PerfDeleteOverlap> DeleteOverlap,
    IReadOnlyList<PerfDescriptorHistoryCount> DescriptorHistory,
    IReadOnlyList<PerfTrackedTableProfile> Tables
);

internal sealed record PerfDescriptorHistoryCount(PerfDescriptorHistoryGroup Group, long Rows);

/// <summary>
/// The physical state both variants must keep.
/// </summary>
/// <param name="BaselineSha256">The hash of every object of the baseline.</param>
/// <param name="CandidateSha256">The hash of every object of the candidate.</param>
/// <param name="Tables">The baseline's objects of the tables that were loaded, with their statistics.</param>
/// <param name="CandidateIndexes">What the candidate has beyond the baseline.</param>
/// <param name="TableSizes">The baseline's tracked tables, from before the overlay.</param>
/// <param name="IndexSizes">The candidate's indexes on them.</param>
internal sealed record PerfTrackedIndexState(
    string BaselineSha256,
    string CandidateSha256,
    IReadOnlyList<PerfPhysicalObject> Tables,
    IReadOnlyList<PerfPhysicalObject> CandidateIndexes,
    IReadOnlyList<PerfRelationSize> TableSizes,
    IReadOnlyList<PerfRelationSize> IndexSizes
)
{
    public static string Sha256Of(IReadOnlyList<PerfPhysicalObject> objects) =>
        PerfTrackedChangeIndexInputs.ComputeSha256([
            .. objects.Select(found => found.ToString()).Order(StringComparer.Ordinal),
        ]);
}

/// <summary>
/// Everything the evidence of one run in one configuration depends on, taken from the live pair before the
/// first measurement. The files of the run name it by its run ID.
/// </summary>
internal sealed record PerfTrackedIndexSetup(
    string Format,
    int Version,
    string RunId,
    DateTimeOffset CapturedAt,
    PerfCodeIdentity Code,
    PerfReadConfiguration Configuration,
    PerfTrackedIndexVariants Variants,
    PerfMeasuredContainer Container,
    PerfEnvironmentIdentity Environment,
    IReadOnlyList<string> Policies,
    PerfTrackedIndexData Data,
    PerfTrackedIndexState State
)
{
    private const string CurrentFormat = "tracked-change-index-setup";
    private const int CurrentVersion = 1;

    /// <summary>
    /// What the settings alone do not show. README.md of the harness has the reasons.
    /// </summary>
    internal static readonly IReadOnlyList<string> CurrentPolicies =
    [
        "Statistics: refreshed once after the load, from every row on SQL Server and by ANALYZE and a full "
            + "VACUUM on PostgreSQL. Nothing refreshes them later.",
        "Copy: the candidate is a page-by-page copy of the loaded baseline, to which the overlay is added.",
        "Page cache: never cleared. The five unmeasured pairs before each attempt warm it.",
        "Plans: each database discards its cached plans before the first warm-up of an attempt. PostgreSQL "
            + "plans every execution for its own values: plan_cache_mode=force_custom_plan, no auto-prepare.",
        "Inserts: each execution has a database of its own, copied from a template of its variant.",
    ];

    public static async Task<PerfTrackedIndexSetup> CaptureAsync(
        string runId,
        PerfCodeIdentity code,
        PerfTrackedChangeIndexPair pair,
        string containerName
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        PerfProvider provider = pair.Configuration.Provider;
        DbConnection baseline = pair.Connection(PerfVariant.Baseline);
        // Both variants must be in it, and a connection string can name only one server.
        PerfMeasuredContainer container = await PerfMeasuredContainer.InspectAsync(containerName, baseline);
        if (
            container
            != await PerfMeasuredContainer.InspectAsync(containerName, pair.Connection(PerfVariant.Candidate))
        )
        {
            throw new PerfObservationException("The container changed while it was inspected.");
        }

        return new PerfTrackedIndexSetup(
            CurrentFormat,
            CurrentVersion,
            runId,
            DateTimeOffset.UtcNow,
            code,
            pair.Configuration,
            VariantsOf(
                provider,
                pair.Baseline.Schema,
                pair.Baseline.DdlSha256
                    ?? throw new PerfObservationException(
                        "The baseline was not provisioned from the generated DDL."
                    )
            ),
            container,
            await CaptureEnvironmentAsync(provider, container, baseline),
            CurrentPolicies,
            DataOf(
                pair.Fixture,
                pair.Contract,
                pair.Expectations,
                await PerfTrackedTableProfile.ReadAsync(baseline, pair.Fixture)
            ),
            StateOf(
                pair,
                await pair.ReadStateAsync(PerfVariant.Baseline),
                await pair.ReadStateAsync(PerfVariant.Candidate)
            )
        );
    }

    /// <summary>
    /// The capture reports what production's data source would do, which is not used here. The connection
    /// string has what is.
    /// </summary>
    public static async Task<PerfEnvironmentIdentity> CaptureEnvironmentAsync(
        PerfProvider provider,
        PerfMeasuredContainer container,
        DbConnection connection
    )
    {
        PerfEnvironmentIdentity environment = await PerfEnvironmentCapture.CaptureAsync(
            connection,
            provider,
            container.ImageTag,
            container.ImageDigest,
            $"volume at {container.DataVolume}, {container.StorageDriver}",
            connection.ConnectionString
        );
        return environment with
        {
            Server = environment.Server with
            {
                Settings =
                [
                    .. environment.Server.Settings.Where(setting =>
                        !setting.Name.StartsWith("npgsql_", StringComparison.Ordinal)
                    ),
                ],
            },
        };
    }

    public string Serialize() => JsonSerializer.Serialize(this, PerfShapeArtifact.IndentedJson);

    /// <summary>
    /// Refuses anything but a complete setup of this format and version.
    /// </summary>
    public static PerfTrackedIndexSetup Parse(string json)
    {
        PerfTrackedIndexSetup? setup;
        try
        {
            setup = JsonSerializer.Deserialize<PerfTrackedIndexSetup>(json, PerfShapeArtifact.IndentedJson);
        }
        catch (JsonException damage)
        {
            throw new PerfObservationException($"The setup cannot be read: {damage.Message}");
        }

        return setup is { Format: CurrentFormat, Version: CurrentVersion }
            ? setup
            : throw new PerfObservationException(
                $"Not a setup of version {CurrentVersion}: '{setup?.Format}' {setup?.Version}."
            );
    }

    internal static PerfTrackedIndexVariants VariantsOf(
        PerfProvider provider,
        EffectiveSchemaSet schema,
        string ddlSha256
    ) =>
        new(
            PerfTrackedChangeIndexInputs.BaselineFixtureDirectory,
            schema.EffectiveSchema.EffectiveSchemaHash,
            schema.EffectiveSchema.RelationalMappingVersion,
            ddlSha256,
            PerfTrackedChangeIndexInputs.BaselineObjectsSha256(provider),
            PerfTrackedIndexDefinition.SharedDescriptor,
            PerfTrackedChangeIndexInputs.ReadPrimaryAssociationOverlay(provider),
            PerfTrackedIndexDefinition.FromOverlay(provider)
        );

    internal static PerfTrackedIndexData DataOf(
        PerfTrackedChangeIndexFixture fixture,
        PerfTrackedChangeIndexSeedContract contract,
        PerfTrackedChangeIndexExpectations expectations,
        IReadOnlyList<PerfTrackedTableProfile> tables
    )
    {
        if (tables.FirstOrDefault(table => table.Rows != contract.RowsPerTrackedTable) is { } other)
        {
            throw new PerfObservationException(
                $"'{other.Table}' holds {other.Rows} rows, not {contract.RowsPerTrackedTable}."
            );
        }

        return new(
            contract.Name,
            PerfTrackedChangeIndexFixture.GeneratorVersion,
            PerfTrackedChangeIndexFixture.Seed,
            PerfTrackedChangeIndexFixture.Districts,
            PerfTrackedChangeIndexFixture.SchoolsPerDistrict,
            expectations.AcceptanceFailures(contract),
            [
                .. Enum.GetValues<PerfChangeVersionWindow>()
                    .Select(window =>
                    {
                        // Each table has every ChangeVersion from 1 to its number of rows once.
                        ChangeVersionRange range = contract.ChangeVersionRange(window);
                        long rows =
                            (range.MaxChangeVersion ?? contract.RowsPerTrackedTable)
                            - (range.MinChangeVersion ?? 1)
                            + 1;
                        return new PerfTrackedWindow(
                            window,
                            range.MinChangeVersion,
                            range.MaxChangeVersion,
                            rows,
                            (double)rows / contract.RowsPerTrackedTable
                        );
                    }),
            ],
            [
                .. Enum.GetValues<PerfSubjectCardinality>()
                    .Select(cardinality => new PerfTrackedClaim(
                        cardinality,
                        PerfTrackedChangeIndexSeedContract.ClaimEducationOrganizationId(cardinality),
                        PerfTrackedChangeIndexScenarios
                            .ViewCells.Where(cell => cell.Cardinality == cardinality)
                            .ToDictionary(
                                cell => cell.View.ToString(),
                                cell => expectations.ResolvedSubjects[cell.Id]
                            )
                    )),
            ],
            PerfTrackedChangeIndexSeedContract.ClaimNamespacePrefix,
            PerfTrackedChangeIndexScenarios.Resources,
            expectations.TotalCounts,
            expectations.DeleteOverlap,
            [
                .. expectations.DescriptorHistory.Select(group => new PerfDescriptorHistoryCount(
                    group.Key,
                    group.Value
                )),
            ],
            tables
        );
    }

    private static PerfTrackedIndexState StateOf(
        PerfTrackedChangeIndexPair pair,
        IReadOnlyList<PerfPhysicalObject> baseline,
        IReadOnlyList<PerfPhysicalObject> candidate
    )
    {
        HashSet<string> loaded =
        [
            // The database itself belongs to no table.
            "",
            .. new[] { pair.Fixture.Documents, pair.Fixture.Descriptors, pair.Fixture.DescriptorHistory }
                .Concat(pair.Fixture.LiveTables)
                .Concat(pair.Fixture.TrackedTables)
                .Concat(pair.Fixture.WriteInputs.Select(input => input.Table))
                .Select(table => $"{table.Table.Schema.Value}.{table.Table.Name}"),
        ];
        return new PerfTrackedIndexState(
            PerfTrackedIndexState.Sha256Of(baseline),
            PerfTrackedIndexState.Sha256Of(candidate),
            [.. baseline.Where(found => loaded.Contains(found.Table))],
            [.. candidate.Except(baseline)],
            SizesOf(pair.TableSizes),
            SizesOf(pair.IndexSizes)
        );

        IReadOnlyList<PerfRelationSize> SizesOf(IReadOnlyList<PerfRelationSize> sizes) =>
            [.. sizes.Where(size => loaded.Contains($"tracked_changes_edfi.{size.Table}"))];
    }
}
