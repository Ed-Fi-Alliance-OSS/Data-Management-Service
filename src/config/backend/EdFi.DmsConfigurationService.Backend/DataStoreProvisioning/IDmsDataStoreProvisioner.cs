// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DmsConfigurationService.Backend.ManagedDataStores;

namespace EdFi.DmsConfigurationService.Backend.DataStoreProvisioning;

/// <summary>
/// Creates and deletes DMS target databases from the allowlisted template packages (AC 1). Every call
/// first consults readiness and returns a <c>NotReady</c> failure without touching anything when the
/// feature is disabled or startup validation failed (D-2). Cancellation surfaces as
/// <see cref="OperationCanceledException"/> only after the outcome protocol and cleanup have run;
/// a marker found committed is reported as success even under cancellation.
/// </summary>
public interface IDmsDataStoreProvisioner
{
    /// <summary>
    /// Copies the allowlisted package for the template into a private directory, hashes the copy, checks its
    /// entries, identity, and manifest against the configuration, and returns its pin (the package SHA-256
    /// among it) with no server contact and no files left behind. DMS-1439 persists the pin and presents it on
    /// create and every retry.
    /// </summary>
    Task<DmsArtifactResolution> ResolveArtifactAsync(
        DmsDatabaseTemplate template,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Stage, validate, rename, mark (D-6, D-7): the selected name is bound only to an already validated
    /// database, and the expected identity is assigned last. A target that already exists is reconciled
    /// against the pin, never restored over or dropped.
    /// </summary>
    Task<DmsDataStoreCreateResult> CreateAsync(
        DmsDataStoreCreateRequest request,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Fence, verify exclusivity, re-verify ownership and instance, drop. An absent target is
    /// idempotent success; a mismatched or unverifiable target is reported without mutation.
    /// </summary>
    Task<DmsDataStoreDeleteResult> DeleteAsync(
        DmsDataStoreDeleteRequest request,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Requires the persisted endpoint to match the snapshot and actual lock connection, then invokes
    /// admission exactly once under that lock before target work (including an absent delete).
    /// Ownership, cancellation and infrastructure exceptions from admission propagate unchanged.
    /// </summary>
    public Task<DmsDataStoreCreateResult> CreateAsync(
        DmsDataStoreCreateRequest request,
        ManagedDataStoreEndpoint expectedEndpoint,
        Func<ManagedDataStoreEndpoint, CancellationToken, Task> authorize,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Requires the persisted endpoint to match the snapshot and actual lock connection, then invokes
    /// admission exactly once under that lock before target work (including an absent delete).
    /// Ownership, cancellation and infrastructure exceptions from admission propagate unchanged.
    /// </summary>
    public Task<DmsDataStoreDeleteResult> DeleteAsync(
        DmsDataStoreDeleteRequest request,
        ManagedDataStoreEndpoint expectedEndpoint,
        Func<ManagedDataStoreEndpoint, CancellationToken, Task> authorize,
        CancellationToken cancellationToken
    );
}
