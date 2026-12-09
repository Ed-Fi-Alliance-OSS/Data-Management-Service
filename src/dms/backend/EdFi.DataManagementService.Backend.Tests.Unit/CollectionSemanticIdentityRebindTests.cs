// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Immutable;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Profile;
using EdFi.DataManagementService.Backend.Tests.Common;
using EdFi.DataManagementService.Backend.Tests.Unit.Profile;
using EdFi.DataManagementService.Core.External.Model;
using EdFi.DataManagementService.Core.Profile;
using FluentAssertions;
using NUnit.Framework;

namespace EdFi.DataManagementService.Backend.Tests.Unit;

[TestFixture]
[Parallelizable]
public class Given_RelationalWriteRowHelpers_RebindCollectionSemanticIdentity
{
    // CollectionSemanticIdentityEqualityTestPlans layout: [3] City (string, flag under test),
    // [4] Program_DocumentId, [5] TypeDescriptor_DescriptorId, [6] Amount.
    private const int CityBindingIndex = 3;

    [Test]
    public void It_copies_the_stored_spelling_of_a_case_variant_collated_member()
    {
        var rebound = Rebind(cityUsesSqlServerIdentityCollation: true, requestCity: "AUSTIN");

        rebound[CityBindingIndex].Should().Be(new FlattenedWriteValue.Literal("Austin"));
    }

    [Test]
    public void It_keeps_the_request_spelling_of_an_unflagged_member()
    {
        var rebound = Rebind(cityUsesSqlServerIdentityCollation: false, requestCity: "AUSTIN");

        rebound[CityBindingIndex].Should().Be(new FlattenedWriteValue.Literal("AUSTIN"));
    }

    [Test]
    public void It_keeps_a_value_matched_only_by_the_database_collation()
    {
        // "Straße" and "Strasse" are equal under SQL_Latin1_General_CP1_CI_AS but not under
        // OrdinalIgnoreCase, so the helper never rewrites a value the comparer calls different.
        var rebound = Rebind(
            cityUsesSqlServerIdentityCollation: true,
            requestCity: "Straße",
            storedCity: "Strasse"
        );

        rebound[CityBindingIndex].Should().Be(new FlattenedWriteValue.Literal("Straße"));
    }

    [Test]
    public void It_leaves_non_identity_values_as_requested()
    {
        var rebound = Rebind(cityUsesSqlServerIdentityCollation: true, requestCity: "AUSTIN");

        rebound[2].Should().Be(new FlattenedWriteValue.Literal(7));
        rebound[6].Should().Be(new FlattenedWriteValue.Literal(2.50m));
    }

    private static ImmutableArray<FlattenedWriteValue> Rebind(
        bool cityUsesSqlServerIdentityCollation,
        string requestCity,
        string storedCity = "Austin"
    )
    {
        var plan = CollectionSemanticIdentityEqualityTestPlans.Create(cityUsesSqlServerIdentityCollation);

        return RelationalWriteRowHelpers.RebindCollectionSemanticIdentity(
            plan,
            Row(requestCity, ordinal: 7, amount: 2.50m),
            Row(storedCity, ordinal: 0, amount: 1.00m)
        );
    }

    private static FlattenedWriteValue[] Row(string city, int ordinal, decimal amount) =>
        [
            new FlattenedWriteValue.Literal(50L),
            new FlattenedWriteValue.Literal(345L),
            new FlattenedWriteValue.Literal(ordinal),
            new FlattenedWriteValue.Literal(city),
            new FlattenedWriteValue.Literal(null),
            new FlattenedWriteValue.Literal(null),
            new FlattenedWriteValue.Literal(amount),
        ];
}

internal static class RequestAncestorAlignmentTestSupport
{
    public const string AddressesScope = "$.addresses[*]";
    public const string PeriodsScope = "$.addresses[*].periods[*]";
    public const string AlignedScope = "$.addresses[*]._ext.sample";

    public const string StateAbbreviationDescriptorMember = "stateAbbreviationDescriptor";
    public const int StateAbbreviationDescriptorId = 7;

    private static readonly QualifiedResourceName _stateAbbreviationDescriptorResource = new(
        "Ed-Fi",
        "StateAbbreviationDescriptor"
    );

    // AdapterFactoryTestFixtures: $.addresses[*] whose semantic identity is addressType at binding 3.
    // With withDescriptorMember, a stateAbbreviationDescriptor member at binding 4 precedes it.
    public static ResourceWritePlan WritePlan(
        bool addressTypeUsesSqlServerIdentityCollation,
        bool withDescriptorMember = false
    )
    {
        var writePlan = AdapterFactoryTestFixtures.BuildRootAndCollectionPlan();
        var collectionPlan = writePlan.TablePlansInDependencyOrder[1];
        var addressTypeBinding = collectionPlan.ColumnBindings[3];
        var flaggedCollectionPlan = collectionPlan with
        {
            ColumnBindings = collectionPlan.ColumnBindings.SetItem(
                3,
                addressTypeBinding with
                {
                    Column = addressTypeBinding.Column with
                    {
                        UsesSqlServerIdentityCollation = addressTypeUsesSqlServerIdentityCollation,
                    },
                }
            ),
        };

        if (withDescriptorMember)
        {
            flaggedCollectionPlan = WithStateAbbreviationDescriptorMember(flaggedCollectionPlan);
        }

        return new ResourceWritePlan(
            writePlan.Model,
            [writePlan.TablePlansInDependencyOrder[0], flaggedCollectionPlan]
        );
    }

