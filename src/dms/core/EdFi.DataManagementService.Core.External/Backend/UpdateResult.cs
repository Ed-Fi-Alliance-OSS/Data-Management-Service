// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.
using EdFi.DataManagementService.Core.External.Model;

namespace EdFi.DataManagementService.Core.External.Backend;

/// <summary>
/// Identifies why a PUT/update operation intentionally failed closed with a temporary not-implemented
/// response.
/// </summary>
public enum UpdateFailureNotImplementedReason
{
    StrategyNotEnabled,
}

/// <summary>
/// An update result from a document repository
/// </summary>
public record UpdateResult
{
    /// <summary>
    /// A successful update request
    /// </summary>
    /// <param name="ExistingDocumentUuid">The DocumentUuid of the existing document</param>
    /// <param name="ETag">The required response ETag to emit for the committed representation.</param>
    public record UpdateSuccess(DocumentUuid ExistingDocumentUuid, string ETag) : UpdateResult()
    {
        private string _etag = RequireEtag(ETag);

        public string ETag
        {
            get => _etag;
            init => _etag = RequireEtag(value);
        }

        private static string RequireEtag(string etag)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(etag);
            return etag;
        }
    }

    /// <summary>
    /// A failure because the document does not exist
    /// </summary>
    public record UpdateFailureNotExists() : UpdateResult();

    /// <summary>
    /// A failure because the request's If-Match ETag precondition was not satisfied
    /// </summary>
    /// <param name="Reason">Machine-readable reason for the precondition failure</param>
    public record UpdateFailureETagMisMatch(
        ETagPreconditionFailureReason Reason = ETagPreconditionFailureReason.Concurrency
    ) : UpdateResult();

    /// <summary>
    /// A failure because referenced documents and/or descriptors in the updated document are invalid
    /// </summary>
    /// <param name="InvalidDocumentReferences">
    /// The invalid document references keyed by concrete path instance
    /// </param>
    /// <param name="InvalidDescriptorReferences">
    /// The invalid descriptor references keyed by concrete path instance
    /// </param>
    public record UpdateFailureReference(
        DocumentReferenceFailure[] InvalidDocumentReferences,
        DescriptorReferenceFailure[] InvalidDescriptorReferences
    ) : UpdateResult()
    {
        public bool HasDocumentReferenceFailures => InvalidDocumentReferences.Length != 0;

        public bool HasDescriptorReferenceFailures => InvalidDescriptorReferences.Length != 0;
    }

    /// <summary>
    /// A failure because there is a different document with the same identity
    /// </summary>
    /// <param name="ResourceName">The name of the resource that failed to update</param>
    /// <param name="DuplicateIdentityValues">The identity names and values on the attempted update</param>
    public record UpdateFailureIdentityConflict(
        ResourceName ResourceName,
        IEnumerable<KeyValuePair<string, string>> DuplicateIdentityValues
    ) : UpdateResult();

    /// <summary>
    /// A transient failure due to a retryable transaction write conflict, for example a serialization issue
    /// </summary>
    /// <param name="Cause">Diagnostic class of the underlying database failure, when known</param>
    public record UpdateFailureWriteConflict(WriteConflictCause Cause = WriteConflictCause.Unspecified)
        : UpdateResult();

    /// <summary>
    /// A non-retryable failure because the database rejected the write with a unique-constraint
    /// violation that the backend could not attribute to a more specific failure
    /// </summary>
    public record UpdateFailureNonUniqueValues() : UpdateResult();

    /// <summary>
    /// A failure because the identity of this type of resource cannot be changed via update
    /// </summary>
    /// <param name="FailureMessage">A message providing failure information</param>
    public record UpdateFailureImmutableIdentity(string FailureMessage) : UpdateResult();

    /// <summary>
    /// A failure because the client is not authorized to update the document
    /// </summary>
    public record UpdateFailureNotAuthorized(string[] ErrorMessages, string[]? Hints = null) : UpdateResult();

    /// <summary>
    /// A failure because stored or proposed relationship authorization denied the update.
    /// </summary>
    public record UpdateFailureRelationshipNotAuthorized(RelationshipAuthorizationFailure RelationshipFailure)
        : UpdateResult();

    /// <summary>
    /// A failure because stored or proposed namespace authorization denied the PUT/update. Carries the
    /// namespace failure metadata so Core can build the §2.9-§2.12 ProblemDetails response.
    /// </summary>
    public record UpdateFailureNamespaceNotAuthorized(NamespaceAuthorizationFailure NamespaceFailure)
        : UpdateResult();

    /// <summary>
    /// A failure because stored or proposed custom view-based authorization denied the PUT/update. Carries
    /// the custom-view failure metadata so Core can build the §2.4/§2.7/§2.8 ProblemDetails response.
    /// </summary>
    public record UpdateFailureCustomViewNotAuthorized(CustomViewAuthorizationFailure CustomViewFailure)
        : UpdateResult();

    /// <summary>
    /// A failure because stored ownership-based authorization denied the PUT/update. Carries the ownership
    /// failure metadata so Core can build the §2.13/§2.14 ProblemDetails response.
    /// </summary>
    public record UpdateFailureOwnershipNotAuthorized(OwnershipAuthorizationFailure OwnershipFailure)
        : UpdateResult();

    /// <summary>
    /// A failure because the requested PUT/update operation is intentionally not implemented.
    /// </summary>
    /// <param name="FailureMessage">A message providing failure information</param>
    /// <param name="Reason">Machine-readable reason for the temporary fail-closed outcome</param>
    public record UpdateFailureNotImplemented(
        string FailureMessage,
        UpdateFailureNotImplementedReason Reason = UpdateFailureNotImplementedReason.StrategyNotEnabled
    ) : UpdateResult();

    /// <summary>
    /// A failure because security configuration metadata for the PUT/update operation is invalid.
    /// </summary>
    /// <param name="Errors">Actionable diagnostics describing the invalid metadata</param>
    public record UpdateFailureSecurityConfiguration(
        string[] Errors,
        SecurityConfigurationFailureDiagnostic[]? Diagnostics = null
    ) : UpdateResult();

    /// <summary>
    /// A failure because the request body violated a write-path validation guard rail
    /// </summary>
    /// <param name="ValidationFailures">Concrete validation failures keyed by JSON path</param>
    public record UpdateFailureValidation(WriteValidationFailure[] ValidationFailures) : UpdateResult();

    /// <summary>
    /// A failure because a writable profile's data policy rejected the request
    /// </summary>
    /// <param name="ProfileName">The profile enforcing the rejection</param>
    public record UpdateFailureProfileDataPolicy(string ProfileName) : UpdateResult();

    /// <summary>
    /// A failure of unknown category
    /// </summary>
    /// <param name="FailureMessage">A message providing failure information</param>
    public record UnknownFailure(string FailureMessage) : UpdateResult();

    private UpdateResult() { }
}
