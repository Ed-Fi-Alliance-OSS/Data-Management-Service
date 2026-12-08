// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using System.Data.Common;
using System.Diagnostics;
using EdFi.DataManagementService.Backend.Etag;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Plans;
using EdFi.DataManagementService.Core.Configuration;
using EdFi.DataManagementService.Core.DocumentCache;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Utilities;
using Microsoft.Extensions.Logging;

namespace EdFi.DataManagementService.Backend;

/// <summary>
/// Descriptor write handler that persists descriptor resources into
/// <c>dms.Document</c> and <c>dms.Descriptor</c>.
/// </summary>
internal sealed class DescriptorWriteHandler(
    IRelationalWriteTargetLookupService targetLookupService,
    IRelationalWriteExceptionClassifier writeExceptionClassifier,
    IRelationalDeleteConstraintResolver deleteConstraintResolver,
    IRelationalWriteSessionFactory writeSessionFactory,
    ILogger<DescriptorWriteHandler> logger,
    IServedEtagComposer servedEtagComposer,
    IRelationshipAuthorizationProviderFailureExtractor? relationshipAuthorizationProviderFailureExtractor =
        null,
    IDocumentCacheWriterTelemetry? documentCacheWriterTelemetry = null,
    IDataStoreSelection? dataStoreSelection = null,
    IDocumentCacheEnqueueTelemetry? documentCacheEnqueueTelemetry = null,
    IDocumentCacheTargetRegistry? documentCacheTargetRegistry = null,
    IRelationalCommandExecutor? customViewValidationCommandExecutor = null,
    IDocumentCacheProviderCommandTimeoutClassifier? documentCacheProviderCommandTimeoutClassifier = null
) : IDescriptorWriteHandler
{
    private readonly IRelationalWriteTargetLookupService _targetLookupService = targetLookupService
        ?? throw new ArgumentNullException(nameof(targetLookupService));
    private readonly IRelationalWriteExceptionClassifier _writeExceptionClassifier = writeExceptionClassifier
        ?? throw new ArgumentNullException(nameof(writeExceptionClassifier));
    private readonly IRelationalDeleteConstraintResolver _deleteConstraintResolver = deleteConstraintResolver
        ?? throw new ArgumentNullException(nameof(deleteConstraintResolver));
    private readonly IRelationalWriteSessionFactory _writeSessionFactory = writeSessionFactory
        ?? throw new ArgumentNullException(nameof(writeSessionFactory));
    private readonly ILogger<DescriptorWriteHandler> _logger = logger
        ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>
    /// Validates <c>auth.{StrategyName}</c> for views that execute ahead of a preflight terminal. Terminals
    /// resolve before the write session opens, so the probe cannot use the session: opening one just to read a
    /// catalog would take locks the denied request never needed. Null skips validation rather than probing on a
    /// session that does not exist yet.
    /// </summary>
    private readonly IRelationalCommandExecutor? _customViewValidationCommandExecutor =
        customViewValidationCommandExecutor;
    private readonly IServedEtagComposer _servedEtagComposer = servedEtagComposer
        ?? throw new ArgumentNullException(nameof(servedEtagComposer));
    private readonly IRelationshipAuthorizationProviderFailureExtractor _relationshipAuthorizationProviderFailureExtractor =
        relationshipAuthorizationProviderFailureExtractor
        ?? DefaultRelationshipAuthorizationProviderFailureExtractor.Instance;
    private readonly IDocumentCacheWriterTelemetry _documentCacheWriterTelemetry =
        documentCacheWriterTelemetry ?? NoOpDocumentCacheWriterTelemetry.Instance;
    private readonly IDataStoreSelection? _dataStoreSelection = dataStoreSelection;
    private readonly IDocumentCacheEnqueueTelemetry _documentCacheEnqueueTelemetry =
        documentCacheEnqueueTelemetry ?? NoOpDocumentCacheEnqueueTelemetry.Instance;
    private readonly IDocumentCacheTargetRegistry? _documentCacheTargetRegistry = documentCacheTargetRegistry;
    private readonly IDocumentCacheProviderCommandTimeoutClassifier _documentCacheProviderCommandTimeoutClassifier =
        documentCacheProviderCommandTimeoutClassifier
        ?? NoOpDocumentCacheProviderCommandTimeoutClassifier.Instance;
    private const string EnqueueOutcomeNoWorkQueuedParameterName = "@enqueueOutcomeNoWorkQueued";
    private const string EnqueueOutcomeAlreadySatisfiedParameterName = "@enqueueOutcomeAlreadySatisfied";

    public async Task<UpsertResult> HandlePostAsync(
        DescriptorWriteRequest postRequest,
        UpsertActionAuthorization actionAuthorization,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(postRequest);
        ArgumentNullException.ThrowIfNull(actionAuthorization);
        cancellationToken.ThrowIfCancellationRequested();

        // A POST's authorization arrives as a policy per action, never as the request's single list.
        if (postRequest.AuthorizationStrategyEvaluators.Length != 0)
        {
            throw new ArgumentException(
                "Descriptor POST authorization must be supplied as an action policy pair, not as request evaluators.",
                nameof(postRequest)
            );
        }

        // Namespace planner terminals (no usable root column, no prefixes, MSSQL prefix cap) and
        // unsupported strategies resolve before any session opens, so a denial issues no DB roundtrip.
        // The stored and proposed namespace checks run inside the descriptor write session against the
        // resolved target (see the per-path execution helpers below).
        var (preLookupTerminal, branches) = PlanDescriptorPostAuthorization(postRequest, actionAuthorization);

        // A terminal both actions share answers before the target is looked up, exactly as one action list
        // did. A security-configuration failure among them names no action, since it is the same for both.
        if (preLookupTerminal is not null)
        {
            return await ValidateThenReturnDescriptorPostImmediateAsync(
                    postRequest.MappingSet,
                    preLookupTerminal,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        var selection = new DescriptorPostTargetSelection(branches!);
        var result = await HandlePostForSelectedTargetAsync(postRequest, selection, cancellationToken)
            .ConfigureAwait(false);

        // A security-configuration failure reached once the target selected a branch is logged against that
        // branch's action.
        return selection.SelectedAction is { } selectedAction
            ? PostActionAttribution.Apply(result, selectedAction)
            : result;
    }

    private async Task<UpsertResult> HandlePostForSelectedTargetAsync(
        DescriptorWriteRequest request,
        DescriptorPostTargetSelection selection,
        CancellationToken cancellationToken
    )
    {
        var body = DescriptorWriteBodyExtractor.Extract(request.RequestBody);
        var resourceKeyId = RelationalWriteSupport.GetResourceKeyIdOrThrow(
            request.MappingSet,
            request.Resource
        );

        IRelationalWriteSession? writeSession = null;

        try
        {
            if (!RelationalWriteExecutionStateResolver.HasEtagPrecondition(request.WritePrecondition))
            {
                _logger.LogDebug(
                    "Resolving descriptor POST target context for {Resource} - {TraceId}",
                    RelationalWriteSupport.FormatResource(request.Resource),
                    request.TraceId.Value
                );

                var targetLookupResult = await _targetLookupService
                    .ResolveDescriptorForPostAsync(
                        request.MappingSet,
                        request.Resource,
                        body.Uri,
                        request.DocumentUuid,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                var targetContext = RelationalWriteSupport.TryTranslateTargetContext(targetLookupResult)
                    ?? throw new InvalidOperationException(
                        $"Unexpected target lookup result type '{targetLookupResult.GetType().Name}' for descriptor POST."
                    );

                // The lookup ran outside any session, so the branch it selects may be stale by the time the
                // write runs. Both stale directions fail closed to a retryable conflict: a concurrent create
                // makes the insert hit the identity's unique constraint, and a concurrent delete or replace
                // leaves no row under the locked DocumentId. The retry looks up again and reselects.
                var branch = selection.Select(targetContext);

                if (branch is DescriptorPostBranch.Immediate immediate)
                {
                    return await ValidateThenReturnDescriptorPostImmediateAsync(
                            request.MappingSet,
                            immediate,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                }

                var authorized = (DescriptorPostBranch.Authorized)branch;

                return targetContext switch
                {
                    RelationalWriteTargetContext.CreateNew(var documentUuid) =>
                        await ExecuteDescriptorInsertWithProposedNamespaceCheckAsync(
                                request,
                                body,
                                documentUuid,
                                resourceKeyId,
                                authorized.ProposedNamespaceAuthorization,
                                authorized.CustomViewAuthorization,
                                authorized.DeferredCreateOwnershipFailureResult,
                                cancellationToken
                            )
                            .ConfigureAwait(false),

                    RelationalWriteTargetContext.ExistingDocument(var documentId, var documentUuid, _) =>
                        await ApplyDescriptorPostUpsertWithLockedCurrentStateAsync(
                                request,
                                body,
                                documentId,
                                documentUuid,
                                authorized.StoredNamespaceAuthorization,
                                authorized.ProposedNamespaceAuthorization,
                                authorized.CustomViewAuthorization,
                                authorized.StoredOwnershipAuthorization,
                                authorized.DeferredStoredOwnershipFailureResult,
                                cancellationToken
                            )
                            .ConfigureAwait(false),

                    _ => throw new InvalidOperationException(
                        $"Unexpected target context type '{targetContext.GetType().Name}' for descriptor POST."
                    ),
                };
            }

            writeSession = await _writeSessionFactory
                .CreateAsync(
                    CreateCanonicalWriteContext(request, CanonicalWriteOperation.Post),
                    cancellationToken
                )
                .ConfigureAwait(false);

            var preconditionResult = await ResolveLockedDescriptorForPreconditionAsync(
                    request.MappingSet,
                    request.Resource,
                    request.DocumentUuid,
                    DescriptorPreconditionTargetKind.Post,
                    request.WritePrecondition,
                    writeSession,
                    cancellationToken,
                    request.ProfileName,
                    body: body,
                    postTargetSelection: selection
                )
                .ConfigureAwait(false);

            switch (preconditionResult)
            {
                case DescriptorLockedPreconditionResult.BranchImmediate(var immediate):
                    await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return await ValidateThenReturnDescriptorPostImmediateAsync(
                            request.MappingSet,
                            immediate,
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                case DescriptorLockedPreconditionResult.MissingDocument:
                    await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return new UpsertResult.UpsertFailureWriteConflict();

                case DescriptorLockedPreconditionResult.MissingDescriptor(var missingDescriptorDocumentId):
                    await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return new UpsertResult.UnknownFailure(
                        BuildMissingDescriptorMessage(request.Resource, missingDescriptorDocumentId)
                    );

                case DescriptorLockedPreconditionResult.NamespaceNotAuthorized(var namespaceFailure):
                    await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return new UpsertResult.UpsertFailureNamespaceNotAuthorized(namespaceFailure);

                case DescriptorLockedPreconditionResult.NamespaceAuthorizationInvalid(
                    var namespaceFailureMessage,
                    var diagnostics
                ):
                    await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return new UpsertResult.UpsertFailureSecurityConfiguration(
                        [namespaceFailureMessage],
                        diagnostics
                    );

                case DescriptorLockedPreconditionResult.CustomViewNotAuthorized(var customViewFailure):
                    await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return new UpsertResult.UpsertFailureCustomViewNotAuthorized(customViewFailure);

                case DescriptorLockedPreconditionResult.CustomViewAuthorizationInvalid(
                    var customViewFailureMessage,
                    var customViewDiagnostics
                ):
                    await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return new UpsertResult.UpsertFailureSecurityConfiguration(
                        [customViewFailureMessage],
                        customViewDiagnostics
                    );

                case DescriptorLockedPreconditionResult.Mismatch(var reason):
                    await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return new UpsertResult.UpsertFailureETagMisMatch(reason);

                case DescriptorLockedPreconditionResult.OwnershipNotAuthorized(var ownershipFailure):
                    await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return new UpsertResult.UpsertFailureOwnershipNotAuthorized(ownershipFailure);

                case DescriptorLockedPreconditionResult.OwnershipAuthorizationInvalid(
                    var ownershipFailureMessage,
                    var ownershipDiagnostics
                ):
                    await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return new UpsertResult.UpsertFailureSecurityConfiguration(
                        [ownershipFailureMessage],
                        ownershipDiagnostics
                    );

                case DescriptorLockedPreconditionResult.DeferredPostOwnershipFailure(
                    var deferredOwnershipFailure
                ):
                    await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return deferredOwnershipFailure;

                case DescriptorLockedPreconditionResult.Loaded(
                    var sessionTargetContext,
                    var persisted,
                    var currentEtag,
                    var bound
                ):
                    return await ApplyLockedDescriptorPostUpsertAsync(
                            request,
                            bound!.Body,
                            sessionTargetContext.DocumentId,
                            sessionTargetContext.DocumentUuid,
                            persisted,
                            currentEtag,
                            writeSession,
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                default:
                    throw new InvalidOperationException(
                        $"Unexpected locked descriptor precondition result type '{preconditionResult.GetType().Name}'."
                    );
            }
        }
        catch (DbException ex) when (_writeExceptionClassifier.IsUniqueConstraintViolation(ex))
        {
            if (writeSession is not null)
            {
                await TryRollbackAsync(writeSession, cancellationToken).ConfigureAwait(false);
            }

            // Duplicate-key provider errors can contain the submitted descriptor namespace and code.
            // Keep the bounded diagnostics below without logging the exception payload.
#pragma warning disable S6667
            _logger.LogDebug(
                "Unique constraint violation on descriptor POST for {Resource} - {TraceId}",
                LoggingSanitizer.SanitizeInternalValueForLogging(
                    RelationalWriteSupport.FormatResource(request.Resource)
                ),
                LoggingSanitizer.SanitizeCorrelationId(request.TraceId.Value)
            );
#pragma warning restore S6667

            // A unique violation can come from the generated DocumentUuid rather than the descriptor
            // identity, so it does not prove that the guarded target now exists. Returning a retryable
            // conflict replays the whole POST with a fresh candidate UUID; a true target race is then
            // re-resolved and evaluated against the precondition.
            return new UpsertResult.UpsertFailureWriteConflict();
        }
        catch (DbException ex) when (_writeExceptionClassifier.IsTransientFailure(ex))
        {
            if (writeSession is not null)
            {
                await TryRollbackAsync(writeSession, cancellationToken).ConfigureAwait(false);
            }

            _logger.LogDebug(
                ex,
                "Transient conflict on descriptor POST for {Resource} - {TraceId}",
                RelationalWriteSupport.FormatResource(request.Resource),
                LoggingSanitizer.SanitizeCorrelationId(request.TraceId.Value)
            );

            return new UpsertResult.UpsertFailureWriteConflict(
                _writeExceptionClassifier.GetTransientFailureCause(ex)
            );
        }
        catch (DbException ex)
        {
            if (writeSession is not null)
            {
                await TryRollbackAsync(writeSession, cancellationToken).ConfigureAwait(false);
            }

            _logger.LogError(
                ex,
                "Database error on descriptor POST for {Resource} - {TraceId}",
                RelationalWriteSupport.FormatResource(request.Resource),
                request.TraceId.Value
            );

            return new UpsertResult.UnknownFailure(
                "An unexpected error occurred while processing the descriptor request."
            );
        }
        catch (MssqlParameterRefusedException ex)
        {
            // A value too wide for its SQL Server column is refused while the command is built, before any
            // statement runs. It is answered as the unknown failure SQL Server's own rejection produced; the
            // message names the parameter and sizes, never the value.
            if (writeSession is not null)
            {
                await TryRollbackAsync(writeSession, cancellationToken).ConfigureAwait(false);
            }

            return new UpsertResult.UnknownFailure(ex.Message);
        }
        finally
        {
            if (writeSession is not null)
            {
                await writeSession.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public async Task<UpdateResult> HandlePutAsync(
        DescriptorWriteRequest request,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        // Namespace planner terminals (no usable root column, no prefixes, MSSQL prefix cap) and
        // unsupported strategies resolve before any session opens, so a denial issues no DB roundtrip.
        // The stored and proposed namespace checks run inside the descriptor write session against the
        // resolved target (see the per-path execution helpers below).
        var authorizationPreflight = ResolveDescriptorWriteAuthorization(
            request,
            NamespaceAuthorizationOperation.Update,
            "descriptor PUT",
            "PUT"
        );

        switch (authorizationPreflight)
        {
            case DescriptorWriteAuthorizationPreflightOutcome.NotImplemented notImplemented:
                await ValidateDescriptorWriteCustomViewsAsync(
                        request.MappingSet,
                        notImplemented.CustomViewChecksToValidate,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                await ValidateSingleRecordDescriptorWriteCustomViewsAsync(
                        request.MappingSet,
                        notImplemented.SingleRecordCustomViewChecksToValidate,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                return new UpdateResult.UpdateFailureNotImplemented(notImplemented.FailureMessage);
            case DescriptorWriteAuthorizationPreflightOutcome.SecurityConfigurationError configError:
                await ValidateDescriptorWriteCustomViewsAsync(
                        request.MappingSet,
                        configError.CustomViewChecksToValidate,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                await ValidateSingleRecordDescriptorWriteCustomViewsAsync(
                        request.MappingSet,
                        configError.SingleRecordCustomViewChecksToValidate,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                return new UpdateResult.UpdateFailureSecurityConfiguration(
                    configError.Errors,
                    configError.Diagnostics
                );
            case DescriptorWriteAuthorizationPreflightOutcome.NamespaceNotAuthorized namespaceNotAuthorized:
                await ValidateDescriptorWriteCustomViewsAsync(
                        request.MappingSet,
                        namespaceNotAuthorized.CustomViewChecksToValidate,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                await ValidateSingleRecordDescriptorWriteCustomViewsAsync(
                        request.MappingSet,
                        namespaceNotAuthorized.SingleRecordCustomViewChecksToValidate,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                return new UpdateResult.UpdateFailureNamespaceNotAuthorized(namespaceNotAuthorized.Failure);
        }

        var proceed = (DescriptorWriteAuthorizationPreflightOutcome.Proceed)authorizationPreflight;
        var storedNamespaceAuthorization = proceed.StoredNamespaceAuthorization;
        var proposedNamespaceAuthorization = proceed.ProposedNamespaceAuthorization;
        var customViewAuthorization = proceed.CustomViewAuthorization;
        var storedOwnershipAuthorization = proceed.StoredOwnershipAuthorization;

        var body = DescriptorWriteBodyExtractor.Extract(request.RequestBody);

        IRelationalWriteSession? writeSession = null;

        try
        {
            if (RelationalWriteExecutionStateResolver.HasEtagPrecondition(request.WritePrecondition))
            {
                writeSession = await _writeSessionFactory
                    .CreateAsync(
                        CreateCanonicalWriteContext(request, CanonicalWriteOperation.Put),
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                var preconditionResult = await ResolveLockedDescriptorForPreconditionAsync(
                        request.MappingSet,
                        request.Resource,
                        request.DocumentUuid,
                        DescriptorPreconditionTargetKind.Put,
                        request.WritePrecondition,
                        writeSession,
                        cancellationToken,
                        request.ProfileName,
                        storedNamespaceAuthorization,
                        proposedNamespaceAuthorization,
                        body,
                        customViewAuthorization,
                        storedOwnershipAuthorization: storedOwnershipAuthorization
                    )
                    .ConfigureAwait(false);

                switch (preconditionResult)
                {
                    case DescriptorLockedPreconditionResult.NotFound:
                    case DescriptorLockedPreconditionResult.MissingDocument:
                        await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                        // RFC 9110 §13.1.1 If-Match: * requires the target to exist; a wildcard If-Match against
                        // a missing PUT target yields the precondition-failed (412) result rather than
                        // not-exists (404). A non-wildcard If-Match against a missing target falls through to
                        // the normal not-exists (404) result.
                        return request.WritePrecondition is WritePrecondition.IfMatch { IsWildcard: true }
                            ? new UpdateResult.UpdateFailureETagMisMatch(
                                ETagPreconditionFailureReason.TargetDoesNotExist
                            )
                            : new UpdateResult.UpdateFailureNotExists();

                    case DescriptorLockedPreconditionResult.MissingDescriptor(
                        var missingDescriptorDocumentId
                    ):
                        await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                        return new UpdateResult.UnknownFailure(
                            BuildMissingDescriptorMessage(request.Resource, missingDescriptorDocumentId)
                        );

                    case DescriptorLockedPreconditionResult.NamespaceNotAuthorized(var namespaceFailure):
                        await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                        return new UpdateResult.UpdateFailureNamespaceNotAuthorized(namespaceFailure);

                    case DescriptorLockedPreconditionResult.NamespaceAuthorizationInvalid(
                        var namespaceFailureMessage,
                        var diagnostics
                    ):
                        await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                        return new UpdateResult.UpdateFailureSecurityConfiguration(
                            [namespaceFailureMessage],
                            diagnostics
                        );

                    case DescriptorLockedPreconditionResult.CustomViewNotAuthorized(var customViewFailure):
                        await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                        return new UpdateResult.UpdateFailureCustomViewNotAuthorized(customViewFailure);

                    case DescriptorLockedPreconditionResult.CustomViewAuthorizationInvalid(
                        var customViewFailureMessage,
                        var customViewDiagnostics
                    ):
                        await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                        return new UpdateResult.UpdateFailureSecurityConfiguration(
                            [customViewFailureMessage],
                            customViewDiagnostics
                        );

                    case DescriptorLockedPreconditionResult.Mismatch(var reason):
                        await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                        return new UpdateResult.UpdateFailureETagMisMatch(reason);

                    case DescriptorLockedPreconditionResult.OwnershipNotAuthorized(var ownershipFailure):
                        await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                        return new UpdateResult.UpdateFailureOwnershipNotAuthorized(ownershipFailure);

                    case DescriptorLockedPreconditionResult.OwnershipAuthorizationInvalid(
                        var ownershipFailureMessage,
                        var ownershipDiagnostics
                    ):
                        await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                        return new UpdateResult.UpdateFailureSecurityConfiguration(
                            [ownershipFailureMessage],
                            ownershipDiagnostics
                        );

                    case DescriptorLockedPreconditionResult.Loaded(
                        var sessionTargetContext,
                        var persisted,
                        var currentEtag,
                        var bound
                    ):
                        return await ApplyLockedDescriptorPutAsync(
                                request,
                                bound!,
                                sessionTargetContext.DocumentId,
                                sessionTargetContext.DocumentUuid,
                                persisted,
                                currentEtag,
                                writeSession,
                                cancellationToken
                            )
                            .ConfigureAwait(false);

                    default:
                        throw new InvalidOperationException(
                            $"Unexpected locked descriptor precondition result type '{preconditionResult.GetType().Name}'."
                        );
                }
            }

            _logger.LogDebug(
                "Resolving descriptor PUT target context for {Resource} - {TraceId}",
                RelationalWriteSupport.FormatResource(request.Resource),
                request.TraceId.Value
            );

            var targetLookupResult = await _targetLookupService
                .ResolveForPutAsync(
                    request.MappingSet,
                    request.Resource,
                    request.DocumentUuid,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (targetLookupResult is RelationalWriteTargetLookupResult.NotFound)
            {
                return new UpdateResult.UpdateFailureNotExists();
            }

            var targetContext = RelationalWriteSupport.TryTranslateTargetContext(targetLookupResult)
                ?? throw new InvalidOperationException(
                    $"Unexpected target lookup result type '{targetLookupResult.GetType().Name}' for descriptor PUT."
                );

            if (
                targetContext
                is not RelationalWriteTargetContext.ExistingDocument
                (var documentId, var documentUuid, _)
            )
            {
                throw new InvalidOperationException(
                    $"Unexpected target context type '{targetContext.GetType().Name}' for descriptor PUT."
                );
            }

            return await ApplyDescriptorPutWithLockedCurrentStateAsync(
                    request,
                    body,
                    documentId,
                    documentUuid,
                    storedNamespaceAuthorization,
                    proposedNamespaceAuthorization,
                    customViewAuthorization,
                    storedOwnershipAuthorization,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (DbException ex) when (_writeExceptionClassifier.IsTransientFailure(ex))
        {
            if (writeSession is not null)
            {
                await TryRollbackAsync(writeSession, cancellationToken).ConfigureAwait(false);
            }

            _logger.LogDebug(
                ex,
                "Transient conflict on descriptor PUT for {Resource} - {TraceId}",
                RelationalWriteSupport.FormatResource(request.Resource),
                LoggingSanitizer.SanitizeCorrelationId(request.TraceId.Value)
            );

            return new UpdateResult.UpdateFailureWriteConflict(
                _writeExceptionClassifier.GetTransientFailureCause(ex)
            );
        }
        catch (DbException ex)
        {
            if (writeSession is not null)
            {
                await TryRollbackAsync(writeSession, cancellationToken).ConfigureAwait(false);
            }

            _logger.LogError(
                ex,
                "Database error on descriptor PUT for {Resource} - {TraceId}",
                RelationalWriteSupport.FormatResource(request.Resource),
                request.TraceId.Value
            );

            return new UpdateResult.UnknownFailure(
                "An unexpected error occurred while processing the descriptor request."
            );
        }
        catch (MssqlParameterRefusedException ex)
        {
            // A value too wide for its SQL Server column is refused while the command is built, before any
            // statement runs. It is answered as the unknown failure SQL Server's own rejection produced; the
            // message names the parameter and sizes, never the value.
            if (writeSession is not null)
            {
                await TryRollbackAsync(writeSession, cancellationToken).ConfigureAwait(false);
            }

            return new UpdateResult.UnknownFailure(ex.Message);
        }
        finally
        {
            if (writeSession is not null)
            {
                await writeSession.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public async Task<DeleteResult> HandleDeleteAsync(
        DescriptorDeleteRequest request,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        _logger.LogDebug(
            "Deleting descriptor document {DocumentUuid} for {Resource} - {TraceId}",
            request.DocumentUuid.Value,
            RelationalWriteSupport.FormatResource(request.Resource),
            LoggingSanitizer.SanitizeCorrelationId(request.TraceId.Value)
        );

        // Namespace planner terminals (no usable root column, no prefixes, MSSQL prefix cap) and
        // unsupported strategies resolve before the write session opens, so a denial issues no DB
        // roundtrip and never locks the target. The stored namespace check itself runs inside the
        // delete session against the resolved target (see the stored-namespace check below).
        var authorizationPreflight = AuthorizeDescriptorDeletePreflight(request);

        if (authorizationPreflight is DescriptorDeleteAuthorizationPreflightResult.Stop stop)
        {
            // Views configured ahead of this terminal execute first, so a missing or non-conforming view keeps
            // its own 500 rather than being hidden by the terminal's response.
            await ValidateDescriptorWriteCustomViewsAsync(
                    request.MappingSet,
                    stop.CustomViewChecksToValidate,
                    cancellationToken
                )
                .ConfigureAwait(false);
            await ValidateSingleRecordDescriptorWriteCustomViewsAsync(
                    request.MappingSet,
                    stop.SingleRecordCustomViewChecksToValidate,
                    cancellationToken
                )
                .ConfigureAwait(false);

            return stop.Result;
        }

        var proceed = (DescriptorDeleteAuthorizationPreflightResult.Proceed)authorizationPreflight;
        var storedNamespaceAuthorization = proceed.StoredNamespaceAuthorization;
        var customViewAuthorization = proceed.CustomViewAuthorization;
        var storedOwnershipAuthorization = proceed.StoredOwnershipAuthorization;
        var (customViewsBeforeNamespace, customViewsAfterNamespace) = PartitionDescriptorCustomViewRuns(
            customViewAuthorization,
            storedNamespaceAuthorization
        );

        // Scope the DELETE by ResourceKeyId so a UUID belonging to a different descriptor
        // (or a non-descriptor document) cannot be deleted through this resource endpoint.
        var resourceKeyId = RelationalWriteSupport.GetResourceKeyIdOrThrow(
            request.MappingSet,
            request.Resource
        );

        var ifMatch = request.WritePrecondition as WritePrecondition.IfMatch;

        IRelationalWriteSession writeSession;

        try
        {
            writeSession = await _writeSessionFactory
                .CreateAsync(CreateCanonicalWriteContext(request), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (DbException ex) when (_writeExceptionClassifier.IsTransientFailure(ex))
        {
            _logger.LogDebug(
                ex,
                "Transient conflict creating write session for descriptor DELETE on {DocumentUuid} - {TraceId}",
                request.DocumentUuid.Value,
                LoggingSanitizer.SanitizeCorrelationId(request.TraceId.Value)
            );

            return new DeleteResult.DeleteFailureWriteConflict(
                _writeExceptionClassifier.GetTransientFailureCause(ex)
            );
        }
        catch (DbException ex)
        {
            _logger.LogError(
                ex,
                "Database error creating write session for descriptor DELETE on {DocumentUuid} - {TraceId}",
                request.DocumentUuid.Value,
                LoggingSanitizer.SanitizeCorrelationId(request.TraceId.Value)
            );

            return new DeleteResult.UnknownFailure(
                "An unexpected error occurred while processing the delete request."
            );
        }

        await using (writeSession)
        {
            var sessionCommandExecutor = writeSession.CreateCommandExecutor();
            DeleteResult outcome;

            try
            {
                if (ifMatch is null)
                {
                    // The stored namespace check (when configured) AND-composes before the delete and
                    // must read the resolved target's namespace, so resolve the document first, then
                    // lock the resolved row before authorizing. Locking between resolve and auth
                    // closes the race where a concurrent committed delete would let auth fire against
                    // a stale view and the subsequent delete silently no-op. The public DELETE route
                    // addresses a server-generated, unique DocumentUuid; clients cannot create or
                    // replace a descriptor under an arbitrary existing UUID, and descriptor PUT cannot
                    // change Namespace/CodeValue identity. Deleting by the same DocumentUuid plus
                    // ResourceKeyId after authorizing the locked row therefore does not allow an
                    // unauthorized replacement-delete path. An ownership-only configuration takes this path
                    // too: deleting without resolving and locking the target would skip its check entirely.
                    if (
                        storedNamespaceAuthorization is not null
                        || customViewAuthorization is not null
                        || storedOwnershipAuthorization is not null
                    )
                    {
                        var resolvedDeleteTarget = await RelationalDocumentUuidLookupSupport
                            .TryResolveDeleteTargetAsync(
                                sessionCommandExecutor,
                                request.MappingSet,
                                request.Resource,
                                request.DocumentUuid,
                                cancellationToken
                            )
                            .ConfigureAwait(false);

                        if (resolvedDeleteTarget is null)
                        {
                            outcome = new DeleteResult.DeleteFailureNotExists();
                        }
                        else if (
                            await RelationalWriteTargetLocking
                                .TryLockExistingTargetAsync(
                                    request.MappingSet.Key.Dialect,
                                    resolvedDeleteTarget.DocumentId,
                                    writeSession,
                                    cancellationToken
                                )
                                .ConfigureAwait(false)
                            is null
                        )
                        {
                            outcome = new DeleteResult.DeleteFailureNotExists();
                        }
                        else
                        {
                            // Configured order: the views configured at or before NamespaceBased, then the
                            // namespace check, then the rest, and ownership last among the AND filters whatever
                            // position CMS gave it. The first failure is the one reported.
                            outcome = await AuthorizeLockedDescriptorDeleteCustomViewsAsync(
                                    request,
                                    resolvedDeleteTarget.DocumentId,
                                    customViewsBeforeNamespace,
                                    customViewAuthorization,
                                    sessionCommandExecutor,
                                    cancellationToken
                                )
                                .ConfigureAwait(false)
                                ?? (
                                    storedNamespaceAuthorization is null
                                        ? null
                                        : MapDeleteNamespaceAuthorizationResult(
                                            await ExecuteDescriptorNamespaceAuthorizationAsync(
                                                    request.MappingSet,
                                                    resolvedDeleteTarget.DocumentId,
                                                    storedNamespaceAuthorization,
                                                    proposedNamespace: null,
                                                    sessionCommandExecutor,
                                                    cancellationToken
                                                )
                                                .ConfigureAwait(false)
                                        )
                                )
                                ?? await AuthorizeLockedDescriptorDeleteCustomViewsAsync(
                                        request,
                                        resolvedDeleteTarget.DocumentId,
                                        customViewsAfterNamespace,
                                        customViewAuthorization,
                                        sessionCommandExecutor,
                                        cancellationToken
                                    )
                                    .ConfigureAwait(false)
                                ?? (
                                    storedOwnershipAuthorization is null
                                        ? null
                                        : MapDeleteOwnershipAuthorizationResult(
                                            await ExecuteDescriptorOwnershipAuthorizationAsync(
                                                    request.MappingSet,
                                                    resolvedDeleteTarget.DocumentId,
                                                    storedOwnershipAuthorization,
                                                    sessionCommandExecutor,
                                                    cancellationToken
                                                )
                                                .ConfigureAwait(false)
                                        )
                                )
                                ?? await ExecuteDescriptorDeleteCommandAsync(
                                        request,
                                        resourceKeyId,
                                        sessionCommandExecutor,
                                        cancellationToken
                                    )
                                    .ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        outcome = await ExecuteDescriptorDeleteCommandAsync(
                                request,
                                resourceKeyId,
                                sessionCommandExecutor,
                                cancellationToken
                            )
                            .ConfigureAwait(false);
                    }
                }
                else
                {
                    var preconditionResult = await ResolveLockedDescriptorForPreconditionAsync(
                            request.MappingSet,
                            request.Resource,
                            request.DocumentUuid,
                            DescriptorPreconditionTargetKind.Delete,
                            ifMatch,
                            writeSession,
                            cancellationToken,
                            // DELETE has no profile lens, so the current etag is unprofiled.
                            profileName: null,
                            storedNamespaceAuthorization: storedNamespaceAuthorization,
                            customViewAuthorization: customViewAuthorization,
                            storedOwnershipAuthorization: storedOwnershipAuthorization
                        )
                        .ConfigureAwait(false);

                    outcome = preconditionResult switch
                    {
                        // RFC 9110 §13.1.1 If-Match: * requires the target to exist; a wildcard against a
                        // missing DELETE target yields the precondition-failed (412) result rather
                        // than not-exists (404).
                        DescriptorLockedPreconditionResult.NotFound
                        or DescriptorLockedPreconditionResult.MissingDocument => ifMatch.IsWildcard
                            ? new DeleteResult.DeleteFailureETagMisMatch(
                                ETagPreconditionFailureReason.TargetDoesNotExist
                            )
                            : new DeleteResult.DeleteFailureNotExists(),
                        DescriptorLockedPreconditionResult.MissingDescriptor(var documentId) =>
                            new DeleteResult.UnknownFailure(
                                BuildMissingDescriptorMessage(request.Resource, documentId)
                            ),
                        DescriptorLockedPreconditionResult.NamespaceNotAuthorized(var namespaceFailure) =>
                            new DeleteResult.DeleteFailureNamespaceNotAuthorized(namespaceFailure),
                        DescriptorLockedPreconditionResult.NamespaceAuthorizationInvalid(
                            var failureMessage,
                            var diagnostics
                        ) => new DeleteResult.DeleteFailureSecurityConfiguration(
                            [failureMessage],
                            diagnostics
                        ),
                        DescriptorLockedPreconditionResult.CustomViewNotAuthorized(var customViewFailure) =>
                            new DeleteResult.DeleteFailureCustomViewNotAuthorized(customViewFailure),
                        DescriptorLockedPreconditionResult.CustomViewAuthorizationInvalid(
                            var failureMessage,
                            var diagnostics
                        ) => new DeleteResult.DeleteFailureSecurityConfiguration(
                            [failureMessage],
                            diagnostics
                        ),
                        DescriptorLockedPreconditionResult.Mismatch(var reason) =>
                            new DeleteResult.DeleteFailureETagMisMatch(reason),
                        DescriptorLockedPreconditionResult.OwnershipNotAuthorized(var ownershipFailure) =>
                            new DeleteResult.DeleteFailureOwnershipNotAuthorized(ownershipFailure),
                        DescriptorLockedPreconditionResult.OwnershipAuthorizationInvalid(
                            var failureMessage,
                            var diagnostics
                        ) => new DeleteResult.DeleteFailureSecurityConfiguration(
                            [failureMessage],
                            diagnostics
                        ),
                        DescriptorLockedPreconditionResult.Loaded =>
                            await ExecuteDescriptorDeleteCommandAsync(
                                    request,
                                    resourceKeyId,
                                    sessionCommandExecutor,
                                    cancellationToken
                                )
                                .ConfigureAwait(false),
                        _ => throw new InvalidOperationException(
                            $"Unexpected locked descriptor precondition result type '{preconditionResult.GetType().Name}'."
                        ),
                    };
                }
            }
            catch (DbException ex) when (_writeExceptionClassifier.IsTransientFailure(ex))
            {
                _logger.LogDebug(
                    ex,
                    "Transient conflict resolving descriptor DELETE target for {DocumentUuid} - {TraceId}",
                    request.DocumentUuid.Value,
                    LoggingSanitizer.SanitizeCorrelationId(request.TraceId.Value)
                );

                await TryRollbackAsync(writeSession, cancellationToken).ConfigureAwait(false);
                return new DeleteResult.DeleteFailureWriteConflict(
                    _writeExceptionClassifier.GetTransientFailureCause(ex)
                );
            }
            catch (DbException ex)
            {
                _logger.LogError(
                    ex,
                    "Database error resolving descriptor DELETE target for {DocumentUuid} - {TraceId}",
                    request.DocumentUuid.Value,
                    LoggingSanitizer.SanitizeCorrelationId(request.TraceId.Value)
                );

                await TryRollbackAsync(writeSession, cancellationToken).ConfigureAwait(false);
                return new DeleteResult.UnknownFailure(
                    "An unexpected error occurred while processing the delete request."
                );
            }

            if (outcome is DeleteResult.DeleteSuccess)
            {
                try
                {
                    writeSession.SetCanonicalWriteKind(CanonicalWriteKind.Applied);
                    await writeSession.CommitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (DbException ex) when (_writeExceptionClassifier.IsTransientFailure(ex))
                {
                    _logger.LogDebug(
                        ex,
                        "Transient conflict committing descriptor DELETE for {DocumentUuid} - {TraceId}",
                        request.DocumentUuid.Value,
                        LoggingSanitizer.SanitizeCorrelationId(request.TraceId.Value)
                    );

                    return new DeleteResult.DeleteFailureWriteConflict(
                        _writeExceptionClassifier.GetTransientFailureCause(ex)
                    );
                }
                catch (DbException ex)
                {
                    _logger.LogError(
                        ex,
                        "Database error committing descriptor DELETE for {DocumentUuid} - {TraceId}",
                        request.DocumentUuid.Value,
                        LoggingSanitizer.SanitizeCorrelationId(request.TraceId.Value)
                    );

                    return new DeleteResult.UnknownFailure(
                        "An unexpected error occurred while processing the delete request."
                    );
                }
            }
            else
            {
                await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }

            return outcome;
        }
    }

    private async Task<DescriptorLockedPreconditionResult> ResolveLockedDescriptorForPreconditionAsync(
        MappingSet mappingSet,
        QualifiedResourceName resource,
        DocumentUuid documentUuid,
        DescriptorPreconditionTargetKind targetKind,
        WritePrecondition precondition,
        IRelationalWriteSession writeSession,
        CancellationToken cancellationToken,
        string? profileName = null,
        RelationalWriteNamespaceAuthorization? storedNamespaceAuthorization = null,
        RelationalWriteNamespaceAuthorization? proposedNamespaceAuthorization = null,
        ExtractedDescriptorBody? body = null,
        RelationalCustomViewAuthorization? customViewAuthorization = null,
        DescriptorPostTargetSelection? postTargetSelection = null,
        RelationalOwnershipAuthorization? storedOwnershipAuthorization = null
    )
    {
        ArgumentNullException.ThrowIfNull(mappingSet);
        ArgumentNullException.ThrowIfNull(precondition);
        ArgumentNullException.ThrowIfNull(writeSession);

        // POST only, and set from the branch the resolved target selects below.
        UpsertResult? deferredStoredOwnershipFailureResult = null;
        UpsertResult? deferredCreateOwnershipFailureResult = null;

        var sessionCommandExecutor = writeSession.CreateCommandExecutor();
        RelationalWriteTargetContext targetContext;

        switch (targetKind)
        {
            case DescriptorPreconditionTargetKind.Post:
                if (body is null)
                {
                    throw new InvalidOperationException(
                        "Descriptor POST requires the request body for target context resolution."
                    );
                }

                var postTargetLookupResult = await RelationalWriteTargetLookupSupport
                    .ResolveDescriptorForPostAsync(
                        sessionCommandExecutor,
                        mappingSet,
                        resource,
                        body.Uri,
                        documentUuid,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                targetContext = TranslateDescriptorTargetContext(postTargetLookupResult, "POST");
                break;

            case DescriptorPreconditionTargetKind.Put:
                var putTargetLookupResult = await RelationalWriteTargetLookupSupport
                    .ResolveForPutAsync(
                        sessionCommandExecutor,
                        mappingSet,
                        resource,
                        documentUuid,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                if (putTargetLookupResult is RelationalWriteTargetLookupResult.NotFound)
                {
                    return DescriptorLockedPreconditionResult.NotFound.Instance;
                }

                targetContext = TranslateDescriptorTargetContext(putTargetLookupResult, "PUT");
                break;

            case DescriptorPreconditionTargetKind.Delete:
                var resolvedDeleteTarget = await RelationalDocumentUuidLookupSupport
                    .TryResolveDeleteTargetAsync(
                        sessionCommandExecutor,
                        mappingSet,
                        resource,
                        documentUuid,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                if (resolvedDeleteTarget is null)
                {
                    return DescriptorLockedPreconditionResult.NotFound.Instance;
                }

                targetContext = new RelationalWriteTargetContext.ExistingDocument(
                    resolvedDeleteTarget.DocumentId,
                    documentUuid
                );
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(targetKind), targetKind, null);
        }

        // A POST applies the authorization of the branch the target it just resolved selects, before any stored
        // check, proposed check, or precondition compare runs against that target.
        if (postTargetSelection is not null)
        {
            switch (postTargetSelection.Select(targetContext))
            {
                case DescriptorPostBranch.Immediate immediate:
                    return new DescriptorLockedPreconditionResult.BranchImmediate(immediate);
                case DescriptorPostBranch.Authorized authorized:
                    storedNamespaceAuthorization = authorized.StoredNamespaceAuthorization;
                    proposedNamespaceAuthorization = authorized.ProposedNamespaceAuthorization;
                    customViewAuthorization = authorized.CustomViewAuthorization;
                    storedOwnershipAuthorization = authorized.StoredOwnershipAuthorization;
                    deferredStoredOwnershipFailureResult = authorized.DeferredStoredOwnershipFailureResult;
                    deferredCreateOwnershipFailureResult = authorized.DeferredCreateOwnershipFailureResult;
                    break;
            }
        }

        var (customViewsBeforeNamespace, customViewsAfterNamespace) = PartitionDescriptorCustomViewRuns(
            customViewAuthorization,
            storedNamespaceAuthorization
        );

        if (targetContext is RelationalWriteTargetContext.CreateNew)
        {
            // POST with If-Match where no existing document was found normally returns ETagMisMatch.
            // The configured proposed-value filters run before the precondition outcome, so an
            // authorization denial (403) precedes it. Which of those filters answers is decided by
            // CMS-configured order, below. The proposed namespace check is a single statement against the
            // dialect's namespace authorization SQL and needs no row lookup.
            // Same deterministic denial as the non-precondition create path: no row exists yet, so no view row
            // can reference it. It and the proposed namespace check run in CMS-configured order, so whichever is
            // configured first is the one that answers.
            var createSelfBasisDenial = FindSelfBasisProposedCheck(customViewAuthorization);

            if (
                createSelfBasisDenial is not null
                && !NamespacePrecedesSelfBasisDenial(proposedNamespaceAuthorization, createSelfBasisDenial)
            )
            {
                return await BuildSelfBasisCreateDenialResultAsync(
                        mappingSet,
                        createSelfBasisDenial,
                        static failure => new DescriptorLockedPreconditionResult.CustomViewNotAuthorized(
                            failure
                        ),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            if (proposedNamespaceAuthorization is not null)
            {
                var preconditionFromProposed = await EvaluateNamespaceAuthorizationAsync(
                        mappingSet,
                        documentId: 0L,
                        proposedNamespaceAuthorization,
                        body?.Namespace,
                        sessionCommandExecutor,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                if (preconditionFromProposed is not null)
                {
                    return preconditionFromProposed;
                }
            }

            if (createSelfBasisDenial is not null)
            {
                return await BuildSelfBasisCreateDenialResultAsync(
                        mappingSet,
                        createSelfBasisDenial,
                        static failure => new DescriptorLockedPreconditionResult.CustomViewNotAuthorized(
                            failure
                        ),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            // The ownership slot of a create: after every proposed filter, and ahead of the precondition
            // outcome, so the 403 or cap 500 precedes an If-Match 412.
            if (deferredCreateOwnershipFailureResult is not null)
            {
                return new DescriptorLockedPreconditionResult.DeferredPostOwnershipFailure(
                    deferredCreateOwnershipFailureResult
                );
            }

            // If-Match on an insert has no current representation to match, so it fails (412).
            return new DescriptorLockedPreconditionResult.Mismatch(
                ETagPreconditionFailureReason.TargetDoesNotExist
            );
        }

        if (targetContext is not RelationalWriteTargetContext.ExistingDocument existingTargetContext)
        {
            throw new InvalidOperationException(
                $"Unexpected target context type '{targetContext.GetType().Name}' for descriptor {targetKind}."
            );
        }

        var lockedCurrentState = await LoadLockedDescriptorCurrentStateAsync(
                mappingSet.Key.Dialect,
                mappingSet.Key.EffectiveSchemaHash,
                profileName,
                existingTargetContext.DocumentId,
                writeSession,
                cancellationToken
            )
            .ConfigureAwait(false);

        BoundDescriptorBody? bound = null;

        // Namespace authorization AND-composes before the If-Match precondition: run the stored and
        // proposed namespace checks against the locked target so a namespace denial (403) is returned
        // ahead of a stale-ETag mismatch (412). Only run them once the row is loaded; a missing row
        // falls through to the existing not-found/not-exists handling.
        if (lockedCurrentState is DescriptorCurrentStateLoadResult.Loaded(var loadedPersisted, _))
        {
            // Custom views AND-compose with NamespaceBased in CMS-configured order, so those configured at or
            // before it run first and those configured after it run once the stored namespace check has
            // authorized. The whole stored sequence completes before any proposed check runs.
            var preconditionFromEarlyCustomViews = await EvaluateLockedCustomViewAuthorizationAsync(
                    mappingSet,
                    existingTargetContext.DocumentId,
                    customViewsBeforeNamespace,
                    customViewAuthorization,
                    sessionCommandExecutor,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (preconditionFromEarlyCustomViews is not null)
            {
                return preconditionFromEarlyCustomViews;
            }

            if (storedNamespaceAuthorization is not null)
            {
                var preconditionFromStored = await EvaluateNamespaceAuthorizationAsync(
                        mappingSet,
                        existingTargetContext.DocumentId,
                        storedNamespaceAuthorization,
                        proposedNamespace: null,
                        sessionCommandExecutor,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                if (preconditionFromStored is not null)
                {
                    return preconditionFromStored;
                }
            }

            var preconditionFromLateCustomViews = await EvaluateLockedCustomViewAuthorizationAsync(
                    mappingSet,
                    existingTargetContext.DocumentId,
                    customViewsAfterNamespace,
                    customViewAuthorization,
                    sessionCommandExecutor,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (preconditionFromLateCustomViews is not null)
            {
                return preconditionFromLateCustomViews;
            }

            // The ownership slot of the stored sequence: after every stored custom view and the stored namespace
            // check, before the proposed check, as the regular path orders its stored checks. A deferred cap
            // stands in for the check a POST could not parameterize.
            if (deferredStoredOwnershipFailureResult is not null)
            {
                return new DescriptorLockedPreconditionResult.DeferredPostOwnershipFailure(
                    deferredStoredOwnershipFailureResult
                );
            }

            if (storedOwnershipAuthorization is not null)
            {
                var preconditionFromOwnership = await EvaluateLockedOwnershipAuthorizationAsync(
                        mappingSet,
                        existingTargetContext.DocumentId,
                        storedOwnershipAuthorization,
                        sessionCommandExecutor,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                if (preconditionFromOwnership is not null)
                {
                    return preconditionFromOwnership;
                }
            }

            // The engine's descriptor-identity verdict binds the stored identity before the proposed check
            // reads the request's namespace, so a value that is never written cannot be denied.
            if (body is not null)
            {
                bound = await BindDescriptorIdentityAsync(
                        mappingSet,
                        resource,
                        targetKind,
                        body,
                        loadedPersisted,
                        existingTargetContext.DocumentId,
                        sessionCommandExecutor,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            // Last, because it reads the request's proposed value: every stored check has to have answered
            // against the locked row first, or a proposed denial would mask the stored custom-view answer
            // configured after NamespaceBased — including the 500 a nonconforming view behind it owes.
            if (proposedNamespaceAuthorization is not null)
            {
                var preconditionFromProposed = await EvaluateNamespaceAuthorizationAsync(
                        mappingSet,
                        existingTargetContext.DocumentId,
                        proposedNamespaceAuthorization,
                        bound?.Body.Namespace,
                        sessionCommandExecutor,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                if (preconditionFromProposed is not null)
                {
                    return preconditionFromProposed;
                }
            }
        }

        return lockedCurrentState switch
        {
            DescriptorCurrentStateLoadResult.MissingDocument => DescriptorLockedPreconditionResult
                .MissingDocument
                .Instance,
            DescriptorCurrentStateLoadResult.MissingDescriptor =>
                new DescriptorLockedPreconditionResult.MissingDescriptor(existingTargetContext.DocumentId),
            DescriptorCurrentStateLoadResult.Loaded(var persisted, var currentEtag) =>
                EvaluateDescriptorPreconditionWithLogging(
                    precondition,
                    existingTargetContext,
                    persisted,
                    currentEtag,
                    bound,
                    _logger
                ),
            _ => throw new InvalidOperationException(
                $"Unexpected locked descriptor state result type '{lockedCurrentState.GetType().Name}'."
            ),
        };
    }

    private static DescriptorLockedPreconditionResult EvaluateDescriptorPreconditionWithLogging(
        WritePrecondition precondition,
        RelationalWriteTargetContext.ExistingDocument targetContext,
        PersistedDescriptorState persisted,
        string currentEtag,
        BoundDescriptorBody? bound,
        ILogger logger
    )
    {
        var isSatisfied = EtagPreconditionEvaluator.IsSatisfied(precondition, currentEtag);

        if (logger.IsEnabled(LogLevel.Debug))
        {
            var clientTag = precondition switch
            {
                WritePrecondition.IfMatch m => m.IsWildcard ? "*" : m.Value,
                _ => "(none)",
            };
            logger.LogDebug(
                "Descriptor etag precondition for document {DocumentId}: "
                    + "clientTag={ClientTag}, currentTag={CurrentTag}, satisfied={IsSatisfied}",
                targetContext.DocumentId,
                LoggingSanitizer.SanitizeInternalValueForLogging(clientTag),
                currentEtag,
                isSatisfied
            );
        }

        return isSatisfied
            ? new DescriptorLockedPreconditionResult.Loaded(targetContext, persisted, currentEtag, bound)
            : new DescriptorLockedPreconditionResult.Mismatch(
                EtagPreconditionEvaluator.GetFailureReason(precondition)
            );
    }

    private static RelationalWriteTargetContext TranslateDescriptorTargetContext(
        RelationalWriteTargetLookupResult targetLookupResult,
        string operationLabel
    ) =>
        RelationalWriteSupport.TryTranslateTargetContext(targetLookupResult)
        ?? throw new InvalidOperationException(
            $"Unexpected target lookup result type '{targetLookupResult.GetType().Name}' for descriptor {operationLabel}."
        );

    private static RelationalCommand BuildDescriptorDeleteCommand(
        SqlDialect dialect,
        DocumentUuid documentUuid,
        short resourceKeyId
    )
    {
        return OrderedDeleteCommandBuilder.BuildDescriptorDeleteCommand(dialect, documentUuid, resourceKeyId);
    }

    private Task<DeleteResult> ExecuteDescriptorDeleteCommandAsync(
        DescriptorDeleteRequest request,
        short resourceKeyId,
        IRelationalCommandExecutor sessionCommandExecutor,
        CancellationToken cancellationToken
    ) =>
        RelationalDeleteExecution.TryExecuteAsync(
            sessionCommandExecutor,
            BuildDescriptorDeleteCommand(sessionCommandExecutor.Dialect, request.DocumentUuid, resourceKeyId),
            _writeExceptionClassifier,
            _deleteConstraintResolver,
            request.MappingSet.Model,
            _logger,
            request.DocumentUuid,
            request.TraceId,
            DeleteTargetKind.Descriptor,
            cancellationToken
        );

    /// <summary>
    /// Plans descriptor DELETE namespace authorization through the relational authorization
    /// orchestrator before the write session opens. Strategies other than <c>NamespaceBased</c> /
    /// <c>NoFurtherAuthorizationRequired</c> fail closed; the namespace planner terminals
    /// (no configured prefixes, no usable root column, MSSQL prefix cap) short-circuit with no DB
    /// roundtrip.
    /// </summary>
    private static DescriptorDeleteAuthorizationPreflightResult AuthorizeDescriptorDeletePreflight(
        DescriptorDeleteRequest request
    )
    {
        var configuredAuthorizationStrategies = ConfiguredAuthorizationStrategyAdapter.Adapt(
            request.AuthorizationStrategyEvaluators
        );
        var orchestratorOutcome = RelationalAuthorizationPlanner.Plan(
            request.MappingSet,
            request.MappingSet.GetConcreteResourceModelOrThrow(request.Resource),
            NamespaceAuthorizationOperation.Delete,
            configuredAuthorizationStrategies,
            request.RelationalAuthorizationContext
        );

        return orchestratorOutcome switch
        {
            RelationalAuthorizationPlanOutcome.NoUsableRootColumn noUsableRoot => DeleteTerminal(
                request,
                new DeleteResult.DeleteFailureSecurityConfiguration(
                    [
                        NamespaceAuthorizationSecurityConfigurationMessages.NoUsableRootColumn(
                            RelationalWriteSupport.FormatResource(noUsableRoot.Resource)
                        ),
                    ],
                    RelationalReadGuardrails.BuildNoUsableRootColumnDiagnostics(noUsableRoot.Resource)
                ),
                noUsableRoot.CustomViewStrategies,
                noUsableRoot.RawConfiguredIndex
            ),
            RelationalAuthorizationPlanOutcome.NoPrefixesConfigured noPrefixes => DeleteTerminal(
                request,
                new DeleteResult.DeleteFailureNamespaceNotAuthorized(
                    NamespaceAuthorizationFactory.NoPrefixesConfiguredFailure(noPrefixes.StrategyName)
                ),
                noPrefixes.CustomViewStrategies,
                noPrefixes.RawConfiguredIndex
            ),
            // The ownership token cap, reported before the write session opens. Every resolved view runs before
            // this terminal: OwnershipBased executes last among the AND strategies whatever position it is
            // configured at.
            RelationalAuthorizationPlanOutcome.OwnershipTokenCapExceeded ownershipTokenCapExceeded =>
                DeleteTerminal(
                    request,
                    new DeleteResult.DeleteFailureSecurityConfiguration(
                        [
                            OwnershipAuthorizationSecurityConfigurationMessages.TokenCapExceeded(
                                ownershipTokenCapExceeded.OwnershipTokenCount
                            ),
                        ],
                        AuthorizationSecurityConfigurationDiagnostics.ForOwnershipTokenParameterization(
                            AuthorizationSecurityConfigurationDiagnostics.OwnershipTokenCapExceeded
                        )
                    ),
                    ownershipTokenCapExceeded.CustomViewStrategies,
                    int.MaxValue
                ),
            RelationalAuthorizationPlanOutcome.Plan plan
                when RelationalReadGuardrails.HasDescriptorUnsupportedNonNamespaceStrategies(
                    plan.NonNamespaceConfiguredStrategies
                ) => DeleteTerminal(
                request,
                new DeleteResult.DeleteFailureNotImplemented(
                    RelationalReadGuardrails.BuildAuthorizationNotImplementedMessage(
                        request.Resource,
                        request.AuthorizationStrategyEvaluators,
                        "descriptor DELETE",
                        "DELETE",
                        plan.CustomViewStrategies
                    )
                ),
                plan.CustomViewStrategies,
                // OwnershipBased executes last per auth.md regardless of configured position, so every
                // resolved view runs before this 501.
                int.MaxValue
            ),
            RelationalAuthorizationPlanOutcome.Plan plan => AuthorizeDescriptorDeletePlanPreflight(
                request,
                plan
            ),
            RelationalAuthorizationPlanOutcome.StillUnsupported stillUnsupported => DeleteTerminal(
                request,
                new DeleteResult.DeleteFailureNotImplemented(
                    RelationalReadGuardrails.BuildAuthorizationNotImplementedMessage(
                        request.Resource,
                        request.AuthorizationStrategyEvaluators,
                        "descriptor DELETE",
                        "DELETE",
                        stillUnsupported.RelationshipClassification.SupportedCustomViewStrategies
                    )
                ),
                stillUnsupported.RelationshipClassification.SupportedCustomViewStrategies,
                int.MaxValue
            ),
            RelationalAuthorizationPlanOutcome.SecurityConfigurationError securityConfigurationError =>
                DeleteTerminal(
                    request,
                    BuildDescriptorDeleteSecurityConfigurationError(
                        request.Resource,
                        securityConfigurationError
                    ),
                    securityConfigurationError.RelationshipClassification.SupportedCustomViewStrategies,
                    RelationalAuthorizationPlanner.EarliestSecurityConfigurationFailureIndex(
                        securityConfigurationError.RelationshipClassification.SecurityConfigurationFailures
                    )
                ),
            _ => throw new InvalidOperationException(
                $"Unsupported relational authorization plan outcome '{orchestratorOutcome.GetType().Name}'."
            ),
        };
    }

    /// <summary>
    /// Plans the single-record stored custom-view checks descriptor DELETE executes, or reports the
    /// security-configuration failure that stops the delete.
    /// </summary>
    private static bool TryPlanDescriptorDeleteCustomViews(
        DescriptorDeleteRequest request,
        IReadOnlyList<SupportedCustomViewAuthorizationStrategy> customViewStrategies,
        out RelationalCustomViewAuthorization? customViewAuthorization,
        out DeleteResult? securityConfigurationFailure,
        out IReadOnlyList<SingleRecordCustomViewAuthorizationCheckSpec> checksToValidateBeforeFailure
    )
    {
        customViewAuthorization = null;
        securityConfigurationFailure = null;
        checksToValidateBeforeFailure = [];

        if (customViewStrategies.Count == 0)
        {
            return true;
        }

        var outcome = SingleRecordCustomViewAuthorizationPlanner.Plan(
            request.MappingSet,
            request.MappingSet.GetConcreteResourceModelOrThrow(request.Resource),
            customViewStrategies,
            NamespaceAuthorizationOperation.Delete
        );

        if (
            outcome
            is SingleRecordCustomViewAuthorizationPlanOutcome.SecurityConfiguration configurationFailure
        )
        {
            securityConfigurationFailure = BuildDescriptorDeleteCustomViewSecurityConfigurationFailure(
                request.Resource,
                configurationFailure.Failures
            );
            // Views configured ahead of the earliest planning failure planned successfully and execute
            // first, so they are still validated before this failure is reported.
            checksToValidateBeforeFailure = SingleRecordChecksBeforeFailure(configurationFailure);
            return false;
        }

        var checks = ((SingleRecordCustomViewAuthorizationPlanOutcome.Plan)outcome).Checks;

        if (checks.Count > 0)
        {
            customViewAuthorization = new RelationalCustomViewAuthorization(checks);
        }

        return true;
    }

    /// <summary>
    /// Builds the DELETE terminal carrying the views configured strictly before
    /// <paramref name="terminalIndex"/>, so those views are validated before the terminal is reported. A
    /// planning failure among them replaces the terminal, matching how the descriptor read path orders the two.
    /// </summary>
    private static DescriptorDeleteAuthorizationPreflightResult DeleteTerminal(
        DescriptorDeleteRequest request,
        DeleteResult result,
        IReadOnlyList<SupportedCustomViewAuthorizationStrategy> customViewStrategies,
        int terminalIndex
    )
    {
        var strategiesToValidate = CustomViewAuthorizationTerminalOrdering.CustomViewsBeforeTerminal(
            customViewStrategies,
            terminalIndex
        );

        if (strategiesToValidate.Count == 0)
        {
            return new DescriptorDeleteAuthorizationPreflightResult.Stop(result);
        }

        var outcome = CustomViewAuthorizationPlanner.Plan(
            request.MappingSet,
            request.MappingSet.GetConcreteResourceModelOrThrow(request.Resource),
            strategiesToValidate
        );

        if (outcome is CustomViewAuthorizationPlanOutcome.SecurityConfiguration customViewSecurity)
        {
            return new DescriptorDeleteAuthorizationPreflightResult.Stop(
                BuildDescriptorDeleteCustomViewSecurityConfigurationFailure(
                    request.Resource,
                    customViewSecurity.Failures
                ),
                PageDocumentIdCustomViewAdapter.AdaptFromChecks(
                    CustomViewAuthorizationTerminalOrdering.ChecksBeforeTerminal(
                        customViewSecurity.PlannedChecks,
                        RelationalAuthorizationPlanner.EarliestSecurityConfigurationFailureIndex(
                            customViewSecurity.Failures
                        )
                    )
                )
            );
        }

        return new DescriptorDeleteAuthorizationPreflightResult.Stop(
            result,
            PageDocumentIdCustomViewAdapter.AdaptFromChecks(
                ((CustomViewAuthorizationPlanOutcome.Plan)outcome).Checks
            )
        );
    }

    /// <summary>
    /// A custom-view planning failure reported as a descriptor DELETE security-configuration result.
    /// <see cref="RelationshipAuthorizationFailureKind.NoCustomViewJoinPath"/> keeps the specific join-path
    /// message; every other kind keeps the guardrail's unknown-strategy wording.
    /// </summary>
    private static DeleteResult.DeleteFailureSecurityConfiguration BuildDescriptorDeleteCustomViewSecurityConfigurationFailure(
        QualifiedResourceName resource,
        IReadOnlyList<RelationshipAuthorizationFailureMetadata> failures
    )
    {
        var guardrailFailure = RelationalReadGuardrails.BuildSecurityConfigurationFailure(
            resource,
            [],
            new RelationshipAuthorizationClassification(
                RelationshipAuthorizationClassificationOutcome.SecurityConfigurationError,
                [],
                [],
                [],
                [],
                failures
            )
        );

        string[] joinPathErrors =
        [
            .. failures
                .Where(static failure =>
                    failure.FailureKind is RelationshipAuthorizationFailureKind.NoCustomViewJoinPath
                )
                .Select(static failure =>
                    CustomViewAuthorizationFailureMessages.NoJoinPath(failure, "descriptor DELETE")
                ),
        ];

        return new DeleteResult.DeleteFailureSecurityConfiguration(
            joinPathErrors.Length == 0 ? guardrailFailure.Errors : joinPathErrors,
            guardrailFailure.Diagnostics
        );
    }

    /// <summary>
    /// Every planned single-record check, for terminals that all resolved views execute ahead of.
    /// </summary>
    private static IReadOnlyList<SingleRecordCustomViewAuthorizationCheckSpec> AllSingleRecordChecks(
        RelationalCustomViewAuthorization? customViewAuthorization
    ) => customViewAuthorization?.Checks ?? [];

    /// <summary>
    /// The planned single-record checks configured strictly before the earliest planning failure. Those views
    /// planned successfully and execute first, so they are validated even though a later one cannot plan.
    /// </summary>
    private static IReadOnlyList<SingleRecordCustomViewAuthorizationCheckSpec> SingleRecordChecksBeforeFailure(
        SingleRecordCustomViewAuthorizationPlanOutcome.SecurityConfiguration configurationFailure
    )
    {
        var earliestFailureIndex = RelationalAuthorizationPlanner.EarliestSecurityConfigurationFailureIndex(
            configurationFailure.Failures
        );

        return
        [
            .. configurationFailure.PlannedChecks.Where(check =>
                check.ConfiguredStrategy.RawConfiguredIndex < earliestFailureIndex
            ),
        ];
    }

    /// <summary>
    /// Carries single-record checks on a write planning failure so the async caller validates them before
    /// reporting it. Only the security-configuration outcome can carry them, which is the only outcome the
    /// single-record planner produces on failure.
    /// </summary>
    private static DescriptorWriteAuthorizationPreflightOutcome WithSingleRecordChecksToValidate(
        DescriptorWriteAuthorizationPreflightOutcome outcome,
        IReadOnlyList<SingleRecordCustomViewAuthorizationCheckSpec> checks
    ) =>
        outcome is DescriptorWriteAuthorizationPreflightOutcome.SecurityConfigurationError configurationError
            ? configurationError with
            {
                SingleRecordCustomViewChecksToValidate = checks,
            }
            : outcome;

    /// <summary>
    /// Validates single-record checks that execute ahead of a descriptor write planning failure. These are
    /// single-record specs, so they take the single-record validator rather than the page-query one. A null
    /// validation executor keeps the existing no-op behavior.
    /// </summary>
    private Task ValidateSingleRecordDescriptorWriteCustomViewsAsync(
        MappingSet mappingSet,
        IReadOnlyList<SingleRecordCustomViewAuthorizationCheckSpec> checks,
        CancellationToken cancellationToken
    ) =>
        _customViewValidationCommandExecutor is null
            ? Task.CompletedTask
            : CustomViewAuthorizationValidator.ValidateSingleRecordAsync(
                _customViewValidationCommandExecutor,
                mappingSet.Key.Dialect,
                checks,
                cancellationToken
            );

    /// <summary>
    /// Validates the views a terminal carries. A null or empty list is a no-op, so every terminal can route
    /// through this unconditionally.
    /// </summary>
    private Task ValidateDescriptorWriteCustomViewsAsync(
        MappingSet mappingSet,
        IReadOnlyList<PageDocumentIdAuthorizationCustomViewCheck>? customViewChecks,
        CancellationToken cancellationToken
    ) =>
        _customViewValidationCommandExecutor is null
            ? Task.CompletedTask
            : CustomViewAuthorizationValidator.ValidateAsync(
                _customViewValidationCommandExecutor,
                mappingSet.Key.Dialect,
                customViewChecks,
                cancellationToken
            );

    /// <summary>
    /// Runs one ordered segment of stored custom-view membership checks against the locked target.
    /// </summary>
    /// <remarks>
    /// The executor is bound to the write session, not to a fresh connection: the target row is locked inside
    /// this transaction, so a check issued on any other connection would either block or read a row the
    /// transaction has not committed. Its validation probe is the opposite — it reads the catalog rather than the
    /// locked row, so it takes the fresh executor the terminals already validate on.
    /// </remarks>
    private Task<CustomViewAuthorizationExecutionResult> ExecuteDescriptorCustomViewAuthorizationAsync(
        MappingSet mappingSet,
        long documentId,
        IReadOnlyList<SingleRecordCustomViewAuthorizationCheckSpec> runChecks,
        IReadOnlyList<SingleRecordCustomViewAuthorizationCheckSpec> plannedChecks,
        IRelationalCommandExecutor sessionCommandExecutor,
        CancellationToken cancellationToken
    ) =>
        new CustomViewAuthorizationExecutor(
            sessionCommandExecutor,
            _relationshipAuthorizationProviderFailureExtractor,
            _customViewValidationCommandExecutor,
            _writeExceptionClassifier
        ).ExecuteAsync(
            new CustomViewAuthorizationExecutionRequest(mappingSet, documentId, runChecks, plannedChecks),
            cancellationToken
        );

    /// <summary>
    /// Splits a delete's planned custom-view checks around the namespace check's configured position. Both are
    /// AND filters executing in CMS-configured order, and the first failure is the one reported.
    /// </summary>
    private static (
        IReadOnlyList<SingleRecordCustomViewAuthorizationCheckSpec> Before,
        IReadOnlyList<SingleRecordCustomViewAuthorizationCheckSpec> After
    ) PartitionDescriptorCustomViewRuns(
        RelationalCustomViewAuthorization? customViewAuthorization,
        RelationalWriteNamespaceAuthorization? namespaceAuthorization
    )
    {
        if (customViewAuthorization is null)
        {
            return ([], []);
        }

        return namespaceAuthorization is { Checks.Count: > 0 } namespaceChecks
            ? CustomViewAuthorizationCheckSplitter.PartitionByConfiguredIndex(
                customViewAuthorization.StoredChecks,
                namespaceChecks.Checks[0].RawConfiguredIndex
            )
            : (customViewAuthorization.StoredChecks, []);
    }

    /// <summary>
    /// Runs one ordered custom-view segment inside a descriptor DELETE's locked-target boundary, answering
    /// with the caller-visible failure or <see langword="null"/> when the segment authorizes.
    /// </summary>
    private async Task<DeleteResult?> AuthorizeLockedDescriptorDeleteCustomViewsAsync(
        DescriptorDeleteRequest request,
        long documentId,
        IReadOnlyList<SingleRecordCustomViewAuthorizationCheckSpec> runChecks,
        RelationalCustomViewAuthorization? customViewAuthorization,
        IRelationalCommandExecutor sessionCommandExecutor,
        CancellationToken cancellationToken
    )
    {
        if (runChecks.Count == 0 || customViewAuthorization is null)
        {
            return null;
        }

        var result = await ExecuteDescriptorCustomViewAuthorizationAsync(
                request.MappingSet,
                documentId,
                runChecks,
                customViewAuthorization.Checks,
                sessionCommandExecutor,
                cancellationToken
            )
            .ConfigureAwait(false);

        return result switch
        {
            CustomViewAuthorizationExecutionResult.Authorized => null,
            CustomViewAuthorizationExecutionResult.NotAuthorized notAuthorized =>
                new DeleteResult.DeleteFailureCustomViewNotAuthorized(notAuthorized.Failure),
            CustomViewAuthorizationExecutionResult.InvalidAuthorizationFailure invalid =>
                new DeleteResult.DeleteFailureSecurityConfiguration(
                    [invalid.FailureMessage],
                    invalid.Diagnostics
                ),
            // The target was deleted between the resolve and this check, so there is nothing left to delete.
            CustomViewAuthorizationExecutionResult.StaleTarget => new DeleteResult.DeleteFailureNotExists(),
            _ => throw new InvalidOperationException(
                $"Unsupported custom view authorization execution result '{result.GetType().Name}'."
            ),
        };
    }

    /// <summary>
    /// The locked-precondition counterpart of
    /// <see cref="AuthorizeLockedDescriptorDeleteCustomViewsAsync"/>, shared by the verbs that authorize
    /// through the If-Match precondition helper.
    /// </summary>
    private async Task<DescriptorLockedPreconditionResult?> EvaluateLockedCustomViewAuthorizationAsync(
        MappingSet mappingSet,
        long documentId,
        IReadOnlyList<SingleRecordCustomViewAuthorizationCheckSpec> runChecks,
        RelationalCustomViewAuthorization? customViewAuthorization,
        IRelationalCommandExecutor sessionCommandExecutor,
        CancellationToken cancellationToken
    )
    {
        if (runChecks.Count == 0 || customViewAuthorization is null)
        {
            return null;
        }

        var result = await ExecuteDescriptorCustomViewAuthorizationAsync(
                mappingSet,
                documentId,
                runChecks,
                customViewAuthorization.Checks,
                sessionCommandExecutor,
                cancellationToken
            )
            .ConfigureAwait(false);

        return result switch
        {
            CustomViewAuthorizationExecutionResult.Authorized => null,
            CustomViewAuthorizationExecutionResult.NotAuthorized notAuthorized =>
                new DescriptorLockedPreconditionResult.CustomViewNotAuthorized(notAuthorized.Failure),
            CustomViewAuthorizationExecutionResult.InvalidAuthorizationFailure invalid =>
                new DescriptorLockedPreconditionResult.CustomViewAuthorizationInvalid(
                    invalid.FailureMessage,
                    invalid.Diagnostics
                ),
            CustomViewAuthorizationExecutionResult.StaleTarget => DescriptorLockedPreconditionResult
                .NotFound
                .Instance,
            _ => throw new InvalidOperationException(
                $"Unsupported custom view authorization execution result '{result.GetType().Name}'."
            ),
        };
    }

    private static DescriptorDeleteAuthorizationPreflightResult AuthorizeDescriptorDeletePlanPreflight(
        DescriptorDeleteRequest request,
        RelationalAuthorizationPlanOutcome.Plan plan
    )
    {
        if (
            !TryPlanDescriptorDeleteCustomViews(
                request,
                plan.CustomViewStrategies,
                out var customViewAuthorization,
                out var customViewPlanFailure,
                out var customViewChecksBeforePlanFailure
            )
        )
        {
            return new DescriptorDeleteAuthorizationPreflightResult.Stop(
                customViewPlanFailure!,
                [],
                customViewChecksBeforePlanFailure
            );
        }

        NamespacePrefixParameterization? namespacePrefixParameterization = null;

        if (
            plan.NamespaceChecks.Count > 0
            && !NamespacePrefixParameterizationPreflight.TryCreate(
                request.MappingSet.Key.Dialect,
                request.RelationalAuthorizationContext.NamespacePrefixes,
                out namespacePrefixParameterization,
                out var securityConfigurationMessage,
                out var securityConfigurationDiagnostics
            )
        )
        {
            return DeleteTerminal(
                request,
                new DeleteResult.DeleteFailureSecurityConfiguration(
                    [securityConfigurationMessage],
                    securityConfigurationDiagnostics
                ),
                plan.CustomViewStrategies,
                plan.NamespaceChecks[0].RawConfiguredIndex
            );
        }

        RelationalOwnershipAuthorization? storedOwnershipAuthorization = null;

        // After the namespace parameterization, because NamespaceBased executes ahead of OwnershipBased.
        if (plan.OwnershipCheck is { } ownershipCheck)
        {
            // Defensive: the planner reports an over-limit token list as its own terminal before handing back a
            // plan, so this fails only if that terminal were dropped — and then closed, after every view.
            if (
                !OwnershipTokenParameterizationPreflight.TryCreate(
                    request.MappingSet.Key.Dialect,
                    request.RelationalAuthorizationContext.OwnershipTokenIds,
                    out var ownershipTokenParameterization,
                    out var ownershipSecurityConfigurationMessage,
                    out var ownershipSecurityConfigurationDiagnostics
                )
            )
            {
                return DeleteTerminal(
                    request,
                    new DeleteResult.DeleteFailureSecurityConfiguration(
                        [ownershipSecurityConfigurationMessage],
                        ownershipSecurityConfigurationDiagnostics
                    ),
                    plan.CustomViewStrategies,
                    int.MaxValue
                );
            }

            storedOwnershipAuthorization = new RelationalOwnershipAuthorization(
                ownershipCheck,
                ownershipTokenParameterization
            );
        }

        return new DescriptorDeleteAuthorizationPreflightResult.Proceed(
            namespacePrefixParameterization is null
                ? null
                : new RelationalWriteNamespaceAuthorization(
                    plan.NamespaceChecks,
                    namespacePrefixParameterization
                ),
            customViewAuthorization
        )
        {
            StoredOwnershipAuthorization = storedOwnershipAuthorization,
        };
    }

    /// <summary>
    /// Runs the namespace authorization checks against the descriptor write session's command executor,
    /// composing inside the same transaction that resolved/locked the target document.
    /// </summary>
    private Task<NamespaceAuthorizationExecutionResult> ExecuteDescriptorNamespaceAuthorizationAsync(
        MappingSet mappingSet,
        long documentId,
        RelationalWriteNamespaceAuthorization namespaceAuthorization,
        string? proposedNamespace,
        IRelationalCommandExecutor sessionCommandExecutor,
        CancellationToken cancellationToken
    )
    {
        var namespaceExecutor = new NamespaceAuthorizationExecutor(
            sessionCommandExecutor,
            _relationshipAuthorizationProviderFailureExtractor
        );

        return namespaceExecutor.ExecuteAsync(
            new NamespaceAuthorizationExecutionRequest(
                mappingSet,
                documentId,
                proposedNamespace,
                namespaceAuthorization.Checks,
                namespaceAuthorization.NamespacePrefixParameterization,
                IsWrite: true
            ),
            cancellationToken
        );
    }

    private static DeleteResult? MapDeleteNamespaceAuthorizationResult(
        NamespaceAuthorizationExecutionResult executionResult
    ) =>
        MapNamespaceAuthorizationToResult<DeleteResult>(
            executionResult,
            static failure => new DeleteResult.DeleteFailureNamespaceNotAuthorized(failure),
            static (failureMessage, diagnostics) =>
                new DeleteResult.DeleteFailureSecurityConfiguration([failureMessage], diagnostics),
            static () => new DeleteResult.DeleteFailureNotExists()
        );

    private static DeleteResult? MapDeleteOwnershipAuthorizationResult(
        OwnershipAuthorizationExecutionResult executionResult
    ) =>
        MapOwnershipAuthorizationToResult<DeleteResult>(
            executionResult,
            static failure => new DeleteResult.DeleteFailureOwnershipNotAuthorized(failure),
            static (failureMessage, diagnostics) =>
                new DeleteResult.DeleteFailureSecurityConfiguration([failureMessage], diagnostics),
            static () => new DeleteResult.DeleteFailureNotExists()
        );

    private abstract record DescriptorDeleteAuthorizationPreflightResult
    {
        private DescriptorDeleteAuthorizationPreflightResult() { }

        /// <param name="CustomViewChecksToValidate">
        /// The views configured ahead of this terminal. They execute before it, so a missing or non-conforming
        /// view keeps its own 500 rather than being hidden by the terminal's response.
        /// </param>
        /// <param name="SingleRecordCustomViewChecksToValidate">
        /// Checks planned by the single-record planner, which the terminals reached through the page planner
        /// never carry. They take the single-record validator rather than the page-query one.
        /// </param>
        public sealed record Stop(
            DeleteResult Result,
            IReadOnlyList<PageDocumentIdAuthorizationCustomViewCheck> CustomViewChecksToValidate,
            IReadOnlyList<SingleRecordCustomViewAuthorizationCheckSpec> SingleRecordCustomViewChecksToValidate
        ) : DescriptorDeleteAuthorizationPreflightResult
        {
            public Stop(DeleteResult result)
                : this(result, [], []) { }

            public Stop(
                DeleteResult result,
                IReadOnlyList<PageDocumentIdAuthorizationCustomViewCheck> customViewChecksToValidate
            )
                : this(result, customViewChecksToValidate, []) { }
        }

        public sealed record Proceed(
            RelationalWriteNamespaceAuthorization? StoredNamespaceAuthorization,
            RelationalCustomViewAuthorization? CustomViewAuthorization
        ) : DescriptorDeleteAuthorizationPreflightResult
        {
            public Proceed(RelationalWriteNamespaceAuthorization? storedNamespaceAuthorization)
                : this(storedNamespaceAuthorization, null) { }

            /// <summary>
            /// The stored-stamp check run against the locked target after every custom-view and namespace
            /// check, or <see langword="null"/> when <c>OwnershipBased</c> is not planned.
            /// </summary>
            public RelationalOwnershipAuthorization? StoredOwnershipAuthorization { get; init; }
        }
    }

    /// <summary>
    /// Plans descriptor POST/PUT namespace authorization through the relational authorization
    /// orchestrator. Strategies other than <c>NamespaceBased</c> / <c>NoFurtherAuthorizationRequired</c>
    /// fail closed; the namespace planner terminals (no configured prefixes, no usable root column,
    /// MSSQL prefix cap) short-circuit with no DB roundtrip; otherwise the planner's checks are
    /// split into stored-value (locked target) and proposed-value (request body) namespace authorizations
    /// re-indexed from zero — custom-view checks keep their request-wide indexes instead, so both value
    /// sources can share one payload space — each executed as its own single-record statement inside the write
    /// session.
    /// </summary>
    /// <param name="isPost">
    /// A POST does not know yet whether it creates or updates, so the ownership token cap is deferred to the
    /// resolved target rather than reported at planning, and the create-side ownership verdict is decided
    /// alongside the stored-token check.
    /// </param>
    private static DescriptorWriteAuthorizationPreflightOutcome ResolveDescriptorWriteAuthorization(
        DescriptorWriteRequest request,
        NamespaceAuthorizationOperation operation,
        string operationLabel,
        string actionLabel,
        bool isPost = false
    )
    {
        var configuredAuthorizationStrategies = ConfiguredAuthorizationStrategyAdapter.Adapt(
            request.AuthorizationStrategyEvaluators
        );
        var orchestratorOutcome = RelationalAuthorizationPlanner.Plan(
            request.MappingSet,
            request.MappingSet.GetConcreteResourceModelOrThrow(request.Resource),
            operation,
            configuredAuthorizationStrategies,
            request.RelationalAuthorizationContext,
            isPost
                ? OwnershipTokenCapHandling.DeferToTargetResolution
                : OwnershipTokenCapHandling.FailAtPlanning
        );

        return orchestratorOutcome switch
        {
            RelationalAuthorizationPlanOutcome.NoUsableRootColumn noUsableRoot => WriteTerminal(
                request,
                new DescriptorWriteAuthorizationPreflightOutcome.SecurityConfigurationError(
                    [
                        NamespaceAuthorizationSecurityConfigurationMessages.NoUsableRootColumn(
                            RelationalWriteSupport.FormatResource(noUsableRoot.Resource)
                        ),
                    ],
                    RelationalReadGuardrails.BuildNoUsableRootColumnDiagnostics(noUsableRoot.Resource)
                ),
                noUsableRoot.CustomViewStrategies,
                noUsableRoot.RawConfiguredIndex
            ),
            RelationalAuthorizationPlanOutcome.NoPrefixesConfigured noPrefixes => WriteTerminal(
                request,
                new DescriptorWriteAuthorizationPreflightOutcome.NamespaceNotAuthorized(
                    NamespaceAuthorizationFactory.NoPrefixesConfiguredFailure(noPrefixes.StrategyName)
                ),
                noPrefixes.CustomViewStrategies,
                noPrefixes.RawConfiguredIndex
            ),
            // Returned for PUT only: a POST defers the cap to its resolved target. Every resolved view runs
            // before this terminal: OwnershipBased executes last among the AND strategies whatever position it
            // is configured at.
            RelationalAuthorizationPlanOutcome.OwnershipTokenCapExceeded ownershipTokenCapExceeded =>
                WriteTerminal(
                    request,
                    new DescriptorWriteAuthorizationPreflightOutcome.SecurityConfigurationError(
                        [
                            OwnershipAuthorizationSecurityConfigurationMessages.TokenCapExceeded(
                                ownershipTokenCapExceeded.OwnershipTokenCount
                            ),
                        ],
                        AuthorizationSecurityConfigurationDiagnostics.ForOwnershipTokenParameterization(
                            AuthorizationSecurityConfigurationDiagnostics.OwnershipTokenCapExceeded
                        )
                    ),
                    ownershipTokenCapExceeded.CustomViewStrategies,
                    int.MaxValue
                ),
            RelationalAuthorizationPlanOutcome.Plan plan
                when RelationalReadGuardrails.HasDescriptorUnsupportedNonNamespaceStrategies(
                    plan.NonNamespaceConfiguredStrategies
                ) => WriteTerminal(
                request,
                new DescriptorWriteAuthorizationPreflightOutcome.NotImplemented(
                    RelationalReadGuardrails.BuildAuthorizationNotImplementedMessage(
                        request.Resource,
                        request.AuthorizationStrategyEvaluators,
                        operationLabel,
                        actionLabel,
                        plan.CustomViewStrategies
                    )
                ),
                plan.CustomViewStrategies,
                // OwnershipBased executes last per auth.md regardless of configured position, so every
                // resolved view runs before this 501.
                int.MaxValue
            ),
            RelationalAuthorizationPlanOutcome.Plan plan => BuildDescriptorWritePlanPreflight(
                request,
                plan,
                isPost
            ),
            RelationalAuthorizationPlanOutcome.StillUnsupported stillUnsupported => WriteTerminal(
                request,
                new DescriptorWriteAuthorizationPreflightOutcome.NotImplemented(
                    RelationalReadGuardrails.BuildAuthorizationNotImplementedMessage(
                        request.Resource,
                        request.AuthorizationStrategyEvaluators,
                        operationLabel,
                        actionLabel,
                        stillUnsupported.RelationshipClassification.SupportedCustomViewStrategies
                    )
                ),
                stillUnsupported.RelationshipClassification.SupportedCustomViewStrategies,
                int.MaxValue
            ),
            RelationalAuthorizationPlanOutcome.SecurityConfigurationError securityConfigurationError =>
                WriteTerminal(
                    request,
                    BuildDescriptorWriteSecurityConfigurationError(
                        request.Resource,
                        securityConfigurationError
                    ),
                    securityConfigurationError.RelationshipClassification.SupportedCustomViewStrategies,
                    RelationalAuthorizationPlanner.EarliestSecurityConfigurationFailureIndex(
                        securityConfigurationError.RelationshipClassification.SecurityConfigurationFailures
                    )
                ),
            _ => throw new InvalidOperationException(
                $"Unsupported relational authorization plan outcome '{orchestratorOutcome.GetType().Name}'."
            ),
        };
    }

    private static DeleteResult.DeleteFailureSecurityConfiguration BuildDescriptorDeleteSecurityConfigurationError(
        QualifiedResourceName resource,
        RelationalAuthorizationPlanOutcome.SecurityConfigurationError securityConfigurationError
    )
    {
        var failure = RelationalReadGuardrails.BuildSecurityConfigurationFailure(
            resource,
            securityConfigurationError.NonNamespaceConfiguredStrategies,
            securityConfigurationError.RelationshipClassification
        );

        return new DeleteResult.DeleteFailureSecurityConfiguration(failure.Errors, failure.Diagnostics);
    }

    private static DescriptorWriteAuthorizationPreflightOutcome.SecurityConfigurationError BuildDescriptorWriteSecurityConfigurationError(
        QualifiedResourceName resource,
        RelationalAuthorizationPlanOutcome.SecurityConfigurationError securityConfigurationError
    )
    {
        var failure = RelationalReadGuardrails.BuildSecurityConfigurationFailure(
            resource,
            securityConfigurationError.NonNamespaceConfiguredStrategies,
            securityConfigurationError.RelationshipClassification
        );

        return new DescriptorWriteAuthorizationPreflightOutcome.SecurityConfigurationError(
            failure.Errors,
            failure.Diagnostics
        );
    }

    /// <summary>
    /// Runs one ordered custom-view segment inside a descriptor write's locked-target boundary, projecting the
    /// outcome through the caller's result factories so POST and PUT keep their own result types.
    /// </summary>
    private async Task<TResult?> EvaluateLockedDescriptorWriteCustomViewsAsync<TResult>(
        MappingSet mappingSet,
        long documentId,
        IReadOnlyList<SingleRecordCustomViewAuthorizationCheckSpec> runChecks,
        RelationalCustomViewAuthorization? customViewAuthorization,
        IRelationalCommandExecutor sessionCommandExecutor,
        Func<CustomViewAuthorizationFailure, TResult> customViewNotAuthorizedFactory,
        Func<string, SecurityConfigurationFailureDiagnostic[]?, TResult> authorizationInvalidFactory,
        Func<TResult> staleTargetFactory,
        CancellationToken cancellationToken
    )
        where TResult : class
    {
        if (runChecks.Count == 0 || customViewAuthorization is null)
        {
            return null;
        }

        var result = await ExecuteDescriptorCustomViewAuthorizationAsync(
                mappingSet,
                documentId,
                runChecks,
                customViewAuthorization.Checks,
                sessionCommandExecutor,
                cancellationToken
            )
            .ConfigureAwait(false);

        return result switch
        {
            CustomViewAuthorizationExecutionResult.Authorized => null,
            CustomViewAuthorizationExecutionResult.NotAuthorized notAuthorized =>
                customViewNotAuthorizedFactory(notAuthorized.Failure),
            CustomViewAuthorizationExecutionResult.InvalidAuthorizationFailure invalid =>
                authorizationInvalidFactory(invalid.FailureMessage, invalid.Diagnostics),
            CustomViewAuthorizationExecutionResult.StaleTarget => staleTargetFactory(),
            _ => throw new InvalidOperationException(
                $"Unsupported custom view authorization execution result '{result.GetType().Name}'."
            ),
        };
    }

    /// <summary>
    /// The first self-basis proposed check whose configured strategy planned no stored check, or
    /// <see langword="null"/> when every one of them is paired. A self-basis proposed check is only satisfied
    /// by its stored pair, so an unpaired one has proven nothing and must fail closed.
    /// </summary>
    private static SingleRecordCustomViewAuthorizationCheckSpec? FindUnpairedSelfBasisProposedCheck(
        RelationalCustomViewAuthorization? customViewAuthorization
    )
    {
        if (customViewAuthorization is null)
        {
            return null;
        }

        foreach (var check in customViewAuthorization.ProposedChecks)
        {
            if (check.CheckTarget is not CustomViewAuthorizationCheckTarget.ProposedSelfBasisUnavailable)
            {
                continue;
            }

            var hasPairedStoredCheck = customViewAuthorization.Checks.Any(planned =>
                planned.ValueSource is CustomViewAuthorizationCheckValueSource.Stored
                && planned.ConfiguredStrategy == check.ConfiguredStrategy
            );

            if (!hasPairedStoredCheck)
            {
                return check;
            }
        }

        return null;
    }

    /// <summary>
    /// The first proposed check that is not self-basis, or <see langword="null"/> when every one is. Descriptor
    /// writes have no finalized root row to read a bound basis value from, so such a check cannot be executed
    /// and must fail closed rather than be skipped.
    /// </summary>
    private static SingleRecordCustomViewAuthorizationCheckSpec? FindNonSelfBasisProposedCheck(
        RelationalCustomViewAuthorization? customViewAuthorization
    ) =>
        customViewAuthorization?.ProposedChecks.FirstOrDefault(check =>
            check.CheckTarget is not CustomViewAuthorizationCheckTarget.ProposedSelfBasisUnavailable
        );

    /// <summary>
    /// Whether the proposed namespace check is configured strictly before a self-basis denial, and so still
    /// runs ahead of it. Custom views and <c>NamespaceBased</c> are AND filters executing in CMS-configured
    /// order and the first failure is the one reported, so a denial configured at or before the namespace
    /// position preempts it — matching the tie rule that puts a custom view first at an equal index.
    /// </summary>
    private static bool NamespacePrecedesSelfBasisDenial(
        RelationalWriteNamespaceAuthorization? proposedNamespaceAuthorization,
        SingleRecordCustomViewAuthorizationCheckSpec selfBasisDenial
    ) =>
        proposedNamespaceAuthorization is { Checks.Count: > 0 } namespaceAuthorization
        && namespaceAuthorization.Checks[0].RawConfiguredIndex
            < selfBasisDenial.ConfiguredStrategy.RawConfiguredIndex;

    /// <summary>
    /// The first self-basis proposed check, or <see langword="null"/> when none is planned.
    /// </summary>
    private static SingleRecordCustomViewAuthorizationCheckSpec? FindSelfBasisProposedCheck(
        RelationalCustomViewAuthorization? customViewAuthorization
    ) =>
        customViewAuthorization?.ProposedChecks.FirstOrDefault(check =>
            check.CheckTarget is CustomViewAuthorizationCheckTarget.ProposedSelfBasisUnavailable
        );

    /// <summary>
    /// Validates the denying view, then projects its auth.md §2.4 access-denied failure through the caller's
    /// result factory. Validating first is what keeps a missing or non-conforming view a 500 rather than being
    /// reported as this denial.
    /// </summary>
    private async Task<TResult> BuildSelfBasisCreateDenialResultAsync<TResult>(
        MappingSet mappingSet,
        SingleRecordCustomViewAuthorizationCheckSpec selfBasisDenial,
        Func<CustomViewAuthorizationFailure, TResult> customViewNotAuthorizedFactory,
        CancellationToken cancellationToken
    )
    {
        await ValidateDescriptorWriteCustomViewsSingleRecordAsync(
                mappingSet,
                [selfBasisDenial],
                cancellationToken
            )
            .ConfigureAwait(false);

        return customViewNotAuthorizedFactory(BuildSelfBasisCreateDenial(selfBasisDenial));
    }

    /// <summary>
    /// The auth.md §2.4 access-denied failure a self-basis proposed check produces on a create.
    /// </summary>
    private static CustomViewAuthorizationFailure BuildSelfBasisCreateDenial(
        SingleRecordCustomViewAuthorizationCheckSpec check
    ) =>
        new(
            CustomViewAuthorizationFailureKind.NoMatchingRow,
            CustomViewAuthorizationFailureValueSource.Proposed,
            check.Index,
            check.ConfiguredStrategy.StrategyName,
            [.. check.ReadableSecurableElements],
            check.FailureHint
        );

    /// <summary>
    /// Validates the views behind single-record checks decided in C#, where no membership statement runs.
    /// </summary>
    private Task ValidateDescriptorWriteCustomViewsSingleRecordAsync(
        MappingSet mappingSet,
        IReadOnlyList<SingleRecordCustomViewAuthorizationCheckSpec> checks,
        CancellationToken cancellationToken
    ) =>
        _customViewValidationCommandExecutor is null
            ? Task.CompletedTask
            : CustomViewAuthorizationValidator.ValidateSingleRecordAsync(
                _customViewValidationCommandExecutor,
                mappingSet.Key.Dialect,
                checks,
                cancellationToken
            );

    /// <summary>
    /// Builds a write terminal carrying the views configured strictly before <paramref name="terminalIndex"/>,
    /// so those views are validated before the terminal is reported. A planning failure among them replaces the
    /// terminal, matching how the descriptor read and DELETE paths order the two.
    /// </summary>
    private static DescriptorWriteAuthorizationPreflightOutcome WriteTerminal(
        DescriptorWriteRequest request,
        DescriptorWriteAuthorizationPreflightOutcome terminal,
        IReadOnlyList<SupportedCustomViewAuthorizationStrategy> customViewStrategies,
        int terminalIndex
    )
    {
        var strategiesToValidate = CustomViewAuthorizationTerminalOrdering.CustomViewsBeforeTerminal(
            customViewStrategies,
            terminalIndex
        );

        if (strategiesToValidate.Count == 0)
        {
            return terminal;
        }

        // Planned through the same single-record descriptor-write path the Plan outcome uses, not the page
        // planner: these checks execute on a descriptor write, so they owe the non-self proposed-basis guard
        // that path enforces. Page planning bypassed it, so a view this path cannot execute was attached to
        // the terminal and validated as though it were runnable.
        if (
            !TryPlanDescriptorWriteCustomViews(
                request,
                strategiesToValidate,
                out var customViewAuthorization,
                out var customViewPlanFailure,
                out var customViewChecksBeforePlanFailure
            )
        )
        {
            return WithSingleRecordChecksToValidate(
                customViewPlanFailure!,
                customViewChecksBeforePlanFailure
            );
        }

        var checksToValidate = AllSingleRecordChecks(customViewAuthorization);

        return terminal switch
        {
            DescriptorWriteAuthorizationPreflightOutcome.NotImplemented notImplemented => notImplemented with
            {
                SingleRecordCustomViewChecksToValidate = checksToValidate,
            },
            DescriptorWriteAuthorizationPreflightOutcome.SecurityConfigurationError configError =>
                configError with
                {
                    SingleRecordCustomViewChecksToValidate = checksToValidate,
                },
            DescriptorWriteAuthorizationPreflightOutcome.NamespaceNotAuthorized namespaceNotAuthorized =>
                namespaceNotAuthorized with
                {
                    SingleRecordCustomViewChecksToValidate = checksToValidate,
                },
            _ => throw new InvalidOperationException(
                $"Descriptor write terminal '{terminal.GetType().Name}' cannot carry custom-view checks."
            ),
        };
    }

    /// <summary>
    /// A custom-view planning failure reported as a descriptor write security-configuration result.
    /// <see cref="RelationshipAuthorizationFailureKind.NoCustomViewJoinPath"/> keeps the specific join-path
    /// message; every other kind keeps the guardrail's unknown-strategy wording.
    /// </summary>
    private static RelationalReadSecurityConfigurationFailure BuildDescriptorWriteCustomViewSecurityConfigurationFailure(
        QualifiedResourceName resource,
        IReadOnlyList<RelationshipAuthorizationFailureMetadata> failures
    )
    {
        var guardrailFailure = RelationalReadGuardrails.BuildSecurityConfigurationFailure(
            resource,
            [],
            new RelationshipAuthorizationClassification(
                RelationshipAuthorizationClassificationOutcome.SecurityConfigurationError,
                [],
                [],
                [],
                [],
                failures
            )
        );

        string[] joinPathErrors =
        [
            .. failures
                .Where(static failure =>
                    failure.FailureKind is RelationshipAuthorizationFailureKind.NoCustomViewJoinPath
                )
                .Select(static failure =>
                    CustomViewAuthorizationFailureMessages.NoJoinPath(failure, "descriptor write")
                ),
        ];

        return joinPathErrors.Length == 0
            ? guardrailFailure
            : guardrailFailure with
            {
                Errors = joinPathErrors,
            };
    }

    /// <summary>
    /// Plans the single-record custom-view checks a descriptor POST or PUT owes, across both value sources, or
    /// reports the security-configuration failure that stops the write.
    /// </summary>
    private static bool TryPlanDescriptorWriteCustomViews(
        DescriptorWriteRequest request,
        IReadOnlyList<SupportedCustomViewAuthorizationStrategy> customViewStrategies,
        out RelationalCustomViewAuthorization? customViewAuthorization,
        out DescriptorWriteAuthorizationPreflightOutcome? securityConfigurationFailure,
        out IReadOnlyList<SingleRecordCustomViewAuthorizationCheckSpec> checksToValidateBeforeFailure
    )
    {
        customViewAuthorization = null;
        securityConfigurationFailure = null;
        checksToValidateBeforeFailure = [];

        if (customViewStrategies.Count == 0)
        {
            return true;
        }

        var outcome = SingleRecordCustomViewAuthorizationPlanner.Plan(
            request.MappingSet,
            request.MappingSet.GetConcreteResourceModelOrThrow(request.Resource),
            customViewStrategies,
            NamespaceAuthorizationOperation.Update
        );

        if (
            outcome
            is SingleRecordCustomViewAuthorizationPlanOutcome.SecurityConfiguration configurationFailure
        )
        {
            var failure = BuildDescriptorWriteCustomViewSecurityConfigurationFailure(
                request.Resource,
                configurationFailure.Failures
            );

            securityConfigurationFailure =
                new DescriptorWriteAuthorizationPreflightOutcome.SecurityConfigurationError(
                    failure.Errors,
                    failure.Diagnostics
                );
            // Views configured ahead of the earliest planning failure planned successfully and execute first,
            // so they are still validated before this failure is reported.
            checksToValidateBeforeFailure = SingleRecordChecksBeforeFailure(configurationFailure);
            return false;
        }

        var checks = ((SingleRecordCustomViewAuthorizationPlanOutcome.Plan)outcome).Checks;

        if (checks.Count == 0)
        {
            return true;
        }

        var planned = new RelationalCustomViewAuthorization(checks);

        // Descriptor writes bind no document references, so there is no finalized root row to read a proposed
        // basis value from. Only a self-basis proposed check can be settled here; anything else is a
        // configuration defect this path cannot execute, and must fail closed rather than be skipped. No
        // shipped ApiSchema produces it — see the pinning test — but nothing in the model builder prevents it.
        if (FindNonSelfBasisProposedCheck(planned) is { } unsupported)
        {
            securityConfigurationFailure =
                new DescriptorWriteAuthorizationPreflightOutcome.SecurityConfigurationError(
                    [
                        CustomViewAuthorizationSecurityConfigurationMessages.UnsupportedProposedBasisForDescriptorWrite(
                            unsupported.ConfiguredStrategy.StrategyName
                        ),
                    ],
                    AuthorizationSecurityConfigurationDiagnostics.ForCustomViewProposedValueExtraction(checks)
                );
            // Every view configured before the unsupported one planned and executes first, so they are
            // validated before this failure is reported.
            checksToValidateBeforeFailure =
            [
                .. checks.Where(check =>
                    check.ConfiguredStrategy.RawConfiguredIndex
                    < unsupported.ConfiguredStrategy.RawConfiguredIndex
                ),
            ];
            return false;
        }

        customViewAuthorization = planned;

        return true;
    }

    private static DescriptorWriteAuthorizationPreflightOutcome BuildDescriptorWritePlanPreflight(
        DescriptorWriteRequest request,
        RelationalAuthorizationPlanOutcome.Plan plan,
        bool isPost
    )
    {
        if (
            !TryPlanDescriptorWriteCustomViews(
                request,
                plan.CustomViewStrategies,
                out var customViewAuthorization,
                out var customViewPlanFailure,
                out var customViewChecksBeforePlanFailure
            )
        )
        {
            return WithSingleRecordChecksToValidate(
                customViewPlanFailure!,
                customViewChecksBeforePlanFailure
            );
        }

        NamespacePrefixParameterization? namespacePrefixParameterization = null;

        if (
            plan.NamespaceChecks.Count > 0
            && !NamespacePrefixParameterizationPreflight.TryCreate(
                request.MappingSet.Key.Dialect,
                request.RelationalAuthorizationContext.NamespacePrefixes,
                out namespacePrefixParameterization,
                out var securityConfigurationMessage,
                out var securityConfigurationDiagnostics
            )
        )
        {
            return WriteTerminal(
                request,
                new DescriptorWriteAuthorizationPreflightOutcome.SecurityConfigurationError(
                    [securityConfigurationMessage],
                    securityConfigurationDiagnostics
                ),
                plan.CustomViewStrategies,
                plan.NamespaceChecks[0].RawConfiguredIndex
            );
        }

        // After the namespace parameterization, because NamespaceBased executes ahead of OwnershipBased.
        var ownership = PlanDescriptorWriteOwnership(request, plan, isPost);

        if (ownership.Terminal is not null)
        {
            return ownership.Terminal;
        }

        if (
            plan.NamespaceChecks.Count == 0
            && customViewAuthorization is null
            && ownership.StoredOwnershipAuthorization is null
            && ownership.DeferredStoredOwnershipFailureResult is null
            && ownership.DeferredCreateOwnershipFailureResult is null
        )
        {
            return DescriptorWriteAuthorizationPreflightOutcome.Proceed.NoAuthorization;
        }

        var stored = namespacePrefixParameterization is null
            ? null
            : NamespaceAuthorizationFactory.SplitByValueSource(
                plan.NamespaceChecks,
                NamespaceAuthorizationCheckValueSource.Stored,
                namespacePrefixParameterization
            );
        var proposed = namespacePrefixParameterization is null
            ? null
            : NamespaceAuthorizationFactory.SplitByValueSource(
                plan.NamespaceChecks,
                NamespaceAuthorizationCheckValueSource.Proposed,
                namespacePrefixParameterization
            );

        return new DescriptorWriteAuthorizationPreflightOutcome.Proceed(
            stored,
            proposed,
            customViewAuthorization
        )
        {
            StoredOwnershipAuthorization = ownership.StoredOwnershipAuthorization,
            DeferredStoredOwnershipFailureResult = ownership.DeferredStoredOwnershipFailureResult,
            DeferredCreateOwnershipFailureResult = ownership.DeferredCreateOwnershipFailureResult,
        };
    }

    /// <summary>
    /// What the planned <c>OwnershipBased</c> check owes a descriptor write, decided before any session opens.
    /// </summary>
    /// <param name="StoredOwnershipAuthorization">
    /// The executable stored-stamp check, run against the locked target of an update.
    /// </param>
    /// <param name="DeferredStoredOwnershipFailureResult">
    /// POST only: the token-cap 500 an update owes in place of the stored check, set exactly when the token list
    /// could not be parameterized, and then only with the executable check null.
    /// </param>
    /// <param name="DeferredCreateOwnershipFailureResult">
    /// POST only: the create-side verdict — the cap 500, or the §2.14 / §2.13 denial for a creator token the
    /// client could not reach — owed if the target resolves to a create.
    /// </param>
    /// <param name="Terminal">
    /// PUT only, and defensive: the planner reports an over-limit list as its own terminal before handing back a
    /// plan, so this is set only if that terminal were ever dropped.
    /// </param>
    private sealed record DescriptorWriteOwnershipPlan(
        RelationalOwnershipAuthorization? StoredOwnershipAuthorization,
        UpsertResult? DeferredStoredOwnershipFailureResult,
        UpsertResult? DeferredCreateOwnershipFailureResult,
        DescriptorWriteAuthorizationPreflightOutcome? Terminal
    );

    private static DescriptorWriteOwnershipPlan PlanDescriptorWriteOwnership(
        DescriptorWriteRequest request,
        RelationalAuthorizationPlanOutcome.Plan plan,
        bool isPost
    )
    {
        if (plan.OwnershipCheck is not { } ownershipCheck)
        {
            return new DescriptorWriteOwnershipPlan(null, null, null, null);
        }

        var dialect = request.MappingSet.Key.Dialect;
        var authorizationContext = request.RelationalAuthorizationContext;

        // The create has no stored token, so its verdict is decided here from the application context alone.
        var deferredCreateOwnershipFailureResult = isPost
            ? CreateOwnershipAuthorization.Evaluate(dialect, ownershipCheck, authorizationContext)
            : null;

        if (
            OwnershipTokenParameterizationPreflight.TryCreate(
                dialect,
                authorizationContext.OwnershipTokenIds,
                out var ownershipTokenParameterization,
                out var securityConfigurationMessage,
                out var securityConfigurationDiagnostics
            )
        )
        {
            return new DescriptorWriteOwnershipPlan(
                new RelationalOwnershipAuthorization(ownershipCheck, ownershipTokenParameterization),
                null,
                deferredCreateOwnershipFailureResult,
                null
            );
        }

        // An over-limit list never reaches SQL. A POST carries the cap into the session, to be returned in the
        // ownership slot of whichever branch the target selects; a PUT fails closed here, after every view.
        return isPost
            ? new DescriptorWriteOwnershipPlan(
                null,
                new UpsertResult.UpsertFailureSecurityConfiguration(
                    [securityConfigurationMessage],
                    securityConfigurationDiagnostics
                ),
                deferredCreateOwnershipFailureResult,
                null
            )
            : new DescriptorWriteOwnershipPlan(
                null,
                null,
                null,
                WriteTerminal(
                    request,
                    new DescriptorWriteAuthorizationPreflightOutcome.SecurityConfigurationError(
                        [securityConfigurationMessage],
                        securityConfigurationDiagnostics
                    ),
                    plan.CustomViewStrategies,
                    int.MaxValue
                )
            );
    }

    private abstract record DescriptorWriteAuthorizationPreflightOutcome
    {
        private DescriptorWriteAuthorizationPreflightOutcome() { }

        /// <param name="CustomViewChecksToValidate">
        /// The views configured strictly before this terminal. They execute first, so a missing or
        /// non-conforming view keeps its own 500 rather than being hidden by the terminal's response.
        /// </param>
        /// <inheritdoc cref="DescriptorDeleteAuthorizationPreflightResult.Stop.SingleRecordCustomViewChecksToValidate"/>
        public sealed record NotImplemented(
            string FailureMessage,
            IReadOnlyList<PageDocumentIdAuthorizationCustomViewCheck> CustomViewChecksToValidate,
            IReadOnlyList<SingleRecordCustomViewAuthorizationCheckSpec> SingleRecordCustomViewChecksToValidate
        ) : DescriptorWriteAuthorizationPreflightOutcome
        {
            public NotImplemented(string failureMessage)
                : this(failureMessage, [], []) { }
        }

        /// <inheritdoc cref="NotImplemented.CustomViewChecksToValidate"/>
        /// <inheritdoc cref="DescriptorDeleteAuthorizationPreflightResult.Stop.SingleRecordCustomViewChecksToValidate"/>
        public sealed record SecurityConfigurationError(
            string[] Errors,
            SecurityConfigurationFailureDiagnostic[]? Diagnostics,
            IReadOnlyList<PageDocumentIdAuthorizationCustomViewCheck> CustomViewChecksToValidate,
            IReadOnlyList<SingleRecordCustomViewAuthorizationCheckSpec> SingleRecordCustomViewChecksToValidate
        ) : DescriptorWriteAuthorizationPreflightOutcome
        {
            public SecurityConfigurationError(
                string[] errors,
                SecurityConfigurationFailureDiagnostic[]? diagnostics = null
            )
                : this(errors, diagnostics, [], []) { }

            public SecurityConfigurationError(
                string[] errors,
                SecurityConfigurationFailureDiagnostic[]? diagnostics,
                IReadOnlyList<PageDocumentIdAuthorizationCustomViewCheck> customViewChecksToValidate
            )
                : this(errors, diagnostics, customViewChecksToValidate, []) { }
        }

        /// <inheritdoc cref="NotImplemented.CustomViewChecksToValidate"/>
        /// <inheritdoc cref="DescriptorDeleteAuthorizationPreflightResult.Stop.SingleRecordCustomViewChecksToValidate"/>
        public sealed record NamespaceNotAuthorized(
            NamespaceAuthorizationFailure Failure,
            IReadOnlyList<PageDocumentIdAuthorizationCustomViewCheck> CustomViewChecksToValidate,
            IReadOnlyList<SingleRecordCustomViewAuthorizationCheckSpec> SingleRecordCustomViewChecksToValidate
        ) : DescriptorWriteAuthorizationPreflightOutcome
        {
            public NamespaceNotAuthorized(NamespaceAuthorizationFailure failure)
                : this(failure, [], []) { }
        }

        public sealed record Proceed(
            RelationalWriteNamespaceAuthorization? StoredNamespaceAuthorization,
            RelationalWriteNamespaceAuthorization? ProposedNamespaceAuthorization,
            RelationalCustomViewAuthorization? CustomViewAuthorization
        ) : DescriptorWriteAuthorizationPreflightOutcome
        {
            public Proceed(
                RelationalWriteNamespaceAuthorization? storedNamespaceAuthorization,
                RelationalWriteNamespaceAuthorization? proposedNamespaceAuthorization
            )
                : this(storedNamespaceAuthorization, proposedNamespaceAuthorization, null) { }

            public static Proceed NoAuthorization { get; } = new(null, null, null);

            /// <inheritdoc cref="DescriptorWriteOwnershipPlan.StoredOwnershipAuthorization"/>
            public RelationalOwnershipAuthorization? StoredOwnershipAuthorization { get; init; }

            /// <inheritdoc cref="DescriptorWriteOwnershipPlan.DeferredStoredOwnershipFailureResult"/>
            public UpsertResult? DeferredStoredOwnershipFailureResult { get; init; }

            /// <inheritdoc cref="DescriptorWriteOwnershipPlan.DeferredCreateOwnershipFailureResult"/>
            public UpsertResult? DeferredCreateOwnershipFailureResult { get; init; }
        }
    }

    /// <summary>
    /// What one descriptor POST branch applies once the resolved target selects it.
    /// </summary>
    private abstract record DescriptorPostBranch
    {
        private DescriptorPostBranch() { }

        /// <remarks>
        /// Under one shared policy the same instance serves both branches: a create reads only the create-side
        /// ownership member and an update only the stored ones, so the resolved target kind is what gates each.
        /// </remarks>
        public sealed record Authorized(
            RelationalWriteNamespaceAuthorization? StoredNamespaceAuthorization,
            RelationalWriteNamespaceAuthorization? ProposedNamespaceAuthorization,
            RelationalCustomViewAuthorization? CustomViewAuthorization
        ) : DescriptorPostBranch
        {
            /// <inheritdoc cref="DescriptorWriteOwnershipPlan.StoredOwnershipAuthorization"/>
            public RelationalOwnershipAuthorization? StoredOwnershipAuthorization { get; init; }

            /// <inheritdoc cref="DescriptorWriteOwnershipPlan.DeferredStoredOwnershipFailureResult"/>
            public UpsertResult? DeferredStoredOwnershipFailureResult { get; init; }

            /// <inheritdoc cref="DescriptorWriteOwnershipPlan.DeferredCreateOwnershipFailureResult"/>
            public UpsertResult? DeferredCreateOwnershipFailureResult { get; init; }
        }

        /// <summary>
        /// The result the branch owes as soon as the target selects it, with the views configured ahead of the
        /// terminal that produced it, which are validated before the result is returned.
        /// </summary>
        public sealed record Immediate(
            UpsertResult Result,
            IReadOnlyList<PageDocumentIdAuthorizationCustomViewCheck> CustomViewChecksToValidate,
            IReadOnlyList<SingleRecordCustomViewAuthorizationCheckSpec> SingleRecordCustomViewChecksToValidate
        ) : DescriptorPostBranch;
    }

    private sealed record DescriptorPostBranches(
        DescriptorPostBranch CreateNew,
        DescriptorPostBranch ExistingDocument
    );

    /// <summary>
    /// The branches a descriptor POST chooses between, and the action the target it resolved selected, recorded
    /// so whatever the write returns afterward can be attributed to that action.
    /// </summary>
    private sealed class DescriptorPostTargetSelection(DescriptorPostBranches branches)
    {
        public UpsertTargetAction? SelectedAction { get; private set; }

        public DescriptorPostBranch Select(RelationalWriteTargetContext targetContext)
        {
            SelectedAction = PostTargetAction.For(targetContext);

            return SelectedAction is UpsertTargetAction.Create
                ? branches.CreateNew
                : branches.ExistingDocument;
        }
    }

    /// <summary>
    /// Plans a descriptor POST's authorization for each action. When both actions carry the same list, one plan
    /// serves both branches, and a terminal it reaches answers before any lookup.
    /// </summary>
    private static (
        DescriptorPostBranch.Immediate? PreLookupTerminal,
        DescriptorPostBranches? Branches
    ) PlanDescriptorPostAuthorization(
        DescriptorWriteRequest postRequest,
        UpsertActionAuthorization actionAuthorization
    )
    {
        if (actionAuthorization.TryGetSharedPolicy(out var sharedEvaluators))
        {
            var sharedOutcome = ResolveDescriptorPostAuthorization(postRequest, sharedEvaluators);
            var sharedBranch = ToDescriptorPostBranch(sharedOutcome);

            return sharedOutcome is DescriptorWriteAuthorizationPreflightOutcome.Proceed
                ? (null, new DescriptorPostBranches(sharedBranch, sharedBranch))
                : ((DescriptorPostBranch.Immediate)sharedBranch, null);
        }

        return (
            null,
            new DescriptorPostBranches(
                PlanDescriptorPostBranch(postRequest, actionAuthorization.Create, UpsertTargetAction.Create),
                PlanDescriptorPostBranch(postRequest, actionAuthorization.Update, UpsertTargetAction.Update)
            )
        );
    }

    private static DescriptorPostBranch PlanDescriptorPostBranch(
        DescriptorWriteRequest postRequest,
        UpsertActionPolicy policy,
        UpsertTargetAction action
    ) =>
        policy switch
        {
            UpsertActionPolicy.Permitted permitted => ToDescriptorPostBranch(
                ResolveDescriptorPostAuthorization(postRequest, permitted.Evaluators)
            ),
            UpsertActionPolicy.NotPermitted => new DescriptorPostBranch.Immediate(
                new UpsertResult.UpsertFailureTargetActionNotPermitted(action),
                [],
                []
            ),
            _ => throw new InvalidOperationException(
                $"Unsupported upsert action policy '{policy.GetType().Name}'."
            ),
        };

    private static DescriptorWriteAuthorizationPreflightOutcome ResolveDescriptorPostAuthorization(
        DescriptorWriteRequest postRequest,
        AuthorizationStrategyEvaluator[] evaluators
    ) =>
        ResolveDescriptorWriteAuthorization(
            postRequest with
            {
                AuthorizationStrategyEvaluators = evaluators,
            },
            NamespaceAuthorizationOperation.Update,
            "descriptor POST",
            "POST",
            isPost: true
        );

    private static DescriptorPostBranch ToDescriptorPostBranch(
        DescriptorWriteAuthorizationPreflightOutcome outcome
    ) =>
        outcome switch
        {
            DescriptorWriteAuthorizationPreflightOutcome.Proceed proceed =>
                new DescriptorPostBranch.Authorized(
                    proceed.StoredNamespaceAuthorization,
                    proceed.ProposedNamespaceAuthorization,
                    proceed.CustomViewAuthorization
                )
                {
                    StoredOwnershipAuthorization = proceed.StoredOwnershipAuthorization,
                    DeferredStoredOwnershipFailureResult = proceed.DeferredStoredOwnershipFailureResult,
                    DeferredCreateOwnershipFailureResult = proceed.DeferredCreateOwnershipFailureResult,
                },
            DescriptorWriteAuthorizationPreflightOutcome.NotImplemented notImplemented =>
                new DescriptorPostBranch.Immediate(
                    new UpsertResult.UpsertFailureNotImplemented(
                        notImplemented.FailureMessage,
                        UpsertFailureNotImplementedReason.StrategyNotEnabled
                    ),
                    notImplemented.CustomViewChecksToValidate,
                    notImplemented.SingleRecordCustomViewChecksToValidate
                ),
            DescriptorWriteAuthorizationPreflightOutcome.SecurityConfigurationError configError =>
                new DescriptorPostBranch.Immediate(
                    new UpsertResult.UpsertFailureSecurityConfiguration(
                        configError.Errors,
                        configError.Diagnostics
                    ),
                    configError.CustomViewChecksToValidate,
                    configError.SingleRecordCustomViewChecksToValidate
                ),
            DescriptorWriteAuthorizationPreflightOutcome.NamespaceNotAuthorized namespaceNotAuthorized =>
                new DescriptorPostBranch.Immediate(
                    new UpsertResult.UpsertFailureNamespaceNotAuthorized(namespaceNotAuthorized.Failure),
                    namespaceNotAuthorized.CustomViewChecksToValidate,
                    namespaceNotAuthorized.SingleRecordCustomViewChecksToValidate
                ),
            _ => throw new InvalidOperationException(
                $"Unsupported descriptor write authorization outcome '{outcome.GetType().Name}'."
            ),
        };

    /// <summary>
    /// Validates the views configured ahead of a branch's terminal, so a missing or nonconforming view keeps its
    /// own 500, then returns the terminal's result.
    /// </summary>
    private async Task<UpsertResult> ValidateThenReturnDescriptorPostImmediateAsync(
        MappingSet mappingSet,
        DescriptorPostBranch.Immediate immediate,
        CancellationToken cancellationToken
    )
    {
        await ValidateDescriptorWriteCustomViewsAsync(
                mappingSet,
                immediate.CustomViewChecksToValidate,
                cancellationToken
            )
            .ConfigureAwait(false);
        await ValidateSingleRecordDescriptorWriteCustomViewsAsync(
                mappingSet,
                immediate.SingleRecordCustomViewChecksToValidate,
                cancellationToken
            )
            .ConfigureAwait(false);

        return immediate.Result;
    }

    private async Task<DescriptorWriteAppliedResult<UpsertResult>> InsertDescriptorAsync(
        DescriptorWriteRequest request,
        ExtractedDescriptorBody body,
        DocumentUuid documentUuid,
        short resourceKeyId,
        IRelationalCommandExecutor commandExecutor,
        CancellationToken cancellationToken
    )
    {
        _logger.LogDebug(
            "Inserting new descriptor {Resource} with DocumentUuid {DocumentUuid} - {TraceId}",
            RelationalWriteSupport.FormatResource(request.Resource),
            documentUuid.Value,
            request.TraceId.Value
        );

        // Stamped on every descriptor create, exactly as it is for a regular resource: stamping never consults
        // configured strategies. Under OwnershipBased a create reaches here only when the create-side verdict
        // allowed it, so the stamp is a token the creating client holds.
        var createdByOwnershipTokenId = request.RelationalAuthorizationContext.CreatorOwnershipTokenId;

        var command = request.MappingSet.Key.Dialect switch
        {
            SqlDialect.Pgsql => BuildPostgresqlInsertCommand(
                body,
                documentUuid,
                resourceKeyId,
                createdByOwnershipTokenId
            ),
            SqlDialect.Mssql => BuildMssqlInsertCommand(
                body,
                documentUuid,
                resourceKeyId,
                createdByOwnershipTokenId
            ),
            _ => throw new NotSupportedException(
                $"Descriptor write does not support SQL dialect '{request.MappingSet.Key.Dialect}'."
            ),
        };

        var persistedWrite = await ExecuteDescriptorWriteReturningContentVersionWithTelemetryAsync(
                request,
                commandExecutor,
                command,
                DocumentCacheEnqueueTelemetryCanonicalOperation.Insert,
                cancellationToken
            )
            .ConfigureAwait(false);

        return new DescriptorWriteAppliedResult<UpsertResult>(
            new UpsertResult.InsertSuccess(
                documentUuid,
                _servedEtagComposer.Compose(
                    new ServedEtagContext(
                        request.MappingSet.Key.EffectiveSchemaHash,
                        ResponseFormat.Json,
                        request.ProfileName,
                        LinksEnabled: false,
                        persistedWrite.ContentVersion
                    )
                )
            ),
            persistedWrite.DocumentCacheEnqueueOutcome
        );
    }

    private async Task<DescriptorWriteAppliedResult<UpsertResult>> UpdateDescriptorForUpsertAsync(
        DescriptorWriteRequest request,
        ExtractedDescriptorBody body,
        long documentId,
        DocumentUuid existingDocumentUuid,
        IRelationalCommandExecutor commandExecutor,
        CancellationToken cancellationToken
    )
    {
        _logger.LogDebug(
            "Updating existing descriptor {Resource} (DocumentId={DocumentId}) via POST upsert - {TraceId}",
            RelationalWriteSupport.FormatResource(request.Resource),
            documentId,
            request.TraceId.Value
        );

        var command = request.MappingSet.Key.Dialect switch
        {
            SqlDialect.Pgsql => BuildPostgresqlUpdateCommand(body, documentId),
            SqlDialect.Mssql => BuildMssqlUpdateCommand(body, documentId),
            _ => throw new NotSupportedException(
                $"Descriptor write does not support SQL dialect '{request.MappingSet.Key.Dialect}'."
            ),
        };

        var persistedWrite = await ExecuteDescriptorWriteReturningContentVersionWithTelemetryAsync(
                request,
                commandExecutor,
                command,
                DocumentCacheEnqueueTelemetryCanonicalOperation.Update,
                cancellationToken
            )
            .ConfigureAwait(false);

        return new DescriptorWriteAppliedResult<UpsertResult>(
            new UpsertResult.UpdateSuccess(
                existingDocumentUuid,
                _servedEtagComposer.Compose(
                    new ServedEtagContext(
                        request.MappingSet.Key.EffectiveSchemaHash,
                        ResponseFormat.Json,
                        request.ProfileName,
                        LinksEnabled: false,
                        persistedWrite.ContentVersion
                    )
                )
            ),
            persistedWrite.DocumentCacheEnqueueOutcome
        );
    }

    private async Task<UpsertResult> ApplyLockedDescriptorPostUpsertAsync(
        DescriptorWriteRequest request,
        ExtractedDescriptorBody body,
        long documentId,
        DocumentUuid documentUuid,
        PersistedDescriptorState persisted,
        string currentEtag,
        IRelationalWriteSession writeSession,
        CancellationToken cancellationToken
    )
    {
        if (IsDescriptorUnchanged(body, persisted))
        {
            _logger.LogDebug(
                "Descriptor POST upsert is a no-op for {Resource} (DocumentId={DocumentId}) - {TraceId}",
                RelationalWriteSupport.FormatResource(request.Resource),
                documentId,
                request.TraceId.Value
            );

            writeSession.SetCanonicalWriteKind(CanonicalWriteKind.NoOp);
            await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return new UpsertResult.UpdateSuccess(documentUuid, currentEtag);
        }

        var upsertResult = await UpdateDescriptorForUpsertAsync(
                request,
                body,
                documentId,
                documentUuid,
                writeSession.CreateCommandExecutor(),
                cancellationToken
            )
            .ConfigureAwait(false);

        writeSession.SetCanonicalWriteKind(CanonicalWriteKind.Applied);
        await writeSession.CommitAsync(cancellationToken).ConfigureAwait(false);
        RecordDescriptorEnqueueSuccessIfApplicable(
            request,
            DocumentCacheEnqueueTelemetryCanonicalOperation.Update,
            upsertResult.DocumentCacheEnqueueOutcome
        );
        return upsertResult.Result;
    }

    private async Task<UpdateResult> ApplyLockedDescriptorPutAsync(
        DescriptorWriteRequest request,
        BoundDescriptorBody bound,
        long documentId,
        DocumentUuid documentUuid,
        PersistedDescriptorState persisted,
        string currentEtag,
        IRelationalWriteSession writeSession,
        CancellationToken cancellationToken
    )
    {
        var body = bound.Body;

        if (bound.IdentityChanged)
        {
            await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return new UpdateResult.UpdateFailureImmutableIdentity(
                $"Identity of resource '{RelationalWriteSupport.FormatResource(request.Resource)}' "
                    + "cannot be changed. Descriptor identity fields (Namespace, CodeValue) are immutable on PUT."
            );
        }

        if (IsDescriptorUnchanged(body, persisted))
        {
            _logger.LogDebug(
                "Descriptor PUT is a no-op for {Resource} (DocumentId={DocumentId}) - {TraceId}",
                RelationalWriteSupport.FormatResource(request.Resource),
                documentId,
                request.TraceId.Value
            );

            writeSession.SetCanonicalWriteKind(CanonicalWriteKind.NoOp);
            await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return new UpdateResult.UpdateSuccess(documentUuid, currentEtag);
        }

        _logger.LogDebug(
            "Updating descriptor {Resource} (DocumentId={DocumentId}) via PUT - {TraceId}",
            RelationalWriteSupport.FormatResource(request.Resource),
            documentId,
            request.TraceId.Value
        );

        var command = request.MappingSet.Key.Dialect switch
        {
            SqlDialect.Pgsql => BuildPostgresqlUpdateCommand(body, documentId),
            SqlDialect.Mssql => BuildMssqlUpdateCommand(body, documentId),
            _ => throw new NotSupportedException(
                $"Descriptor write does not support SQL dialect '{request.MappingSet.Key.Dialect}'."
            ),
        };

        var persistedWrite = await ExecuteDescriptorWriteReturningContentVersionWithTelemetryAsync(
                request,
                writeSession.CreateCommandExecutor(),
                command,
                DocumentCacheEnqueueTelemetryCanonicalOperation.Update,
                cancellationToken
            )
            .ConfigureAwait(false);

        writeSession.SetCanonicalWriteKind(CanonicalWriteKind.Applied);
        await writeSession.CommitAsync(cancellationToken).ConfigureAwait(false);
        RecordDescriptorEnqueueSuccessIfApplicable(
            request,
            DocumentCacheEnqueueTelemetryCanonicalOperation.Update,
            persistedWrite.DocumentCacheEnqueueOutcome
        );

        return new UpdateResult.UpdateSuccess(
            documentUuid,
            _servedEtagComposer.Compose(
                new ServedEtagContext(
                    request.MappingSet.Key.EffectiveSchemaHash,
                    ResponseFormat.Json,
                    request.ProfileName,
                    LinksEnabled: false,
                    persistedWrite.ContentVersion
                )
            )
        );
    }

    private Task<UpsertResult> ApplyDescriptorPostUpsertWithLockedCurrentStateAsync(
        DescriptorWriteRequest request,
        ExtractedDescriptorBody body,
        long documentId,
        DocumentUuid existingDocumentUuid,
        RelationalWriteNamespaceAuthorization? storedNamespaceAuthorization,
        RelationalWriteNamespaceAuthorization? proposedNamespaceAuthorization,
        RelationalCustomViewAuthorization? customViewAuthorization,
        RelationalOwnershipAuthorization? storedOwnershipAuthorization,
        UpsertResult? deferredStoredOwnershipFailureResult,
        CancellationToken cancellationToken
    ) =>
        ApplyWithLockedDescriptorCurrentStateAsync<UpsertResult>(
            request,
            DescriptorPreconditionTargetKind.Post,
            body,
            documentId,
            storedNamespaceAuthorization,
            proposedNamespaceAuthorization,
            customViewAuthorization,
            storedOwnershipAuthorization,
            deferredStoredOwnershipFailureResult,
            static () => new UpsertResult.UpsertFailureWriteConflict(),
            missingDescriptorDocumentId => new UpsertResult.UnknownFailure(
                BuildMissingDescriptorMessage(request.Resource, missingDescriptorDocumentId)
            ),
            static failure => new UpsertResult.UpsertFailureNamespaceNotAuthorized(failure),
            static (failureMessage, diagnostics) =>
                new UpsertResult.UpsertFailureSecurityConfiguration([failureMessage], diagnostics),
            static () => new UpsertResult.UpsertFailureWriteConflict(),
            static customViewFailure => new UpsertResult.UpsertFailureCustomViewNotAuthorized(
                customViewFailure
            ),
            static ownershipFailure => new UpsertResult.UpsertFailureOwnershipNotAuthorized(ownershipFailure),
            (bound, persisted, currentEtag, writeSession, ct) =>
                ApplyLockedDescriptorPostUpsertAsync(
                    request,
                    bound.Body,
                    documentId,
                    existingDocumentUuid,
                    persisted,
                    currentEtag,
                    writeSession,
                    ct
                ),
            cancellationToken
        );

    private Task<UpdateResult> ApplyDescriptorPutWithLockedCurrentStateAsync(
        DescriptorWriteRequest request,
        ExtractedDescriptorBody body,
        long documentId,
        DocumentUuid documentUuid,
        RelationalWriteNamespaceAuthorization? storedNamespaceAuthorization,
        RelationalWriteNamespaceAuthorization? proposedNamespaceAuthorization,
        RelationalCustomViewAuthorization? customViewAuthorization,
        RelationalOwnershipAuthorization? storedOwnershipAuthorization,
        CancellationToken cancellationToken
    ) =>
        ApplyWithLockedDescriptorCurrentStateAsync<UpdateResult>(
            request,
            DescriptorPreconditionTargetKind.Put,
            body,
            documentId,
            storedNamespaceAuthorization,
            proposedNamespaceAuthorization,
            customViewAuthorization,
            storedOwnershipAuthorization,
            // A PUT never defers: its cap is the planner terminal, reported before any session opens.
            deferredStoredOwnershipFailureResult: null,
            static () => new UpdateResult.UpdateFailureNotExists(),
            missingDescriptorDocumentId => new UpdateResult.UnknownFailure(
                BuildMissingDescriptorMessage(request.Resource, missingDescriptorDocumentId)
            ),
            static failure => new UpdateResult.UpdateFailureNamespaceNotAuthorized(failure),
            static (failureMessage, diagnostics) =>
                new UpdateResult.UpdateFailureSecurityConfiguration([failureMessage], diagnostics),
            static () => new UpdateResult.UpdateFailureNotExists(),
            static customViewFailure => new UpdateResult.UpdateFailureCustomViewNotAuthorized(
                customViewFailure
            ),
            static ownershipFailure => new UpdateResult.UpdateFailureOwnershipNotAuthorized(ownershipFailure),
            (bound, persisted, currentEtag, writeSession, ct) =>
                ApplyLockedDescriptorPutAsync(
                    request,
                    bound,
                    documentId,
                    documentUuid,
                    persisted,
                    currentEtag,
                    writeSession,
                    ct
                ),
            cancellationToken
        );

    private async Task<TResult> ApplyWithLockedDescriptorCurrentStateAsync<TResult>(
        DescriptorWriteRequest request,
        DescriptorPreconditionTargetKind targetKind,
        ExtractedDescriptorBody body,
        long documentId,
        RelationalWriteNamespaceAuthorization? storedNamespaceAuthorization,
        RelationalWriteNamespaceAuthorization? proposedNamespaceAuthorization,
        RelationalCustomViewAuthorization? customViewAuthorization,
        RelationalOwnershipAuthorization? storedOwnershipAuthorization,
        TResult? deferredStoredOwnershipFailureResult,
        Func<TResult> missingDocumentResultFactory,
        Func<long, TResult> missingDescriptorResultFactory,
        Func<NamespaceAuthorizationFailure, TResult> namespaceNotAuthorizedFactory,
        Func<string, SecurityConfigurationFailureDiagnostic[]?, TResult> namespaceAuthorizationInvalidFactory,
        Func<TResult> namespaceStaleTargetFactory,
        Func<CustomViewAuthorizationFailure, TResult> customViewNotAuthorizedFactory,
        Func<OwnershipAuthorizationFailure, TResult> ownershipNotAuthorizedFactory,
        Func<
            BoundDescriptorBody,
            PersistedDescriptorState,
            string,
            IRelationalWriteSession,
            CancellationToken,
            Task<TResult>
        > applyLoadedAsync,
        CancellationToken cancellationToken
    )
        where TResult : class
    {
        await using var writeSession = await _writeSessionFactory
            .CreateAsync(
                CreateCanonicalWriteContext(request, GetCanonicalOperation(targetKind)),
                cancellationToken
            )
            .ConfigureAwait(false);

        try
        {
            var lockedCurrentState = await LoadLockedDescriptorCurrentStateAsync(
                    request.MappingSet.Key.Dialect,
                    request.MappingSet.Key.EffectiveSchemaHash,
                    request.ProfileName,
                    documentId,
                    writeSession,
                    cancellationToken
                )
                .ConfigureAwait(false);

            switch (lockedCurrentState)
            {
                case DescriptorCurrentStateLoadResult.MissingDocument:
                    await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return missingDocumentResultFactory();

                case DescriptorCurrentStateLoadResult.MissingDescriptor:
                    await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return missingDescriptorResultFactory(documentId);

                case DescriptorCurrentStateLoadResult.Loaded(var persisted, var currentEtag):
                    // AND-compose the configured filters against the locked target before applying any
                    // change: the stored sequence in configured order — the custom views at or before
                    // NamespaceBased, the stored namespace check, then the views after it — and only then
                    // the proposed namespace check. Any denial returns its 403 with no INSERT/UPDATE
                    // statement, and short-circuits before the no-op or immutable-identity checks so 403
                    // wins over those outcomes too.
                    var sessionCommandExecutor = writeSession.CreateCommandExecutor();
                    var (customViewsBeforeNamespace, customViewsAfterNamespace) =
                        PartitionDescriptorCustomViewRuns(
                            customViewAuthorization,
                            storedNamespaceAuthorization
                        );

                    var earlyCustomViewFailure = await EvaluateLockedDescriptorWriteCustomViewsAsync(
                            request.MappingSet,
                            documentId,
                            customViewsBeforeNamespace,
                            customViewAuthorization,
                            sessionCommandExecutor,
                            customViewNotAuthorizedFactory,
                            namespaceAuthorizationInvalidFactory,
                            namespaceStaleTargetFactory,
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                    if (earlyCustomViewFailure is not null)
                    {
                        await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                        return earlyCustomViewFailure;
                    }

                    if (storedNamespaceAuthorization is not null)
                    {
                        var storedResult = await ExecuteDescriptorNamespaceAuthorizationAsync(
                                request.MappingSet,
                                documentId,
                                storedNamespaceAuthorization,
                                proposedNamespace: null,
                                sessionCommandExecutor,
                                cancellationToken
                            )
                            .ConfigureAwait(false);

                        var storedFailure = MapNamespaceAuthorizationToResult(
                            storedResult,
                            namespaceNotAuthorizedFactory,
                            namespaceAuthorizationInvalidFactory,
                            namespaceStaleTargetFactory
                        );

                        if (storedFailure is not null)
                        {
                            await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                            return storedFailure;
                        }
                    }

                    var lateCustomViewFailure = await EvaluateLockedDescriptorWriteCustomViewsAsync(
                            request.MappingSet,
                            documentId,
                            customViewsAfterNamespace,
                            customViewAuthorization,
                            sessionCommandExecutor,
                            customViewNotAuthorizedFactory,
                            namespaceAuthorizationInvalidFactory,
                            namespaceStaleTargetFactory,
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                    if (lateCustomViewFailure is not null)
                    {
                        await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                        return lateCustomViewFailure;
                    }

                    // The ownership slot: the last stored check, before the proposed namespace check, as the
                    // regular path orders its stored checks ahead of the proposed ones. A POST that could not
                    // parameterize its token list owes the deferred cap here instead of running the check.
                    if (deferredStoredOwnershipFailureResult is not null)
                    {
                        await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                        return deferredStoredOwnershipFailureResult;
                    }

                    if (storedOwnershipAuthorization is not null)
                    {
                        var ownershipResult = await ExecuteDescriptorOwnershipAuthorizationAsync(
                                request.MappingSet,
                                documentId,
                                storedOwnershipAuthorization,
                                sessionCommandExecutor,
                                cancellationToken
                            )
                            .ConfigureAwait(false);

                        var ownershipFailure = MapOwnershipAuthorizationToResult(
                            ownershipResult,
                            ownershipNotAuthorizedFactory,
                            namespaceAuthorizationInvalidFactory,
                            namespaceStaleTargetFactory
                        );

                        if (ownershipFailure is not null)
                        {
                            await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                            return ownershipFailure;
                        }
                    }

                    // The engine's descriptor-identity verdict binds the stored identity before the proposed
                    // check reads the request's namespace, so a value that is never written cannot be denied.
                    var bound = await BindDescriptorIdentityAsync(
                            request.MappingSet,
                            request.Resource,
                            targetKind,
                            body,
                            persisted,
                            documentId,
                            sessionCommandExecutor,
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                    // Last, because it reads the request's proposed value: every stored check has to have
                    // answered against the locked row first, or a proposed denial would mask the stored
                    // custom-view answer configured after NamespaceBased — including the 500 a nonconforming
                    // view behind it owes.
                    if (proposedNamespaceAuthorization is not null)
                    {
                        var proposedResult = await ExecuteDescriptorNamespaceAuthorizationAsync(
                                request.MappingSet,
                                documentId,
                                proposedNamespaceAuthorization,
                                bound.Body.Namespace,
                                sessionCommandExecutor,
                                cancellationToken
                            )
                            .ConfigureAwait(false);

                        var proposedFailure = MapNamespaceAuthorizationToResult(
                            proposedResult,
                            namespaceNotAuthorizedFactory,
                            namespaceAuthorizationInvalidFactory,
                            namespaceStaleTargetFactory
                        );

                        if (proposedFailure is not null)
                        {
                            await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                            return proposedFailure;
                        }
                    }

                    // A self-basis proposed check against an existing target is satisfied by the paired stored
                    // check that just authorized this row: a document's own DocumentId is immutable, so the
                    // proposed basis value is the value already authorized. Without that pair nothing proved
                    // it, so the plan fails closed.
                    var unpairedSelfBasis = FindUnpairedSelfBasisProposedCheck(customViewAuthorization);

                    if (unpairedSelfBasis is not null)
                    {
                        await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                        return namespaceAuthorizationInvalidFactory(
                            CustomViewAuthorizationSecurityConfigurationMessages.UnpairedSelfBasisProposedCheck(
                                unpairedSelfBasis.ConfiguredStrategy.StrategyName
                            ),
                            null
                        );
                    }

                    return await applyLoadedAsync(
                            bound,
                            persisted,
                            currentEtag,
                            writeSession,
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                default:
                    throw new InvalidOperationException(
                        $"Unexpected locked descriptor state result type '{lockedCurrentState.GetType().Name}'."
                    );
            }
        }
        catch
        {
            await TryRollbackAsync(writeSession, cancellationToken).ConfigureAwait(false);

            throw;
        }
    }

    /// <summary>
    /// Opens a write session for a descriptor POST create, runs the configured proposed namespace
    /// check before the insert, and rolls back without inserting on namespace denial so the create
    /// path never produces a partially-written document on a 403. The create-side ownership verdict is
    /// returned in the ownership slot, after the proposed filters and before the insert.
    /// </summary>
    private async Task<UpsertResult> ExecuteDescriptorInsertWithProposedNamespaceCheckAsync(
        DescriptorWriteRequest request,
        ExtractedDescriptorBody body,
        DocumentUuid documentUuid,
        short resourceKeyId,
        RelationalWriteNamespaceAuthorization? proposedNamespaceAuthorization,
        RelationalCustomViewAuthorization? customViewAuthorization,
        UpsertResult? deferredCreateOwnershipFailureResult,
        CancellationToken cancellationToken
    )
    {
        // A self-basis proposed check on a create has no DocumentId to prove membership for — the row does not
        // exist yet, so no view row can reference it. The denial is deterministic, so when nothing is configured
        // ahead of it no session is opened at all; the view is still validated so a misconfigured view keeps its
        // own 500.
        var selfBasisDenial = FindSelfBasisProposedCheck(customViewAuthorization);

        if (
            selfBasisDenial is not null
            && !NamespacePrecedesSelfBasisDenial(proposedNamespaceAuthorization, selfBasisDenial)
        )
        {
            return await BuildSelfBasisCreateDenialResultAsync(
                    request.MappingSet,
                    selfBasisDenial,
                    static failure => new UpsertResult.UpsertFailureCustomViewNotAuthorized(failure),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        // The ownership verdict was decided from the application context, so with no proposed filter configured
        // ahead of it the denial is deterministic too, and no session is opened for it. A self-basis denial
        // reaching here has the namespace check ahead of it, so that check still has to run first.
        if (
            deferredCreateOwnershipFailureResult is not null
            && proposedNamespaceAuthorization is null
            && selfBasisDenial is null
        )
        {
            return deferredCreateOwnershipFailureResult;
        }

        await using var writeSession = await _writeSessionFactory
            .CreateAsync(
                CreateCanonicalWriteContext(request, CanonicalWriteOperation.Post),
                cancellationToken
            )
            .ConfigureAwait(false);

        try
        {
            var sessionCommandExecutor = writeSession.CreateCommandExecutor();

            if (proposedNamespaceAuthorization is not null)
            {
                var proposedResult = await ExecuteDescriptorNamespaceAuthorizationAsync(
                        request.MappingSet,
                        documentId: 0L,
                        proposedNamespaceAuthorization,
                        body.Namespace,
                        sessionCommandExecutor,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                var proposedFailure = MapNamespaceAuthorizationToResult<UpsertResult>(
                    proposedResult,
                    static failure => new UpsertResult.UpsertFailureNamespaceNotAuthorized(failure),
                    static (failureMessage, diagnostics) =>
                        new UpsertResult.UpsertFailureSecurityConfiguration([failureMessage], diagnostics),
                    static () => new UpsertResult.UpsertFailureWriteConflict()
                );

                if (proposedFailure is not null)
                {
                    await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return proposedFailure;
                }
            }

            // The namespace check was configured first and authorized, so the denial configured after it is now
            // the first failure.
            if (selfBasisDenial is not null)
            {
                await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);

                return await BuildSelfBasisCreateDenialResultAsync(
                        request.MappingSet,
                        selfBasisDenial,
                        static failure => new UpsertResult.UpsertFailureCustomViewNotAuthorized(failure),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            // The ownership slot of a create: every proposed filter has authorized, and nothing is inserted.
            if (deferredCreateOwnershipFailureResult is not null)
            {
                await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return deferredCreateOwnershipFailureResult;
            }

            var insertResult = await InsertDescriptorAsync(
                    request,
                    body,
                    documentUuid,
                    resourceKeyId,
                    sessionCommandExecutor,
                    cancellationToken
                )
                .ConfigureAwait(false);

            writeSession.SetCanonicalWriteKind(CanonicalWriteKind.Applied);
            await writeSession.CommitAsync(cancellationToken).ConfigureAwait(false);
            RecordDescriptorEnqueueSuccessIfApplicable(
                request,
                DocumentCacheEnqueueTelemetryCanonicalOperation.Insert,
                insertResult.DocumentCacheEnqueueOutcome
            );
            return insertResult.Result;
        }
        catch
        {
            await TryRollbackAsync(writeSession, cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    private static TResult? MapNamespaceAuthorizationToResult<TResult>(
        NamespaceAuthorizationExecutionResult executionResult,
        Func<NamespaceAuthorizationFailure, TResult> namespaceNotAuthorizedFactory,
        Func<string, SecurityConfigurationFailureDiagnostic[]?, TResult> namespaceAuthorizationInvalidFactory,
        Func<TResult> staleTargetFactory
    )
        where TResult : class =>
        executionResult switch
        {
            NamespaceAuthorizationExecutionResult.Authorized => null,
            NamespaceAuthorizationExecutionResult.NotAuthorized notAuthorized =>
                namespaceNotAuthorizedFactory(notAuthorized.Failure),
            NamespaceAuthorizationExecutionResult.InvalidAuthorizationFailure invalidFailure =>
                namespaceAuthorizationInvalidFactory(
                    invalidFailure.FailureMessage,
                    invalidFailure.Diagnostics
                ),
            // Descriptor write/delete paths row-lock the target before the namespace check, so a stale
            // target is not expected; the caller maps it defensively to its conflict/not-exists outcome.
            NamespaceAuthorizationExecutionResult.StaleTarget => staleTargetFactory(),
            _ => throw new InvalidOperationException(
                $"Unsupported namespace authorization execution result '{executionResult.GetType().Name}'."
            ),
        };

    private async Task<DescriptorLockedPreconditionResult?> EvaluateNamespaceAuthorizationAsync(
        MappingSet mappingSet,
        long documentId,
        RelationalWriteNamespaceAuthorization namespaceAuthorization,
        string? proposedNamespace,
        IRelationalCommandExecutor sessionCommandExecutor,
        CancellationToken cancellationToken
    )
    {
        var result = await ExecuteDescriptorNamespaceAuthorizationAsync(
                mappingSet,
                documentId,
                namespaceAuthorization,
                proposedNamespace,
                sessionCommandExecutor,
                cancellationToken
            )
            .ConfigureAwait(false);

        return MapNamespaceAuthorizationToResult<DescriptorLockedPreconditionResult>(
            result,
            static failure => new DescriptorLockedPreconditionResult.NamespaceNotAuthorized(failure),
            static (failureMessage, diagnostics) =>
                new DescriptorLockedPreconditionResult.NamespaceAuthorizationInvalid(
                    failureMessage,
                    diagnostics
                ),
            // The If-Match path locks the target before this check, so a stale target maps to the same
            // missing-document precondition the caller already resolves to not-exists/conflict.
            static () => DescriptorLockedPreconditionResult.MissingDocument.Instance
        );
    }

    /// <summary>
    /// Runs the stored-stamp ownership check against the descriptor write session's command executor — the
    /// executor, compiler and failure mapper every other ownership path uses — inside the transaction that
    /// locked the target.
    /// </summary>
    private Task<OwnershipAuthorizationExecutionResult> ExecuteDescriptorOwnershipAuthorizationAsync(
        MappingSet mappingSet,
        long documentId,
        RelationalOwnershipAuthorization ownershipAuthorization,
        IRelationalCommandExecutor sessionCommandExecutor,
        CancellationToken cancellationToken
    ) =>
        new OwnershipAuthorizationExecutor(
            sessionCommandExecutor,
            _relationshipAuthorizationProviderFailureExtractor
        ).ExecuteAsync(
            new OwnershipAuthorizationExecutionRequest(
                mappingSet,
                documentId,
                ownershipAuthorization.Check,
                ownershipAuthorization.OwnershipTokenParameterization
            ),
            cancellationToken
        );

    private static TResult? MapOwnershipAuthorizationToResult<TResult>(
        OwnershipAuthorizationExecutionResult executionResult,
        Func<OwnershipAuthorizationFailure, TResult> ownershipNotAuthorizedFactory,
        Func<string, SecurityConfigurationFailureDiagnostic[]?, TResult> ownershipAuthorizationInvalidFactory,
        Func<TResult> staleTargetFactory
    )
        where TResult : class =>
        executionResult switch
        {
            OwnershipAuthorizationExecutionResult.Authorized => null,
            OwnershipAuthorizationExecutionResult.NotAuthorized notAuthorized =>
                ownershipNotAuthorizedFactory(notAuthorized.Failure),
            OwnershipAuthorizationExecutionResult.InvalidAuthorizationFailure invalidFailure =>
                ownershipAuthorizationInvalidFactory(
                    invalidFailure.FailureMessage,
                    invalidFailure.Diagnostics
                ),
            // Unreachable while the target lock holds; mapped defensively like the namespace segments.
            OwnershipAuthorizationExecutionResult.StaleTarget => staleTargetFactory(),
            _ => throw new InvalidOperationException(
                $"Unsupported ownership authorization execution result '{executionResult.GetType().Name}'."
            ),
        };

    private async Task<DescriptorLockedPreconditionResult?> EvaluateLockedOwnershipAuthorizationAsync(
        MappingSet mappingSet,
        long documentId,
        RelationalOwnershipAuthorization ownershipAuthorization,
        IRelationalCommandExecutor sessionCommandExecutor,
        CancellationToken cancellationToken
    )
    {
        var result = await ExecuteDescriptorOwnershipAuthorizationAsync(
                mappingSet,
                documentId,
                ownershipAuthorization,
                sessionCommandExecutor,
                cancellationToken
            )
            .ConfigureAwait(false);

        return MapOwnershipAuthorizationToResult<DescriptorLockedPreconditionResult>(
            result,
            static failure => new DescriptorLockedPreconditionResult.OwnershipNotAuthorized(failure),
            static (failureMessage, diagnostics) =>
                new DescriptorLockedPreconditionResult.OwnershipAuthorizationInvalid(
                    failureMessage,
                    diagnostics
                ),
            static () => DescriptorLockedPreconditionResult.MissingDocument.Instance
        );
    }

    /// <summary>
    /// Executes a descriptor write and records canonical writer wait telemetry for the applied or
    /// failed outcome.
    /// </summary>
    private async Task<DescriptorWritePersistResult> ExecuteDescriptorWriteReturningContentVersionWithTelemetryAsync(
        DescriptorWriteRequest request,
        IRelationalCommandExecutor commandExecutor,
        RelationalCommand command,
        DocumentCacheEnqueueTelemetryCanonicalOperation canonicalOperation,
        CancellationToken cancellationToken
    )
    {
        long canonicalPersistStartTimestamp = Stopwatch.GetTimestamp();
        try
        {
            var persistedWrite = await ExecuteWriteReturningPersistResultAsync(
                    commandExecutor,
                    command,
                    cancellationToken
                )
                .ConfigureAwait(false);

            RecordDescriptorCanonicalWriterWait(
                request,
                DocumentCacheWriterTelemetryLabel.AppliedWrite,
                canonicalPersistStartTimestamp
            );

            return persistedWrite;
        }
        catch (DbException ex)
        {
            RecordDescriptorCanonicalWriterWait(
                request,
                DocumentCacheWriterTelemetryLabel.Failed,
                canonicalPersistStartTimestamp
            );

            RecordDescriptorEnqueueFailureIfClassified(request, canonicalOperation, ex);
            throw;
        }
        catch
        {
            RecordDescriptorCanonicalWriterWait(
                request,
                DocumentCacheWriterTelemetryLabel.Failed,
                canonicalPersistStartTimestamp
            );

            throw;
        }
    }

    private void RecordDescriptorEnqueueSuccessIfApplicable(
        DescriptorWriteRequest request,
        DocumentCacheEnqueueTelemetryCanonicalOperation canonicalOperation,
        DocumentCacheEnqueueOutcome enqueueOutcome
    )
    {
        DocumentCacheEnqueueTelemetryWriteBoundary.RecordSuccessIfEnqueueSucceededBestEffort(
            _documentCacheEnqueueTelemetry,
            _dataStoreSelection,
            _documentCacheTargetRegistry,
            request.TenantKey,
            request.MappingSet.Key.Dialect,
            enqueueOutcome,
            canonicalOperation,
            DocumentCacheEnqueueTelemetryResourceKind.Descriptor,
            _logger
        );
    }

    private CanonicalWriteContext CreateCanonicalWriteContext(
        DescriptorWriteRequest request,
        CanonicalWriteOperation operation
    ) =>
        new(
            request.Resource,
            operation,
            request.MappingSet,
            DocumentCacheTelemetryTargetKeyResolver.Resolve(_dataStoreSelection, request.TenantKey)
        );

    private CanonicalWriteContext CreateCanonicalWriteContext(DescriptorDeleteRequest request) =>
        new(
            request.Resource,
            CanonicalWriteOperation.Delete,
            request.MappingSet,
            DocumentCacheTelemetryTargetKeyResolver.Resolve(_dataStoreSelection, request.TenantKey)
        );

    private void RecordDescriptorEnqueueFailureIfClassified(
        DescriptorWriteRequest request,
        DocumentCacheEnqueueTelemetryCanonicalOperation canonicalOperation,
        DbException exception
    )
    {
        DocumentCacheEnqueueTelemetryWriteBoundary.RecordFailureIfClassifiedBestEffort(
            _documentCacheEnqueueTelemetry,
            _documentCacheProviderCommandTimeoutClassifier,
            _dataStoreSelection,
            _documentCacheTargetRegistry,
            request.TenantKey,
            request.MappingSet.Key.Dialect,
            canonicalOperation,
            DocumentCacheEnqueueTelemetryResourceKind.Descriptor,
            exception,
            _logger
        );
    }

    private void RecordDescriptorCanonicalWriterWait(
        DescriptorWriteRequest request,
        string outcome,
        long startTimestamp
    )
    {
        _documentCacheWriterTelemetry.RecordSameDocumentWait(
            DocumentCacheWriterMetricContext.ForCanonicalWriter(
                request.MappingSet.Key.Dialect,
                DocumentCacheTelemetryTargetKeyResolver.Resolve(_dataStoreSelection, request.TenantKey),
                DocumentCacheWriterTelemetryLabel.CanonicalWrite,
                outcome
            ),
            DocumentCacheWriterContentionParticipant.CanonicalWriter,
            DocumentCacheWriterContentionPhase.CanonicalPersist,
            DocumentCacheWriterTelemetry.GetElapsedTime(startTimestamp)
        );
    }

    /// <summary>
    /// Executes a descriptor write whose final statement surfaces the owning document's
    /// <c>ContentVersion</c> and returns that value for etag composition. Every descriptor write whose
    /// success result carries an etag (INSERT plus both UPDATE variants) surfaces ContentVersion:
    /// the INSERT returns the insert-time value (the stamp trigger only mirrors it on descriptor
    /// insert), and each UPDATE re-selects the post-trigger bumped value that a later GET reads.
    /// </summary>
    private static Task<DescriptorWritePersistResult> ExecuteWriteReturningPersistResultAsync(
        IRelationalCommandExecutor commandExecutor,
        RelationalCommand command,
        CancellationToken cancellationToken
    ) =>
        commandExecutor.ExecuteReaderAsync(
            command,
            static async (reader, ct) =>
            {
                // Every descriptor write batch ends with the row-producing SELECT "ContentVersion".
                // Neither Npgsql nor SqlClient surfaces the preceding UPDATE/INSERT/MERGE as a
                // row-bearing result set, so in practice the trailing SELECT is the first exposed
                // result set. Scan defensively anyway rather than depending on that ordering:
                // advance past any leading result set a driver might expose and stop at the first
                // row, which is the ContentVersion the trailing SELECT produces.
                do
                {
                    if (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        return new DescriptorWritePersistResult(
                            reader.GetRequiredFieldValue<long>("ContentVersion"),
                            DocumentCacheEnqueueOutcomeConversion.FromDescriptorWrite(
                                reader.GetRequiredFieldValue<int>("DocumentCacheEnqueueOutcome")
                            )
                        );
                    }
                } while (await reader.NextResultAsync(ct).ConfigureAwait(false));

                throw new InvalidOperationException(
                    "Descriptor write did not surface a ContentVersion value for etag composition."
                );
            },
            cancellationToken
        );

    private sealed record DescriptorWritePersistResult(
        long ContentVersion,
        DocumentCacheEnqueueOutcome DocumentCacheEnqueueOutcome
    );

    private static CanonicalWriteOperation GetCanonicalOperation(
        DescriptorPreconditionTargetKind targetKind
    ) =>
        targetKind switch
        {
            DescriptorPreconditionTargetKind.Post => CanonicalWriteOperation.Post,
            DescriptorPreconditionTargetKind.Put => CanonicalWriteOperation.Put,
            _ => throw new ArgumentOutOfRangeException(
                nameof(targetKind),
                targetKind,
                "Unsupported descriptor write operation."
            ),
        };

    private sealed record DescriptorWriteAppliedResult<TResult>(
        TResult Result,
        DocumentCacheEnqueueOutcome DocumentCacheEnqueueOutcome
    );

    // ── PostgreSQL SQL builders ──────────────────────────────────────────

    private static RelationalCommand BuildPostgresqlInsertCommand(
        ExtractedDescriptorBody body,
        DocumentUuid documentUuid,
        short resourceKeyId,
        short? createdByOwnershipTokenId
    )
    {
        // The data-modifying CTE performs the insert graph, then a separate statement reads the inserted
        // document and projection work row so PostgreSQL observes trigger side effects in this transaction.
        const string Sql = """
            WITH new_doc AS (
                INSERT INTO dms."Document" ("DocumentUuid", "ResourceKeyId", "CreatedByOwnershipTokenId")
                VALUES (@documentUuid, @resourceKeyId, @createdByOwnershipTokenId)
                RETURNING "DocumentId"
            )
            , new_descriptor AS (
                INSERT INTO dms."Descriptor" (
                    "DocumentId", "ResourceKeyId", "Namespace", "CodeValue", "ShortDescription",
                    "Description", "EffectiveBeginDate", "EffectiveEndDate"
                )
                SELECT
                    "DocumentId", @resourceKeyId, @namespace, @codeValue, @shortDescription,
                    @description, @effectiveBeginDate::date, @effectiveEndDate::date
                FROM new_doc
            )
            SELECT 1 WHERE false;

            SELECT
                document."ContentVersion" AS "ContentVersion",
                CASE
                    WHEN EXISTS (
                        SELECT 1
                        FROM dms."DocumentProjectionWork" work
                        WHERE work."DocumentId" = document."DocumentId"
                          AND work."RequiredContentVersion" >= document."ContentVersion"
                    )
                    THEN @enqueueOutcomeAlreadySatisfied
                    ELSE @enqueueOutcomeNoWorkQueued
                END AS "DocumentCacheEnqueueOutcome"
            FROM dms."Document" document
            WHERE document."DocumentUuid" = @documentUuid;
            """;

        return new RelationalCommand(
            Sql,
            BuildInsertParameters(
                body,
                documentUuid,
                resourceKeyId,
                createdByOwnershipTokenId,
                SqlDialect.Pgsql
            )
        );
    }

    private static RelationalCommand BuildMssqlInsertCommand(
        ExtractedDescriptorBody body,
        DocumentUuid documentUuid,
        short resourceKeyId,
        short? createdByOwnershipTokenId
    )
    {
        // Capture DocumentId and ContentVersion from the document insert via OUTPUT ... INTO,
        // then carry DocumentId into the descriptor insert. The database allocates DescriptorId
        // independently; this batch does not consume it. Run both inserts before the
        // trailing SELECT so the reader sees a single final result with ContentVersion and the
        // cache enqueue outcome. [dms].[Document] carries no trigger, so OUTPUT is legal there,
        // and the descriptor stamp trigger only mirrors (never bumps) ContentVersion on descriptor
        // INSERT, so the captured value is exactly what a later GET reads.
        const string Sql = """
            DECLARE @insertedDocument TABLE ([DocumentId] BIGINT, [ContentVersion] BIGINT);

            INSERT INTO [dms].[Document] ([DocumentUuid], [ResourceKeyId], [CreatedByOwnershipTokenId])
            OUTPUT INSERTED.[DocumentId], INSERTED.[ContentVersion]
                INTO @insertedDocument ([DocumentId], [ContentVersion])
            VALUES (@documentUuid, @resourceKeyId, @createdByOwnershipTokenId);

            INSERT INTO [dms].[Descriptor] (
                [DocumentId], [ResourceKeyId], [Namespace], [CodeValue], [ShortDescription],
                [Description], [EffectiveBeginDate], [EffectiveEndDate]
            )
            SELECT
                [DocumentId], @resourceKeyId, @namespace, @codeValue, @shortDescription,
                @description, @effectiveBeginDate, @effectiveEndDate
            FROM @insertedDocument;

            SELECT
                inserted.[ContentVersion],
                CAST(CASE
                    WHEN EXISTS (
                        SELECT TOP (1) 1
                        FROM [dms].[DocumentProjectionWork] work
                        WHERE work.[DocumentId] = inserted.[DocumentId]
                          AND work.[RequiredContentVersion] >= inserted.[ContentVersion]
                    )
                    THEN @enqueueOutcomeAlreadySatisfied
                    ELSE @enqueueOutcomeNoWorkQueued
                END AS int) AS [DocumentCacheEnqueueOutcome]
            FROM @insertedDocument inserted;
            """;

        return new RelationalCommand(
            Sql,
            BuildInsertParameters(
                body,
                documentUuid,
                resourceKeyId,
                createdByOwnershipTokenId,
                SqlDialect.Mssql
            )
        );
    }

    // Update SQL builders (PUT and POST-as-update)

    private static RelationalCommand BuildPostgresqlUpdateCommand(
        ExtractedDescriptorBody body,
        long documentId
    )
    {
        // The descriptor stamp trigger bumps dms."Document"."ContentVersion" in an AFTER UPDATE trigger,
        // so it is not visible to a RETURNING on the descriptor UPDATE; re-select the post-trigger value.
        const string Sql = """
            UPDATE dms."Descriptor"
            SET "Namespace" = @namespace,
                "CodeValue" = @codeValue,
                "ShortDescription" = @shortDescription,
                "Description" = @description,
                "EffectiveBeginDate" = @effectiveBeginDate::date,
                "EffectiveEndDate" = @effectiveEndDate::date
            WHERE "DocumentId" = @documentId;

            SELECT
                document."ContentVersion" AS "ContentVersion",
                CASE
                    WHEN EXISTS (
                        SELECT 1
                        FROM dms."DocumentProjectionWork" work
                        WHERE work."DocumentId" = document."DocumentId"
                          AND work."RequiredContentVersion" >= document."ContentVersion"
                    )
                    THEN @enqueueOutcomeAlreadySatisfied
                    ELSE @enqueueOutcomeNoWorkQueued
                END AS "DocumentCacheEnqueueOutcome"
            FROM dms."Document" document
            WHERE document."DocumentId" = @documentId;
            """;

        return new RelationalCommand(Sql, BuildUpdateParameters(body, documentId, SqlDialect.Pgsql));
    }

    private static RelationalCommand BuildMssqlUpdateCommand(ExtractedDescriptorBody body, long documentId)
    {
        // The descriptor stamp trigger bumps [dms].[Document].[ContentVersion] in an AFTER UPDATE
        // trigger, so OUTPUT on the descriptor UPDATE would return the pre-trigger value (and MSSQL
        // disallows a plain OUTPUT on a trigger-bearing table); re-select the post-trigger value.
        const string Sql = """
            UPDATE [dms].[Descriptor]
            SET [Namespace] = @namespace,
                [CodeValue] = @codeValue,
                [ShortDescription] = @shortDescription,
                [Description] = @description,
                [EffectiveBeginDate] = @effectiveBeginDate,
                [EffectiveEndDate] = @effectiveEndDate
            WHERE [DocumentId] = @documentId;

            SELECT
                document.[ContentVersion] AS [ContentVersion],
                CAST(CASE
                    WHEN EXISTS (
                        SELECT TOP (1) 1
                        FROM [dms].[DocumentProjectionWork] work
                        WHERE work.[DocumentId] = document.[DocumentId]
                          AND work.[RequiredContentVersion] >= document.[ContentVersion]
                    )
                    THEN @enqueueOutcomeAlreadySatisfied
                    ELSE @enqueueOutcomeNoWorkQueued
                END AS int) AS [DocumentCacheEnqueueOutcome]
            FROM [dms].[Document] document
            WHERE document.[DocumentId] = @documentId;
            """;

        return new RelationalCommand(Sql, BuildUpdateParameters(body, documentId, SqlDialect.Mssql));
    }

    // ── Persisted descriptor read ──────────────────────────────────────────

    private static async Task<PersistedDescriptorState?> ReadPersistedDescriptorAsync(
        IRelationalCommandExecutor commandExecutor,
        long documentId,
        CancellationToken cancellationToken
    )
    {
        var command = commandExecutor.Dialect switch
        {
            SqlDialect.Pgsql => BuildPostgresqlReadCommand(documentId),
            SqlDialect.Mssql => BuildMssqlReadCommand(documentId),
            _ => throw new NotSupportedException(
                $"Descriptor read does not support SQL dialect '{commandExecutor.Dialect}'."
            ),
        };

        return await commandExecutor
            .ExecuteReaderAsync(
                command,
                static async (reader, ct) =>
                {
                    if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        return null;
                    }

                    return new PersistedDescriptorState(
                        // dms.Descriptor.Namespace is NOT NULL in both the generated PostgreSQL and
                        // SQL Server DDL, so a persisted descriptor row always carries a namespace.
                        // Read it required: there is no stored-NULL descriptor namespace to route to
                        // the namespace-authorization uninitialized branch.
                        Namespace: reader.GetRequiredFieldValue<string>("Namespace"),
                        CodeValue: reader.GetRequiredFieldValue<string>("CodeValue"),
                        ShortDescription: reader.GetNullableFieldValue<string>("ShortDescription"),
                        Description: reader.GetNullableFieldValue<string>("Description"),
                        EffectiveBeginDate: reader.GetNullableDateFieldValue("EffectiveBeginDate"),
                        EffectiveEndDate: reader.GetNullableDateFieldValue("EffectiveEndDate")
                    );
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private static RelationalCommand BuildPostgresqlReadCommand(long documentId)
    {
        const string Sql = """
            SELECT "Namespace", "CodeValue", "ShortDescription", "Description", "EffectiveBeginDate", "EffectiveEndDate"
            FROM dms."Descriptor"
            WHERE "DocumentId" = @documentId;
            """;

        return new RelationalCommand(Sql, [new RelationalParameter("@documentId", documentId)]);
    }

    private static RelationalCommand BuildMssqlReadCommand(long documentId)
    {
        const string Sql = """
            SELECT [Namespace], [CodeValue], [ShortDescription], [Description], [EffectiveBeginDate], [EffectiveEndDate]
            FROM [dms].[Descriptor]
            WHERE [DocumentId] = @documentId;
            """;

        return new RelationalCommand(Sql, [new RelationalParameter("@documentId", documentId)]);
    }

    // ── No-op detection ─────────────────────────────────────────────────

    private static bool IsDescriptorUnchanged(
        ExtractedDescriptorBody body,
        PersistedDescriptorState persisted
    )
    {
        return DescriptorNoOpComparer.IsUnchanged(
            body,
            persisted.ShortDescription,
            persisted.Description,
            persisted.EffectiveBeginDate,
            persisted.EffectiveEndDate
        );
    }

    private sealed record PersistedDescriptorState(
        // Namespace is non-null: dms.Descriptor.Namespace is NOT NULL in the generated PostgreSQL and
        // SQL Server DDL, so a persisted descriptor row always has a namespace. (Generic resources can
        // carry a stored-null namespace that namespace authorization surfaces as the
        // stored-namespace-uninitialized 403; descriptors cannot reach that state.)
        string Namespace,
        string CodeValue,
        string? ShortDescription,
        string? Description,
        DateOnly? EffectiveBeginDate,
        DateOnly? EffectiveEndDate
    )
    {
        public string Uri => $"{Namespace}#{CodeValue}";
    }

    /// <summary>
    /// A descriptor request body after the database's descriptor-identity verdict: when the request names the
    /// locked descriptor, <see cref="Body"/> carries the persisted <c>Namespace</c> and <c>CodeValue</c>, so the
    /// stored casing, SQL Server collation aliases and component splits survive; otherwise it is the request body
    /// unchanged and <see cref="IdentityChanged"/> is set.
    /// </summary>
    private sealed record BoundDescriptorBody(ExtractedDescriptorBody Body, bool IdentityChanged);

    /// <summary>
    /// Binds the persisted descriptor identity into the request body. A POST target was matched by identity, so
    /// it always binds. A PUT binds when its URI is ordinally the stored one, or when the descriptor probe
    /// resolves its URI to the locked document; any other URI is an identity change. The probe, not a C#
    /// comparer, decides, so PostgreSQL folds under <c>pg_c_utf8</c> and SQL Server accepts its collation
    /// aliases exactly as the unique index does.
    /// </summary>
    private static async Task<BoundDescriptorBody> BindDescriptorIdentityAsync(
        MappingSet mappingSet,
        QualifiedResourceName resource,
        DescriptorPreconditionTargetKind targetKind,
        ExtractedDescriptorBody body,
        PersistedDescriptorState persisted,
        long lockedDocumentId,
        IRelationalCommandExecutor sessionCommandExecutor,
        CancellationToken cancellationToken
    )
    {
        BoundDescriptorBody bound = new(
            body with
            {
                Namespace = persisted.Namespace,
                CodeValue = persisted.CodeValue,
            },
            IdentityChanged: false
        );

        if (
            targetKind is DescriptorPreconditionTargetKind.Post
            || string.Equals(body.Uri, persisted.Uri, StringComparison.Ordinal)
        )
        {
            return bound;
        }

        var probedDocumentId = await RelationalWriteTargetLookupSupport
            .TryResolveDescriptorDocumentIdAsync(
                sessionCommandExecutor,
                mappingSet,
                resource,
                body.Uri,
                cancellationToken
            )
            .ConfigureAwait(false);

        return probedDocumentId == lockedDocumentId
            ? bound
            : new BoundDescriptorBody(body, IdentityChanged: true);
    }

    private enum DescriptorPreconditionTargetKind
    {
        Post,
        Put,
        Delete,
    }

    private abstract record DescriptorLockedPreconditionResult
    {
        private DescriptorLockedPreconditionResult() { }

        public sealed record NotFound : DescriptorLockedPreconditionResult
        {
            private NotFound() { }

            public static NotFound Instance { get; } = new();
        }

        public sealed record MissingDocument : DescriptorLockedPreconditionResult
        {
            private MissingDocument() { }

            public static MissingDocument Instance { get; } = new();
        }

        public sealed record MissingDescriptor(long DocumentId) : DescriptorLockedPreconditionResult;

        public sealed record NamespaceNotAuthorized(NamespaceAuthorizationFailure Failure)
            : DescriptorLockedPreconditionResult;

        public sealed record NamespaceAuthorizationInvalid(
            string FailureMessage,
            SecurityConfigurationFailureDiagnostic[]? Diagnostics = null
        ) : DescriptorLockedPreconditionResult;

        public sealed record CustomViewNotAuthorized(CustomViewAuthorizationFailure Failure)
            : DescriptorLockedPreconditionResult;

        public sealed record CustomViewAuthorizationInvalid(
            string FailureMessage,
            SecurityConfigurationFailureDiagnostic[]? Diagnostics = null
        ) : DescriptorLockedPreconditionResult;

        public sealed record Mismatch(ETagPreconditionFailureReason Reason)
            : DescriptorLockedPreconditionResult;

        /// <summary>The stored-stamp check denied the locked target: §2.13 or §2.14.</summary>
        public sealed record OwnershipNotAuthorized(OwnershipAuthorizationFailure Failure)
            : DescriptorLockedPreconditionResult;

        public sealed record OwnershipAuthorizationInvalid(
            string FailureMessage,
            SecurityConfigurationFailureDiagnostic[]? Diagnostics = null
        ) : DescriptorLockedPreconditionResult;

        /// <summary>
        /// POST only: a result decided before the session opened and owed in the ownership slot of the branch the
        /// resolved target selected — the create-side verdict for a create, the deferred token cap for an update.
        /// </summary>
        public sealed record DeferredPostOwnershipFailure(UpsertResult Result)
            : DescriptorLockedPreconditionResult;

        /// <summary>
        /// The result the POST branch selected by the resolved target owes before anything else runs.
        /// </summary>
        public sealed record BranchImmediate(DescriptorPostBranch.Immediate Immediate)
            : DescriptorLockedPreconditionResult;

        /// <param name="Bound">
        /// The request body bound to the persisted identity for POST and PUT; <c>null</c> for DELETE.
        /// </param>
        public sealed record Loaded(
            RelationalWriteTargetContext.ExistingDocument TargetContext,
            PersistedDescriptorState Persisted,
            string CurrentEtag,
            BoundDescriptorBody? Bound
        ) : DescriptorLockedPreconditionResult;
    }

    private abstract record DescriptorCurrentStateLoadResult
    {
        private DescriptorCurrentStateLoadResult() { }

        public sealed record MissingDocument : DescriptorCurrentStateLoadResult
        {
            private MissingDocument() { }

            public static MissingDocument Instance { get; } = new();
        }

        public sealed record MissingDescriptor : DescriptorCurrentStateLoadResult
        {
            private MissingDescriptor() { }

            public static MissingDescriptor Instance { get; } = new();
        }

        public sealed record Loaded(PersistedDescriptorState State, string Etag)
            : DescriptorCurrentStateLoadResult;
    }

    private async Task<DescriptorCurrentStateLoadResult> LoadLockedDescriptorCurrentStateAsync(
        SqlDialect dialect,
        string effectiveSchemaHash,
        string? profileName,
        long documentId,
        IRelationalWriteSession writeSession,
        CancellationToken cancellationToken
    )
    {
        var lockedContentVersion = await RelationalWriteTargetLocking
            .TryLockExistingTargetAsync(dialect, documentId, writeSession, cancellationToken)
            .ConfigureAwait(false);

        if (lockedContentVersion is null)
        {
            return DescriptorCurrentStateLoadResult.MissingDocument.Instance;
        }

        var persistedDescriptor = await ReadPersistedDescriptorAsync(
                writeSession.CreateCommandExecutor(),
                documentId,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (persistedDescriptor is null)
        {
            return DescriptorCurrentStateLoadResult.MissingDescriptor.Instance;
        }

        // The current etag is composed from the locked ContentVersion and the active profile so a
        // no-op write returns the same profile-sensitive etag a GET of that representation would.
        // If-Match comparison stays profile-insensitive because EtagMatchProjection projects the
        // profileCode out, retaining only ContentVersion and schemaEpoch.
        return new DescriptorCurrentStateLoadResult.Loaded(
            persistedDescriptor,
            _servedEtagComposer.Compose(
                new ServedEtagContext(
                    effectiveSchemaHash,
                    ResponseFormat.Json,
                    profileName,
                    LinksEnabled: false,
                    lockedContentVersion.Value
                )
            )
        );
    }

    private static string BuildMissingDescriptorMessage(QualifiedResourceName resource, long documentId) =>
        $"Descriptor row not found for DocumentId {documentId} on resource "
        + $"'{RelationalWriteSupport.FormatResource(resource)}'.";

    private static async Task TryRollbackAsync(
        IRelationalWriteSession writeSession,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await writeSession.RollbackAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // Best-effort rollback in exception handlers: ignore sessions already completed.
        }
    }

    // ── Parameter builders ───────────────────────────────────────────────

    /// <param name="createdByOwnershipTokenId">
    /// The API client's <c>CreatorOwnershipTokenId</c>, or <see langword="null"/> when it has none. Bound
    /// either way so each dialect keeps one insert statement text, and typed explicitly for the same reason
    /// the regular-resource insert types it: a null reaches the driver as <c>DBNull</c>, which carries no
    /// type of its own.
    /// </param>
    private static List<RelationalParameter> BuildInsertParameters(
        ExtractedDescriptorBody body,
        DocumentUuid documentUuid,
        short resourceKeyId,
        short? createdByOwnershipTokenId,
        SqlDialect dialect
    )
    {
        var parameters = BuildCommonFieldParameters(body, dialect);
        parameters.Add(new RelationalParameter("@documentUuid", documentUuid.Value));
        parameters.Add(new RelationalParameter("@resourceKeyId", resourceKeyId));
        parameters.Add(
            new RelationalParameter(
                "@createdByOwnershipTokenId",
                createdByOwnershipTokenId,
                static parameter => parameter.DbType = DbType.Int16
            )
        );
        AddEnqueueOutcomeParameters(parameters);
        return parameters;
    }

    private static List<RelationalParameter> BuildUpdateParameters(
        ExtractedDescriptorBody body,
        long documentId,
        SqlDialect dialect
    )
    {
        var parameters = BuildCommonFieldParameters(body, dialect);
        parameters.Add(new RelationalParameter("@documentId", documentId));
        AddEnqueueOutcomeParameters(parameters);
        return parameters;
    }

    private static void AddEnqueueOutcomeParameters(List<RelationalParameter> parameters)
    {
        parameters.Add(
            new RelationalParameter(
                EnqueueOutcomeNoWorkQueuedParameterName,
                (int)DocumentCacheEnqueueOutcome.NoWorkQueued
            )
        );
        parameters.Add(
            new RelationalParameter(
                EnqueueOutcomeAlreadySatisfiedParameterName,
                (int)DocumentCacheEnqueueOutcome.AlreadySatisfied
            )
        );
    }

    /// <summary>
    /// Binds the <c>dms.Descriptor</c> field values. On SQL Server every field is declared from its column,
    /// so a short value, a long value and a null declare the same type and the statement reuses one cached
    /// plan; the declarations do nothing on PostgreSQL.
    /// </summary>
    /// <remarks>
    /// The effective dates bind as SQL Server <c>date</c> values, the columns' type, also when null.
    /// PostgreSQL keeps the <c>yyyy-MM-dd</c> text and its <c>::date</c> cast.
    /// </remarks>
    private static List<RelationalParameter> BuildCommonFieldParameters(
        ExtractedDescriptorBody body,
        SqlDialect dialect
    )
    {
        return
        [
            new RelationalParameter(
                "@namespace",
                body.Namespace,
                MssqlParameterDeclarations.ForString(DescriptorStringColumnLengths.Namespace)
            ),
            new RelationalParameter(
                "@codeValue",
                body.CodeValue,
                MssqlParameterDeclarations.ForString(DescriptorStringColumnLengths.CodeValue)
            ),
            new RelationalParameter(
                "@shortDescription",
                body.ShortDescription,
                MssqlParameterDeclarations.ForString(DescriptorStringColumnLengths.ShortDescription)
            ),
            new RelationalParameter(
                "@description",
                body.Description,
                MssqlParameterDeclarations.ForString(DescriptorStringColumnLengths.Description)
            ),
            BuildEffectiveDateParameter("@effectiveBeginDate", body.EffectiveBeginDate, dialect),
            BuildEffectiveDateParameter("@effectiveEndDate", body.EffectiveEndDate, dialect),
        ];
    }

    private static readonly Action<DbParameter> _declareMssqlDate = MssqlParameterDeclarations.For(
        new RelationalScalarType(ScalarKind.Date)
    );

    private static RelationalParameter BuildEffectiveDateParameter(
        string name,
        DateOnly? value,
        SqlDialect dialect
    ) =>
        dialect is SqlDialect.Mssql
            ? new RelationalParameter(name, value, _declareMssqlDate)
            : new RelationalParameter(name, (object?)value?.ToString("yyyy-MM-dd"));
}
