// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using static EdFi.DataManagementService.Tests.Integration.Scenarios.ProfiledWriteSupport;

namespace EdFi.DataManagementService.Tests.Integration.Scenarios;

/// <summary>
/// Profiled updates of a ProfileRootOnlyMergeItem whose primarySchoolTypeDescriptor and
/// secondarySchoolTypeDescriptor an equality constraint unifies into one canonical column, through
/// <c>Fixtures/Profiles/ProfileRootOnlyMerge/profilerootonlymergeitem-excludes-secondaryschooltype.xml</c>,
/// which hides the secondary member. Core validates the equality constraint on the request, which
/// cannot carry the hidden member, so only the merge can compare the visible value with the stored
/// hidden one. Every update runs as a PUT and as a POST that updates, each on its own item.
/// </summary>
internal static class KeyUnifiedHiddenMemberProfileScenario
{
    private const string Resource = "ProfileRootOnlyMergeItem";
    private const string Endpoint = "/data/ed-fi/profileRootOnlyMergeItems";
    private const string Profile = "ProfileRootOnlyMergeItem-Excludes-SecondarySchoolType";
    private const string Regular = "uri://ed-fi.org/SchoolTypeDescriptor#Regular";
    private const string Alternative = "uri://ed-fi.org/SchoolTypeDescriptor#Alternative";

    /// <summary>
    /// An update whose visible primary school type differs from the stored hidden secondary one would
    /// leave the two unified members disagreeing, so it fails closed as invalid data and changes nothing,
    /// including the displayName it also changes (profiles.md, compiled binding accounting: disagreement
    /// fails closed; key-unification.md: disagreement is a data validation error).
    /// </summary>
    public static async Task It_refuses_an_update_whose_visible_school_type_disagrees_with_the_hidden_one(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach ((HttpMethod method, int itemId) in Items(5101))
        {
            JsonObject original = Item(itemId, "Original", primary: Regular, secondary: Regular);
            string location = await CreateAsync(harness, Endpoint, original);

            await UpdateExpectingProblemAsync(
                harness,
                method,
                Endpoint,
                location,
                Item(itemId, "Updated", primary: Alternative, secondary: null),
                Writable(Resource, Profile),
                HttpStatusCode.BadRequest,
                DataValidationFailedType
            );

            await AssertStoredAsync(
                harness,
                location,
                original,
                $"{method}: the refused update changes nothing"
            );
        }
    }

    /// <summary>
    /// An update whose visible primary school type equals the stored hidden secondary one is accepted and
    /// keeps both (profiles.md, compiled binding accounting: a canonical column written by a visible
    /// member).
    /// </summary>
    public static async Task It_accepts_an_update_whose_visible_school_type_agrees_with_the_hidden_one(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach ((HttpMethod method, int itemId) in Items(5111))
        {
            string location = await CreateAsync(
                harness,
                Endpoint,
                Item(itemId, "Original", Regular, Regular)
            );
            JsonObject read = await GetThroughProfileAsync(harness, location, Readable(Resource, Profile));
            read.ContainsKey("secondarySchoolTypeDescriptor")
                .Should()
                .BeFalse($"the profile hides it: {read}");

            await UpdateExpectingSuccessAsync(
                harness,
                method,
                Endpoint,
                location,
                Item(itemId, "Updated", primary: Regular, secondary: null),
                Writable(Resource, Profile)
            );

            await AssertStoredAsync(
                harness,
                location,
                Item(itemId, "Updated", Regular, Regular),
                $"{method}: displayName changes and both school types are kept"
            );
        }
    }

    /// <summary>
    /// An update that omits the visible primary school type clears its presence and keeps the hidden
    /// secondary one with its stored value (profiles.md, compiled binding accounting: a canonical column
    /// a hidden member feeds is preserved, and a visible member's presence flag is cleared).
    /// </summary>
    public static async Task It_keeps_the_hidden_school_type_when_an_update_omits_the_visible_one(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach ((HttpMethod method, int itemId) in Items(5121))
        {
            string location = await CreateAsync(
                harness,
                Endpoint,
                Item(itemId, "Original", Regular, Regular)
            );

            await UpdateExpectingSuccessAsync(
                harness,
                method,
                Endpoint,
                location,
                Item(itemId, "Updated", primary: null, secondary: null),
                Writable(Resource, Profile)
            );

            await AssertStoredAsync(
                harness,
                location,
                Item(itemId, "Updated", primary: null, secondary: Regular),
                $"{method}: the primary school type is removed and the hidden secondary one is kept"
            );
        }
    }

    /// <summary>
    /// When the stored item has no hidden secondary school type, an update may change the visible primary
    /// one, and the secondary stays absent (profiles.md, compiled binding accounting: an absent hidden
    /// member takes no part in the agreement check).
    /// </summary>
    public static async Task It_changes_the_visible_school_type_when_the_hidden_one_is_absent(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach ((HttpMethod method, int itemId) in Items(5131))
        {
            string location = await CreateAsync(
                harness,
                Endpoint,
                Item(itemId, "Original", Regular, secondary: null)
            );

            await UpdateExpectingSuccessAsync(
                harness,
                method,
                Endpoint,
                location,
                Item(itemId, "Updated", primary: Alternative, secondary: null),
                Writable(Resource, Profile)
            );

            await AssertStoredAsync(
                harness,
                location,
                Item(itemId, "Updated", primary: Alternative, secondary: null),
                $"{method}: the primary school type changes and the secondary stays absent"
            );
        }
    }

    /// <summary>
    /// The control for the tests above: an update without a profile that sends the primary school type and
    /// omits the secondary one removes the secondary, so the tests that keep it through a profile do so
    /// because the profile hides it.
    /// </summary>
    public static async Task It_removes_the_secondary_school_type_through_an_unprofiled_update_that_omits_it(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach ((HttpMethod method, int itemId) in Items(5141))
        {
            string location = await CreateAsync(
                harness,
                Endpoint,
                Item(itemId, "Original", Regular, Regular)
            );

            await UpdateExpectingSuccessAsync(
                harness,
                method,
                Endpoint,
                location,
                Item(itemId, "Updated", primary: Regular, secondary: null),
                StandardJsonContentType
            );

            await AssertStoredAsync(
                harness,
                location,
                Item(itemId, "Updated", primary: Regular, secondary: null),
                $"{method}: without a profile, the omitted secondary school type is removed"
            );
        }
    }

    private static IEnumerable<(HttpMethod Method, int ItemId)> Items(int firstItemId) =>
        UpdateMethods.Select((method, index) => (method, firstItemId + index));

    private static JsonObject Item(int itemId, string displayName, string? primary, string? secondary)
    {
        var item = new JsonObject { ["profileRootOnlyMergeItemId"] = itemId, ["displayName"] = displayName };
        if (primary is not null)
        {
            item["primarySchoolTypeDescriptor"] = primary;
        }
        if (secondary is not null)
        {
            item["secondarySchoolTypeDescriptor"] = secondary;
        }
        return item;
    }

    private static async Task SeedAsync(ApiIntegrationHarness harness)
    {
        await EnsureDescriptorAsync(harness, "ed-fi", "uri://ed-fi.org", "SchoolTypeDescriptor", "Regular");
        await EnsureDescriptorAsync(
            harness,
            "ed-fi",
            "uri://ed-fi.org",
            "SchoolTypeDescriptor",
            "Alternative"
        );
    }
}
