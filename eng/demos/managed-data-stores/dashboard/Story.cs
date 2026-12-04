// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

namespace EdFi.Demos.ManagedDataStores.Dashboard;

// What the browser is shown. Every member is something a service answered, or a comparison of such
// answers; none of it is inferred progress. Identifiers are strings so that a 64-bit value reaches
// the page with every digit, whatever a JavaScript number can hold.

/// <summary>An education organization as the projection or the aggregate reported it.</summary>
internal sealed record Organization(
    string Id,
    string? Name,
    string? ShortName,
    string Type,
    string? ParentId
);

/// <summary>One fact a step verified from real responses.</summary>
internal sealed record Check(string Label, bool Ok, string? Detail = null);

/// <summary>A 202 Accepted response: the job it queued and where its Location points.</summary>
internal sealed record Accepted(int Status, string? JobId, string? Location, string? Message, string At);

internal sealed record OrdinaryRegistration(string Id, string? Name, string? DataStoreType, string? Provider);

internal sealed record StoreView(
    string ManageId,
    string Name,
    string Template,
    string? Status,
    string? DatabaseName,
    string? DataStoreId,
    string? DataStoreName,
    string Origin,
    Accepted? Accepted,
    IReadOnlyList<string> JobStatuses,
    IReadOnlyList<string> RecordStatuses,
    OrdinaryRegistration? Ordinary,
    string ReadAt
);

internal sealed record OrganizationsView(
    string ReadAt,
    string Endpoint,
    string? ContractVersion,
    int Requests,
    int? PageSize,
    IReadOnlyList<Organization> Items,
    IReadOnlyList<Check> Checks
);

internal sealed record SchoolView(
    string Id,
    string Name,
    string ParentId,
    string? ParentName,
    string CreatedAt,
    bool? PublishedBeforeRefresh
);

/// <summary>A set of organizations read at one moment from one source.</summary>
internal sealed record Snapshot(string At, IReadOnlyList<Organization> Items);

/// <summary>
/// The published snapshot before a refresh, the live projection, and the published snapshot after.
/// </summary>
internal sealed record ComparisonView(
    Snapshot? Before,
    Snapshot? Live,
    Snapshot? After,
    Accepted? Accepted,
    IReadOnlyList<string> JobStatuses,
    string? Note
);

internal sealed record TenantStoreRow(
    string? DataStoreId,
    string? ManageId,
    string? Name,
    string? Status,
    string? Template,
    int? Before,
    int After
);

internal sealed record TenantView(
    string At,
    string Tenant,
    Accepted? Accepted,
    IReadOnlyList<string> JobStatuses,
    IReadOnlyList<TenantStoreRow> Stores
);

internal sealed record DeletionView(
    Accepted? Accepted,
    IReadOnlyList<string> JobStatuses,
    IReadOnlyList<string> RecordStatuses,
    string? TombstoneStatus,
    int? OrdinaryStatus,
    Check? NameReuse,
    string? ApplicationOutcome,
    string Outcome
);

internal sealed record ServiceHealth(string BaseUrl, bool Ok, string Message);

/// <summary>Whether the demo state file was proven to describe the catalog being talked to.</summary>
internal sealed record StateHealth(
    bool Ok,
    string? Message,
    string? Recovery,
    string? EnvironmentId,
    string Path
);

internal sealed record EnvironmentStore(
    string ManageId,
    string Name,
    string Template,
    string Tracking,
    string? Status,
    string? DataStoreId,
    string? DatabaseName,
    string Origin,
    bool NameMatches
);

internal sealed record EnvironmentView(
    string CheckedAt,
    string Tenant,
    ServiceHealth Cms,
    ServiceHealth Dms,
    StateHealth State,
    IReadOnlyList<EnvironmentStore> Stores,
    string? SelectedManageId,
    int ProjectionPageSize
);

/// <summary>Everything the dashboard has observed about one managed store since it started.</summary>
internal sealed record Story(string ManageId)
{
    public StoreView? Store { get; init; }
    public OrganizationsView? Organizations { get; init; }
    public IReadOnlyList<Check>? Refusals { get; init; }
    public SchoolView? School { get; init; }
    public ComparisonView? Comparison { get; init; }
    public DeletionView? Deletion { get; init; }

    /// <summary>The presentation steps that have completed for this store: create, explore, school, refresh, delete.</summary>
    public IReadOnlyList<string> Done { get; init; } = [];
}

/// <summary>
/// The results of the steps run so far, per store, and which store the page is showing. In memory
/// only: restarting the dashboard clears it, and the demo state file is what records ownership.
/// </summary>
internal sealed class StoryBoard
{
    private readonly Lock _gate = new();
    private readonly Dictionary<long, Story> _stories = [];
    private long? _selected;
    private TenantView? _tenant;

    public long? Selected
    {
        get
        {
            lock (_gate)
            {
                return _selected;
            }
        }
    }

    public TenantView? Tenant
    {
        get
        {
            lock (_gate)
            {
                return _tenant;
            }
        }
        set
        {
            lock (_gate)
            {
                _tenant = value;
            }
        }
    }

    public void Select(long? manageId)
    {
        lock (_gate)
        {
            _selected = manageId;
        }
    }

    public Story? Get(long manageId)
    {
        lock (_gate)
        {
            return _stories.GetValueOrDefault(manageId);
        }
    }

    public Story Update(long manageId, Func<Story, Story> change)
    {
        lock (_gate)
        {
            Story current = _stories.GetValueOrDefault(manageId) ?? new Story(manageId.ToString());
            return _stories[manageId] = change(current);
        }
    }
}
