// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.Profile;

namespace EdFi.DataManagementService.Backend.External;

/// <summary>
/// Callback interface for deferred stored-state projection. Middleware provides
/// an implementation that captures C6 projection dependencies; the repository
/// calls it when the stored document is available during update/upsert-to-existing flows.
/// </summary>
public interface IStoredStateProjectionInvoker
{
    /// <summary>
    /// Projects the stored document into a <see cref="ProfileAppliedWriteContext"/>
    /// using the captured profile pipeline state.
    /// </summary>
    /// <param name="storedDocument">The current stored JSON document loaded by the repository.</param>
    /// <param name="request">The request-side profile contract.</param>
    /// <param name="scopeCatalog">The compiled scope descriptors for the target resource.</param>
    ProfileAppliedWriteContext ProjectStoredState(
        JsonNode storedDocument,
        ProfileAppliedWriteRequest request,
        IReadOnlyList<CompiledScopeDescriptor> scopeCatalog
    );
}

/// <summary>
/// Composite type carrying all profile data needed by the backend write path.
/// Produced by <c>ProfileWritePipelineMiddleware</c> and threaded through request records
/// to the repository orchestration layer.
/// </summary>
/// <param name="Request">The request-side profile contract from the profile write pipeline.</param>
/// <param name="ProfileName">The name of the profile governing this write request.</param>
/// <param name="CompiledScopeCatalog">The compiled scope descriptors for the target resource.</param>
/// <param name="StoredStateProjectionInvoker">
/// Callback to invoke C6 stored-state projection when the stored document is available.
/// </param>
/// <param name="SchemaRequiredMemberPathsByTableScope">
/// For each table scope, the paths relative to it of the members the schema requires of their
/// own parent object, such as <c>period.beginDate</c>. The request can omit a stored row, or an
/// object stored in the root row, in a matched collection item, or in a separate-table row the
/// request supplies. When data the profile hides keeps that row or object in the stored
/// document, the backend keeps each listed member whose parent object survives in it. A kept
/// member keeps its stored value, and a kept key-unified member also keeps its presence. A kept
/// collection keeps its stored rows. So the stored document stays valid. Null means no paths are
/// known, so no omitted member is kept for that reason.
/// </param>
public sealed record BackendProfileWriteContext(
    ProfileAppliedWriteRequest Request,
    string ProfileName,
    IReadOnlyList<CompiledScopeDescriptor> CompiledScopeCatalog,
    IStoredStateProjectionInvoker StoredStateProjectionInvoker,
    IReadOnlyDictionary<string, IReadOnlySet<string>>? SchemaRequiredMemberPathsByTableScope = null
);
