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
            try
            {
                if (stored is string json)
                {
                    hierarchy = JsonNode.Parse(json);
                }
            }
            catch (JsonException)
            {
                // The numbered script reports invalid stored JSON using its existing diagnostic.
            }

            Dictionary<string, string> names = new(StringComparer.Ordinal);
            CollectNames(hierarchy, names);
            command.CommandText = namesSql;
            AddParameter(
                command,
                "names",
                JsonSerializer.Serialize(names.Select(n => new { name = n.Key, canonical = n.Value }))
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
}
