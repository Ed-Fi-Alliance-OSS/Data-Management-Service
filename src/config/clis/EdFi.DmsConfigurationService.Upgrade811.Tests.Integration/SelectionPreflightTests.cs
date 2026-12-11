// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using FluentAssertions;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture]
internal class Given_a_whole_selection_preflight
{
    private static readonly DatabaseSelection _cms = new("CMS", DatabaseProvider.Postgresql, "");
    private static readonly DatabaseSelection _first = new("First", DatabaseProvider.Mssql, "", "ds-5.2");
    private static readonly DatabaseSelection _last = new("Last", DatabaseProvider.Mssql, "", "ds-6.1");
    private static readonly UpgradeSelection _selection = new(_cms, [_first, _last]);

    [TestCase(UpgradeMode.DryRun)]
    [TestCase(UpgradeMode.Apply)]
    public void It_reports_all_selections_and_cdc_guidance_after_an_earlier_blocker(UpgradeMode mode)
    {
        var calls = new List<string>();
        using var output = new StringWriter();

        var preflight = new SelectionPreflight(
            output,
            database =>
            {
                calls.Add(database.Label);
                if (database == _first)
                {
                    return new(UpgradeState.Blocked, "read-only");
                }

                return database == _cms
                    ? new(UpgradeState.Pending, "journal")
                    : new(UpgradeState.Target, "verified", "Hold publication.");
            },
            _ =>
            {
                calls.Add("write");
                return 0;
            }
        );

        preflight.Run(mode, _selection).Should().NotBe(0);
        calls.Should().Equal("CMS", "First", "Last");
        output
            .ToString()
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Should()
            .Equal(
                "CMS [Pending] journal",
                "First [Blocked] read-only",
                "Last [Target] verified",
                "Last Hold publication."
            );
    }

    [Test]
    public void It_reinspects_on_apply_and_only_hands_pending_databases_to_the_writer_after_all_pass()
    {
        var calls = new List<string>();
        bool lastWritable = true;

        var preflight = new SelectionPreflight(
            TextWriter.Null,
            database =>
            {
                calls.Add("inspect " + database.Label);
                if (database == _last && !lastWritable)
                {
                    return new(UpgradeState.Blocked, "read-only");
                }

                return new(database == _first ? UpgradeState.Target : UpgradeState.Pending, "checked");
            },
            pending =>
            {
                calls.AddRange(pending.Select(database => "write " + database.Label));
                return 0;
            }
        );

        preflight.Run(UpgradeMode.DryRun, _selection).Should().Be(0);
        calls.Should().Equal("inspect CMS", "inspect First", "inspect Last");

        calls.Clear();
        lastWritable = false;
        preflight.Run(UpgradeMode.Apply, _selection).Should().NotBe(0);
        calls.Should().Equal("inspect CMS", "inspect First", "inspect Last");

        calls.Clear();
        lastWritable = true;
        preflight.Run(UpgradeMode.Apply, _selection).Should().Be(0);
        calls.Should().Equal("inspect CMS", "inspect First", "inspect Last", "write CMS", "write Last");
    }
}
