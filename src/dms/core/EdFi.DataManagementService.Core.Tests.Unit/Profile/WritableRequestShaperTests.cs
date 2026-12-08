// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Text.Json.Nodes;
using EdFi.DataManagementService.Core.ApiSchema;
using EdFi.DataManagementService.Core.Profile;
using EdFi.DataManagementService.Core.Utilities;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Profile;

public abstract class WritableRequestShaperTests
{
    [TestFixture]
    public class Given_Absent_Descendants_Under_A_Collection_Item : WritableRequestShaperTests
    {
        [TestCase("null")]
        [TestCase("omitted")]
        [TestCase("hidden")]
        public void It_retains_descendant_scope_states_for_each_parent_identity(string submitted)
        {
            const string parentScope = "$.parents[*]";
            const string detailScope = parentScope + ".detail";
            const string childScope = detailScope + ".child";
            IReadOnlyList<CompiledScopeDescriptor> scopes =
            [
                new("$", ScopeKind.Root, null, [], [], []),
                new(parentScope, ScopeKind.Collection, "$", [], ["code"], ["code"]),
                new(detailScope, ScopeKind.NonCollection, parentScope, [parentScope], [], []),
                new(childScope, ScopeKind.NonCollection, detailScope, [parentScope], [], ["value"]),
            ];
            bool hidden = submitted == "hidden";
            var profile = new ContentTypeDefinition(
                MemberSelection.IncludeAll,
                [],
                [],
                [
                    new CollectionRule(
                        "parents",
                        hidden ? MemberSelection.IncludeOnly : MemberSelection.IncludeAll,
                        null,
                        [new PropertyRule("code")],
                        null,
                        null,
                        null,
                        null
                    ),
                ],
                []
            );
            var request = JsonNode.Parse(
                """{"parents":[{"code":"P","detail":{"child":{"value":"first"}}},{"code":"Q","detail":{"child":{"value":"second"}}}]}"""
            )!;
            if (submitted == "null")
            {
                request["parents"]![0]!["detail"] = null;
            }
            else if (submitted == "omitted")
            {
                request["parents"]![0]!.AsObject().Remove("detail");
            }
            var original = request.DeepClone();

            var result = BuildShaper(profile, scopes).Shape(request);

            var firstVisibility = hidden ? ProfileVisibilityKind.Hidden : ProfileVisibilityKind.VisibleAbsent;
            var secondVisibility = hidden
                ? ProfileVisibilityKind.Hidden
                : ProfileVisibilityKind.VisiblePresent;
            result
                .RequestScopeStates.Select(state =>
                    (
                        state.Address.JsonScope,
                        Parent: state.Address.AncestorCollectionInstances.IsEmpty
                            ? ""
                            : state
                                .Address.AncestorCollectionInstances.Single()
                                .SemanticIdentityInOrder.Single()
                                .Value!.GetValue<string>(),
                        state.Visibility,
                        state.Creatable
                    )
                )
                .Should()
                .BeEquivalentTo(
                    new[]
                    {
                        ("$", "", ProfileVisibilityKind.VisiblePresent, false),
                        (detailScope, "P", firstVisibility, false),
                        (childScope, "P", firstVisibility, false),
                        (detailScope, "Q", secondVisibility, false),
                        (childScope, "Q", secondVisibility, false),
                    }
                );
            var expected = JsonNode.Parse(
                hidden
                    ? """{"parents":[{"code":"P"},{"code":"Q"}]}"""
                    : """{"parents":[{"code":"P"},{"code":"Q","detail":{"child":{"value":"second"}}}]}"""
            );
            JsonNode.DeepEquals(result.WritableRequestBody, expected).Should().BeTrue();
            result
                .VisibleRequestCollectionItems.Select(item => item.RequestJsonPath)
                .Should()
                .Equal("$.parents[0]", "$.parents[1]");
            result.ValidationFailures.Should().BeEmpty();
            JsonNode.DeepEquals(request, original).Should().BeTrue();
        }
    }

    [TestFixture]
    public class Given_Collections_Below_Object_And_Extension_Scopes : WritableRequestShaperTests
    {
        [TestCase("object")]
        [TestCase("collection")]
        [TestCase("extension")]
        public void It_retains_nested_filtering_and_complete_collection_request_paths(string container)
        {
            var rowsRule = new CollectionRule(
                "rows",
                MemberSelection.IncludeOnly,
                null,
                [new PropertyRule("code")],
                null,
                null,
                null,
                null
            );
            ContentTypeDefinition profile;
            List<CompiledScopeDescriptor> scopes = [new("$", ScopeKind.Root, null, [], [], [])];
            string parentScope;
            string[] ancestors;
            string sourceJson;
            string expectedJson;
            string[] expectedPaths;
            switch (container)
            {
                case "object":
                    parentScope = "$.parent";
                    ancestors = [];
                    scopes.Add(new(parentScope, ScopeKind.NonCollection, "$", [], [], []));
                    profile = new(
                        MemberSelection.IncludeAll,
                        [],
                        [
                            new ObjectRule(
                                "parent",
                                MemberSelection.IncludeAll,
                                null,
                                null,
                                null,
                                [rowsRule],
                                null
                            ),
                        ],
                        [],
                        []
                    );
                    sourceJson = """{ "parent": { "rows": [{ "code": "A", "secret": "hidden" }] } }""";
                    expectedJson = """{ "parent": { "rows": [{ "code": "A" }] } }""";
                    expectedPaths = ["$.parent.rows[0]"];
                    break;
                case "collection":
                    parentScope = "$.parents[*].detail";
                    ancestors = ["$.parents[*]"];
                    scopes.Add(
                        new("$.parents[*]", ScopeKind.Collection, "$", [], ["parentCode"], ["parentCode"])
                    );
                    scopes.Add(
                        new(parentScope, ScopeKind.NonCollection, "$.parents[*]", [.. ancestors], [], [])
                    );
                    profile = new(
                        MemberSelection.IncludeAll,
                        [],
                        [],
                        [
                            new CollectionRule(
                                "parents",
                                MemberSelection.IncludeAll,
                                null,
                                null,
                                [
                                    new ObjectRule(
                                        "detail",
                                        MemberSelection.IncludeAll,
                                        null,
                                        null,
                                        null,
                                        [rowsRule],
                                        null
                                    ),
                                ],
                                null,
                                null,
                                null
                            ),
                        ],
                        []
                    );
                    sourceJson =
                        """{ "parents": [{ "parentCode": "P", "detail": { "rows": [{ "code": "A", "secret": "hidden" }] } }] }""";
                    expectedJson =
                        """{ "parents": [{ "parentCode": "P", "detail": { "rows": [{ "code": "A" }] } }] }""";
                    expectedPaths = ["$.parents[0]", "$.parents[0].detail.rows[0]"];
                    break;
                default:
                    parentScope = "$._ext.sample";
                    ancestors = [];
                    scopes.Add(new(parentScope, ScopeKind.NonCollection, "$", [], [], []));
                    profile = new(
                        MemberSelection.IncludeAll,
                        [],
                        [],
                        [],
                        [
                            new ExtensionRule(
                                "sample",
                                MemberSelection.IncludeAll,
                                null,
                                null,
                                null,
                                [rowsRule]
                            ),
                        ]
                    );
                    sourceJson =
                        """{ "_ext": { "sample": { "rows": [{ "code": "A", "secret": "hidden" }] } } }""";
                    expectedJson = """{ "_ext": { "sample": { "rows": [{ "code": "A" }] } } }""";
                    expectedPaths = ["$._ext.sample.rows[0]"];
                    break;
            }
            string rowScope = parentScope + ".rows[*]";
            scopes.Add(
                new(rowScope, ScopeKind.Collection, parentScope, [.. ancestors], ["code"], ["code", "secret"])
            );
            JsonNode source = JsonNode.Parse(sourceJson)!;

            var result = BuildShaper(profile, scopes).Shape(source);

            JsonNode
                .DeepEquals(result.WritableRequestBody, JsonNode.Parse(expectedJson))
                .Should()
                .BeTrue(result.WritableRequestBody.ToJsonString());
            result.VisibleRequestCollectionItems.Select(i => i.RequestJsonPath).Should().Equal(expectedPaths);
            var row = result.VisibleRequestCollectionItems.Single(i => i.Address.JsonScope == rowScope);
            row.Address.SemanticIdentityInOrder.Should()
                .ContainSingle()
                .Which.RelativePath.Should()
                .Be("code");
            row.Address.SemanticIdentityInOrder[0].Value!.GetValue<string>().Should().Be("A");
            row.Address.SemanticIdentityInOrder[0].IsPresent.Should().BeTrue();
            row.Address.ParentAddress.JsonScope.Should().Be(parentScope);
            row.Address.ParentAddress.AncestorCollectionInstances.Should().HaveCount(ancestors.Length);
            if (container == "collection")
            {
                var ancestor = row.Address.ParentAddress.AncestorCollectionInstances.Single();
                ancestor.JsonScope.Should().Be("$.parents[*]");
                ancestor
                    .SemanticIdentityInOrder.Should()
                    .ContainSingle()
                    .Which.RelativePath.Should()
                    .Be("parentCode");
                ancestor.SemanticIdentityInOrder[0].Value!.GetValue<string>().Should().Be("P");
            }
            result.ValidationFailures.Should().BeEmpty();
            JsonNode.DeepEquals(source, JsonNode.Parse(sourceJson)).Should().BeTrue();
        }
    }

