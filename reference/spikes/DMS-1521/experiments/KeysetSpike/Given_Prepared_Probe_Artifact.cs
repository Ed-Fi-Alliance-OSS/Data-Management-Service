// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;

namespace KeysetSpike;

[TestFixture]
public class Given_Prepared_Probe_Artifact
{
    private const string Fence =
        "SELECT d.\"DocumentId\", d.\"ContentVersion\" FROM \"dms\".\"Document\" d INNER JOIN k "
        + "ON d.\"DocumentId\" = k.\"DocumentId\"";

    private const string Batch = Fence + ";\n\nSELECT 1;\n\n" + Fence + ";\n\n";

    private static readonly PreparedEntry[] _entries =
    [
        new("\n" + Fence, ["bigint[]"], 5, 2, CoverageSamples.Pid),
        new(Fence, ["bigint[]"], 0, 3, CoverageSamples.Pid),
        new(
            "SELECT a,\n\tb\r\nFROM \"t\" WHERE c = 'it''s \"quoted\" \u00e9' AND d = $1\n",
            ["text"],
            0,
            3,
            CoverageSamples.Pid
        ),
    ];

    private string _directory = null!;
    private string _path = null!;

    [SetUp]
    public void Setup()
    {
        _directory = Path.Combine(
            TestContext.CurrentContext.WorkDirectory,
            "prepared-probe-artifact-tests",
            Guid.NewGuid().ToString("N")
        );
        _path = Path.Combine(_directory, "prepared-probe-selected-page.json");
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Test]
    public void It_round_trips_multiline_statement_texts_and_reproduces_their_hashes()
    {
        PreparedProbeArtifact.Write(_path, Create());

        PreparedProbeArtifact.Verify(_path, Batch, _entries).Should().BeEmpty();

        JsonArray parsed = JsonNode.Parse(File.ReadAllText(_path))!["preparedEntries"]!.AsArray();
        string[] texts = [.. parsed.Select(entry => entry!["statement"]!.GetValue<string>())];
        texts.Should().Equal(_entries.Select(entry => entry.Statement));
        texts[0].Should().StartWith("\n", "the leading newline is part of the raw identity");
        texts[2].Should().Contain("\r\n").And.Contain("\t").And.Contain("\u00e9");
        parsed
            .Select(entry => entry!["sha256"]!.GetValue<string>())
            .Should()
            .Equal(texts.Select(KeysetSpikeRunner.Sha256))
            .And.OnlyHaveUniqueItems("the newline variant and the fence are distinct identities");
    }

    [Test]
    public void It_writes_utf8_without_a_byte_order_mark_and_keeps_text_escaped_on_one_line()
    {
        PreparedProbeArtifact.Write(_path, Create());

        byte[] bytes = File.ReadAllBytes(_path);
        bytes.Take(3).Should().NotEqual(new byte[] { 0xEF, 0xBB, 0xBF });
        string content = Encoding.UTF8.GetString(bytes);
        content.Should().NotContain("\r", "every carriage return in a statement is escaped");
        content
            .Split('\n')
            .Should()
            .Contain(line => line.TrimStart().StartsWith("\"statement\": \"\\n"), "the newline is escaped");
    }

    [Test]
    public void It_records_the_verdict_or_the_evaluation_error()
    {
        PreparedCoverageVerdict verdict = new(
            false,
            ["a reason"],
            [],
            _entries.Length,
            CoverageSamples.Pid,
            CoverageSamples.WindowExecutions,
            CoverageSamples.ReplayPids
        );

        JsonObject withVerdict = PreparedProbeArtifact.Create(
            "selected-page",
            Batch,
            [CoverageSamples.Pid],
            CoverageSamples.Pid,
            _entries,
            verdict,
            null
        );
        JsonObject withError = PreparedProbeArtifact.Create(
            "selected-page",
            Batch,
            [CoverageSamples.Pid],
            CoverageSamples.Pid,
            _entries,
            null,
            "the converter refused"
        );

        withVerdict["verdict"]!["counts"]!.GetValue<bool>().Should().BeFalse();
        withVerdict["verdict"]!["reasons"]![0]!.GetValue<string>().Should().Be("a reason");
        withVerdict["evaluationError"].Should().BeNull();
        withError["verdict"].Should().BeNull();
        withError["evaluationError"]!.GetValue<string>().Should().Be("the converter refused");
        withVerdict["batchSha256"]!.GetValue<string>().Should().Be(KeysetSpikeRunner.Sha256(Batch));
    }

    [Test]
    public void It_reports_a_file_whose_statement_text_was_trimmed()
    {
        JsonObject artifact = Create();
        artifact["preparedEntries"]![0]!["statement"] = Fence;
        PreparedProbeArtifact.Write(_path, artifact);

        PreparedProbeArtifact
            .Verify(_path, Batch, _entries)
            .Should()
            .Equal(
                "Entry 0: the parsed statement text differs from the observed text.",
                "Entry 0: the recorded hash does not match the parsed statement text."
            );
    }

    [Test]
    public void It_reports_a_file_missing_an_entry_or_carrying_a_different_batch()
    {
        JsonObject artifact = Create();
        artifact["preparedEntries"]!.AsArray().RemoveAt(2);
        artifact["batch"] = Batch.TrimEnd();
        PreparedProbeArtifact.Write(_path, artifact);

        PreparedProbeArtifact
            .Verify(_path, Batch, _entries)
            .Should()
            .Equal(
                "The parsed batch text differs from the replayed batch.",
                "The recorded batch hash does not match the parsed batch text.",
                "The artifact holds 2 prepared entries, not 3."
            );
    }

    [Test]
    public void It_reports_a_changed_plan_count()
    {
        JsonObject artifact = Create();
        artifact["preparedEntries"]![1]!["genericPlans"] = 7L;
        PreparedProbeArtifact.Write(_path, artifact);

        PreparedProbeArtifact
            .Verify(_path, Batch, _entries)
            .Should()
            .Equal("Entry 1: the parsed types, plan counts, or backend differ from the observed entry.");
    }

    private static JsonObject Create() =>
        PreparedProbeArtifact.Create(
            "selected-page",
            Batch,
            [CoverageSamples.Pid],
            CoverageSamples.Pid,
            _entries,
            null,
            null
        );
}
