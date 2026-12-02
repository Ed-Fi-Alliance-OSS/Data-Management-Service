// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Serialization;
using CoreCdc = EdFi.DataManagementService.Core.DocumentCache.Cdc;

namespace EdFi.DataManagementService.Backend.Cdc;

/// <summary>
/// Immutable transport scope, not retirement authorization. The controller must hold its workflow lock,
/// validate durable provenance and journal intent before calling adapters. Exact inventory recovery
/// excludes shared topics, principals and group grants. No caller-supplied artifact names reach SQL.
/// </summary>
public sealed class CdcArtifactCleanupScope
{
    public CdcArtifactCleanupScope(
        CdcDeploymentRequest request,
        CoreCdc.CdcCompleteBindingIdentity identity,
        IReadOnlyList<CoreCdc.CdcGovernedArtifactName> inventory,
        bool requireAbsence = false
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(inventory);
        var recovered = CoreCdc.CdcArtifactNameGenerator.RecoverFromCompleteBindingIdentity(identity);
        if (
            identity != request.Binding.ToCompleteBindingIdentity()
            || !recovered.Succeeded
            || recovered.Inventory is null
            || inventory.Any(item => item is null)
            || !inventory
                .OrderBy(item => item.Kind)
                .SequenceEqual(recovered.Inventory.GovernedArtifacts.OrderBy(item => item.Kind))
        )
        {
            throw new ArgumentException(
                "CDC cleanup requires the exact binding and complete governed inventory."
            );
        }
        RequireAbsence = requireAbsence;
        Request = request;
        Inventory = Array.AsReadOnly(recovered.Inventory.GovernedArtifacts.ToArray());
    }

    /// <summary>Never-reserved cleanup inspects only; unexpected artifacts reject without deletion.</summary>
    [JsonIgnore]
    public bool RequireAbsence { get; }

    [JsonIgnore]
    public CdcDeploymentRequest Request { get; }

    [JsonIgnore]
    public IReadOnlyList<CoreCdc.CdcGovernedArtifactName> Inventory { get; }

    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    internal CdcKafkaRetirementCall? KafkaCall { get; set; }

    internal CoreCdc.CdcGovernedArtifactName Artifact(CoreCdc.CdcGovernedArtifactKind kind) =>
        Inventory.Single(item => item.Kind == kind);

    public override string ToString() => nameof(CdcArtifactCleanupScope);
}

// Shared with the controller while its outer wait races the in-flight adapter call.
internal sealed class CdcKafkaRetirementCall(CdcRetirementStepKind step, CdcKafkaOperation operation)
{
    private sealed record Lookup(Task? Task, CdcDeploymentDiagnostic? Failure);

    private volatile CdcKafkaOperation _operation = operation;
    private volatile CdcDeploymentDiagnostic? _deleteFailure;
    private volatile Task? _deleteTask;
    private volatile Lookup? _lookup;

    public void Enter(CdcKafkaOperation next) => _operation = next;

    public Task TrackDelete(Task task) => _deleteTask = task;

    public void TrackLookup(Task task) => _lookup = new(task, null);

    public void ClearLookup() => _lookup = null;

    public void RecordDeleteFailure(CdcDeploymentDiagnostic diagnostic) => _deleteFailure = diagnostic;

    public void RecordLookupFailure(CdcDeploymentDiagnostic diagnostic) =>
        _lookup = new(_lookup?.Task, diagnostic);

    public IReadOnlyList<CdcDeploymentDiagnostic> Diagnostics(CdcDeploymentDiagnostic failure)
    {
        var active = _operation;
        var deletion = BrokerFailure(_deleteFailure, _deleteTask);
        if (active == CdcKafkaOperation.TopicDeleteRequest)
        {
            return [(deletion ?? failure).ForKafkaOperation(active, step, failure.Failure)];
        }

        var lookup = _lookup;
        var primary =
            active is CdcKafkaOperation.TopicLookup or CdcKafkaOperation.TopicAbsenceReadback
            && !failure.SourceErrorCode.HasValue
                ? BrokerFailure(lookup?.Failure, lookup?.Task) ?? failure
                : failure;
        var diagnostic = primary.ForKafkaOperation(active, step, failure.Failure);
        if (deletion is null)
        {
            return [diagnostic];
        }
        var deleteOperation =
            active == CdcKafkaOperation.AclCleanup
                ? CdcKafkaOperation.AclCleanup
                : CdcKafkaOperation.TopicDeleteRequest;
        return [diagnostic, deletion.ForKafkaOperation(deleteOperation, step)];
    }

    // A bounded wait can finish before the adapter observes a faulted native operation.
    private static CdcDeploymentDiagnostic? BrokerFailure(CdcDeploymentDiagnostic? observed, Task? task)
    {
        if (observed?.SourceErrorCode is not null)
        {
            return observed;
        }
        if (task?.Exception?.InnerException is { } error)
        {
            var diagnostic = CdcKafkaAdminAdapter.ClassifyException(error);
            return diagnostic.SourceErrorCode.HasValue ? diagnostic : null;
        }
        return null;
    }
}