    [TestFixture]
    public class Given_Extension_Scope_State_Contracts : WritableRequestShaperTests
    {
        [TestCase("omitted", false)]
        [TestCase("null", false)]
        [TestCase("empty", false)]
        [TestCase("populated", false)]
        [TestCase("omitted", true)]
        [TestCase("null", true)]
        [TestCase("empty", true)]
        [TestCase("populated", true)]
        public void It_emits_exact_scope_states_with_ancestor_identity_and_no_premature_creatability(
            string submitted,
            bool hidden
        )
        {
            IReadOnlyList<CompiledScopeDescriptor> scopes =
            [
                .. ProfileTestFixtures.ExtensionFixtureScopes,
                new("$._ext.sample.detail", ScopeKind.NonCollection, "$._ext.sample", [], [], ["value"]),
                new(
                    "$.classPeriods[*]._ext.sample.detail",
                    ScopeKind.NonCollection,
                    "$.classPeriods[*]._ext.sample",
                    ["$.classPeriods[*]"],
                    [],
                    ["value"]
                ),
            ];
            var profile = hidden
                ? new ContentTypeDefinition(
                    MemberSelection.IncludeOnly,
                    [],
                    [],
                    [
                        new CollectionRule(
                            "classPeriods",
                            MemberSelection.IncludeOnly,
                            null,
                            [new PropertyRule("classPeriodName")],
                            null,
                            null,
                            null,
                            null
                        ),
                    ],
                    []
                )
                : ProfileTestFixtures.BuildIncludeAllProfile();
            JsonNode request = JsonNode.Parse(
                """{ "classPeriods": [{ "classPeriodName": "One" }, { "classPeriodName": "Two" }] }"""
            )!;
            if (submitted != "omitted")
            {
                JsonNode? extension = submitted switch
                {
                    "null" => null,
                    "empty" => new JsonObject(),
                    _ => JsonNode.Parse("""{ "detail": { "value": "visible" } }"""),
                };
                request["_ext"] = new JsonObject { ["sample"] = extension?.DeepClone() };
                request["classPeriods"]![0]!["_ext"] = new JsonObject { ["sample"] = extension };
            }
            JsonNode original = request.DeepClone();

            var result = BuildShaper(profile, scopes).Shape(request);

            var extensionVisibility = (hidden, submitted) switch
            {
                (true, _) => ProfileVisibilityKind.Hidden,
                (false, "empty" or "populated") => ProfileVisibilityKind.VisiblePresent,
                _ => ProfileVisibilityKind.VisibleAbsent,
            };
            var detailVisibility = (hidden, submitted) switch
            {
                (true, _) => ProfileVisibilityKind.Hidden,
                (false, "populated") => ProfileVisibilityKind.VisiblePresent,
                _ => ProfileVisibilityKind.VisibleAbsent,
            };
            var absentVisibility = hidden
                ? ProfileVisibilityKind.Hidden
                : ProfileVisibilityKind.VisibleAbsent;
            result
                .RequestScopeStates.Select(s =>
                    (
                        s.Address.JsonScope,
                        Ancestor: s.Address.AncestorCollectionInstances.IsEmpty
                            ? ""
                            : s
                                .Address.AncestorCollectionInstances.Single()
                                .SemanticIdentityInOrder.Single()
                                .Value!.GetValue<string>(),
                        s.Visibility,
                        s.Creatable
                    )
                )
                .Should()
                .BeEquivalentTo(
                    new[]
                    {
                        ("$", "", ProfileVisibilityKind.VisiblePresent, false),
                        ("$._ext.sample", "", extensionVisibility, false),
                        ("$._ext.sample.detail", "", detailVisibility, false),
                        ("$.classPeriods[*]._ext.sample", "One", extensionVisibility, false),
                        ("$.classPeriods[*]._ext.sample.detail", "One", detailVisibility, false),
                        ("$.classPeriods[*]._ext.sample", "Two", absentVisibility, false),
                        ("$.classPeriods[*]._ext.sample.detail", "Two", absentVisibility, false),
                    }
                );
            result.VisibleRequestCollectionItems.Should().HaveCount(2);
            result
                .VisibleRequestCollectionItems.Select(i => i.RequestJsonPath)
                .Should()
                .Equal("$.classPeriods[0]", "$.classPeriods[1]");
            result.VisibleRequestCollectionItems.Should().OnlyContain(i => !i.Creatable);
            result.ValidationFailures.Should().BeEmpty();
            JsonNode expected = JsonNode.Parse(
                (hidden, submitted) switch
                {
                    (true, _) or (false, "omitted" or "null") =>
                        """{ "classPeriods": [{ "classPeriodName": "One" }, { "classPeriodName": "Two" }] }""",
                    (false, "empty") => """
                    { "_ext": { "sample": {} }, "classPeriods": [
                        { "classPeriodName": "One", "_ext": { "sample": {} } }, { "classPeriodName": "Two" }
                    ] }
                    """,
                    _ => """
                    { "_ext": { "sample": { "detail": { "value": "visible" } } }, "classPeriods": [
                        { "classPeriodName": "One", "_ext": { "sample": { "detail": { "value": "visible" } } } },
                        { "classPeriodName": "Two" }
                    ] }
                    """,
                }
            )!;
            JsonNode
                .DeepEquals(result.WritableRequestBody, expected)
                .Should()
                .BeTrue(result.WritableRequestBody.ToJsonString());
            JsonNode.DeepEquals(request, original).Should().BeTrue();
        }
    }

    // -----------------------------------------------------------------------
    //  Shared helper
    // -----------------------------------------------------------------------

    protected static WritableRequestShaper BuildShaper(
        ContentTypeDefinition writeContent,
        IReadOnlyList<CompiledScopeDescriptor> scopes
    ) => BuildShaper(writeContent, scopes, []);

    protected static WritableRequestShaper BuildShaper(
        ContentTypeDefinition writeContent,
        IReadOnlyList<CompiledScopeDescriptor> scopes,
        IReadOnlyList<string> resourceIdentityJsonPaths
    )
    {
        var classifier = new ProfileVisibilityClassifier(writeContent, scopes, resourceIdentityJsonPaths);
        var addressEngine = new AddressDerivationEngine(scopes);
        return new WritableRequestShaper(
            classifier,
            addressEngine,
            profileName: "TestProfile",
            resourceName: "TestResource",
            method: "POST",
            operation: "write",
            resourceIdentityJsonPaths: resourceIdentityJsonPaths
        );
    }

    // -----------------------------------------------------------------------
    //  Calendar-like fixture for identity/reference preservation tests
    // -----------------------------------------------------------------------

    /// <summary>
    /// Scope catalog for a Calendar-like resource. References (schoolReference,
    /// schoolYearTypeReference) are scalar members of the root scope rather than
    /// separate scopes, matching how the production catalog represents them.
    /// </summary>
    protected static IReadOnlyList<CompiledScopeDescriptor> CalendarFixtureScopes =>
        [
            new(
                JsonScope: "$",
                ScopeKind: ScopeKind.Root,
                ImmediateParentJsonScope: null,
                CollectionAncestorsInOrder: [],
                SemanticIdentityRelativePathsInOrder: [],
                CanonicalScopeRelativeMemberPaths:
                [
                    "calendarCode",
                    "calendarTypeDescriptor",
                    "schoolReference.schoolId",
                    "schoolYearTypeReference.schoolYear",
                ]
            ),
            new(
                JsonScope: "$.gradeLevels[*]",
                ScopeKind: ScopeKind.Collection,
                ImmediateParentJsonScope: "$",
                CollectionAncestorsInOrder: [],
                SemanticIdentityRelativePathsInOrder: ["gradeLevelDescriptor"],
                CanonicalScopeRelativeMemberPaths: ["gradeLevelDescriptor"]
            ),
        ];

    protected static IReadOnlyList<string> CalendarIdentityJsonPaths =>
        ["$.calendarCode", "$.schoolReference.schoolId", "$.schoolYearTypeReference.schoolYear"];

    // Shared scope catalogs from ProfileTestFixtures
    protected static IReadOnlyList<CompiledScopeDescriptor> SharedFixtureScopes =>
        ProfileTestFixtures.SharedFixtureScopes;

    protected static IReadOnlyList<CompiledScopeDescriptor> AddressesFixtureScopes =>
        ProfileTestFixtures.AddressesFixtureScopes;

    // -----------------------------------------------------------------------
    //  Profile builder helpers
    // -----------------------------------------------------------------------

