// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Ddl.Tests.Unit;

[TestFixture]
public class Given_MssqlCanonicalWriteObservationEmitter
{
    [Test]
    public void It_emits_rowcount_captures_and_only_a_bounded_informational_message()
    {
        var writer = new SqlWriter(SqlDialectFactory.Create(SqlDialect.Mssql));

        MssqlCanonicalWriteObservationEmitter.EmitDeclarations(writer);
        MssqlCanonicalWriteObservationEmitter.EmitStampCapture(writer);
        MssqlCanonicalWriteObservationEmitter.EmitHistoryCapture(writer);
        MssqlCanonicalWriteObservationEmitter.EmitMessage(writer, "EXISTS (SELECT 1 FROM @stamped)");

        string sql = writer.ToString();
        sql.Should().Contain("@dmsCanonicalStampRows bigint = 0");
        sql.Should().Contain("@dmsCanonicalHistoryRows bigint = 0");
        sql.Should().Contain("SET @dmsCanonicalStampRows += ROWCOUNT_BIG()");
        sql.Should().Contain("SET @dmsCanonicalHistoryRows += ROWCOUNT_BIG()");
        sql.Should().Contain("DMS1017|1|%s|%I64d|%I64d");
        sql.Should().Contain(", 10, 1,");
        sql.Should().NotContain("WITH NOWAIT");
        sql.Should().NotContain("WITH LOG");
        sql.Should().NotContain("SETERROR");
    }
}
