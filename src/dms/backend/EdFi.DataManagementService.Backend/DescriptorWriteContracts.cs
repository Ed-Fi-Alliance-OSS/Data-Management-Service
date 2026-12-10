// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Core.External.Model;

namespace EdFi.DataManagementService.Backend;

/// <summary>
/// Write request context for descriptor resources stored in the shared <c>dms.Descriptor</c> table.
/// </summary>
public sealed record DescriptorWriteRequest
{
    public DescriptorWriteRequest(
        MappingSet mappingSet,
        QualifiedResourceName resource,
        JsonNode requestBody,
        DocumentUuid documentUuid,
        TraceId traceId,
        AuthorizationStrategyEvaluator[]? authorizationStrategyEvaluators = null,
        RelationalAuthorizationContext? relationalAuthorizationContext = null,
        string tenantKey = ""
    )
    {
        MappingSet = mappingSet ?? throw new ArgumentNullException(nameof(mappingSet));
        Resource = resource;
        RequestBody = requestBody ?? throw new ArgumentNullException(nameof(requestBody));
        DocumentUuid = documentUuid;
        TraceId = traceId;
        TenantKey = tenantKey ?? throw new ArgumentNullException(nameof(tenantKey));
        AuthorizationStrategyEvaluators = authorizationStrategyEvaluators ?? [];
        RelationalAuthorizationContext = relationalAuthorizationContext
            ?? new RelationalAuthorizationContext([]);
    }

    /// <summary>
    /// The resolved runtime mapping set for the active request.
    /// </summary>
    public MappingSet MappingSet { get; init; }

    /// <summary>
    /// The qualified resource name of the descriptor being written.
    /// </summary>
    public QualifiedResourceName Resource { get; init; }

    /// <summary>
    /// The request body containing descriptor fields.
    /// </summary>
    public JsonNode RequestBody { get; init; }

    /// <summary>
    /// The document UUID: a candidate for POST inserts or the existing UUID for PUT.
    /// </summary>
    public DocumentUuid DocumentUuid { get; init; }

    /// <summary>
    /// The request trace id for diagnostics.
    /// </summary>
    public TraceId TraceId { get; init; }

    /// <summary>
    /// The normalized request tenant key used for target-scoped write telemetry.
    /// Empty string identifies the default/non-tenant target.
    /// </summary>
    public string TenantKey { get; init; }

    /// <summary>
    /// The effective PUT authorization strategies already resolved by Core. Always empty for a POST, which is
    /// authorized from the action policy pair passed to <see cref="IDescriptorWriteHandler.HandlePostAsync"/>.
    /// </summary>
    public AuthorizationStrategyEvaluator[] AuthorizationStrategyEvaluators { get; init; }

    /// <summary>
    /// Request-scoped authorization inputs (namespace prefixes and claim education organization ids)
    /// used by backend-planned namespace authorization. Carried alongside the evaluators because the
    /// evaluators preserve raw strategy names with empty filter providers in relational mode and do not
    /// carry the namespace prefixes the planner needs.
    /// </summary>
    public RelationalAuthorizationContext RelationalAuthorizationContext { get; init; }

    /// <summary>
    /// Typed write precondition forwarded from Core for descriptor write flows.
    /// </summary>
    public WritePrecondition WritePrecondition
    {
        get => _writePrecondition;
        init => _writePrecondition = value ?? new WritePrecondition.None();
    }

    /// <summary>
    /// The name of the profile governing this write, or <c>null</c> when unprofiled. Used only to
    /// compose the profile-sensitive response ETag so a profiled descriptor write returns the same
    /// ETag a profiled GET of the same representation would return. If-Match comparison stays
    /// profile-insensitive per the 2026-07-04 ADR amendment (profileCode is projected out).
    /// </summary>
    public string? ProfileName { get; init; }

    private WritePrecondition _writePrecondition = new WritePrecondition.None();
}

