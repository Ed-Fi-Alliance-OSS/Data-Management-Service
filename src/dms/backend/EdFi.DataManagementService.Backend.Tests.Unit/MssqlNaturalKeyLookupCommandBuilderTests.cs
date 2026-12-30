// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Text.Json;
using System.Text.RegularExpressions;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Mssql;
using EdFi.DataManagementService.Backend.Plans;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using NUnit.Framework;
using static EdFi.DataManagementService.Backend.Tests.Unit.NaturalKeyLookupTestMappingSets;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

[TestFixture]
public class Given_Mssql_Natural_Key_Lookup_Command_Builder
{
    private const string Collation = "SQL_Latin1_General_CP1_CI_AS";
    private const string PlanOptions = "OPTION (FORCE ORDER, LOOP JOIN, KEEPFIXED PLAN)";
    private const string ProgramTypeUri =
        "uri://ed-fi.org/ProgramTypeDescriptor#Career and Technical Education";

    private static readonly string StatementSeparator = ";" + Environment.NewLine;
    private static readonly string UnionSeparator = Environment.NewLine + "UNION ALL" + Environment.NewLine;

    private readonly MssqlNaturalKeyLookupCommandBuilder _builder = new();

    private MappingSet _mappingSet = null!;
    private NaturalKeyLookupRequest _mixedRequest = null!;
    private RelationalCommand _mixedUnionCommand = null!;
    private RelationalCommand _mixedMultiStatementCommand = null!;
    private IReadOnlyList<string> _statements = null!;

    [SetUp]
    public void Setup()
    {
        _mappingSet = Ds52(SqlDialect.Mssql);

        _mixedRequest = new NaturalKeyLookupRequest(
            _mappingSet,
            [
                Group(1, ProbeTarget(_mappingSet, School), [255901L]),
                Group(2, ProbeTarget(_mappingSet, EducationOrganization), [255901L]),
                Group(3, ProbeTarget(_mappingSet, Program), [255901L, "Career Prep", ProgramTypeUri]),
                Group(4, ProbeTarget(_mappingSet, CourseOffering), ["ALG-1", 255901L, 255901L, 2026, "Fall"]),
                Group(
                    5,
                    ProbeTarget(_mappingSet, GeneralStudentProgramAssociation),
                    [new DateOnly(2026, 8, 20), 255901L, 255901L, "Career Prep", ProgramTypeUri, "S-1"]
                ),
                Group(6, DescriptorTarget(_mappingSet, ProgramTypeDescriptor), [ProgramTypeUri]),
            ]
        );

        _mixedUnionCommand = _builder.BuildEmbeddableCommand(_mixedRequest);
        _mixedMultiStatementCommand = _builder.BuildCommand(_mixedRequest);
        _statements = SplitStatements(_mixedMultiStatementCommand.CommandText);
    }

    [Test]
    public void It_emits_the_same_text_for_two_and_five_hundred_entries()
    {
        NaturalKeyLookupRequest Request(int entryCount) =>
            new(
                _mappingSet,
                [
                    new NaturalKeyLookupGroup(
                        1,
                        ProbeTarget(_mappingSet, Program),
                        [
                            .. Enumerable
                                .Range(1, entryCount)
                                .Select(index => new NaturalKeyLookupEntry([
                                    (long)index,
                                    $"Program {index}",
                                    ProgramTypeUri,
                                ])),
                        ]
                    ),
                ]
            );

        var large = _builder.BuildEmbeddableCommand(Request(500));

        large.CommandText.Should().Be(_builder.BuildEmbeddableCommand(Request(2)).CommandText);
        large.Parameters.Should().ContainSingle().Which.Name.Should().Be("@g1_keys");
        _builder
            .BuildCommand(Request(500))
            .CommandText.Should()
            .Be(_builder.BuildCommand(Request(2)).CommandText);
    }

