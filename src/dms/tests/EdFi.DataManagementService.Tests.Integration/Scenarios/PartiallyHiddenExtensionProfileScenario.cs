// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using static EdFi.DataManagementService.Tests.Integration.Scenarios.ProfiledWriteSupport;

namespace EdFi.DataManagementService.Tests.Integration.Scenarios;

/// <summary>
/// Profiled updates that send an extension while the profile hides only part of it, against Data
/// Standard 5.2 with the Sample extension. The profiles in
/// <c>Fixtures/Profiles/AuthoritativeDs52Sample/</c> hide one scalar of the Contact's Sample extension,
/// one scalar or one collection of a Contact address's Sample extension, filter that extension's
/// terms, or hide the address extension's required onBusRoute. Every update runs as a PUT and as a
/// POST that updates, each on its own document, and the document read back without a profile must
/// equal one expected document.
/// </summary>
internal static class PartiallyHiddenExtensionProfileScenario
{
    private const string ContactsEndpoint = "/data/ed-fi/contacts";
    private const string StudentsEndpoint = "/data/ed-fi/students";
    private const string Contact = "Contact";
    private const string Student = "Student";

    private const string ExcludesLuckyNumber = "Contact-Extension-Excludes-LuckyNumber";
    private const string AddressExcludesComplex = "Contact-Address-Extension-Excludes-Complex";
    private const string AddressExcludesSchoolDistricts =
        "Contact-Address-Extension-Excludes-SchoolDistricts";
    private const string AddressExcludesOnBusRoute = "Contact-Address-Extension-Excludes-OnBusRoute";
    private const string AddressTermsFilter = "Contact-Address-Extension-Terms-Filter-Fall-Winter";
    private const string FavoriteBooksExcludesArtMedia = "Student-FavoriteBooks-Excludes-ArtMedia";

    private const string EdFiNamespace = "uri://ed-fi.org";
    private const string SampleNamespace = "uri://sample.ed-fi.org";
    private const string Physical = $"{EdFiNamespace}/AddressTypeDescriptor#Physical";
    private const string Mailing = $"{EdFiNamespace}/AddressTypeDescriptor#Mailing";
    private const string Texas = $"{EdFiNamespace}/StateAbbreviationDescriptor#TX";
    private const string Fall = $"{EdFiNamespace}/TermDescriptor#Fall";
    private const string Spring = $"{EdFiNamespace}/TermDescriptor#Spring";
    private const string Winter = $"{EdFiNamespace}/TermDescriptor#Winter";
    private const string Fiction = $"{SampleNamespace}/FavoriteBookCategoryDescriptor#Fiction";

    /// <summary>
    /// An update that sends the Contact's Sample extension without the luckyNumber the profile hides
    /// changes the visible members, collections included, and keeps the stored luckyNumber (profiles.md,
    /// separate-table scope VisiblePresent with a visible stored scope: hidden-member overlay).
    /// </summary>
    public static async Task It_updates_the_contact_extension_and_keeps_its_hidden_lucky_number(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach (HttpMethod method in UpdateMethods)
        {
            string id = $"X1A-{method.Method}";
            string location = await CreateAsync(
                harness,
                ContactsEndpoint,
                ContactWith(id, "Original", StoredContactExtension())
            );
            await AssertProfileHidesAsync(harness, location, Contact, ExcludesLuckyNumber, read =>
                read["_ext"]!["sample"]!.AsObject().ContainsKey("luckyNumber")
            );

            await UpdateExpectingSuccessAsync(
                harness,
                method,
                ContactsEndpoint,
                location,
                ContactWith(id, "Updated", ChangedContactExtension()),
                Writable(Contact, ExcludesLuckyNumber)
            );

            JsonObject expected = ChangedContactExtension();
            expected["luckyNumber"] = 7;
            await AssertStoredAsync(
                harness,
                location,
                ContactWith(id, "Updated", expected),
                $"{method}: the visible extension members change and the hidden luckyNumber is kept"
            );
        }
    }