/// <summary>
/// One artifact per call lets the retirement controller persist partial progress before advancing.
/// Observed contains fresh absence evidence; Unavailable is resumable and never proves absence.
/// These adapters never delete binding, incident, journal, or source-publication history.
/// </summary>
public interface ICdcArtifactCleanupAdapter
{
    Task<CdcTransportResult<CoreCdc.CdcGovernedArtifact>> DeleteAsync(
        CdcArtifactCleanupScope scope,
        CoreCdc.CdcGovernedArtifactKind kind,
        CancellationToken cancellationToken
    );
}

/// <summary>Retirement-only inspection of the exact connector namespace in shared worker storage.</summary>
public interface ICdcKafkaArtifactCleanupAdapter : ICdcArtifactCleanupAdapter
{
    Task<CdcTransportResult<CdcRetirementOffsetState>> InspectRetirementOffsetsAsync(
        CdcArtifactCleanupScope scope,
        CancellationToken cancellationToken
    );
}

public enum CdcRetirementOffsetState
{
    Absent,
    Present,
}

public interface ICdcProviderArtifactCleanupAdapter : ICdcArtifactCleanupAdapter
{
    Task<CdcTransportResult<CdcTransportAcknowledgement>> DeleteOwnedSqlServerJobsAsync(
        CdcArtifactCleanupScope scope,
        LocalCdcWorkflowJournalStore.Session session,
        CancellationToken cancellationToken
    );
}

internal static class CdcArtifactCleanup
{
    internal static CdcTransportResult<CoreCdc.CdcGovernedArtifact> Removed(
        CoreCdc.CdcGovernedArtifactName artifact,
        bool deleted
    ) =>
        new CdcTransportResult<CoreCdc.CdcGovernedArtifact>.Observed(
            new(
                artifact.Kind,
                artifact.Name,
                deleted ? CoreCdc.CdcCleanupState.Deleted : CoreCdc.CdcCleanupState.NotFound,
                "Authoritative live inspection verified artifact absence."
            )
        );

    internal static CdcTransportResult<CoreCdc.CdcGovernedArtifact> Failure(
        CdcDeploymentComponent component,
        CdcDeploymentFailure failure = CdcDeploymentFailure.Unavailable
    ) => new CdcTransportResult<CoreCdc.CdcGovernedArtifact>.Unavailable(new(component, failure));

    internal static async Task<CdcTransportResult<T>> GuardAsync<T>(
        CdcArtifactCleanupScope scope,
        CdcDeploymentComponent component,
        Func<CancellationToken, Task<CdcTransportResult<T>>> action,
        CancellationToken cancellationToken
    )
        where T : notnull
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = new CancellationTokenSource(scope.Request.Timing.WaitTimeout, scope.Clock);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            deadline.Token
        );
        try
        {
            return await action(timeout.Token).WaitAsync(timeout.Token);
        }
        catch (Exception exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var failedComponent =
                exception is CdcWorkflowStateException ? CdcDeploymentComponent.WorkflowState : component;
            return exception is OperationCanceledException
                ? new CdcTransportResult<T>.Unavailable(new(component, CdcDeploymentFailure.Timeout))
                : new CdcTransportResult<T>.Unavailable(
                    CdcDeploymentDiagnostic.FromException(failedComponent, exception)
                );
        }
    }

    internal static async Task AttemptAsync(
        Func<CancellationToken, Task> effect,
        CdcArtifactCleanupScope scope,
        CancellationToken cancellationToken,
        Action<Exception>? observeFailure = null
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = new CancellationTokenSource(scope.Request.Timing.CallTimeout, scope.Clock);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            deadline.Token
        );
        try
        {
            await effect(timeout.Token).WaitAsync(timeout.Token);
        }
        catch (Exception exception)
        {
            observeFailure?.Invoke(exception);
            cancellationToken.ThrowIfCancellationRequested();
        }
        // Even a lost acknowledgement must be followed by independent live inspection.
    }
}