    [Test]
    public void It_emits_the_same_text_for_every_value_of_a_single_entry()
    {
        RelationalCommand Command(long educationOrganizationId, string programName, string programTypeUri) =>
            _builder.BuildEmbeddableCommand(
                new NaturalKeyLookupRequest(
                    _mappingSet,
                    [
                        Group(
                            1,
                            ProbeTarget(_mappingSet, Program),
                            [educationOrganizationId, programName, programTypeUri]
                        ),
                    ]
                )
            );

        Command(1L, "A", "uri://x#y")
            .CommandText.Should()
            .Be(Command(255901L, "Career Prep", ProgramTypeUri).CommandText);
    }

    [TestCase(false, "FROM (VALUES (1, @g3_k1, @g3_k2, @g3_k3)) AS keys(o, k1, k2, k3)")]
    [TestCase(
        true,
        "FROM OPENJSON(@g3_keys) WITH (o int '$.o', k1 bigint '$.k1', k2 nvarchar(60) '$.k2', k3 nvarchar(4000) '$.k3') AS keys"
    )]
    public void It_emits_the_exact_program_statement(bool severalEntries, string expectedKeySource)
    {
        var programResourceKeyId = _mappingSet.ResourceKeyIdByResource[Program];
        var programTypeResourceKeyId = _mappingSet.ResourceKeyIdByResource[ProgramTypeDescriptor];
        var statements = severalEntries
            ? SplitStatements(_builder.BuildCommand(WithTwoEntriesPerGroup(_mixedRequest)).CommandText)
            : _statements;

        statements[2]
            .Should()
            .Be(
                string.Join(
                    Environment.NewLine,
                    $"SELECT CAST(3 AS int) AS [GroupOrdinal], keys.o AS [Ordinal], target.[DocumentId] AS [DocumentId], CAST(NULL AS int) AS [DescriptorId], CAST({programResourceKeyId} AS smallint) AS [ResourceKeyId]",
                    expectedKeySource,
                    "INNER JOIN [dms].[Descriptor] AS d1 WITH (FORCESEEK([UX_Descriptor_UriLowered_ResourceKeyId]([UriLowered], [ResourceKeyId])))",
                    $"    ON d1.[UriLowered] = LOWER(keys.k3 COLLATE {Collation})",
                    $"   AND d1.[ResourceKeyId] = CAST({programTypeResourceKeyId} AS smallint)",
                    "INNER JOIN [edfi].[Program] AS target WITH (FORCESEEK([UX_Program_RefKey]([EducationOrganization_EducationOrganizationId], [ProgramName], [ProgramTypeDescriptor_DescriptorId])))",
                    "    ON target.[EducationOrganization_EducationOrganizationId] = keys.k1",
                    $"   AND target.[ProgramName] = keys.k2 COLLATE {Collation}",
                    "   AND target.[ProgramTypeDescriptor_DescriptorId] = d1.[DescriptorId]",
                    $"{PlanOptions};"
                )
            );
    }

    [TestCase(false, "FROM (VALUES (")]
    [TestCase(true, "FROM OPENJSON(")]
    public void It_reads_the_keys_before_any_joined_table_in_every_branch(
        bool severalEntries,
        string keySource
    )
    {
        var request = severalEntries ? WithTwoEntriesPerGroup(_mixedRequest) : _mixedRequest;

        foreach (var branch in _builder.BuildEmbeddableCommand(request).CommandText.Split(UnionSeparator))
        {
            var fromIndex = branch.IndexOf(keySource, StringComparison.Ordinal);

            fromIndex.Should().BeGreaterThan(0);
            Regex.Matches(branch, @"\bFROM\b").Count.Should().Be(1);
            branch.IndexOf("INNER JOIN", StringComparison.Ordinal).Should().BeGreaterThan(fromIndex);
        }
    }

    [Test]
    public void It_fixes_the_plan_once_at_the_end_of_the_union_statement()
    {
        var text = _mixedUnionCommand.CommandText;

        Regex.Matches(text, Regex.Escape(PlanOptions)).Count.Should().Be(1);
        text.Should().EndWith(Environment.NewLine + PlanOptions);
        text.Should().NotContain(";");
        text.Split(UnionSeparator).Should().HaveCount(_mixedRequest.Groups.Count);
    }

