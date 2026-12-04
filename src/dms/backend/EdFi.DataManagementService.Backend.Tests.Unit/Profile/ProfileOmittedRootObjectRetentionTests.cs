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
/// A profiled update omits an optional period object stored on the root row. When data the
/// profile hides keeps period in the stored document, period keeps the members its schema
/// requires, including required collections and key-unified members; when it holds nothing
/// hidden, it is removed in full. Plans follow the write-plan compiler: a key-unified member
/// has an alias column but no binding of its own.
/// </summary>
public abstract class ProfileOmittedRootObjectRetentionTests
{
    private const long DocumentId = 345L;
    private const string PeriodScope = "$.period";
    private static readonly DbSchemaName _schema = new("edfi");

    private protected RelationalWriteMergeResult Result { get; private set; } = null!;

    private protected static object?[] RowValues(RelationalWriteMergedTableRow row) =>
        [.. row.Values.Select(value => ((FlattenedWriteValue.Literal)value).Value)];

    private protected RelationalWriteMergedTableState TableState(TableWritePlan tablePlan) =>
        Result.TablesInDependencyOrder.Single(state =>
            state.TableWritePlan.TableModel.Table.Equals(tablePlan.TableModel.Table)
        );

    private protected static object?[] MergedRootRow(RelationalWriteMergedTableState rootState)
    {
        rootState.MergedRows.Should().ContainSingle();
        return RowValues(rootState.MergedRows[0]);
    }

    private protected void Synthesize(
        ResourceWritePlan plan,
        JsonObject body,
        FlattenedWriteSet flattened,
        RelationalWriteCurrentState currentState,
        ProfileAppliedWriteRequest request,
        ProfileAppliedWriteContext context,
        params string[] requiredRootMemberPaths
    ) =>
        Result = UnwrapMergeResult(
            BuildProfileSynthesizer()
                .Synthesize(
                    new RelationalWriteProfileMergeRequest(
                        writePlan: plan,
                        flattenedWriteSet: flattened,
                        writableRequestBody: body,
                        currentState: currentState,
                        profileRequest: request,
                        profileAppliedContext: context,
                        resolvedReferences: EmptyResolvedReferenceSet()
                    )
                    {
                        RequiredMemberPathsByTableScope = new Dictionary<string, IReadOnlySet<string>>
                        {
                            ["$"] = new HashSet<string>(requiredRootMemberPaths),
                        },
                    }
                )
        );

    private protected static RelationalWriteCurrentState CurrentState(
        params (DbTableModel Table, IReadOnlyList<object?[]> Rows)[] tables
    ) =>
        new(
            new DocumentMetadataRow(
                DocumentId: DocumentId,
                DocumentUuid: Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb"),
                ContentVersion: 1L,
                ContentLastModifiedAt: new DateTimeOffset(2026, 4, 17, 12, 0, 0, TimeSpan.Zero),
                ResourceKeyId: 1
            ),
            [.. tables.Select(table => new HydratedTableRows(table.Table, table.Rows))],
            []
        );

    private static JsonPathExpression Path(string canonical) => new(canonical, []);

    private static RelationalScalarType StringType() => new(ScalarKind.String, MaxLength: 30);

    private static DbColumnModel Column(
        string columnName,
        ColumnKind kind,
        RelationalScalarType? scalarType,
        string? sourceJsonPath = null,
        ColumnStorage? storage = null
    ) =>
        new(
            ColumnName: new DbColumnName(columnName),
            Kind: kind,
            ScalarType: scalarType,
            IsNullable: kind is not (ColumnKind.ParentKeyPart or ColumnKind.CollectionKey),
            SourceJsonPath: sourceJsonPath is null ? null : Path(sourceJsonPath),
            TargetResource: null,
            Storage: storage ?? new ColumnStorage.Stored()
        );

    private static WriteColumnBinding ScalarBinding(DbColumnModel column, RelationalScalarType type) =>
        new(column, new WriteValueSource.Scalar(column.SourceJsonPath!.Value, type), column.ColumnName.Value);

