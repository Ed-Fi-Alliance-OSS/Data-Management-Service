// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Core.Profile;
using FluentAssertions;
using ProfileSpike.Corpus;
using ProfileSpike.Runner;

namespace ProfileSpike.Tests;

/// <summary>
/// The validity gate: the corpus is deterministic, every generated schema passes the strict DDL
/// build for both dialects, and every profile parses. No database is needed.
/// </summary>
[TestFixture]
[Explicit("DMS-1761 spike")]
[Category("Dms1761Spike")]
public class Given_The_Generated_Corpus
{
    private CorpusFiles _corpus = null!;
    private string _first = null!;
    private string _second = null!;
    private string _firstHash = null!;
    private string _secondHash = null!;

    [OneTimeSetUp]
    public void Generate()
    {
        string root = Path.Combine(Path.GetTempPath(), "dms-1761-validity", Guid.NewGuid().ToString("N"));
        _first = Path.Combine(root, "first");
        _second = Path.Combine(root, "second");
        _firstHash = CorpusWriter.Write(_first);
        _secondHash = CorpusWriter.Write(_second);
        _corpus = CorpusFiles.Load(_first);
        TestContext.Out.WriteLine($"Corpus {_firstHash} at {_first}");
    }

    [Test]
    public void It_generates_the_same_corpus_twice() => _secondHash.Should().Be(_firstHash);

    [Test]
    public void It_keeps_the_breaker_from_short_circuiting_replay()
    {
        CorpusRun.HostSettings(_corpus)["CircuitBreaker:MinimumThroughput"].Should().Be("2147483647");
    }

    [Test]
    public void It_counts_matched_visible_items_in_scope_coverage()
    {
        CorpusCase input = _corpus.Cases.Single(c => c.CaseId == "Probe01.item-exclude.full.resend");
        var items = input
            .Expectations.OfType<JsonObject>()
            .Where(expectation =>
                expectation["kind"]!.GetValue<string>() == "present"
                && expectation["origin"]!.GetValue<string>() == "visible"
            );

        items
            .Select(expectation => expectation["address"]![0]!["key"]!["itemCode"]!.GetValue<string>())
            .Should()
            .BeEquivalentTo(
                input.Stored["items"]!.AsArray().Select(item => item!["itemCode"]!.GetValue<string>())
            );
    }

    [Test]
    public void It_detects_an_extra_submitted_row_in_a_hidden_collection()
    {
        CorpusCase input = _corpus.Cases.Single(c => c.CaseId == "Probe02.nested-hidden.full.send-hidden");
        JsonObject after = input.Stored.DeepClone().AsObject();
        after["marker"] = input.Request["marker"]!.DeepClone();
        ExpectationChecker.Check(input.Expectations, after).Should().BeEmpty();

        after["items"]![0]!["subItems"]!
            .AsArray()
            .Add(input.Request["items"]![0]!["subItems"]![0]!.DeepClone());

        ExpectationChecker
            .Check(input.Expectations, after)
            .Should()
            .ContainSingle()
            .Which.Should()
            .Match<ExpectationFailure>(failure =>
                failure.Origin == "hidden" && failure.Kind == "hidden-count"
            );
    }

    [Test]
    public void It_counts_only_hidden_siblings_when_a_filter_allows_an_insert()
    {
        CorpusCase input = _corpus.Cases.Single(c => c.CaseId == "Probe13.filter.full.add-item");
        JsonObject after = input.Stored.DeepClone().AsObject();
        after["marker"] = input.Request["marker"]!.DeepClone();
        JsonArray items = after["items"]!.AsArray();
        items.Add(input.Request["items"]!.AsArray().Last()!.DeepClone());
        ExpectationChecker.Check(input.Expectations, after).Should().BeEmpty();

        items.Add(new JsonObject { ["kindDescriptor"] = "uri://spike.ed-fi.org/KindDescriptor#Y" });

        ExpectationChecker
            .Check(input.Expectations, after)
            .Should()
            .ContainSingle()
            .Which.Kind.Should()
            .Be("hidden-count");
    }

    [Test]
    public void It_detects_a_hidden_member_added_to_a_new_item()
    {
        CorpusCase input = _corpus.Cases.Single(c => c.CaseId == "Probe01.item-exclude.full.add-item");
        JsonObject after = input.Stored.DeepClone().AsObject();
        after["marker"] = input.Request["marker"]!.DeepClone();
        JsonObject added = input.Request["items"]!.AsArray().Last()!.DeepClone().AsObject();
        after["items"]!.AsArray().Add(added);
        ExpectationChecker.Check(input.Expectations, after).Should().BeEmpty();

        added["itemExtra"] = "unexpected";

        ExpectationChecker
            .Check(input.Expectations, after)
            .Should()
            .ContainSingle()
            .Which.Should()
            .Match<ExpectationFailure>(failure => failure.Origin == "hidden" && failure.Kind == "absent");
    }

    [TestCase(SqlDialect.Pgsql)]
    [TestCase(SqlDialect.Mssql)]
    public void It_builds_strict_ddl(SqlDialect dialect)
    {
        EffectiveSchemaSet schemaSet = EffectiveSchemaFixtureLoader.LoadFromFixtureDirectory(_first);
        (_, string ddl) = DdlPipelineHelpers.BuildDdlForDialect(schemaSet, dialect, strict: true);
        ddl.Should().NotBeNullOrWhiteSpace();
        string[] tables =
        [
            .. ddl.Split('\n')
                .Where(line =>
                    line.TrimStart().StartsWith("CREATE TABLE", StringComparison.OrdinalIgnoreCase)
                )
                .Select(line => line.Trim()),
        ];
        TestContext.Out.WriteLine($"{dialect}: {tables.Length} tables");
        foreach (
            string table in tables.Where(table =>
                table.Contains("Probe17", StringComparison.Ordinal)
                || table.Contains("Probe03", StringComparison.Ordinal)
            )
        )
        {
            TestContext.Out.WriteLine(table);
        }
    }

    [Test]
    public void It_parses_every_profile()
    {
        string[] files = Directory.GetFiles(Path.Combine(_first, "profiles"), "*.xml");
        files.Should().NotBeEmpty();
        List<string> failures = [];
        foreach (string file in files)
        {
            ProfileDefinitionParseResult result = ProfileDefinitionParser.Parse(File.ReadAllText(file));
            if (!result.IsSuccess)
            {
                failures.Add($"{Path.GetFileName(file)}: {result.ErrorMessage}");
            }
        }
        failures.Should().BeEmpty();
    }
}
