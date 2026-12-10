// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using FluentAssertions;

namespace EdFi.DmsConfigurationService.Upgrade811.Tests.Integration;

[TestFixture]
internal class Given_upgrade_command_settings
{
    private const string CredentialSentinel = "credential-sentinel";
    private const string PgCms = "Host=localhost;Database=cms;Password=" + CredentialSentinel;
    private const string PgDms = "Host=localhost;Database=district1";
    private const string SqlDms = "Server=localhost;Database=district2";
    private string _path = null!;
    private JsonNode _settings = null!;
    private string[] _connectionVariables = null!;

    [SetUp]
    public void SetUp()
    {
        _path = Path.GetTempFileName();
        _settings = JsonNode.Parse(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "settings.example.json"))
        )!;
        var prefix = $"UPGRADE811_TEST_{Guid.NewGuid():N}";
        _connectionVariables = [$"{prefix}_CMS", $"{prefix}_PG", $"{prefix}_SQL"];
        JsonNode[] entries = [_settings["cms"]!, _settings["primaries"]![0]!, _settings["primaries"]![1]!];
        string[] connections = [PgCms, PgDms, SqlDms];
        for (int i = 0; i < entries.Length; i++)
        {
            entries[i]["connectionStringEnvironmentVariable"] = _connectionVariables[i];
            Environment.SetEnvironmentVariable(_connectionVariables[i], connections[i]);
        }

        _settings["cms"]!["label"] = "Central\r\n\u001b\tCMS";
        File.WriteAllText(_path, _settings.ToJsonString());
    }

    [TearDown]
    public void TearDown()
    {
        foreach (string variable in _connectionVariables)
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
        File.Delete(_path);
    }

    [TestCase("dry-run", UpgradeMode.DryRun)]
    [TestCase("apply", UpgradeMode.Apply)]
    public void It_dispatches_the_selected_mode_and_ordered_databases(string verb, UpgradeMode expectedMode)
    {
        using var error = new StringWriter();
        var result = UpgradeCommand.Run([verb, "--settings", _path], error, (mode, selection) =>
        {
            mode.Should().Be(expectedMode);
            selection.Cms.Label.Should().Be("CentralCMS");
            selection.Cms.Provider.Should().Be(DatabaseProvider.Postgresql);
            selection.Cms.ConnectionString.Should().Be(PgCms);
            selection
                .Primaries.Select(p => p.Label)
                .Should()
                .Equal("District PostgreSQL", "District SQL Server");
            selection
                .Primaries.Select(p => p.Provider)
                .Should()
                .Equal(DatabaseProvider.Postgresql, DatabaseProvider.Mssql);
            selection.Primaries.Select(p => p.ConnectionString).Should().Equal(PgDms, SqlDms);
            selection
                .Primaries.Select(p => p.SchemaSet)
                .Should()
                .Equal("ds-5.2-tpdm-sample-homograph", "ds-6.1-sample-homograph");
            return 23;
        });

        result.Should().Be(23, "the command must propagate the selected operation's exit code");
        error.ToString().Should().BeEmpty();
    }

    [TestCase("dry-run", "  Central\tCMS  ", "CMS")]
    [TestCase("apply", "  Central\tCMS  ", "CMS")]
    [TestCase("dry-run", "District PostgreSQL", "DMS primary 1")]
    [TestCase("apply", "District PostgreSQL", "DMS primary 1")]
    public void It_rejects_duplicate_display_labels_before_dispatching(
        string verb,
        string duplicateLabel,
        string firstPosition
    )
    {
        _settings["primaries"]![1]!["label"] = duplicateLabel;
        File.WriteAllText(_path, _settings.ToJsonString());
        AssertRejected(
            [verb, "--settings", _path],
            $"{firstPosition} and DMS primary 2 have the same display label"
        );
    }

    [Test]
    public void It_resolves_the_current_environment_for_each_invocation()
    {
        var original = UpgradeSelection.Load(_path);
        const string replacement = "Host=localhost;Database=replacement";
        Environment.SetEnvironmentVariable(_connectionVariables[0], replacement);
        var next = UpgradeSelection.Load(_path);

        original.Cms.ConnectionString.Should().Be(PgCms);
        next.Cms.ConnectionString.Should().Be(replacement);
    }

    [TestCase("dry-run")]
    [TestCase("apply")]
    public void It_rejects_an_unset_late_connection_before_dispatching(string verb)
    {
        Environment.SetEnvironmentVariable(_connectionVariables[2], null);
        AssertRejected([verb, "--settings", _path], "DMS primary 2 connection string environment variable");
    }

    [TestCase(0, "credential-sentinel=invalid", "invalid for its provider")]
    [TestCase(2, "credential-sentinel=invalid", "invalid for its provider")]
    [TestCase(0, "Host=localhost;Password=credential-sentinel", "specify a server and database")]
    [TestCase(2, "Server=localhost;Password=credential-sentinel", "specify a server and database")]
    [TestCase(
        2,
        "Server=localhost;Database=test;AttachDbFilename=credential-sentinel",
        "without attaching a file"
    )]
    public void It_rejects_invalid_or_implicit_connection_targets(int index, string connection, string reason)
    {
        Environment.SetEnvironmentVariable(_connectionVariables[index], connection);
        AssertRejected(["apply", "--settings", _path], reason);
    }

    [Test]
    public void It_rejects_an_unknown_provider_without_echoing_it()
    {
        _settings["cms"]!["provider"] = CredentialSentinel;
        File.WriteAllText(_path, _settings.ToJsonString());
        AssertRejected(["apply", "--settings", _path], "CMS requires a provider");
    }

    [TestCase("""{ "cms":""")]
    [TestCase("""{ "primaries": [] }""")]
    [TestCase("""{ "cms": null, "primaries": [] }""")]
    public void It_rejects_malformed_or_incomplete_settings(string json)
    {
        File.WriteAllText(_path, json);
        AssertRejected(["apply", "--settings", _path], "Invalid settings JSON");
    }

    [Test]
    public void It_requires_a_schema_set_for_each_primary()
    {
        _settings["primaries"]![0]!["schemaSet"] = " ";
        File.WriteAllText(_path, _settings.ToJsonString());
        AssertRejected(["dry-run", "--settings", _path], "DMS primary 1 requires a schemaSet");
    }

    [Test]
    public void It_rejects_an_unknown_setting_instead_of_ignoring_it()
    {
        _settings["primaries"]![1]!["connectionString"] = CredentialSentinel;
        File.WriteAllText(_path, _settings.ToJsonString());
        AssertRejected(["apply", "--settings", _path], "Invalid settings JSON");
    }

    [Test]
    public void It_rejects_ambiguous_duplicate_primary_lists()
    {
        var json = _settings.ToJsonString();
        File.WriteAllText(_path, json[..^1] + """, "primaries": [] }""");
        AssertRejected(["apply", "--settings", _path], "Invalid settings JSON");
    }

    [Test]
    public void It_rejects_an_unknown_verb_without_echoing_it() =>
        AssertRejected([CredentialSentinel + "\u001b", "--settings", _path], "Usage");

    [Test]
    public void It_requires_an_explicit_settings_option() => AssertRejected(["apply", _path], "Usage");

    [Test]
    public void It_reports_an_unreadable_file_without_echoing_the_path() =>
        AssertRejected(
            ["dry-run", "--settings", Path.Combine(_path, CredentialSentinel)],
            "read the settings file"
        );

    private static void AssertRejected(string[] args, string expectedDiagnostic)
    {
        using var error = new StringWriter();
        var result = UpgradeCommand.Run(args, error, (_, _) =>
            throw new AssertionException("Dispatched invalid settings.")
        );
        result.Should().NotBe(0);
        string diagnostic = error.ToString().TrimEnd('\r', '\n');
        diagnostic.Should().Contain(expectedDiagnostic).And.NotContain(CredentialSentinel);
        diagnostic.Any(char.IsControl).Should().BeFalse();
    }
}
