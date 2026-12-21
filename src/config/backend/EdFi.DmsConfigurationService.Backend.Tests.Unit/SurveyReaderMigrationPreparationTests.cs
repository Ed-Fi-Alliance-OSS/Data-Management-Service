// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data;
using EdFi.DmsConfigurationService.Backend.Deploy;
using FakeItEasy;
using FluentAssertions;

namespace EdFi.DmsConfigurationService.Backend.Tests.Unit;

[TestFixture]
public class Given_SurveyReaderMigrationPreparation_failure
{
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void It_preserves_the_primary_error_when_rollback_succeeds_or_fails(
        bool failsWhileReading,
        bool rollbackFails
    )
    {
        IDbCommand command = A.Fake<IDbCommand>();
        A.CallTo(() => command.Parameters).Returns(A.Fake<IDataParameterCollection>());
        A.CallTo(() => command.CreateParameter()).ReturnsLazily(() => A.Fake<IDbDataParameter>());
        InvalidOperationException primary = new("preparation failure");
        if (failsWhileReading)
        {
            A.CallTo(() => command.ExecuteScalar()).Throws(primary);
        }
        else
        {
            A.CallTo(() => command.ExecuteScalar()).Returns("[]");
        }
        int executions = 0;
        A.CallTo(() => command.ExecuteNonQuery())
            .ReturnsLazily(() =>
            {
                executions++;
                if (!failsWhileReading && executions == 1)
                {
                    throw primary;
                }
                if (rollbackFails)
                {
                    throw new InvalidOperationException("rollback failure");
                }
                return 0;
            });

        Action prepare = () => SurveyReaderMigrationPreparation.Prepare(() => command, "read", "classify");

        prepare.Should().Throw<InvalidOperationException>().Which.Should().BeSameAs(primary);
        A.CallToSet(() => command.CommandText).To("ROLLBACK;").MustHaveHappenedOnceExactly();
        executions.Should().Be(failsWhileReading ? 1 : 2);
    }
}

[TestFixture]
public class Given_SurveyReaderMigrationPreparation_catalog_names
{
    [Test]
    public void It_passes_DMS_identity_ambiguity_to_SQL_after_reading_the_locked_catalog()
    {
        IDbCommand command = A.Fake<IDbCommand>();
        IDataParameterCollection parameters = A.Fake<IDataParameterCollection>();
        List<IDbDataParameter> captured = [];
        A.CallTo(() => command.Parameters).Returns(parameters);
        A.CallTo(() => command.CreateParameter()).ReturnsLazily(() => A.Fake<IDbDataParameter>());
        A.CallTo(() => parameters.Add(A<object>._))
            .Invokes(call => captured.Add((IDbDataParameter)call.Arguments[0]!));
        A.CallTo(() => command.ExecuteScalar())
            .Returns(
                """
                {"hierarchy":"[]","claimSets":[
                    {"name":"EdFiAPIPublisherReader"},
                    {"name":"EdFiAPI\u00adPublisherReader"}]}
                """
            );

        SurveyReaderMigrationPreparation.Prepare(() => command, "locked catalog read", "classify");

        captured.Single(p => p.ParameterName == "readerIdentityCount").Value.Should().Be(2);
        A.CallTo(() => command.ExecuteScalar())
            .MustHaveHappenedOnceExactly()
            .Then(A.CallTo(() => command.ExecuteNonQuery()).MustHaveHappenedOnceExactly());
    }
}
