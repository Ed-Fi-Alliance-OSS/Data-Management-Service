// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Performance.Harness.Configuration;
using EdFi.DataManagementService.Performance.TrackedIndex.Measurement;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Smoke;

[TestFixture]
[Explicit("Loads and copies a live tracked-change fixture; run manually against a PostgreSQL of its own")]
[Category("Performance")]
public class Given_Postgresql_TrackedChangeIndexPairSmoke
{
    private static readonly PerfReadConfiguration _configuration = new(PerfProvider.Postgresql, null);

    [Test]
    public Task It_measures_two_databases_that_differ_only_in_the_candidate_indexes() =>
        PerfTrackedChangeIndexPairSmokeScenario.MeasureAsync(_configuration);

    [Test]
    public Task It_inserts_every_batch_into_a_new_copy_of_each_variant() =>
        PerfTrackedChangeIndexPairSmokeScenario.InsertAsync(_configuration);

    [Test]
    public Task It_records_the_setup_of_a_run() =>
        PerfTrackedChangeIndexPairSmokeScenario.RecordSetupAsync(_configuration);

    [Test]
    public Task It_refuses_a_copy_with_an_index_of_its_own_and_drops_both() =>
        PerfTrackedChangeIndexPairSmokeScenario.RefuseAsync(
            _configuration,
            """CREATE INDEX "Extra" ON "tracked_changes_edfi"."Contact" ("ChangeVersion");"""
        );

    [Test]
    public Task It_drops_both_when_a_copy_that_should_be_refused_is_not() =>
        PerfTrackedChangeIndexPairSmokeScenario.FailToRefuseAsync(_configuration);
}
