// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Performance.Harness.Configuration;

namespace EdFi.DataManagementService.Performance.TrackedIndex.Smoke;

[TestFixture(160)]
[TestFixture(170)]
[Explicit("Loads and verifies a live tracked-change fixture; run manually against a local database")]
[Category("Performance")]
public class Given_Mssql_TrackedChangeIndexSmoke(int compatibilityLevel)
{
    [Test]
    public Task It_returns_the_expected_results_before_and_after_the_candidate_indexes() =>
        PerfTrackedChangeIndexSmokeScenario.RunAsync(PerfProvider.Mssql, compatibilityLevel);
}
