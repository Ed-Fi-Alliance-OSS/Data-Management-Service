// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Npgsql;

namespace EdFi.DataManagementService.Tests.Integration.Scenarios;

/// <summary>
/// Public HTTP coverage of the transaction-scoped stamp marker (DMS-1723): how many
/// <c>ContentVersion</c> values one API write allocates, which version its key-change row carries, and
/// when a transaction's version becomes visible to a Change Query client.
///
/// Every case counts allocations by reading <c>dms.ChangeVersionSequence</c> before and after one
/// request. Nothing else writes to the leased database while a case runs.
///
/// Bound to <c>FixtureKey.AuthoritativeDs52</c>: the cases need production resources with collections,
/// with updatable identities and with identity cascades.
/// </summary>
internal static class StampOncePerTransactionScenario
{
    private const string StandardJsonContentType = "application/json";
    private const string AvailableChangeVersionsEndpoint = "/changeQueries/v1/availableChangeVersions";
    private const string EducationOrganizationCategoryDescriptorsEndpoint =
        "/data/ed-fi/educationOrganizationCategoryDescriptors";
    private const string GradeLevelDescriptorsEndpoint = "/data/ed-fi/gradeLevelDescriptors";
    private const string TermDescriptorsEndpoint = "/data/ed-fi/termDescriptors";
    private const string CourseIdentificationSystemDescriptorsEndpoint =
        "/data/ed-fi/courseIdentificationSystemDescriptors";
    private const string SchoolsEndpoint = "/data/ed-fi/schools";
    private const string SchoolYearTypesEndpoint = "/data/ed-fi/schoolYearTypes";
    private const string CoursesEndpoint = "/data/ed-fi/courses";
    private const string AcademicWeeksEndpoint = "/data/ed-fi/academicWeeks";
    private const string SessionsEndpoint = "/data/ed-fi/sessions";
    private const string CourseOfferingsEndpoint = "/data/ed-fi/courseOfferings";
    private const string ClassPeriodsEndpoint = "/data/ed-fi/classPeriods";

    private const int SchoolYear = 2024;

    private static readonly string[] _gradeLevels = ["Ninth grade", "Tenth grade", "Eleventh grade"];

    /// <summary>
    /// A create and an update that each change the root and two collection tables allocate one version,
    /// and with the projection tracking, the write's version read and its projection work agree with it.
    /// </summary>
    public static async Task It_allocates_one_version_for_a_write_that_changes_several_tables(
        ApiIntegrationHarness harness
    )
    {
        string suffix = NewSuffix();
        long schoolId = SchoolIdFor(suffix);
        string namespaceUri = NamespaceFor(suffix);

        await ExecuteAsync(
            harness,
            """UPDATE "dms"."DocumentCacheState" SET "ProjectionLifecycleState" = 'Tracking' WHERE "StateId" = 1;"""
        );
        await SeedSchoolDescriptorsAsync(harness, namespaceUri);

        // ---- create: the root and two collection tables
        long allocatedBeforeCreate = await ReadAllocatedVersionAsync(harness);
        Written created = await PostAsync(
            harness,
            SchoolsEndpoint,
            SchoolPayload(suffix, schoolId, namespaceUri, "created", ["Ninth grade", "Tenth grade"])
        );

        (await ReadAllocatedVersionAsync(harness) - allocatedBeforeCreate)
            .Should()
            .Be(1L, "the document row allocates the only version of a create");

        DocumentStamps afterCreate = await ReadStampsAsync(harness, "School", created.DocumentUuid);
        afterCreate.OwnerVersion.Should().Be(afterCreate.DocumentVersion);
        VersionOf(created.Etag)
            .Should()
            .Be(afterCreate.DocumentVersion, "the create's version read must return the committed version");
        (await GetEtagAsync(harness, created.LocationPath)).Should().Be(created.Etag);

        ProjectionWork workAfterCreate = await ReadProjectionWorkAsync(harness, afterCreate.DocumentId);
        workAfterCreate.RequiredContentVersion.Should().Be(afterCreate.DocumentVersion);
        workAfterCreate
            .LastEnqueuedAt.Should()
            .Be(
                workAfterCreate.FirstEnqueuedAt,
                "the collection inserts of the create must not queue the document a second time"
            );

        // ---- update: a root column changes, one collection row goes and another comes
        long allocatedBeforeUpdate = await ReadAllocatedVersionAsync(harness);
        JsonObject updatePayload = SchoolPayload(
            suffix,
            schoolId,
            namespaceUri,
            "updated",
            ["Tenth grade", "Eleventh grade"]
        );
        updatePayload["id"] = created.DocumentUuid.ToString();
        string updatedEtag = await PutAsync(harness, created.LocationPath, updatePayload);

        (await ReadAllocatedVersionAsync(harness) - allocatedBeforeUpdate)
            .Should()
            .Be(1L, "the delete, the root update and the insert of one write stamp the document once");

        DocumentStamps afterUpdate = await ReadStampsAsync(harness, "School", created.DocumentUuid);
        afterUpdate.DocumentVersion.Should().BeGreaterThan(afterCreate.DocumentVersion);
        afterUpdate.OwnerVersion.Should().Be(afterUpdate.DocumentVersion);
        VersionOf(updatedEtag)
            .Should()
            .Be(afterUpdate.DocumentVersion, "the update's version read must return the committed version");
        (await GetEtagAsync(harness, created.LocationPath)).Should().Be(updatedEtag);
        (await ReadProjectionWorkAsync(harness, afterUpdate.DocumentId))
            .RequiredContentVersion.Should()
            .Be(afterUpdate.DocumentVersion);
    }

