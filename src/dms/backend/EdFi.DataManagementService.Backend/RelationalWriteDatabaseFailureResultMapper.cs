// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Core.External.Backend;
using EdFi.DataManagementService.Core.External.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using JsonObject = System.Text.Json.Nodes.JsonObject;
using JsonValue = System.Text.Json.Nodes.JsonValue;

namespace EdFi.DataManagementService.Backend;

internal sealed class RelationalWriteDatabaseFailureResultMapper(
    IRelationalWriteExceptionClassifier writeExceptionClassifier,
    IRelationalWriteConstraintResolver writeConstraintResolver,
    ILogger? logger = null
)
{
    private readonly IRelationalWriteExceptionClassifier _writeExceptionClassifier = writeExceptionClassifier
        ?? throw new ArgumentNullException(nameof(writeExceptionClassifier));

    private readonly IRelationalWriteConstraintResolver _writeConstraintResolver = writeConstraintResolver
        ?? throw new ArgumentNullException(nameof(writeConstraintResolver));

    private readonly ILogger _logger = logger ?? NullLogger.Instance;

    /// <summary>
    /// Shapes a provider failure that arrives before an execution request is resolved - the first
    /// phase's target capture, stored authorization, reference resolution and hydration, or the
    /// creation of the write session itself. Both transience and an indeterminate outcome are
    /// properties of the exception alone, so a deadlock victim there is as retryable as one raised
    /// by the write itself; only the operation kind is needed to shape the result.
    /// </summary>
    public bool TryBuildWithoutResolvedRequest(
        RelationalWriteOperationKind operationKind,
        DbException exception,
        out RelationalWriteExecutorResult? result
    )
    {
        if (_writeExceptionClassifier.IsTransientFailure(exception))
        {
            result = BuildTransientWriteConflictResult(
                operationKind,
                _writeExceptionClassifier.GetTransientFailureCause(exception)
            );
            return true;
        }

        if (IsIndeterminateOutcome(exception))
        {
            result = BuildIndeterminateOutcomeFailureResult(operationKind, exception, resource: null);
            return true;
        }

        result = null;
        return false;
    }

    public bool TryBuild(
        RelationalWriteExecutorRequest request,
        DbException exception,
        out RelationalWriteExecutorResult? result
    )
    {
        result = null;

        if (_writeExceptionClassifier.IsTransientFailure(exception))
        {
            result = BuildTransientWriteConflictResult(
                request.OperationKind,
                _writeExceptionClassifier.GetTransientFailureCause(exception)
            );
            return true;
        }

        if (!_writeExceptionClassifier.TryClassify(exception, out var classification))
        {
            return false;
        }

        result = classification switch
        {
            RelationalWriteExceptionClassification.ConstraintViolation violation =>
                BuildConstraintViolationFailureResult(request, violation),
            RelationalWriteExceptionClassification.IndeterminateOutcomeFailure =>
                BuildIndeterminateOutcomeFailureResult(
                    request.OperationKind,
                    exception,
                    request.WritePlan.Model.Resource
                ),
            // A unique violation whose constraint name could not be extracted (e.g. a localized
            // SQL Server message) is still confirmed unique by the provider error code.
            RelationalWriteExceptionClassification.UnrecognizedWriteFailure
                when _writeExceptionClassifier.IsUniqueConstraintViolation(exception) =>
                BuildNonUniqueValuesFailureResult(request, constraintName: null),
            RelationalWriteExceptionClassification.UnrecognizedWriteFailure =>
                BuildUnrecognizedWriteFailureResult(request, exception),
            _ => throw new InvalidOperationException(
                $"Unsupported relational write exception classification '{classification.GetType().Name}'."
            ),
        };

        return true;
    }

    private bool IsIndeterminateOutcome(DbException exception) =>
        _writeExceptionClassifier.TryClassify(exception, out var classification)
        && classification is RelationalWriteExceptionClassification.IndeterminateOutcomeFailure;

    /// <summary>
    /// Reported as a server error rather than a write conflict so it never reaches the retry
    /// pipeline: the write may already have been applied, and replaying it would answer for the
    /// state the first attempt produced instead of the state the client asked about. The provider
    /// exception is logged because the client-facing message deliberately carries none of it.
    /// </summary>
    private RelationalWriteExecutorResult BuildIndeterminateOutcomeFailureResult(
        RelationalWriteOperationKind operationKind,
        DbException exception,
        QualifiedResourceName? resource
    )
    {
        _logger.LogError(
            exception,
            "Relational write for resource {Resource} failed with an indeterminate outcome; it was "
                + "not retried because the write may already have been applied.",
            resource is null ? "(unresolved)" : RelationalWriteSupport.FormatResource(resource.Value)
        );

        return RelationalWriteExecutorResults.BuildUnknownFailureResult(
            operationKind,
            BuildIndeterminateOutcomeWriteFailureMessage(resource)
        );
    }

    private static RelationalWriteExecutorResult BuildTransientWriteConflictResult(
        RelationalWriteOperationKind operationKind,
        WriteConflictCause cause
    ) =>
        operationKind switch
        {
            RelationalWriteOperationKind.Post => new RelationalWriteExecutorResult.Upsert(
                new UpsertResult.UpsertFailureWriteConflict(cause)
            ),
            RelationalWriteOperationKind.Put => new RelationalWriteExecutorResult.Update(
                new UpdateResult.UpdateFailureWriteConflict(cause)
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(operationKind), operationKind, null),
        };

    /// <summary>
    /// The client-facing message is deliberately generic, which would otherwise discard the only
    /// record of what the engine actually reported. Logging the provider exception here keeps the
    /// error number and text available for diagnosis without disclosing them.
    /// </summary>
    private RelationalWriteExecutorResult BuildUnrecognizedWriteFailureResult(
        RelationalWriteExecutorRequest request,
        DbException exception
    )
    {
        _logger.LogError(
            exception,
            "Relational write for resource {Resource} failed with an unrecognized database error.",
            RelationalWriteSupport.FormatResource(request.WritePlan.Model.Resource)
        );

        return RelationalWriteExecutorResults.BuildUnknownFailureResult(
            request.OperationKind,
            BuildUnrecognizedDatabaseWriteFailureMessage(request.WritePlan.Model.Resource)
        );
    }

    /// <summary>
    /// The ODS-compatible fallback for a unique violation the backend cannot attribute to the
    /// resource identity or a request reference, such as a collection-table unique key or a
    /// primary key. It is a client conflict, not a transient one, so it is never retried. The
    /// constraint name is logged because the client-facing body names no constraint; the provider
    /// exception is not, because its message carries the duplicate values the client sent.
    /// </summary>
    private RelationalWriteExecutorResult BuildNonUniqueValuesFailureResult(
        RelationalWriteExecutorRequest request,
        string? constraintName
    )
    {
        _logger.LogWarning(
            "Relational write for resource {Resource} failed with a unique-constraint violation on "
                + "{Constraint} that could not be attributed to a specific failure.",
            RelationalWriteSupport.FormatResource(request.WritePlan.Model.Resource),
            constraintName is null ? "(not parsed)" : LogSanitizer.SanitizeInternalValueForLog(constraintName)
        );

        return RelationalWriteExecutorResults.BuildNonUniqueValuesFailureResult(request.OperationKind);
    }

    private RelationalWriteExecutorResult BuildConstraintViolationFailureResult(
        RelationalWriteExecutorRequest request,
        RelationalWriteExceptionClassification.ConstraintViolation violation
    )
    {
        var resolution = _writeConstraintResolver.Resolve(
            new RelationalWriteConstraintResolutionRequest(
                request.WritePlan,
                request.ReferenceResolutionRequest,
                violation
            )
        );

        return resolution switch
        {
            RelationalWriteConstraintResolution.RootNaturalKeyUnique => BuildIdentityConflictFailureResult(
                request
            ),
            RelationalWriteConstraintResolution.RequestReference requestReference
                when TryBuildRequestReferenceFailureResult(
                    request.OperationKind,
                    request.ReferenceResolutionRequest,
                    requestReference,
                    out var referenceFailureResult
                ) => referenceFailureResult!,
            RelationalWriteConstraintResolution.Unresolved
                when violation is RelationalWriteExceptionClassification.UniqueConstraintViolation =>
                BuildNonUniqueValuesFailureResult(request, violation.ConstraintName),
            RelationalWriteConstraintResolution.RequestReference
            or RelationalWriteConstraintResolution.Unresolved =>
                RelationalWriteExecutorResults.BuildUnknownFailureResult(
                    request.OperationKind,
                    BuildUnexpectedConstraintFailureMessage(request.WritePlan.Model.Resource)
                ),
            _ => throw new InvalidOperationException(
                $"Unsupported relational write constraint resolution '{resolution.GetType().Name}'."
            ),
        };
    }

    private static RelationalWriteExecutorResult BuildIdentityConflictFailureResult(
        RelationalWriteExecutorRequest request
    )
    {
        var duplicateIdentityValues = BuildDuplicateIdentityValues(request);
        var resourceName = new ResourceName(request.WritePlan.Model.Resource.ResourceName);

        return request.OperationKind switch
        {
            RelationalWriteOperationKind.Post => new RelationalWriteExecutorResult.Upsert(
                new UpsertResult.UpsertFailureIdentityConflict(resourceName, duplicateIdentityValues)
            ),
            RelationalWriteOperationKind.Put => new RelationalWriteExecutorResult.Update(
                new UpdateResult.UpdateFailureIdentityConflict(resourceName, duplicateIdentityValues)
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(request), request.OperationKind, null),
        };
    }

    private static bool TryBuildRequestReferenceFailureResult(
        RelationalWriteOperationKind operationKind,
        ReferenceResolverRequest request,
        RelationalWriteConstraintResolution.RequestReference resolution,
        out RelationalWriteExecutorResult? result
    )
    {
        result = resolution.ReferenceKind switch
        {
            RelationalWriteReferenceKind.Document => TryBuildDocumentReferenceFailureResult(
                operationKind,
                request,
                resolution,
                out var documentReferenceResult
            )
                ? documentReferenceResult
                : null,
            RelationalWriteReferenceKind.Descriptor => TryBuildDescriptorReferenceFailureResult(
                operationKind,
                request,
                resolution,
                out var descriptorReferenceResult
            )
                ? descriptorReferenceResult
                : null,
            _ => throw new ArgumentOutOfRangeException(
                nameof(resolution),
                resolution.ReferenceKind,
                "Unsupported relational write reference kind."
            ),
        };

        return result is not null;
    }

    private static bool TryBuildDocumentReferenceFailureResult(
        RelationalWriteOperationKind operationKind,
        ReferenceResolverRequest request,
        RelationalWriteConstraintResolution.RequestReference resolution,
        out RelationalWriteExecutorResult? result
    )
    {
        var invalidDocumentReferences = request
            .DocumentReferences.Where(reference =>
                MatchesRequestReference(reference.Path, resolution.ReferencePath)
                && RelationalWriteSupport.ToQualifiedResourceName(reference.ResourceInfo)
                    == resolution.TargetResource
            )
            .Select(static reference =>
                DocumentReferenceFailure.From(reference, DocumentReferenceFailureReason.Missing)
            )
            .ToArray();

        result =
            invalidDocumentReferences.Length == 0
                ? null
                : operationKind switch
                {
                    RelationalWriteOperationKind.Post => new RelationalWriteExecutorResult.Upsert(
                        new UpsertResult.UpsertFailureReference(invalidDocumentReferences, [])
                    ),
                    RelationalWriteOperationKind.Put => new RelationalWriteExecutorResult.Update(
                        new UpdateResult.UpdateFailureReference(invalidDocumentReferences, [])
                    ),
                    _ => throw new ArgumentOutOfRangeException(nameof(operationKind), operationKind, null),
                };

        return result is not null;
    }

    private static bool TryBuildDescriptorReferenceFailureResult(
        RelationalWriteOperationKind operationKind,
        ReferenceResolverRequest request,
        RelationalWriteConstraintResolution.RequestReference resolution,
        out RelationalWriteExecutorResult? result
    )
    {
        var invalidDescriptorReferences = request
            .DescriptorReferences.Where(reference =>
                MatchesRequestReference(reference.Path, resolution.ReferencePath)
                && RelationalWriteSupport.ToQualifiedResourceName(reference.ResourceInfo)
                    == resolution.TargetResource
            )
            .Select(reference =>
                DescriptorReferenceFailure.From(reference, DescriptorReferenceFailureReason.Missing)
            )
            .ToArray();

        result =
            invalidDescriptorReferences.Length == 0
                ? null
                : operationKind switch
                {
                    RelationalWriteOperationKind.Post => new RelationalWriteExecutorResult.Upsert(
                        new UpsertResult.UpsertFailureReference([], invalidDescriptorReferences)
                    ),
                    RelationalWriteOperationKind.Put => new RelationalWriteExecutorResult.Update(
                        new UpdateResult.UpdateFailureReference([], invalidDescriptorReferences)
                    ),
                    _ => throw new ArgumentOutOfRangeException(nameof(operationKind), operationKind, null),
                };

        return result is not null;
    }

    private static KeyValuePair<string, string>[] BuildDuplicateIdentityValues(
        RelationalWriteExecutorRequest request
    )
    {
        var ownNaturalKeyProbe = RelationalWriteSupport.GetOwnNaturalKeyProbeOrThrow(
            request.MappingSet,
            request.WritePlan.Model.Resource
        );
        return ownNaturalKeyProbe
            .KeyColumns.Select(keyColumn =>
                TryResolveIdentityValue(
                    request.SelectedBody,
                    keyColumn.IdentityJsonPath,
                    out var identityValue
                )
                    ? new KeyValuePair<string, string>?(
                        new KeyValuePair<string, string>(
                            GetIdentityElementName(keyColumn.IdentityJsonPath),
                            identityValue
                        )
                    )
                    : null
            )
            .OfType<KeyValuePair<string, string>>()
            .ToArray();
    }

    private static bool TryResolveIdentityValue(
        JsonNode selectedBody,
        JsonPathExpression identityJsonPath,
        out string identityValue
    )
    {
        var segments = RelationalJsonPathSupport.GetRestrictedSegments(identityJsonPath);
        JsonNode? currentNode = selectedBody;

        foreach (var segment in segments)
        {
            if (segment is not JsonPathSegment.Property property)
            {
                identityValue = string.Empty;
                return false;
            }

            if (currentNode is not JsonObject jsonObject)
            {
                identityValue = string.Empty;
                return false;
            }

            if (!jsonObject.TryGetPropertyValue(property.Name, out currentNode) || currentNode is null)
            {
                identityValue = string.Empty;
                return false;
            }
        }

        if (currentNode is not JsonValue jsonValue)
        {
            identityValue = string.Empty;
            return false;
        }

        identityValue = jsonValue.TryGetValue<string>(out var stringValue)
            ? stringValue
            : currentNode.ToJsonString();

        return true;
    }

    /// <summary>
    /// Names an identity element by its full property path without the leading <c>$.</c>, so a top-level
    /// element keeps its bare name (<c>beginDate</c>) and a reference-backed element carries its reference
    /// (<c>programReference.educationOrganizationId</c>). Two references that end in the same property
    /// therefore stay distinguishable. A path that is not made only of property segments is reported as
    /// written rather than shortened.
    /// </summary>
    private static string GetIdentityElementName(JsonPathExpression identityJsonPath)
    {
        var segments = RelationalJsonPathSupport.GetRestrictedSegments(identityJsonPath);

        if (segments.Count == 0)
        {
            return identityJsonPath.Canonical;
        }

        var propertyNames = new string[segments.Count];

        for (var index = 0; index < segments.Count; index++)
        {
            if (segments[index] is not JsonPathSegment.Property property)
            {
                return identityJsonPath.Canonical;
            }

            propertyNames[index] = property.Name;
        }

        return string.Join('.', propertyNames);
    }

    private static bool MatchesRequestReference(JsonPath concretePath, JsonPathExpression referencePath)
    {
        return string.Equals(
            RelationalJsonPathSupport.ParseConcretePath(concretePath).WildcardPath,
            referencePath.Canonical,
            StringComparison.Ordinal
        );
    }

    private static string BuildUnexpectedConstraintFailureMessage(QualifiedResourceName resource) =>
        $"Relational write failed for resource '{RelationalWriteSupport.FormatResource(resource)}' because the database reported a non-user-facing constraint violation.";

    private static string BuildIndeterminateOutcomeWriteFailureMessage(QualifiedResourceName? resource) =>
        resource is null
            ? "Relational write failed because the database did not report whether it was applied."
            : $"Relational write failed for resource '{RelationalWriteSupport.FormatResource(resource.Value)}' because the database did not report whether it was applied.";

    private static string BuildUnrecognizedDatabaseWriteFailureMessage(QualifiedResourceName resource) =>
        $"Relational write failed for resource '{RelationalWriteSupport.FormatResource(resource)}' because the database reported an unrecognized final write failure.";
}
