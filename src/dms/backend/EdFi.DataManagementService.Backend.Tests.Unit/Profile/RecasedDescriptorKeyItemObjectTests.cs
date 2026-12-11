// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Immutable;
using System.Text.Json.Nodes;
using EdFi.DataManagementService.Backend.External;
using EdFi.DataManagementService.Backend.External.Plans;
using EdFi.DataManagementService.Backend.Profile;
using EdFi.DataManagementService.Core.Profile;
using FluentAssertions;
using NUnit.Framework;
using static EdFi.DataManagementService.Backend.Tests.Unit.Profile.ProfileTestDoubles;

namespace EdFi.DataManagementService.Backend.Tests.Unit.Profile;

/// <summary>
/// A profiled update names a stored collection item, keyed only by a descriptor, in another letter
/// case, and sends the period object inlined on the item's row. The profile hides period.note,
/// which period requires, so Core marks period non-creatable. Both engines resolve the two
/// spellings to one descriptor id, the planner matches the stored item, and the update keeps the
/// stored note. An item that has no stored period still refuses the period the request adds.
/// </summary>
public abstract class RecasedDescriptorKeyItemObjectTests
{
    private const string PeriodScope = "$.addresses[*].period";
    private const string RequestUri = "uri://ed-fi.org/addresstypedescriptor#PHYSICAL";
    private const long DocumentId = 345L;
    private const long ItemId = 1L;

    private protected ProfileMergeOutcome Outcome { get; private set; }

    private protected void Synthesize(bool storedItemHasPeriod)
    {
        var (basePlan, baseCollection) = DescriptorCanonicalizeBuilders.BuildPlan();
        var root = basePlan.TablePlansInDependencyOrder[0];
        var collection = WithPeriodMembers(baseCollection);
        var plan = basePlan with
        {
            Model = basePlan.Model with
            {
                TablesInDependencyOrder = [root.TableModel, collection.TableModel],
            },
            TablePlansInDependencyOrder = [root, collection],
        };

        var body = new JsonObject
        {
            ["addresses"] = new JsonArray(
                new JsonObject
                {
                    ["addressTypeDescriptor"] = RequestUri,
                    ["period"] = new JsonObject { ["room"] = "New room" },
                }
            ),
        };
        var requestItem = DescriptorCanonicalizeBuilders.BuildRequestItemWithUri(RequestUri, creatable: true);
        var request = new ProfileAppliedWriteRequest(
            body,
            RootResourceCreatable: true,
            [
                RequestVisiblePresentScope("$"),
                new RequestScopeState(
                    PeriodAddress(RequestUri),
                    ProfileVisibilityKind.VisiblePresent,
                    Creatable: false
                ),
            ],
            [requestItem]
        );
        var context = new ProfileAppliedWriteContext(
            request,
            new JsonObject(),
            [
                StoredVisiblePresentScope("$"),
                new StoredScopeState(
                    PeriodAddress(DescriptorCanonicalizeBuilders.AddressTypeUri),
                    storedItemHasPeriod
                        ? ProfileVisibilityKind.VisiblePresent
                        : ProfileVisibilityKind.VisibleAbsent,
                    ["note"]
                ),
            ],
            [
                DescriptorCanonicalizeBuilders.BuildStoredRowWithUri(
                    DescriptorCanonicalizeBuilders.AddressTypeUri
                ),
            ]
        );
        var candidate = new CollectionWriteCandidate(
            collection,
            [0],
            0,
            [
                new FlattenedWriteValue.Literal(null),
                new FlattenedWriteValue.Literal(null),
                new FlattenedWriteValue.Literal(null),
                new FlattenedWriteValue.Literal(DescriptorCanonicalizeBuilders.AddressTypeId),
                new FlattenedWriteValue.Literal("New room"),
                new FlattenedWriteValue.Literal(null),
            ],
            [DescriptorCanonicalizeBuilders.AddressTypeId],
            SemanticIdentityTestHelpers.InferSemanticIdentityInOrderForTests(
                collection,
                [DescriptorCanonicalizeBuilders.AddressTypeId]
            )
        );
        var current = DescriptorCanonicalizeBuilders.BuildCurrentState(
            root,
            collection,
            DocumentId,
            collectionRows:
            [
                storedItemHasPeriod
                    ? [ItemId, DocumentId, 0, DescriptorCanonicalizeBuilders.AddressTypeId, "Room", "Note"]
                    : [ItemId, DocumentId, 0, DescriptorCanonicalizeBuilders.AddressTypeId, null, null],
            ],
            storedDescriptorUris:
            [
                new DescriptorUriRow(
                    DescriptorCanonicalizeBuilders.AddressTypeId,
                    DescriptorCanonicalizeBuilders.AddressTypeUri
                ),
            ]
        );

        Outcome = BuildProfileSynthesizer()
            .Synthesize(
                new RelationalWriteProfileMergeRequest(
                    plan,
                    new FlattenedWriteSet(
                        new RootWriteRowBuffer(
                            root,
                            [new FlattenedWriteValue.Literal(DocumentId)],
                            collectionCandidates: [candidate]
                        )
                    ),
                    body,
                    current,
                    request,
                    context,
                    DescriptorCanonicalizeBuilders.BuildResolvedReferenceSetWithDescriptor(
                        RequestUri,
                        DescriptorCanonicalizeBuilders.AddressTypeId
                    )
                )
            );
    }