    /// <summary>
    /// Builds an IncludeOnly profile exposing studentReference, schoolReference,
    /// entryDate, calendarReference, and classPeriods.classPeriodName.
    /// Hides entryTypeDescriptor and classPeriods.officialAttendancePeriod.
    /// </summary>
    protected static ContentTypeDefinition BuildIncludeOnlyProfile() =>
        new(
            MemberSelection: MemberSelection.IncludeOnly,
            Properties:
            [
                new PropertyRule("studentReference"),
                new PropertyRule("schoolReference"),
                new PropertyRule("entryDate"),
            ],
            Objects:
            [
                new ObjectRule(
                    Name: "calendarReference",
                    MemberSelection: MemberSelection.IncludeOnly,
                    LogicalSchema: null,
                    Properties:
                    [
                        new PropertyRule("calendarCode"),
                        new PropertyRule("calendarTypeDescriptor"),
                    ],
                    NestedObjects: null,
                    Collections: null,
                    Extensions: null
                ),
            ],
            Collections:
            [
                new CollectionRule(
                    Name: "classPeriods",
                    MemberSelection: MemberSelection.IncludeOnly,
                    LogicalSchema: null,
                    Properties: [new PropertyRule("classPeriodName")],
                    NestedObjects: null,
                    NestedCollections: null,
                    Extensions: null,
                    ItemFilter: null
                ),
            ],
            Extensions: []
        );

    protected static ContentTypeDefinition BuildIncludeAllProfile() =>
        ProfileTestFixtures.BuildIncludeAllProfile();

    // -----------------------------------------------------------------------
    //  1. Shared reference fixture (StudentSchoolAssociation IncludeOnly)
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Shared_Reference_Fixture_Request : WritableRequestShaperTests
    {
        private WritableRequestShapingResult _result = null!;

        [SetUp]
        public void Setup()
        {
            var shaper = BuildShaper(BuildIncludeOnlyProfile(), SharedFixtureScopes);

            // Request body with all fields, including hidden ones
            JsonNode requestBody = JsonNode.Parse(
                """
                {
                    "studentReference": { "studentUniqueId": "S001" },
                    "schoolReference": { "schoolId": 100 },
                    "entryDate": "2024-08-01",
                    "entryTypeDescriptor": "uri://ed-fi.org/EntryType#Original",
                    "calendarReference": {
                        "calendarCode": "2024-01",
                        "calendarTypeDescriptor": "uri://ed-fi.org/CalendarType#IEP"
                    },
                    "classPeriods": [
                        {
                            "classPeriodName": "Period1",
                            "officialAttendancePeriod": true
                        }
                    ]
                }
                """
            )!;

            _result = shaper.Shape(requestBody);
        }

        [Test]
        public void It_should_include_visible_root_members_in_shaped_body()
        {
            var body = _result.WritableRequestBody.AsObject();
            body["studentReference"].Should().NotBeNull();
            body["schoolReference"].Should().NotBeNull();
            body["entryDate"].Should().NotBeNull();
        }

        [Test]
        public void It_should_exclude_hidden_root_members_from_shaped_body()
        {
            var body = _result.WritableRequestBody.AsObject();
            body.ContainsKey("entryTypeDescriptor").Should().BeFalse();
        }

        [Test]
        public void It_should_include_visible_collection_items_with_filtered_members()
        {
            var body = _result.WritableRequestBody.AsObject();
            var classPeriods = body["classPeriods"]!.AsArray();
            classPeriods.Should().HaveCount(1);

            var item = classPeriods[0]!.AsObject();
            item["classPeriodName"]!.GetValue<string>().Should().Be("Period1");
            item.ContainsKey("officialAttendancePeriod").Should().BeFalse();
        }

        [Test]
        public void It_should_include_visible_child_scope_in_shaped_body()
        {
            var body = _result.WritableRequestBody.AsObject();
            body["calendarReference"].Should().NotBeNull();
        }

        [Test]
        public void It_should_emit_root_scope_state_as_VisiblePresent()
        {
            _result
                .RequestScopeStates.Should()
                .Contain(s =>
                    s.Address.JsonScope == "$" && s.Visibility == ProfileVisibilityKind.VisiblePresent
                );
        }

        [Test]
        public void It_should_emit_calendar_scope_state_as_VisiblePresent()
        {
            _result
                .RequestScopeStates.Should()
                .Contain(s =>
                    s.Address.JsonScope == "$.calendarReference"
                    && s.Visibility == ProfileVisibilityKind.VisiblePresent
                );
        }

        [Test]
        public void It_should_emit_all_scope_states_with_Creatable_false()
        {
            _result.RequestScopeStates.Should().AllSatisfy(s => s.Creatable.Should().BeFalse());
        }

        [Test]
        public void It_should_emit_one_visible_collection_item()
        {
            _result.VisibleRequestCollectionItems.Should().HaveCount(1);
            _result.VisibleRequestCollectionItems[0].Address.JsonScope.Should().Be("$.classPeriods[*]");
            _result.VisibleRequestCollectionItems[0].Creatable.Should().BeFalse();
        }

        [Test]
        public void It_should_not_emit_validation_failures_for_hidden_submitted_members()
        {
            // Hidden submitted scalar (entryTypeDescriptor) and hidden
            // collection-item scalar (officialAttendancePeriod) are accepted and
            // stripped, not reported as ForbiddenSubmittedData failures.
            _result.ValidationFailures.Should().BeEmpty();
        }
    }

    [TestFixture]
    public class Given_An_IncludeOnly_Profile_With_A_Submitted_Hidden_Member : WritableRequestShaperTests
    {
        [TestCase("studentReference", "entryTypeDescriptor")]
        [TestCase("STUDENTREFERENCE", "EntryTypeDescriptor")]
        public void It_shapes_both_spellings_to_the_same_visible_reference(
            string referenceName,
            string hiddenName
        )
        {
            var lookup = SchemaNameLookup.Build(
                new("Ed-Fi"),
                new("StudentSchoolAssociation"),
                JsonNode.Parse(
                    """
                    {
                        "properties": {
                            "studentReference": { "properties": { "studentUniqueId": { "type": "string" } } },
                            "entryTypeDescriptor": { "type": "string" }
                        }
                    }
                    """
                )!
            );
            var body = new JsonObject
            {
                [referenceName] = new JsonObject { ["studentUniqueId"] = "S001" },
                [hiddenName] = "uri://ed-fi.org/EntryType#Original",
            };

            WriteBodyNormalizer.Normalize(body, lookup);
            var result = BuildShaper(BuildIncludeOnlyProfile(), SharedFixtureScopes).Shape(body);

            result.ValidationFailures.Should().BeEmpty();
            JsonNode
                .DeepEquals(
                    result.WritableRequestBody,
                    JsonNode.Parse("""{"studentReference":{"studentUniqueId":"S001"}}""")
                )
                .Should()
                .BeTrue(result.WritableRequestBody.ToJsonString());
        }
    }

    // -----------------------------------------------------------------------
    //  2. Absent visible scope (IncludeAll, missing calendarReference)
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Absent_Visible_Scope : WritableRequestShaperTests
    {
        private WritableRequestShapingResult _result = null!;

        [SetUp]
        public void Setup()
        {
            var shaper = BuildShaper(BuildIncludeAllProfile(), SharedFixtureScopes);

            // Request body missing calendarReference entirely
            JsonNode requestBody = JsonNode.Parse(
                """
                {
                    "studentReference": { "studentUniqueId": "S001" },
                    "schoolReference": { "schoolId": 100 },
                    "entryDate": "2024-08-01",
                    "entryTypeDescriptor": "uri://ed-fi.org/EntryType#Original"
                }
                """
            )!;

            _result = shaper.Shape(requestBody);
        }

        [Test]
        public void It_should_emit_calendar_scope_state_as_VisibleAbsent()
        {
            _result
                .RequestScopeStates.Should()
                .Contain(s =>
                    s.Address.JsonScope == "$.calendarReference"
                    && s.Visibility == ProfileVisibilityKind.VisibleAbsent
                );
        }

        [Test]
        public void It_should_not_include_calendarReference_in_shaped_body()
        {
            var body = _result.WritableRequestBody.AsObject();
            body.ContainsKey("calendarReference").Should().BeFalse();
        }

        [Test]
        public void It_should_not_emit_scope_state_for_collection_scopes()
        {
            _result.RequestScopeStates.Should().NotContain(s => s.Address.JsonScope == "$.classPeriods[*]");
        }
    }