    private protected static TableWritePlan RootPlan(
        IReadOnlyList<DbColumnModel> columns,
        IReadOnlyList<WriteColumnBinding> bindings,
        IReadOnlyList<KeyUnificationWritePlan>? keyUnificationPlans = null
    )
    {
        var table = new DbTableModel(
            Table: new DbTableName(_schema, "Thing"),
            JsonScope: Path("$"),
            Key: new TableKey(
                "PK_Thing",
                [new DbKeyColumn(new DbColumnName("DocumentId"), ColumnKind.ParentKeyPart)]
            ),
            Columns: columns,
            Constraints: []
        )
        {
            IdentityMetadata = new DbTableIdentityMetadata(
                TableKind: DbTableKind.Root,
                PhysicalRowIdentityColumns: [new DbColumnName("DocumentId")],
                RootScopeLocatorColumns: [new DbColumnName("DocumentId")],
                ImmediateParentScopeLocatorColumns: [],
                SemanticIdentityBindings: []
            ),
        };
        return new TableWritePlan(
            TableModel: table,
            InsertSql: "INSERT",
            UpdateSql: null,
            DeleteByParentSql: null,
            BulkInsertBatching: new BulkInsertBatchingInfo(1000, bindings.Count, 65535),
            ColumnBindings: bindings,
            KeyUnificationPlans: keyUnificationPlans ?? []
        );
    }

    /// <summary>
    /// The root columns every fixture has: DocumentId and name.
    /// </summary>
    private protected static (List<DbColumnModel> Columns, List<WriteColumnBinding> Bindings) RootBase()
    {
        var documentId = Column("DocumentId", ColumnKind.ParentKeyPart, null);
        var name = Column("Name", ColumnKind.Scalar, StringType(), "$.name");
        return (
            [documentId, name],
            [
                new WriteColumnBinding(documentId, new WriteValueSource.DocumentId(), "DocumentId"),
                ScalarBinding(name, StringType()),
            ]
        );
    }

    private protected static DbColumnModel AddScalar(
        List<DbColumnModel> columns,
        List<WriteColumnBinding> bindings,
        string columnName,
        string relativePath
    )
    {
        var column = Column(columnName, ColumnKind.Scalar, StringType(), relativePath);
        columns.Add(column);
        bindings.Add(ScalarBinding(column, StringType()));
        return column;
    }

