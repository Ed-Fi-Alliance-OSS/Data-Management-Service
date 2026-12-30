// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Backend.Plans;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Plans.Tests.Unit;

[TestFixture]
[Parallelizable]
public class Given_MssqlPagePlanning
{
    [TestCase(0L)]
    [TestCase(500L)]
    [TestCase(16_383L)]
    public void It_plans_the_first_pages_for_offset_zero(long offset) =>
        MssqlPagePlanning.PlanOffsetFor(offset).Should().Be(0);

    [TestCase(16_384L, 16_384L)]
    [TestCase(32_767L, 16_384L)]
    [TestCase(240_000L, 131_072L)]
    public void It_plans_a_deep_page_for_the_power_of_two_below_its_offset(long offset, long planned) =>
        MssqlPagePlanning.PlanOffsetFor(offset).Should().Be(planned);
}