    /// <summary>
    /// The API sends its deletes ahead of the root update. The delete stamps the document, and the key
    /// change then takes a version of its own, because a key-change row is keyed by its version alone.
    /// </summary>
    public static async Task It_allocates_two_versions_for_an_identity_change_that_also_removes_a_collection_row(
        ApiIntegrationHarness harness
    )
    {
        string suffix = NewSuffix();
        long schoolId = SchoolIdFor(suffix);
        await SeedSchoolAsync(harness, suffix, schoolId);

        Written classPeriod = await PostAsync(
            harness,
            ClassPeriodsEndpoint,
            ClassPeriodPayload($"CP-{suffix}", schoolId, meetingTimes: 2)
        );
        DocumentStamps before = await ReadStampsAsync(harness, "ClassPeriod", classPeriod.DocumentUuid);

        long allocatedBefore = await ReadAllocatedVersionAsync(harness);
        JsonObject renamed = ClassPeriodPayload($"CP-{suffix}-renamed", schoolId, meetingTimes: 1);
        renamed["id"] = classPeriod.DocumentUuid.ToString();
        await PutAsync(harness, classPeriod.LocationPath, renamed);

        (await ReadAllocatedVersionAsync(harness) - allocatedBefore).Should().Be(2L);

        DocumentStamps after = await ReadStampsAsync(harness, "ClassPeriod", classPeriod.DocumentUuid);
        after.DocumentVersion.Should().Be(allocatedBefore + 2);
        after.OwnerVersion.Should().Be(after.DocumentVersion);
        (await ReadTrackedChangeVersionsAsync(harness, "ClassPeriod", before.DocumentId))
            .Should()
            .Equal([after.DocumentVersion], "the key-change row carries the version the document ends on");
    }

    /// <summary>
    /// The root update comes before the collection insert. Its key change records the marker, and the
    /// insert then stamps nothing.
    /// </summary>
    public static async Task It_allocates_one_version_for_an_identity_change_that_also_adds_a_collection_row(
        ApiIntegrationHarness harness
    )
    {
        string suffix = NewSuffix();
        long schoolId = SchoolIdFor(suffix);
        await SeedSchoolAsync(harness, suffix, schoolId);

        Written classPeriod = await PostAsync(
            harness,
            ClassPeriodsEndpoint,
            ClassPeriodPayload($"CP-{suffix}", schoolId, meetingTimes: 1)
        );
        DocumentStamps before = await ReadStampsAsync(harness, "ClassPeriod", classPeriod.DocumentUuid);

        long allocatedBefore = await ReadAllocatedVersionAsync(harness);
        JsonObject renamed = ClassPeriodPayload($"CP-{suffix}-renamed", schoolId, meetingTimes: 2);
        renamed["id"] = classPeriod.DocumentUuid.ToString();
        await PutAsync(harness, classPeriod.LocationPath, renamed);

        (await ReadAllocatedVersionAsync(harness) - allocatedBefore).Should().Be(1L);

        DocumentStamps after = await ReadStampsAsync(harness, "ClassPeriod", classPeriod.DocumentUuid);
        after.DocumentVersion.Should().Be(allocatedBefore + 1);
        after.OwnerVersion.Should().Be(after.DocumentVersion);
        (await ReadTrackedChangeVersionsAsync(harness, "ClassPeriod", before.DocumentId))
            .Should()
            .Equal(after.DocumentVersion);
    }