    private static ScopeInstanceAddress PeriodAddress(string addressTypeUri) =>
        new(
            PeriodScope,
            [
                new AncestorCollectionInstance(
                    DescriptorCanonicalizeBuilders.CollectionScope,
                    [
                        new SemanticIdentityPart(
                            DescriptorCanonicalizeBuilders.DescriptorRelativePath,
                            JsonValue.Create(addressTypeUri),
                            IsPresent: true
                        ),
                    ]
                ),
            ]
        );

    /// <summary>
    /// Adds period.room and period.note, inlined on the address row, at bindings 4 and 5.
    /// </summary>
    private static TableWritePlan WithPeriodMembers(TableWritePlan collection)
    {
        var stringType = new RelationalScalarType(ScalarKind.String, MaxLength: 30);
        DbColumnModel[] periodColumns =
        [
            .. new[] { ("PeriodRoom", "$.period.room"), ("PeriodNote", "$.period.note") }.Select(
                member => new DbColumnModel(
                    ColumnName: new DbColumnName(member.Item1),
                    Kind: ColumnKind.Scalar,
                    ScalarType: stringType,
                    IsNullable: true,
                    SourceJsonPath: new JsonPathExpression(member.Item2, []),
                    TargetResource: null
                )
            ),
        ];

        return collection with
        {
            TableModel = collection.TableModel with
            {
                Columns = [.. collection.TableModel.Columns, .. periodColumns],
            },
            ColumnBindings =
            [
                .. collection.ColumnBindings,
                .. periodColumns.Select(column => new WriteColumnBinding(
                    column,
                    new WriteValueSource.Scalar(column.SourceJsonPath!.Value, stringType),
                    column.ColumnName.Value
                )),
            ],
            BulkInsertBatching = new BulkInsertBatchingInfo(
                1000,
                collection.ColumnBindings.Length + 2,
                65535
            ),
            CollectionMergePlan = collection.CollectionMergePlan! with
            {
                CompareBindingIndexesInOrder = [3, 2, 4, 5],
            },
        };
    }

    [TestFixture]
    public class Given_A_Stored_Item_With_The_Period : RecasedDescriptorKeyItemObjectTests
    {
        [SetUp]
        public void Setup() => Synthesize(storedItemHasPeriod: true);

        [Test]
        public void It_updates_the_period() => Outcome.IsRejection.Should().BeFalse();

        [Test]
        public void It_takes_the_visible_member_from_the_request_and_keeps_the_hidden_one() =>
            UnwrapMergeResult(Outcome)
                .TablesInDependencyOrder[1]
                .MergedRows.Should()
                .ContainSingle()
                .Which.Values.Should()
                .Equal(
                    new FlattenedWriteValue.Literal(ItemId),
                    new FlattenedWriteValue.Literal(DocumentId),
                    new FlattenedWriteValue.Literal(0),
                    new FlattenedWriteValue.Literal(DescriptorCanonicalizeBuilders.AddressTypeId),
                    new FlattenedWriteValue.Literal("New room"),
                    new FlattenedWriteValue.Literal("Note")
                );
    }

    [TestFixture]
    public class Given_A_Stored_Item_Without_The_Period : RecasedDescriptorKeyItemObjectTests
    {
        [SetUp]
        public void Setup() => Synthesize(storedItemHasPeriod: false);

        [Test]
        public void It_refuses_the_period_the_request_adds()
        {
            Outcome.IsRejection.Should().BeTrue();
            Outcome.CreatabilityRejection!.ScopeJsonScope.Should().Be(PeriodScope);
        }
    }
}