    // -----------------------------------------------------------------------
    //  3. Collection item failing value filter (single item)
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Collection_Item_Failing_Value_Filter : WritableRequestShaperTests
    {
        private WritableRequestShapingResult _result = null!;

        [SetUp]
        public void Setup()
        {
            var shaper = BuildShaper(
                ProfileTestFixtures.BuildAddressesIncludeAllWithPhysicalFilter(),
                AddressesFixtureScopes
            );

            // Request with a Mailing address (fails Physical IncludeOnly filter)
            JsonNode requestBody = JsonNode.Parse(
                """
                {
                    "field1": "value1",
                    "addresses": [
                        {
                            "addressTypeDescriptor": "uri://ed-fi.org/AddressType#Mailing",
                            "city": "Austin",
                            "stateAbbreviationDescriptor": "uri://ed-fi.org/State#TX"
                        }
                    ]
                }
                """
            )!;

            _result = shaper.Shape(requestBody);
        }

        [Test]
        public void It_should_collect_one_validation_failure()
        {
            _result.ValidationFailures.Should().HaveCount(1);
        }

        [Test]
        public void It_should_have_value_filter_failure_for_addresses_scope()
        {
            _result
                .ValidationFailures[0]
                .Should()
                .BeOfType<CollectionValueFilterViolationWritableProfileValidationFailure>();
            var failure = (CollectionValueFilterViolationWritableProfileValidationFailure)
                _result.ValidationFailures[0];
            failure.JsonScope.Should().Be("$.addresses[*]");
            failure.FilterPropertyName.Should().Be("addressTypeDescriptor");
            failure.FilterMode.Should().Be(FilterMode.IncludeOnly);
            failure.FilterValues.Should().Equal("uri://ed-fi.org/AddressType#Physical");
        }

        [Test]
        public void It_should_have_rooted_request_json_path_in_failure()
        {
            var failure = (CollectionValueFilterViolationWritableProfileValidationFailure)
                _result.ValidationFailures[0];
            failure.RequestJsonPaths.Should().ContainSingle().Which.Should().Be("$.addresses[0]");
        }

        [Test]
        public void It_should_exclude_failing_item_from_output()
        {
            var body = _result.WritableRequestBody.AsObject();
            var addresses = body["addresses"]!.AsArray();
            addresses.Should().BeEmpty();
        }

        [Test]
        public void It_should_not_emit_visible_collection_item_for_failing_entry()
        {
            _result.VisibleRequestCollectionItems.Should().BeEmpty();
        }
    }

    // -----------------------------------------------------------------------
    //  4. Multiple failing items
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Multiple_Failing_Items : WritableRequestShaperTests
    {
        private WritableRequestShapingResult _result = null!;

        [SetUp]
        public void Setup()
        {
            var shaper = BuildShaper(
                ProfileTestFixtures.BuildAddressesIncludeAllWithPhysicalFilter(),
                AddressesFixtureScopes
            );

            // Request with two items, both failing the filter
            JsonNode requestBody = JsonNode.Parse(
                """
                {
                    "field1": "value1",
                    "addresses": [
                        {
                            "addressTypeDescriptor": "uri://ed-fi.org/AddressType#Mailing",
                            "city": "Austin",
                            "stateAbbreviationDescriptor": "uri://ed-fi.org/State#TX"
                        },
                        {
                            "addressTypeDescriptor": "uri://ed-fi.org/AddressType#Billing",
                            "city": "Dallas",
                            "stateAbbreviationDescriptor": "uri://ed-fi.org/State#TX"
                        }
                    ]
                }
                """
            )!;

            _result = shaper.Shape(requestBody);
        }

        [Test]
        public void It_should_collect_two_validation_failures()
        {
            _result.ValidationFailures.Should().HaveCount(2);
            _result
                .ValidationFailures.Should()
                .AllBeOfType<CollectionValueFilterViolationWritableProfileValidationFailure>();
        }

        [Test]
        public void It_should_exclude_all_failing_items_from_output()
        {
            var body = _result.WritableRequestBody.AsObject();
            var addresses = body["addresses"]!.AsArray();
            addresses.Should().BeEmpty();
        }

        [Test]
        public void It_should_not_emit_any_visible_collection_items()
        {
            _result.VisibleRequestCollectionItems.Should().BeEmpty();
        }
    }

    // -----------------------------------------------------------------------
    //  5. Items passing value filter
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Items_Passing_Value_Filter : WritableRequestShaperTests
    {
        private WritableRequestShapingResult _result = null!;

        [SetUp]
        public void Setup()
        {
            var shaper = BuildShaper(
                ProfileTestFixtures.BuildAddressesIncludeAllWithPhysicalFilter(),
                AddressesFixtureScopes
            );

            // Request with a Physical address (passes IncludeOnly filter)
            JsonNode requestBody = JsonNode.Parse(
                """
                {
                    "field1": "value1",
                    "addresses": [
                        {
                            "addressTypeDescriptor": "uri://ed-fi.org/AddressType#Physical",
                            "city": "Austin",
                            "stateAbbreviationDescriptor": "uri://ed-fi.org/State#TX"
                        }
                    ]
                }
                """
            )!;

            _result = shaper.Shape(requestBody);
        }

        [Test]
        public void It_should_have_no_validation_failures()
        {
            _result.ValidationFailures.Should().BeEmpty();
        }

        [Test]
        public void It_should_include_passing_item_in_output()
        {
            var body = _result.WritableRequestBody.AsObject();
            var addresses = body["addresses"]!.AsArray();
            addresses.Should().HaveCount(1);
            addresses[0]!["city"]!.GetValue<string>().Should().Be("Austin");
        }

        [Test]
        public void It_should_emit_one_visible_collection_item()
        {
            _result.VisibleRequestCollectionItems.Should().HaveCount(1);
            _result.VisibleRequestCollectionItems[0].Address.JsonScope.Should().Be("$.addresses[*]");
            _result.VisibleRequestCollectionItems[0].Creatable.Should().BeFalse();
        }
    }

    // -----------------------------------------------------------------------
    //  6. Root-level extension scope shaping
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Root_Extension_Scope : WritableRequestShaperTests
    {
        private WritableRequestShapingResult _result = null!;

        [SetUp]
        public void Setup()
        {
            var shaper = BuildShaper(
                ProfileTestFixtures.BuildExtensionProfile(),
                ProfileTestFixtures.ExtensionFixtureScopes
            );

            JsonNode requestBody = JsonNode.Parse(
                """
                {
                    "studentReference": { "studentUniqueId": "S001" },
                    "entryDate": "2024-08-01",
                    "_ext": {
                        "sample": {
                            "sampleField": "hello",
                            "hiddenField": "should be stripped"
                        }
                    },
                    "classPeriods": [
                        {
                            "classPeriodName": "Period1"
                        }
                    ]
                }
                """
            )!;

            _result = shaper.Shape(requestBody);
        }

        [Test]
        public void It_should_include_ext_in_shaped_body()
        {
            var body = _result.WritableRequestBody.AsObject();
            body.ContainsKey("_ext").Should().BeTrue();
        }

        [Test]
        public void It_should_include_visible_extension_members()
        {
            var ext = _result.WritableRequestBody["_ext"]!["sample"]!.AsObject();
            ext["sampleField"]!.GetValue<string>().Should().Be("hello");
        }

        [Test]
        public void It_should_exclude_hidden_extension_members()
        {
            var ext = _result.WritableRequestBody["_ext"]!["sample"]!.AsObject();
            ext.ContainsKey("hiddenField").Should().BeFalse();
        }

        [Test]
        public void It_should_emit_extension_scope_state_as_VisiblePresent()
        {
            _result
                .RequestScopeStates.Should()
                .Contain(s =>
                    s.Address.JsonScope == "$._ext.sample"
                    && s.Visibility == ProfileVisibilityKind.VisiblePresent
                );
        }
    }

    // -----------------------------------------------------------------------
    //  7. Extension scope within collection item
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Extension_Within_Collection_Item : WritableRequestShaperTests
    {
        private WritableRequestShapingResult _result = null!;

        [SetUp]
        public void Setup()
        {
            var shaper = BuildShaper(
                ProfileTestFixtures.BuildExtensionProfile(),
                ProfileTestFixtures.ExtensionFixtureScopes
            );

            JsonNode requestBody = JsonNode.Parse(
                """
                {
                    "studentReference": { "studentUniqueId": "S001" },
                    "entryDate": "2024-08-01",
                    "classPeriods": [
                        {
                            "classPeriodName": "Period1",
                            "_ext": {
                                "sample": {
                                    "extraField": "ext-value",
                                    "hiddenExtField": "should be stripped"
                                }
                            }
                        }
                    ]
                }
                """
            )!;

            _result = shaper.Shape(requestBody);
        }

        [Test]
        public void It_should_include_ext_in_collection_item()
        {
            var body = _result.WritableRequestBody.AsObject();
            var classPeriods = body["classPeriods"]!.AsArray();
            classPeriods.Should().HaveCount(1);
            var item = classPeriods[0]!.AsObject();
            item.ContainsKey("_ext").Should().BeTrue();
        }

        [Test]
        public void It_should_include_visible_extension_members_in_collection_item()
        {
            var item = _result.WritableRequestBody["classPeriods"]![0]!;
            var ext = item["_ext"]!["sample"]!.AsObject();
            ext["extraField"]!.GetValue<string>().Should().Be("ext-value");
        }

        [Test]
        public void It_should_exclude_hidden_extension_members_in_collection_item()
        {
            var item = _result.WritableRequestBody["classPeriods"]![0]!;
            var ext = item["_ext"]!["sample"]!.AsObject();
            ext.ContainsKey("hiddenExtField").Should().BeFalse();
        }

        [Test]
        public void It_should_emit_collection_ext_scope_state_as_VisiblePresent()
        {
            _result
                .RequestScopeStates.Should()
                .Contain(s =>
                    s.Address.JsonScope == "$.classPeriods[*]._ext.sample"
                    && s.Visibility == ProfileVisibilityKind.VisiblePresent
                );
        }
    }

