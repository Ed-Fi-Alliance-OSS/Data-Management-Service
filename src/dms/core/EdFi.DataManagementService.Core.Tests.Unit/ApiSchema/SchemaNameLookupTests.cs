// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.ApiSchema;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.ApiSchema;

[TestFixture]
public class Given_A_Schema_Name_Lookup
{
    [Test]
    public void It_resolves_reference_and_extension_names_at_their_array_item_positions()
    {
        var lookup = SchemaNameLookup.Build(
            new("Ed-Fi"),
            new("School"),
            JsonNode.Parse(
                """
                { "properties": {
                  "addresses": { "type": "array", "items": { "properties": {
                    "schoolReference": { "properties": { "schoolId": {}, "code": {} } },
                    "_ext": { "properties": {
                      "sample": { "properties": { "SchoolID": {}, "code": {}, "Id": {} } }
                    }}
                  }}}
                }}
                """
            )!
        );

        var addresses = lookup.Properties["ADDRESSES"];
        addresses.CanonicalName.Should().Be("addresses");
        addresses.Value.Properties.Should().BeEmpty();
        var item = addresses.Value.Items!;
        var reference = item.Properties["SCHOOLREFERENCE"];
        reference.CanonicalName.Should().Be("schoolReference");
        reference.Value.Properties["SCHOOLID"].CanonicalName.Should().Be("schoolId");
        reference.Value.Properties["CODE"].CanonicalName.Should().Be("code");
        reference.Value.Properties.ContainsKey("id").Should().BeFalse();

        var extension = item.Properties["_EXT"];
        extension.CanonicalName.Should().Be("_ext");
        var project = extension.Value.Properties["SAMPLE"];
        project.CanonicalName.Should().Be("sample");
        project.Value.Properties["SCHOOLID"].CanonicalName.Should().Be("SchoolID");
        project.Value.Properties["CODE"].CanonicalName.Should().Be("code");
        project.Value.Properties["ID"].CanonicalName.Should().Be("Id");
    }

    [Test]
    public void It_resolves_the_reserved_id_and_declared_descriptor_properties_at_the_root()
    {
        var lookup = SchemaNameLookup.Build(
            new("Ed-Fi"),
            new("GradeLevelDescriptor"),
            JsonNode.Parse("""{ "properties": { "shortDescription": { "type": "string" } } }""")!
        );

        lookup.Properties["ID"].CanonicalName.Should().Be("id");
        lookup.Properties["SHORTDESCRIPTION"].CanonicalName.Should().Be("shortDescription");
        lookup.Properties.ContainsKey("unknown").Should().BeFalse();
    }

    [TestCase(
        """{ "properties": { "addresses": { "items": { "properties": { "zipCode": {}, "ZipCode": {} } } } } }""",
        "$.addresses[*]",
        "zipCode",
        "ZipCode"
    )]
    [TestCase("""{ "properties": { "ID": {} } }""", "$", "id", "ID")]
    public void It_identifies_the_resource_object_path_and_both_conflicting_spellings(
        string schema,
        string path,
        string first,
        string second
    )
    {
        Action build = () => SchemaNameLookup.Build(new("Ed-Fi"), new("Contact"), JsonNode.Parse(schema)!);

        var message = build.Should().Throw<InvalidOperationException>().Which.Message;
        message
            .Should()
            .Contain("Ed-Fi/Contact")
            .And.Contain($"'{path}'")
            .And.Contain($"'{first}'")
            .And.Contain($"'{second}'");
    }
}