    [Test]
    public void It_fixes_the_plan_once_per_statement_in_the_standalone_form()
    {
        _mixedMultiStatementCommand.CommandText.Should().NotContain("UNION ALL");
        _statements.Should().HaveCount(_mixedRequest.Groups.Count);
        Regex
            .Matches(_mixedMultiStatementCommand.CommandText, Regex.Escape(PlanOptions))
            .Count.Should()
            .Be(_mixedRequest.Groups.Count);
        _statements.Should().OnlyContain(statement => statement.EndsWith(PlanOptions + ";"));

        for (var index = 0; index < _statements.Count; index++)
        {
            _statements[index].Should().StartWith($"SELECT CAST({index + 1} AS int) AS [GroupOrdinal]");
        }
    }

    [Test]
    public void It_changes_only_the_key_source_when_a_group_has_several_entries()
    {
        static IReadOnlyList<string> WithoutKeySource(RelationalCommand command) =>
            [
                .. command
                    .CommandText.Split(Environment.NewLine)
                    .Where(line => !line.StartsWith("FROM ", StringComparison.Ordinal)),
            ];

        var severalEntries = _builder.BuildEmbeddableCommand(WithTwoEntriesPerGroup(_mixedRequest));

        severalEntries.CommandText.Should().NotBe(_mixedUnionCommand.CommandText);
        WithoutKeySource(severalEntries).Should().Equal(WithoutKeySource(_mixedUnionCommand));
    }

    [Test]
    public void It_collates_every_textual_key_operand_and_every_lower_argument()
    {
        // Only the JSON key source names the key types. The rest of the text is the same for a single entry,
        // which It_changes_only_the_key_source_when_a_group_has_several_entries checks.
        var commandText = _builder.BuildEmbeddableCommand(WithTwoEntriesPerGroup(_mixedRequest)).CommandText;
        var textualOperands = 0;

        foreach (var branch in commandText.Split(UnionSeparator))
        {
            var textualKeys = Regex
                .Matches(branch, @"(?<key>k\d+) nvarchar\(\d+\) '\$\.k\d+'")
                .Select(match => match.Groups["key"].Value)
                .ToHashSet();
            var body = branch[(branch.IndexOf(") AS keys", StringComparison.Ordinal) + ") AS keys".Length)..];

            foreach (Match operand in Regex.Matches(body, @"keys\.(?<key>k\d+)(?<collation> COLLATE \w+)?"))
            {
                var isTextual = textualKeys.Contains(operand.Groups["key"].Value);

                operand.Groups["collation"].Success.Should().Be(isTextual, operand.Value);

                if (isTextual)
                {
                    textualOperands++;
                    operand.Groups["collation"].Value.Should().Be($" COLLATE {Collation}");
                }
            }
        }

        var lowerCalls = Regex.Matches(commandText, @"LOWER\(").Count;
        var collatedLowerCalls = Regex
            .Matches(commandText, $@"LOWER\(keys\.k\d+ COLLATE {Collation}\)")
            .Count;

        // Program, GeneralStudentProgramAssociation and the descriptor target each fold one URI.
        lowerCalls.Should().Be(3);
        collatedLowerCalls.Should().Be(lowerCalls);

        // Descriptor URIs (3) plus ProgramName, Program_ProgramName, Student_StudentUniqueId, LocalCourseCode
        // and Session_SessionName.
        textualOperands.Should().Be(8);
    }

    [Test]
    public void It_never_limits_rows_or_declares_locals()
    {
        var text = _mixedUnionCommand.CommandText + _mixedMultiStatementCommand.CommandText;

        text.Should().NotContain("TOP");
        text.Should().NotContain("DECLARE");
        text.Should().NotContain("DISTINCT");
        text.Should().NotContain("ORDER BY");
    }

