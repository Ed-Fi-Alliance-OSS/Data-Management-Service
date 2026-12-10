// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.External.Model;

namespace EdFi.DataManagementService.Core.Profile;

/// <summary>
/// The project schema, and the resource schema in it, that a profile's <c>Resource</c> element
/// names.
/// </summary>
internal sealed record ProfileResourceBinding(ProjectSchema ProjectSchema, JsonNode ResourceSchemaNode)
{
    /// <summary>The project a loaded profile records for the resource.</summary>
    public ProfileResourceProject Project =>
        new(ProjectSchema.ProjectName.Value, ProjectSchema.ProjectEndpointName.Value);
}

/// <summary>
/// Binds each <c>Resource</c> element of a profile to the one resource of the API schema it names,
/// so the profile catalog validates, canonicalizes and completes the rules against that resource,
/// and a request applies them only on that resource's endpoints.
/// </summary>
/// <remarks>
/// <para>
/// As in the ODS/API (<c>ProfileResourceModel</c>), a <c>logicalSchema</c> attribute names the
/// project of the resource, matched to the project's name ignoring case, such as <c>Sample</c>. An
/// element without one names the core resource. DMS also binds such an element to a resource of an
/// extension project when the core project has no resource of that name and exactly one extension
/// project has, as it did before it read the attribute; when several have, the element must give
/// its <c>logicalSchema</c>. A resource extension, such as the Sample fragment of the core School,
/// is part of the core resource it extends, so it is never bound.
/// </para>
/// <para>
/// Binding is deterministic, so the catalog's validation, canonicalization and key inclusion each
/// bind the same element to the same resource.
/// </para>
/// </remarks>
internal static class ProfileResourceBinder
{
    /// <summary>
    /// Returns the resource <paramref name="resourceProfile"/> names, or null when it names none.
    /// </summary>
    public static ProfileResourceBinding? Bind(
        ResourceProfile resourceProfile,
        ApiSchemaDocuments apiSchemaDocuments
    ) => Bind(resourceProfile, apiSchemaDocuments, out _);

    /// <summary>
    /// Returns the resource <paramref name="resourceProfile"/> names, or null with the reason it
    /// names none.
    /// </summary>
    public static ProfileResourceBinding? Bind(
        ResourceProfile resourceProfile,
        ApiSchemaDocuments apiSchemaDocuments,
        out string failure
    )
    {
        failure = string.Empty;
        var resourceName = new ResourceName(resourceProfile.ResourceName);

        if (resourceProfile.LogicalSchema is string logicalSchema)
        {
            ProjectSchema? projectSchema = Array.Find(apiSchemaDocuments.GetAllProjectSchemas(), project =>
                project.ProjectName.Value.Equals(logicalSchema, StringComparison.OrdinalIgnoreCase)
            );
            if (projectSchema is null)
            {
                failure =
                    $"Resource '{resourceProfile.ResourceName}' names logical schema '{logicalSchema}', which is not a project of the API schema.";
                return null;
            }

            if (StandaloneResource(projectSchema, resourceName) is JsonNode qualifiedNode)
            {
                return new ProfileResourceBinding(projectSchema, qualifiedNode);
            }

            failure =
                $"Resource '{resourceProfile.ResourceName}' does not exist in the '{projectSchema.ProjectName.Value}' project of the API schema.";
            return null;
        }

        ProjectSchema coreProjectSchema = apiSchemaDocuments.GetCoreProjectSchema();
        if (StandaloneResource(coreProjectSchema, resourceName) is JsonNode coreNode)
        {
            return new ProfileResourceBinding(coreProjectSchema, coreNode);
        }

        ProfileResourceBinding[] extensionBindings =
        [
            .. apiSchemaDocuments
                .GetExtensionProjectSchemas()
                .Select(project =>
                    StandaloneResource(project, resourceName) is JsonNode node
                        ? new ProfileResourceBinding(project, node)
                        : null
                )
                .OfType<ProfileResourceBinding>(),
        ];

        switch (extensionBindings.Length)
        {
            case 1:
                return extensionBindings[0];
            case 0:
                failure = $"Resource '{resourceProfile.ResourceName}' does not exist in the API schema.";
                return null;
            default:
                failure =
                    $"Resource '{resourceProfile.ResourceName}' exists in more than one extension project ({string.Join(", ", extensionBindings.Select(binding => $"'{binding.ProjectSchema.ProjectName.Value}'"))}), so it must give the logicalSchema of the one it names.";
                return null;
        }
    }

    /// <summary>
    /// Returns a copy of <paramref name="definition"/> whose resources each record the project of the
    /// resource they name. A resource that names none is left as it is: validation rejects a profile
    /// that holds one.
    /// </summary>
    public static ProfileDefinition RecordProjects(
        ProfileDefinition definition,
        ApiSchemaDocuments apiSchemaDocuments
    ) =>
        definition with
        {
            Resources =
            [
                .. definition.Resources.Select(resourceProfile =>
                    Bind(resourceProfile, apiSchemaDocuments) is ProfileResourceBinding binding
                        ? resourceProfile with
                        {
                            Project = binding.Project,
                        }
                        : resourceProfile
                ),
            ],
        };

    private static JsonNode? StandaloneResource(ProjectSchema projectSchema, ResourceName resourceName) =>
        projectSchema.FindResourceSchemaNodeByResourceName(resourceName) is JsonNode node
        && !new ResourceSchema(node).IsResourceExtension
            ? node
            : null;
}