    /// <summary>
    /// A collection table directly under the root document, possibly through an object stored
    /// on the root row, keyed by a single string identity.
    /// </summary>
    private protected static TableWritePlan CollectionPlan(string tableName, string jsonScope)
    {
        var itemId = Column("CollectionItemId", ColumnKind.CollectionKey, null);
        var documentId = Column("Thing_DocumentId", ColumnKind.ParentKeyPart, null);
        var ordinal = Column("Ordinal", ColumnKind.Ordinal, null);
        var identity = Column("IdentityField0", ColumnKind.Scalar, StringType(), "$.identityField0");
        DbColumnModel[] columns = [itemId, documentId, ordinal, identity];

        var table = new DbTableModel(
            Table: new DbTableName(_schema, tableName),
            JsonScope: Path(jsonScope),
            Key: new TableKey(
                "PK_" + tableName,
                [new DbKeyColumn(new DbColumnName("CollectionItemId"), ColumnKind.CollectionKey)]
            ),
            Columns: columns,
            Constraints: []
        )
        {
            IdentityMetadata = new DbTableIdentityMetadata(
                TableKind: DbTableKind.Collection,
                PhysicalRowIdentityColumns: [itemId.ColumnName],
                RootScopeLocatorColumns: [documentId.ColumnName],
                ImmediateParentScopeLocatorColumns: [documentId.ColumnName],
                SemanticIdentityBindings:
                [
                    new CollectionSemanticIdentityBinding(
                        identity.SourceJsonPath!.Value,
                        identity.ColumnName
                    ),
                ]
            ),
        };

        return new TableWritePlan(
            TableModel: table,
            InsertSql: "INSERT",
            UpdateSql: null,
            DeleteByParentSql: null,
            BulkInsertBatching: new BulkInsertBatchingInfo(1000, columns.Length, 65535),
            ColumnBindings:
            [
                new WriteColumnBinding(itemId, new WriteValueSource.Precomputed(), itemId.ColumnName.Value),
                new WriteColumnBinding(
                    documentId,
                    new WriteValueSource.ParentKeyPart(0),
                    documentId.ColumnName.Value
                ),
                new WriteColumnBinding(ordinal, new WriteValueSource.Ordinal(), ordinal.ColumnName.Value),
                ScalarBinding(identity, StringType()),
            ],
            KeyUnificationPlans: [],
            CollectionMergePlan: new CollectionMergePlan(
                SemanticIdentityBindings:
                [
                    new CollectionMergeSemanticIdentityBinding(identity.SourceJsonPath!.Value, 3),
                ],
                StableRowIdentityBindingIndex: 0,
                UpdateByStableRowIdentitySql: "UPDATE",
                DeleteByStableRowIdentitySql: "DELETE",
                OrdinalBindingIndex: 2,
                CompareBindingIndexesInOrder: [3, 2]
            ),
            CollectionKeyPreallocationPlan: new CollectionKeyPreallocationPlan(itemId.ColumnName, 0)
        );
    }

    private protected static ResourceWritePlan ResourcePlan(params TableWritePlan[] tablePlans) =>
        new(
            new RelationalResourceModel(
                Resource: new QualifiedResourceName("Ed-Fi", "Thing"),
                PhysicalSchema: _schema,
                StorageKind: ResourceStorageKind.RelationalTables,
                Root: tablePlans[0].TableModel,
                TablesInDependencyOrder: [.. tablePlans.Select(plan => plan.TableModel)],
                DocumentReferenceBindings: [],
                DescriptorEdgeSources: []
            ),
            tablePlans
        );

    private protected static ImmutableArray<SemanticIdentityPart> Identity(string value) =>
        [new SemanticIdentityPart("$.identityField0", JsonValue.Create(value), IsPresent: true)];

    private protected static VisibleStoredCollectionRow StoredItem(
        string jsonScope,
        string parentScope,
        string identity
    ) =>
        new(
            new CollectionRowAddress(
                jsonScope,
                new ScopeInstanceAddress(parentScope, []),
                Identity(identity)
            ),
            ImmutableArray<string>.Empty
        );

    private protected static FlattenedWriteSet FlattenedRoot(
        TableWritePlan rootPlan,
        object?[] literalsByBindingIndex,
        IEnumerable<CollectionWriteCandidate>? collectionCandidates = null
    )
    {
        var values = new FlattenedWriteValue[rootPlan.ColumnBindings.Length];
        for (var bindingIndex = 0; bindingIndex < values.Length; bindingIndex++)
        {
            values[bindingIndex] = new FlattenedWriteValue.Literal(
                bindingIndex < literalsByBindingIndex.Length ? literalsByBindingIndex[bindingIndex] : null
            );
        }
        return new FlattenedWriteSet(
            new RootWriteRowBuffer(rootPlan, values, collectionCandidates: collectionCandidates)
        );
    }