    // -----------------------------------------------------------------------
    //  8. Nested non-collection scope inside collection does not throw when
    //     collection is absent (regression test for EmitMissingScopeStates)
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Absent_Collection_With_Nested_Non_Collection_Scope : WritableRequestShaperTests
    {
        private WritableRequestShapingResult _result = null!;

        [SetUp]
        public void Setup()
        {
            var shaper = BuildShaper(
                ProfileTestFixtures.BuildIncludeAllProfile(),
                ProfileTestFixtures.NestedNonCollectionInsideCollectionScopes
            );

            // Request body does not include the addresses collection at all
            JsonNode requestBody = JsonNode.Parse(
                """
                {
                    "field1": "value1"
                }
                """
            )!;

            _result = shaper.Shape(requestBody);
        }

        [Test]
        public void It_should_not_throw()
        {
            // The fact that Setup completed without throwing is the assertion.
            // EmitMissingScopeStates must skip $.addresses[*].period since it
            // has collection ancestors and no ancestor context is available.
            _result.Should().NotBeNull();
        }

        [Test]
        public void It_should_not_emit_scope_state_for_nested_non_collection_inside_collection()
        {
            _result
                .RequestScopeStates.Should()
                .NotContain(s => s.Address.JsonScope == "$.addresses[*].period");
        }

        [Test]
        public void It_should_emit_root_scope_state()
        {
            _result
                .RequestScopeStates.Should()
                .Contain(s =>
                    s.Address.JsonScope == "$" && s.Visibility == ProfileVisibilityKind.VisiblePresent
                );
        }
    }

    // -----------------------------------------------------------------------
    //  9. Collection inside extension scope
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Collection_Inside_Extension_Scope : WritableRequestShaperTests
    {
        private WritableRequestShapingResult _result = null!;

        [SetUp]
        public void Setup()
        {
            var shaper = BuildShaper(
                ProfileTestFixtures.BuildExtensionWithCollectionProfile(),
                ProfileTestFixtures.ExtensionWithCollectionFixtureScopes
            );

            JsonNode requestBody = JsonNode.Parse(
                """
                {
                    "studentReference": { "studentUniqueId": "S001" },
                    "entryDate": "2024-08-01",
                    "_ext": {
                        "sample": {
                            "sampleField": "hello",
                            "extActivities": [
                                {
                                    "activityName": "Activity1",
                                    "activityDescription": "should be stripped"
                                }
                            ]
                        }
                    }
                }
                """
            )!;

            _result = shaper.Shape(requestBody);
        }

        [Test]
        public void It_should_include_extension_collection_in_shaped_body()
        {
            var ext = _result.WritableRequestBody["_ext"]!["sample"]!.AsObject();
            ext.ContainsKey("extActivities").Should().BeTrue();
            ext["extActivities"]!.AsArray().Should().HaveCount(1);
        }

        [Test]
        public void It_should_filter_extension_collection_item_members()
        {
            var item = _result.WritableRequestBody["_ext"]!["sample"]!["extActivities"]![0]!.AsObject();
            item["activityName"]!.GetValue<string>().Should().Be("Activity1");
            item.ContainsKey("activityDescription").Should().BeFalse();
        }

        [Test]
        public void It_should_emit_visible_collection_item_for_extension_collection()
        {
            _result.VisibleRequestCollectionItems.Should().HaveCount(1);
            _result
                .VisibleRequestCollectionItems[0]
                .Address.JsonScope.Should()
                .Be("$._ext.sample.extActivities[*]");
        }

        [Test]
        public void It_should_emit_extension_scope_state()
        {
            _result
                .RequestScopeStates.Should()
                .Contain(s =>
                    s.Address.JsonScope == "$._ext.sample"
                    && s.Visibility == ProfileVisibilityKind.VisiblePresent
                );
        }
    }

    // -----------------------------------------------------------------------
    //  10. Hidden non-collection scope emits Hidden RequestScopeState
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Hidden_Non_Collection_Scope : WritableRequestShaperTests
    {
        private WritableRequestShapingResult _result = null!;

        [SetUp]
        public void Setup()
        {
            // IncludeOnly profile that does NOT include calendarReference → Hidden
            var profile = new ContentTypeDefinition(
                MemberSelection: MemberSelection.IncludeOnly,
                Properties:
                [
                    new PropertyRule("studentReference"),
                    new PropertyRule("schoolReference"),
                    new PropertyRule("entryDate"),
                ],
                Objects: [],
                Collections:
                [
                    new CollectionRule(
                        Name: "classPeriods",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: [new PropertyRule("classPeriodName")],
                        NestedObjects: null,
                        NestedCollections: null,
                        Extensions: null,
                        ItemFilter: null
                    ),
                ],
                Extensions: []
            );

            var shaper = BuildShaper(profile, SharedFixtureScopes);

            JsonNode requestBody = JsonNode.Parse(
                """
                {
                    "studentReference": { "studentUniqueId": "S001" },
                    "schoolReference": { "schoolId": 100 },
                    "entryDate": "2024-08-01",
                    "calendarReference": {
                        "calendarCode": "2024-01",
                        "calendarTypeDescriptor": "uri://ed-fi.org/CalendarType#IEP"
                    },
                    "classPeriods": [
                        { "classPeriodName": "Period1" }
                    ]
                }
                """
            )!;

            _result = shaper.Shape(requestBody);
        }

        [Test]
        public void It_should_emit_hidden_scope_state_for_calendarReference()
        {
            _result
                .RequestScopeStates.Should()
                .Contain(s =>
                    s.Address.JsonScope == "$.calendarReference"
                    && s.Visibility == ProfileVisibilityKind.Hidden
                );
        }

        [Test]
        public void It_should_not_include_calendarReference_in_shaped_body()
        {
            var body = _result.WritableRequestBody.AsObject();
            body.ContainsKey("calendarReference").Should().BeFalse();
        }

        [Test]
        public void It_should_not_emit_validation_failure_for_hidden_submitted_scope()
        {
            // A hidden submitted non-collection scope is accepted and
            // stripped, not reported as a ForbiddenSubmittedData failure. The
            // Hidden scope state above lets the backend preserve stored values.
            _result.ValidationFailures.Should().BeEmpty();
        }
    }

    // -----------------------------------------------------------------------
    //  11. Recursive shaping of nested non-collection scope inside non-collection scope
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Nested_NonCollection_Inside_NonCollection_Scope : WritableRequestShaperTests
    {
        private WritableRequestShapingResult _result = null!;

        [SetUp]
        public void Setup()
        {
            var shaper = BuildShaper(
                ProfileTestFixtures.BuildNestedNonCollectionProfile(),
                ProfileTestFixtures.NestedNonCollectionInNonCollectionScopes
            );

            JsonNode requestBody = JsonNode.Parse(
                """
                {
                    "field1": "value1",
                    "parentObject": {
                        "parentField": "pValue",
                        "sharedField": "should-be-hidden",
                        "nestedCommonType": {
                            "nestedField": "nValue",
                            "hiddenNestedField": "should-be-hidden"
                        }
                    }
                }
                """
            )!;

            _result = shaper.Shape(requestBody);
        }

        [Test]
        public void It_should_include_nested_common_type_in_shaped_body()
        {
            var parent = _result.WritableRequestBody["parentObject"]!.AsObject();
            parent.ContainsKey("nestedCommonType").Should().BeTrue();
        }

        [Test]
        public void It_should_include_visible_nested_members()
        {
            var nested = _result.WritableRequestBody["parentObject"]!["nestedCommonType"]!.AsObject();
            nested["nestedField"]!.GetValue<string>().Should().Be("nValue");
        }

        [Test]
        public void It_should_exclude_hidden_nested_members()
        {
            var nested = _result.WritableRequestBody["parentObject"]!["nestedCommonType"]!.AsObject();
            nested.ContainsKey("hiddenNestedField").Should().BeFalse();
        }

        [Test]
        public void It_should_exclude_hidden_parent_members()
        {
            var parent = _result.WritableRequestBody["parentObject"]!.AsObject();
            parent.ContainsKey("sharedField").Should().BeFalse();
        }

        [Test]
        public void It_should_emit_scope_state_for_nested_common_type()
        {
            _result
                .RequestScopeStates.Should()
                .Contain(s =>
                    s.Address.JsonScope == "$.parentObject.nestedCommonType"
                    && s.Visibility == ProfileVisibilityKind.VisiblePresent
                );
        }

        [Test]
        public void It_should_emit_scope_state_for_parent_object()
        {
            _result
                .RequestScopeStates.Should()
                .Contain(s =>
                    s.Address.JsonScope == "$.parentObject"
                    && s.Visibility == ProfileVisibilityKind.VisiblePresent
                );
        }
    }

