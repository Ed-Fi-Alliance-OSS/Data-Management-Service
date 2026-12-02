// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.Profile;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Profile;

[TestFixture]
public class Given_ProfileSchemaKind
{
    [TestCase("""{ "type": "object" }""", true, false)]
    [TestCase("""{ "type": "array", "items": {} }""", false, true)]
    [TestCase("""{ "type": "string" }""", false, false)]
    [TestCase("""{ "properties": {} }""", true, false)]
    [TestCase("""{ "items": { "properties": {} } }""", false, true)]
    [TestCase("""{ "type": "string", "properties": {} }""", false, false)]
    [TestCase("""{ }""", false, false)]
    public void It_classifies_the_schema_as_the_relational_compiler_does(
        string schema,
        bool isObject,
        bool isArray
    )
    {
        JsonObject node = JsonNode.Parse(schema)!.AsObject();

        ProfileSchemaKind.IsObject(node).Should().Be(isObject);
        ProfileSchemaKind.IsArray(node).Should().Be(isArray);
    }
}
