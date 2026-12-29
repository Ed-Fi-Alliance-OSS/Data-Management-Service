// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.Harness.Measurement;
using EdFi.DataManagementService.Performance.Harness.Results;
using EdFi.DataManagementService.Performance.Harness.Tests.Unit.Measurement;
using EdFi.DataManagementService.Performance.TrackedIndex.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Fixtures;
using EdFi.DataManagementService.Performance.TrackedIndex.Measurement;
using EdFi.DataManagementService.Performance.TrackedIndex.Results;
using FluentAssertions;

namespace EdFi.DataManagementService.Performance.Harness.Tests.Unit.Results;

internal static class SetupSamples
{
    private static readonly PerfTrackedChangeIndexFixture _fixture = new(
        PerfTrackedChangeIndexSeedContract.Full,
        PerfTrackedChangeIndexFixture
            .DescriptorTypes.Select((type, index) => (type, index))
            .Concat(
                PerfTrackedChangeIndexScenarios.Resources.Select(
                    (resource, index) => (resource.ResourceName, index + 100)
                )
            )
            .ToDictionary(entry => entry.Item1, entry => (short)entry.Item2)
    );

    public static PerfTrackedIndexData Data(long rows = 10_000_000) =>
        PerfTrackedIndexSetup.DataOf(
            _fixture,
            PerfTrackedChangeIndexSeedContract.Full,
            ReadDecisions.Expectations,
            [new PerfTrackedTableProfile("Contact", rows, 0, [new(["DocumentId"], rows, 1, 1)])]
        );

    public static PerfTrackedIndexSetup Setup() =>
        new(
            "tracked-change-index-setup",
            1,
            "run",
            new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
            new PerfCodeIdentity(new string('1', 40), new string('1', 40), []),
            ReadDecisions.Mssql170,
            new PerfTrackedIndexVariants(
                PerfTrackedChangeIndexInputs.BaselineFixtureDirectory,
                "schema",
                "v3",
                "ddl",
                PerfTrackedChangeIndexInputs.BaselineObjectsSha256(PerfProvider.Mssql),
                PerfTrackedIndexDefinition.SharedDescriptor,
                PerfTrackedChangeIndexInputs.ReadPrimaryAssociationOverlay(PerfProvider.Mssql),
                PerfTrackedIndexDefinition.FromOverlay(PerfProvider.Mssql)
            ),
            ContainerSamples.Read(ContainerSamples.Inspected()),
            PerfEnvironmentIdentity.Create(
                PerfServerIdentity.Create("17", "tag", "digest", "volume", "Server=127.0.0.1", []),
                new PerfHostIdentity("os", "Arm64", "cpu", 18, 1, "10", false, "fingerprint"),
                []
            ),
            ["policy"],
            Data(),
            new PerfTrackedIndexState(
                "baseline",
                "candidate",
                [new PerfPhysicalObject("Contact", "rows 1", "tracked_changes_edfi.Contact")],
                [],
                [new PerfRelationSize("Contact", "Contact", 5)],
                []
            )
        );

    /// <summary>
    /// The setup of a run as it should be, with indexes of a tenth of their tables.
    /// </summary>
    public static PerfTrackedIndexSetup SetupOf(string runId, PerfTrackedIndexRunSettings settings)
    {
        PerfTrackedIndexSetup setup = Setup();
        IReadOnlyList<PerfTrackedIndexDefinition> indexes = PerfTrackedIndexDefinition.FromOverlay(
            settings.Configuration.Provider
        );
        return setup with
        {
            RunId = runId,
            Configuration = settings.Configuration,
            Data = setup.Data with { Scale = settings.Plan.Scale },
            State = setup.State with
            {
                TableSizes =
                [
                    .. indexes.Select(index => new PerfRelationSize(index.Table, index.Table, 1_000)),
                ],
                IndexSizes = [.. indexes.Select(index => new PerfRelationSize(index.Table, index.Name, 100))],
            },
        };
    }
}

[TestFixture]
public class Given_The_Setup_Of_A_Tracked_Index_Run
{
    [Test]
    public void It_pins_every_window_with_its_rows_and_selectivity()
    {
        SetupSamples
            .Data()
            .Windows.Should()
            .Equal(
                new(PerfChangeVersionWindow.NoBounds, null, null, 10_000_000, 1),
                new(PerfChangeVersionWindow.MinOnly, 5_000_001, null, 5_000_000, 0.5),
                new(PerfChangeVersionWindow.MaxOnly, null, 5_000_000, 5_000_000, 0.5),
                new(PerfChangeVersionWindow.BothFull, 1, 10_000_000, 10_000_000, 1),
                new(PerfChangeVersionWindow.BothNarrow, 9_900_001, 10_000_000, 100_000, 0.01)
            );
    }