    // -----------------------------------------------------------------------
    //  12. Absent nested non-collection scope inside non-collection scope
    //      emits VisibleAbsent state
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Absent_Nested_NonCollection_Inside_Present_NonCollection : WritableRequestShaperTests
    {
        private WritableRequestShapingResult _result = null!;

        [SetUp]
        public void Setup()
        {
            var shaper = BuildShaper(
                ProfileTestFixtures.BuildNestedNonCollectionProfile(),
                ProfileTestFixtures.NestedNonCollectionInNonCollectionScopes
            );

            // parentObject is present but nestedCommonType is absent
            JsonNode requestBody = JsonNode.Parse(
                """
                {
                    "field1": "value1",
                    "parentObject": {
                        "parentField": "pValue"
                    }
                }
                """
            )!;

            _result = shaper.Shape(requestBody);
        }

        [Test]
        public void It_should_emit_VisibleAbsent_for_nested_common_type()
        {
            _result
                .RequestScopeStates.Should()
                .Contain(s =>
                    s.Address.JsonScope == "$.parentObject.nestedCommonType"
                    && s.Visibility == ProfileVisibilityKind.VisibleAbsent
                );
        }

        [Test]
        public void It_should_emit_VisiblePresent_for_parent_object()
        {
            _result
                .RequestScopeStates.Should()
                .Contain(s =>
                    s.Address.JsonScope == "$.parentObject"
                    && s.Visibility == ProfileVisibilityKind.VisiblePresent
                );
        }
    }

    // -----------------------------------------------------------------------
    //  13. Absent nested non-collection scope inside a present collection item
    //      emits VisibleAbsent state per item (Finding 3)
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Present_Collection_Item_With_Absent_Nested_Scope : WritableRequestShaperTests
    {
        private WritableRequestShapingResult _result = null!;

        [SetUp]
        public void Setup()
        {
            var shaper = BuildShaper(
                ProfileTestFixtures.BuildIncludeAllProfile(),
                ProfileTestFixtures.NestedNonCollectionInsideCollectionScopes
            );

            // Two address items: first has period, second does not
            JsonNode requestBody = JsonNode.Parse(
                """
                {
                    "field1": "value1",
                    "addresses": [
                        {
                            "addressTypeDescriptor": "Physical",
                            "city": "Austin",
                            "period": {
                                "beginDate": "2024-01-01",
                                "endDate": "2024-12-31"
                            }
                        },
                        {
                            "addressTypeDescriptor": "Mailing",
                            "city": "Houston"
                        }
                    ]
                }
                """
            )!;

            _result = shaper.Shape(requestBody);
        }

        [Test]
        public void It_should_emit_VisiblePresent_for_first_item_period()
        {
            _result
                .RequestScopeStates.Should()
                .Contain(s =>
                    s.Address.JsonScope == "$.addresses[*].period"
                    && s.Visibility == ProfileVisibilityKind.VisiblePresent
                );
        }

        [Test]
        public void It_should_emit_VisibleAbsent_for_second_item_period()
        {
            // There should be two scope states for $.addresses[*].period:
            // one VisiblePresent (first item) and one VisibleAbsent (second item)
            var periodStates = _result
                .RequestScopeStates.Where(s => s.Address.JsonScope == "$.addresses[*].period")
                .ToList();

            periodStates.Should().HaveCount(2);
            periodStates.Should().Contain(s => s.Visibility == ProfileVisibilityKind.VisiblePresent);
            periodStates.Should().Contain(s => s.Visibility == ProfileVisibilityKind.VisibleAbsent);
        }

        [Test]
        public void It_should_include_period_in_first_item_shaped_body()
        {
            var firstItem = _result.WritableRequestBody["addresses"]![0]!.AsObject();
            firstItem.ContainsKey("period").Should().BeTrue();
            firstItem["period"]!["beginDate"]!.GetValue<string>().Should().Be("2024-01-01");
        }

        [Test]
        public void It_should_not_include_period_in_second_item_shaped_body()
        {
            var secondItem = _result.WritableRequestBody["addresses"]![1]!.AsObject();
            secondItem.ContainsKey("period").Should().BeFalse();
        }
    }

    // -----------------------------------------------------------------------
    //  14. Absent extension scope inside a present collection item
    //      emits VisibleAbsent state
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Present_Collection_Item_Without_Extension : WritableRequestShaperTests
    {
        private WritableRequestShapingResult _result = null!;

        [SetUp]
        public void Setup()
        {
            var shaper = BuildShaper(
                ProfileTestFixtures.BuildExtensionProfile(),
                ProfileTestFixtures.ExtensionFixtureScopes
            );

            // Collection item present but _ext is absent
            JsonNode requestBody = JsonNode.Parse(
                """
                {
                    "studentReference": { "studentUniqueId": "S001" },
                    "entryDate": "2024-08-01",
                    "_ext": {
                        "sample": { "sampleField": "hello" }
                    },
                    "classPeriods": [
                        { "classPeriodName": "Period1" }
                    ]
                }
                """
            )!;

            _result = shaper.Shape(requestBody);
        }

        [Test]
        public void It_should_emit_VisibleAbsent_for_collection_item_ext_scope()
        {
            _result
                .RequestScopeStates.Should()
                .Contain(s =>
                    s.Address.JsonScope == "$.classPeriods[*]._ext.sample"
                    && s.Visibility == ProfileVisibilityKind.VisibleAbsent
                );
        }

        [Test]
        public void It_should_emit_VisiblePresent_for_root_ext_scope()
        {
            _result
                .RequestScopeStates.Should()
                .Contain(s =>
                    s.Address.JsonScope == "$._ext.sample"
                    && s.Visibility == ProfileVisibilityKind.VisiblePresent
                );
        }
    }

    // -----------------------------------------------------------------------
    //  15. ExcludeOnly filter mode
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_ExcludeOnly_Profile : WritableRequestShaperTests
    {
        private WritableRequestShapingResult _result = null!;

        [SetUp]
        public void Setup()
        {
            // ExcludeOnly root that explicitly excludes entryTypeDescriptor
            var profile = new ContentTypeDefinition(
                MemberSelection: MemberSelection.ExcludeOnly,
                Properties: [new PropertyRule("entryTypeDescriptor")],
                Objects: [],
                Collections: [],
                Extensions: []
            );

            var shaper = BuildShaper(profile, SharedFixtureScopes);

            JsonNode requestBody = JsonNode.Parse(
                """
                {
                    "studentReference": { "studentUniqueId": "S001" },
                    "schoolReference": { "schoolId": 100 },
                    "entryDate": "2024-08-01",
                    "entryTypeDescriptor": "uri://ed-fi.org/EntryType#Original",
                    "calendarReference": {
                        "calendarCode": "2024-01",
                        "calendarTypeDescriptor": "uri://ed-fi.org/CalendarType#IEP"
                    },
                    "classPeriods": [
                        {
                            "classPeriodName": "Period1",
                            "officialAttendancePeriod": true
                        }
                    ]
                }
                """
            )!;

            _result = shaper.Shape(requestBody);
        }

        [Test]
        public void It_should_exclude_explicitly_excluded_root_members()
        {
            var body = _result.WritableRequestBody.AsObject();
            body.ContainsKey("entryTypeDescriptor").Should().BeFalse();
        }

        [Test]
        public void It_should_include_non_excluded_root_members()
        {
            var body = _result.WritableRequestBody.AsObject();
            body["studentReference"].Should().NotBeNull();
            body["schoolReference"].Should().NotBeNull();
            body["entryDate"].Should().NotBeNull();
        }

        [Test]
        public void It_should_include_child_scopes_not_in_exclude_list()
        {
            var body = _result.WritableRequestBody.AsObject();
            body["calendarReference"].Should().NotBeNull();
            body["classPeriods"].Should().NotBeNull();
        }

        [Test]
        public void It_should_include_all_members_in_implicitly_visible_collection()
        {
            var body = _result.WritableRequestBody.AsObject();
            var item = body["classPeriods"]![0]!.AsObject();
            item["classPeriodName"].Should().NotBeNull();
            item["officialAttendancePeriod"].Should().NotBeNull();
        }

        [Test]
        public void It_should_not_emit_validation_failure_for_excluded_submitted_scalar()
        {
            // An ExcludeOnly-hidden submitted scalar is accepted and
            // stripped, not reported as a ForbiddenSubmittedData failure.
            _result.ValidationFailures.Should().BeEmpty();
        }
    }

    // -----------------------------------------------------------------------
    //  16. Hidden collection submitted — accepted and stripped, no failure
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Hidden_Collection_Submitted : WritableRequestShaperTests
    {
        private WritableRequestShapingResult _result = null!;

        [SetUp]
        public void Setup()
        {
            // IncludeOnly profile that does NOT include classPeriods → Hidden
            var profile = new ContentTypeDefinition(
                MemberSelection: MemberSelection.IncludeOnly,
                Properties:
                [
                    new PropertyRule("studentReference"),
                    new PropertyRule("schoolReference"),
                    new PropertyRule("entryDate"),
                ],
                Objects:
                [
                    new ObjectRule(
                        Name: "calendarReference",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties:
                        [
                            new PropertyRule("calendarCode"),
                            new PropertyRule("calendarTypeDescriptor"),
                        ],
                        NestedObjects: null,
                        Collections: null,
                        Extensions: null
                    ),
                ],
                Collections: [],
                Extensions: []
            );

            var shaper = BuildShaper(profile, SharedFixtureScopes);

            JsonNode requestBody = JsonNode.Parse(
                """
                {
                    "studentReference": { "studentUniqueId": "S001" },
                    "schoolReference": { "schoolId": 100 },
                    "entryDate": "2024-08-01",
                    "calendarReference": {
                        "calendarCode": "2024-01",
                        "calendarTypeDescriptor": "uri://ed-fi.org/CalendarType#IEP"
                    },
                    "classPeriods": [
                        { "classPeriodName": "Period1" }
                    ]
                }
                """
            )!;

            _result = shaper.Shape(requestBody);
        }

        [Test]
        public void It_should_not_emit_validation_failure_for_hidden_submitted_collection()
        {
            // A hidden submitted collection is accepted and stripped,
            // not reported as a ForbiddenSubmittedData failure.
            _result.ValidationFailures.Should().BeEmpty();
        }

        [Test]
        public void It_should_not_include_classPeriods_in_shaped_body()
        {
            var body = _result.WritableRequestBody.AsObject();
            body.ContainsKey("classPeriods").Should().BeFalse();
        }
    }

