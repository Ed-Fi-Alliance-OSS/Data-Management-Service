// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace EdFi.DmsConfigurationService.Upgrade811;

internal enum MssqlCacheTarget
{
    [JsonStringEnumMemberName("v1")]
    Legacy,

    [JsonStringEnumMemberName("v2")]
    NativeJson,
}

internal sealed record DmsCdcWorker(string Image, bool MssqlNativeDocumentCache);

internal sealed record DmsSchoolYearRange(int Start, int End);

internal sealed record DmsSchemaComponent(
    string ProjectEndpointName,
    string ProjectName,
    string ProjectVersion,
    bool IsExtensionProject
);

internal sealed record DmsSchemaSet(
    string SourceEffectiveSchemaHash,
    string TargetEffectiveSchemaHash,
    string ApiSchemaFormatVersion,
    int ResourceKeyCount,
    string ResourceKeySeedHash,
    IReadOnlyList<DmsSchemaComponent> SchemaComponents,
    string? IndexInventory = null,
    short? SchoolYearResourceKeyId = null
)
{
    internal DmsIndexChanges? LoadIndexChanges(DatabaseProvider provider)
    {
        if (IndexInventory is null)
        {
            return null;
        }
        string dialect = provider == DatabaseProvider.Postgresql ? "pgsql" : "mssql";
        using var stream = typeof(DmsReleaseInventory).Assembly.GetManifestResourceStream(
            $"Upgrade811.Indexes.{IndexInventory}.{dialect}.json"
        ) ?? throw new InvalidDataException("The selected index inventory is missing.");
        return JsonSerializer.Deserialize<DmsIndexChanges>(stream, DmsReleaseInventory.JsonOptions)
            ?? throw new InvalidDataException("The selected index inventory is empty.");
    }
}

internal sealed record DmsReleaseInventory(
    string RelationalMappingVersion,
    MssqlCacheTarget MssqlCacheTarget,
    DmsCdcWorker CdcWorker,
    IReadOnlyDictionary<string, DmsSchemaSet> SchemaSets,
    DmsSchoolYearRange? SchoolYears = null
)
{
    internal static JsonSerializerOptions JsonOptions { get; } =
        new(JsonSerializerDefaults.Strict)
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter<MssqlCacheTarget>(allowIntegerValues: false) },
        };

    internal static DmsReleaseInventory Load()
    {
        using var stream = typeof(DmsReleaseInventory).Assembly.GetManifestResourceStream(
            "Upgrade811.DmsReleaseInventory.json"
        ) ?? throw new InvalidDataException("The DMS release inventory is missing.");
        return Read(stream);
    }

    internal static DmsReleaseInventory Read(Stream stream) =>
        JsonSerializer.Deserialize<DmsReleaseInventory>(stream, JsonOptions)
        ?? throw new InvalidDataException("The DMS release inventory is empty.");
}
