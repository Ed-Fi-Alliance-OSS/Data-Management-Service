// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.Utilities;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Utilities;

[TestFixture]
public class Given_A_Write_Body_Normalizer
{
    private static readonly SchemaNameLookup _lookup = SchemaNameLookup.Build(
        new("Ed-Fi"),
        new("StudentSectionAttendanceEvent"),
        JsonNode.Parse(
            """
            { "properties": {
              "classPeriods": { "type": "array", "items": { "properties": {
                "classPeriodReference": { "properties": { "classPeriodName": {} } },
                "_ext": { "properties": { "sample": { "properties": { "itemCode": {} } } } }
              }}},
              "_ext": { "type": "object", "properties": { "sample": { "properties": { "rootCode": {} } } } }
            }}
            """
        )!
    );

    private const string CanonicalBody = """
        {
          "classPeriods": [
            { "classPeriodReference": { "classPeriodName": "Morning" }, "_ext": { "sample": { "itemCode": 12 } } },
            { "classPeriodReference": { "classPeriodName": "Afternoon" } }
          ],
          "_ext": { "sample": { "rootCode": null } },
          "UnKnOwN": { "CLASSPERIODS": [{ "CLASSPERIODREFERENCE": false }] }
        }
        """;

    [Test]
    public void It_normalizes_known_names_in_place_and_preserves_values_and_unknown_subtrees()
    {
        var body = JsonNode.Parse(
            """
            {
              "CLASSPERIODS": [
                { "ClassPeriodReference": { "CLASSPERIODNAME": "Morning" }, "_EXT": { "SAMPLE": { "ITEMCODE": 12 } } },
                { "classPeriodReference": { "ClassPeriodName": "Afternoon" } }
              ],
              "_Ext": { "Sample": { "ROOTCODE": null } },
              "UnKnOwN": { "CLASSPERIODS": [{ "CLASSPERIODREFERENCE": false }] }
            }
            """
        )!;
        var classPeriods = body["CLASSPERIODS"];

        WriteBodyNormalizer.Normalize(body, _lookup);

        JsonNode.DeepEquals(body, JsonNode.Parse(CanonicalBody)).Should().BeTrue();
        body["classPeriods"].Should().BeSameAs(classPeriods);
    }

    [Test]
    public void It_reuses_the_root_and_children_of_a_canonical_body()
    {
        var body = JsonNode.Parse(CanonicalBody)!;
        var classPeriods = body["classPeriods"]!;
        var firstItem = classPeriods[0]!;
        var reference = firstItem["classPeriodReference"]!;
        var name = reference["classPeriodName"];

        WriteBodyNormalizer.Normalize(body, _lookup);

        classPeriods.Parent.Should().BeSameAs(body);
        body["classPeriods"].Should().BeSameAs(classPeriods);
        classPeriods[0].Should().BeSameAs(firstItem);
        firstItem["classPeriodReference"].Should().BeSameAs(reference);
        reference["classPeriodName"].Should().BeSameAs(name);
        JsonNode.DeepEquals(body, JsonNode.Parse(CanonicalBody)).Should().BeTrue();
    }

    [TestCase(
        """{"CLASSPERIODS":{"CLASSPERIODREFERENCE":1}}""",
        """{"classPeriods":{"CLASSPERIODREFERENCE":1}}"""
    )]
    [TestCase("""{"_EXT":[{"SAMPLE":true}]}""", """{"_ext":[{"SAMPLE":true}]}""")]
    [TestCase("""{"ID":false}""", """{"id":false}""")]
    public void It_keeps_wrong_type_values_under_the_canonical_name(string submitted, string expected)
    {
        var body = JsonNode.Parse(submitted);

        WriteBodyNormalizer.Normalize(body, _lookup);

        JsonNode.DeepEquals(body, JsonNode.Parse(expected)).Should().BeTrue();
    }

    [TestCase("""[{"ID":1}]""")]
    [TestCase("42")]
    [TestCase("null")]
    public void It_leaves_non_object_roots_for_document_validation(string submitted)
    {
        var body = JsonNode.Parse(submitted);

        WriteBodyNormalizer.Normalize(body, _lookup);

        JsonNode.DeepEquals(body, JsonNode.Parse(submitted)).Should().BeTrue();
    }
}