    // -----------------------------------------------------------------------
    //  17. Hidden member NOT submitted — no failure expected
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Hidden_Member_Not_Submitted : WritableRequestShaperTests
    {
        private WritableRequestShapingResult _result = null!;

        [SetUp]
        public void Setup()
        {
            // IncludeOnly profile that hides entryTypeDescriptor
            // Request body does NOT include entryTypeDescriptor
            var shaper = BuildShaper(BuildIncludeOnlyProfile(), SharedFixtureScopes);

            JsonNode requestBody = JsonNode.Parse(
                """
                {
                    "studentReference": { "studentUniqueId": "S001" },
                    "schoolReference": { "schoolId": 100 },
                    "entryDate": "2024-08-01",
                    "calendarReference": {
                        "calendarCode": "2024-01",
                        "calendarTypeDescriptor": "uri://ed-fi.org/CalendarType#IEP"
                    },
                    "classPeriods": [
                        { "classPeriodName": "Period1" }
                    ]
                }
                """
            )!;

            _result = shaper.Shape(requestBody);
        }

        [Test]
        public void It_should_not_emit_forbidden_data_failure_for_absent_hidden_member()
        {
            _result
                .ValidationFailures.OfType<ForbiddenSubmittedDataWritableProfileValidationFailure>()
                .Should()
                .BeEmpty();
        }
    }

    // -----------------------------------------------------------------------
    //  18. Hidden scalar member submitted with null value — accepted and stripped
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Hidden_Scalar_Member_Submitted_With_Null_Value : WritableRequestShaperTests
    {
        private WritableRequestShapingResult _result = null!;

        [SetUp]
        public void Setup()
        {
            // IncludeOnly profile that does NOT include entryTypeDescriptor → Hidden
            var shaper = BuildShaper(BuildIncludeOnlyProfile(), SharedFixtureScopes);

            JsonNode requestBody = JsonNode.Parse(
                """
                {
                    "studentReference": { "studentUniqueId": "S001" },
                    "schoolReference": { "schoolId": 100 },
                    "entryDate": "2024-08-01",
                    "entryTypeDescriptor": null,
                    "calendarReference": {
                        "calendarCode": "2024-01",
                        "calendarTypeDescriptor": "uri://ed-fi.org/CalendarType#IEP"
                    },
                    "classPeriods": [
                        { "classPeriodName": "Period1" }
                    ]
                }
                """
            )!;

            _result = shaper.Shape(requestBody);
        }

        [Test]
        public void It_should_not_emit_validation_failure_for_hidden_scalar_submitted_with_null()
        {
            // A hidden scalar submitted with a null value is accepted
            // and stripped, not reported as a ForbiddenSubmittedData failure.
            _result.ValidationFailures.Should().BeEmpty();
            _result.WritableRequestBody.AsObject().ContainsKey("entryTypeDescriptor").Should().BeFalse();
        }
    }

    // -----------------------------------------------------------------------
    //  19. Hidden non-collection scope submitted with null value — accepted and stripped
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Hidden_Non_Collection_Scope_Submitted_With_Null_Value : WritableRequestShaperTests
    {
        private WritableRequestShapingResult _result = null!;

        [SetUp]
        public void Setup()
        {
            // IncludeOnly profile that does NOT include calendarReference → Hidden
            var profile = new ContentTypeDefinition(
                MemberSelection: MemberSelection.IncludeOnly,
                Properties:
                [
                    new PropertyRule("studentReference"),
                    new PropertyRule("schoolReference"),
                    new PropertyRule("entryDate"),
                ],
                Objects: [],
                Collections:
                [
                    new CollectionRule(
                        Name: "classPeriods",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: [new PropertyRule("classPeriodName")],
                        NestedObjects: null,
                        NestedCollections: null,
                        Extensions: null,
                        ItemFilter: null
                    ),
                ],
                Extensions: []
            );

            var shaper = BuildShaper(profile, SharedFixtureScopes);

            JsonNode requestBody = JsonNode.Parse(
                """
                {
                    "studentReference": { "studentUniqueId": "S001" },
                    "schoolReference": { "schoolId": 100 },
                    "entryDate": "2024-08-01",
                    "calendarReference": null,
                    "classPeriods": [
                        { "classPeriodName": "Period1" }
                    ]
                }
                """
            )!;

            _result = shaper.Shape(requestBody);
        }

        [Test]
        public void It_should_not_emit_validation_failure_for_hidden_scope_submitted_with_null()
        {
            // A hidden non-collection scope submitted with a null value
            // is accepted and stripped, not reported as a failure.
            _result.ValidationFailures.Should().BeEmpty();
        }
    }

    // -----------------------------------------------------------------------
    //  20. Hidden collection submitted with null value — accepted and stripped
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Hidden_Collection_Submitted_With_Null_Value : WritableRequestShaperTests
    {
        private WritableRequestShapingResult _result = null!;

        [SetUp]
        public void Setup()
        {
            // IncludeOnly profile that does NOT include classPeriods → Hidden
            var profile = new ContentTypeDefinition(
                MemberSelection: MemberSelection.IncludeOnly,
                Properties:
                [
                    new PropertyRule("studentReference"),
                    new PropertyRule("schoolReference"),
                    new PropertyRule("entryDate"),
                ],
                Objects:
                [
                    new ObjectRule(
                        Name: "calendarReference",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties:
                        [
                            new PropertyRule("calendarCode"),
                            new PropertyRule("calendarTypeDescriptor"),
                        ],
                        NestedObjects: null,
                        Collections: null,
                        Extensions: null
                    ),
                ],
                Collections: [],
                Extensions: []
            );

            var shaper = BuildShaper(profile, SharedFixtureScopes);

            JsonNode requestBody = JsonNode.Parse(
                """
                {
                    "studentReference": { "studentUniqueId": "S001" },
                    "schoolReference": { "schoolId": 100 },
                    "entryDate": "2024-08-01",
                    "calendarReference": {
                        "calendarCode": "2024-01",
                        "calendarTypeDescriptor": "uri://ed-fi.org/CalendarType#IEP"
                    },
                    "classPeriods": null
                }
                """
            )!;

            _result = shaper.Shape(requestBody);
        }

        [Test]
        public void It_should_not_emit_validation_failure_for_hidden_collection_submitted_with_null()
        {
            // A hidden collection submitted with a null value is
            // accepted and stripped, not reported as a failure.
            _result.ValidationFailures.Should().BeEmpty();
        }
    }

    // -----------------------------------------------------------------------
    //  21. Hidden extension scope submitted — accepted and stripped, no failure
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Hidden_Extension_Scope_Submitted : WritableRequestShaperTests
    {
        private WritableRequestShapingResult _result = null!;

        [SetUp]
        public void Setup()
        {
            // IncludeOnly profile that does NOT include the "sample" extension →
            // $._ext.sample is Hidden even though it is a known scope.
            var profile = new ContentTypeDefinition(
                MemberSelection: MemberSelection.IncludeOnly,
                Properties: [new PropertyRule("studentReference"), new PropertyRule("entryDate")],
                Objects: [],
                Collections:
                [
                    new CollectionRule(
                        Name: "classPeriods",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: [new PropertyRule("classPeriodName")],
                        NestedObjects: null,
                        NestedCollections: null,
                        Extensions: null,
                        ItemFilter: null
                    ),
                ],
                Extensions: []
            );

            var shaper = BuildShaper(profile, ProfileTestFixtures.ExtensionFixtureScopes);

            JsonNode requestBody = JsonNode.Parse(
                """
                {
                    "studentReference": { "studentUniqueId": "S001" },
                    "entryDate": "2024-08-01",
                    "_ext": {
                        "sample": { "sampleField": "should be stripped" }
                    },
                    "classPeriods": [
                        { "classPeriodName": "Period1" }
                    ]
                }
                """
            )!;

            _result = shaper.Shape(requestBody);
        }

        [Test]
        public void It_should_not_emit_validation_failure_for_hidden_submitted_extension_scope()
        {
            // A hidden submitted extension scope is accepted and
            // stripped, not reported as a ForbiddenSubmittedData failure.
            _result.ValidationFailures.Should().BeEmpty();
        }

        [Test]
        public void It_should_not_include_hidden_extension_scope_in_shaped_body()
        {
            var body = _result.WritableRequestBody.AsObject();
            body.ContainsKey("_ext").Should().BeFalse();
        }

        [Test]
        public void It_should_emit_hidden_scope_state_for_extension_scope()
        {
            // The Hidden scope state lets the backend preserve stored extension
            // data during PUT merge.
            _result
                .RequestScopeStates.Should()
                .Contain(s =>
                    s.Address.JsonScope == "$._ext.sample" && s.Visibility == ProfileVisibilityKind.Hidden
                );
        }
    }

