// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Model;
using Json.Schema;

namespace EdFi.DataManagementService.Core.Validation;

/// <summary>
/// Provides caching for compiled JSON Schemas keyed by resource and method.
/// </summary>
internal interface ICompiledSchemaCache
{
    /// <summary>
    /// Retrieves a compiled schema from the cache or adds it using the provided factory.
    /// </summary>
    /// <param name="projectName">The resource's project.</param>
    /// <param name="resourceName">The resource.</param>
    /// <param name="method">The request method whose schema is compiled.</param>
    /// <param name="variantKey">
    /// Distinguishes a schema adjusted for a writable profile from the resource's own schema,
    /// which uses <see cref="CompiledSchemaVariant.Base"/>. It describes the adjustment itself,
    /// so a changed profile never reuses a stale schema.
    /// </param>
    /// <param name="schemaFactory">Compiles the schema on a cache miss.</param>
    JsonSchema GetOrAdd(
        ProjectName projectName,
        ResourceName resourceName,
        RequestMethod method,
        string variantKey,
        Func<JsonSchema> schemaFactory
    );

    /// <summary>
    /// Pre-compiles schemas for the supplied documents.
    /// </summary>
    void Prime(ApiSchemaDocuments documents);
}

/// <summary>
/// Well-known compiled schema variant keys.
/// </summary>
internal static class CompiledSchemaVariant
{
    /// <summary>
    /// The resource's own request schema, with no profile adjustment.
    /// </summary>
    public const string Base = "";
}
