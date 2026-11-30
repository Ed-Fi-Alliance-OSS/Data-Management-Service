// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.DataManagementService.Core.Profile;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Core.Tests.Unit.Profile;

public abstract class SemanticIdentityCompatibilityValidatorTests
{
    protected const string ProfileName = "TestProfile";
    protected const string ResourceName = "StudentSchoolAssociation";

    /// <summary>
    /// Compiled scope descriptors for the shared reference fixture.
    /// Matches the delivery plan's StudentSchoolAssociation example.
    /// </summary>
    protected static IReadOnlyList<CompiledScopeDescriptor> SharedFixtureScopes =>
        [
            new(
                JsonScope: "$",
                ScopeKind: ScopeKind.Root,
                ImmediateParentJsonScope: null,
                CollectionAncestorsInOrder: [],
                SemanticIdentityRelativePathsInOrder: [],
                CanonicalScopeRelativeMemberPaths:
                [
                    "studentReference.studentUniqueId",
                    "schoolReference.schoolId",
                    "entryDate",
                    "entryTypeDescriptor",
                ]
            ),
            new(
                JsonScope: "$.calendarReference",
                ScopeKind: ScopeKind.NonCollection,
                ImmediateParentJsonScope: "$",
                CollectionAncestorsInOrder: [],
                SemanticIdentityRelativePathsInOrder: [],
                CanonicalScopeRelativeMemberPaths: ["calendarCode", "calendarTypeDescriptor"]
            ),
            new(
                JsonScope: "$.classPeriods[*]",
                ScopeKind: ScopeKind.Collection,
                ImmediateParentJsonScope: "$",
                CollectionAncestorsInOrder: [],
                SemanticIdentityRelativePathsInOrder: ["classPeriodName"],
                CanonicalScopeRelativeMemberPaths: ["classPeriodName", "officialAttendancePeriod"]
            ),
        ];

    protected static ProfileDefinition BuildProfile(ContentTypeDefinition writeContent) =>
        new(
            ProfileName: ProfileName,
            Resources:
            [
                new ResourceProfile(
                    ResourceName: ResourceName,
                    LogicalSchema: null,
                    ReadContentType: null,
                    WriteContentType: writeContent
                ),
            ]
        );

    [TestFixture]
    public class Given_ValidProfile_Exposing_All_Identity_Fields : SemanticIdentityCompatibilityValidatorTests
    {
        private IReadOnlyList<HiddenSemanticIdentityMembersProfileDefinitionFailure> _result = null!;

        [SetUp]
        public void Setup()
        {
            ContentTypeDefinition writeContent = new(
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

            _result = SemanticIdentityCompatibilityValidator.Validate(
                BuildProfile(writeContent),
                ResourceName,
                SharedFixtureScopes
            );
        }

        [Test]
        public void It_should_return_no_failures()
        {
            _result.Should().BeEmpty();
        }
    }

    [TestFixture]
    public class Given_Profile_Hiding_Semantic_Identity_Field : SemanticIdentityCompatibilityValidatorTests
    {
        private IReadOnlyList<HiddenSemanticIdentityMembersProfileDefinitionFailure> _result = null!;

        [SetUp]
        public void Setup()
        {
            // IncludeOnly collection lists only officialAttendancePeriod — classPeriodName (identity) is hidden
            ContentTypeDefinition writeContent = new(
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
                        Properties: [new PropertyRule("officialAttendancePeriod")],
                        NestedObjects: null,
                        NestedCollections: null,
                        Extensions: null,
                        ItemFilter: null
                    ),
                ],
                Extensions: []
            );

            _result = SemanticIdentityCompatibilityValidator.Validate(
                BuildProfile(writeContent),
                ResourceName,
                SharedFixtureScopes
            );
        }

        [Test]
        public void It_should_return_one_failure()
        {
            _result.Should().HaveCount(1);
        }

        [Test]
        public void It_should_identify_the_correct_scope()
        {
            _result[0].JsonScope.Should().Be("$.classPeriods[*]");
        }

        [Test]
        public void It_should_identify_the_hidden_identity_member()
        {
            _result[0].HiddenCanonicalMemberPaths.Should().Equal("classPeriodName");
        }

        [Test]
        public void It_should_include_profile_context()
        {
            _result[0].Context.ProfileName.Should().Be(ProfileName);
            _result[0].Context.ResourceName.Should().Be(ResourceName);
        }

        [Test]
        public void It_should_have_category_1()
        {
            _result[0].Category.Should().Be(ProfileFailureCategory.InvalidProfileDefinition);
        }