    /// <summary>
    /// A session is renamed, which cascades to its course offerings, and gets a second academic week in
    /// the same PUT. Every course offering is stamped once on both engines. The engines differ on the
    /// session:
    /// <list type="bullet">
    /// <item>PostgreSQL fires the root trigger before the row is updated, so the cascade's stamps come
    /// after the session's and replace the marker. The academic-week insert stamps the session again:
    /// one version more than the documents changed, and the key-change row keeps the first of the
    /// session's two versions.</item>
    /// <item>SQL Server fires the root trigger after the cascade, so the session holds the marker and
    /// the insert stamps nothing: one version per document.</item>
    /// </list>
    /// </summary>
    public static async Task It_stamps_each_document_of_a_cascading_identity_change_that_also_adds_a_collection_row(
        ApiIntegrationHarness harness
    )
    {
        const int CourseOfferingCount = 2;

        string suffix = NewSuffix();
        long schoolId = SchoolIdFor(suffix);
        string namespaceUri = NamespaceFor(suffix);
        string sessionName = $"Fall {suffix}";
        string renamedSessionName = $"Fall {suffix} renamed";

        await SeedSchoolAsync(harness, suffix, schoolId);
        await SeedDescriptorAsync(harness, TermDescriptorsEndpoint, $"{namespaceUri}/TermDescriptor", "Fall");
        await SeedDescriptorAsync(
            harness,
            CourseIdentificationSystemDescriptorsEndpoint,
            $"{namespaceUri}/CourseIdentificationSystemDescriptor",
            "LEA course code"
        );
        await PostExpectingSuccessAsync(
            harness,
            SchoolYearTypesEndpoint,
            new JsonObject
            {
                ["schoolYear"] = SchoolYear,
                ["currentSchoolYear"] = false,
                ["schoolYearDescription"] = $"{SchoolYear}",
            }
        );
        await PostAsync(
            harness,
            CoursesEndpoint,
            new JsonObject
            {
                ["courseCode"] = $"C-{suffix}",
                ["courseTitle"] = $"Course {suffix}",
                ["numberOfParts"] = 1,
                ["educationOrganizationReference"] = new JsonObject
                {
                    ["educationOrganizationId"] = schoolId,
                },
                ["identificationCodes"] = new JsonArray(
                    new JsonObject
                    {
                        ["identificationCode"] = $"C-{suffix}",
                        ["courseIdentificationSystemDescriptor"] =
                            $"{namespaceUri}/CourseIdentificationSystemDescriptor#LEA course code",
                    }
                ),
            }
        );

        foreach (int week in new[] { 1, 2 })
        {
            await PostAsync(
                harness,
                AcademicWeeksEndpoint,
                new JsonObject
                {
                    ["weekIdentifier"] = $"Week-{week}",
                    ["schoolReference"] = new JsonObject { ["schoolId"] = schoolId },
                    ["beginDate"] = $"2024-08-{5 + (7 * (week - 1)):00}",
                    ["endDate"] = $"2024-08-{9 + (7 * (week - 1)):00}",
                    ["totalInstructionalDays"] = 5,
                }
            );
        }

        Written session = await PostAsync(
            harness,
            SessionsEndpoint,
            SessionPayload(sessionName, schoolId, namespaceUri, weeks: [1])
        );

        List<Written> courseOfferings = [];
        for (int index = 1; index <= CourseOfferingCount; index++)
        {
            courseOfferings.Add(
                await PostAsync(
                    harness,
                    CourseOfferingsEndpoint,
                    new JsonObject
                    {
                        ["localCourseCode"] = $"LCC-{suffix}-{index}",
                        ["schoolReference"] = new JsonObject { ["schoolId"] = schoolId },
                        ["sessionReference"] = new JsonObject
                        {
                            ["schoolId"] = schoolId,
                            ["schoolYear"] = SchoolYear,
                            ["sessionName"] = sessionName,
                        },
                        ["courseReference"] = new JsonObject
                        {
                            ["courseCode"] = $"C-{suffix}",
                            ["educationOrganizationId"] = schoolId,
                        },
                    }
                )
            );
        }

        DocumentStamps sessionBefore = await ReadStampsAsync(harness, "Session", session.DocumentUuid);
        long allocatedBefore = await ReadAllocatedVersionAsync(harness);

        JsonObject renamed = SessionPayload(renamedSessionName, schoolId, namespaceUri, weeks: [1, 2]);
        renamed["id"] = session.DocumentUuid.ToString();
        await PutAsync(harness, session.LocationPath, renamed);

        long allocated = await ReadAllocatedVersionAsync(harness) - allocatedBefore;

        // Every course offering took the new session name and exactly one of the versions.
        List<long> courseOfferingVersions = [];
        foreach (Written courseOffering in courseOfferings)
        {
            DocumentStamps stamps = await ReadStampsAsync(
                harness,
                "CourseOffering",
                courseOffering.DocumentUuid
            );
            stamps.OwnerVersion.Should().Be(stamps.DocumentVersion);
            courseOfferingVersions.Add(stamps.DocumentVersion);

            (await GetJsonObjectAsync(harness, courseOffering.LocationPath))["sessionReference"]![
                "sessionName"
            ]!
                .GetValue<string>()
                .Should()
                .Be(renamedSessionName);
        }

        DocumentStamps sessionAfter = await ReadStampsAsync(harness, "Session", session.DocumentUuid);
        sessionAfter.OwnerVersion.Should().Be(sessionAfter.DocumentVersion);
        IReadOnlyList<long> keyChangeVersions = await ReadTrackedChangeVersionsAsync(
            harness,
            "Session",
            sessionBefore.DocumentId
        );

        if (IsPostgresql(harness))
        {
            allocated.Should().Be(CourseOfferingCount + 2);
            keyChangeVersions.Should().Equal(allocatedBefore + 1);
            courseOfferingVersions
                .Should()
                .BeEquivalentTo(
                    Enumerable.Range(2, CourseOfferingCount).Select(offset => allocatedBefore + offset)
                );
            sessionAfter.DocumentVersion.Should().Be(allocatedBefore + CourseOfferingCount + 2);
        }
        else
        {
            allocated.Should().Be(CourseOfferingCount + 1);
            courseOfferingVersions
                .Should()
                .BeEquivalentTo(
                    Enumerable.Range(1, CourseOfferingCount).Select(offset => allocatedBefore + offset)
                );
            sessionAfter.DocumentVersion.Should().Be(allocatedBefore + CourseOfferingCount + 1);
            keyChangeVersions.Should().Equal(sessionAfter.DocumentVersion);
        }
    }

