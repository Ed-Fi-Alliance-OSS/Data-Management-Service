// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.Profile;

namespace EdFi.DataManagementService.Core.Tests.Unit.Profile;

/// <summary>
/// Collection item keys for validation tests whose API schema is too small to compile a relational
/// model. Every resource the schema defines has an entry, so none is missing from the model, and
/// its collection items have only the keys a test gives, written as profile paths such as
/// <c>$.addresses[].city</c>.
/// </summary>
internal static class TestProfileCollectionItemKeys
{
    public static ProfileCollectionItemKeys For(
        IEffectiveApiSchemaProvider effectiveApiSchemaProvider,
        params (string ResourceName, string KeyPath)[] keyPaths
    ) => For(effectiveApiSchemaProvider.Documents, keyPaths);

    public static ProfileCollectionItemKeys For(
        ApiSchemaDocuments apiSchemaDocuments,
        params (string ResourceName, string KeyPath)[] keyPaths
    )
    {
        Dictionary<QualifiedResourceName, IReadOnlyList<CollectionItemKeyPath>> keysByResource = [];

        foreach (
            ProjectSchema projectSchema in new[] { apiSchemaDocuments.GetCoreProjectSchema() }.Concat(
                apiSchemaDocuments.GetExtensionProjectSchemas()
            )
        )
        {
            foreach (var resourceNode in projectSchema.GetAllResourceSchemaNodes())
            {
                string resourceName = resourceNode["resourceName"]!.GetValue<string>();
                keysByResource.TryAdd(
                    new QualifiedResourceName(projectSchema.ProjectName.Value, resourceName),
                    [
                        .. keyPaths
                            .Where(key => key.ResourceName == resourceName)
                            .Select(key => new CollectionItemKeyPath(
                                key.KeyPath[..(key.KeyPath.LastIndexOf("[].", StringComparison.Ordinal) + 3)],
                                key.KeyPath
                            )),
                    ]
                );
            }
        }

        return ProfileCollectionItemKeys.From(keysByResource);
    }
}
