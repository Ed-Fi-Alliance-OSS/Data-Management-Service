// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;

namespace EdFi.DataManagementService.Tests.Integration.Scenarios;

/// <summary>
/// Profiled updates of a Contact whose address carries a stored Sample extension row. Address
/// items are keyed by descriptors, so the backend matches them by descriptor id while Core
/// addresses the extension by descriptor URI. Runs against Data Standard 5.2 with the Sample
/// extension through two profiles in <c>Fixtures/Profiles/AuthoritativeDs52Sample/</c>:
/// <c>contact-excludes-middlename.xml</c> leaves addresses and their extension fully visible, and
/// <c>contact-address-extension-excludes-schooldistricts.xml</c> excludes each address extension's
/// schoolDistricts.
/// </summary>
internal static class AlignedExtensionUnderDescriptorKeyedItemProfileScenario
{
    private const string StandardJsonContentType = "application/json";
    private const string ContactsEndpoint = "/data/ed-fi/contacts";

    private const string ExcludesMiddleNameWritable =
        "application/vnd.ed-fi.contact.contact-excludes-middlename.writable+json";

    private const string ExcludesSchoolDistrictsWritable =
        "application/vnd.ed-fi.contact.contact-address-extension-excludes-schooldistricts.writable+json";

    private const string PhysicalAddressType = "uri://ed-fi.org/AddressTypeDescriptor#Physical";
    private const string MailingAddressType = "uri://ed-fi.org/AddressTypeDescriptor#Mailing";
    private const string TexasStateAbbreviation = "uri://ed-fi.org/StateAbbreviationDescriptor#TX";

    private static readonly HttpMethod[] _updateMethods = [HttpMethod.Put, HttpMethod.Post];

    public static async Task It_updates_a_contact_whose_address_has_a_stored_extension(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);

