// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Frozen;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.External.Model;

namespace EdFi.DataManagementService.Core.ApiSchema;

/// <summary>
/// Canonical property names at one position in a resource's insert schema.
/// Items describes the element position when descending through an array.
/// </summary>
internal sealed class SchemaNameLookup
{
    public readonly record struct Property(string CanonicalName, SchemaNameLookup Value);

    public FrozenDictionary<string, Property> Properties { get; }
    public SchemaNameLookup? Items { get; }

    private static readonly SchemaNameLookup _leaf = new(FrozenDictionary<string, Property>.Empty, null);

    private SchemaNameLookup(FrozenDictionary<string, Property> properties, SchemaNameLookup? items)
    {
        Properties = properties;
        Items = items;
    }

    public static SchemaNameLookup Build(
        ProjectName projectName,
        ResourceName resourceName,
        JsonNode jsonSchemaForInsert
    )
    {
        return BuildNode(jsonSchemaForInsert, "$");

        SchemaNameLookup BuildNode(JsonNode? schema, string path)
        {
            var schemaObject = schema as JsonObject;
            var properties = schemaObject?["properties"]?.AsObject();
            var items = schemaObject?["items"];
            bool isRoot = path == "$";
            if (!isRoot && properties is null && items is null)
            {
                return _leaf;
            }

            Dictionary<string, Property> names = new(StringComparer.OrdinalIgnoreCase);
            if (isRoot)
            {
                names.Add("id", new Property("id", _leaf));
            }

            if (properties is not null)
            {
                foreach (var (name, childSchema) in properties)
                {
                    if (names.TryGetValue(name, out var existing))
                    {
                        throw new InvalidOperationException(
                            $"Ambiguous property names '{existing.CanonicalName}' and '{name}' in "
                                + $"{projectName.Value}/{resourceName.Value} at '{path}'."
                        );
                    }

                    names.Add(name, new Property(name, BuildNode(childSchema, $"{path}.{name}")));
                }
            }

            return new SchemaNameLookup(
                names.ToFrozenDictionary(names.Comparer),
                items is null ? null : BuildNode(items, $"{path}[*]")
            );
        }
    }
}