    private static TableWritePlan WithStateAbbreviationDescriptorMember(TableWritePlan collectionPlan)
    {
        var descriptorPath = new JsonPathExpression(
            "$.stateAbbreviationDescriptor",
            [new JsonPathSegment.Property(StateAbbreviationDescriptorMember)]
        );
        var descriptorColumn = new DbColumnModel(
            ColumnName: new DbColumnName("StateAbbreviationDescriptor_DescriptorId"),
            Kind: ColumnKind.DescriptorFk,
            ScalarType: new RelationalScalarType(ScalarKind.Int32),
            IsNullable: false,
            SourceJsonPath: descriptorPath,
            TargetResource: _stateAbbreviationDescriptorResource
        );
        var tableModel = collectionPlan.TableModel;
        var mergePlan = collectionPlan.CollectionMergePlan!;

        return collectionPlan with
        {
            TableModel = tableModel with
            {
                Columns = [.. tableModel.Columns, descriptorColumn],
                IdentityMetadata = tableModel.IdentityMetadata with
                {
                    SemanticIdentityBindings =
                    [
                        new CollectionSemanticIdentityBinding(descriptorPath, descriptorColumn.ColumnName),
                        .. tableModel.IdentityMetadata.SemanticIdentityBindings,
                    ],
                },
            },
            ColumnBindings =
            [
                .. collectionPlan.ColumnBindings,
                new WriteColumnBinding(
                    descriptorColumn,
                    new WriteValueSource.DescriptorReference(
                        _stateAbbreviationDescriptorResource,
                        descriptorPath,
                        DescriptorValuePath: null
                    ),
                    "StateAbbreviationDescriptor_DescriptorId"
                ),
            ],
            CollectionMergePlan = mergePlan with
            {
                SemanticIdentityBindings =
                [
                    new CollectionMergeSemanticIdentityBinding(descriptorPath, 4),
                    .. mergePlan.SemanticIdentityBindings,
                ],
            },
        };
    }

    public const string ClassPeriodNameMember = "classPeriodReference.classPeriodName";

    // WritePlan(addressTypeUsesSqlServerIdentityCollation) plus a classPeriodReference member at
    // binding 4 that precedes addressType. The member binds ClassPeriod_DocumentId, an unflagged
    // DocumentFk, and stores its natural key in the flagged ClassPeriod_ClassPeriodName copy column.
    public static ResourceWritePlan ReferenceWritePlan(bool addressTypeUsesSqlServerIdentityCollation = true)
    {
        var writePlan = WritePlan(addressTypeUsesSqlServerIdentityCollation);
        var collectionPlan = writePlan.TablePlansInDependencyOrder[1];
        var tableModel = collectionPlan.TableModel;
        var mergePlan = collectionPlan.CollectionMergePlan!;
        var classPeriodResource = new QualifiedResourceName("Ed-Fi", "ClassPeriod");
        var memberPath = new JsonPathExpression(
            "$.classPeriodReference.classPeriodName",
            [
                new JsonPathSegment.Property("classPeriodReference"),
                new JsonPathSegment.Property("classPeriodName"),
            ]
        );
        var documentIdColumn = new DbColumnModel(
            ColumnName: new DbColumnName("ClassPeriod_DocumentId"),
            Kind: ColumnKind.DocumentFk,
            ScalarType: new RelationalScalarType(ScalarKind.Int64),
            IsNullable: false,
            SourceJsonPath: null,
            TargetResource: classPeriodResource
        );
        var classPeriodNameColumn = new DbColumnModel(
            ColumnName: new DbColumnName("ClassPeriod_ClassPeriodName"),
            Kind: ColumnKind.Scalar,
            ScalarType: new RelationalScalarType(ScalarKind.String, MaxLength: 60),
            IsNullable: false,
            SourceJsonPath: null,
            TargetResource: null
        )
        {
            UsesSqlServerIdentityCollation = true,
        };
        var referenceCollectionPlan = collectionPlan with
        {
            TableModel = tableModel with
            {
                Columns = [.. tableModel.Columns, documentIdColumn, classPeriodNameColumn],
                IdentityMetadata = tableModel.IdentityMetadata with
                {
                    SemanticIdentityBindings =
                    [
                        new CollectionSemanticIdentityBinding(memberPath, documentIdColumn.ColumnName),
                        .. tableModel.IdentityMetadata.SemanticIdentityBindings,
                    ],
                },
            },
            ColumnBindings =
            [
                .. collectionPlan.ColumnBindings,
                new WriteColumnBinding(
                    documentIdColumn,
                    new WriteValueSource.DocumentReference(0),
                    "ClassPeriod_DocumentId"
                ),
            ],
            CollectionMergePlan = mergePlan with
            {
                SemanticIdentityBindings =
                [
                    new CollectionMergeSemanticIdentityBinding(memberPath, 4),
                    .. mergePlan.SemanticIdentityBindings,
                ],
            },
        };
        var documentReferenceBinding = new DocumentReferenceBinding(
            IsIdentityComponent: false,
            ReferenceObjectPath: new JsonPathExpression(
                "$.addresses[*].classPeriodReference",
                [
                    new JsonPathSegment.Property("addresses"),
                    new JsonPathSegment.AnyArrayElement(),
                    new JsonPathSegment.Property("classPeriodReference"),
                ]
            ),
            Table: tableModel.Table,
            FkColumn: documentIdColumn.ColumnName,
            TargetResource: classPeriodResource,
            IdentityBindings:
            [
                new ReferenceIdentityBinding(
                    new JsonPathExpression(
                        "$.classPeriodName",
                        [new JsonPathSegment.Property("classPeriodName")]
                    ),
                    new JsonPathExpression(
                        "$.addresses[*].classPeriodReference.classPeriodName",
                        [
                            new JsonPathSegment.Property("addresses"),
                            new JsonPathSegment.AnyArrayElement(),
                            new JsonPathSegment.Property("classPeriodReference"),
                            new JsonPathSegment.Property("classPeriodName"),
                        ]
                    ),
                    classPeriodNameColumn.ColumnName
                ),
            ]
        );

        return new ResourceWritePlan(
            writePlan.Model with
            {
                TablesInDependencyOrder = [writePlan.Model.Root, referenceCollectionPlan.TableModel],
                DocumentReferenceBindings = [documentReferenceBinding],
            },
            [writePlan.TablePlansInDependencyOrder[0], referenceCollectionPlan]
        );
    }