    /// <summary>
    /// A transaction that changes one document in two statements gives it the version of the first
    /// statement. Another client's change, committed in between, takes a higher version. A Change Query
    /// client that reads <c>availableChangeVersions</c> while the transaction is open and starts its
    /// next run above that value never receives the document; a run that looks back does.
    ///
    /// The client reads while the transaction is open. On SQL Server that needs read committed
    /// snapshot, which DMS provisioning enables: without it the read waits for the open transaction.
    /// </summary>
    public static async Task It_commits_a_two_statement_change_with_the_version_of_its_first_statement(
        ApiIntegrationHarness harness
    )
    {
        string suffix = NewSuffix();
        long schoolId = SchoolIdFor(suffix);
        string changedInTransaction = $"CP-{suffix}-open";
        string changedByAnotherClient = $"CP-{suffix}-other";

        await SeedSchoolAsync(harness, suffix, schoolId);
        Written openDocument = await PostAsync(
            harness,
            ClassPeriodsEndpoint,
            ClassPeriodPayload(changedInTransaction, schoolId, meetingTimes: 1)
        );
        Written otherDocument = await PostAsync(
            harness,
            ClassPeriodsEndpoint,
            ClassPeriodPayload(changedByAnotherClient, schoolId, meetingTimes: 1)
        );
        DocumentStamps before = await ReadStampsAsync(harness, "ClassPeriod", openDocument.DocumentUuid);
        long previousWatermark = await ReadNewestChangeVersionAsync(harness);

        long versionOfFirstStatement;
        long watermarkWhileOpen;

        await using (DbTransaction transaction = await harness.DbConnection.BeginTransactionAsync())
        {
            // First statement: a root column that is not part of the identity.
            await ExecuteAsync(
                harness,
                $"""
                UPDATE "edfi"."ClassPeriod" SET "OfficialAttendancePeriod" = {TrueLiteral(harness)}
                WHERE "DocumentId" = {before.DocumentId};
                """,
                transaction
            );
            versionOfFirstStatement = await ReadDocumentVersionAsync(harness, before.DocumentId, transaction);
            versionOfFirstStatement.Should().BeGreaterThan(before.DocumentVersion);

            // Another client commits a change, then a Change Query client reads its watermark and
            // extracts up to it. The open transaction's document is not visible to that run.
            JsonObject otherUpdate = ClassPeriodPayload(changedByAnotherClient, schoolId, meetingTimes: 1);
            otherUpdate["id"] = otherDocument.DocumentUuid.ToString();
            otherUpdate["officialAttendancePeriod"] = true;
            await PutAsync(harness, otherDocument.LocationPath, otherUpdate);

            watermarkWhileOpen = await ReadNewestChangeVersionAsync(harness);
            watermarkWhileOpen.Should().BeGreaterThan(versionOfFirstStatement);
            (await ReadChangedClassPeriodNamesAsync(harness, previousWatermark + 1, watermarkWhileOpen))
                .Should()
                .Contain(changedByAnotherClient)
                .And.NotContain(changedInTransaction);

            // Second statement: a collection row. The document keeps the version of the first.
            await ExecuteAsync(
                harness,
                $"""
                INSERT INTO "edfi"."ClassPeriodMeetingTime" ("ClassPeriod_DocumentId", "Ordinal", "EndTime", "StartTime")
                VALUES ({before.DocumentId}, 2, '13:50:00', '13:00:00');
                """,
                transaction
            );
            (await ReadDocumentVersionAsync(harness, before.DocumentId, transaction))
                .Should()
                .Be(versionOfFirstStatement);

            await transaction.CommitAsync();
        }

        DocumentStamps after = await ReadStampsAsync(harness, "ClassPeriod", openDocument.DocumentUuid);
        after.DocumentVersion.Should().Be(versionOfFirstStatement);
        after.OwnerVersion.Should().Be(after.DocumentVersion);

        // The document committed with a version below the watermark the client saved.
        (await ReadChangedClassPeriodNamesAsync(harness, watermarkWhileOpen + 1, maxChangeVersion: null))
            .Should()
            .NotContain(changedInTransaction, "a run that starts above the saved watermark skips it");
        (await ReadChangedClassPeriodNamesAsync(harness, versionOfFirstStatement, maxChangeVersion: null))
            .Should()
            .Contain(changedInTransaction, "a run that looks back far enough receives it");
    }

