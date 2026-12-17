// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;

namespace EdFi.DataManagementService.Tests.Integration.Scenarios;

/// <summary>
/// Profiled updates that omit a visible collection item keyed by a document reference and a
/// descriptor while the profile hides a sibling item by that descriptor. Runs against the
/// <c>profile-collection-reference-and-descriptor-keyed</c> fixture, whose Holder items are keyed by
/// a Target reference and a kindDescriptor and each carry a nested subItems collection, through the
/// profiles in <c>Fixtures/Profiles/ProfileCollectionReferenceAndDescriptorKeyed/</c>:
/// <c>holder-items-filter-kind.xml</c> shows only items of kinds A and B, and
/// <c>holder-items-excludes-itemextra.xml</c> leaves out items of kind X and each item's itemExtra.
/// The stored holder has items A, B and X, each referencing its own target and holding two subItems.
/// Each update sends only B, changed, so A and its subItems are deleted, B is stored as sent and X
/// keeps its stored values and subItems.
/// </summary>
internal static class ReferenceAndDescriptorKeyedItemProfileScenario
{
    private const string HoldersEndpoint = "/data/ed-fi/holders";
    private const string TargetsEndpoint = "/data/ed-fi/targets";
    private const string KindDescriptorNamespace = "uri://ed-fi.org/KindDescriptor";

    private static readonly string _filterWritable = ProfiledWriteSupport.Writable(
        "Holder",
        "Holder-Items-Filter-Kind"
    );

    private static readonly string _excludesItemExtraWritable = ProfiledWriteSupport.Writable(
        "Holder",
        "Holder-Items-Excludes-ItemExtra"
    );

    private static readonly string[] _kinds = ["A", "B", "X"];

    public static async Task It_deletes_an_omitted_item_and_its_sub_items_beside_an_item_an_include_only_filter_hides(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach (HttpMethod method in ProfiledWriteSupport.UpdateMethods)
        {
            string holderCode = $"FILTER-{method.Method}";
            string location = await CreateHolderAsync(harness, holderCode);

            await ProfiledWriteSupport.UpdateExpectingSuccessAsync(
                harness,
                method,
                HoldersEndpoint,
                location,
                Holder(holderCode, ChangedItemB()),
                _filterWritable
            );

            await ProfiledWriteSupport.AssertStoredAsync(
                harness,
                location,
                Holder(holderCode, ChangedItemB(), StoredItem("X")),
                $"{method}: omitting item A deletes it with its subItems, item B is stored as sent, and the "
                    + "hidden item X keeps its values and subItems"
            );
        }
    }

    public static async Task It_deletes_an_omitted_item_and_its_sub_items_beside_an_item_an_exclude_only_filter_hides(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach (HttpMethod method in ProfiledWriteSupport.UpdateMethods)
        {
            string holderCode = $"EXCLUDE-{method.Method}";
            string location = await CreateHolderAsync(harness, holderCode);

            JsonObject sentItemB = ChangedItemB();
            sentItemB.Remove("itemExtra");

            await ProfiledWriteSupport.UpdateExpectingSuccessAsync(
                harness,
                method,
                HoldersEndpoint,
                location,
                Holder(holderCode, sentItemB),
                _excludesItemExtraWritable
            );

            JsonObject storedItemB = ChangedItemB();
            storedItemB["itemExtra"] = "B extra";

            await ProfiledWriteSupport.AssertStoredAsync(
                harness,
                location,
                Holder(holderCode, storedItemB, StoredItem("X")),
                $"{method}: omitting item A deletes it with its subItems, item B is stored as sent with "
                    + "its hidden itemExtra, and the hidden item X keeps its values and subItems"
            );
        }
    }

    private static async Task SeedAsync(ApiIntegrationHarness harness)
    {
        foreach (string kind in _kinds)
        {
            await ProfiledWriteSupport.EnsureDescriptorAsync(
                harness,
                "ed-fi",
                "uri://ed-fi.org",
                "KindDescriptor",
                kind
            );
            await ProfiledWriteSupport.EnsureAsync(
                harness,
                TargetsEndpoint,
                new JsonObject { ["targetCode"] = TargetCode(kind) }
            );
        }
    }

    private static async Task<string> CreateHolderAsync(ApiIntegrationHarness harness, string holderCode)
    {
        JsonObject holder = Holder(holderCode, [.. _kinds.Select(StoredItem)]);
        string location = await ProfiledWriteSupport.CreateAsync(harness, HoldersEndpoint, holder);
        await ProfiledWriteSupport.AssertStoredAsync(
            harness,
            location,
            holder,
            "the seeded holder stores items A, B and X with their subItems"
        );
        return location;
    }

    private static JsonObject Holder(string holderCode, params JsonObject[] items) =>
        new() { ["holderCode"] = holderCode, ["items"] = new JsonArray([.. items]) };

    private static JsonObject StoredItem(string kind) =>
        Item(kind, $"{kind} note", $"{kind} extra", $"{kind}1 note", $"{kind}2 note");

    private static JsonObject ChangedItemB() =>
        Item("B", "B note changed", "B extra changed", "B1 note changed", "B2 note changed");

    private static JsonObject Item(
        string kind,
        string itemNote,
        string itemExtra,
        string firstSubNote,
        string secondSubNote
    ) =>
        new()
        {
            ["targetReference"] = new JsonObject { ["targetCode"] = TargetCode(kind) },
            ["kindDescriptor"] = $"{KindDescriptorNamespace}#{kind}",
            ["itemNote"] = itemNote,
            ["itemExtra"] = itemExtra,
            ["subItems"] = new JsonArray(
                new JsonObject { ["subCode"] = $"{kind}1", ["subNote"] = firstSubNote },
                new JsonObject { ["subCode"] = $"{kind}2", ["subNote"] = secondSubNote }
            ),
        };

    private static string TargetCode(string kind) => $"TARGET-{kind}";
}