/// <summary>
/// Delete request context for descriptor resources stored in the shared <c>dms.Descriptor</c> table.
/// </summary>
public sealed record DescriptorDeleteRequest
{
    public DescriptorDeleteRequest(
        MappingSet mappingSet,
        QualifiedResourceName resource,
        DocumentUuid documentUuid,
        TraceId traceId,
        AuthorizationStrategyEvaluator[]? authorizationStrategyEvaluators = null,
        RelationalAuthorizationContext? relationalAuthorizationContext = null,
        string tenantKey = ""
    )
    {
        MappingSet = mappingSet ?? throw new ArgumentNullException(nameof(mappingSet));
        Resource = resource;
        DocumentUuid = documentUuid;
        TraceId = traceId;
        TenantKey = tenantKey ?? throw new ArgumentNullException(nameof(tenantKey));
        AuthorizationStrategyEvaluators = authorizationStrategyEvaluators ?? [];
        RelationalAuthorizationContext = relationalAuthorizationContext
            ?? new RelationalAuthorizationContext([]);
    }

    /// <summary>
    /// The resolved runtime mapping set for the active request.
    /// </summary>
    public MappingSet MappingSet { get; init; }

    /// <summary>
    /// The qualified resource name of the descriptor being deleted.
    /// </summary>
    public QualifiedResourceName Resource { get; init; }

    /// <summary>
    /// The existing document UUID for the descriptor being deleted.
    /// </summary>
    public DocumentUuid DocumentUuid { get; init; }

    /// <summary>
    /// The request trace id for diagnostics.
    /// </summary>
    public TraceId TraceId { get; init; }

    /// <summary>
    /// The normalized request tenant key used for target-scoped write telemetry.
    /// </summary>
    public string TenantKey { get; init; }

    /// <summary>
    /// The effective DELETE authorization strategies already resolved by Core.
    /// </summary>
    public AuthorizationStrategyEvaluator[] AuthorizationStrategyEvaluators { get; init; }

    /// <summary>
    /// Request-scoped authorization inputs (namespace prefixes and claim education organization ids)
    /// used by backend-planned namespace authorization. Carried alongside the evaluators because the
    /// evaluators preserve raw strategy names with empty filter providers in relational mode and do not
    /// carry the namespace prefixes the planner needs.
    /// </summary>
    public RelationalAuthorizationContext RelationalAuthorizationContext { get; init; }

    /// <summary>
    /// Typed write precondition forwarded from Core for descriptor delete flows.
    /// </summary>
    public WritePrecondition WritePrecondition
    {
        get => _writePrecondition;
        init => _writePrecondition = value ?? new WritePrecondition.None();
    }

    private WritePrecondition _writePrecondition = new WritePrecondition.None();
}

/// <summary>
/// Handles descriptor resource writes to the shared <c>dms.Descriptor</c> table,
/// bypassing the generic flatten-to-project-schema write executor.
/// </summary>
public interface IDescriptorWriteHandler
{
    /// <summary>
    /// Executes a descriptor POST (upsert) write. The request carries no evaluators of its own; the POST is
    /// authorized from <paramref name="actionAuthorization"/>.
    /// </summary>
    Task<UpsertResult> HandlePostAsync(
        DescriptorWriteRequest postRequest,
        UpsertActionAuthorization actionAuthorization,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Executes a descriptor PUT (update-by-id) write.
    /// </summary>
    Task<UpdateResult> HandlePutAsync(
        DescriptorWriteRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Executes a descriptor DELETE scoped to the descriptor resource identified by
    /// <paramref name="resource"/>. Scoping by <c>ResourceKeyId</c> prevents a UUID from
    /// one descriptor resource from being used to delete a different descriptor type or a
    /// non-descriptor document.
    /// </summary>
    Task<DeleteResult> HandleDeleteAsync(
        DescriptorDeleteRequest request,
        CancellationToken cancellationToken = default
    );
}