    private static bool IsPostgresql(ApiIntegrationHarness harness) =>
        harness.DbConnection is NpgsqlConnection;

    private static string TrueLiteral(ApiIntegrationHarness harness) => IsPostgresql(harness) ? "true" : "1";

    private static string NewSuffix() => Guid.NewGuid().ToString("N")[..8];

    private static long SchoolIdFor(string suffix) =>
        255_000_000L + (long.Parse(suffix, NumberStyles.HexNumber, CultureInfo.InvariantCulture) % 900_000L);

    private static string NamespaceFor(string suffix) => $"uri://ed-fi.org/StampOncePerTransaction/{suffix}";

    private static JsonObject SchoolPayload(
        string suffix,
        long schoolId,
        string namespaceUri,
        string nameSuffix,
        IReadOnlyList<string> gradeLevels
    ) =>
        new()
        {
            ["schoolId"] = schoolId,
            ["nameOfInstitution"] = $"StampOncePerTransaction School {suffix} {nameSuffix}",
            ["educationOrganizationCategories"] = new JsonArray(
                new JsonObject
                {
                    ["educationOrganizationCategoryDescriptor"] =
                        $"{namespaceUri}/EducationOrganizationCategoryDescriptor#School",
                }
            ),
            ["gradeLevels"] = new JsonArray([
                .. gradeLevels.Select(gradeLevel =>
                    (JsonNode)
                        new JsonObject
                        {
                            ["gradeLevelDescriptor"] = $"{namespaceUri}/GradeLevelDescriptor#{gradeLevel}",
                        }
                ),
            ]),
        };