    /// <summary>
    /// An update through the same profile that omits the Contact's Sample extension keeps its row for
    /// the hidden luckyNumber, clears the visible gpa and deletes the rows of the visible authors
    /// (profiles.md, separate-table scope VisibleAbsent with a visible stored scope that holds a hidden
    /// value). The stored extension holds none of the members the Sample schema lists as required at the
    /// root of the Contact extension, so the outcome does not depend on whether they are required.
    /// </summary>
    public static async Task It_keeps_only_the_hidden_lucky_number_when_an_update_omits_the_contact_extension(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach (HttpMethod method in UpdateMethods)
        {
            string id = $"X1B-{method.Method}";
            var stored = new JsonObject
            {
                ["authors"] = new JsonArray(new JsonObject { ["author"] = "Herbert" }),
                ["gpa"] = 3.5,
                ["luckyNumber"] = 7,
            };
            string location = await CreateAsync(
                harness,
                ContactsEndpoint,
                ContactWith(id, "Original", stored)
            );

            await UpdateExpectingSuccessAsync(
                harness,
                method,
                ContactsEndpoint,
                location,
                ContactWith(id, "Updated", extension: null),
                Writable(Contact, ExcludesLuckyNumber)
            );

            await AssertStoredAsync(
                harness,
                location,
                ContactWith(id, "Updated", new JsonObject { ["luckyNumber"] = 7 }),
                $"{method}: the hidden luckyNumber keeps the extension row and everything visible is cleared"
            );
        }
    }

    /// <summary>
    /// An update that sends a Contact address's Sample extension without the complex the profile hides
    /// changes onBusRoute, replaces the schoolDistricts and adds a term, and keeps the stored complex.
    /// </summary>
    public static async Task It_updates_the_address_extension_and_keeps_its_hidden_complex(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach (HttpMethod method in UpdateMethods)
        {
            string id = $"X2A-{method.Method}";
            string location = await CreateAsync(
                harness,
                ContactsEndpoint,
                ContactWith(
                    id,
                    "Original",
                    null,
                    Address(Physical, AddressExtension(true, "Maple Court", ["District One"], [Fall]))
                )
            );
            await AssertProfileHidesAsync(harness, location, Contact, AddressExcludesComplex, read =>
                read["addresses"]![0]!["_ext"]!["sample"]!.AsObject().ContainsKey("complex")
            );

            await UpdateExpectingSuccessAsync(
                harness,
                method,
                ContactsEndpoint,
                location,
                ContactWith(
                    id,
                    "Updated",
                    null,
                    Address(Physical, AddressExtension(false, null, ["District Two"], [Fall, Spring]))
                ),
                Writable(Contact, AddressExcludesComplex)
            );

            await AssertStoredAsync(
                harness,
                location,
                ContactWith(
                    id,
                    "Updated",
                    null,
                    Address(
                        Physical,
                        AddressExtension(false, "Maple Court", ["District Two"], [Fall, Spring])
                    )
                ),
                $"{method}: the visible address extension members change and the hidden complex is kept"
            );
        }
    }

    /// <summary>
    /// An update through the same profile that omits a matched address's Sample extension keeps its row
    /// for the hidden complex. The row keeps the required onBusRoute and the rows of the required
    /// schoolDistricts, and deletes the optional terms (profiles.md, separate-table scope VisibleAbsent:
    /// a required child collection keeps its stored rows).
    /// </summary>
    public static async Task It_keeps_the_required_address_extension_members_beside_its_hidden_complex_when_an_update_omits_the_extension(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach (HttpMethod method in UpdateMethods)
        {
            string id = $"X2B-{method.Method}";
            string location = await CreateAsync(
                harness,
                ContactsEndpoint,
                ContactWith(
                    id,
                    "Original",
                    null,
                    Address(Physical, AddressExtension(true, "Maple Court", ["District One"], [Fall]))
                )
            );

            await UpdateExpectingSuccessAsync(
                harness,
                method,
                ContactsEndpoint,
                location,
                ContactWith(id, "Updated", null, Address(Physical, extension: null)),
                Writable(Contact, AddressExcludesComplex)
            );

            await AssertStoredAsync(
                harness,
                location,
                ContactWith(
                    id,
                    "Updated",
                    null,
                    Address(Physical, AddressExtension(true, "Maple Court", ["District One"], []))
                ),
                $"{method}: the hidden complex keeps the extension with onBusRoute and schoolDistricts"
            );
        }
    }

