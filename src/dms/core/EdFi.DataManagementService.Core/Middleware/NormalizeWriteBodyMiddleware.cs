// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.Pipeline;
using EdFi.DataManagementService.Core.Utilities;

namespace EdFi.DataManagementService.Core.Middleware;

internal class NormalizeWriteBodyMiddleware(IEffectiveApiSchemaProvider effectiveApiSchemaProvider)
    : IPipelineStep
{
    public Task Execute(RequestInfo requestInfo, Func<Task> next)
    {
        var lookup = effectiveApiSchemaProvider.GetSchemaNameLookup(
            requestInfo.ProjectSchema.ProjectName,
            requestInfo.ResourceSchema.ResourceName
        );
        WriteBodyNormalizer.Normalize(requestInfo.ParsedBody, lookup);
        return next();
    }
}