    /// <summary>
    /// period is optional and requires an items collection. The profile hides period's notes
    /// collection, and its extras collection is optional and visible. The root requires a tags
    /// collection, which the request replaces. When <c>periodHasBeginDate</c>, period also holds a
    /// required beginDate on the root row; otherwise period stores nothing on the root row.
    /// </summary>
    public abstract class Given_An_Omitted_Object_With_A_Required_Collection
        : ProfileOmittedRootObjectRetentionTests
    {
        private const string TagsScope = "$.tags[*]";
        private const string ItemsScope = "$.period.items[*]";
        private const string NotesScope = "$.period.notes[*]";
        private const string ExtrasScope = "$.period.extras[*]";

        private protected TableWritePlan Root { get; private set; } = null!;
        private protected TableWritePlan Tags { get; private set; } = null!;
        private protected TableWritePlan Items { get; private set; } = null!;
        private protected TableWritePlan Notes { get; private set; } = null!;
        private protected TableWritePlan Extras { get; private set; } = null!;

        protected void Run(bool hiddenNoteStored, bool periodHasBeginDate)
        {
            var (rootColumns, rootBindings) = RootBase();
            if (periodHasBeginDate)
            {
                AddScalar(rootColumns, rootBindings, "PeriodBeginDate", "$.period.beginDate");
            }
            Root = RootPlan(rootColumns, rootBindings);
            Tags = CollectionPlan("ThingTag", TagsScope);
            Items = CollectionPlan("ThingPeriodItem", ItemsScope);
            Notes = CollectionPlan("ThingPeriodNote", NotesScope);
            Extras = CollectionPlan("ThingPeriodExtra", ExtrasScope);
            var plan = ResourcePlan(Root, Tags, Items, Notes, Extras);

            var body = new JsonObject
            {
                ["name"] = "Ada",
                ["tags"] = new JsonArray(new JsonObject { ["identityField0"] = "T2" }),
            };
            var tagCandidate = new CollectionWriteCandidate(
                tableWritePlan: Tags,
                ordinalPath: [0],
                requestOrder: 0,
                values:
                [
                    new FlattenedWriteValue.Literal(null),
                    new FlattenedWriteValue.Literal(null),
                    new FlattenedWriteValue.Literal(null),
                    new FlattenedWriteValue.Literal("T2"),
                ],
                semanticIdentityValues: ["T2"],
                semanticIdentityInOrder: Identity("T2")
            );
            var request = new ProfileAppliedWriteRequest(
                body,
                RootResourceCreatable: true,
                [RequestVisiblePresentScope("$"), RequestVisibleAbsentScope(PeriodScope, creatable: false)],
                [
                    new VisibleRequestCollectionItem(
                        new CollectionRowAddress(
                            TagsScope,
                            new ScopeInstanceAddress("$", []),
                            Identity("T2")
                        ),
                        Creatable: true,
                        RequestJsonPath: "$.tags[0]"
                    ),
                ]
            );
            var context = new ProfileAppliedWriteContext(
                request,
                new JsonObject(),
                [StoredVisiblePresentScope("$"), StoredVisiblePresentScope(PeriodScope)],
                [
                    StoredItem(TagsScope, "$", "T1"),
                    StoredItem(ItemsScope, PeriodScope, "I1"),
                    StoredItem(ItemsScope, PeriodScope, "I2"),
                    StoredItem(ExtrasScope, PeriodScope, "E1"),
                ]
            );

            object?[] storedRoot = periodHasBeginDate
                ? [DocumentId, "Ada", "2020-01-01"]
                : [DocumentId, "Ada"];
            IReadOnlyList<object?[]> storedNotes = hiddenNoteStored
                ?
                [
                    [911L, DocumentId, 0, "N1"],
                ]
                : [];
            var currentState = CurrentState(
                (Root.TableModel, [storedRoot]),
                (
                    Tags.TableModel,
                    [
                        [901L, DocumentId, 0, "T1"],
                    ]
                ),
                (
                    Items.TableModel,
                    [
                        [902L, DocumentId, 0, "I1"],
                        [903L, DocumentId, 1, "I2"],
                    ]
                ),
                (Notes.TableModel, storedNotes),
                (
                    Extras.TableModel,
                    [
                        [921L, DocumentId, 0, "E1"],
                    ]
                )
            );

            Synthesize(
                plan,
                body,
                FlattenedRoot(Root, [DocumentId, "Ada"], [tagCandidate]),
                currentState,
                request,
                context,
                periodHasBeginDate ? ["tags", "period.items", "period.beginDate"] : ["tags", "period.items"]
            );
        }

        private protected void AssertEveryRowIsKeptAsStored(TableWritePlan tablePlan, int storedRowCount)
        {
            var state = TableState(tablePlan);
            state.CurrentRows.Should().HaveCount(storedRowCount);
            state.MergedRows.Select(RowValues).Should().BeEquivalentTo(state.CurrentRows.Select(RowValues));
        }

        private protected void AssertEveryRowIsDeleted(TableWritePlan tablePlan, int storedRowCount)
        {
            var state = TableState(tablePlan);
            state.CurrentRows.Should().HaveCount(storedRowCount);
            state.MergedRows.Should().BeEmpty();
        }

        private protected void AssertTheRequestReplacesTheRequiredTopLevelCollection()
        {
            var tags = TableState(Tags);
            tags.CurrentRows.Should().ContainSingle();
            tags.MergedRows.Should().ContainSingle();
            RowValues(tags.MergedRows[0])[3].Should().Be("T2");
        }
    }

