// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.ApiSchema;

namespace EdFi.DataManagementService.Core.Profile;

/// <summary>The kind of member a <c>Property</c> rule names, as <see cref="ProfileStructuralMembers"/> sees it.</summary>
internal enum ProfileStructuralKind
{
    /// <summary>
    /// A scalar, a descriptor, a reference object, the <c>_ext</c> wrapper, or a member the schema
    /// does not declare.
    /// </summary>
    None,

    /// <summary>
    /// An array with an item schema, whatever its items: an array of scalar items, such as
    /// descriptor URIs, is a collection too, as in scope discovery.
    /// </summary>
    Collection,

    /// <summary>An object that is not a reference object.</summary>
    Object,
}

/// <summary>
/// Tells which members a <c>Property</c> rule names as a whole structure: a collection, or an
/// embedded object. As in the ODS/API, an ExcludeOnly rule that lists such a member excludes it in
/// full, and an IncludeOnly rule cannot include one by <c>Property</c>. A reference object, such
/// as <c>schoolReference</c>, is a property in a profile, so it is not a structure here.
/// </summary>
internal static class ProfileStructuralMembers
{
    /// <summary>
    /// The wrapper of a resource's extension namespaces. Validation rejects any rule that names it,
    /// so it is never a structure here.
    /// </summary>
    private const string ExtensionWrapperName = "_ext";

    /// <summary>
    /// Returns the JSON paths of the reference objects in a resource, such as
    /// <c>$.schoolReference</c>, <c>$.classPeriods[*].classPeriodReference</c> or
    /// <c>$._ext.sample.programReference</c>: the parent of each reference JSON path of each
    /// document reference in the resource's <c>documentPathsMapping</c>. A descriptor is a scalar,
    /// so it adds no path. A resource without <c>documentPathsMapping</c> has none.
    /// </summary>
    public static IReadOnlySet<string> ReferenceObjectPaths(JsonNode resourceSchemaNode)
    {
        if (resourceSchemaNode["documentPathsMapping"] is null)
        {
            return new HashSet<string>();
        }

        return new ResourceSchema(resourceSchemaNode)
            .DocumentPaths.Where(documentPath => documentPath.IsReference && !documentPath.IsDescriptor)
            .SelectMany(documentPath => documentPath.ReferenceJsonPathsElements)
            .Select(element => element.ReferenceJsonPath.Value)
            .Where(referenceJsonPath => referenceJsonPath.Contains('.'))
            .Select(referenceJsonPath => referenceJsonPath[..referenceJsonPath.LastIndexOf('.')])
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Classifies the member <paramref name="memberName"/> of <paramref name="schemaProperties"/>,
    /// found at <paramref name="memberPath"/>, written in the form of
    /// <paramref name="referenceObjectPaths"/>. An array with an item schema is a collection, as in
    /// scope discovery, and an object is an embedded object unless its path is a reference object
    /// path or it is the <c>_ext</c> wrapper.
    /// </summary>
    public static ProfileStructuralKind KindOf(
        JsonObject? schemaProperties,
        string memberName,
        string memberPath,
        IReadOnlySet<string> referenceObjectPaths
    )
    {
        if (
            memberName == ExtensionWrapperName
            || schemaProperties?[memberName] is not JsonObject memberSchema
        )
        {
            return ProfileStructuralKind.None;
        }

        if (ProfileSchemaKind.IsArray(memberSchema))
        {
            return memberSchema["items"] is JsonObject
                ? ProfileStructuralKind.Collection
                : ProfileStructuralKind.None;
        }

        return ProfileSchemaKind.IsObject(memberSchema) && !referenceObjectPaths.Contains(memberPath)
            ? ProfileStructuralKind.Object
            : ProfileStructuralKind.None;
    }
}
