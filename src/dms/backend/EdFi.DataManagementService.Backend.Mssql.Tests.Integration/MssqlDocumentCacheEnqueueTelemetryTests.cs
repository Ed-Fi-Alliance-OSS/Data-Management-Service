// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Reflection;
using System.Runtime.CompilerServices;
using EdFi.DataManagementService.Backend.Mssql;
using EdFi.DataManagementService.Core.External.Backend;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Mssql.Tests.Integration;

[TestFixture]
[Parallelizable]
[Category("MssqlIntegration")]
[Category("DocumentCacheEnqueueTelemetry")]
[Category(MssqlCiShards.Shard4)]
public class Given_Mssql_DocumentCacheEnqueueTelemetry
{
    private readonly MssqlDocumentCacheProviderCommandTimeoutClassifier _providerCommandTimeoutClassifier =
        new();

    [Test]
    public void It_classifies_projection_work_foreign_key_failures_as_work_persistence_failures()
    {
        SqlException exception = CreateSqlException(
            547,
            "The INSERT statement conflicted with the FOREIGN KEY constraint \"FK_DocumentProjectionWork_Document\". The conflict occurred in table \"dms.DocumentProjectionWork\"."
        );

        bool classified = DocumentCacheEnqueueFailureClassifier.TryClassify(
            exception,
            _providerCommandTimeoutClassifier,
            out DocumentCacheEnqueueFailureCategory category
        );

        classified.Should().BeTrue();
        category.Should().Be(DocumentCacheEnqueueFailureCategory.WorkPersistenceFailed);
        DocumentCacheEnqueueFailureClassifier
            .MessageFor(category)
            .Should()
            .NotContain("547")
            .And.NotContain("DocumentProjectionWork")
            .And.NotContain("FK_DocumentProjectionWork_Document");
    }

    [Test]
    public void It_classifies_enqueue_trigger_provider_failures_as_enqueue_trigger_unavailable()
    {
        SqlException exception = CreateSqlException(
            229,
            "The EXECUTE permission was denied on the object 'TR_Document_EnqueueProjectionWork', database 'edfi', schema 'dms'."
        );

        bool classified = DocumentCacheEnqueueFailureClassifier.TryClassify(
            exception,
            _providerCommandTimeoutClassifier,
            out DocumentCacheEnqueueFailureCategory category
        );

        classified.Should().BeTrue();
        category.Should().Be(DocumentCacheEnqueueFailureCategory.EnqueueTriggerUnavailable);
        DocumentCacheEnqueueFailureClassifier
            .MessageFor(category)
            .Should()
            .NotContain("229")
            .And.NotContain("TR_Document_EnqueueProjectionWork")
            .And.NotContain("edfi")
            .And.NotContain("permission was denied");
    }

    [TestCase(1205, WriteConflictCause.Deadlock)]
    [TestCase(1222, WriteConflictCause.LockTimeout)]
    [TestCase(3960, WriteConflictCause.SerializationFailure)]
    [TestCase(41301, WriteConflictCause.SerializationFailure)]
    [TestCase(41302, WriteConflictCause.SerializationFailure)]
    [TestCase(41305, WriteConflictCause.SerializationFailure)]
    [TestCase(41325, WriteConflictCause.SerializationFailure)]
    [TestCase(547, WriteConflictCause.Unspecified)]
    public void It_maps_provider_failures_to_a_bounded_write_conflict_cause(
        int errorNumber,
        WriteConflictCause expectedCause
    )
    {
        SqlException exception = CreateSqlException(errorNumber, "provider failure.");

        new MssqlRelationalWriteExceptionClassifier()
            .GetTransientFailureCause(exception)
            .Should()
            .Be(expectedCause);
    }

    [TestCase(1205)]
    [TestCase(1222)]
    [TestCase(3960)]
    public void It_does_not_classify_transient_provider_failures_without_enqueue_artifacts(int errorNumber)
    {
        SqlException exception = CreateSqlException(
            errorNumber,
            "canonical resource write transient failure."
        );

        bool classified = DocumentCacheEnqueueFailureClassifier.TryClassify(
            exception,
            _providerCommandTimeoutClassifier,
            out DocumentCacheEnqueueFailureCategory category
        );

        classified.Should().BeFalse();
        category.Should().Be(default(DocumentCacheEnqueueFailureCategory));
    }

    [TestCase(1205)]
    [TestCase(1222)]
    [TestCase(3960)]
    public void It_classifies_transient_projection_work_failures_as_work_persistence_failures(int errorNumber)
    {
        SqlException exception = CreateSqlException(
            errorNumber,
            "Transient provider failure while inserting into dms.DocumentProjectionWork."
        );

        bool classified = DocumentCacheEnqueueFailureClassifier.TryClassify(
            exception,
            _providerCommandTimeoutClassifier,
            out DocumentCacheEnqueueFailureCategory category
        );

        classified.Should().BeTrue();
        category.Should().Be(DocumentCacheEnqueueFailureCategory.WorkPersistenceFailed);
    }

    [Test]
    public void It_classifies_provider_command_timeouts_without_enqueue_artifacts()
    {
        SqlException exception = CreateSqlException(
            -2,
            "Execution Timeout Expired while applying the canonical write."
        );

        bool classified = DocumentCacheEnqueueFailureClassifier.TryClassify(
            exception,
            _providerCommandTimeoutClassifier,
            out DocumentCacheEnqueueFailureCategory category
        );

        classified.Should().BeTrue();
        category.Should().Be(DocumentCacheEnqueueFailureCategory.ProviderTimeout);
    }

    [Test]
    public void It_classifies_provider_unavailable_failures_without_enqueue_artifacts()
    {
        SqlException exception = CreateSqlException(
            53,
            "A network-related or instance-specific error occurred while establishing a connection to SQL Server."
        );

        bool classified = DocumentCacheEnqueueFailureClassifier.TryClassify(
            exception,
            _providerCommandTimeoutClassifier,
            out DocumentCacheEnqueueFailureCategory category
        );

        classified.Should().BeTrue();
        category.Should().Be(DocumentCacheEnqueueFailureCategory.ProviderUnavailable);
    }

    private static SqlException CreateSqlException(int number, string message)
    {
        var sqlError = (SqlError)RuntimeHelpers.GetUninitializedObject(typeof(SqlError));
        typeof(SqlError)
            .GetField("_number", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(sqlError, number);
        typeof(SqlError)
            .GetField("_message", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(sqlError, message);

        var errorList = new List<object> { sqlError };
        var errorCollection = (SqlErrorCollection)
            RuntimeHelpers.GetUninitializedObject(typeof(SqlErrorCollection));
        typeof(SqlErrorCollection)
            .GetField("_errors", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(errorCollection, errorList);

        var sqlException = (SqlException)RuntimeHelpers.GetUninitializedObject(typeof(SqlException));
        typeof(Exception)
            .GetField("_message", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(sqlException, message);
        typeof(SqlException)
            .GetField("_errors", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(sqlException, errorCollection);

        return sqlException;
    }
}