    [TestFixture(true)]
    [TestFixture(false)]
    public class Given_The_Object_Holds_Hidden_Collection_Rows(bool periodHasBeginDate)
        : Given_An_Omitted_Object_With_A_Required_Collection
    {
        [SetUp]
        public void Setup() => Run(hiddenNoteStored: true, periodHasBeginDate);

        [Test]
        public void It_keeps_every_row_of_the_required_collection_as_stored() =>
            AssertEveryRowIsKeptAsStored(Items, storedRowCount: 2);

        [Test]
        public void It_keeps_the_hidden_collection_rows() =>
            AssertEveryRowIsKeptAsStored(Notes, storedRowCount: 1);

        [Test]
        public void It_deletes_the_rows_of_the_optional_visible_collection() =>
            AssertEveryRowIsDeleted(Extras, storedRowCount: 1);

        [Test]
        public void It_merges_the_required_top_level_collection_from_the_request() =>
            AssertTheRequestReplacesTheRequiredTopLevelCollection();

        [Test]
        public void It_keeps_the_required_member_on_the_root_row()
        {
            object?[] expected = periodHasBeginDate ? [DocumentId, "Ada", "2020-01-01"] : [DocumentId, "Ada"];
            MergedRootRow(TableState(Root)).Should().Equal(expected);
        }
    }

    [TestFixture]
    public class Given_The_Object_Holds_Nothing_Hidden : Given_An_Omitted_Object_With_A_Required_Collection
    {
        [SetUp]
        public void Setup() => Run(hiddenNoteStored: false, periodHasBeginDate: true);

        [Test]
        public void It_deletes_every_row_of_the_required_collection() =>
            AssertEveryRowIsDeleted(Items, storedRowCount: 2);

        [Test]
        public void It_deletes_the_rows_of_the_optional_visible_collection() =>
            AssertEveryRowIsDeleted(Extras, storedRowCount: 1);

        [Test]
        public void It_clears_the_required_member_on_the_root_row() =>
            MergedRootRow(TableState(Root)).Should().Equal(DocumentId, "Ada", null);

        [Test]
        public void It_merges_the_required_top_level_collection_from_the_request() =>
            AssertTheRequestReplacesTheRequiredTopLevelCollection();
    }