        foreach (HttpMethod method in _updateMethods)
        {
            string contactUniqueId = $"RESEND-{method.Method}";
            string location = await CreateAsync(
                harness,
                Contact(contactUniqueId, "Original", Address(PhysicalAddressType, AddressExtension()))
            );

            JsonObject stored = await UpdateAndReadBackAsync(
                harness,
                method,
                location,
                Contact(contactUniqueId, "Updated", Address(PhysicalAddressType, AddressExtension())),
                ExcludesMiddleNameWritable
            );

            JsonObject address = SingleAddress(stored, method);
            AssertStoredExtension(address, method, expectedComplex: "Maple Court");
        }
    }

    public static async Task It_deletes_the_visible_address_extension_that_an_update_omits(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);

        foreach (HttpMethod method in _updateMethods)
        {
            string contactUniqueId = $"OMIT-VISIBLE-{method.Method}";
            string location = await CreateAsync(
                harness,
                Contact(contactUniqueId, "Original", Address(PhysicalAddressType, AddressExtension()))
            );

            JsonObject stored = await UpdateAndReadBackAsync(
                harness,
                method,
                location,
                Contact(contactUniqueId, "Updated", Address(PhysicalAddressType, extension: null)),
                ExcludesMiddleNameWritable
            );

            JsonObject address = SingleAddress(stored, method);
            address["city"]!.GetValue<string>().Should().Be("Austin", $"{method}: {stored}");
            address
                .ContainsKey("_ext")
                .Should()
                .BeFalse(
                    $"{method}: the profile shows every member of the omitted extension, so nothing "
                        + $"hidden keeps it: {stored}"
                );
        }
    }

    public static async Task It_keeps_the_hidden_school_districts_and_required_on_bus_route_when_an_update_omits_the_extension(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);

        foreach (HttpMethod method in _updateMethods)
        {
            string contactUniqueId = $"OMIT-HIDDEN-{method.Method}";
            string location = await CreateAsync(
                harness,
                Contact(contactUniqueId, "Original", Address(PhysicalAddressType, AddressExtension()))
            );

            JsonObject stored = await UpdateAndReadBackAsync(
                harness,
                method,
                location,
                Contact(contactUniqueId, "Updated", Address(PhysicalAddressType, extension: null)),
                ExcludesSchoolDistrictsWritable
            );

            JsonObject address = SingleAddress(stored, method);
            AssertStoredExtension(address, method, expectedComplex: null);
        }
    }

    public static async Task It_adds_a_second_address_with_an_extension_through_the_profile(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);

        foreach (HttpMethod method in _updateMethods)
        {
            string contactUniqueId = $"ADD-{method.Method}";
            string location = await CreateAsync(
                harness,
                Contact(contactUniqueId, "Original", Address(PhysicalAddressType, AddressExtension()))
            );

            JsonObject update = Contact(
                contactUniqueId,
                "Updated",
                Address(PhysicalAddressType, AddressExtension())
            );
            update["addresses"]!.AsArray().Add(Address(MailingAddressType, AddressExtension()));

            JsonObject stored = await UpdateAndReadBackAsync(
                harness,
                method,
                location,
                update,
                ExcludesMiddleNameWritable
            );

            JsonArray addresses = stored["addresses"]!.AsArray();
            addresses.Should().HaveCount(2, $"{method}: {stored}");
            foreach (JsonNode? address in addresses)
            {
                AssertStoredExtension(address!.AsObject(), method, expectedComplex: "Maple Court");
            }
        }
    }

    public static async Task It_deletes_an_omitted_address_and_its_extension_beside_a_kept_address(
        ApiIntegrationHarness harness
    )
    {
        await SeedDescriptorsAsync(harness);

        foreach (HttpMethod method in _updateMethods)
        {
            // The two stored addresses differ only by addressTypeDescriptor, and the update sends
            // only the Physical one, so the Mailing descriptor is resolved from the stored rows.
            string contactUniqueId = $"OMIT-SIBLING-{method.Method}";
            JsonObject seed = Contact(
                contactUniqueId,
                "Original",
                Address(PhysicalAddressType, AddressExtension())
            );
            seed["addresses"]!.AsArray().Add(Address(MailingAddressType, AddressExtension()));
            string location = await CreateAsync(harness, seed);

            JsonObject stored = await UpdateAndReadBackAsync(
                harness,
                method,
                location,
                Contact(contactUniqueId, "Updated", Address(PhysicalAddressType, AddressExtension())),
                ExcludesMiddleNameWritable
            );

            JsonObject address = SingleAddress(stored, method);
            AssertStoredExtension(address, method, expectedComplex: "Maple Court");
        }
    }

    private static void AssertStoredExtension(JsonObject address, HttpMethod method, string? expectedComplex)
    {
        JsonObject sample =
            address["_ext"]?["sample"]?.AsObject()
            ?? throw new InvalidOperationException(
                $"{method}: the address has no Sample extension: {address}"
            );

        sample["onBusRoute"]!.GetValue<bool>().Should().BeTrue($"{method}: {address}");

        if (expectedComplex is null)
        {
            sample
                .ContainsKey("complex")
                .Should()
                .BeFalse($"{method}: the visible complex is cleared: {address}");
        }
        else
        {
            sample["complex"]!.GetValue<string>().Should().Be(expectedComplex, $"{method}: {address}");
        }

        JsonArray schoolDistricts = sample["schoolDistricts"]!.AsArray();
        schoolDistricts.Should().HaveCount(1, $"{method}: {address}");
        schoolDistricts[0]!["schoolDistrict"]!.GetValue<string>().Should().Be("District One");
    }

    private static JsonObject SingleAddress(JsonObject stored, HttpMethod method)
    {
        JsonArray addresses = stored["addresses"]!.AsArray();
        addresses.Should().HaveCount(1, $"{method}: {stored}");
        JsonObject address = addresses[0]!.AsObject();
        address["addressTypeDescriptor"]!.GetValue<string>().Should().Be(PhysicalAddressType);
        return address;
    }

    private static async Task<JsonObject> UpdateAndReadBackAsync(
        ApiIntegrationHarness harness,
        HttpMethod method,
        string location,
        JsonObject update,
        string writableContentType
    )
    {
        string path = ContactsEndpoint;
        HttpStatusCode expectedStatus = HttpStatusCode.OK;
        if (method == HttpMethod.Put)
        {
            update["id"] = location.Split('/')[^1];
            path = location;
            expectedStatus = HttpStatusCode.NoContent;
        }

        using (
            HttpResponseMessage response = await SendAsync(harness, method, path, update, writableContentType)
        )
        {
            response
                .StatusCode.Should()
                .Be(expectedStatus, $"{method}: {await response.Content.ReadAsStringAsync()}");
        }

        JsonObject stored = await GetAsync(harness, location);
        stored["firstName"]!.GetValue<string>().Should().Be("Updated", $"{method}: {stored}");
        return stored;
    }

    private static JsonObject Contact(string contactUniqueId, string firstName, JsonObject address) =>
        new()
        {
            ["contactUniqueId"] = contactUniqueId,
            ["firstName"] = firstName,
            ["lastSurname"] = "Rivera",
            ["addresses"] = new JsonArray(address),
        };

    private static JsonObject Address(string addressTypeDescriptor, JsonObject? extension)
    {
        var address = new JsonObject
        {
            ["addressTypeDescriptor"] = addressTypeDescriptor,
            ["city"] = "Austin",
            ["postalCode"] = "78701",
            ["stateAbbreviationDescriptor"] = TexasStateAbbreviation,
            ["streetNumberName"] = "1 Main Street",
        };
        if (extension is not null)
        {
            address["_ext"] = new JsonObject { ["sample"] = extension };
        }
        return address;
    }

    private static JsonObject AddressExtension() =>
        new()
        {
            ["onBusRoute"] = true,
            ["complex"] = "Maple Court",
            ["schoolDistricts"] = new JsonArray(new JsonObject { ["schoolDistrict"] = "District One" }),
        };

    private static async Task SeedDescriptorsAsync(ApiIntegrationHarness harness)
    {
        (string Type, string Code)[] descriptors =
        [
            ("AddressTypeDescriptor", "Physical"),
            ("AddressTypeDescriptor", "Mailing"),
            ("StateAbbreviationDescriptor", "TX"),
        ];

        foreach ((string type, string code) in descriptors)
        {
            using HttpResponseMessage response = await SendAsync(
                harness,
                HttpMethod.Post,
                $"/data/ed-fi/{char.ToLowerInvariant(type[0])}{type[1..]}s",
                new JsonObject
                {
                    ["namespace"] = $"uri://ed-fi.org/{type}",
                    ["codeValue"] = code,
                    ["shortDescription"] = code,
                },
                StandardJsonContentType
            );
            response
                .StatusCode.Should()
                .BeOneOf(
                    [HttpStatusCode.Created, HttpStatusCode.OK],
                    await response.Content.ReadAsStringAsync()
                );
        }
    }

    private static async Task<string> CreateAsync(ApiIntegrationHarness harness, JsonObject payload)
    {
        using HttpResponseMessage response = await SendAsync(
            harness,
            HttpMethod.Post,
            ContactsEndpoint,
            payload,
            StandardJsonContentType
        );
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return response.Headers.Location!.IsAbsoluteUri
            ? response.Headers.Location!.AbsolutePath
            : response.Headers.Location!.OriginalString;
    }

    private static async Task<HttpResponseMessage> SendAsync(
        ApiIntegrationHarness harness,
        HttpMethod method,
        string path,
        JsonObject payload,
        string contentType
    )
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, contentType),
        };
        return await harness.HttpClient.SendAsync(request);
    }

    private static async Task<JsonObject> GetAsync(ApiIntegrationHarness harness, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Accept.Clear();
        request.Headers.TryAddWithoutValidation("Accept", StandardJsonContentType);
        using HttpResponseMessage response = await harness.HttpClient.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonNode.Parse(body)!.AsObject();
    }
}