    /// <summary>
    /// An update that sends a Contact address's Sample extension without the schoolDistricts collection
    /// the profile excludes, although the schema requires it, changes onBusRoute and complex and keeps
    /// the stored schoolDistricts (profiles.md, hidden collection rows are not deleted). The profile is
    /// write-only; AlignedExtensionUnderDescriptorKeyedItemProfileScenario shows that it hides them.
    /// </summary>
    public static async Task It_updates_an_address_extension_sent_without_its_hidden_required_school_districts(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach (HttpMethod method in UpdateMethods)
        {
            string id = $"X3-{method.Method}";
            string location = await CreateAsync(
                harness,
                ContactsEndpoint,
                ContactWith(
                    id,
                    "Original",
                    null,
                    Address(Physical, AddressExtension(true, "Maple Court", ["District One"], []))
                )
            );
            var sent = new JsonObject { ["onBusRoute"] = false, ["complex"] = "Oak Court" };
            await UpdateExpectingSuccessAsync(
                harness,
                method,
                ContactsEndpoint,
                location,
                ContactWith(id, "Updated", null, Address(Physical, sent)),
                Writable(Contact, AddressExcludesSchoolDistricts)
            );

            await AssertStoredAsync(
                harness,
                location,
                ContactWith(
                    id,
                    "Updated",
                    null,
                    Address(Physical, AddressExtension(false, "Oak Court", ["District One"], []))
                ),
                $"{method}: onBusRoute and complex change and the hidden schoolDistricts are kept"
            );
        }
    }

    /// <summary>
    /// Through a profile that filters a Contact address extension's terms to Fall and Winter, an update
    /// that resends Fall and adds Winter inserts Winter and keeps the stored Spring the filter hides
    /// (profiles.md, collection outcome table: a hidden stored row with no request match is preserved).
    /// Nothing visible is omitted, so this stays clear of DMS-1754.
    /// </summary>
    public static async Task It_keeps_a_term_the_filter_hides_while_an_update_adds_a_term_it_shows(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach (HttpMethod method in UpdateMethods)
        {
            string id = $"X4A-{method.Method}";
            string location = await CreateAsync(
                harness,
                ContactsEndpoint,
                ContactWith(
                    id,
                    "Original",
                    null,
                    Address(Physical, AddressExtension(true, null, ["District One"], [Fall, Spring]))
                )
            );
            JsonObject read = await GetThroughProfileAsync(
                harness,
                location,
                Readable(Contact, AddressTermsFilter)
            );
            read["addresses"]![0]!["_ext"]!["sample"]!["terms"]!
                .AsArray()
                .Select(term => term!["termDescriptor"]!.GetValue<string>())
                .Should()
                .Equal([Fall], $"the filter hides Spring: {read}");

            await UpdateExpectingSuccessAsync(
                harness,
                method,
                ContactsEndpoint,
                location,
                ContactWith(
                    id,
                    "Updated",
                    null,
                    Address(Physical, AddressExtension(true, null, ["District One"], [Fall, Winter]))
                ),
                Writable(Contact, AddressTermsFilter)
            );

            await AssertStoredAsync(
                harness,
                location,
                ContactWith(
                    id,
                    "Updated",
                    null,
                    Address(Physical, AddressExtension(true, null, ["District One"], [Fall, Spring, Winter]))
                ),
                $"{method}: Winter is added and the hidden Spring is kept",
                sortArrays: true
            );
        }
    }