    /// <summary>
    /// period requires beginDate and holds an optional note. code is unified with period.code
    /// into one canonical column, each with a synthetic presence column. Binding indexes:
    /// DocumentId 0, name 1, period.beginDate 2, period.note 3, canonical 4, code presence 5,
    /// period.code presence 6. The aliases code and period.code have columns but no bindings.
    /// </summary>
    public abstract class Given_An_Omitted_Object_With_A_Key_Unified_Member
        : ProfileOmittedRootObjectRetentionTests
    {
        private protected const int BeginDateIndex = 2;
        private protected const int NoteIndex = 3;
        private protected const int CanonicalIndex = 4;
        private protected const int CodePresenceIndex = 5;
        private protected const int PeriodCodePresenceIndex = 6;

        private protected TableWritePlan Root { get; private set; } = null!;

        /// <param name="requestCode">The root code the request sends, or null to omit it.</param>
        /// <param name="hiddenPeriodPaths">The period members the profile hides.</param>
        /// <param name="storedRoot">
        /// Stored values for name, period.beginDate, period.note, canonical, code presence,
        /// period.code presence, code alias and period.code alias.
        /// </param>
        /// <param name="requiredRootMemberPaths">The members the schema requires.</param>
        protected void Run(
            int? requestCode,
            string[] hiddenPeriodPaths,
            object?[] storedRoot,
            params string[] requiredRootMemberPaths
        )
        {
            var (columns, bindings) = RootBase();
            AddScalar(columns, bindings, "PeriodBeginDate", "$.period.beginDate");
            AddScalar(columns, bindings, "PeriodNote", "$.period.note");

            var intType = new RelationalScalarType(ScalarKind.Int32);
            var boolType = new RelationalScalarType(ScalarKind.Boolean);
            var canonical = Column("Code_Unified", ColumnKind.Scalar, intType);
            var codePresent = Column("Code_Present", ColumnKind.Scalar, boolType);
            var periodCodePresent = Column("PeriodCode_Present", ColumnKind.Scalar, boolType);
            var code = Column(
                "Code",
                ColumnKind.Scalar,
                intType,
                "$.code",
                new ColumnStorage.UnifiedAlias(canonical.ColumnName, codePresent.ColumnName)
            );
            var periodCode = Column(
                "PeriodCode",
                ColumnKind.Scalar,
                intType,
                "$.period.code",
                new ColumnStorage.UnifiedAlias(canonical.ColumnName, periodCodePresent.ColumnName)
            );
            columns.AddRange([canonical, codePresent, periodCodePresent, code, periodCode]);
            foreach (var precomputed in new[] { canonical, codePresent, periodCodePresent })
            {
                bindings.Add(
                    new WriteColumnBinding(
                        precomputed,
                        new WriteValueSource.Precomputed(),
                        precomputed.ColumnName.Value
                    )
                );
            }

            Root = RootPlan(
                columns,
                bindings,
                [
                    new KeyUnificationWritePlan(
                        canonical.ColumnName,
                        CanonicalIndex,
                        [
                            new KeyUnificationMemberWritePlan.ScalarMember(
                                code.ColumnName,
                                Path("$.code"),
                                intType,
                                codePresent.ColumnName,
                                CodePresenceIndex,
                                PresenceIsSynthetic: true
                            ),
                            new KeyUnificationMemberWritePlan.ScalarMember(
                                periodCode.ColumnName,
                                Path("$.period.code"),
                                intType,
                                periodCodePresent.ColumnName,
                                PeriodCodePresenceIndex,
                                PresenceIsSynthetic: true
                            ),
                        ]
                    ),
                ]
            );
            var plan = ResourcePlan(Root);

            var body = new JsonObject { ["name"] = "Ada" };
            if (requestCode is not null)
            {
                body["code"] = requestCode;
            }
            var request = CreateRequest(
                body,
                true,
                RequestVisiblePresentScope("$"),
                RequestVisibleAbsentScope(PeriodScope, creatable: false)
            );
            var context = CreateContext(
                request,
                new JsonObject(),
                StoredVisiblePresentScope("$"),
                StoredVisiblePresentScope(PeriodScope, hiddenPeriodPaths)
            );

            Synthesize(
                plan,
                body,
                FlattenedRoot(Root, [DocumentId, "Ada"]),
                BuildCurrentStateWithSingleRootRow(plan, [DocumentId, .. storedRoot]),
                request,
                context,
                requiredRootMemberPaths
            );
        }

        private protected object?[] MergedRoot() => MergedRootRow(TableState(Root));
    }

