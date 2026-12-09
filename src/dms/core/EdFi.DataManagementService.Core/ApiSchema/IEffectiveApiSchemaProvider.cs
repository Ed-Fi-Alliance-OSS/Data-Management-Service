// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Core.External.Model;

namespace EdFi.DataManagementService.Core.ApiSchema;

/// <summary>
/// Provides access to the effective (merged) API schema documents built at startup.
/// The effective schema is the result of merging core API schemas with extension schemas.
/// </summary>
internal interface IEffectiveApiSchemaProvider
{
    /// <summary>
    /// Gets the merged API schema documents containing core and extension data.
    /// This is built once at startup and remains stable for the lifetime of the process.
    /// </summary>
    ApiSchemaDocuments Documents { get; }

    /// <summary>
    /// Gets the shared write property names for the resource resolved by endpoint validation.
    /// </summary>
    SchemaNameLookup GetSchemaNameLookup(ProjectName projectName, ResourceName resourceName);

    /// <summary>
    /// Gets whether the effective schema has been initialized.
    /// </summary>
    bool IsInitialized { get; }

    /// <summary>
    /// Initializes the effective schema from the provided schema nodes.
    /// This should be called once during application startup.
    /// </summary>
    /// <param name="apiSchemaNodes">The normalized schema nodes from the schema provider.</param>
    /// <exception cref="InvalidOperationException">Thrown if already initialized.</exception>
    void Initialize(ApiSchemaDocumentNodes apiSchemaNodes);
}
