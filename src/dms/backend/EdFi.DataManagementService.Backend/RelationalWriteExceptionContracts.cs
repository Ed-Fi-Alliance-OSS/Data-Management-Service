// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Core.External.Backend;

namespace EdFi.DataManagementService.Backend;

public interface IRelationalWriteExceptionClassifier
{
    bool TryClassify(
        DbException exception,
        [NotNullWhen(true)] out RelationalWriteExceptionClassification? classification
    );

    /// <summary>
    /// Reports whether the exception represents a foreign-key violation, independent of whether
    /// the constraint name can be extracted. Callers that need a 409 response for FK conflicts
    /// should prefer this over <see cref="TryClassify"/>, which returns
    /// <see cref="RelationalWriteExceptionClassification.UnrecognizedWriteFailure"/> when the
    /// constraint name is missing (e.g., localized SQL Server error messages).
    /// </summary>
    bool IsForeignKeyViolation(DbException exception);

    /// <summary>
    /// Reports whether the exception represents a unique-constraint violation, independent of
    /// whether the constraint name can be extracted. Callers that need a 409 write-conflict
    /// response for duplicates (e.g., descriptor POST) should prefer this over
    /// <see cref="TryClassify"/>, which returns
    /// <see cref="RelationalWriteExceptionClassification.UnrecognizedWriteFailure"/> when the
    /// constraint name is missing (e.g., localized SQL Server error messages).
    /// </summary>
    bool IsUniqueConstraintViolation(DbException exception);

    /// <summary>
    /// Reports whether the exception represents a transient, retry-eligible database failure
    /// (deadlock victim, serialization failure, lock-request timeout). Every such failure must be
    /// one the server raised, because that is what proves the transaction did not commit and makes
    /// replaying the whole operation safe. A failure raised on the client side leaves the outcome
    /// unknown and must be excluded, whether or not the provider also classifies it: a provider that
    /// recognizes such a failure should report
    /// <see cref="RelationalWriteExceptionClassification.IndeterminateOutcomeFailure"/>, and one
    /// that does not leaves it unrecognized. Both are reported as server errors and neither is
    /// retried, so the distinction is one of diagnosis, not of safety.
    /// </summary>
    bool IsTransientFailure(DbException exception);

    /// <summary>
    /// Reports the bounded diagnostic class of a failure for which
    /// <see cref="IsTransientFailure"/> is true. The label never affects retry eligibility.
    /// </summary>
    WriteConflictCause GetTransientFailureCause(DbException exception) => WriteConflictCause.Unspecified;
}

public abstract record RelationalWriteExceptionClassification
{
    public abstract record ConstraintViolation : RelationalWriteExceptionClassification
    {
        protected ConstraintViolation(string constraintName)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(constraintName);
            ConstraintName = constraintName;
        }

        public string ConstraintName { get; }
    }

    public sealed record UniqueConstraintViolation : ConstraintViolation
    {
        public UniqueConstraintViolation(string constraintName)
            : base(constraintName) { }
    }

    public sealed record ForeignKeyConstraintViolation : ConstraintViolation
    {
        public ForeignKeyConstraintViolation(string constraintName)
            : base(constraintName) { }
    }

    public sealed record UnrecognizedWriteFailure : RelationalWriteExceptionClassification
    {
        private UnrecognizedWriteFailure() { }

        public static UnrecognizedWriteFailure Instance { get; } = new();
    }

    /// <summary>
    /// A failure the provider raised on the client side, leaving what the server did unknown: the
    /// statement or commit may have been applied in full. The operation cannot be replayed, because
    /// a replay of an applied write answers for the state the first attempt already produced - a
    /// deleted row reads as 404, a bumped version as 412. It is reported as a server error instead.
    /// </summary>
    public sealed record IndeterminateOutcomeFailure : RelationalWriteExceptionClassification
    {
        private IndeterminateOutcomeFailure() { }

        public static IndeterminateOutcomeFailure Instance { get; } = new();
    }
}

internal enum RelationalWriteReferenceKind
{
    Document,
    Descriptor,
}

internal sealed record RelationalWriteConstraintResolutionRequest
{
    public RelationalWriteConstraintResolutionRequest(
        ResourceWritePlan writePlan,
        ReferenceResolverRequest referenceResolutionRequest,
        RelationalWriteExceptionClassification.ConstraintViolation violation
    )
    {
        WritePlan = writePlan ?? throw new ArgumentNullException(nameof(writePlan));
        ReferenceResolutionRequest = referenceResolutionRequest
            ?? throw new ArgumentNullException(nameof(referenceResolutionRequest));
        Violation = violation ?? throw new ArgumentNullException(nameof(violation));

        if (ReferenceResolutionRequest.RequestResource != WritePlan.Model.Resource)
        {
            throw new ArgumentException(
                $"{nameof(referenceResolutionRequest)} must target resource "
                    + $"'{RelationalWriteSupport.FormatResource(WritePlan.Model.Resource)}'.",
                nameof(referenceResolutionRequest)
            );
        }
    }

    public ResourceWritePlan WritePlan { get; }

    public ReferenceResolverRequest ReferenceResolutionRequest { get; }

    public RelationalWriteExceptionClassification.ConstraintViolation Violation { get; }
}

internal interface IRelationalWriteConstraintResolver
{
    RelationalWriteConstraintResolution Resolve(RelationalWriteConstraintResolutionRequest request);
}

internal abstract record RelationalWriteConstraintResolution
{
    public abstract record ConstraintMatch : RelationalWriteConstraintResolution
    {
        protected ConstraintMatch(string constraintName)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(constraintName);
            ConstraintName = constraintName;
        }

        public string ConstraintName { get; }
    }

    public sealed record RootNaturalKeyUnique : ConstraintMatch
    {
        public RootNaturalKeyUnique(string constraintName)
            : base(constraintName) { }
    }

    public sealed record RequestReference : ConstraintMatch
    {
        public RequestReference(
            string constraintName,
            RelationalWriteReferenceKind referenceKind,
            JsonPathExpression referencePath,
            QualifiedResourceName targetResource
        )
            : base(constraintName)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(referencePath.Canonical);
            ReferenceKind = referenceKind;
            ReferencePath = referencePath;
            TargetResource = targetResource;
        }

        public RelationalWriteReferenceKind ReferenceKind { get; }

        public JsonPathExpression ReferencePath { get; }

        public QualifiedResourceName TargetResource { get; }
    }

    public sealed record Unresolved : ConstraintMatch
    {
        public Unresolved(string constraintName)
            : base(constraintName) { }
    }
}