    /// <summary>
    /// Through the same profile, an update that sends a term the filter excludes is refused as invalid
    /// data, not pruned, and changes nothing, including the firstName it also changes (profiles.md,
    /// legacy semantics: a submitted item that fails a writable value filter is invalid).
    /// </summary>
    public static async Task It_refuses_a_term_the_filter_excludes(ApiIntegrationHarness harness)
    {
        await SeedAsync(harness);

        foreach (HttpMethod method in UpdateMethods)
        {
            string id = $"X4B-{method.Method}";
            JsonObject original = ContactWith(
                id,
                "Original",
                null,
                Address(Physical, AddressExtension(true, null, ["District One"], [Fall]))
            );
            string location = await CreateAsync(harness, ContactsEndpoint, original);

            await UpdateExpectingProblemAsync(
                harness,
                method,
                ContactsEndpoint,
                location,
                ContactWith(
                    id,
                    "Updated",
                    null,
                    Address(Physical, AddressExtension(true, null, ["District One"], [Fall, Spring]))
                ),
                Writable(Contact, AddressTermsFilter),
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
    /// Through a profile that hides the address extension's required onBusRoute, an update may not add
    /// the extension to a stored address that has none, nor add an address that carries one, because a
    /// new extension scope needs every member its creation requires. Each refused update also changes
    /// firstName, and changes nothing (profiles.md, creatability decision table: new extension scope).
    /// </summary>
    public static async Task It_refuses_an_address_extension_an_update_adds_when_the_profile_hides_its_required_on_bus_route(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach (HttpMethod method in UpdateMethods)
        {
            string id = $"R4A-{method.Method}";
            JsonObject original = ContactWith(id, "Original", null, Address(Physical, extension: null));
            string location = await CreateAsync(harness, ContactsEndpoint, original);
            JsonObject withoutOnBusRoute = AddressExtension(null, "Maple Court", ["District One"], []);

            await UpdateExpectingProblemAsync(
                harness,
                method,
                ContactsEndpoint,
                location,
                ContactWith(id, "Updated", null, Address(Physical, withoutOnBusRoute)),
                Writable(Contact, AddressExcludesOnBusRoute),
                HttpStatusCode.BadRequest,
                DataPolicyEnforcedType
            );

            await UpdateExpectingProblemAsync(
                harness,
                method,
                ContactsEndpoint,
                location,
                ContactWith(
                    id,
                    "Updated",
                    null,
                    Address(Physical, extension: null),
                    Address(Mailing, withoutOnBusRoute.DeepClone().AsObject())
                ),
                Writable(Contact, AddressExcludesOnBusRoute),
                HttpStatusCode.BadRequest,
                DataPolicyEnforcedType
            );

            await AssertStoredAsync(
                harness,
                location,
                original,
                $"{method}: the refused updates change nothing"
            );
        }
    }

    /// <summary>
    /// Through the same profile, an update of a stored address extension that leaves out the hidden
    /// onBusRoute changes complex and keeps the stored onBusRoute (profiles.md, creatability: an
    /// existing visible extension scope updates normally).
    /// </summary>
    public static async Task It_keeps_the_hidden_required_on_bus_route_when_an_update_changes_the_address_extension(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach (HttpMethod method in UpdateMethods)
        {
            string id = $"R4B-{method.Method}";
            string location = await CreateAsync(
                harness,
                ContactsEndpoint,
                ContactWith(
                    id,
                    "Original",
                    null,
                    Address(Physical, AddressExtension(true, "Maple Court", ["District One"], []))
                )
            );
            await AssertProfileHidesAsync(harness, location, Contact, AddressExcludesOnBusRoute, read =>
                read["addresses"]![0]!["_ext"]!["sample"]!.AsObject().ContainsKey("onBusRoute")
            );

            await UpdateExpectingSuccessAsync(
                harness,
                method,
                ContactsEndpoint,
                location,
                ContactWith(
                    id,
                    "Updated",
                    null,
                    Address(Physical, AddressExtension(null, "Oak Court", ["District One"], []))
                ),
                Writable(Contact, AddressExcludesOnBusRoute)
            );

            await AssertStoredAsync(
                harness,
                location,
                ContactWith(
                    id,
                    "Updated",
                    null,
                    Address(Physical, AddressExtension(true, "Oak Court", ["District One"], []))
                ),
                $"{method}: complex changes and the hidden onBusRoute is kept"
            );
        }
    }

    /// <summary>
    /// An update that supplies the Student's Sample extension with an empty favoriteBooks removes the
    /// last book. Nothing else is stored in the extension, so its row keeps only its key and the
    /// document reads back without the extension. A later update that supplies the extension again
    /// reuses that row instead of inserting a second one (extensions.md, row presence rule; profiles.md,
    /// separate-table scope VisiblePresent over a key-only row).
    /// </summary>
    public static async Task It_reuses_the_key_only_student_extension_row_when_an_update_supplies_the_extension_again(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach (HttpMethod method in UpdateMethods)
        {
            string id = $"X5-{method.Method}";
            string location = await CreateAsync(
                harness,
                StudentsEndpoint,
                StudentWith(id, "Original", "First")
            );
            long documentId = await StudentDocumentIdAsync(harness, id);

            JsonObject emptied = StudentWith(id, "Updated", bookTitle: null);
            emptied["_ext"] = new JsonObject
            {
                ["sample"] = new JsonObject { ["favoriteBooks"] = new JsonArray() },
            };
            await UpdateExpectingSuccessAsync(
                harness,
                method,
                StudentsEndpoint,
                location,
                emptied,
                Writable(Student, FavoriteBooksExcludesArtMedia)
            );
            await AssertStoredAsync(
                harness,
                location,
                StudentWith(id, "Updated", bookTitle: null),
                $"{method}: the extension without books reads back as absent"
            );
            (await CountStudentExtensionRowsAsync(harness, documentId))
                .Should()
                .Be(1, $"{method}: the supplied extension keeps its row with only its key");

            await UpdateExpectingSuccessAsync(
                harness,
                method,
                StudentsEndpoint,
                location,
                StudentWith(id, "Again", "Second"),
                Writable(Student, FavoriteBooksExcludesArtMedia)
            );
            await AssertStoredAsync(
                harness,
                location,
                StudentWith(id, "Again", "Second"),
                $"{method}: the extension supplied again is stored"
            );
            (await CountStudentExtensionRowsAsync(harness, documentId))
                .Should()
                .Be(1, $"{method}: the key-only row is reused");
        }
    }

    /// <summary>
    /// The control for the tests above: an update without a profile that omits the luckyNumber of the
    /// Contact's Sample extension and the complex of its address extension clears both, so the tests that
    /// keep them through a profile do so because the profile hides them.
    /// </summary>
    public static async Task It_clears_the_members_the_profiles_hide_through_an_unprofiled_update_that_omits_them(
        ApiIntegrationHarness harness
    )
    {
        await SeedAsync(harness);

        foreach (HttpMethod method in UpdateMethods)
        {
            string id = $"CONTROL-{method.Method}";
            string location = await CreateAsync(
                harness,
                ContactsEndpoint,
                ContactWith(
                    id,
                    "Original",
                    StoredContactExtension(),
                    Address(Physical, AddressExtension(true, "Maple Court", ["District One"], []))
                )
            );

            JsonObject withoutHidden = StoredContactExtension();
            withoutHidden.Remove("luckyNumber");
            JsonObject update = ContactWith(
                id,
                "Updated",
                withoutHidden,
                Address(Physical, AddressExtension(true, null, ["District One"], []))
            );
            await UpdateExpectingSuccessAsync(
                harness,
                method,
                ContactsEndpoint,
                location,
                update,
                StandardJsonContentType
            );

            await AssertStoredAsync(
                harness,
                location,
                update,
                $"{method}: without a profile, the omitted luckyNumber and complex are cleared"
            );
        }
    }

    private static async Task AssertProfileHidesAsync(
        ApiIntegrationHarness harness,
        string location,
        string resource,
        string profile,
        Func<JsonObject, bool> showsHiddenMember
    )
    {
        JsonObject read = await GetThroughProfileAsync(harness, location, Readable(resource, profile));
        showsHiddenMember(read).Should().BeFalse($"the {profile} profile hides the member: {read}");
    }

    private static JsonObject ContactWith(
        string contactUniqueId,
        string firstName,
        JsonObject? extension,
        params JsonObject[] addresses
    )
    {
        var contact = new JsonObject
        {
            ["contactUniqueId"] = contactUniqueId,
            ["firstName"] = firstName,
            ["lastSurname"] = "Rivera",
        };
        if (addresses.Length > 0)
        {
            contact["addresses"] = new JsonArray([.. addresses]);
        }
        if (extension is not null)
        {
            contact["_ext"] = new JsonObject { ["sample"] = extension };
        }
        return contact;
    }

    private static JsonObject StoredContactExtension() =>
        new()
        {
            ["authors"] = new JsonArray(new JsonObject { ["author"] = "Herbert" }),
            ["favoriteBookTitles"] = new JsonArray(new JsonObject { ["favoriteBookTitle"] = "Dune" }),
            ["gpa"] = 3.5,
            ["isSportsFan"] = true,
            ["luckyNumber"] = 7,
            ["teacherConference"] = new JsonObject
            {
                ["dayOfWeek"] = "Monday",
                ["endTime"] = "16:00:00",
                ["startTime"] = "15:00:00",
            },
        };

    private static JsonObject ChangedContactExtension() =>
        new()
        {
            ["authors"] = new JsonArray(new JsonObject { ["author"] = "Le Guin" }),
            ["favoriteBookTitles"] = new JsonArray(
                new JsonObject { ["favoriteBookTitle"] = "Dune" },
                new JsonObject { ["favoriteBookTitle"] = "Emma" }
            ),
            ["gpa"] = 3.9,
            ["isSportsFan"] = false,
            ["teacherConference"] = new JsonObject
            {
                ["dayOfWeek"] = "Tuesday",
                ["endTime"] = "17:00:00",
                ["startTime"] = "16:00:00",
            },
        };

    private static JsonObject Address(string addressTypeDescriptor, JsonObject? extension)
    {
        var address = new JsonObject
        {
            ["addressTypeDescriptor"] = addressTypeDescriptor,
            ["city"] = "Austin",
            ["postalCode"] = "78701",
            ["stateAbbreviationDescriptor"] = Texas,
            ["streetNumberName"] = "1 Main Street",
        };
        if (extension is not null)
        {
            address["_ext"] = new JsonObject { ["sample"] = extension };
        }
        return address;
    }

    private static JsonObject AddressExtension(
        bool? onBusRoute,
        string? complex,
        string[] schoolDistricts,
        string[] terms
    )
    {
        var extension = new JsonObject();
        if (complex is not null)
        {
            extension["complex"] = complex;
        }
        if (onBusRoute is not null)
        {
            extension["onBusRoute"] = onBusRoute;
        }
        extension["schoolDistricts"] = new JsonArray([
            .. schoolDistricts.Select(district => (JsonNode)new JsonObject { ["schoolDistrict"] = district }),
        ]);
        if (terms.Length > 0)
        {
            extension["terms"] = new JsonArray([
                .. terms.Select(term => (JsonNode)new JsonObject { ["termDescriptor"] = term }),
            ]);
        }
        return extension;
    }

    private static JsonObject StudentWith(string studentUniqueId, string firstName, string? bookTitle)
    {
        var student = new JsonObject
        {
            ["studentUniqueId"] = studentUniqueId,
            ["birthDate"] = "2010-01-01",
            ["firstName"] = firstName,
            ["lastSurname"] = "Reader",
        };
        if (bookTitle is not null)
        {
            student["_ext"] = new JsonObject
            {
                ["sample"] = new JsonObject
                {
                    ["favoriteBooks"] = new JsonArray(
                        new JsonObject
                        {
                            ["bookTitle"] = bookTitle,
                            ["favoriteBookCategoryDescriptor"] = Fiction,
                        }
                    ),
                },
            };
        }
        return student;
    }

    private static bool IsPostgresql(ApiIntegrationHarness harness) =>
        harness.DbConnection.GetType().Name == "NpgsqlConnection";

    private static async Task<long> StudentDocumentIdAsync(
        ApiIntegrationHarness harness,
        string studentUniqueId
    )
    {
        await using DbCommand command = harness.DbConnection.CreateCommand();
        command.CommandText = IsPostgresql(harness)
            ? $"SELECT \"DocumentId\" FROM \"edfi\".\"Student\" WHERE \"StudentUniqueId\" = '{studentUniqueId}'"
            : $"SELECT [DocumentId] FROM [edfi].[Student] WHERE [StudentUniqueId] = '{studentUniqueId}'";
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<long> CountStudentExtensionRowsAsync(
        ApiIntegrationHarness harness,
        long documentId
    )
    {
        await using DbCommand command = harness.DbConnection.CreateCommand();
        command.CommandText = IsPostgresql(harness)
            ? $"SELECT COUNT(*) FROM \"sample\".\"StudentExtension\" WHERE \"DocumentId\" = {documentId}"
            : $"SELECT COUNT(*) FROM [sample].[StudentExtension] WHERE [DocumentId] = {documentId}";
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task SeedAsync(ApiIntegrationHarness harness)
    {
        (string Descriptor, string Code)[] edFiDescriptors =
        [
            ("AddressTypeDescriptor", "Physical"),
            ("AddressTypeDescriptor", "Mailing"),
            ("StateAbbreviationDescriptor", "TX"),
            ("TermDescriptor", "Fall"),
            ("TermDescriptor", "Spring"),
            ("TermDescriptor", "Winter"),
        ];
        foreach ((string descriptor, string code) in edFiDescriptors)
        {
            await EnsureDescriptorAsync(harness, "ed-fi", EdFiNamespace, descriptor, code);
        }
        await EnsureDescriptorAsync(
            harness,
            "sample",
            SampleNamespace,
            "FavoriteBookCategoryDescriptor",
            "Fiction"
        );
    }
}