    private static JsonObject ClassPeriodPayload(string classPeriodName, long schoolId, int meetingTimes)
    {
        var payload = new JsonObject
        {
            ["classPeriodName"] = classPeriodName,
            ["schoolReference"] = new JsonObject { ["schoolId"] = schoolId },
        };

        if (meetingTimes > 0)
        {
            payload["meetingTimes"] = new JsonArray([
                .. Enumerable
                    .Range(0, meetingTimes)
                    .Select(index =>
                        (JsonNode)
                            new JsonObject
                            {
                                ["startTime"] = $"{8 + index:00}:00:00",
                                ["endTime"] = $"{8 + index:00}:50:00",
                            }
                    ),
            ]);
        }

        return payload;
    }

    private static JsonObject SessionPayload(
        string sessionName,
        long schoolId,
        string namespaceUri,
        IReadOnlyList<int> weeks
    ) =>
        new()
        {
            ["sessionName"] = sessionName,
            ["schoolReference"] = new JsonObject { ["schoolId"] = schoolId },
            ["schoolYearTypeReference"] = new JsonObject { ["schoolYear"] = SchoolYear },
            ["beginDate"] = "2024-08-01",
            ["endDate"] = "2024-12-20",
            ["termDescriptor"] = $"{namespaceUri}/TermDescriptor#Fall",
            ["totalInstructionalDays"] = 90,
            ["academicWeeks"] = new JsonArray([
                .. weeks.Select(week =>
                    (JsonNode)
                        new JsonObject
                        {
                            ["academicWeekReference"] = new JsonObject
                            {
                                ["schoolId"] = schoolId,
                                ["weekIdentifier"] = $"Week-{week}",
                            },
                        }
                ),
            ]),
        };

    private static async Task SeedSchoolDescriptorsAsync(ApiIntegrationHarness harness, string namespaceUri)
    {
        await SeedDescriptorAsync(
            harness,
            EducationOrganizationCategoryDescriptorsEndpoint,
            $"{namespaceUri}/EducationOrganizationCategoryDescriptor",
            "School"
        );

        foreach (string gradeLevel in _gradeLevels)
        {
            await SeedDescriptorAsync(
                harness,
                GradeLevelDescriptorsEndpoint,
                $"{namespaceUri}/GradeLevelDescriptor",
                gradeLevel
            );
        }
    }

    private static async Task SeedSchoolAsync(ApiIntegrationHarness harness, string suffix, long schoolId)
    {
        string namespaceUri = NamespaceFor(suffix);
        await SeedSchoolDescriptorsAsync(harness, namespaceUri);
        await PostAsync(
            harness,
            SchoolsEndpoint,
            SchoolPayload(suffix, schoolId, namespaceUri, "seed", ["Tenth grade"])
        );
    }

    private static Task SeedDescriptorAsync(
        ApiIntegrationHarness harness,
        string endpoint,
        string namespaceUri,
        string codeValue
    ) =>
        PostAsync(
            harness,
            endpoint,
            new JsonObject
            {
                ["namespace"] = namespaceUri,
                ["codeValue"] = codeValue,
                ["shortDescription"] = codeValue,
            }
        );

