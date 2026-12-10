// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json;
using EdFi.DmsConfigurationService.DataModel;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace EdFi.DmsConfigurationService.Upgrade811;

internal enum DatabaseProvider
{
    Postgresql,
    Mssql,
}

// A class keeps the connection string out of generated record ToString() output.
internal sealed class DatabaseSelection(
    string label,
    DatabaseProvider provider,
    string connectionString,
    string? schemaSet = null
)
{
    public string Label { get; } = label;
    public DatabaseProvider Provider { get; } = provider;
    public string ConnectionString { get; } = connectionString;

    // Only DMS primaries have a schema set.
    public string? SchemaSet { get; } = schemaSet;
}

internal sealed record UpgradeSelection(DatabaseSelection Cms, IReadOnlyList<DatabaseSelection> Primaries)
{
    private sealed record Settings(DatabaseSettings Cms, PrimarySettings?[] Primaries);

    private record DatabaseSettings(
        string Label,
        string Provider,
        string ConnectionStringEnvironmentVariable
    );

    private sealed record PrimarySettings(
        string Label,
        string Provider,
        string ConnectionStringEnvironmentVariable,
        string SchemaSet
    ) : DatabaseSettings(Label, Provider, ConnectionStringEnvironmentVariable);

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Strict)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    internal static UpgradeSelection Load(string path)
    {
        using var stream = File.OpenRead(path);
        var settings = JsonSerializer.Deserialize<Settings>(stream, _json)
            ?? throw new InvalidDataException("Expected a settings object with cms and primaries.");
        var cms = Resolve(settings.Cms, "CMS");
        var labelPositions = new Dictionary<string, string>(StringComparer.Ordinal) { [cms.Label] = "CMS" };
        var primaries = new List<DatabaseSelection>(settings.Primaries.Length);

        for (int i = 0; i < settings.Primaries.Length; i++)
        {
            var entry = settings.Primaries[i];
            var position = $"DMS primary {i + 1}";
            if (entry is null || string.IsNullOrWhiteSpace(entry.SchemaSet))
            {
                throw new InvalidDataException($"{position} requires a schemaSet.");
            }

            var primary = Resolve(entry, position, entry.SchemaSet);
            if (!labelPositions.TryAdd(primary.Label, position))
            {
                throw new InvalidDataException(
                    $"{labelPositions[primary.Label]} and {position} have the same display label. Give each database a distinct label."
                );
            }
            primaries.Add(primary);
        }

        return new UpgradeSelection(cms, primaries);
    }

    private static DatabaseSelection Resolve(
        DatabaseSettings settings,
        string position,
        string? schemaSet = null
    )
    {
        var label = LoggingUtility.SanitizeForLog(settings.Label).Trim();
        if (label.Length == 0)
        {
            throw new InvalidDataException($"{position} requires a database label.");
        }

        var provider = settings.Provider switch
        {
            "postgresql" => DatabaseProvider.Postgresql,
            "mssql" => DatabaseProvider.Mssql,
            _ => throw new InvalidDataException($"{position} requires a provider of postgresql or mssql."),
        };

        var variable = settings.ConnectionStringEnvironmentVariable;
        if (string.IsNullOrWhiteSpace(variable) || variable.IndexOfAny(['=', '\0']) >= 0)
        {
            throw new InvalidDataException(
                $"{position} requires a connection string environment variable name."
            );
        }

        var connection = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(connection))
        {
            throw new InvalidDataException(
                $"{position} connection string environment variable is unset or empty."
            );
        }

        bool hasTarget;
        try
        {
            if (provider == DatabaseProvider.Postgresql)
            {
                var builder = new NpgsqlConnectionStringBuilder(connection);
                hasTarget =
                    !string.IsNullOrWhiteSpace(builder.Host) && !string.IsNullOrWhiteSpace(builder.Database);
            }
            else
            {
                var builder = new SqlConnectionStringBuilder(connection);
                if (!string.IsNullOrEmpty(builder.AttachDBFilename))
                {
                    throw new InvalidDataException(
                        $"{position} must connect to an existing database without attaching a file."
                    );
                }
                hasTarget =
                    !string.IsNullOrWhiteSpace(builder.DataSource)
                    && !string.IsNullOrWhiteSpace(builder.InitialCatalog);
            }
        }
        catch (Exception ex)
            when (ex is ArgumentException or FormatException or OverflowException or NotSupportedException)
        {
            throw new InvalidDataException($"{position} connection string is invalid for its provider.");
        }

        if (!hasTarget)
        {
            throw new InvalidDataException(
                $"{position} connection string must specify a server and database."
            );
        }

        return new DatabaseSelection(label, provider, connection, schemaSet);
    }
}
