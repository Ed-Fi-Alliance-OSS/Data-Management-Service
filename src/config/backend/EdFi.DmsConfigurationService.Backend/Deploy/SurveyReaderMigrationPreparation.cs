// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using EdFi.DmsConfigurationService.Claims;

namespace EdFi.DmsConfigurationService.Backend.Deploy;

/// <summary>
/// Classifies the locked hierarchy with the same resource-name comparison as DMS. The numbered
/// SQL script retains patching, validation, commit/rollback, diagnostics and its journal identity.
/// </summary>
public static class SurveyReaderMigrationPreparation
{
    public const string ScriptFileName = "0043_Add_APIPublisherReader_Survey_Reads.sql";

    public static void Prepare(Func<IDbCommand> commandFactory, string lockAndReadSql, string namesSql)
    {
        using IDbCommand command = commandFactory();
        try
        {
            command.CommandText = lockAndReadSql;
            object? stored = command.ExecuteScalar();
            JsonNode? hierarchy = null;
            JsonArray? catalog = null;
            try
            {
                if (stored is string json)
                {
                    JsonNode? document = JsonNode.Parse(json);
                    if (document is JsonObject envelope)
                    {
                        catalog = envelope["claimSets"] as JsonArray;
                        if (
                            envelope["hierarchy"] is JsonValue value
                            && value.TryGetValue(out string? storedHierarchy)
                        )
                        {
                            hierarchy = JsonNode.Parse(storedHierarchy);
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // The numbered script reports invalid stored JSON using its existing diagnostic.
            }

            Dictionary<string, string> names = new(StringComparer.Ordinal);
            CollectNames(hierarchy, names);
            Dictionary<string, string> actions = new(StringComparer.Ordinal)
            {
                ["Read"] = "Read",
                ["ReadChanges"] = "ReadChanges",
            };
            CollectActionNames(hierarchy, actions);
            var extensionChanges = hierarchy is null
                ? null
                : SurveyReaderPolicy.ExtensionPolicyChanges(hierarchy);
            command.CommandText = namesSql;
            AddParameter(
                command,
                "names",
                JsonSerializer.Serialize(names.Select(n => new { name = n.Key, canonical = n.Value }))
            );
            AddParameter(
                command,
                "actionNames",
                JsonSerializer.Serialize(actions.Select(a => new { name = a.Key, canonical = a.Value }))
            );
            AddParameter(
                command,
                "extensionChanges",
                JsonSerializer.Serialize(
                    (extensionChanges ?? []).Select(p => new
                    {
                        path = p,
                        jsonPath = "$[" + string.Join("].claims[", p.Where(s => s != "claims")) + "]",
                    })
                )
            );
            AddParameter(command, "extensionPolicyChecked", extensionChanges is not null);
            AddParameter(
                command,
                "readerIdentityCount",
                catalog?.Count(c =>
                    c?["name"] is JsonValue name
                    && name.TryGetValue(out string? text)
                    && SurveyReaderPolicy.IsDmsReaderName(text)
                )
                    ?? 0
            );
            AddParameter(
                command,
                "alreadyCorrect",
                hierarchy is JsonArray && SurveyReaderPolicy.HasRequiredAccess(hierarchy)
            );
            command.ExecuteNonQuery();
        }
        catch (Exception preparationException)
        {
            try
            {
                command.Parameters.Clear();
                command.CommandText = "ROLLBACK;";
                command.ExecuteNonQuery();
            }
            catch (Exception rollbackException)
            {
                // Cleanup is best effort. In particular, SQL Server may already have aborted
                // the transaction. Keep the preparation error as the primary failure.
                preparationException.Data["SurveyReaderMigrationRollbackFailureType"] = rollbackException
                    .GetType()
                    .Name;
            }
            throw;
        }
    }

    private static void AddParameter(IDbCommand command, string name, object value)
    {
        IDbDataParameter parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static void CollectNames(JsonNode? nodes, Dictionary<string, string> names)
    {
        if (nodes is not JsonArray claims)
        {
            return;
        }
        foreach (JsonNode? node in claims)
        {
            if (node is not JsonObject claim)
            {
                continue;
            }
            if (
                claim["name"] is JsonValue value
                && value.TryGetValue(out string? name)
                && SurveyReaderPolicy.CanonicalResourceName(name) is string canonical
            )
            {
                names[name] = canonical;
            }
            CollectNames(claim["claims"], names);
        }
    }

    private static void CollectActionNames(JsonNode? node, Dictionary<string, string> actions)
    {
        if (node is JsonObject obj)
        {
            if (
                obj["name"] is JsonValue value
                && value.TryGetValue(out string? name)
                && SurveyReaderPolicy.CanonicalActionName(name) is string canonical
            )
            {
                actions[name] = canonical;
            }
            foreach (var property in obj)
            {
                CollectActionNames(property.Value, actions);
            }
        }
        else if (node is JsonArray array)
        {
            foreach (JsonNode? child in array)
            {
                CollectActionNames(child, actions);
            }
        }
    }
}