    private static async Task<Written> PostAsync(
        ApiIntegrationHarness harness,
        string endpoint,
        JsonObject payload
    )
    {
        using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, StandardJsonContentType);
        using HttpResponseMessage response = await harness.HttpClient.PostAsync(endpoint, content);
        string body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.Created, $"POST {endpoint} body: {body}");
        response.Headers.Location.Should().NotBeNull($"POST {endpoint} must return a Location header");
        response.TryReadRawEtag(out string etag).Should().BeTrue($"POST {endpoint} must emit an ETag");

        Uri location = response.Headers.Location!;
        string locationPath = location.IsAbsoluteUri ? location.AbsolutePath : location.OriginalString;
        return new Written(
            locationPath,
            Guid.Parse(locationPath[(locationPath.LastIndexOf('/') + 1)..]),
            etag
        );
    }

    private static async Task PostExpectingSuccessAsync(
        ApiIntegrationHarness harness,
        string endpoint,
        JsonObject payload
    )
    {
        using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, StandardJsonContentType);
        using HttpResponseMessage response = await harness.HttpClient.PostAsync(endpoint, content);
        string body = await response.Content.ReadAsStringAsync();

        response
            .StatusCode.Should()
            .BeOneOf(
                [HttpStatusCode.Created, HttpStatusCode.OK],
                $"POST {endpoint} must create or upsert. Body: {body}"
            );
    }

    private static async Task<string> PutAsync(
        ApiIntegrationHarness harness,
        string locationPath,
        JsonObject payload
    )
    {
        using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, StandardJsonContentType);
        using HttpResponseMessage response = await harness.HttpClient.PutAsync(locationPath, content);
        string body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.NoContent, $"PUT {locationPath} body: {body}");
        response.TryReadRawEtag(out string etag).Should().BeTrue($"PUT {locationPath} must emit an ETag");
        return etag;
    }

    private static async Task<string> GetEtagAsync(ApiIntegrationHarness harness, string locationPath)
    {
        using HttpResponseMessage response = await harness.HttpClient.GetAsync(locationPath);
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"GET {locationPath}");
        response.TryReadRawEtag(out string etag).Should().BeTrue($"GET {locationPath} must emit an ETag");
        return etag;
    }

    private static async Task<JsonObject> GetJsonObjectAsync(ApiIntegrationHarness harness, string endpoint)
    {
        using HttpResponseMessage response = await harness.HttpClient.GetAsync(endpoint);
        string body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, $"GET {endpoint} body: {body}");
        return JsonNode.Parse(body)!.AsObject();
    }

    private static async Task<long> ReadNewestChangeVersionAsync(ApiIntegrationHarness harness) =>
        (await GetJsonObjectAsync(harness, AvailableChangeVersionsEndpoint))[
            "newestChangeVersion"
        ]!.GetValue<long>();

    private static async Task<IReadOnlyList<string>> ReadChangedClassPeriodNamesAsync(
        ApiIntegrationHarness harness,
        long minChangeVersion,
        long? maxChangeVersion
    )
    {
        string endpoint = $"{ClassPeriodsEndpoint}?minChangeVersion={minChangeVersion}";
        if (maxChangeVersion is not null)
        {
            endpoint += $"&maxChangeVersion={maxChangeVersion}";
        }

        using HttpResponseMessage response = await harness.HttpClient.GetAsync(endpoint);
        string body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, $"GET {endpoint} body: {body}");
        return
        [
            .. JsonNode
                .Parse(body)!
                .AsArray()
                .Select(classPeriod => classPeriod!["classPeriodName"]!.GetValue<string>()),
        ];
    }

    /// <summary>
    /// An ETag is the content version, a hyphen and the variant key.
    /// </summary>
    private static long VersionOf(string etag) =>
        long.Parse(etag[..etag.IndexOf('-', StringComparison.Ordinal)], CultureInfo.InvariantCulture);

    /// <summary>
    /// The last version the sequence handed out. Sequence state is not transactional.
    /// </summary>
    private static async Task<long> ReadAllocatedVersionAsync(ApiIntegrationHarness harness) =>
        Convert.ToInt64(
            await ScalarAsync(
                harness,
                IsPostgresql(harness)
                    ? """SELECT CASE WHEN is_called THEN last_value ELSE last_value - 1 END FROM "dms"."ChangeVersionSequence";"""
                    : """
                    SELECT CAST(current_value AS bigint) FROM sys.sequences
                    WHERE name = N'ChangeVersionSequence' AND SCHEMA_NAME(schema_id) = N'dms';
                    """
            ),
            CultureInfo.InvariantCulture
        );

    private static async Task<DocumentStamps> ReadStampsAsync(
        ApiIntegrationHarness harness,
        string rootTable,
        Guid documentUuid
    )
    {
        await using DbCommand command = harness.DbConnection.CreateCommand();
        command.CommandText = $"""
            SELECT d."DocumentId", d."ContentVersion", r."ContentVersion"
            FROM "dms"."Document" d
            INNER JOIN "edfi"."{rootTable}" r ON r."DocumentId" = d."DocumentId"
            WHERE d."DocumentUuid" = @documentUuid;
            """;
        DbParameter parameter = command.CreateParameter();
        parameter.ParameterName = "@documentUuid";
        parameter.Value = documentUuid;
        command.Parameters.Add(parameter);

        await using DbDataReader reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue($"the {rootTable} document {documentUuid} must exist");
        return new DocumentStamps(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    private static async Task<long> ReadDocumentVersionAsync(
        ApiIntegrationHarness harness,
        long documentId,
        DbTransaction transaction
    ) =>
        Convert.ToInt64(
            await ScalarAsync(
                harness,
                $"""SELECT "ContentVersion" FROM "dms"."Document" WHERE "DocumentId" = {documentId};""",
                transaction
            ),
            CultureInfo.InvariantCulture
        );

    private static async Task<IReadOnlyList<long>> ReadTrackedChangeVersionsAsync(
        ApiIntegrationHarness harness,
        string rootTable,
        long documentId
    )
    {
        await using DbCommand command = harness.DbConnection.CreateCommand();
        command.CommandText = $"""
            SELECT "ChangeVersion" FROM "tracked_changes_edfi"."{rootTable}"
            WHERE "DocumentId" = {documentId}
            ORDER BY "ChangeVersion";
            """;

        List<long> versions = [];
        await using DbDataReader reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            versions.Add(reader.GetInt64(0));
        }

        return versions;
    }

    private static async Task<ProjectionWork> ReadProjectionWorkAsync(
        ApiIntegrationHarness harness,
        long documentId
    )
    {
        await using DbCommand command = harness.DbConnection.CreateCommand();
        command.CommandText = $"""
            SELECT "RequiredContentVersion", "FirstEnqueuedAt", "LastEnqueuedAt"
            FROM "dms"."DocumentProjectionWork"
            WHERE "DocumentId" = {documentId};
            """;

        await using DbDataReader reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue("a tracking projection queues work for every write");
        return new ProjectionWork(
            reader.GetInt64(0),
            Convert.ToDateTime(reader.GetValue(1), CultureInfo.InvariantCulture),
            Convert.ToDateTime(reader.GetValue(2), CultureInfo.InvariantCulture)
        );
    }

    private static async Task ExecuteAsync(
        ApiIntegrationHarness harness,
        string sql,
        DbTransaction? transaction = null
    )
    {
        await using DbCommand command = harness.DbConnection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<object> ScalarAsync(
        ApiIntegrationHarness harness,
        string sql,
        DbTransaction? transaction = null
    )
    {
        await using DbCommand command = harness.DbConnection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        object? result = await command.ExecuteScalarAsync();
        result.Should().NotBeNull($"the query must return a value: {sql}");
        return result!;
    }

    private sealed record Written(string LocationPath, Guid DocumentUuid, string Etag);

    private sealed record DocumentStamps(long DocumentId, long DocumentVersion, long OwnerVersion);

    private sealed record ProjectionWork(
        long RequiredContentVersion,
        DateTime FirstEnqueuedAt,
        DateTime LastEnqueuedAt
    );
}
