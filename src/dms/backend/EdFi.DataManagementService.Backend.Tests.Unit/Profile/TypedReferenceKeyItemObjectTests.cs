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
/// A profiled update names a stored collection item, keyed only by a reference, in a spelling that
/// differs from the stored document's, and the item's row hydrates a typed natural-key member in a
/// form the stored document does not hold. Reconstitution writes the stored document's decimals with
/// their scale normalized and its timestamps in UTC with a Z, so a decimal(9,2) row value of 1.50
/// stands for a stored 1.5, and a SQL Server datetime2 row value of 2026-12-09T12:00:00, which
/// hydrates with no kind, stands for a stored 2026-12-09T12:00:00Z. Both spellings resolve to one
/// document, so the planner matches the stored item. The request sends the period object inlined on
/// the item's row, and the profile hides period.note, which period requires, so Core marks period
/// non-creatable. The update keeps the stored note. An item that has no stored period still refuses
/// the period the request adds. When an item filter hides a stored sibling, the row counts differ, so
/// the visible item's reference must resolve by its key's value rather than by its position.
/// </summary>
public abstract class TypedReferenceKeyItemObjectTests(TypedReferenceKeyItemObjectTests.KeyMember keyMember)
{
    /// <summary>
    /// The typed member of the item's reference key.
    /// </summary>
    public enum KeyMember
    {
        /// <summary>
        /// A decimal(9,2) schoolId the request writes as 1.50 and the stored document holds as 1.5.
        /// </summary>
        Decimal,

        /// <summary>
        /// A datetime2 schoolId beside an educationOrganizationId the request recases, which SQL
        /// Server's case-insensitive collation resolves to the same document.
        /// </summary>
        Timestamp,
    }

    private const string PeriodScope = "$.addresses[*].period";
    private const long DocumentId = 345L;
    private const long ItemId = 1L;
    private const long SiblingItemId = 2L;
    private const long SiblingSchoolDocumentId = 999L;
    private const long SchoolDocumentId = DocumentReferenceCanonicalizeBuilders.SchoolDocumentId;

    private protected ProfileMergeOutcome Outcome { get; private set; }