    public static ImmutableArray<SemanticIdentityPart> ReferenceIdentity(
        string classPeriodName,
        string addressType
    ) =>
        [
            new SemanticIdentityPart(
                ClassPeriodNameMember,
                JsonValue.Create(classPeriodName),
                IsPresent: true
            ),
            new SemanticIdentityPart("addressType", JsonValue.Create(addressType), IsPresent: true),
        ];

    // The request resolves requestUri to StateAbbreviationDescriptorId and the stored projection holds
    // storedUri for that id, as either engine would for two spellings that differ only in letter case.
    public static FlatteningResolvedReferenceLookupSet DescriptorLookups(
        ResourceWritePlan writePlan,
        string requestUri,
        string storedUri
    )
    {
        var path = new JsonPath("$.addresses[0].stateAbbreviationDescriptor");

        return FlatteningResolvedReferenceLookupSet.Create(
            writePlan,
            ResolvedReferenceSets.Create(
                successfulDescriptorReferencesByPath: new Dictionary<JsonPath, ResolvedDescriptorReference>
                {
                    [path] = new ResolvedDescriptorReference(
                        Reference: new DescriptorReference(
                            ResourceInfo: new BaseResourceInfo(
                                new ProjectName("Ed-Fi"),
                                new ResourceName("StateAbbreviationDescriptor"),
                                true
                            ),
                            DocumentIdentity: new DocumentIdentity([
                                new DocumentIdentityElement(new JsonPath("$.descriptor"), requestUri),
                            ]),
                            Path: path
                        ),
                        DescriptorId: StateAbbreviationDescriptorId,
                        DocumentId: 5000000000L + StateAbbreviationDescriptorId,
                        ResourceKeyId: 1
                    ),
                }
            ),
            storedDescriptorRows:
            [
                new HydratedDescriptorRows([new DescriptorUriRow(StateAbbreviationDescriptorId, storedUri)]),
            ]
        );
    }

    public static FlatteningResolvedReferenceLookupSet NoLookups(ResourceWritePlan writePlan) =>
        FlatteningResolvedReferenceLookupSet.Create(writePlan, ResolvedReferenceSets.Create());

    // The request's classPeriodReference on $.addresses[0] resolves to documentId, whatever its spelling.
    public static FlatteningResolvedReferenceLookupSet ReferenceLookups(
        ResourceWritePlan writePlan,
        string requestClassPeriodName,
        long documentId
    )
    {
        var path = new JsonPath("$.addresses[0].classPeriodReference");

        return FlatteningResolvedReferenceLookupSet.Create(
            writePlan,
            ResolvedReferenceSets.Create(
                successfulDocumentReferencesByPath: new Dictionary<JsonPath, ResolvedDocumentReference>
                {
                    [path] = new ResolvedDocumentReference(
                        new DocumentReference(
                            new BaseResourceInfo(
                                new ProjectName("Ed-Fi"),
                                new ResourceName("ClassPeriod"),
                                false
                            ),
                            new DocumentIdentity([
                                new DocumentIdentityElement(
                                    new JsonPath("$.classPeriodName"),
                                    requestClassPeriodName
                                ),
                            ]),
                            path
                        ),
                        documentId,
                        ResourceKeyId: 1
                    ),
                }
            )
        );
    }