    /// <summary>
    /// The profile hides period.code, which is stored, so it alone keeps period.
    /// </summary>
    [TestFixture]
    public class Given_A_Stored_Hidden_Key_Unified_Member_Keeps_The_Object
        : Given_An_Omitted_Object_With_A_Key_Unified_Member
    {
        [SetUp]
        public void Setup() =>
            Run(
                requestCode: null,
                hiddenPeriodPaths: ["code"],
                storedRoot: ["Ada", "2020-01-01", "Optional", 7, null, true, null, 7],
                "period.beginDate"
            );

        [Test]
        public void It_keeps_the_required_member_and_clears_the_optional_one()
        {
            var merged = MergedRoot();
            merged[BeginDateIndex].Should().Be("2020-01-01");
            merged[NoteIndex].Should().BeNull();
        }

        [Test]
        public void It_keeps_the_hidden_key_unified_member()
        {
            var merged = MergedRoot();
            merged[CanonicalIndex].Should().Be(7);
            merged[CodePresenceIndex].Should().BeNull();
            merged[PeriodCodePresenceIndex].Should().Be(true);
        }
    }

    /// <summary>
    /// The profile hides period.code, which is stored and keeps period, although the visible root
    /// code, which the request sends again, also supplies the shared canonical value.
    /// </summary>
    [TestFixture]
    public class Given_A_Stored_Hidden_Key_Unified_Member_Beside_A_Shared_Canonical
        : Given_An_Omitted_Object_With_A_Key_Unified_Member
    {
        [SetUp]
        public void Setup() =>
            Run(
                requestCode: 7,
                hiddenPeriodPaths: ["code"],
                storedRoot: ["Ada", "2020-01-01", null, 7, true, true, 7, 7],
                "period.beginDate"
            );

        [Test]
        public void It_keeps_the_required_member() => MergedRoot()[BeginDateIndex].Should().Be("2020-01-01");

        [Test]
        public void It_keeps_both_key_unified_members_present()
        {
            var merged = MergedRoot();
            merged[CanonicalIndex].Should().Be(7);
            merged[CodePresenceIndex].Should().Be(true);
            merged[PeriodCodePresenceIndex].Should().Be(true);
        }
    }

    /// <summary>
    /// The profile hides period.note, which is stored and keeps period. period requires
    /// period.code, which is visible and the only stored source of the canonical value, 7.
    /// </summary>
    public abstract class Given_An_Object_Kept_By_Hidden_Data_That_Requires_A_Key_Unified_Member
        : Given_An_Omitted_Object_With_A_Key_Unified_Member
    {
        /// <param name="requestCode">The root code the request sends, or null to omit it.</param>
        protected void Run(int? requestCode) =>
            Run(
                requestCode,
                hiddenPeriodPaths: ["note"],
                storedRoot: ["Ada", "2020-01-01", "Hidden", 7, null, true, null, 7],
                "period.beginDate",
                "period.code"
            );
    }

    [TestFixture]
    public class Given_A_Required_Key_Unified_Member_Of_An_Object_Kept_By_Hidden_Data
        : Given_An_Object_Kept_By_Hidden_Data_That_Requires_A_Key_Unified_Member
    {
        [SetUp]
        public void Setup() => Run(requestCode: null);

        [Test]
        public void It_keeps_the_canonical_value_and_presence_of_the_required_member()
        {
            var merged = MergedRoot();
            merged[CanonicalIndex].Should().Be(7);
            merged[CodePresenceIndex].Should().BeNull();
            merged[PeriodCodePresenceIndex].Should().Be(true);
        }

        [Test]
        public void It_keeps_the_required_and_hidden_members()
        {
            var merged = MergedRoot();
            merged[BeginDateIndex].Should().Be("2020-01-01");
            merged[NoteIndex].Should().Be("Hidden");
        }
    }