    private protected void Synthesize(bool storedItemHasPeriod, bool withHiddenSibling = false)
    {
        var key = KeyShape.For(keyMember);
        var (basePlan, baseCollection) = DocumentReferenceCanonicalizeBuilders.BuildPlan();
        var root = basePlan.TablePlansInDependencyOrder[0];
        var collection = WithPeriodMembers(WithSchoolIdType(baseCollection, key.SchoolIdType));
        var plan = basePlan with
        {
            Model = basePlan.Model with
            {
                TablesInDependencyOrder = [root.TableModel, collection.TableModel],
            },
            TablePlansInDependencyOrder = [root, collection],
        };

        var requestIdentity = Identity(key.RequestSchoolId(), key.RequestEducationOrganizationId);
        var storedIdentity = Identity(key.StoredSchoolId(), key.StoredEducationOrganizationId);

        var body = new JsonObject
        {
            ["addresses"] = new JsonArray(
                new JsonObject
                {
                    ["schoolReference"] = new JsonObject
                    {
                        ["schoolId"] = key.RequestSchoolId(),
                        ["educationOrganizationId"] = key.RequestEducationOrganizationId,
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
                new FlattenedWriteValue.Literal(key.SchoolIdValue),
                new FlattenedWriteValue.Literal(key.RequestEducationOrganizationId),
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
                                key.SchoolIdValue,
                                key.StoredEducationOrganizationId,
                                "Room",
                                "Note",
                            ]
                            :
                            [
                                ItemId,
                                DocumentId,
                                0,
                                SchoolDocumentId,
                                key.SchoolIdValue,
                                key.StoredEducationOrganizationId,
                                null,
                                null,
                            ],
                        .. withHiddenSibling
                            ?
                            [
                                [
                                    SiblingItemId,
                                    DocumentId,
                                    1,
                                    SiblingSchoolDocumentId,
                                    key.SiblingSchoolIdValue,
                                    "XYZ",
                                    "Hidden room",
                                    "Hidden note",
                                ],
                            ]
                            : Array.Empty<object?[]>(),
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

    /// <summary>
    /// How one key spells the reference's members: the schoolId column's type, the schoolId the
    /// request sends and the stored document holds, the value the request flattens to and the item's
    /// row hydrates, and the educationOrganizationId the request sends and the stored document and
    /// row hold.
    /// </summary>
    private sealed record KeyShape(
        RelationalScalarType SchoolIdType,
        Func<JsonNode> RequestSchoolId,
        Func<JsonNode> StoredSchoolId,
        object SchoolIdValue,
        object SiblingSchoolIdValue,
        string RequestEducationOrganizationId,
        string StoredEducationOrganizationId
    )
    {
        public static KeyShape For(KeyMember keyMember) =>
            keyMember switch
            {
                KeyMember.Decimal => new(
                    new RelationalScalarType(ScalarKind.Decimal, Decimal: (9, 2)),
                    () => JsonNode.Parse("1.50")!,
                    () => JsonValue.Create(1.5m),
                    1.50m,
                    2.00m,
                    DocumentReferenceCanonicalizeBuilders.EducationOrganizationId,
                    DocumentReferenceCanonicalizeBuilders.EducationOrganizationId
                ),
                KeyMember.Timestamp => new(
                    new RelationalScalarType(ScalarKind.DateTime),
                    () => JsonValue.Create("2026-12-09T12:00:00Z"),
                    () => JsonValue.Create("2026-12-09T12:00:00Z"),
                    new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Unspecified),
                    new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Unspecified),
                    "ABC",
                    "abc"
                ),
                _ => throw new ArgumentOutOfRangeException(nameof(keyMember), keyMember, null),
            };
    }

    private static ImmutableArray<SemanticIdentityPart> Identity(
        JsonNode schoolId,
        string educationOrganizationId
    ) =>
        [
            new SemanticIdentityPart(
                DocumentReferenceCanonicalizeBuilders.SchoolIdRelativePath,
                schoolId,
                IsPresent: true
            ),
            new SemanticIdentityPart(
                DocumentReferenceCanonicalizeBuilders.EducationOrganizationIdRelativePath,
                JsonValue.Create(educationOrganizationId),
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
    /// Stores the reference's schoolId member in a column of <paramref name="schoolIdType"/>, as a
    /// custom schema whose referenced resource has a decimal or timestamp identity member would.
    /// </summary>
    private static TableWritePlan WithSchoolIdType(
        TableWritePlan collection,
        RelationalScalarType schoolIdType
    )
    {
        DbColumnModel Retype(DbColumnModel column) =>
            column.ColumnName.Value == "SchoolReference_SchoolId"
                ? column with
                {
                    ScalarType = schoolIdType,
                }
                : column;

        return collection with
        {
            TableModel = collection.TableModel with
            {
                Columns = [.. collection.TableModel.Columns.Select(Retype)],
            },
            ColumnBindings =
            [
                .. collection.ColumnBindings.Select(binding =>
                    binding with
                    {
                        Column = Retype(binding.Column),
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

    [TestFixture(KeyMember.Decimal)]
    [TestFixture(KeyMember.Timestamp)]
    public class Given_A_Stored_Item_With_The_Period(KeyMember keyMember)
        : TypedReferenceKeyItemObjectTests(keyMember)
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

    [TestFixture(KeyMember.Decimal)]
    [TestFixture(KeyMember.Timestamp)]
    public class Given_A_Stored_Item_Without_The_Period(KeyMember keyMember)
        : TypedReferenceKeyItemObjectTests(keyMember)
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

    [TestFixture(KeyMember.Decimal)]
    [TestFixture(KeyMember.Timestamp)]
    public class Given_A_Stored_Item_Beside_A_Sibling_The_Profile_Hides(KeyMember keyMember)
        : TypedReferenceKeyItemObjectTests(keyMember)
    {
        [SetUp]
        public void Setup() => Synthesize(storedItemHasPeriod: true, withHiddenSibling: true);

        [Test]
        public void It_updates_the_period() => Outcome.IsRejection.Should().BeFalse();

        [Test]
        public void It_updates_the_visible_item_and_keeps_the_hidden_sibling()
        {
            var rows = UnwrapMergeResult(Outcome).TablesInDependencyOrder[1].MergedRows;

            rows.Should().HaveCount(2);

            var visible = rows.Should()
                .ContainSingle(row => row.Values[0] == new FlattenedWriteValue.Literal(ItemId))
                .Which;
            visible.Values[3].Should().Be(new FlattenedWriteValue.Literal(SchoolDocumentId));
            visible.Values[6].Should().Be(new FlattenedWriteValue.Literal("New room"));
            visible.Values[7].Should().Be(new FlattenedWriteValue.Literal("Note"));

            var hidden = rows.Should()
                .ContainSingle(row => row.Values[0] == new FlattenedWriteValue.Literal(SiblingItemId))
                .Which;
            hidden.Values[3].Should().Be(new FlattenedWriteValue.Literal(SiblingSchoolDocumentId));
            hidden.Values[6].Should().Be(new FlattenedWriteValue.Literal("Hidden room"));
            hidden.Values[7].Should().Be(new FlattenedWriteValue.Literal("Hidden note"));
        }
    }
}