    // The hydrated rows of the ReferenceWritePlan collection table, one per stored classPeriodReference,
    // each holding the document id and the natural-key spelling the row stores.
    public static RelationalWriteCurrentState ReferenceCurrentState(
        ResourceWritePlan writePlan,
        params (long DocumentId, string ClassPeriodName)[] storedReferences
    )
    {
        var rootTable = writePlan.TablePlansInDependencyOrder[0].TableModel;
        var collectionTable = writePlan.TablePlansInDependencyOrder[1].TableModel;
        var columnNames = collectionTable.Columns.Select(column => column.ColumnName.Value).ToList();
        var documentIdOrdinal = columnNames.IndexOf("ClassPeriod_DocumentId");
        var classPeriodNameOrdinal = columnNames.IndexOf("ClassPeriod_ClassPeriodName");

        return new RelationalWriteCurrentState(
            new DocumentMetadataRow(
                345L,
                Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb"),
                44L,
                new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero),
                1
            ),
            [
                new HydratedTableRows(rootTable, []),
                new HydratedTableRows(
                    collectionTable,
                    [
                        .. storedReferences.Select(reference =>
                        {
                            var row = new object?[columnNames.Count];
                            row[documentIdOrdinal] = reference.DocumentId;
                            row[classPeriodNameOrdinal] = reference.ClassPeriodName;
                            return row;
                        }),
                    ]
                ),
            ],
            []
        );
    }

    public static ImmutableArray<SemanticIdentityPart> Identity(string relativePath, string value) =>
        [new SemanticIdentityPart(relativePath, JsonValue.Create(value), IsPresent: true)];

    public static ImmutableArray<SemanticIdentityPart> MixedIdentity(string stateUri, string addressType) =>
        [
            new SemanticIdentityPart(
                StateAbbreviationDescriptorMember,
                JsonValue.Create(stateUri),
                IsPresent: true
            ),
            new SemanticIdentityPart("addressType", JsonValue.Create(addressType), IsPresent: true),
        ];

    public static ImmutableArray<AncestorCollectionInstance> AddressAncestors(
        ImmutableArray<SemanticIdentityPart> addressIdentity
    ) => [new AncestorCollectionInstance(AddressesScope, addressIdentity)];

    public static ProfileAppliedWriteRequest Request(string requestAddressType) =>
        Request(Identity("addressType", requestAddressType));

    public static ProfileAppliedWriteRequest Request(
        ImmutableArray<SemanticIdentityPart> requestAddressIdentity
    ) =>
        new(
            WritableRequestBody: new JsonObject(),
            RootResourceCreatable: true,
            RequestScopeStates:
            [
                new RequestScopeState(
                    new ScopeInstanceAddress("$", []),
                    ProfileVisibilityKind.VisiblePresent,
                    true
                ),
                new RequestScopeState(
                    new ScopeInstanceAddress(AlignedScope, AddressAncestors(requestAddressIdentity)),
                    ProfileVisibilityKind.VisiblePresent,
                    true
                ),
            ],
            VisibleRequestCollectionItems:
            [
                new VisibleRequestCollectionItem(
                    new CollectionRowAddress(
                        AddressesScope,
                        new ScopeInstanceAddress("$", []),
                        requestAddressIdentity
                    ),
                    true,
                    "$.addresses[0]"
                ),
                new VisibleRequestCollectionItem(
                    new CollectionRowAddress(
                        PeriodsScope,
                        new ScopeInstanceAddress(AddressesScope, AddressAncestors(requestAddressIdentity)),
                        Identity("periodName", "First")
                    ),
                    true,
                    "$.addresses[0].periods[0]"
                ),
            ]
        );

    public static ProfileAppliedWriteContext StoredContext(
        ProfileAppliedWriteRequest request,
        params string[] storedAddressTypes
    ) =>
        StoredContext(
            request,
            [.. storedAddressTypes.Select(addressType => Identity("addressType", addressType))]
        );

    public static ProfileAppliedWriteContext StoredContext(
        ProfileAppliedWriteRequest request,
        params ImmutableArray<SemanticIdentityPart>[] storedAddressIdentities
    ) =>
        new(
            request,
            new JsonObject(),
            [],
            [
                .. storedAddressIdentities.Select(addressIdentity => new VisibleStoredCollectionRow(
                    new CollectionRowAddress(
                        AddressesScope,
                        new ScopeInstanceAddress("$", []),
                        addressIdentity
                    ),
                    []
                )),
            ]
        );

    public static ProfileAppliedWriteRequest Align(
        bool addressTypeUsesSqlServerIdentityCollation,
        string requestAddressType,
        params string[] storedAddressTypes
    )
    {
        var request = Request(requestAddressType);
        var writePlan = WritePlan(addressTypeUsesSqlServerIdentityCollation);

        return RelationalWriteProfileMergeSynthesizer.AlignRequestAncestorsToStoredIdentities(
            request,
            StoredContext(request, storedAddressTypes),
            writePlan,
            NoLookups(writePlan),
            currentState: null
        );
    }

    public static string AncestorValue(ScopeInstanceAddress address) =>
        address
            .AncestorCollectionInstances.Single()
            .SemanticIdentityInOrder.Single()
            .Value!.GetValue<string>();

    public static string[] AncestorValues(ScopeInstanceAddress address) =>
        [
            .. address
                .AncestorCollectionInstances.Single()
                .SemanticIdentityInOrder.Select(part => part.Value!.GetValue<string>()),
        ];
}

[TestFixture]
[Parallelizable]
public class Given_request_ancestor_alignment_for_a_parent_recased_on_a_collated_column
{
    private ProfileAppliedWriteRequest _aligned = null!;

    [SetUp]
    public void Setup() =>
        _aligned = RequestAncestorAlignmentTestSupport.Align(
            addressTypeUsesSqlServerIdentityCollation: true,
            requestAddressType: "HOME",
            "Home",
            "Work"
        );

