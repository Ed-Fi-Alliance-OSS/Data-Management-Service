// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

namespace EdFi.DataManagementService.Tests.Integration.Fixtures;

/// <summary>
/// Resolved test-time context for a fixture: where its ApiSchema lives on disk,
/// where its test-owned profile XML catalog lives, and the qualified resource names
/// the fake claim-set provider must grant CRUD on.
/// </summary>
public sealed record FixtureContext(
    FixtureKey Key,
    string ApiSchemaDirectory,
    string ProfileXmlDirectory,
    IReadOnlyList<QualifiedResourceName> Resources
);

/// <summary>
/// A project-qualified resource name used to build resource-claim URIs for the fake
/// claim-set provider. As in Core, the claim URI uses the project endpoint name, which can
/// differ from the lowercased project name (for example <c>sample-student-transcript</c> for
/// <c>SampleStudentTranscript</c>), and the resource name is matched case-insensitively.
/// </summary>
public readonly record struct QualifiedResourceName(
    string ProjectName,
    string ResourceName,
    string ProjectEndpointName
);

/// <summary>
/// Identifies a known integration-test fixture. Each value maps to an on-disk
/// ApiSchema directory and the resource set the fake claim-set provider exposes.
/// </summary>
public enum FixtureKey
{
    FocusedStableKeyUpdateSemantics,
    ProfileRootOnlyMerge,
    DescriptorRuntime,
    CompactDescriptorResources,
    ProfileSeparateTableMerge,
    ProfileNestedAndRootExtensionChildren,
    ProfileCollectionAlignedExtension,
    ProfileCollectionAlignedExtensionHiddenDescendant,
    ProfileCollectionReferenceAndDescriptorKeyed,
    InlinedCommonExtension,
    AuthorizationQuery,
    AuthoritativeDs52,
    AuthoritativeDs52Tpdm,
    AuthoritativeDs52Sample,
    CursorPartitionContract,
    SchemaRestampSource,
    SchemaRestampTarget,
}