    [Test]
    public void It_projects_the_concrete_member_key_from_the_abstract_identity_table()
    {
        _statements[1].Should().Contain("INNER JOIN [edfi].[EducationOrganizationIdentity] AS target");
        _statements[1].Should().Contain("target.[ResourceKeyId] AS [ResourceKeyId]");
        _statements[1].Should().Contain("CAST(NULL AS int) AS [DescriptorId]");
        _mixedUnionCommand.CommandText.Should().NotContain("Discriminator");
    }

    [Test]
    public void It_projects_both_descriptor_keys_from_the_descriptor_row_for_a_descriptor_target()
    {
        _statements[5].Should().Contain("d.[DocumentId] AS [DocumentId]");
        _statements[5].Should().Contain("d.[DescriptorId] AS [DescriptorId]");
        _statements[5].Should().Contain("d.[ResourceKeyId] AS [ResourceKeyId]");
        _statements[5].Should().Contain($"ON d.[UriLowered] = LOWER(keys.k1 COLLATE {Collation})");
    }

    [Test]
    public void It_joins_a_copied_descriptor_identity_on_an_abstract_target_by_the_compact_descriptor_id()
    {
        _statements[4]
            .Should()
            .Contain("INNER JOIN [edfi].[GeneralStudentProgramAssociationIdentity] AS target");
        _statements[4]
            .Should()
            .Contain("target.[Program_ProgramTypeDescriptor_DescriptorId] = d1.[DescriptorId]");
        _statements[4].Should().NotContain("= d1.[DocumentId]");
        _statements[4].Should().Contain("target.[ResourceKeyId] AS [ResourceKeyId]");
        _statements[2].Should().NotContain("= d1.[DocumentId]");
    }

    [Test]
    public void It_emits_one_predicate_per_key_unified_path()
    {
        _statements[3].Should().Contain("target.[SchoolId_Unified] = keys.k2");
        _statements[3].Should().Contain("target.[SchoolId_Unified] = keys.k3");
    }

    [Test]
    public void It_names_a_key_unified_column_once_in_the_seek_hint()
    {
        Regex.Matches(_statements[3], Regex.Escape("[SchoolId_Unified], ")).Count.Should().Be(1);
        _statements[3].Should().Contain("WITH (FORCESEEK([UX_CourseOffering_RefKey]([");
    }

    [Test]
    public void It_rejects_a_target_without_the_name_of_its_unique_key()
    {
        var probe = _mappingSet.NaturalKeyProbeTargets[School] with { RefKeyName = null };

        var act = () =>
            _builder.BuildCommand(
                new NaturalKeyLookupRequest(
                    _mappingSet,
                    [Group(1, NaturalKeyLookupTarget.ForProbe(probe, 1), [255901L])]
                )
            );

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*Ed-Fi.School*no RefKey constraint name*");
    }

    [Test]
    public void It_binds_one_unbounded_nvarchar_json_parameter_per_group_with_several_entries()
    {
        var command = _builder.BuildEmbeddableCommand(WithTwoEntriesPerGroup(_mixedRequest));

        command
            .Parameters.Select(parameter => parameter.Name)
            .Should()
            .Equal(Enumerable.Range(1, 6).Select(groupOrdinal => $"@g{groupOrdinal}_keys"));

        foreach (var parameter in command.Parameters)
        {
            AssertUnboundedNVarChar(parameter);
        }
    }