    [Test]
    public void It_aligns_the_parent_address_of_a_nested_request_item() =>
        RequestAncestorAlignmentTestSupport
            .AncestorValue(_aligned.VisibleRequestCollectionItems[1].Address.ParentAddress)
            .Should()
            .Be("Home");

    [Test]
    public void It_aligns_the_ancestors_of_a_request_scope_state() =>
        RequestAncestorAlignmentTestSupport
            .AncestorValue(_aligned.RequestScopeStates[1].Address)
            .Should()
            .Be("Home");

    [Test]
    public void It_keeps_the_request_spelling_of_the_item_own_identity() =>
        _aligned
            .VisibleRequestCollectionItems[0]
            .Address.SemanticIdentityInOrder.Single()
            .Value!.GetValue<string>()
            .Should()
            .Be("HOME");
}

[TestFixture]
[Parallelizable]
public class Given_request_ancestor_alignment_that_must_leave_the_request_unchanged
{
    [Test]
    public void It_returns_the_same_request_for_an_unflagged_column()
    {
        var request = RequestAncestorAlignmentTestSupport.Request("HOME");
        var writePlan = RequestAncestorAlignmentTestSupport.WritePlan(
            addressTypeUsesSqlServerIdentityCollation: false
        );

        RelationalWriteProfileMergeSynthesizer
            .AlignRequestAncestorsToStoredIdentities(
                request,
                RequestAncestorAlignmentTestSupport.StoredContext(request, "Home"),
                writePlan,
                RequestAncestorAlignmentTestSupport.NoLookups(writePlan),
                currentState: null
            )
            .Should()
            .BeSameAs(request);
    }

    [Test]
    public void It_returns_the_same_request_for_a_create()
    {
        var request = RequestAncestorAlignmentTestSupport.Request("HOME");
        var writePlan = RequestAncestorAlignmentTestSupport.WritePlan(
            addressTypeUsesSqlServerIdentityCollation: true
        );

        RelationalWriteProfileMergeSynthesizer
            .AlignRequestAncestorsToStoredIdentities(
                request,
                profileAppliedContext: null,
                writePlan,
                RequestAncestorAlignmentTestSupport.NoLookups(writePlan),
                currentState: null
            )
            .Should()
            .BeSameAs(request);
    }

    [TestCase("Work", TestName = "No stored row matches")]
    [TestCase("Home", "HOME", TestName = "Two stored rows match ambiguously")]
    public void It_keeps_the_request_ancestor(params string[] storedAddressTypes)
    {
        var aligned = RequestAncestorAlignmentTestSupport.Align(
            addressTypeUsesSqlServerIdentityCollation: true,
            requestAddressType: "HOME",
            storedAddressTypes
        );

        RequestAncestorAlignmentTestSupport
            .AncestorValue(aligned.VisibleRequestCollectionItems[1].Address.ParentAddress)
            .Should()
            .Be("HOME");
        RequestAncestorAlignmentTestSupport
            .AncestorValue(aligned.RequestScopeStates[1].Address)
            .Should()
            .Be("HOME");
    }
}

[TestFixture]
[Parallelizable]
public class Given_request_ancestor_alignment_for_a_parent_recased_on_a_collated_column_and_a_descriptor
{
    private const string RequestStateUri = "uri://ed-fi.org/StateAbbreviationDescriptor#tx";
    private const string StoredStateUri = "uri://ed-fi.org/StateAbbreviationDescriptor#TX";

    private ProfileAppliedWriteRequest _aligned = null!;

    [SetUp]
    public void Setup()
    {
        var request = RequestAncestorAlignmentTestSupport.Request(
            RequestAncestorAlignmentTestSupport.MixedIdentity(RequestStateUri, "HOME")
        );
        var writePlan = RequestAncestorAlignmentTestSupport.WritePlan(
            addressTypeUsesSqlServerIdentityCollation: true,
            withDescriptorMember: true
        );

        _aligned = RelationalWriteProfileMergeSynthesizer.AlignRequestAncestorsToStoredIdentities(
            request,
            RequestAncestorAlignmentTestSupport.StoredContext(
                request,
                RequestAncestorAlignmentTestSupport.MixedIdentity(StoredStateUri, "Home"),
                RequestAncestorAlignmentTestSupport.MixedIdentity(StoredStateUri, "Work")
            ),
            writePlan,
            RequestAncestorAlignmentTestSupport.DescriptorLookups(writePlan, RequestStateUri, StoredStateUri),
            currentState: null
        );
    }

    [Test]
    public void It_aligns_the_parent_address_of_a_nested_request_item() =>
        RequestAncestorAlignmentTestSupport
            .AncestorValues(_aligned.VisibleRequestCollectionItems[1].Address.ParentAddress)
            .Should()
            .Equal(StoredStateUri, "Home");

    [Test]
    public void It_aligns_the_ancestors_of_a_request_scope_state() =>
        RequestAncestorAlignmentTestSupport
            .AncestorValues(_aligned.RequestScopeStates[1].Address)
            .Should()
            .Equal(StoredStateUri, "Home");
}

[TestFixture]
[Parallelizable]
public class Given_request_ancestor_alignment_for_a_parent_whose_descriptor_resolves_to_another_id
{
    private const string RequestStateUri = "uri://ed-fi.org/StateAbbreviationDescriptor#TX";
    private const string StoredStateUri = "uri://ed-fi.org/StateAbbreviationDescriptor#OK";