        [Test]
        public void It_should_have_semantic_identity_emitter()
        {
            _result[0].Emitter.Should().Be(ProfileFailureEmitter.SemanticIdentityCompatibilityValidation);
        }
    }

    [TestFixture]
    public class Given_Profile_Hiding_NonIdentity_Field_On_Collection
        : SemanticIdentityCompatibilityValidatorTests
    {
        private IReadOnlyList<HiddenSemanticIdentityMembersProfileDefinitionFailure> _result = null!;

        [SetUp]
        public void Setup()
        {
            // classPeriodName (identity) is exposed; officialAttendancePeriod (non-identity) is hidden
            ContentTypeDefinition writeContent = new(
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

            _result = SemanticIdentityCompatibilityValidator.Validate(
                BuildProfile(writeContent),
                ResourceName,
                SharedFixtureScopes
            );
        }

        [Test]
        public void It_should_return_no_failures()
        {
            _result.Should().BeEmpty();
        }
    }

    [TestFixture]
    public class Given_SingleItem_Scope_Not_Subject_To_Gate : SemanticIdentityCompatibilityValidatorTests
    {
        private IReadOnlyList<HiddenSemanticIdentityMembersProfileDefinitionFailure> _result = null!;

        [SetUp]
        public void Setup()
        {
            IReadOnlyList<CompiledScopeDescriptor> nonCollectionScopes =
            [
                new(
                    JsonScope: "$",
                    ScopeKind: ScopeKind.Root,
                    ImmediateParentJsonScope: null,
                    CollectionAncestorsInOrder: [],
                    SemanticIdentityRelativePathsInOrder: [],
                    CanonicalScopeRelativeMemberPaths: ["field1", "field2"]
                ),
                new(
                    JsonScope: "$.calendarReference",
                    ScopeKind: ScopeKind.NonCollection,
                    ImmediateParentJsonScope: "$",
                    CollectionAncestorsInOrder: [],
                    SemanticIdentityRelativePathsInOrder: [],
                    CanonicalScopeRelativeMemberPaths: ["calendarCode"]
                ),
            ];

            ContentTypeDefinition writeContent = new(
                MemberSelection: MemberSelection.IncludeOnly,
                Properties: [],
                Objects: [],
                Collections: [],
                Extensions: []
            );

            _result = SemanticIdentityCompatibilityValidator.Validate(
                BuildProfile(writeContent),
                ResourceName,
                nonCollectionScopes
            );
        }

        [Test]
        public void It_should_return_no_failures()
        {
            _result.Should().BeEmpty();
        }
    }

    [TestFixture]
    public class Given_ExcludeOnly_Profile_Excluding_Identity_Field
        : SemanticIdentityCompatibilityValidatorTests
    {
        private IReadOnlyList<HiddenSemanticIdentityMembersProfileDefinitionFailure> _result = null!;

        [SetUp]
        public void Setup()
        {
            // IncludeAll at root, ExcludeOnly within classPeriods — classPeriodName is excluded
            ContentTypeDefinition writeContent = new(
                MemberSelection: MemberSelection.IncludeAll,
                Properties: [],
                Objects: [],
                Collections:
                [
                    new CollectionRule(
                        Name: "classPeriods",
                        MemberSelection: MemberSelection.ExcludeOnly,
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

            _result = SemanticIdentityCompatibilityValidator.Validate(
                BuildProfile(writeContent),
                ResourceName,
                SharedFixtureScopes
            );
        }

        [Test]
        public void It_should_return_one_failure()
        {
            _result.Should().HaveCount(1);
        }

        [Test]
        public void It_should_identify_the_hidden_identity_member()
        {
            _result[0].HiddenCanonicalMemberPaths.Should().Equal("classPeriodName");
        }
    }

    [TestFixture]
    public class Given_IncludeAll_Parent_With_Explicit_Collection_SubRule_Hiding_Identity
        : SemanticIdentityCompatibilityValidatorTests
    {
        private IReadOnlyList<HiddenSemanticIdentityMembersProfileDefinitionFailure> _result = null!;

        [SetUp]
        public void Setup()
        {
            // IncludeAll at root with an explicit collection sub-rule.
            // The collection is visible and its sub-rule hides the identity field.
            ContentTypeDefinition writeContent = new(
                MemberSelection: MemberSelection.IncludeAll,
                Properties: [],
                Objects: [],
                Collections:
                [
                    new CollectionRule(
                        Name: "classPeriods",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: [new PropertyRule("officialAttendancePeriod")],
                        NestedObjects: null,
                        NestedCollections: null,
                        Extensions: null,
                        ItemFilter: null
                    ),
                ],
                Extensions: []
            );

            _result = SemanticIdentityCompatibilityValidator.Validate(
                BuildProfile(writeContent),
                ResourceName,
                SharedFixtureScopes
            );
        }

        [Test]
        public void It_should_return_one_failure()
        {
            _result.Should().HaveCount(1);
        }

        [Test]
        public void It_should_identify_the_hidden_identity_member()
        {
            _result[0].HiddenCanonicalMemberPaths.Should().Equal("classPeriodName");
        }

        [Test]
        public void It_should_identify_the_correct_scope()
        {
            _result[0].JsonScope.Should().Be("$.classPeriods[*]");
        }
    }

    [TestFixture]
    public class Given_ExcludeOnly_Parent_Listing_Collection_With_SubRule_Hiding_Identity
        : SemanticIdentityCompatibilityValidatorTests
    {
        private IReadOnlyList<HiddenSemanticIdentityMembersProfileDefinitionFailure> _result = null!;

        [SetUp]
        public void Setup()
        {
            // An ExcludeOnly rule excludes the collection it lists in full, so the sub-rule that
            // would hide the identity field never applies.
            ContentTypeDefinition writeContent = new(
                MemberSelection: MemberSelection.ExcludeOnly,
                Properties: [new PropertyRule("entryTypeDescriptor")],
                Objects: [],
                Collections:
                [
                    new CollectionRule(
                        Name: "classPeriods",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: [new PropertyRule("officialAttendancePeriod")],
                        NestedObjects: null,
                        NestedCollections: null,
                        Extensions: null,
                        ItemFilter: null
                    ),
                ],
                Extensions: []
            );

            _result = SemanticIdentityCompatibilityValidator.Validate(
                BuildProfile(writeContent),
                ResourceName,
                SharedFixtureScopes
            );
        }

        [Test]
        public void It_should_return_no_failures()
        {
            _result.Should().BeEmpty();
        }
    }

    [TestFixture]
    public class Given_IncludeAll_Profile : SemanticIdentityCompatibilityValidatorTests
    {
        private IReadOnlyList<HiddenSemanticIdentityMembersProfileDefinitionFailure> _result = null!;

        [SetUp]
        public void Setup()
        {
            ContentTypeDefinition writeContent = new(
                MemberSelection: MemberSelection.IncludeAll,
                Properties: [],
                Objects: [],
                Collections: [],
                Extensions: []
            );

            _result = SemanticIdentityCompatibilityValidator.Validate(
                BuildProfile(writeContent),
                ResourceName,
                SharedFixtureScopes
            );
        }

        [Test]
        public void It_should_return_no_failures()
        {
            _result.Should().BeEmpty();
        }
    }

    [TestFixture]
    public class Given_Collection_Entirely_Hidden_By_IncludeOnly : SemanticIdentityCompatibilityValidatorTests
    {
        private IReadOnlyList<HiddenSemanticIdentityMembersProfileDefinitionFailure> _result = null!;

        [SetUp]
        public void Setup()
        {
            // classPeriods not listed under IncludeOnly — hidden entirely — no conflict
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

            _result = SemanticIdentityCompatibilityValidator.Validate(
                BuildProfile(writeContent),
                ResourceName,
                SharedFixtureScopes
            );
        }

        [Test]
        public void It_should_return_no_failures()
        {
            _result.Should().BeEmpty();
        }
    }

    [TestFixture]
    public class Given_No_WriteContentType_For_Resource : SemanticIdentityCompatibilityValidatorTests
    {
        private IReadOnlyList<HiddenSemanticIdentityMembersProfileDefinitionFailure> _result = null!;

        [SetUp]
        public void Setup()
        {
            ProfileDefinition profile = new(
                ProfileName: ProfileName,
                Resources:
                [
                    new ResourceProfile(
                        ResourceName: ResourceName,
                        LogicalSchema: null,
                        ReadContentType: new ContentTypeDefinition(
                            MemberSelection: MemberSelection.IncludeAll,
                            Properties: [],
                            Objects: [],
                            Collections: [],
                            Extensions: []
                        ),
                        WriteContentType: null
                    ),
                ]
            );

            _result = SemanticIdentityCompatibilityValidator.Validate(
                profile,
                ResourceName,
                SharedFixtureScopes
            );
        }

        [Test]
        public void It_should_return_no_failures()
        {
            _result.Should().BeEmpty();
        }
    }

    [TestFixture]
    public class Given_SharedFixture_RestrictedAssociationWrite_Profile
        : SemanticIdentityCompatibilityValidatorTests
    {
        private IReadOnlyList<HiddenSemanticIdentityMembersProfileDefinitionFailure> _result = null!;

        [SetUp]
        public void Setup()
        {
            // RestrictedAssociation-Write from delivery plan §Shared Reference Fixture:
            // Exposes: studentReference, schoolReference, entryDate, classPeriods.classPeriodName
            // Hides: entryTypeDescriptor, entire $.calendarReference, classPeriods.officialAttendancePeriod
            ContentTypeDefinition writeContent = new(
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

            _result = SemanticIdentityCompatibilityValidator.Validate(
                new ProfileDefinition(
                    ProfileName: "RestrictedAssociation-Write",
                    Resources:
                    [
                        new ResourceProfile(
                            ResourceName: ResourceName,
                            LogicalSchema: null,
                            ReadContentType: null,
                            WriteContentType: writeContent
                        ),
                    ]
                ),
                ResourceName,
                SharedFixtureScopes
            );
        }

        [Test]
        public void It_should_pass_because_identity_field_is_exposed()
        {
            _result.Should().BeEmpty();
        }
    }

    [TestFixture]
    public class Given_Collection_In_Extension_Hiding_Identity_Field
        : SemanticIdentityCompatibilityValidatorTests
    {
        private IReadOnlyList<HiddenSemanticIdentityMembersProfileDefinitionFailure> _result = null!;

        [SetUp]
        public void Setup()
        {
            IReadOnlyList<CompiledScopeDescriptor> scopes =
            [
                new(
                    JsonScope: "$",
                    ScopeKind: ScopeKind.Root,
                    ImmediateParentJsonScope: null,
                    CollectionAncestorsInOrder: [],
                    SemanticIdentityRelativePathsInOrder: [],
                    CanonicalScopeRelativeMemberPaths: ["field1"]
                ),
                new(
                    JsonScope: "$._ext.sample.things[*]",
                    ScopeKind: ScopeKind.Collection,
                    ImmediateParentJsonScope: "$._ext.sample",
                    CollectionAncestorsInOrder: [],
                    SemanticIdentityRelativePathsInOrder: ["thingName"],
                    CanonicalScopeRelativeMemberPaths: ["thingName", "thingValue"]
                ),
            ];

            ContentTypeDefinition writeContent = new(
                MemberSelection: MemberSelection.IncludeOnly,
                Properties: [new PropertyRule("field1")],
                Objects: [],
                Collections: [],
                Extensions:
                [
                    new ExtensionRule(
                        Name: "sample",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: null,
                        Objects: null,
                        Collections:
                        [
                            new CollectionRule(
                                Name: "things",
                                MemberSelection: MemberSelection.IncludeOnly,
                                LogicalSchema: null,
                                Properties: [new PropertyRule("thingValue")],
                                NestedObjects: null,
                                NestedCollections: null,
                                Extensions: null,
                                ItemFilter: null
                            ),
                        ]
                    ),
                ]
            );

            _result = SemanticIdentityCompatibilityValidator.Validate(
                BuildProfile(writeContent),
                ResourceName,
                scopes
            );
        }

        [Test]
        public void It_should_return_one_failure()
        {
            _result.Should().HaveCount(1);
        }

        [Test]
        public void It_should_identify_the_extension_collection_scope()
        {
            _result[0].JsonScope.Should().Be("$._ext.sample.things[*]");
        }

        [Test]
        public void It_should_identify_the_hidden_member()
        {
            _result[0].HiddenCanonicalMemberPaths.Should().Equal("thingName");
        }
    }

    [TestFixture]
    public class Given_Nested_Collection_Hiding_Identity_Field : SemanticIdentityCompatibilityValidatorTests
    {
        private IReadOnlyList<HiddenSemanticIdentityMembersProfileDefinitionFailure> _result = null!;

        [SetUp]
        public void Setup()
        {
            IReadOnlyList<CompiledScopeDescriptor> scopes =
            [
                new(
                    JsonScope: "$",
                    ScopeKind: ScopeKind.Root,
                    ImmediateParentJsonScope: null,
                    CollectionAncestorsInOrder: [],
                    SemanticIdentityRelativePathsInOrder: [],
                    CanonicalScopeRelativeMemberPaths: ["field1"]
                ),
                new(
                    JsonScope: "$.addresses[*]",
                    ScopeKind: ScopeKind.Collection,
                    ImmediateParentJsonScope: "$",
                    CollectionAncestorsInOrder: [],
                    SemanticIdentityRelativePathsInOrder: ["addressTypeDescriptor"],
                    CanonicalScopeRelativeMemberPaths:
                    [
                        "addressTypeDescriptor",
                        "city",
                        "stateAbbreviationDescriptor",
                    ]
                ),
                new(
                    JsonScope: "$.addresses[*].periods[*]",
                    ScopeKind: ScopeKind.Collection,
                    ImmediateParentJsonScope: "$.addresses[*]",
                    CollectionAncestorsInOrder: ["$.addresses[*]"],
                    SemanticIdentityRelativePathsInOrder: ["beginDate"],
                    CanonicalScopeRelativeMemberPaths: ["beginDate", "endDate"]
                ),
            ];

            ContentTypeDefinition writeContent = new(
                MemberSelection: MemberSelection.IncludeOnly,
                Properties: [new PropertyRule("field1")],
                Objects: [],
                Collections:
                [
                    new CollectionRule(
                        Name: "addresses",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: [new PropertyRule("addressTypeDescriptor"), new PropertyRule("city")],
                        NestedObjects: null,
                        NestedCollections:
                        [
                            new CollectionRule(
                                Name: "periods",
                                MemberSelection: MemberSelection.IncludeOnly,
                                LogicalSchema: null,
                                Properties: [new PropertyRule("endDate")],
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
                Extensions: []
            );

            _result = SemanticIdentityCompatibilityValidator.Validate(
                BuildProfile(writeContent),
                ResourceName,
                scopes
            );
        }

        [Test]
        public void It_should_return_one_failure_for_nested_collection_only()
        {
            // addresses[*] exposes addressTypeDescriptor (identity) — passes
            // addresses[*].periods[*] hides beginDate (identity) — fails
            _result.Should().HaveCount(1);
        }

        [Test]
        public void It_should_identify_the_nested_collection_scope()
        {
            _result[0].JsonScope.Should().Be("$.addresses[*].periods[*]");
        }

        [Test]
        public void It_should_identify_the_hidden_identity_member()
        {
            _result[0].HiddenCanonicalMemberPaths.Should().Equal("beginDate");
        }
    }

    [TestFixture]
    public class Given_ReferenceBackedIdentity_With_Reference_Included
        : SemanticIdentityCompatibilityValidatorTests
    {
        private IReadOnlyList<HiddenSemanticIdentityMembersProfileDefinitionFailure> _result = null!;

        [SetUp]
        public void Setup()
        {
            // Collection with reference-backed semantic identity paths (dotted).
            // Backend compilation emits paths like "schoolReference.schoolId" —
            // the profile rule includes "schoolReference" which covers descendants.
            IReadOnlyList<CompiledScopeDescriptor> scopes =
            [
                new(
                    JsonScope: "$",
                    ScopeKind: ScopeKind.Root,
                    ImmediateParentJsonScope: null,
                    CollectionAncestorsInOrder: [],
                    SemanticIdentityRelativePathsInOrder: [],
                    CanonicalScopeRelativeMemberPaths: ["field1"]
                ),
                new(
                    JsonScope: "$.addresses[*]",
                    ScopeKind: ScopeKind.Collection,
                    ImmediateParentJsonScope: "$",
                    CollectionAncestorsInOrder: [],
                    SemanticIdentityRelativePathsInOrder:
                    [
                        "schoolReference.schoolId",
                        "schoolReference.educationOrganizationId",
                    ],
                    CanonicalScopeRelativeMemberPaths:
                    [
                        "schoolReference.schoolId",
                        "schoolReference.educationOrganizationId",
                        "city",
                    ]
                ),
            ];

            ContentTypeDefinition writeContent = new(
                MemberSelection: MemberSelection.IncludeOnly,
                Properties: [new PropertyRule("field1")],
                Objects: [],
                Collections:
                [
                    new CollectionRule(
                        Name: "addresses",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: [new PropertyRule("schoolReference"), new PropertyRule("city")],
                        NestedObjects: null,
                        NestedCollections: null,
                        Extensions: null,
                        ItemFilter: null
                    ),
                ],
                Extensions: []
            );

            _result = SemanticIdentityCompatibilityValidator.Validate(
                BuildProfile(writeContent),
                ResourceName,
                scopes
            );
        }

        [Test]
        public void It_should_return_no_failures()
        {
            _result.Should().BeEmpty();
        }
    }

    [TestFixture]
    public class Given_ReferenceBackedIdentity_With_Reference_Hidden
        : SemanticIdentityCompatibilityValidatorTests
    {
        private IReadOnlyList<HiddenSemanticIdentityMembersProfileDefinitionFailure> _result = null!;

        [SetUp]
        public void Setup()
        {
            // Collection with reference-backed semantic identity paths (dotted).
            // The profile does NOT include "schoolReference" — both dotted identity
            // paths are hidden.
            IReadOnlyList<CompiledScopeDescriptor> scopes =
            [
                new(
                    JsonScope: "$",
                    ScopeKind: ScopeKind.Root,
                    ImmediateParentJsonScope: null,
                    CollectionAncestorsInOrder: [],
                    SemanticIdentityRelativePathsInOrder: [],
                    CanonicalScopeRelativeMemberPaths: ["field1"]
                ),
                new(
                    JsonScope: "$.addresses[*]",
                    ScopeKind: ScopeKind.Collection,
                    ImmediateParentJsonScope: "$",
                    CollectionAncestorsInOrder: [],
                    SemanticIdentityRelativePathsInOrder:
                    [
                        "schoolReference.schoolId",
                        "schoolReference.educationOrganizationId",
                    ],
                    CanonicalScopeRelativeMemberPaths:
                    [
                        "schoolReference.schoolId",
                        "schoolReference.educationOrganizationId",
                        "city",
                    ]
                ),
            ];

            ContentTypeDefinition writeContent = new(
                MemberSelection: MemberSelection.IncludeOnly,
                Properties: [new PropertyRule("field1")],
                Objects: [],
                Collections:
                [
                    new CollectionRule(
                        Name: "addresses",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: [new PropertyRule("city")],
                        NestedObjects: null,
                        NestedCollections: null,
                        Extensions: null,
                        ItemFilter: null
                    ),
                ],
                Extensions: []
            );

            _result = SemanticIdentityCompatibilityValidator.Validate(
                BuildProfile(writeContent),
                ResourceName,
                scopes
            );
        }

        [Test]
        public void It_should_return_one_failure()
        {
            _result.Should().HaveCount(1);
        }

        [Test]
        public void It_should_identify_both_hidden_reference_paths()
        {
            _result[0]
                .HiddenCanonicalMemberPaths.Should()
                .Equal("schoolReference.schoolId", "schoolReference.educationOrganizationId");
        }

        [Test]
        public void It_should_identify_the_correct_scope()
        {
            _result[0].JsonScope.Should().Be("$.addresses[*]");
        }
    }

    [TestFixture]
    public class Given_Multiple_Collections_With_Multiple_Failures
        : SemanticIdentityCompatibilityValidatorTests
    {
        private IReadOnlyList<HiddenSemanticIdentityMembersProfileDefinitionFailure> _result = null!;

        [SetUp]
        public void Setup()
        {
            IReadOnlyList<CompiledScopeDescriptor> scopes =
            [
                new(
                    JsonScope: "$",
                    ScopeKind: ScopeKind.Root,
                    ImmediateParentJsonScope: null,
                    CollectionAncestorsInOrder: [],
                    SemanticIdentityRelativePathsInOrder: [],
                    CanonicalScopeRelativeMemberPaths: []
                ),
                new(
                    JsonScope: "$.collectionA[*]",
                    ScopeKind: ScopeKind.Collection,
                    ImmediateParentJsonScope: "$",
                    CollectionAncestorsInOrder: [],
                    SemanticIdentityRelativePathsInOrder: ["keyA"],
                    CanonicalScopeRelativeMemberPaths: ["keyA", "valueA"]
                ),
                new(
                    JsonScope: "$.collectionB[*]",
                    ScopeKind: ScopeKind.Collection,
                    ImmediateParentJsonScope: "$",
                    CollectionAncestorsInOrder: [],
                    SemanticIdentityRelativePathsInOrder: ["keyB1", "keyB2"],
                    CanonicalScopeRelativeMemberPaths: ["keyB1", "keyB2", "valueB"]
                ),
            ];

            ContentTypeDefinition writeContent = new(
                MemberSelection: MemberSelection.IncludeOnly,
                Properties: [],
                Objects: [],
                Collections:
                [
                    new CollectionRule(
                        Name: "collectionA",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: [new PropertyRule("valueA")],
                        NestedObjects: null,
                        NestedCollections: null,
                        Extensions: null,
                        ItemFilter: null
                    ),
                    new CollectionRule(
                        Name: "collectionB",
                        MemberSelection: MemberSelection.IncludeOnly,
                        LogicalSchema: null,
                        Properties: [new PropertyRule("keyB1")],
                        NestedObjects: null,
                        NestedCollections: null,
                        Extensions: null,
                        ItemFilter: null
                    ),
                ],
                Extensions: []
            );

            _result = SemanticIdentityCompatibilityValidator.Validate(
                BuildProfile(writeContent),
                ResourceName,
                scopes
            );
        }

        [Test]
        public void It_should_return_two_failures()
        {
            _result.Should().HaveCount(2);
        }

        [Test]
        public void It_should_identify_collectionA_hidden_member()
        {
            _result
                .Single(f => f.JsonScope == "$.collectionA[*]")
                .HiddenCanonicalMemberPaths.Should()
                .Equal("keyA");
        }

        [Test]
        public void It_should_identify_collectionB_hidden_member()
        {
            // keyB1 is exposed; keyB2 is hidden
            _result
                .Single(f => f.JsonScope == "$.collectionB[*]")
                .HiddenCanonicalMemberPaths.Should()
                .Equal("keyB2");
        }
    }

    /// <summary>
    /// A requiredAssessments collection whose items are keyed by a reference.
    /// </summary>
    protected static IReadOnlyList<CompiledScopeDescriptor> RequiredAssessmentScopes =>
        [
            new(
                JsonScope: "$",
                ScopeKind: ScopeKind.Root,
                ImmediateParentJsonScope: null,
                CollectionAncestorsInOrder: [],
                SemanticIdentityRelativePathsInOrder: [],
                CanonicalScopeRelativeMemberPaths: ["graduationPlanTypeDescriptor"]
            ),
            new(
                JsonScope: "$.requiredAssessments[*]",
                ScopeKind: ScopeKind.Collection,
                ImmediateParentJsonScope: "$",
                CollectionAncestorsInOrder: [],
                SemanticIdentityRelativePathsInOrder:
                [
                    "assessmentReference.assessmentIdentifier",
                    "assessmentReference.namespace",
                ],
                CanonicalScopeRelativeMemberPaths:
                [
                    "assessmentReference.assessmentIdentifier",
                    "assessmentReference.namespace",
                ]
            ),
        ];

    protected static IReadOnlyList<HiddenSemanticIdentityMembersProfileDefinitionFailure> ValidateRequiredAssessments(
        MemberSelection collectionSelection,
        ObjectRule assessmentReferenceRule
    ) =>
        SemanticIdentityCompatibilityValidator.Validate(
            BuildProfile(
                new ContentTypeDefinition(
                    MemberSelection: MemberSelection.IncludeAll,
                    Properties: [],
                    Objects: [],
                    Collections:
                    [
                        new CollectionRule(
                            Name: "requiredAssessments",
                            MemberSelection: collectionSelection,
                            LogicalSchema: null,
                            Properties: null,
                            NestedObjects: [assessmentReferenceRule],
                            NestedCollections: null,
                            Extensions: null,
                            ItemFilter: null
                        ),
                    ],
                    Extensions: []
                )
            ),
            ResourceName,
            RequiredAssessmentScopes
        );

    [TestFixture]
    public class Given_ExcludeOnly_Collection_Rule_Listing_The_Key_Reference_As_An_Object
        : SemanticIdentityCompatibilityValidatorTests
    {
        private IReadOnlyList<HiddenSemanticIdentityMembersProfileDefinitionFailure> _result = null!;

        [SetUp]
        public void Setup()
        {
            _result = ValidateRequiredAssessments(
                MemberSelection.ExcludeOnly,
                new ObjectRule(
                    Name: "assessmentReference",
                    MemberSelection: MemberSelection.IncludeAll,
                    LogicalSchema: null,
                    Properties: null,
                    NestedObjects: null,
                    Collections: null,
                    Extensions: null
                )
            );
        }

        [Test]
        public void It_reports_every_key_member_under_the_excluded_object_as_hidden()
        {
            _result.Should().ContainSingle();
            _result[0].JsonScope.Should().Be("$.requiredAssessments[*]");
            _result[0]
                .HiddenCanonicalMemberPaths.Should()
                .BeEquivalentTo("assessmentReference.assessmentIdentifier", "assessmentReference.namespace");
        }
    }

    [TestFixture]
    public class Given_An_Object_Rule_That_Leaves_Out_One_Key_Member
        : SemanticIdentityCompatibilityValidatorTests
    {
        private IReadOnlyList<HiddenSemanticIdentityMembersProfileDefinitionFailure> _result = null!;

        [SetUp]
        public void Setup()
        {
            _result = ValidateRequiredAssessments(
                MemberSelection.IncludeAll,
                new ObjectRule(
                    Name: "assessmentReference",
                    MemberSelection: MemberSelection.IncludeOnly,
                    LogicalSchema: null,
                    Properties: [new PropertyRule("namespace")],
                    NestedObjects: null,
                    Collections: null,
                    Extensions: null
                )
            );
        }

        [Test]
        public void It_reports_the_key_member_the_object_rule_leaves_out()
        {
            _result.Should().ContainSingle();
            _result[0]
                .HiddenCanonicalMemberPaths.Should()
                .BeEquivalentTo("assessmentReference.assessmentIdentifier");
        }
    }

    [TestFixture]
    public class Given_IncludeOnly_Collection_Rule_Listing_The_Key_Reference_As_An_Object
        : SemanticIdentityCompatibilityValidatorTests
    {
        private IReadOnlyList<HiddenSemanticIdentityMembersProfileDefinitionFailure> _result = null!;

        [SetUp]
        public void Setup()
        {
            // An IncludeOnly rule includes the members it lists as <Object>.
            _result = ValidateRequiredAssessments(
                MemberSelection.IncludeOnly,
                new ObjectRule(
                    Name: "assessmentReference",
                    MemberSelection: MemberSelection.IncludeAll,
                    LogicalSchema: null,
                    Properties: null,
                    NestedObjects: null,
                    Collections: null,
                    Extensions: null
                )
            );
        }

        [Test]
        public void It_reports_no_hidden_key_member()
        {
            _result.Should().BeEmpty();
        }
    }

    [TestFixture]
    public class Given_IncludeOnly_Collection_Rule_Whose_Object_Rule_Leaves_Out_One_Key_Member
        : SemanticIdentityCompatibilityValidatorTests
    {
        private IReadOnlyList<HiddenSemanticIdentityMembersProfileDefinitionFailure> _result = null!;

        [SetUp]
        public void Setup()
        {
            _result = ValidateRequiredAssessments(
                MemberSelection.IncludeOnly,
                new ObjectRule(
                    Name: "assessmentReference",
                    MemberSelection: MemberSelection.IncludeOnly,
                    LogicalSchema: null,
                    Properties: [new PropertyRule("namespace")],
                    NestedObjects: null,
                    Collections: null,
                    Extensions: null
                )
            );
        }

        [Test]
        public void It_reports_the_key_member_the_object_rule_leaves_out()
        {
            _result.Should().ContainSingle();
            _result[0]
                .HiddenCanonicalMemberPaths.Should()
                .BeEquivalentTo("assessmentReference.assessmentIdentifier");
        }
    }

    /// <summary>
    /// Validates a requiredAssessments collection keyed by a three-segment path whose middle
    /// object, listed under the outer object's rule, has the given rule.
    /// </summary>
    protected static IReadOnlyList<HiddenSemanticIdentityMembersProfileDefinitionFailure> ValidateNestedKey(
        ObjectRule innerRule
    )
    {
        IReadOnlyList<CompiledScopeDescriptor> scopes =
        [
            RequiredAssessmentScopes[0],
            RequiredAssessmentScopes[1] with
            {
                SemanticIdentityRelativePathsInOrder = ["outer.inner.key"],
                CanonicalScopeRelativeMemberPaths = ["outer.inner.key", "outer.inner.other"],
            },
        ];
        return SemanticIdentityCompatibilityValidator.Validate(
            BuildProfile(
                new ContentTypeDefinition(
                    MemberSelection: MemberSelection.IncludeAll,
                    Properties: [],
                    Objects: [],
                    Collections:
                    [
                        new CollectionRule(
                            Name: "requiredAssessments",
                            MemberSelection: MemberSelection.IncludeOnly,
                            LogicalSchema: null,
                            Properties: null,
                            NestedObjects:
                            [
                                new ObjectRule(
                                    Name: "outer",
                                    MemberSelection: MemberSelection.IncludeOnly,
                                    LogicalSchema: null,
                                    Properties: null,
                                    NestedObjects: [innerRule],
                                    Collections: null,
                                    Extensions: null
                                ),
                            ],
                            NestedCollections: null,
                            Extensions: null,
                            ItemFilter: null
                        ),
                    ],
                    Extensions: []
                )
            ),
            ResourceName,
            scopes
        );
    }

    [TestFixture]
    public class Given_A_Nested_IncludeOnly_Object_Rule_Listing_The_Key_Object
        : SemanticIdentityCompatibilityValidatorTests
    {
        [Test]
        public void It_reports_no_hidden_key_member()
        {
            ValidateNestedKey(
                    new ObjectRule("inner", MemberSelection.IncludeAll, null, null, null, null, null)
                )
                .Should()
                .BeEmpty();
        }

        [Test]
        public void It_reports_the_key_member_the_inner_object_rule_leaves_out()
        {
            ValidateNestedKey(
                    new ObjectRule(
                        "inner",
                        MemberSelection.IncludeOnly,
                        null,
                        [new PropertyRule("other")],
                        null,
                        null,
                        null
                    )
                )
                .Should()
                .ContainSingle()
                .Which.HiddenCanonicalMemberPaths.Should()
                .BeEquivalentTo("outer.inner.key");
        }
    }

    /// <summary>
    /// A periods collection, keyed by periodName, inside the calendarReference object.
    /// </summary>
    internal static IReadOnlyList<CompiledScopeDescriptor> CollectionUnderObjectScopes =>
        [
            new(
                JsonScope: "$",
                ScopeKind: ScopeKind.Root,
                ImmediateParentJsonScope: null,
                CollectionAncestorsInOrder: [],
                SemanticIdentityRelativePathsInOrder: [],
                CanonicalScopeRelativeMemberPaths: ["entryDate"]
            ),
            new(
                JsonScope: "$.calendarReference",
                ScopeKind: ScopeKind.NonCollection,
                ImmediateParentJsonScope: "$",
                CollectionAncestorsInOrder: [],
                SemanticIdentityRelativePathsInOrder: [],
                CanonicalScopeRelativeMemberPaths: ["calendarCode"]
            ),
            new(
                JsonScope: "$.calendarReference.periods[*]",
                ScopeKind: ScopeKind.Collection,
                ImmediateParentJsonScope: "$.calendarReference",
                CollectionAncestorsInOrder: [],
                SemanticIdentityRelativePathsInOrder: ["periodName"],
                CanonicalScopeRelativeMemberPaths: ["periodName", "note"]
            ),
        ];

    /// <summary>
    /// An ExcludeOnly root that lists calendarReference, whose periods rule hides the item key.
    /// </summary>
    internal static ContentTypeDefinition ExcludeOnlyListingObjectWithKeyHidingCollection() =>
        new(
            MemberSelection: MemberSelection.ExcludeOnly,
            Properties: [],
            Objects:
            [
                new ObjectRule(
                    Name: "calendarReference",
                    MemberSelection: MemberSelection.IncludeAll,
                    LogicalSchema: null,
                    Properties: null,
                    NestedObjects: null,
                    Collections:
                    [
                        new CollectionRule(
                            Name: "periods",
                            MemberSelection: MemberSelection.IncludeOnly,
                            LogicalSchema: null,
                            Properties: [new PropertyRule("note")],
                            NestedObjects: null,
                            NestedCollections: null,
                            Extensions: null,
                            ItemFilter: null
                        ),
                    ],
                    Extensions: null
                ),
            ],
            Collections: [],
            Extensions: []
        );

    [TestFixture]
    public class Given_ExcludeOnly_Listing_An_Identity_Object_Whose_Collection_Hides_Its_Key
        : SemanticIdentityCompatibilityValidatorTests
    {
        [Test]
        public void It_reports_the_hidden_key_when_the_object_carries_resource_identity()
        {
            IReadOnlyList<HiddenSemanticIdentityMembersProfileDefinitionFailure> result =
                SemanticIdentityCompatibilityValidator.Validate(
                    BuildProfile(ExcludeOnlyListingObjectWithKeyHidingCollection()),
                    ResourceName,
                    CollectionUnderObjectScopes,
                    ["$.calendarReference.calendarCode", "$.entryDate"]
                );

            result.Should().ContainSingle();
            result[0].JsonScope.Should().Be("$.calendarReference.periods[*]");
            result[0].HiddenCanonicalMemberPaths.Should().BeEquivalentTo("periodName");
        }

        [Test]
        public void It_skips_the_collection_when_the_object_carries_no_identity()
        {
            SemanticIdentityCompatibilityValidator
                .Validate(
                    BuildProfile(ExcludeOnlyListingObjectWithKeyHidingCollection()),
                    ResourceName,
                    CollectionUnderObjectScopes,
                    ["$.entryDate"]
                )
                .Should()
                .BeEmpty();
        }
    }
}