    [Test]
    public void It_binds_one_typed_parameter_per_key_of_a_single_entry()
    {
        var command = _builder.BuildCommand(
            new NaturalKeyLookupRequest(
                _mappingSet,
                [Group(1, ProbeTarget(_mappingSet, Program), [255901L, "Career Prep", ProgramTypeUri])]
            )
        );

        command.CommandText.Should().NotContain("OPENJSON");
        command
            .Parameters.Select(parameter => (parameter.Name, parameter.Value))
            .Should()
            .Equal(("@g1_k1", 255901L), ("@g1_k2", "Career Prep"), ("@g1_k3", ProgramTypeUri));

        var declared = command.Parameters.Select(Declare).ToList();

        declared
            .Select(parameter => parameter.SqlDbType)
            .Should()
            .Equal(SqlDbType.BigInt, SqlDbType.NVarChar, SqlDbType.NVarChar);

        // The sizes come from the columns, not from the values.
        declared[1].Size.Should().Be(60);
        declared[2].Size.Should().Be(NaturalKeyLookupLimits.MaxMssqlDescriptorUriProbeLength);
    }

    [Test]
    public void It_chooses_the_key_source_of_each_group_on_its_own()
    {
        var command = _builder.BuildEmbeddableCommand(
            new NaturalKeyLookupRequest(
                _mappingSet,
                [
                    Group(1, ProbeTarget(_mappingSet, School), [255901L]),
                    new NaturalKeyLookupGroup(
                        2,
                        ProbeTarget(_mappingSet, School),
                        [new NaturalKeyLookupEntry([255901L]), new NaturalKeyLookupEntry([255902L])]
                    ),
                ]
            )
        );

        command.Parameters.Select(parameter => parameter.Name).Should().Equal("@g1_k1", "@g2_keys");
        command.Parameters[1].Value.Should().Be("[{\"o\":1,\"k1\":255901},{\"o\":2,\"k1\":255902}]");
    }

    [Test]
    public void It_serializes_every_scalar_kind_into_exact_json_and_column_types()
    {
        (ScalarKind Kind, int? MaxLength, object Value, string WithType, string Json)[] cases =
        [
            (
                ScalarKind.String,
                60,
                "O'Brien \"Q\" Zoë",
                "nvarchar(60)",
                "\"O\\u0027Brien \\u0022Q\\u0022 Zo\\u00EB\""
            ),
            (ScalarKind.Int16, null, (short)7, "smallint", "7"),
            (ScalarKind.Int32, null, 2026, "int", "2026"),
            (ScalarKind.Int64, null, 255901L, "bigint", "255901"),
            (ScalarKind.Decimal, null, 12.50m, "decimal(9, 2)", "12.50"),
            (ScalarKind.Boolean, null, true, "bit", "true"),
            (ScalarKind.Date, null, new DateOnly(2026, 8, 20), "date", "\"2026-08-20\""),
            (
                ScalarKind.DateTime,
                null,
                new DateTime(2026, 8, 20, 13, 45, 7, DateTimeKind.Utc),
                "datetime2(7)",
                "\"2026-08-20T13:45:07.0000000\""
            ),
            (ScalarKind.Time, null, new TimeOnly(13, 45, 7), "time(7)", "\"13:45:07\""),
        ];

        var probe = new NaturalKeyProbeTarget(
            new QualifiedResourceName("Ed-Fi", "Synthetic"),
            NaturalKeyProbeTargetKind.Concrete,
            new DbTableName(new DbSchemaName("edfi"), "Synthetic"),
            [
                .. cases.Select(
                    (testCase, index) =>
                        new NaturalKeyProbeKeyColumn(
                            new JsonPathExpression($"$.key{index + 1}", []),
                            new DbColumnName($"Key{index + 1}"),
                            new NaturalKeyProbeKeyBinding.Scalar(
                                new RelationalScalarType(
                                    testCase.Kind,
                                    testCase.MaxLength,
                                    testCase.Kind == ScalarKind.Decimal ? (9, 2) : null
                                )
                            )
                        )
                ),
            ],
            new DbColumnName("DocumentId")
        )
        {
            RefKeyName = "UX_Synthetic_RefKey",
        };

        var command = _builder.BuildCommand(
            WithTwoEntriesPerGroup(
                new NaturalKeyLookupRequest(
                    _mappingSet,
                    [
                        Group(
                            1,
                            NaturalKeyLookupTarget.ForProbe(probe, 1),
                            [.. cases.Select(testCase => testCase.Value)]
                        ),
                    ]
                )
            )
        );

        var expectedKeys = string.Join(
            ",",
            cases.Select((testCase, index) => $"\"k{index + 1}\":{testCase.Json}")
        );
        var expectedJson = $"[{{\"o\":1,{expectedKeys}}},{{\"o\":2,{expectedKeys}}}]";

        command.Parameters.Should().ContainSingle().Which.Value.Should().Be(expectedJson);
        JsonDocument
            .Parse(expectedJson)
            .RootElement[0]
            .GetProperty("k1")
            .GetString()
            .Should()
            .Be("O'Brien \"Q\" Zoë");

        for (var index = 0; index < cases.Length; index++)
        {
            command
                .CommandText.Should()
                .Contain(
                    $"k{index + 1} {cases[index].WithType} '$.k{index + 1}'",
                    cases[index].Kind.ToString()
                );
        }
    }