    private ProfileAppliedWriteRequest _aligned = null!;

    [SetUp]
    public void Setup()
    {
        var request = RequestAncestorAlignmentTestSupport.Request(
            RequestAncestorAlignmentTestSupport.MixedIdentity(RequestStateUri, "HOME")
        );
        var writePlan = RequestAncestorAlignmentTestSupport.WritePlan(
            addressTypeUsesSqlServerIdentityCollation: true,
            withDescriptorMember: true
        );

        // The stored projection maps the resolved id to the request's spelling, so the stored #OK
        // resolves to nothing and compares by its text.
        _aligned = RelationalWriteProfileMergeSynthesizer.AlignRequestAncestorsToStoredIdentities(
            request,
            RequestAncestorAlignmentTestSupport.StoredContext(
                request,
                RequestAncestorAlignmentTestSupport.MixedIdentity(StoredStateUri, "Home")
            ),
            writePlan,
            RequestAncestorAlignmentTestSupport.DescriptorLookups(
                writePlan,
                RequestStateUri,
                RequestStateUri
            ),
            currentState: null
        );
    }

    [Test]
    public void It_keeps_the_request_ancestor() =>
        RequestAncestorAlignmentTestSupport
            .AncestorValues(_aligned.VisibleRequestCollectionItems[1].Address.ParentAddress)
            .Should()
            .Equal(RequestStateUri, "HOME");
}

/// <summary>
/// PostgreSQL flags no column, and both engines resolve a descriptor URI without regard to letter
/// case, so a parent whose key holds a descriptor aligns through the descriptor alone. Its other
/// members still compare exactly.
/// </summary>
[TestFixture]
[Parallelizable]
public class Given_request_ancestor_alignment_for_a_parent_recased_in_a_descriptor_beside_an_unflagged_column
{
    private const string RequestStateUri = "uri://ed-fi.org/StateAbbreviationDescriptor#tx";
    private const string StoredStateUri = "uri://ed-fi.org/StateAbbreviationDescriptor#TX";

    [Test]
    public void It_aligns_the_parent_address_of_a_nested_request_item() =>
        RequestAncestorAlignmentTestSupport
            .AncestorValues(Align("Home").VisibleRequestCollectionItems[1].Address.ParentAddress)
            .Should()
            .Equal(StoredStateUri, "Home");

    [Test]
    public void It_aligns_the_ancestors_of_a_request_scope_state() =>
        RequestAncestorAlignmentTestSupport
            .AncestorValues(Align("Home").RequestScopeStates[1].Address)
            .Should()
            .Equal(StoredStateUri, "Home");

    [Test]
    public void It_keeps_the_request_ancestor_when_the_unflagged_member_differs_in_case() =>
        RequestAncestorAlignmentTestSupport
            .AncestorValues(Align("HOME").VisibleRequestCollectionItems[1].Address.ParentAddress)
            .Should()
            .Equal(RequestStateUri, "HOME");

    private static ProfileAppliedWriteRequest Align(string requestAddressType)
    {
        var request = RequestAncestorAlignmentTestSupport.Request(
            RequestAncestorAlignmentTestSupport.MixedIdentity(RequestStateUri, requestAddressType)
        );
        var writePlan = RequestAncestorAlignmentTestSupport.WritePlan(
            addressTypeUsesSqlServerIdentityCollation: false,
            withDescriptorMember: true
        );

        return RelationalWriteProfileMergeSynthesizer.AlignRequestAncestorsToStoredIdentities(
            request,
            RequestAncestorAlignmentTestSupport.StoredContext(
                request,
                RequestAncestorAlignmentTestSupport.MixedIdentity(StoredStateUri, "Home"),
                RequestAncestorAlignmentTestSupport.MixedIdentity(StoredStateUri, "Work")
            ),
            writePlan,
            RequestAncestorAlignmentTestSupport.DescriptorLookups(writePlan, RequestStateUri, StoredStateUri),
            currentState: null
        );
    }
}

[TestFixture]
[Parallelizable]
public class Given_request_ancestor_alignment_for_a_parent_recased_on_a_collated_column_and_a_reference
{
    private ProfileAppliedWriteRequest _aligned = null!;

    [SetUp]
    public void Setup()
    {
        // The reference member binds an unflagged DocumentFk, so only its flagged identity copy column
        // lets the recased natural key "PERIOD 1" compare equal to the stored "Period 1".
        var request = RequestAncestorAlignmentTestSupport.Request(
            RequestAncestorAlignmentTestSupport.ReferenceIdentity("PERIOD 1", "HOME")
        );
        var writePlan = RequestAncestorAlignmentTestSupport.ReferenceWritePlan();

        _aligned = RelationalWriteProfileMergeSynthesizer.AlignRequestAncestorsToStoredIdentities(
            request,
            RequestAncestorAlignmentTestSupport.StoredContext(
                request,
                RequestAncestorAlignmentTestSupport.ReferenceIdentity("Period 1", "Home"),
                RequestAncestorAlignmentTestSupport.ReferenceIdentity("Period 1", "Work")
            ),
            writePlan,
            RequestAncestorAlignmentTestSupport.NoLookups(writePlan),
            currentState: null
        );
    }

