// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using EdFi.DataManagementService.Backend;
using EdFi.DataManagementService.Core.External.Backend;
using Microsoft.Data.SqlClient;

namespace EdFi.DataManagementService.Backend.Mssql;

internal sealed partial class MssqlRelationalWriteExceptionClassifier : IRelationalWriteExceptionClassifier
{
    private const int UniqueConstraintViolationNumber = 2627;
    private const int UniqueIndexViolationNumber = 2601;
    private const int ForeignKeyConstraintViolationNumber = 547;
    private const int DeadlockVictimNumber = 1205;
    private const int LockRequestTimeoutNumber = 1222;
    private const int SnapshotIsolationUpdateConflictNumber = 3960;
    private const int SerializableValidationFailureNumber = 41325;
    private const int RepeatableReadValidationFailureNumber = 41305;
    private const int UpdateConflictNumber = 41302;
    private const int DependencyFailureNumber = 41301;

    // SqlClient reports a client-side command timeout as -2. Under write contention it is a symptom
    // of the same lock waits that produce deadlock victims, but it must not be retried with them:
    // every other code below is raised by the server, which proves the transaction did not commit,
    // while this one expires on the client and leaves the outcome unknown. A timeout on the commit
    // can mean the server committed and only failed to acknowledge it, so a replay would answer for
    // state the first attempt already produced - a re-run DELETE reads as 404, a re-run conditional
    // write as 412. It is classified so it stays out of the unrecognized bucket, and reported as a
    // server error the client may safely reissue on its own terms.
    private const int CommandTimeoutNumber = -2;

    public bool TryClassify(
        DbException exception,
        [NotNullWhen(true)] out RelationalWriteExceptionClassification? classification
    )
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (exception is not SqlException sqlException)
        {
            classification = null;
            return false;
        }

        classification = sqlException.Number switch
        {
            UniqueConstraintViolationNumber => BuildConstraintClassification(
                sqlException.Message,
                UniqueConstraintNameRegex(),
                static constraintName => new RelationalWriteExceptionClassification.UniqueConstraintViolation(
                    constraintName
                )
            ),
            UniqueIndexViolationNumber => BuildConstraintClassification(
                sqlException.Message,
                UniqueIndexNameRegex(),
                static constraintName => new RelationalWriteExceptionClassification.UniqueConstraintViolation(
                    constraintName
                )
            ),
            ForeignKeyConstraintViolationNumber => BuildConstraintClassification(
                sqlException.Message,
                ForeignKeyConstraintNameRegex(),
                static constraintName => new RelationalWriteExceptionClassification.ForeignKeyConstraintViolation(
                    constraintName
                )
            ),
            CommandTimeoutNumber => RelationalWriteExceptionClassification
                .IndeterminateOutcomeFailure
                .Instance,
            DeadlockVictimNumber
            or LockRequestTimeoutNumber
            or SnapshotIsolationUpdateConflictNumber
            or SerializableValidationFailureNumber
            or RepeatableReadValidationFailureNumber
            or UpdateConflictNumber
            or DependencyFailureNumber => null,
            _ => RelationalWriteExceptionClassification.UnrecognizedWriteFailure.Instance,
        };

        return classification is not null;
    }

    public bool IsForeignKeyViolation(DbException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        // SQL Server error 547 covers FOREIGN KEY (INSERT/UPDATE), REFERENCE (DELETE),
        // and CHECK constraint violations. Exclude the CHECK phrasing explicitly so 547s
        // fall through as FK violations even on localized servers where the English
        // "FOREIGN KEY" / "REFERENCE" tokens are absent.
        return exception is SqlException sqlException
            && sqlException.Number == ForeignKeyConstraintViolationNumber
            && !CheckConstraintKindRegex().IsMatch(sqlException.Message);
    }

    public bool IsUniqueConstraintViolation(DbException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        // SQL Server surfaces unique-constraint violations as 2627 (UNIQUE KEY) and unique-index
        // violations as 2601; rely on the numeric codes so localized or reworded server messages
        // still produce a 409 write-conflict.
        return exception is SqlException sqlException
            && sqlException.Number is UniqueConstraintViolationNumber or UniqueIndexViolationNumber;
    }

    public bool IsTransientFailure(DbException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return exception is SqlException sqlException
            && sqlException.Number
                is DeadlockVictimNumber
                    or LockRequestTimeoutNumber
                    or SnapshotIsolationUpdateConflictNumber
                    or SerializableValidationFailureNumber
                    or RepeatableReadValidationFailureNumber
                    or UpdateConflictNumber
                    or DependencyFailureNumber;
    }

    public WriteConflictCause GetTransientFailureCause(DbException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return exception is SqlException sqlException
            ? sqlException.Number switch
            {
                DeadlockVictimNumber => WriteConflictCause.Deadlock,
                LockRequestTimeoutNumber => WriteConflictCause.LockTimeout,
                SnapshotIsolationUpdateConflictNumber
                or SerializableValidationFailureNumber
                or RepeatableReadValidationFailureNumber
                or UpdateConflictNumber
                or DependencyFailureNumber => WriteConflictCause.SerializationFailure,
                _ => WriteConflictCause.Unspecified,
            }
            : WriteConflictCause.Unspecified;
    }

    private static RelationalWriteExceptionClassification BuildConstraintClassification(
        string message,
        Regex constraintNamePattern,
        Func<string, RelationalWriteExceptionClassification.ConstraintViolation> createClassification
    )
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(constraintNamePattern);
        ArgumentNullException.ThrowIfNull(createClassification);

        Match match = constraintNamePattern.Match(message);
        string? constraintName = match.Success ? match.Groups["constraintName"].Value : null;

        return string.IsNullOrWhiteSpace(constraintName)
            ? RelationalWriteExceptionClassification.UnrecognizedWriteFailure.Instance
            : createClassification(constraintName);
    }

    [GeneratedRegex(
        """\bconstraint\s+["'](?<constraintName>[^"']+)["']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex UniqueConstraintNameRegex();

    [GeneratedRegex(
        """\bunique\s+index\s+["'](?<constraintName>[^"']+)["']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex UniqueIndexNameRegex();

    // SQL Server error 547 phrasing differs by statement: INSERT/UPDATE produce
    // "FOREIGN KEY constraint \"...\"", while DELETE produces "REFERENCE constraint \"...\"".
    [GeneratedRegex(
        """\b(?:foreign\s+key|reference)\s+constraint\s+["'](?<constraintName>[^"']+)["']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex ForeignKeyConstraintNameRegex();

    [GeneratedRegex("""\bcheck\s+constraint\b""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CheckConstraintKindRegex();
}