    [TestFixture]
    public class Given_The_Request_Sends_The_Stored_Code
        : Given_An_Object_Kept_By_Hidden_Data_That_Requires_A_Key_Unified_Member
    {
        [SetUp]
        public void Setup() => Run(requestCode: 7);

        [Test]
        public void It_stores_the_code_with_both_members_present()
        {
            var merged = MergedRoot();
            merged[CanonicalIndex].Should().Be(7);
            merged[CodePresenceIndex].Should().Be(true);
            merged[PeriodCodePresenceIndex].Should().Be(true);
            merged[BeginDateIndex].Should().Be("2020-01-01");
            merged[NoteIndex].Should().Be("Hidden");
        }
    }

    /// <summary>
    /// The root resolver runs before the merge defers request validation, so the conflict
    /// escapes synthesis for the write executor to report.
    /// </summary>
    [TestFixture]
    public class Given_The_Request_Changes_The_Code
        : Given_An_Object_Kept_By_Hidden_Data_That_Requires_A_Key_Unified_Member
    {
        [Test]
        public void It_rejects_the_write_as_a_key_unification_conflict()
        {
            var failure = FluentActions
                .Invoking(() => Run(requestCode: 9))
                .Should()
                .Throw<RelationalWriteRequestValidationException>()
                .Which.ValidationFailures.Should()
                .ContainSingle()
                .Subject;
            failure.Path.Value.Should().Be("$.period.code");
            failure
                .Message.Should()
                .Contain("Key-unification conflict")
                .And.Contain("resolved to 9")
                .And.Contain("resolved to 7");
        }
    }

    /// <summary>
    /// The profile hides period.code, which is not stored. The canonical column holds the value
    /// of the visible root code, which the request sends again, so it does not show that
    /// period.code is stored.
    /// </summary>
    [TestFixture]
    public class Given_A_Hidden_Key_Unified_Member_That_Is_Not_Stored_Beside_A_Shared_Canonical
        : Given_An_Omitted_Object_With_A_Key_Unified_Member
    {
        [SetUp]
        public void Setup() =>
            Run(
                requestCode: 7,
                hiddenPeriodPaths: ["code"],
                storedRoot: ["Ada", "2020-01-01", null, 7, true, null, 7, null],
                "period.beginDate"
            );

        [Test]
        public void It_clears_the_object_in_full()
        {
            var merged = MergedRoot();
            merged[BeginDateIndex].Should().BeNull();
            merged[NoteIndex].Should().BeNull();
            merged[PeriodCodePresenceIndex].Should().BeNull();
        }

        [Test]
        public void It_takes_the_canonical_value_from_the_request()
        {
            var merged = MergedRoot();
            merged[CanonicalIndex].Should().Be(7);
            merged[CodePresenceIndex].Should().Be(true);
        }
    }

    /// <summary>
    /// The root requires code, which the request changes. Hidden period.note keeps period.
    /// </summary>
    [TestFixture]
    public class Given_A_Required_Top_Level_Key_Unified_Member_The_Request_Changes
        : Given_An_Omitted_Object_With_A_Key_Unified_Member
    {
        [SetUp]
        public void Setup() =>
            Run(
                requestCode: 9,
                hiddenPeriodPaths: ["note"],
                storedRoot: ["Ada", "2020-01-01", "Hidden", 7, true, null, 7, null],
                "code",
                "period.beginDate"
            );

        [Test]
        public void It_takes_the_canonical_value_from_the_request()
        {
            var merged = MergedRoot();
            merged[CanonicalIndex].Should().Be(9);
            merged[CodePresenceIndex].Should().Be(true);
            merged[PeriodCodePresenceIndex].Should().BeNull();
        }

        [Test]
        public void It_keeps_the_required_and_hidden_members_of_the_object()
        {
            var merged = MergedRoot();
            merged[BeginDateIndex].Should().Be("2020-01-01");
            merged[NoteIndex].Should().Be("Hidden");
        }
    }
}
