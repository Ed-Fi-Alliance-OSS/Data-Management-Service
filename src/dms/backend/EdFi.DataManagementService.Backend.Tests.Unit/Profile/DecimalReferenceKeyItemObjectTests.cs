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
/// A profiled update names a stored collection item, keyed only by a reference, with a decimal
/// natural-key member written as 1.50, where the stored document, reconstituted with its decimals
/// normalized, holds 1.5 and the item's row hydrates the scale-2 column as 1.50. Both spellings
/// resolve to one document, so the planner matches the stored item, on either engine. The request
/// sends the period object inlined on the item's row, and the profile hides period.note, which
/// period requires, so Core marks period non-creatable. The update keeps the stored note. An item
/// that has no stored period still refuses the period the request adds.
/// </summary>
public abstract class DecimalReferenceKeyItemObjectTests
{
    private const string PeriodScope = "$.addresses[*].period";
    private const string EducationOrganizationId =
        DocumentReferenceCanonicalizeBuilders.EducationOrganizationId;
    private const long DocumentId = 345L;
    private const long ItemId = 1L;
    private const long SchoolDocumentId = DocumentReferenceCanonicalizeBuilders.SchoolDocumentId;

    private protected ProfileMergeOutcome Outcome { get; private set; }

    private protected void Synthesize(bool storedItemHasPeriod)
    {
        var (basePlan, baseCollection) = DocumentReferenceCanonicalizeBuilders.BuildPlan();
        var root = basePlan.TablePlansInDependencyOrder[0];
        var collection = WithPeriodMembers(WithDecimalSchoolId(baseCollection));
        var plan = basePlan with
        {
            Model = basePlan.Model with
            {
                TablesInDependencyOrder = [root.TableModel, collection.TableModel],
            },
            TablePlansInDependencyOrder = [root, collection],
        };

        var requestIdentity = Identity(JsonNode.Parse("1.50")!);
        var storedIdentity = Identity(JsonValue.Create(1.5m));

        var body = new JsonObject
        {
            ["addresses"] = new JsonArray(
                new JsonObject
                {
                    ["schoolReference"] = new JsonObject
                    {
                        ["schoolId"] = JsonNode.Parse("1.50"),
                        ["educationOrganizationId"] = EducationOrganizationId,
                    },
                    ["period"] = new JsonObject { ["room"] = "New room" },
                }
            ),
        };
        var request = new ProfileAppliedWriteRequest(
            body,
            RootResourceCreatable: true,
            [
                RequestVisiblePresentScope("$"),
                new RequestScopeState(
                    PeriodAddress(requestIdentity),
                    ProfileVisibilityKind.VisiblePresent,
                    Creatable: false
                ),
            ],
            [
                new VisibleRequestCollectionItem(
                    new CollectionRowAddress(
                        DocumentReferenceCanonicalizeBuilders.CollectionScope,
                        new ScopeInstanceAddress("$", []),
                        requestIdentity
                    ),
                    Creatable: true,
                    RequestJsonPath: "$.addresses[0]"
                ),
            ]
        );
        var context = new ProfileAppliedWriteContext(
            request,
            new JsonObject(),
            [
                StoredVisiblePresentScope("$"),
                new StoredScopeState(
                    PeriodAddress(storedIdentity),
                    storedItemHasPeriod
                        ? ProfileVisibilityKind.VisiblePresent
                        : ProfileVisibilityKind.VisibleAbsent,
                    ["note"]
                ),
            ],
            [
                new VisibleStoredCollectionRow(
                    new CollectionRowAddress(
                        DocumentReferenceCanonicalizeBuilders.CollectionScope,
                        new ScopeInstanceAddress("$", []),
                        storedIdentity
                    ),
                    []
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
                new FlattenedWriteValue.Literal(SchoolDocumentId),
                new FlattenedWriteValue.Literal(1.50m),
                new FlattenedWriteValue.Literal(EducationOrganizationId),
                new FlattenedWriteValue.Literal("New room"),
                new FlattenedWriteValue.Literal(null),
            ],
            [SchoolDocumentId, SchoolDocumentId],
            SemanticIdentityTestHelpers.InferSemanticIdentityInOrderForTests(
                collection,
                [SchoolDocumentId, SchoolDocumentId]
            )
        );
        var current = new RelationalWriteCurrentState(
            new DocumentMetadataRow(
                DocumentId: DocumentId,
                DocumentUuid: Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb"),
                ContentVersion: 1L,
                ContentLastModifiedAt: new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero),
                ResourceKeyId: 1
            ),
            [
                new HydratedTableRows(
                    root.TableModel,
                    [
                        [DocumentId],
                    ]
                ),
                new HydratedTableRows(
                    collection.TableModel,
                    [
                        storedItemHasPeriod
                            ?
                            [
                                ItemId,
                                DocumentId,
                                0,
                                SchoolDocumentId,
                                1.50m,
                                EducationOrganizationId,
                                "Room",
                                "Note",
                            ]
                            :
                            [
                                ItemId,
                                DocumentId,
                                0,
                                SchoolDocumentId,
                                1.50m,
                                EducationOrganizationId,
                                null,
                                null,
                            ],
                    ]
                ),
            ],
            []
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
                    DocumentReferenceCanonicalizeBuilders.BuildResolvedReferenceSet()
                )
            );
    }

    private static ImmutableArray<SemanticIdentityPart> Identity(JsonNode schoolId) =>
        [
            new SemanticIdentityPart(
                DocumentReferenceCanonicalizeBuilders.SchoolIdRelativePath,
                schoolId,
                IsPresent: true
            ),
            new SemanticIdentityPart(
                DocumentReferenceCanonicalizeBuilders.EducationOrganizationIdRelativePath,
                JsonValue.Create(EducationOrganizationId),
                IsPresent: true
            ),
        ];

    private static ScopeInstanceAddress PeriodAddress(ImmutableArray<SemanticIdentityPart> itemIdentity) =>
        new(
            PeriodScope,
            [
                new AncestorCollectionInstance(
                    DocumentReferenceCanonicalizeBuilders.CollectionScope,
                    itemIdentity
                ),
            ]
        );

    /// <summary>
    /// Stores the reference's schoolId member in a decimal(9,2) column, as a custom schema whose
    /// referenced resource has a decimal identity member would.
    /// </summary>
    private static TableWritePlan WithDecimalSchoolId(TableWritePlan collection)
    {
        var decimalType = new RelationalScalarType(ScalarKind.Decimal, Decimal: (9, 2));

        DbColumnModel ToDecimal(DbColumnModel column) =>
            column.ColumnName.Value == "SchoolReference_SchoolId"
                ? column with
                {
                    ScalarType = decimalType,
                }
                : column;

        return collection with
        {
            TableModel = collection.TableModel with
            {
                Columns = [.. collection.TableModel.Columns.Select(ToDecimal)],
            },
            ColumnBindings =
            [
                .. collection.ColumnBindings.Select(binding =>
                    binding with
                    {
                        Column = ToDecimal(binding.Column),
                    }
                ),
            ],
        };
    }

    /// <summary>
    /// Adds period.room and period.note, inlined on the address row, at bindings 6 and 7.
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
                CompareBindingIndexesInOrder = [3, 4, 5, 2, 6, 7],
            },
        };
    }

    [TestFixture]
    public class Given_A_Stored_Item_With_The_Period : DecimalReferenceKeyItemObjectTests
    {
        [SetUp]
        public void Setup() => Synthesize(storedItemHasPeriod: true);

        [Test]
        public void It_updates_the_period() => Outcome.IsRejection.Should().BeFalse();

        [Test]
        public void It_takes_the_visible_member_from_the_request_and_keeps_the_hidden_one()
        {
            var row = UnwrapMergeResult(Outcome)
                .TablesInDependencyOrder[1]
                .MergedRows.Should()
                .ContainSingle()
                .Which;

            row.Values[0].Should().Be(new FlattenedWriteValue.Literal(ItemId));
            row.Values[3].Should().Be(new FlattenedWriteValue.Literal(SchoolDocumentId));
            row.Values[6].Should().Be(new FlattenedWriteValue.Literal("New room"));
            row.Values[7].Should().Be(new FlattenedWriteValue.Literal("Note"));
        }
    }

    [TestFixture]
    public class Given_A_Stored_Item_Without_The_Period : DecimalReferenceKeyItemObjectTests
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