    [Test]
    public void It_aligns_the_parent_address_of_a_nested_request_item() =>
        RequestAncestorAlignmentTestSupport
            .AncestorValues(_aligned.VisibleRequestCollectionItems[1].Address.ParentAddress)
            .Should()
            .Equal("Period 1", "Home");

    [Test]
    public void It_aligns_the_ancestors_of_a_request_scope_state() =>
        RequestAncestorAlignmentTestSupport
            .AncestorValues(_aligned.RequestScopeStates[1].Address)
            .Should()
            .Equal("Period 1", "Home");
}

/// <summary>
/// A collection whose only member compared under the SQL Server identity collation is a reference
/// natural key, such as a GraduationPlan requiredAssessments item keyed by its assessment reference,
/// binds every reference member to the unflagged document id column. It is still aligned, because
/// the natural key compares as its flagged identity copy column.
/// </summary>
[TestFixture]
[Parallelizable]
public class Given_request_ancestor_alignment_for_a_parent_recased_only_in_a_reference
{
    private ProfileAppliedWriteRequest _aligned = null!;

    [SetUp]
    public void Setup()
    {
        var request = RequestAncestorAlignmentTestSupport.Request(
            RequestAncestorAlignmentTestSupport.ReferenceIdentity("PERIOD 1", "Home")
        );
        var writePlan = RequestAncestorAlignmentTestSupport.ReferenceWritePlan(
            addressTypeUsesSqlServerIdentityCollation: false
        );

        _aligned = RelationalWriteProfileMergeSynthesizer.AlignRequestAncestorsToStoredIdentities(
            request,
            RequestAncestorAlignmentTestSupport.StoredContext(
                request,
                RequestAncestorAlignmentTestSupport.ReferenceIdentity("Period 1", "Home"),
                RequestAncestorAlignmentTestSupport.ReferenceIdentity("Period 1", "Work")
            ),
            writePlan,
            RequestAncestorAlignmentTestSupport.NoLookups(writePlan),
            currentState: null
        );
    }

    [Test]
    public void It_aligns_the_parent_address_of_a_nested_request_item() =>
        RequestAncestorAlignmentTestSupport
            .AncestorValues(_aligned.VisibleRequestCollectionItems[1].Address.ParentAddress)
            .Should()
            .Equal("Period 1", "Home");

    [Test]
    public void It_aligns_the_ancestors_of_a_request_scope_state() =>
        RequestAncestorAlignmentTestSupport
            .AncestorValues(_aligned.RequestScopeStates[1].Address)
            .Should()
            .Equal("Period 1", "Home");
}

/// <summary>
/// SQL Server resolves a reference to a document under its identity collation, which equates spellings
/// such as Straße and Strasse that differ by more than letter case, and the collection planner matches
/// the item by that document id. The ancestor alignment compares a reference member by the same id: the
/// request's from its resolved reference and the stored row's from the current row that stores its
/// natural key.
/// </summary>
[TestFixture]
[Parallelizable]
public class Given_request_ancestor_alignment_for_a_parent_whose_reference_resolves_to_the_stored_document
{
    private ProfileAppliedWriteRequest _aligned = null!;

    [SetUp]
    public void Setup()
    {
        var request = RequestAncestorAlignmentTestSupport.Request(
            RequestAncestorAlignmentTestSupport.ReferenceIdentity("Strasse", "Home")
        );
        var writePlan = RequestAncestorAlignmentTestSupport.ReferenceWritePlan(
            addressTypeUsesSqlServerIdentityCollation: false
        );

        _aligned = RelationalWriteProfileMergeSynthesizer.AlignRequestAncestorsToStoredIdentities(
            request,
            RequestAncestorAlignmentTestSupport.StoredContext(
                request,
                RequestAncestorAlignmentTestSupport.ReferenceIdentity("Straße", "Home"),
                RequestAncestorAlignmentTestSupport.ReferenceIdentity("Straße", "Work")
            ),
            writePlan,
            RequestAncestorAlignmentTestSupport.ReferenceLookups(writePlan, "Strasse", documentId: 101),
            RequestAncestorAlignmentTestSupport.ReferenceCurrentState(
                writePlan,
                (101, "Straße"),
                (101, "Straße")
            )
        );
    }

    [Test]
    public void It_aligns_the_parent_address_of_a_nested_request_item() =>
        RequestAncestorAlignmentTestSupport
            .AncestorValues(_aligned.VisibleRequestCollectionItems[1].Address.ParentAddress)
            .Should()
            .Equal("Straße", "Home");

    [Test]
    public void It_aligns_the_ancestors_of_a_request_scope_state() =>
        RequestAncestorAlignmentTestSupport
            .AncestorValues(_aligned.RequestScopeStates[1].Address)
            .Should()
            .Equal("Straße", "Home");

    [Test]
    public void It_keeps_the_request_spelling_of_the_item_own_identity() =>
        _aligned
            .VisibleRequestCollectionItems[0]
            .Address.SemanticIdentityInOrder.Select(part => part.Value!.GetValue<string>())
            .Should()
            .Equal("Strasse", "Home");
}

