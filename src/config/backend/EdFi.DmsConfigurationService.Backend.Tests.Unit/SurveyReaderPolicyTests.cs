// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DmsConfigurationService.Claims;
using FluentAssertions;
using static EdFi.DmsConfigurationService.Backend.Tests.Unit.Helpers.PublisherReaderSurveyPolicy;

namespace EdFi.DmsConfigurationService.Backend.Tests.Unit;

[TestFixture]
public class Given_SurveyReaderPolicy
{
    [TestCase("Read", false, true)]
    [TestCase("read", true, true)]
    [TestCase("read", false, false)]
    [TestCase("Create", true, false)]
    public void It_checks_resolved_strategies_and_matches_actions_as_DMS_does(
        string readAction,
        bool explicitOverride,
        bool expected
    )
    {
        JsonObject assignment = Assignment(Reader, readAction, "ReadChanges");
        if (explicitOverride)
        {
            assignment["actions"]![0]!["authorizationStrategyOverrides"] = new JsonArray(
                new JsonObject { ["name"] = "NamespaceBased" }
            );
        }
        JsonArray hierarchy = new(
            new JsonObject
            {
                ["name"] = Leaves("6.1")[0],
                ["defaultAuthorization"] = new JsonObject
                {
                    ["actions"] = new JsonArray(
                        DefaultFor("Read", "NamespaceBased")["actions"]![0]!.DeepClone(),
                        DefaultFor("ReadChanges", "NamespaceBased")["actions"]![0]!.DeepClone()
                    ),
                },
                ["claimSets"] = new JsonArray(assignment),
            }
        );

        SurveyReaderPolicy.HasRequiredAccess(hierarchy).Should().Be(expected);
    }
}