/// <summary>
/// Offset removal precedes connector deletion. Persist its result before deleting the connector;
/// an absent connector alone cannot certify its offsets. The existing REST adapter owns supported
/// stop/reset/delete APIs. Controller-owned retries use durable offset-removal evidence after deletion.
/// </summary>
public sealed class CdcConnectArtifactCleanupAdapter(ICdcConnectTransport connect)
    : ICdcArtifactCleanupAdapter
{
    public Task<CdcTransportResult<CoreCdc.CdcGovernedArtifact>> DeleteAsync(
        CdcArtifactCleanupScope scope,
        CoreCdc.CdcGovernedArtifactKind kind,
        CancellationToken cancellationToken
    ) =>
        CdcArtifactCleanup.GuardAsync(
            scope,
            CdcDeploymentComponent.Connect,
            async token =>
            {
                if (
                    kind
                    is not (
                        CoreCdc.CdcGovernedArtifactKind.ConnectSourceOffsets
                        or CoreCdc.CdcGovernedArtifactKind.KafkaConnectConnector
                    )
                )
                {
                    return CdcArtifactCleanup.Failure(
                        CdcDeploymentComponent.Connect,
                        CdcDeploymentFailure.InvalidInput
                    );
                }

                var artifact = scope.Artifact(kind);
                var request = scope.Request;
                var config = await connect
                    .ReadConfigurationAsync(request, token)
                    .WaitAsync(request.Timing.CallTimeout, token);
                if (config is CdcTransportResult<IReadOnlyDictionary<string, string>>.Absent)
                {
                    return kind == CoreCdc.CdcGovernedArtifactKind.KafkaConnectConnector
                        ? CdcArtifactCleanup.Removed(artifact, false)
                        : CdcArtifactCleanup.Failure(CdcDeploymentComponent.Connect);
                }

                if (
                    scope.RequireAbsence
                    || config is not CdcTransportResult<IReadOnlyDictionary<string, string>>.Observed
                )
                {
                    return CdcArtifactCleanup.Failure(
                        CdcDeploymentComponent.Connect,
                        config.Diagnostics.FirstOrDefault()?.Failure ?? CdcDeploymentFailure.Unavailable
                    );
                }

                var stop = await connect
                    .StopAsync(request, token)
                    .WaitAsync(request.Timing.WaitTimeout, token);
                var statusStarted = DateTimeOffset.UtcNow;
                var status = await connect
                    .ReadStatusAsync(request, token)
                    .WaitAsync(request.Timing.CallTimeout, token);
                if (!IsFreshStopped(scope, status, statusStarted))
                {
                    return CdcArtifactCleanup.Failure(
                        CdcDeploymentComponent.Connect,
                        stop.Diagnostics.FirstOrDefault()?.Failure ?? CdcDeploymentFailure.ValidationFailed
                    );
                }

                if (kind == CoreCdc.CdcGovernedArtifactKind.ConnectSourceOffsets)
                {
                    await CdcArtifactCleanup.AttemptAsync(
                        async callToken =>
                        {
                            await connect.DeleteOffsetsAsync(request, callToken);
                        },
                        scope,
                        token
                    );
                }
                var offsets = await connect
                    .ReadOffsetEvidenceAsync(request, token)
                    .WaitAsync(request.Timing.CallTimeout, token);
                var afterStarted = DateTimeOffset.UtcNow;
                var after = await connect
                    .ReadStatusAsync(request, token)
                    .WaitAsync(request.Timing.CallTimeout, token);
                if (
                    offsets is not CdcTransportResult<CdcConnectOffsetEvidence>.Observed observed
                    || observed.Value.State != CdcConnectOffsetState.Missing
                    || !IsFreshStopped(scope, after, afterStarted)
                )
                {
                    return CdcArtifactCleanup.Failure(CdcDeploymentComponent.Connect);
                }

                if (kind == CoreCdc.CdcGovernedArtifactKind.ConnectSourceOffsets)
                {
                    return CdcArtifactCleanup.Removed(artifact, true);
                }

                await CdcArtifactCleanup.AttemptAsync(
                    async callToken =>
                    {
                        await connect.DeleteAsync(request, callToken);
                    },
                    scope,
                    token
                );
                var absent = await connect
                    .ReadConfigurationAsync(request, token)
                    .WaitAsync(request.Timing.CallTimeout, token);
                return absent is CdcTransportResult<IReadOnlyDictionary<string, string>>.Absent
                    ? CdcArtifactCleanup.Removed(artifact, true)
                    : CdcArtifactCleanup.Failure(
                        CdcDeploymentComponent.Connect,
                        absent.Diagnostics.FirstOrDefault()?.Failure ?? CdcDeploymentFailure.Unavailable
                    );
            },
            cancellationToken
        );

    private static bool IsFreshStopped(
        CdcArtifactCleanupScope scope,
        CdcTransportResult<CdcConnectStatus> result,
        DateTimeOffset started
    )
    {
        if (result is not CdcTransportResult<CdcConnectStatus>.Observed observed)
        {
            return false;
        }
        var status = observed.Value;
        var now = DateTimeOffset.UtcNow;
        return status.IsStopped
            && status.Runtime.TaskCount == 0
            && status.Runtime.RunningTaskCount == 0
            && status.Runtime.ObservedAt >= started
            && status.Runtime.ObservedAt <= now
            && now - status.Runtime.ObservedAt <= scope.Request.Timing.MaximumObservationAge
            && CoreCdc
                .CdcConnectorRuntimeObservationValidator.ValidateForLifecycle(
                    status.Runtime,
                    scope.Request.Binding,
                    new(
                        status.Runtime.OperationId,
                        scope.Request.TargetIdentity,
                        scope.Request.Binding.PhysicalSourceFingerprint,
                        now
                    )
                )
                .Succeeded;
    }
}
