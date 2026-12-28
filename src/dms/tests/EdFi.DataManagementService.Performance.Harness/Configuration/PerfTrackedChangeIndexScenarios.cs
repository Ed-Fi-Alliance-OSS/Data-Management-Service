// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;

namespace EdFi.DataManagementService.Performance.Harness.Configuration;

public enum PerfTrackedChangeEndpoint
{
    Deletes,
    KeyChanges,
}

/// <summary>
/// The five measured ChangeVersion windows. <see cref="BothFull"/> and <see cref="BothNarrow"/>
/// compile to the same SQL and differ only in their bound values, so cells must never be
/// deduplicated by SQL text.
/// </summary>
public enum PerfChangeVersionWindow
{
    NoBounds,
    MinOnly,
    MaxOnly,
    BothFull,
    BothNarrow,
}

public enum PerfSubjectCardinality
{
    SingleSubject,
    District,
}

/// <summary>
/// The page and <c>totalCount</c> statements are separate SQL with separate plans, so each is
/// its own measured shape.
/// </summary>
public enum PerfTrackedChangeStatement
{
    Page,
    Count,
}

/// <summary>
/// A measured resource and the single people strategy its cells are authorized with.
/// </summary>
public sealed record PerfTrackedChangeResource(string ResourceName, string AuthorizationStrategyName);

public sealed record PerfReadChangesViewCell(ReadChangesAuthViewKind View, PerfSubjectCardinality Cardinality)
{
    public string Id => $"view-{View}-{Cardinality}";
}

public sealed record PerfTrackedChangeEndpointCell(
    PerfTrackedChangeEndpoint Endpoint,
    PerfTrackedChangeResource Resource,
    PerfChangeVersionWindow Window,
    PerfSubjectCardinality Cardinality
)
{
    public string Id => $"{Endpoint}-{Resource.ResourceName}-{Window}-{Cardinality}";
}

public sealed record PerfTrackedChangeEndpointShape(
    PerfTrackedChangeEndpointCell Cell,
    PerfTrackedChangeStatement Statement
)
{
    public string Id => $"{Cell.Id}-{Statement}";
}

/// <summary>
/// The closed read matrix for the tracked PrimaryAssociation index category (DMS-1357), measured
/// identically for every index variant on every provider. The evidence rules live in
/// <c>22-spike-findings.md</c> § "Tracked-index evidence protocol".
/// </summary>
public static class PerfTrackedChangeIndexScenarios
{
    private const string EdOrgsAndPeople = "RelationshipsWithEdOrgsAndPeopleIncludingDeletes";
    private const string StudentsOnly = "RelationshipsWithStudentsOnlyIncludingDeletes";
    private const string StudentsThroughResponsibility =
        "RelationshipsWithStudentsOnlyThroughResponsibilityIncludingDeletes";

    /// <summary>
    /// The five PrimaryAssociations, then the one resource outside that set. Every strategy is the
    /// DS 5.2 claims default except the responsibility association's: no resource defaults to the
    /// through-responsibility strategy, and this is the association whose tracked rows it reads.
    /// Contact is the outside resource because its default strategy reaches the contact view, which
    /// no PrimaryAssociation's strategy here does.
    /// </summary>
    public static readonly IReadOnlyList<PerfTrackedChangeResource> Resources =
    [
        new("StudentSchoolAssociation", EdOrgsAndPeople),
        new("StudentContactAssociation", StudentsOnly),
        new("StaffEducationOrganizationAssignmentAssociation", EdOrgsAndPeople),
        new("StaffEducationOrganizationEmploymentAssociation", EdOrgsAndPeople),
        new("StudentEducationOrganizationResponsibilityAssociation", StudentsThroughResponsibility),
        new("Contact", EdOrgsAndPeople),
    ];

    public static readonly IReadOnlyList<PerfReadChangesViewCell> ViewCells =
    [
        .. from view in Enum.GetValues<ReadChangesAuthViewKind>()
        from cardinality in Enum.GetValues<PerfSubjectCardinality>()
        select new PerfReadChangesViewCell(view, cardinality),
    ];

    public static readonly IReadOnlyList<PerfTrackedChangeEndpointCell> EndpointCells =
    [
        .. from endpoint in Enum.GetValues<PerfTrackedChangeEndpoint>()
        from resource in Resources
        from window in Enum.GetValues<PerfChangeVersionWindow>()
        from cardinality in Enum.GetValues<PerfSubjectCardinality>()
        select new PerfTrackedChangeEndpointCell(endpoint, resource, window, cardinality),
    ];

    public static readonly IReadOnlyList<PerfTrackedChangeEndpointShape> EndpointShapes =
    [
        .. from cell in EndpointCells
        from statement in Enum.GetValues<PerfTrackedChangeStatement>()
        select new PerfTrackedChangeEndpointShape(cell, statement),
    ];
}
