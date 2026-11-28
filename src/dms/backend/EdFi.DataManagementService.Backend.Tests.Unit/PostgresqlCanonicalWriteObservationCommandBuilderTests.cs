// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.Postgresql;
using EdFi.DataManagementService.Backend.Tests.Common;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

[TestFixture]
public class Given_PostgresqlCanonicalWriteObservationCommandBuilder
{
    [Test]
    public void It_resolves_the_exact_document_and_tracked_history_inventory_in_one_query()
    {
        var model = CandidateProbePlannerInputs.CreateDescriptorMappingSet(SqlDialect.Pgsql).Model;

        var command = PostgresqlCanonicalWriteObservationCommandBuilder.Build(model);

        command.CommandText.Should().Contain("pg_stat_xact_all_tables");
        command.CommandText.Should().Contain("'dms'");
        command.CommandText.Should().Contain("'Document'");
        foreach (var trackedTable in model.TrackedChangeTablesInNameOrder)
        {
            command
                .Parameters.Should()
                .Contain(parameter =>
                    Equals(parameter.Value, trackedTable.Table.Schema.Value)
                    || Equals(parameter.Value, trackedTable.Table.Name)
                );
        }
        command.CommandText.Should().NotContain("LIKE");
        command.CommandText.Should().Contain("current_setting('track_counts'");
    }
}
