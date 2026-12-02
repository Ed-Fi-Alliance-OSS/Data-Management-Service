// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;

namespace EdFi.DataManagementService.Core.Profile;

/// <summary>
/// Classifies a resource schema node as an object or an array the way the relational model compiler
/// does: an explicit <c>type</c> decides, and without one a node with <c>items</c> is an array and a
/// node with <c>properties</c> is an object.
/// </summary>
internal static class ProfileSchemaKind
{
    public static bool IsObject(JsonObject schema) =>
        TypeOf(schema) is string type
            ? type == "object"
            : !schema.ContainsKey("items") && schema.ContainsKey("properties");

    public static bool IsArray(JsonObject schema) =>
        TypeOf(schema) is string type ? type == "array" : schema.ContainsKey("items");

    private static string? TypeOf(JsonObject schema) =>
        schema["type"] is JsonValue value && value.TryGetValue(out string? type) ? type : null;
}
