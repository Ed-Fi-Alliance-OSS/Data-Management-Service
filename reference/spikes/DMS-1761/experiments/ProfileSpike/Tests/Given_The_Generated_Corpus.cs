// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Core.Profile;
using FluentAssertions;
using ProfileSpike.Corpus;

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
        TestContext.Out.WriteLine($"Corpus {_firstHash} at {_first}");
    }

    [Test]
    public void It_generates_the_same_corpus_twice() => _secondHash.Should().Be(_firstHash);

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