    /// <summary>
    /// Every group needs at least one parameter. One that would take a parameter from a later group falls back
    /// to JSON, so the number of groups alone decides whether a request fits into a command.
    /// </summary>
    [Test]
    public void It_builds_at_the_parameter_limit()
    {
        var command = _builder.BuildEmbeddableCommand(
            new NaturalKeyLookupRequest(
                _mappingSet,
                [
                    .. Enumerable
                        .Range(1, MssqlCommandLimits.MaxUserParametersPerCommand)
                        .Select(groupOrdinal =>
                            Group(
                                groupOrdinal,
                                ProbeTarget(_mappingSet, Program),
                                [(long)groupOrdinal, "Career Prep", ProgramTypeUri]
                            )
                        ),
                ]
            )
        );

        command.Parameters.Should().HaveCount(MssqlCommandLimits.MaxUserParametersPerCommand);
        command.Parameters.Should().OnlyContain(parameter => parameter.Name.EndsWith("_keys"));
    }

    [Test]
    public void It_rejects_one_group_past_the_parameter_limit_before_building()
    {
        var act = () =>
            _builder.BuildCommand(SchoolGroups(MssqlCommandLimits.MaxUserParametersPerCommand + 1));

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "SQL Server natural-key lookup requires 2099 parameters*2098-parameter command limit*"
            );
    }

    private NaturalKeyLookupRequest SchoolGroups(int groupCount) =>
        new(
            _mappingSet,
            [
                .. Enumerable
                    .Range(1, groupCount)
                    .Select(groupOrdinal =>
                        Group(groupOrdinal, ProbeTarget(_mappingSet, School), [(long)groupOrdinal])
                    ),
            ]
        );

    private static NaturalKeyLookupGroup Group(
        int groupOrdinal,
        NaturalKeyLookupTarget target,
        IReadOnlyList<object> keyValues
    ) => new(groupOrdinal, target, [new NaturalKeyLookupEntry(keyValues)]);

    private static NaturalKeyLookupRequest WithTwoEntriesPerGroup(NaturalKeyLookupRequest request) =>
        request with
        {
            Groups =
            [
                .. request.Groups.Select(group =>
                    group with
                    {
                        Entries = [group.Entries[0], group.Entries[0]],
                    }
                ),
            ],
        };

    private static SqlParameter Declare(RelationalParameter parameter)
    {
        SqlParameter sqlParameter = new() { ParameterName = parameter.Name, Value = parameter.Value };
        parameter.ConfigureParameter!(sqlParameter);

        return sqlParameter;
    }

    private static void AssertUnboundedNVarChar(RelationalParameter parameter)
    {
        var sqlParameter = Declare(parameter);

        sqlParameter.SqlDbType.Should().Be(SqlDbType.NVarChar);
        sqlParameter.Size.Should().Be(-1);
    }

    private static IReadOnlyList<string> SplitStatements(string commandText) =>
        [
            .. commandText
                .Split(StatementSeparator)
                .Select(statement => statement.EndsWith(';') ? statement : statement + ";"),
        ];
}