/// <summary>
/// A resolved reference is matched by its document id alone, so a stored row whose natural key the
/// identity comparer calls equal, but which stores another document, is not the request's parent, and
/// two stored rows of one document and parent leave the parent ambiguous.
/// </summary>
[TestFixture]
[Parallelizable]
public class Given_request_ancestor_alignment_for_a_parent_whose_reference_resolves_to_no_single_stored_row
{
    [Test]
    public void It_keeps_the_request_ancestor_when_the_stored_row_stores_another_document()
    {
        var aligned = Align(
            requestClassPeriodName: "PERIOD 1",
            requestDocumentId: 102,
            storedRows: [(101, "Period 1")]
        );

        RequestAncestorAlignmentTestSupport
            .AncestorValues(aligned.RequestScopeStates[1].Address)
            .Should()
            .Equal("PERIOD 1", "Home");
    }

    [Test]
    public void It_keeps_the_request_ancestor_when_two_stored_rows_store_its_document()
    {
        var aligned = Align(
            requestClassPeriodName: "Strasse",
            requestDocumentId: 101,
            storedRows: [(101, "Straße"), (101, "STRASSE")]
        );

        RequestAncestorAlignmentTestSupport
            .AncestorValues(aligned.RequestScopeStates[1].Address)
            .Should()
            .Equal("Strasse", "Home");
    }

    private static ProfileAppliedWriteRequest Align(
        string requestClassPeriodName,
        long requestDocumentId,
        (long DocumentId, string ClassPeriodName)[] storedRows
    )
    {
        var request = RequestAncestorAlignmentTestSupport.Request(
            RequestAncestorAlignmentTestSupport.ReferenceIdentity(requestClassPeriodName, "Home")
        );
        var writePlan = RequestAncestorAlignmentTestSupport.ReferenceWritePlan(
            addressTypeUsesSqlServerIdentityCollation: false
        );

        return RelationalWriteProfileMergeSynthesizer.AlignRequestAncestorsToStoredIdentities(
            request,
            RequestAncestorAlignmentTestSupport.StoredContext(
                request,
                [
                    .. storedRows.Select(row =>
                        RequestAncestorAlignmentTestSupport.ReferenceIdentity(row.ClassPeriodName, "Home")
                    ),
                ]
            ),
            writePlan,
            RequestAncestorAlignmentTestSupport.ReferenceLookups(
                writePlan,
                requestClassPeriodName,
                requestDocumentId
            ),
            RequestAncestorAlignmentTestSupport.ReferenceCurrentState(writePlan, storedRows)
        );
    }
}

/// <summary>
/// Visible stored rows are indexed by their parent ancestor chain as well as their identity, so two
/// rows with one identity under different parents are not ambiguous, and an ancestor aligns to the row
/// under its own, already aligned, parent.
/// </summary>
[TestFixture]
[Parallelizable]
public class Given_request_ancestor_alignment_for_a_parent_whose_identity_two_parents_hold
{
    private const string ParentsScope = "$.parents[*]";

    private ProfileAppliedWriteRequest _aligned = null!;

    [SetUp]
    public void Setup()
    {
        var request = new ProfileAppliedWriteRequest(
            WritableRequestBody: new JsonObject(),
            RootResourceCreatable: true,
            RequestScopeStates:
            [
                new RequestScopeState(
                    new ScopeInstanceAddress(
                        RequestAncestorAlignmentTestSupport.AlignedScope,
                        [
                            .. ParentChain("B"),
                            new AncestorCollectionInstance(
                                RequestAncestorAlignmentTestSupport.AddressesScope,
                                RequestAncestorAlignmentTestSupport.Identity("addressType", "HOME")
                            ),
                        ]
                    ),
                    ProfileVisibilityKind.VisiblePresent,
                    true
                ),
            ],
            VisibleRequestCollectionItems: []
        );
        var writePlan = RequestAncestorAlignmentTestSupport.WritePlan(
            addressTypeUsesSqlServerIdentityCollation: true
        );

        _aligned = RelationalWriteProfileMergeSynthesizer.AlignRequestAncestorsToStoredIdentities(
            request,
            new ProfileAppliedWriteContext(
                request,
                new JsonObject(),
                [],
                [
                    StoredAddress(parentName: "A", addressType: "Home"),
                    StoredAddress(parentName: "B", addressType: "home"),
                ]
            ),
            writePlan,
            RequestAncestorAlignmentTestSupport.NoLookups(writePlan),
            currentState: null
        );
    }

    [Test]
    public void It_aligns_to_the_stored_row_under_the_ancestor_parent() =>
        _aligned
            .RequestScopeStates[0]
            .Address.AncestorCollectionInstances.Select(ancestor =>
                ancestor.SemanticIdentityInOrder.Single().Value!.GetValue<string>()
            )
            .Should()
            .Equal("B", "home");

    private static ImmutableArray<AncestorCollectionInstance> ParentChain(string parentName) =>
        [
            new AncestorCollectionInstance(
                ParentsScope,
                RequestAncestorAlignmentTestSupport.Identity("parentName", parentName)
            ),
        ];

    private static VisibleStoredCollectionRow StoredAddress(string parentName, string addressType) =>
        new(
            new CollectionRowAddress(
                RequestAncestorAlignmentTestSupport.AddressesScope,
                new ScopeInstanceAddress(ParentsScope, ParentChain(parentName)),
                RequestAncestorAlignmentTestSupport.Identity("addressType", addressType)
            ),
            []
        );
}