    // -----------------------------------------------------------------------
    //  22. IncludeOnly profile omitting identity references preserves the
    //      minimum identity surface (Calendar case)
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_IncludeOnly_Profile_Omitting_Identity_References : WritableRequestShaperTests
    {
        private WritableRequestShapingResult _result = null!;

        [SetUp]
        public void Setup()
        {
            // Calendar IncludeOnly profile lists calendarCode, calendarTypeDescriptor,
            // and gradeLevels. schoolReference and schoolYearTypeReference are NOT
            // listed but carry resource identity, so they must be implicitly preserved.
            var profile = new ContentTypeDefinition(
                MemberSelection: MemberSelection.IncludeOnly,
                Properties: [new PropertyRule("calendarCode"), new PropertyRule("calendarTypeDescriptor")],
                Objects: [],
                Collections:
                [
                    new CollectionRule(
                        Name: "gradeLevels",
                        MemberSelection: MemberSelection.IncludeAll,
                        LogicalSchema: null,
                        Properties: null,
                        NestedObjects: null,
                        NestedCollections: null,
                        Extensions: null,
                        ItemFilter: null
                    ),
                ],
                Extensions: []
            );

            var shaper = BuildShaper(profile, CalendarFixtureScopes, CalendarIdentityJsonPaths);

            JsonNode requestBody = JsonNode.Parse(
                """
                {
                    "calendarCode": "CAL-1",
                    "calendarTypeDescriptor": "uri://ed-fi.org/CalendarType#Student Specific",
                    "schoolReference": {
                        "schoolId": 255901107,
                        "link": { "rel": "School", "href": "/ed-fi/schools/abc" }
                    },
                    "schoolYearTypeReference": { "schoolYear": 2029 },
                    "gradeLevels": []
                }
                """
            )!;

            _result = shaper.Shape(requestBody);
        }

        [Test]
        public void It_should_not_emit_validation_failures()
        {
            _result.ValidationFailures.Should().BeEmpty();
        }

        [Test]
        public void It_should_preserve_nested_schoolReference_identity_leaf()
        {
            var schoolReference = _result.WritableRequestBody["schoolReference"]!.AsObject();
            schoolReference["schoolId"]!.GetValue<int>().Should().Be(255901107);
        }

        [Test]
        public void It_should_preserve_nested_schoolYearTypeReference_identity_leaf()
        {
            var schoolYearTypeReference = _result.WritableRequestBody["schoolYearTypeReference"]!.AsObject();
            schoolYearTypeReference["schoolYear"]!.GetValue<int>().Should().Be(2029);
        }

        [Test]
        public void It_should_preserve_only_the_minimum_identity_surface_of_the_reference()
        {
            // Only the identity leaf is preserved, so the non-identity "link" member
            // of the hidden reference is dropped.
            var schoolReference = _result.WritableRequestBody["schoolReference"]!.AsObject();
            schoolReference.ContainsKey("link").Should().BeFalse();
            schoolReference.Should().ContainSingle();
        }

        [Test]
        public void It_should_include_the_visible_members()
        {
            var body = _result.WritableRequestBody.AsObject();
            body["calendarCode"]!.GetValue<string>().Should().Be("CAL-1");
            body.ContainsKey("calendarTypeDescriptor").Should().BeTrue();
        }
    }

    // -----------------------------------------------------------------------
    //  23. ExcludeOnly profile cannot effectively exclude identity references
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_ExcludeOnly_Profile_Excluding_Identity_Reference : WritableRequestShaperTests
    {
        private WritableRequestShapingResult _result = null!;

        [SetUp]
        public void Setup()
        {
            // ExcludeOnly profile that explicitly excludes schoolReference. Because
            // schoolReference carries resource identity, it cannot be effectively
            // excluded and its identity leaf must still be preserved.
            var profile = new ContentTypeDefinition(
                MemberSelection: MemberSelection.ExcludeOnly,
                Properties: [new PropertyRule("schoolReference")],
                Objects: [],
                Collections: [],
                Extensions: []
            );

            var shaper = BuildShaper(profile, CalendarFixtureScopes, CalendarIdentityJsonPaths);

            JsonNode requestBody = JsonNode.Parse(
                """
                {
                    "calendarCode": "CAL-2",
                    "calendarTypeDescriptor": "uri://ed-fi.org/CalendarType#Student Specific",
                    "schoolReference": { "schoolId": 255901107 },
                    "schoolYearTypeReference": { "schoolYear": 2029 },
                    "gradeLevels": []
                }
                """
            )!;

            _result = shaper.Shape(requestBody);
        }

        [Test]
        public void It_should_not_emit_validation_failures()
        {
            _result.ValidationFailures.Should().BeEmpty();
        }

        [Test]
        public void It_should_preserve_the_excluded_identity_reference_leaf()
        {
            var schoolReference = _result.WritableRequestBody["schoolReference"]!.AsObject();
            schoolReference["schoolId"]!.GetValue<int>().Should().Be(255901107);
        }
    }

    // -----------------------------------------------------------------------
    //  23b. ExcludeOnly profile listing an identity reference as an <Object>:
    //       the reference carries resource identity, so it stays visible
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_ExcludeOnly_Profile_Listing_An_Identity_Reference_As_An_Object
        : WritableRequestShaperTests
    {
        private WritableRequestShapingResult _result = null!;

        [SetUp]
        public void Setup()
        {
            // The listed object makes $.schoolReference an inlined scope, as the write
            // middleware's scope discovery does.
            var profile = new ContentTypeDefinition(
                MemberSelection: MemberSelection.ExcludeOnly,
                Properties: [],
                Objects:
                [
                    new ObjectRule(
                        Name: "schoolReference",
                        MemberSelection: MemberSelection.IncludeAll,
                        LogicalSchema: null,
                        Properties: null,
                        NestedObjects: null,
                        Collections: null,
                        Extensions: null
                    ),
                ],
                Collections: [],
                Extensions: []
            );

            IReadOnlyList<CompiledScopeDescriptor> scopes =
            [
                .. CalendarFixtureScopes,
                new(
                    JsonScope: "$.schoolReference",
                    ScopeKind: ScopeKind.NonCollection,
                    ImmediateParentJsonScope: "$",
                    CollectionAncestorsInOrder: [],
                    SemanticIdentityRelativePathsInOrder: [],
                    CanonicalScopeRelativeMemberPaths: ["schoolId"]
                ),
            ];

            var shaper = BuildShaper(profile, scopes, CalendarIdentityJsonPaths);

            JsonNode requestBody = JsonNode.Parse(
                """
                {
                    "calendarCode": "CAL-4",
                    "calendarTypeDescriptor": "uri://ed-fi.org/CalendarType#Student Specific",
                    "schoolReference": { "schoolId": 255901107 },
                    "schoolYearTypeReference": { "schoolYear": 2029 }
                }
                """
            )!;

            _result = shaper.Shape(requestBody);
        }

        [Test]
        public void It_keeps_the_identity_reference_in_the_shaped_body()
        {
            _result.WritableRequestBody["schoolReference"]!["schoolId"]!
                .GetValue<int>()
                .Should()
                .Be(255901107);
        }

        [Test]
        public void It_reports_the_identity_reference_scope_as_visible()
        {
            _result
                .RequestScopeStates.Should()
                .ContainSingle(s => s.Address.JsonScope == "$.schoolReference")
                .Which.Visibility.Should()
                .Be(ProfileVisibilityKind.VisiblePresent);
        }
    }

    // -----------------------------------------------------------------------
    //  24. Hidden non-identity reference is still stripped (no identity path
    //      covers it), confirming identity preservation is narrow
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Hidden_Non_Identity_Reference : WritableRequestShaperTests
    {
        private WritableRequestShapingResult _result = null!;

        [SetUp]
        public void Setup()
        {
            // IncludeOnly profile listing only calendarCode. schoolReference is hidden
            // and, with no identity path covering it, must be stripped entirely.
            var profile = new ContentTypeDefinition(
                MemberSelection: MemberSelection.IncludeOnly,
                Properties: [new PropertyRule("calendarCode")],
                Objects: [],
                Collections: [],
                Extensions: []
            );

            // Identity paths do NOT include schoolReference.
            var shaper = BuildShaper(profile, CalendarFixtureScopes, ["$.calendarCode"]);

            JsonNode requestBody = JsonNode.Parse(
                """
                {
                    "calendarCode": "CAL-3",
                    "schoolReference": { "schoolId": 255901107 }
                }
                """
            )!;

            _result = shaper.Shape(requestBody);
        }

        [Test]
        public void It_should_strip_the_hidden_non_identity_reference()
        {
            _result.WritableRequestBody.AsObject().ContainsKey("schoolReference").Should().BeFalse();
        }

        [Test]
        public void It_should_not_emit_validation_failures()
        {
            _result.ValidationFailures.Should().BeEmpty();
        }
    }
}
