// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Core.Profile;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Profile;

public abstract class ProfileTreeNavigatorTests
{
    // -----------------------------------------------------------------------
    //  Shared profile fixtures
    // -----------------------------------------------------------------------

    /// <summary>
    /// Builds a ContentTypeDefinition for the shared StudentSchoolAssociation-like
    /// profile with IncludeOnly at root, an ObjectRule for calendarReference, a
    /// CollectionRule for classPeriods (with nested meetingTimes), and an
    /// ExtensionRule for the "sample" extension.
    /// </summary>
    protected static ContentTypeDefinition BuildSharedIncludeOnlyProfile() =>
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
                    Properties:
                    [
                        new PropertyRule("classPeriodName"),
                        new PropertyRule("officialAttendancePeriod"),
                    ],
                    NestedObjects: null,
                    NestedCollections:
                    [
                        new CollectionRule(
                            Name: "meetingTimes",
                            MemberSelection: MemberSelection.IncludeOnly,
                            LogicalSchema: null,
                            Properties: [new PropertyRule("startTime"), new PropertyRule("endTime")],
                            NestedObjects: null,
                            NestedCollections: null,
                            Extensions: null,
                            ItemFilter: null
                        ),
                    ],
                    Extensions: null,
                    ItemFilter: null
                ),
            ],
            Extensions:
            [
                new ExtensionRule(
                    Name: "sample",
                    MemberSelection: MemberSelection.IncludeOnly,
                    LogicalSchema: null,
                    Properties: [new PropertyRule("sampleField")],
                    Objects: null,
                    Collections:
                    [
                        new CollectionRule(
                            Name: "extActivities",
                            MemberSelection: MemberSelection.IncludeOnly,
                            LogicalSchema: null,
                            Properties:
                            [
                                new PropertyRule("activityName"),
                                new PropertyRule("activityDescription"),
                            ],
                            NestedObjects: null,
                            NestedCollections: null,
                            Extensions: null,
                            ItemFilter: null
                        ),
                    ]
                ),
            ]
        );

    protected static ContentTypeDefinition BuildIncludeAllProfile() =>
        ProfileTestFixtures.BuildIncludeAllProfile();

    // -----------------------------------------------------------------------
    //  Given_Root_Scope
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Root_Scope : ProfileTreeNavigatorTests
    {
        private ProfileTreeNode? _result;
        private ContentTypeDefinition _writeContent = null!;

        [SetUp]
        public void Setup()
        {
            _writeContent = BuildSharedIncludeOnlyProfile();
            var navigator = new ProfileTreeNavigator(_writeContent);
            _result = navigator.Navigate("$");
        }

        [Test]
        public void It_should_return_a_non_null_node()
        {
            _result.Should().NotBeNull();
        }

        [Test]
        public void It_should_have_IncludeOnly_MemberSelection()
        {
            _result!.Value.MemberSelection.Should().Be(MemberSelection.IncludeOnly);
        }

        [Test]
        public void It_should_expose_root_property_names()
        {
            _result!.Value.ExplicitPropertyNames.Should().Contain("studentReference");
            _result!.Value.ExplicitPropertyNames.Should().Contain("schoolReference");
            _result!.Value.ExplicitPropertyNames.Should().Contain("entryDate");
        }

        [Test]
        public void It_should_expose_collection_rules_by_name()
        {
            _result!.Value.CollectionsByName.Should().ContainKey("classPeriods");
        }

        [Test]
        public void It_should_expose_object_rules_by_name()
        {
            _result!.Value.ObjectsByName.Should().ContainKey("calendarReference");
        }

        [Test]
        public void It_should_expose_extension_rules_by_name()
        {
            _result!.Value.ExtensionsByName.Should().NotBeNull();
            _result!.Value.ExtensionsByName!.Should().ContainKey("sample");
        }
    }

    // -----------------------------------------------------------------------
    //  Given_Non_Collection_Child_Scope
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Non_Collection_Child_Scope : ProfileTreeNavigatorTests
    {
        private ProfileTreeNode? _result;

        [SetUp]
        public void Setup()
        {
            ContentTypeDefinition writeContent = BuildSharedIncludeOnlyProfile();
            var navigator = new ProfileTreeNavigator(writeContent);
            _result = navigator.Navigate("$.calendarReference");
        }

        [Test]
        public void It_should_return_a_non_null_node()
        {
            _result.Should().NotBeNull();
        }

        [Test]
        public void It_should_have_IncludeOnly_MemberSelection()
        {
            _result!.Value.MemberSelection.Should().Be(MemberSelection.IncludeOnly);
        }

        [Test]
        public void It_should_expose_the_object_property_names()
        {
            _result!.Value.ExplicitPropertyNames.Should().Contain("calendarCode");
            _result!.Value.ExplicitPropertyNames.Should().Contain("calendarTypeDescriptor");
        }
    }

    // -----------------------------------------------------------------------
    //  Given_Collection_Scope
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Collection_Scope : ProfileTreeNavigatorTests
    {
        private ProfileTreeNode? _result;

        [SetUp]
        public void Setup()
        {
            ContentTypeDefinition writeContent = BuildSharedIncludeOnlyProfile();
            var navigator = new ProfileTreeNavigator(writeContent);
            _result = navigator.Navigate("$.classPeriods[*]");
        }

        [Test]
        public void It_should_return_a_non_null_node()
        {
            _result.Should().NotBeNull();
        }

        [Test]
        public void It_should_have_IncludeOnly_MemberSelection()
        {
            _result!.Value.MemberSelection.Should().Be(MemberSelection.IncludeOnly);
        }

        [Test]
        public void It_should_expose_the_collection_item_property_names()
        {
            _result!.Value.ExplicitPropertyNames.Should().Contain("classPeriodName");
            _result!.Value.ExplicitPropertyNames.Should().Contain("officialAttendancePeriod");
        }

        [Test]
        public void It_should_expose_nested_collection_rules()
        {
            _result!.Value.CollectionsByName.Should().ContainKey("meetingTimes");
        }
    }

    // -----------------------------------------------------------------------
    //  Given_Nested_Collection_Scope
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Nested_Collection_Scope : ProfileTreeNavigatorTests
    {
        private ProfileTreeNode? _result;

        [SetUp]
        public void Setup()
        {
            ContentTypeDefinition writeContent = BuildSharedIncludeOnlyProfile();
            var navigator = new ProfileTreeNavigator(writeContent);
            _result = navigator.Navigate("$.classPeriods[*].meetingTimes[*]");
        }

        [Test]
        public void It_should_return_a_non_null_node()
        {
            _result.Should().NotBeNull();
        }

        [Test]
        public void It_should_have_IncludeOnly_MemberSelection()
        {
            _result!.Value.MemberSelection.Should().Be(MemberSelection.IncludeOnly);
        }

        [Test]
        public void It_should_expose_the_nested_collection_property_names()
        {
            _result!.Value.ExplicitPropertyNames.Should().Contain("startTime");
            _result!.Value.ExplicitPropertyNames.Should().Contain("endTime");
        }
    }

    // -----------------------------------------------------------------------
    //  Given_Extension_Scope
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Extension_Scope : ProfileTreeNavigatorTests
    {
        private ProfileTreeNode? _result;

        [SetUp]
        public void Setup()
        {
            ContentTypeDefinition writeContent = BuildSharedIncludeOnlyProfile();
            var navigator = new ProfileTreeNavigator(writeContent);
            _result = navigator.Navigate("$._ext.sample");
        }

        [Test]
        public void It_should_return_a_non_null_node()
        {
            _result.Should().NotBeNull();
        }

        [Test]
        public void It_should_have_IncludeOnly_MemberSelection()
        {
            _result!.Value.MemberSelection.Should().Be(MemberSelection.IncludeOnly);
        }

        [Test]
        public void It_should_expose_the_extension_property_names()
        {
            _result!.Value.ExplicitPropertyNames.Should().Contain("sampleField");
        }

        [Test]
        public void It_should_expose_extension_collection_rules()
        {
            _result!.Value.CollectionsByName.Should().ContainKey("extActivities");
        }
    }

    // -----------------------------------------------------------------------
    //  Given_Extension_Collection_Within_Root_Extension
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Extension_Collection_Within_Root_Extension : ProfileTreeNavigatorTests
    {
        private ProfileTreeNode? _result;

        [SetUp]
        public void Setup()
        {
            ContentTypeDefinition writeContent = BuildSharedIncludeOnlyProfile();
            var navigator = new ProfileTreeNavigator(writeContent);
            _result = navigator.Navigate("$._ext.sample.extActivities[*]");
        }

        [Test]
        public void It_should_return_a_non_null_node()
        {
            _result.Should().NotBeNull();
        }

        [Test]
        public void It_should_have_IncludeOnly_MemberSelection()
        {
            _result!.Value.MemberSelection.Should().Be(MemberSelection.IncludeOnly);
        }

        [Test]
        public void It_should_expose_the_extension_collection_property_names()
        {
            _result!.Value.ExplicitPropertyNames.Should().Contain("activityName");
            _result!.Value.ExplicitPropertyNames.Should().Contain("activityDescription");
        }
    }

    // -----------------------------------------------------------------------
    //  Given_Scope_Not_In_IncludeOnly_Profile
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_Scope_Not_In_IncludeOnly_Profile : ProfileTreeNavigatorTests
    {
        private ProfileTreeNode? _result;

        [SetUp]
        public void Setup()
        {
            // Root IncludeOnly profile that lists no objects — calendarReference is hidden
            ContentTypeDefinition writeContent = new(
                MemberSelection: MemberSelection.IncludeOnly,
                Properties:
                [
                    new PropertyRule("studentReference"),
                    new PropertyRule("schoolReference"),
                    new PropertyRule("entryDate"),
                ],
                Objects: [],
                Collections: [],
                Extensions: []
            );

            var navigator = new ProfileTreeNavigator(writeContent);
            _result = navigator.Navigate("$.calendarReference");
        }

        [Test]
        public void It_should_return_null()
        {
            _result.Should().BeNull();
        }
    }

    // -----------------------------------------------------------------------
    //  Given_IncludeAll_Root_With_No_Rules
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_IncludeAll_Root_With_No_Rules : ProfileTreeNavigatorTests
    {
        private ProfileTreeNode? _resultCollection;
        private ProfileTreeNode? _resultObject;

        [SetUp]
        public void Setup()
        {
            ContentTypeDefinition writeContent = BuildIncludeAllProfile();
            var navigator = new ProfileTreeNavigator(writeContent);
            _resultCollection = navigator.Navigate("$.classPeriods[*]");
            _resultObject = navigator.Navigate("$.calendarReference");
        }

        [Test]
        public void It_should_return_IncludeAll_node_for_unlisted_collection()
        {
            _resultCollection.Should().NotBeNull();
            _resultCollection!.Value.MemberSelection.Should().Be(MemberSelection.IncludeAll);
        }

        [Test]
        public void It_should_return_IncludeAll_node_for_unlisted_object()
        {
            _resultObject.Should().NotBeNull();
            _resultObject!.Value.MemberSelection.Should().Be(MemberSelection.IncludeAll);
        }
    }

    // -----------------------------------------------------------------------
    //  Given_ExcludeOnly_Root_With_Unlisted_Collection
    // -----------------------------------------------------------------------

    [TestFixture]
    public class Given_ExcludeOnly_Root_With_Unlisted_Collection : ProfileTreeNavigatorTests
    {
        private ProfileTreeNode? _result;

        [SetUp]
        public void Setup()
        {
            // ExcludeOnly root, no explicit collection sub-rules
            // → any collection not listed is visible with IncludeAll
            ContentTypeDefinition writeContent = new(
                MemberSelection: MemberSelection.ExcludeOnly,
                Properties: [new PropertyRule("entryTypeDescriptor")],
                Objects: [],
                Collections: [],
                Extensions: []
            );

            var navigator = new ProfileTreeNavigator(writeContent);
            _result = navigator.Navigate("$.classPeriods[*]");
        }

        [Test]
        public void It_should_return_a_non_null_node()
        {
            _result.Should().NotBeNull();
        }

        [Test]
        public void It_should_have_IncludeAll_MemberSelection()
        {
            _result!.Value.MemberSelection.Should().Be(MemberSelection.IncludeAll);
        }
    }

    // -----------------------------------------------------------------------
    //  ExcludeOnly excludes the collections, objects and extensions it lists
    // -----------------------------------------------------------------------

    /// <summary>
    /// ExcludeOnly root listing a property, an object, a collection with a nested collection, and
    /// an extension. Each listed member's own rule includes it.
    /// </summary>
    protected static ContentTypeDefinition BuildExcludeOnlyRootListingChildMembers() =>
        new(
            MemberSelection: MemberSelection.ExcludeOnly,
            Properties: [new PropertyRule("entryTypeDescriptor")],
            Objects:
            [
                new ObjectRule(
                    Name: "calendarReference",
                    MemberSelection: MemberSelection.IncludeAll,
                    LogicalSchema: null,
                    Properties: null,
                    NestedObjects: null,
                    Collections: null,
                    Extensions: null
                ),
            ],
            Collections:
            [
                new CollectionRule(
                    Name: "classPeriods",
                    MemberSelection: MemberSelection.ExcludeOnly,
                    LogicalSchema: null,
                    Properties: [new PropertyRule("officialAttendancePeriod")],
                    NestedObjects: null,
                    NestedCollections:
                    [
                        new CollectionRule(
                            Name: "meetingTimes",
                            MemberSelection: MemberSelection.IncludeAll,
                            LogicalSchema: null,
                            Properties: null,
                            NestedObjects: null,
                            NestedCollections: null,
                            Extensions: null,
                            ItemFilter: null
                        ),
                    ],
                    Extensions: null,
                    ItemFilter: null
                ),
            ],
            Extensions:
            [
                new ExtensionRule(
                    Name: "sample",
                    MemberSelection: MemberSelection.IncludeOnly,
                    LogicalSchema: null,
                    Properties: [new PropertyRule("sampleField")],
                    Objects: null,
                    Collections: null
                ),
            ]
        );

    [TestFixture]
    public class Given_ExcludeOnly_Root_Listing_Child_Members : ProfileTreeNavigatorTests
    {
        private ProfileTreeNavigator _navigator = null!;

        [SetUp]
        public void Setup()
        {
            _navigator = new ProfileTreeNavigator(BuildExcludeOnlyRootListingChildMembers());
        }

        [TestCase("$.calendarReference")]
        [TestCase("$.classPeriods[*]")]
        [TestCase("$.classPeriods[*].meetingTimes[*]")]
        [TestCase("$._ext.sample")]
        [TestCase("$._ext.sample.things[*]")]
        public void It_hides_a_listed_member_and_its_descendants(string jsonScope)
        {
            _navigator.Navigate(jsonScope).Should().BeNull();
        }

        [TestCase("$.sessions[*]")]
        [TestCase("$.graduationPlanReference")]
        [TestCase("$._ext.tpdm")]
        public void It_keeps_an_unlisted_member_visible(string jsonScope)
        {
            ProfileTreeNode? node = _navigator.Navigate(jsonScope);

            node.Should().NotBeNull();
            node!.Value.MemberSelection.Should().Be(MemberSelection.IncludeAll);
        }
    }

    [TestFixture]
    public class Given_ExcludeOnly_Collection_Rule_Listing_A_Nested_Collection : ProfileTreeNavigatorTests
    {
        private ProfileTreeNavigator _navigator = null!;

        [SetUp]
        public void Setup()
        {
            ContentTypeDefinition writeContent = BuildExcludeOnlyRootListingChildMembers() with
            {
                MemberSelection = MemberSelection.IncludeAll,
            };
            _navigator = new ProfileTreeNavigator(writeContent);
        }

        [Test]
        public void It_keeps_the_collection_visible_under_an_IncludeAll_parent()
        {
            ProfileTreeNode? node = _navigator.Navigate("$.classPeriods[*]");

            node.Should().NotBeNull();
            node!.Value.MemberSelection.Should().Be(MemberSelection.ExcludeOnly);
        }

        [Test]
        public void It_hides_the_nested_collection_the_rule_lists()
        {
            _navigator.Navigate("$.classPeriods[*].meetingTimes[*]").Should().BeNull();
        }

        [Test]
        public void It_applies_the_extension_rule_under_an_IncludeAll_parent()
        {
            ProfileTreeNode? node = _navigator.Navigate("$._ext.sample");

            node.Should().NotBeNull();
            node!.Value.MemberSelection.Should().Be(MemberSelection.IncludeOnly);
        }
    }

    [TestFixture]
    public class Given_ExcludeOnly_Root_Listing_An_Object_That_Carries_Resource_Identity
        : ProfileTreeNavigatorTests
    {
        private ProfileTreeNavigator _navigator = null!;

        [SetUp]
        public void Setup()
        {
            _navigator = new ProfileTreeNavigator(
                BuildExcludeOnlyRootListingChildMembers(),
                ["$.calendarReference.calendarCode", "$.studentReference.studentUniqueId"]
            );
        }

        [Test]
        public void It_applies_the_listed_identity_object_rule()
        {
            ProfileTreeNode? node = _navigator.Navigate("$.calendarReference");

            node.Should().NotBeNull();
            node!.Value.MemberSelection.Should().Be(MemberSelection.IncludeAll);
        }

        [TestCase("$.classPeriods[*]")]
        [TestCase("$._ext.sample")]
        public void It_still_hides_the_other_listed_members(string jsonScope)
        {
            _navigator.Navigate(jsonScope).Should().BeNull();
        }
    }
}