    [Test]
    public void It_pins_the_claims_strategies_and_qualifying_rows()
    {
        PerfTrackedIndexData data = SetupSamples.Data();

        data.Claims.Select(claim => (claim.Cardinality, claim.EducationOrganizationId))
            .Should()
            .Equal(
                (PerfSubjectCardinality.SingleSubject, 255_901_001),
                (PerfSubjectCardinality.District, 255_901)
            );
        data.Claims[0].ResolvedSubjects.Should().HaveCount(4).And.OnlyContain(view => view.Value == 1);
        data.Claims[1].ResolvedSubjects.Values.Should().OnlyContain(subjects => subjects == 50_000);
        data.Resources.Should().HaveCount(6);
        data.QualifyingRows.Should().HaveCount(130);
        data.FloorFailures.Should().BeEmpty();
        (data.GeneratorVersion, data.Seed).Should().Be((1, 1357));
    }

    [Test]
    public void It_refuses_a_table_with_other_rows_than_the_windows_count_on() =>
        FluentActions
            .Invoking(() => SetupSamples.Data(rows: 9_999_999))
            .Should()
            .Throw<PerfObservationException>()
            .WithMessage("'Contact' holds 9999999 rows, not 10000000.");

    [Test]
    public void It_profiles_each_identity_column_and_the_pair_authorization_joins()
    {
        Columns("ChangeVersion", "DocumentId", "Id", "OldSchoolId_Unified", "OldStudent_DocumentId", "NewX")
            .Should()
            .Equal(
                "DocumentId",
                "OldSchoolId_Unified",
                "OldStudent_DocumentId",
                "OldSchoolId_Unified+OldStudent_DocumentId"
            );
        Columns("OldBeginDate", "OldEducationOrganization_EducationOrganizationId", "OldStaff_DocumentId")
            .Should()
            .Equal(
                "OldBeginDate",
                "OldEducationOrganization_EducationOrganizationId",
                "OldStaff_DocumentId",
                "OldEducationOrganization_EducationOrganizationId+OldStaff_DocumentId"
            );
        Columns("ChangeVersion", "ResourceKeyId", "OldNamespace")
            .Should()
            .Equal("ResourceKeyId", "OldNamespace");

        static IEnumerable<string> Columns(params string[] columns) =>
            PerfTrackedTableProfile.ProfiledColumns(columns).Select(group => string.Join('+', group));
    }

    [Test]
    public void It_is_read_back_as_it_was_written()
    {
        string json = SetupSamples.Setup().Serialize();

        PerfTrackedIndexSetup read = PerfTrackedIndexSetup.Parse(json);

        read.Serialize().Should().Be(json);
        read.Variants.Overlay.Should()
            .Equal(PerfTrackedChangeIndexInputs.ReadPrimaryAssociationOverlay(PerfProvider.Mssql));
        json.Should().Contain("\"overlay\"").And.NotContain(ContainerSamples.Password);
    }

    [TestCase("format")]
    [TestCase("version")]
    [TestCase("missing part")]
    [TestCase("null part")]
    [TestCase("unknown part")]
    [TestCase("missing nested value")]
    [TestCase("not JSON")]
    public void It_is_refused_when_it_is_not_complete(string damage)
    {
        JsonNode setup = JsonNode.Parse(SetupSamples.Setup().Serialize())!;
        switch (damage)
        {
            case "format":
                setup["format"] = "another";
                break;
            case "version":
                setup["version"] = 2;
                break;
            case "missing part":
                setup.AsObject().Remove("container");
                break;
            case "null part":
                setup["container"] = null;
                break;
            case "unknown part":
                setup["note"] = "x";
                break;
            case "missing nested value":
                setup["data"]!.AsObject().Remove("deleteOverlap");
                break;
        }

        string json = damage == "not JSON" ? "{" : setup.ToJsonString();
        FluentActions
            .Invoking(() => PerfTrackedIndexSetup.Parse(json))
            .Should()
            .Throw<PerfObservationException>();
    }

    [Test]
    public void It_hashes_a_state_without_regard_to_its_order_but_with_every_part()
    {
        PerfPhysicalObject first = new("a", "rows 1", "t");
        PerfPhysicalObject second = new("b", "rows 1", "t");
        string hash = PerfTrackedIndexState.Sha256Of([first, second]);

        PerfTrackedIndexState.Sha256Of([second, first]).Should().Be(hash);
        foreach (
            PerfPhysicalObject changed in new[]
            {
                second with
                {
                    Name = "c",
                },
                second with
                {
                    State = "rows 2",
                },
                second with
                {
                    Table = "u",
                },
            }
        )
        {
            PerfTrackedIndexState.Sha256Of([first, changed]).Should().NotBe(hash);
        }
    }
}
