// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.RegularExpressions;
using EdFi.DataManagementService.Backend.Ddl;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Backend.Tests.Common;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

/// <summary>
/// The SQL Server read plans join every table to the page with FORCESEEK. SQL Server rejects such a statement
/// (error 8622) when the table has no index that starts with the joined column, so the generated DDL has to
/// provide one for every hinted table.
/// </summary>
[TestFixture("src/dms/backend/Fixtures/authoritative/ds-5.2")]
[TestFixture("src/dms/backend/Fixtures/authoritative/ds-5.2-tpdm")]
[TestFixture("src/dms/backend/Fixtures/authoritative/sample")]
[TestFixture(
    "src/dms/backend/EdFi.DataManagementService.Backend.Ddl.Tests.Unit/Fixtures/focused/stable-key-extension-child-collections"
)]
public class Given_Mssql_Read_Plans_With_A_Force_Seek_Hint(string fixtureRelativePath)
{
    private static readonly Regex _hintedJoin = new(
        @"(?<table>\[[^\]]+\]\.\[[^\]]+\]) (?<alias>\w+) WITH \(FORCESEEK\) ON \k<alias>\.\[(?<column>[^\]]+)\]",
        RegexOptions.Compiled
    );

    private static readonly Regex _createTable = new(
        @"CREATE TABLE (?<table>\[[^\]]+\]\.\[[^\]]+\])\r?\n\((?<body>.*?)\r?\n\);",
        RegexOptions.Compiled | RegexOptions.Singleline
    );

    private static readonly Regex _key = new(
        @"(?:PRIMARY KEY|UNIQUE)(?: (?:NON)?CLUSTERED)? \(\[(?<column>[^\]]+)\]",
        RegexOptions.Compiled
    );

    private static readonly Regex _index = new(
        @"CREATE (?:UNIQUE )?INDEX \[[^\]]+\] ON (?<table>\[[^\]]+\]\.\[[^\]]+\]) \(\[(?<column>[^\]]+)\]",
        RegexOptions.Compiled
    );

    private MappingSet _mappingSet = null!;
    private HashSet<(string Table, string Column)> _seekableColumns = null!;

    [OneTimeSetUp]
    public void OneTimeSetup()
    {
        var fixtureDirectory = FixturePathResolver.ResolveRepositoryRelativePath(
            AppContext.BaseDirectory,
            fixtureRelativePath
        );
        var emission = DdlPipelineHelpers.BuildDdlEmissionForDialect(
            EffectiveSchemaFixtureLoader.LoadFromFixtureDirectory(fixtureDirectory),
            SqlDialect.Mssql
        );

        _mappingSet = new MappingSetCompiler().Compile(emission.ModelSet);
        _seekableColumns =
        [
            .. _createTable
                .Matches(emission.CombinedSql)
                .SelectMany(table =>
                    _key.Matches(table.Groups["body"].Value)
                        .Select(key => (table.Groups["table"].Value, key.Groups["column"].Value))
                ),
            .. _index
                .Matches(emission.CombinedSql)
                .Select(index => (index.Groups["table"].Value, index.Groups["column"].Value)),
        ];
    }

    [Test]
    public void It_has_an_index_led_by_the_joined_column_of_every_hinted_table()
    {
        foreach (var readPlan in _mappingSet.ReadPlansByResource.Values)
        {
            foreach (var tablePlan in readPlan.TablePlansInDependencyOrder)
            {
                AssertHintedJoinsCanSeek(tablePlan.SelectByKeysetSql).Should().BePositive();
            }

            foreach (var descriptorPlan in readPlan.DescriptorProjectionPlansInOrder)
            {
                AssertHintedJoinsCanSeek(descriptorPlan.SelectByKeysetSql);
            }

            if (readPlan.DocumentReferenceLookup is { } documentReferenceLookup)
            {
                AssertHintedJoinsCanSeek(documentReferenceLookup.SelectByKeysetSql);
            }
        }
    }

    private int AssertHintedJoinsCanSeek(string sql)
    {
        var joins = _hintedJoin.Matches(sql);

        // A hint the pattern does not recognize would go unchecked.
        joins.Count.Should().Be(Regex.Count(sql, "FORCESEEK"), sql);

        foreach (Match join in joins)
        {
            _seekableColumns.Should().Contain((join.Groups["table"].Value, join.Groups["column"].Value), sql);
        }

        return joins.Count;
    }
}
