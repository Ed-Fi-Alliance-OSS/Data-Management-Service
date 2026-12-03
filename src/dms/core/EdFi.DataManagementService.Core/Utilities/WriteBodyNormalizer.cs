// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.ApiSchema;

namespace EdFi.DataManagementService.Core.Utilities;

internal static class WriteBodyNormalizer
{
    /// <summary>Normalizes known property names in place after duplicate checking.</summary>
    public static void Normalize(JsonNode? body, SchemaNameLookup lookup)
    {
        if (body is JsonObject)
        {
            NormalizeNode(body, lookup);
        }
    }

    private static void NormalizeNode(JsonNode? node, SchemaNameLookup lookup)
    {
        switch (node)
        {
            case JsonObject obj when lookup.Properties.Count > 0:
                for (int i = 0; i < obj.Count; i++)
                {
                    var (name, value) = obj.GetAt(i);
                    if (!lookup.Properties.TryGetValue(name, out var property))
                    {
                        continue;
                    }

                    if (name != property.CanonicalName)
                    {
                        obj.SetAt(i, property.CanonicalName, value);
                    }

                    NormalizeNode(value, property.Value);
                }
                break;

            case JsonArray array when lookup.Items is { } items:
                for (int i = 0; i < array.Count; i++)
                {
                    NormalizeNode(array[i], items);
                }
                break;
        }
    }
}
