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
/// A profiled update keeps stored addresses and omits the optional period object of a matched
/// address. When data the profile hides keeps that address's period in the stored document,
/// period keeps the members its schema requires, including its required items collection and
/// key-unified members; when it holds nothing hidden, it is removed in full. Each address is
/// decided on its own data. Plans follow the write-plan compiler: a key-unified member has an
/// alias column but no binding of its own, and the items and notes tables hang from the address
/// row through the inlined period object.
/// </summary>
public abstract class ProfileOmittedCollectionItemObjectRetentionTests
{
    private protected const long DocumentId = 345L;
    private protected const int BeginDateIndex = 4;
    private protected const int RoomIndex = 5;
    private protected const int NoteIndex = 6;
    private protected const int CanonicalIndex = 7;
    private protected const int CodePresenceIndex = 8;
    private protected const int PeriodCodePresenceIndex = 9;

    private const string AddressesScope = "$.addresses[*]";
    private const string PeriodScope = "$.addresses[*].period";
    private const string ItemsScope = "$.addresses[*].period.items[*]";
    private const string NotesScope = "$.addresses[*].period.notes[*]";
    private const int IdentityIndex = 3;
    private const int ChildParentItemIdIndex = 1;
    private static readonly DbSchemaName _schema = new("edfi");

    private protected ProfileMergeOutcome Outcome { get; private set; }
    private protected RelationalWriteMergeResult Result => UnwrapMergeResult(Outcome);
    private protected TableWritePlan Addresses { get; private set; } = null!;
    private protected TableWritePlan Items { get; private set; } = null!;
    private protected TableWritePlan Notes { get; private set; } = null!;

    /// <summary>
    /// One stored address and what the request sends for it.
    /// </summary>
    /// <param name="Identity">The address identity.</param>
    /// <param name="ItemId">The stored address row's collection item id.</param>
    /// <param name="StoredPeriodValues">
    /// Stored values for period.beginDate, period.room and period.note, followed, when the plan
    /// unifies keys, by the canonical, code presence, period.code presence, code alias and
    /// period.code alias columns.
    /// </param>
    /// <param name="HiddenPeriodPaths">The period members the profile hides for this address.</param>
    /// <param name="StoredItems">Identities of the stored items under period.</param>
    /// <param name="StoredNotes">Identities of the stored notes under period, which the profile hides.</param>
    /// <param name="RequestPeriod">The period the request sends, or null to omit it.</param>
    /// <param name="RequestCode">The address code the request sends, or null to omit it.</param>
    /// <param name="PeriodHidden">
    /// Whether the profile hides all of period for this address. Core then reports period as
    /// hidden on both sides and shows none of its stored items, and the request holds no period.
    /// </param>
    private protected sealed record AddressInput(
        string Identity,
        long ItemId,
        object?[] StoredPeriodValues,
        string[] HiddenPeriodPaths,
        string[] StoredItems,
        string[] StoredNotes,
        JsonObject? RequestPeriod = null,
        int? RequestCode = null,
        bool PeriodHidden = false
    );

    private protected void Synthesize(
        bool unifyCodes,
        IReadOnlyList<AddressInput> addresses,
        params string[] requiredAddressMemberPaths
    )
    {
        var (rootColumns, rootBindings) = RootColumns();
        var root = RootPlan(rootColumns, rootBindings);
        Addresses = AddressesPlan(unifyCodes, _periodMembers);
        Items = ChildPlan("ThingAddressPeriodItem", ItemsScope);
        Notes = ChildPlan("ThingAddressPeriodNote", NotesScope);
        var plan = new ResourceWritePlan(
            new RelationalResourceModel(
                Resource: new QualifiedResourceName("Ed-Fi", "Thing"),
                PhysicalSchema: _schema,
                StorageKind: ResourceStorageKind.RelationalTables,
                Root: root.TableModel,
                TablesInDependencyOrder:
                [
                    root.TableModel,
                    Addresses.TableModel,
                    Items.TableModel,
                    Notes.TableModel,
                ],
                DocumentReferenceBindings: [],
                DescriptorEdgeSources: []
            ),
            [root, Addresses, Items, Notes]
        );

        var requestAddresses = new JsonArray();
        var addressCandidates = new List<CollectionWriteCandidate>();
        var visibleRequestItems = new List<VisibleRequestCollectionItem>();
        var requestScopeStates = new List<RequestScopeState> { RequestVisiblePresentScope("$") };
        var storedScopeStates = new List<StoredScopeState> { StoredVisiblePresentScope("$") };
        var visibleStoredRows = new List<VisibleStoredCollectionRow>();
        var storedAddressRows = new List<object?[]>();
        var storedItemRows = new List<object?[]>();
        var storedNoteRows = new List<object?[]>();
        var nextChildItemId = 201L;

        for (var addressOrdinal = 0; addressOrdinal < addresses.Count; addressOrdinal++)
        {
            var address = addresses[addressOrdinal];
            var periodAddress = new ScopeInstanceAddress(
                PeriodScope,
                [new AncestorCollectionInstance(AddressesScope, SemanticIdentity(address.Identity))]
            );
            var requestPath = $"$.addresses[{addressOrdinal}]";

            var requestItem = new JsonObject { ["identityField0"] = address.Identity };
            if (address.RequestCode is not null)
            {
                requestItem["code"] = address.RequestCode;
            }
            var itemCandidates = new List<CollectionWriteCandidate>();
            if (address.RequestPeriod is { } requestPeriod)
            {
                requestItem["period"] = requestPeriod.DeepClone();
                var requestItems = requestPeriod["items"]?.AsArray() ?? new JsonArray();
                for (var itemOrdinal = 0; itemOrdinal < requestItems.Count; itemOrdinal++)
                {
                    var itemIdentity = requestItems[itemOrdinal]!["identityField0"]!.GetValue<string>();
                    itemCandidates.Add(
                        Candidate(Items, [addressOrdinal, itemOrdinal], itemIdentity, [DocumentId])
                    );
                    visibleRequestItems.Add(
                        new VisibleRequestCollectionItem(
                            new CollectionRowAddress(
                                ItemsScope,
                                periodAddress,
                                SemanticIdentity(itemIdentity)
                            ),
                            Creatable: true,
                            RequestJsonPath: $"{requestPath}.period.items[{itemOrdinal}]"
                        )
                    );
                }
            }
            requestAddresses.Add(requestItem);

            object?[] requestPeriodValues =
            [
                address.RequestPeriod?["beginDate"]?.GetValue<string>(),
                address.RequestPeriod?["room"]?.GetValue<string>(),
                null,
                .. unifyCodes ? new object?[] { null, null, null } : [],
            ];
            addressCandidates.Add(
                Candidate(Addresses, [addressOrdinal], address.Identity, requestPeriodValues, itemCandidates)
            );
            visibleRequestItems.Add(
                new VisibleRequestCollectionItem(
                    new CollectionRowAddress(
                        AddressesScope,
                        new ScopeInstanceAddress("$", []),
                        SemanticIdentity(address.Identity)
                    ),
                    Creatable: true,
                    RequestJsonPath: requestPath
                )
            );
            var requestPeriodVisibility = address.RequestPeriod is null
                ? ProfileVisibilityKind.VisibleAbsent
                : ProfileVisibilityKind.VisiblePresent;
            requestScopeStates.Add(
                address.PeriodHidden
                    ? new RequestScopeState(periodAddress, ProfileVisibilityKind.Hidden, Creatable: false)
                    : new RequestScopeState(periodAddress, requestPeriodVisibility, Creatable: true)
            );

            storedScopeStates.Add(
                new StoredScopeState(
                    periodAddress,
                    address.PeriodHidden
                        ? ProfileVisibilityKind.Hidden
                        : ProfileVisibilityKind.VisiblePresent,
                    [.. address.HiddenPeriodPaths]
                )
            );
            visibleStoredRows.Add(
                new VisibleStoredCollectionRow(
                    new CollectionRowAddress(
                        AddressesScope,
                        new ScopeInstanceAddress("$", []),
                        SemanticIdentity(address.Identity)
                    ),
                    []
                )
            );
            storedAddressRows.Add([
                address.ItemId,
                DocumentId,
                addressOrdinal,
                address.Identity,
                .. address.StoredPeriodValues,
            ]);

            for (var itemOrdinal = 0; itemOrdinal < address.StoredItems.Length; itemOrdinal++)
            {
                storedItemRows.Add([
                    nextChildItemId++,
                    address.ItemId,
                    itemOrdinal,
                    address.StoredItems[itemOrdinal],
                    DocumentId,
                ]);
                if (address.PeriodHidden)
                {
                    continue;
                }
                visibleStoredRows.Add(
                    new VisibleStoredCollectionRow(
                        new CollectionRowAddress(
                            ItemsScope,
                            periodAddress,
                            SemanticIdentity(address.StoredItems[itemOrdinal])
                        ),
                        []
                    )
                );
            }
            for (var noteOrdinal = 0; noteOrdinal < address.StoredNotes.Length; noteOrdinal++)
            {
                storedNoteRows.Add([
                    nextChildItemId++,
                    address.ItemId,
                    noteOrdinal,
                    address.StoredNotes[noteOrdinal],
                    DocumentId,
                ]);
            }
        }

        var body = new JsonObject { ["name"] = "Ada", ["addresses"] = requestAddresses };
        var request = new ProfileAppliedWriteRequest(
            body,
            RootResourceCreatable: true,
            [.. requestScopeStates],
            [.. visibleRequestItems]
        );
        var context = new ProfileAppliedWriteContext(
            request,
            new JsonObject(),
            [.. storedScopeStates],
            [.. visibleStoredRows]
        );
        var currentState = new RelationalWriteCurrentState(
            new DocumentMetadataRow(
                DocumentId: DocumentId,
                DocumentUuid: Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb"),
                ContentVersion: 1L,
                ContentLastModifiedAt: new DateTimeOffset(2026, 4, 17, 12, 0, 0, TimeSpan.Zero),
                ResourceKeyId: 1
            ),
            [
                new HydratedTableRows(
                    root.TableModel,
                    [
                        [DocumentId, "Ada"],
                    ]
                ),
                new HydratedTableRows(Addresses.TableModel, storedAddressRows),
                new HydratedTableRows(Items.TableModel, storedItemRows),
                new HydratedTableRows(Notes.TableModel, storedNoteRows),
            ],
            []
        );

        Outcome = BuildProfileSynthesizer()
            .Synthesize(
                new RelationalWriteProfileMergeRequest(
                    writePlan: plan,
                    flattenedWriteSet: new FlattenedWriteSet(
                        new RootWriteRowBuffer(
                            root,
                            [
                                new FlattenedWriteValue.Literal(DocumentId),
                                new FlattenedWriteValue.Literal("Ada"),
                            ],
                            collectionCandidates: addressCandidates
                        )
                    ),
                    writableRequestBody: body,
                    currentState: currentState,
                    profileRequest: request,
                    profileAppliedContext: context,
                    resolvedReferences: EmptyResolvedReferenceSet()
                )
                {
                    RequiredMemberPathsByTableScope = new Dictionary<string, IReadOnlySet<string>>
                    {
                        ["$"] = new HashSet<string>(),
                        [AddressesScope] = new HashSet<string>(requiredAddressMemberPaths),
                    },
                }
            );
    }

    private protected static object?[] RowValues(RelationalWriteMergedTableRow row) =>
        [.. row.Values.Select(value => ((FlattenedWriteValue.Literal)value).Value)];

    private protected RelationalWriteMergedTableState TableState(TableWritePlan tablePlan) =>
        Result.TablesInDependencyOrder.Single(state =>
            state.TableWritePlan.TableModel.Table.Equals(tablePlan.TableModel.Table)
        );

    private protected object?[] MergedAddress(string identity) =>
        TableState(Addresses)
            .MergedRows.Select(RowValues)
            .Single(values => Equals(values[IdentityIndex], identity));

    private protected object?[][] MergedChildRows(TableWritePlan childPlan, long addressItemId) =>
        ChildRows(childPlan, addressItemId, state => state.MergedRows);

    private protected object?[][] CurrentChildRows(TableWritePlan childPlan, long addressItemId) =>
        ChildRows(childPlan, addressItemId, state => state.CurrentRows);

    /// <summary>
    /// Returns the rows of <paramref name="childPlan"/> under the address, none when the merge
    /// leaves the table untouched.
    /// </summary>
    private object?[][] ChildRows(
        TableWritePlan childPlan,
        long addressItemId,
        Func<RelationalWriteMergedTableState, IEnumerable<RelationalWriteMergedTableRow>> rows
    )
    {
        var state = Result.TablesInDependencyOrder.SingleOrDefault(table =>
            table.TableWritePlan.TableModel.Table.Equals(childPlan.TableModel.Table)
        );
        return state is null
            ? []
            :
            [
                .. rows(state)
                    .Select(RowValues)
                    .Where(values => Equals(values[ChildParentItemIdIndex], addressItemId)),
            ];
    }

    private protected void AssertChildRowsAreKeptAsStored(
        TableWritePlan childPlan,
        long addressItemId,
        int storedRowCount
    )
    {
        var current = CurrentChildRows(childPlan, addressItemId);
        current.Should().HaveCount(storedRowCount);
        MergedChildRows(childPlan, addressItemId).Should().BeEquivalentTo(current);
    }

    private protected void AssertChildRowsAreDeleted(
        TableWritePlan childPlan,
        long addressItemId,
        int storedRowCount
    )
    {
        CurrentChildRows(childPlan, addressItemId).Should().HaveCount(storedRowCount);
        MergedChildRows(childPlan, addressItemId).Should().BeEmpty();
    }

    private static ImmutableArray<SemanticIdentityPart> SemanticIdentity(string value) =>
        [new SemanticIdentityPart("$.identityField0", JsonValue.Create(value), IsPresent: true)];

    /// <summary>
    /// Builds a request candidate: null storage-managed values, the identity, then
    /// <paramref name="trailingValues"/> in binding order.
    /// </summary>
    private static CollectionWriteCandidate Candidate(
        TableWritePlan tablePlan,
        int[] ordinalPath,
        string identity,
        object?[] trailingValues,
        IEnumerable<CollectionWriteCandidate>? childCandidates = null
    ) =>
        new(
            tableWritePlan: tablePlan,
            ordinalPath: ordinalPath,
            requestOrder: ordinalPath[^1],
            values:
            [
                new FlattenedWriteValue.Literal(null),
                new FlattenedWriteValue.Literal(null),
                new FlattenedWriteValue.Literal(null),
                new FlattenedWriteValue.Literal(identity),
                .. trailingValues.Select(value => new FlattenedWriteValue.Literal(value)),
            ],
            semanticIdentityValues: [identity],
            semanticIdentityInOrder: SemanticIdentity(identity),
            collectionCandidates: childCandidates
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

    private static WriteColumnBinding Binding(DbColumnModel column, WriteValueSource source) =>
        new(column, source, column.ColumnName.Value);

    private static (List<DbColumnModel> Columns, List<WriteColumnBinding> Bindings) RootColumns()
    {
        var documentId = Column("DocumentId", ColumnKind.ParentKeyPart, null);
        var name = Column("Name", ColumnKind.Scalar, StringType(), "$.name");
        return (
            [documentId, name],
            [Binding(documentId, new WriteValueSource.DocumentId()), ScalarBinding(name, StringType())]
        );
    }

    private static TableWritePlan RootPlan(List<DbColumnModel> columns, List<WriteColumnBinding> bindings)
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
            KeyUnificationPlans: []
        );
    }

    /// <summary>
    /// The scalar members of period stored on the address row: beginDate, room and note.
    /// </summary>
    private static readonly (string ColumnName, string SourceJsonPath)[] _periodMembers =
    [
        ("PeriodBeginDate", "$.period.beginDate"),
        ("PeriodRoom", "$.period.room"),
        ("PeriodNote", "$.period.note"),
    ];

    /// <summary>
    /// The addresses collection, keyed by identityField0, with a string column on the address
    /// row for each of <paramref name="scalarMembers"/>. When <paramref name="unifyCodes"/>, the
    /// address's code and period.code share one canonical column, each with a synthetic presence
    /// column.
    /// </summary>
    /// <param name="scalarMembers">The column name and source JSON path of each scalar member.</param>
    private static TableWritePlan AddressesPlan(
        bool unifyCodes,
        params (string ColumnName, string SourceJsonPath)[] scalarMembers
    )
    {
        var itemId = Column("CollectionItemId", ColumnKind.CollectionKey, null);
        var documentId = Column("Thing_DocumentId", ColumnKind.ParentKeyPart, null);
        var ordinal = Column("Ordinal", ColumnKind.Ordinal, null);
        var identity = Column("IdentityField0", ColumnKind.Scalar, StringType(), "$.identityField0");
        List<DbColumnModel> columns = [itemId, documentId, ordinal, identity];
        List<WriteColumnBinding> bindings =
        [
            Binding(itemId, new WriteValueSource.Precomputed()),
            Binding(documentId, new WriteValueSource.ParentKeyPart(0)),
            Binding(ordinal, new WriteValueSource.Ordinal()),
            ScalarBinding(identity, StringType()),
        ];
        DbColumnModel[] scalars =
        [
            .. scalarMembers.Select(member =>
                Column(member.ColumnName, ColumnKind.Scalar, StringType(), member.SourceJsonPath)
            ),
        ];
        columns.AddRange(scalars);
        bindings.AddRange(scalars.Select(column => ScalarBinding(column, StringType())));
        List<KeyUnificationWritePlan> keyUnificationPlans = [];

        if (unifyCodes)
        {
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
            bindings.AddRange([
                Binding(canonical, new WriteValueSource.Precomputed()),
                Binding(codePresent, new WriteValueSource.Precomputed()),
                Binding(periodCodePresent, new WriteValueSource.Precomputed()),
            ]);
            keyUnificationPlans.Add(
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
                )
            );
        }

        var table = new DbTableModel(
            Table: new DbTableName(_schema, "ThingAddress"),
            JsonScope: Path(AddressesScope),
            Key: new TableKey(
                "PK_ThingAddress",
                [new DbKeyColumn(itemId.ColumnName, ColumnKind.CollectionKey)]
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
            BulkInsertBatching: new BulkInsertBatchingInfo(1000, bindings.Count, 65535),
            ColumnBindings: bindings,
            KeyUnificationPlans: keyUnificationPlans,
            CollectionMergePlan: new CollectionMergePlan(
                SemanticIdentityBindings:
                [
                    new CollectionMergeSemanticIdentityBinding(identity.SourceJsonPath!.Value, IdentityIndex),
                ],
                StableRowIdentityBindingIndex: 0,
                UpdateByStableRowIdentitySql: "UPDATE",
                DeleteByStableRowIdentitySql: "DELETE",
                OrdinalBindingIndex: 2,
                // Like the compiler: every binding but the row key and the locator, in binding order.
                CompareBindingIndexesInOrder: [.. Enumerable.Range(2, bindings.Count - 2)]
            ),
            CollectionKeyPreallocationPlan: new CollectionKeyPreallocationPlan(itemId.ColumnName, 0)
        );
    }

    /// <summary>
    /// A collection under a collection row, keyed by identityField0, with a string column for
    /// each of <paramref name="scalarMembers"/>. The parent collection row is its table-backed
    /// parent; the compiler also gives it a root-scope locator.
    /// </summary>
    /// <param name="scalarMembers">The column name and source JSON path of each scalar member.</param>
    private static TableWritePlan ChildPlan(
        string tableName,
        string jsonScope,
        params (string ColumnName, string SourceJsonPath)[] scalarMembers
    )
    {
        var itemId = Column("ChildItemId", ColumnKind.CollectionKey, null);
        var parentItemId = Column("ParentItemId", ColumnKind.ParentKeyPart, null);
        var ordinal = Column("Ordinal", ColumnKind.Ordinal, null);
        var identity = Column("IdentityField0", ColumnKind.Scalar, StringType(), "$.identityField0");
        DbColumnModel[] scalars =
        [
            .. scalarMembers.Select(member =>
                Column(member.ColumnName, ColumnKind.Scalar, StringType(), member.SourceJsonPath)
            ),
        ];
        var rootDocumentId = Column("RootDocumentId", ColumnKind.ParentKeyPart, null);
        DbColumnModel[] columns = [itemId, parentItemId, ordinal, identity, .. scalars, rootDocumentId];

        var table = new DbTableModel(
            Table: new DbTableName(_schema, tableName),
            JsonScope: Path(jsonScope),
            Key: new TableKey(
                "PK_" + tableName,
                [new DbKeyColumn(itemId.ColumnName, ColumnKind.CollectionKey)]
            ),
            Columns: columns,
            Constraints: []
        )
        {
            IdentityMetadata = new DbTableIdentityMetadata(
                TableKind: DbTableKind.Collection,
                PhysicalRowIdentityColumns: [itemId.ColumnName],
                RootScopeLocatorColumns: [rootDocumentId.ColumnName],
                ImmediateParentScopeLocatorColumns: [parentItemId.ColumnName],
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
                Binding(itemId, new WriteValueSource.Precomputed()),
                Binding(parentItemId, new WriteValueSource.ParentKeyPart(0)),
                Binding(ordinal, new WriteValueSource.Ordinal()),
                ScalarBinding(identity, StringType()),
                .. scalars.Select(column => ScalarBinding(column, StringType())),
                Binding(rootDocumentId, new WriteValueSource.DocumentId()),
            ],
            KeyUnificationPlans: [],
            CollectionMergePlan: new CollectionMergePlan(
                SemanticIdentityBindings:
                [
                    new CollectionMergeSemanticIdentityBinding(identity.SourceJsonPath!.Value, IdentityIndex),
                ],
                StableRowIdentityBindingIndex: 0,
                UpdateByStableRowIdentitySql: "UPDATE",
                DeleteByStableRowIdentitySql: "DELETE",
                OrdinalBindingIndex: 2,
                // Like the compiler: every binding but the row key and the locators, in binding order.
                CompareBindingIndexesInOrder:
                [
                    2,
                    IdentityIndex,
                    .. Enumerable.Range(IdentityIndex + 1, scalars.Length),
                ]
            ),
            CollectionKeyPreallocationPlan: new CollectionKeyPreallocationPlan(itemId.ColumnName, 0)
        );
    }

    /// <summary>
    /// Two stored addresses whose period requires beginDate and an items collection. The profile
    /// hides period.note and the notes collection; period.room is optional and visible. A2 holds
    /// nothing hidden and omits period in every fixture.
    /// </summary>
    public abstract class Given_Two_Addresses_With_A_Period_That_Requires_Items
        : ProfileOmittedCollectionItemObjectRetentionTests
    {
        private protected const long A1ItemId = 101L;
        private protected const long A2ItemId = 102L;

        private protected void Run(
            string? a1StoredNote,
            string[] a1StoredNotes,
            JsonObject? a1RequestPeriod
        ) =>
            Synthesize(
                unifyCodes: false,
                [
                    new AddressInput(
                        "A1",
                        A1ItemId,
                        ["2020-01-01", "R1", a1StoredNote],
                        ["note"],
                        ["I1", "I2"],
                        a1StoredNotes,
                        a1RequestPeriod
                    ),
                    new AddressInput("A2", A2ItemId, ["2021-01-01", "R2", null], ["note"], ["J1"], []),
                ],
                "identityField0",
                "period.beginDate",
                "period.items"
            );

        private protected void AssertTheAddressThatHoldsNothingHiddenLosesItsPeriod()
        {
            var a2 = MergedAddress("A2");
            a2[BeginDateIndex].Should().BeNull();
            a2[RoomIndex].Should().BeNull();
            AssertChildRowsAreDeleted(Items, A2ItemId, storedRowCount: 1);
        }
    }

    /// <summary>
    /// A1 omits period, which a hidden note on the address row or a hidden notes row keeps.
    /// </summary>
    [TestFixture("hidden member")]
    [TestFixture("hidden collection row")]
    public class Given_Addresses_That_Omit_The_Period(string hiddenData)
        : Given_Two_Addresses_With_A_Period_That_Requires_Items
    {
        private bool HiddenMember => hiddenData == "hidden member";

        [SetUp]
        public void Setup() =>
            Run(
                a1StoredNote: HiddenMember ? "Hidden" : null,
                a1StoredNotes: HiddenMember ? [] : ["N1"],
                a1RequestPeriod: null
            );

        [Test]
        public void It_keeps_the_required_member_and_clears_the_optional_one()
        {
            var a1 = MergedAddress("A1");
            a1[BeginDateIndex].Should().Be("2020-01-01");
            a1[RoomIndex].Should().BeNull();
        }

        [Test]
        public void It_keeps_the_hidden_data()
        {
            MergedAddress("A1")[NoteIndex].Should().Be(HiddenMember ? "Hidden" : null);
            AssertChildRowsAreKeptAsStored(Notes, A1ItemId, storedRowCount: HiddenMember ? 0 : 1);
        }

        [Test]
        public void It_keeps_every_row_of_the_required_collection_as_stored() =>
            AssertChildRowsAreKeptAsStored(Items, A1ItemId, storedRowCount: 2);

        [Test]
        public void It_removes_the_period_of_the_address_that_holds_nothing_hidden() =>
            AssertTheAddressThatHoldsNothingHiddenLosesItsPeriod();
    }

    /// <summary>
    /// A1 sends period with a new beginDate and only item I1, and holds a hidden note.
    /// </summary>
    [TestFixture]
    public class Given_An_Address_That_Updates_The_Period
        : Given_Two_Addresses_With_A_Period_That_Requires_Items
    {
        [SetUp]
        public void Setup() =>
            Run(
                a1StoredNote: "Hidden",
                a1StoredNotes: [],
                a1RequestPeriod: new JsonObject
                {
                    ["beginDate"] = "2022-02-02",
                    ["items"] = new JsonArray(new JsonObject { ["identityField0"] = "I1" }),
                }
            );

        [Test]
        public void It_takes_the_visible_members_from_the_request()
        {
            var a1 = MergedAddress("A1");
            a1[BeginDateIndex].Should().Be("2022-02-02");
            a1[RoomIndex].Should().BeNull();
            a1[NoteIndex].Should().Be("Hidden");
        }

        [Test]
        public void It_merges_the_required_collection_from_the_request() =>
            MergedChildRows(Items, A1ItemId).Select(row => row[IdentityIndex]).Should().Equal("I1");

        [Test]
        public void It_removes_the_period_of_the_address_that_holds_nothing_hidden() =>
            AssertTheAddressThatHoldsNothingHiddenLosesItsPeriod();
    }

    /// <summary>
    /// The profile hides all of A1's period, so the request holds none of it, and Core reports
    /// period, with all its members, and its items as hidden. Period's absence from the request
    /// node also reads as an omitted object, but the hidden period, its items included, stays
    /// exactly as stored.
    /// </summary>
    [TestFixture]
    public class Given_An_Address_Whose_Period_The_Profile_Hides
        : ProfileOmittedCollectionItemObjectRetentionTests
    {
        private const long A1ItemId = 101L;

        [SetUp]
        public void Setup() =>
            Synthesize(
                unifyCodes: false,
                [
                    new AddressInput(
                        "A1",
                        A1ItemId,
                        ["2020-01-01", "R1", "Hidden"],
                        ["beginDate", "room", "note"],
                        ["I1", "I2"],
                        ["N1"],
                        PeriodHidden: true
                    ),
                ],
                "identityField0",
                "period.beginDate",
                "period.items"
            );

        [Test]
        public void It_keeps_the_address_row_as_stored()
        {
            var current = TableState(Addresses)
                .CurrentRows.Select(RowValues)
                .Should()
                .ContainSingle()
                .Subject;
            var merged = MergedAddress("A1");
            merged.Should().Equal(current);
            merged[BeginDateIndex].Should().Be("2020-01-01");
            merged[RoomIndex].Should().Be("R1");
            merged[NoteIndex].Should().Be("Hidden");
        }

        [Test]
        public void It_keeps_every_row_of_the_required_collection_as_stored()
        {
            var current = CurrentChildRows(Items, A1ItemId);
            current.Select(row => row[IdentityIndex]).Should().Equal("I1", "I2");
            MergedChildRows(Items, A1ItemId)
                .Should()
                .BeEquivalentTo(current, options => options.WithStrictOrdering());
        }

        [Test]
        public void It_keeps_the_hidden_notes_as_stored() =>
            AssertChildRowsAreKeptAsStored(Notes, A1ItemId, storedRowCount: 1);
    }

    /// <summary>
    /// Two stored addresses each hold a period P1 whose optional term object requires beginDate
    /// and an items collection. The profile hides the notes collection under term; term.room is
    /// optional and visible. Both periods share one semantic identity, so only the full ancestor
    /// chain, address and period, tells their child rows apart. The request keeps both periods
    /// and omits each term. A hidden note keeps A1's term in the stored document; every stored
    /// child of A2's term is visible, so A2's term is removed in full.
    /// </summary>
    [TestFixture]
    public class Given_Periods_With_One_Identity_Under_Two_Addresses_That_Omit_The_Term
        : ProfileOmittedCollectionItemObjectRetentionTests
    {
        private const string PeriodsScope = "$.addresses[*].periods[*]";
        private const string TermScope = "$.addresses[*].periods[*].term";
        private const string TermItemsScope = "$.addresses[*].periods[*].term.items[*]";
        private const string TermNotesScope = "$.addresses[*].periods[*].term.notes[*]";
        private const string PeriodIdentity = "P1";
        private const long A1ItemId = 101L;
        private const long A2ItemId = 102L;
        private const long A1PeriodItemId = 201L;
        private const long A2PeriodItemId = 202L;
        private const int TermBeginDateIndex = 4;
        private const int TermRoomIndex = 5;

        /// <summary>
        /// Each stored address with its period: the stored term.beginDate and term.room, and the
        /// identities of the stored items and notes under the term.
        /// </summary>
        private static readonly (
            string Identity,
            long ItemId,
            long PeriodItemId,
            object?[] StoredTermValues,
            string[] StoredItems,
            string[] StoredNotes
        )[] _storedAddresses =
        [
            ("A1", A1ItemId, A1PeriodItemId, ["2020-01-01", "R1"], ["I1", "I2"], ["N1"]),
            ("A2", A2ItemId, A2PeriodItemId, ["2021-01-01", "R2"], ["J1"], []),
        ];

        private TableWritePlan _periods = null!;
        private TableWritePlan _termItems = null!;
        private TableWritePlan _termNotes = null!;

        [SetUp]
        public void Setup()
        {
            var (rootColumns, rootBindings) = RootColumns();
            var root = RootPlan(rootColumns, rootBindings);
            var addresses = AddressesPlan(unifyCodes: false);
            _periods = ChildPlan(
                "ThingAddressPeriod",
                PeriodsScope,
                ("TermBeginDate", "$.term.beginDate"),
                ("TermRoom", "$.term.room")
            );
            _termItems = ChildPlan("ThingAddressPeriodTermItem", TermItemsScope);
            _termNotes = ChildPlan("ThingAddressPeriodTermNote", TermNotesScope);
            TableWritePlan[] tablePlans = [root, addresses, _periods, _termItems, _termNotes];
            var plan = new ResourceWritePlan(
                new RelationalResourceModel(
                    Resource: new QualifiedResourceName("Ed-Fi", "Thing"),
                    PhysicalSchema: _schema,
                    StorageKind: ResourceStorageKind.RelationalTables,
                    Root: root.TableModel,
                    TablesInDependencyOrder: [.. tablePlans.Select(tablePlan => tablePlan.TableModel)],
                    DocumentReferenceBindings: [],
                    DescriptorEdgeSources: []
                ),
                tablePlans
            );

            var requestAddresses = new JsonArray();
            var addressCandidates = new List<CollectionWriteCandidate>();
            var visibleRequestItems = new List<VisibleRequestCollectionItem>();
            var requestScopeStates = new List<RequestScopeState> { RequestVisiblePresentScope("$") };
            var storedScopeStates = new List<StoredScopeState> { StoredVisiblePresentScope("$") };
            var visibleStoredRows = new List<VisibleStoredCollectionRow>();
            var storedAddressRows = new List<object?[]>();
            var storedPeriodRows = new List<object?[]>();
            var storedItemRows = new List<object?[]>();
            var storedNoteRows = new List<object?[]>();
            var nextChildItemId = 301L;

            for (var addressOrdinal = 0; addressOrdinal < _storedAddresses.Length; addressOrdinal++)
            {
                var (identity, itemId, periodItemId, storedTermValues, storedItems, storedNotes) =
                    _storedAddresses[addressOrdinal];
                var addressRowAddress = new CollectionRowAddress(
                    AddressesScope,
                    new ScopeInstanceAddress("$", []),
                    SemanticIdentity(identity)
                );
                var addressInstance = new AncestorCollectionInstance(
                    AddressesScope,
                    SemanticIdentity(identity)
                );
                var periodRowAddress = new CollectionRowAddress(
                    PeriodsScope,
                    new ScopeInstanceAddress(AddressesScope, [addressInstance]),
                    SemanticIdentity(PeriodIdentity)
                );
                var termAddress = new ScopeInstanceAddress(
                    TermScope,
                    [
                        addressInstance,
                        new AncestorCollectionInstance(PeriodsScope, SemanticIdentity(PeriodIdentity)),
                    ]
                );
                var requestPath = $"$.addresses[{addressOrdinal}]";

                // The request keeps the address and its period, and omits the period's term.
                requestAddresses.Add(
                    new JsonObject
                    {
                        ["identityField0"] = identity,
                        ["periods"] = new JsonArray(new JsonObject { ["identityField0"] = PeriodIdentity }),
                    }
                );
                addressCandidates.Add(
                    Candidate(
                        addresses,
                        [addressOrdinal],
                        identity,
                        [],
                        [Candidate(_periods, [addressOrdinal, 0], PeriodIdentity, [null, null, DocumentId])]
                    )
                );
                visibleRequestItems.Add(
                    new VisibleRequestCollectionItem(
                        addressRowAddress,
                        Creatable: true,
                        RequestJsonPath: requestPath
                    )
                );
                visibleRequestItems.Add(
                    new VisibleRequestCollectionItem(
                        periodRowAddress,
                        Creatable: true,
                        RequestJsonPath: $"{requestPath}.periods[0]"
                    )
                );
                requestScopeStates.Add(
                    new RequestScopeState(termAddress, ProfileVisibilityKind.VisibleAbsent, Creatable: true)
                );

                // The stored term holds no hidden member; Core shows its items and none of its notes.
                storedScopeStates.Add(
                    new StoredScopeState(termAddress, ProfileVisibilityKind.VisiblePresent, [])
                );
                visibleStoredRows.Add(new VisibleStoredCollectionRow(addressRowAddress, []));
                visibleStoredRows.Add(new VisibleStoredCollectionRow(periodRowAddress, []));
                storedAddressRows.Add([itemId, DocumentId, addressOrdinal, identity]);
                storedPeriodRows.Add([
                    periodItemId,
                    itemId,
                    0,
                    PeriodIdentity,
                    .. storedTermValues,
                    DocumentId,
                ]);
                for (var itemOrdinal = 0; itemOrdinal < storedItems.Length; itemOrdinal++)
                {
                    storedItemRows.Add([
                        nextChildItemId++,
                        periodItemId,
                        itemOrdinal,
                        storedItems[itemOrdinal],
                        DocumentId,
                    ]);
                    visibleStoredRows.Add(
                        new VisibleStoredCollectionRow(
                            new CollectionRowAddress(
                                TermItemsScope,
                                termAddress,
                                SemanticIdentity(storedItems[itemOrdinal])
                            ),
                            []
                        )
                    );
                }
                for (var noteOrdinal = 0; noteOrdinal < storedNotes.Length; noteOrdinal++)
                {
                    storedNoteRows.Add([
                        nextChildItemId++,
                        periodItemId,
                        noteOrdinal,
                        storedNotes[noteOrdinal],
                        DocumentId,
                    ]);
                }
            }

            var body = new JsonObject { ["name"] = "Ada", ["addresses"] = requestAddresses };
            var request = new ProfileAppliedWriteRequest(
                body,
                RootResourceCreatable: true,
                [.. requestScopeStates],
                [.. visibleRequestItems]
            );
            var context = new ProfileAppliedWriteContext(
                request,
                new JsonObject(),
                [.. storedScopeStates],
                [.. visibleStoredRows]
            );
            var currentState = new RelationalWriteCurrentState(
                new DocumentMetadataRow(
                    DocumentId: DocumentId,
                    DocumentUuid: Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb"),
                    ContentVersion: 1L,
                    ContentLastModifiedAt: new DateTimeOffset(2026, 4, 17, 12, 0, 0, TimeSpan.Zero),
                    ResourceKeyId: 1
                ),
                [
                    new HydratedTableRows(
                        root.TableModel,
                        [
                            [DocumentId, "Ada"],
                        ]
                    ),
                    new HydratedTableRows(addresses.TableModel, storedAddressRows),
                    new HydratedTableRows(_periods.TableModel, storedPeriodRows),
                    new HydratedTableRows(_termItems.TableModel, storedItemRows),
                    new HydratedTableRows(_termNotes.TableModel, storedNoteRows),
                ],
                []
            );

            Outcome = BuildProfileSynthesizer()
                .Synthesize(
                    new RelationalWriteProfileMergeRequest(
                        writePlan: plan,
                        flattenedWriteSet: new FlattenedWriteSet(
                            new RootWriteRowBuffer(
                                root,
                                [
                                    new FlattenedWriteValue.Literal(DocumentId),
                                    new FlattenedWriteValue.Literal("Ada"),
                                ],
                                collectionCandidates: addressCandidates
                            )
                        ),
                        writableRequestBody: body,
                        currentState: currentState,
                        profileRequest: request,
                        profileAppliedContext: context,
                        resolvedReferences: EmptyResolvedReferenceSet()
                    )
                    {
                        RequiredMemberPathsByTableScope = new Dictionary<string, IReadOnlySet<string>>
                        {
                            ["$"] = new HashSet<string>(),
                            [AddressesScope] = new HashSet<string> { "identityField0" },
                            [PeriodsScope] = new HashSet<string>
                            {
                                "identityField0",
                                "term.beginDate",
                                "term.items",
                            },
                        },
                    }
                );
        }

        /// <summary>
        /// Returns the merged period of the address, which must be its stored period, updated.
        /// </summary>
        private object?[] MergedPeriod(long addressItemId, long periodItemId)
        {
            var period = MergedChildRows(_periods, addressItemId).Should().ContainSingle().Subject;
            period[0].Should().Be(periodItemId);
            return period;
        }

        [Test]
        public void It_keeps_the_required_member_of_the_term_the_hidden_note_keeps_and_clears_the_optional_one()
        {
            var a1Period = MergedPeriod(A1ItemId, A1PeriodItemId);
            a1Period[TermBeginDateIndex].Should().Be("2020-01-01");
            a1Period[TermRoomIndex].Should().BeNull();
        }

        [Test]
        public void It_keeps_the_hidden_note_as_stored() =>
            AssertChildRowsAreKeptAsStored(_termNotes, A1PeriodItemId, storedRowCount: 1);

        [Test]
        public void It_keeps_every_row_of_the_required_collection_of_that_term_as_stored() =>
            AssertChildRowsAreKeptAsStored(_termItems, A1PeriodItemId, storedRowCount: 2);

        [Test]
        public void It_removes_the_term_whose_stored_children_are_all_visible()
        {
            var a2Period = MergedPeriod(A2ItemId, A2PeriodItemId);
            a2Period[TermBeginDateIndex].Should().BeNull();
            a2Period[TermRoomIndex].Should().BeNull();
            AssertChildRowsAreDeleted(_termItems, A2PeriodItemId, storedRowCount: 1);
        }
    }

    /// <summary>
    /// Stored addresses each hold an outer object with an inner object in it, both inlined on the
    /// address row. outer.inner.code is required of inner. The profile hides outer.note and
    /// outer.inner.note; outer.room and outer.inner.label are optional and visible.
    /// </summary>
    public abstract class Given_Addresses_With_An_Inner_Object_In_An_Outer_Object
        : ProfileOmittedCollectionItemObjectRetentionTests
    {
        private protected const int OuterRoomIndex = 4;
        private protected const int OuterNoteIndex = 5;
        private protected const int InnerCodeIndex = 6;
        private protected const int InnerLabelIndex = 7;
        private protected const int InnerNoteIndex = 8;
        private const string OuterScope = "$.addresses[*].outer";
        private const string InnerScope = "$.addresses[*].outer.inner";

        /// <summary>
        /// One stored address and the outer object the request sends for it.
        /// </summary>
        /// <param name="Identity">The address identity.</param>
        /// <param name="ItemId">The stored address row's collection item id.</param>
        /// <param name="StoredValues">
        /// Stored values for outer.room, outer.note, outer.inner.code, outer.inner.label and
        /// outer.inner.note.
        /// </param>
        /// <param name="RequestOuter">The outer object the request sends, or null to omit it.</param>
        private protected sealed record OuterAddressInput(
            string Identity,
            long ItemId,
            object?[] StoredValues,
            JsonObject? RequestOuter
        );

        private protected void Run(
            IReadOnlyList<OuterAddressInput> addresses,
            params string[] requiredAddressMemberPaths
        )
        {
            var (rootColumns, rootBindings) = RootColumns();
            var root = RootPlan(rootColumns, rootBindings);
            Addresses = AddressesPlan(
                unifyCodes: false,
                ("OuterRoom", "$.outer.room"),
                ("OuterNote", "$.outer.note"),
                ("OuterInnerCode", "$.outer.inner.code"),
                ("OuterInnerLabel", "$.outer.inner.label"),
                ("OuterInnerNote", "$.outer.inner.note")
            );
            var plan = new ResourceWritePlan(
                new RelationalResourceModel(
                    Resource: new QualifiedResourceName("Ed-Fi", "Thing"),
                    PhysicalSchema: _schema,
                    StorageKind: ResourceStorageKind.RelationalTables,
                    Root: root.TableModel,
                    TablesInDependencyOrder: [root.TableModel, Addresses.TableModel],
                    DocumentReferenceBindings: [],
                    DescriptorEdgeSources: []
                ),
                [root, Addresses]
            );

            var requestAddresses = new JsonArray();
            var addressCandidates = new List<CollectionWriteCandidate>();
            var visibleRequestItems = new List<VisibleRequestCollectionItem>();
            var requestScopeStates = new List<RequestScopeState> { RequestVisiblePresentScope("$") };
            var storedScopeStates = new List<StoredScopeState> { StoredVisiblePresentScope("$") };
            var visibleStoredRows = new List<VisibleStoredCollectionRow>();
            var storedAddressRows = new List<object?[]>();

            for (var addressOrdinal = 0; addressOrdinal < addresses.Count; addressOrdinal++)
            {
                var address = addresses[addressOrdinal];
                var rowAddress = new CollectionRowAddress(
                    AddressesScope,
                    new ScopeInstanceAddress("$", []),
                    SemanticIdentity(address.Identity)
                );
                AncestorCollectionInstance[] ancestors =
                [
                    new(AddressesScope, SemanticIdentity(address.Identity)),
                ];
                var outerAddress = new ScopeInstanceAddress(OuterScope, [.. ancestors]);
                var innerAddress = new ScopeInstanceAddress(InnerScope, [.. ancestors]);
                var requestOuter = address.RequestOuter;
                var requestInner = requestOuter?["inner"]?.AsObject();

                var requestItem = new JsonObject { ["identityField0"] = address.Identity };
                if (requestOuter is not null)
                {
                    requestItem["outer"] = requestOuter.DeepClone();
                }
                requestAddresses.Add(requestItem);

                // The request holds no hidden member, so outer.note and outer.inner.note are null.
                addressCandidates.Add(
                    Candidate(
                        Addresses,
                        [addressOrdinal],
                        address.Identity,
                        [
                            requestOuter?["room"]?.GetValue<string>(),
                            null,
                            requestInner?["code"]?.GetValue<string>(),
                            requestInner?["label"]?.GetValue<string>(),
                            null,
                        ]
                    )
                );
                visibleRequestItems.Add(
                    new VisibleRequestCollectionItem(
                        rowAddress,
                        Creatable: true,
                        RequestJsonPath: $"$.addresses[{addressOrdinal}]"
                    )
                );
                requestScopeStates.Add(
                    new RequestScopeState(outerAddress, RequestVisibility(requestOuter), Creatable: true)
                );
                requestScopeStates.Add(
                    new RequestScopeState(innerAddress, RequestVisibility(requestInner), Creatable: true)
                );

                storedScopeStates.Add(
                    new StoredScopeState(outerAddress, ProfileVisibilityKind.VisiblePresent, ["note"])
                );
                storedScopeStates.Add(
                    new StoredScopeState(innerAddress, ProfileVisibilityKind.VisiblePresent, ["note"])
                );
                visibleStoredRows.Add(new VisibleStoredCollectionRow(rowAddress, []));
                storedAddressRows.Add([
                    address.ItemId,
                    DocumentId,
                    addressOrdinal,
                    address.Identity,
                    .. address.StoredValues,
                ]);
            }

            var body = new JsonObject { ["name"] = "Ada", ["addresses"] = requestAddresses };
            var request = new ProfileAppliedWriteRequest(
                body,
                RootResourceCreatable: true,
                [.. requestScopeStates],
                [.. visibleRequestItems]
            );
            var context = new ProfileAppliedWriteContext(
                request,
                new JsonObject(),
                [.. storedScopeStates],
                [.. visibleStoredRows]
            );
            var currentState = new RelationalWriteCurrentState(
                new DocumentMetadataRow(
                    DocumentId: DocumentId,
                    DocumentUuid: Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb"),
                    ContentVersion: 1L,
                    ContentLastModifiedAt: new DateTimeOffset(2026, 4, 17, 12, 0, 0, TimeSpan.Zero),
                    ResourceKeyId: 1
                ),
                [
                    new HydratedTableRows(
                        root.TableModel,
                        [
                            [DocumentId, "Ada"],
                        ]
                    ),
                    new HydratedTableRows(Addresses.TableModel, storedAddressRows),
                ],
                []
            );

            Outcome = BuildProfileSynthesizer()
                .Synthesize(
                    new RelationalWriteProfileMergeRequest(
                        writePlan: plan,
                        flattenedWriteSet: new FlattenedWriteSet(
                            new RootWriteRowBuffer(
                                root,
                                [
                                    new FlattenedWriteValue.Literal(DocumentId),
                                    new FlattenedWriteValue.Literal("Ada"),
                                ],
                                collectionCandidates: addressCandidates
                            )
                        ),
                        writableRequestBody: body,
                        currentState: currentState,
                        profileRequest: request,
                        profileAppliedContext: context,
                        resolvedReferences: EmptyResolvedReferenceSet()
                    )
                    {
                        RequiredMemberPathsByTableScope = new Dictionary<string, IReadOnlySet<string>>
                        {
                            ["$"] = new HashSet<string>(),
                            [AddressesScope] = new HashSet<string>(requiredAddressMemberPaths),
                        },
                    }
                );
        }

        private static ProfileVisibilityKind RequestVisibility(JsonObject? requestObject) =>
            requestObject is null
                ? ProfileVisibilityKind.VisibleAbsent
                : ProfileVisibilityKind.VisiblePresent;
    }

    /// <summary>
    /// outer requires inner. A1 omits outer, which its hidden outer.note keeps; inner holds
    /// nothing hidden, so only outer's survival, through inner being required of it, keeps inner
    /// and its required code. A2 sends outer with inner and a new code. A3 omits outer, which
    /// holds nothing hidden.
    /// </summary>
    [TestFixture]
    public class Given_An_Omitted_Outer_Object_That_Requires_The_Inner_Object
        : Given_Addresses_With_An_Inner_Object_In_An_Outer_Object
    {
        [SetUp]
        public void Setup() =>
            Run(
                [
                    new OuterAddressInput("A1", 101L, ["R1", "Hidden", "C1", "L1", null], RequestOuter: null),
                    new OuterAddressInput(
                        "A2",
                        102L,
                        ["R2", "Hidden", "C2", "L2", null],
                        new JsonObject
                        {
                            ["room"] = "R2x",
                            ["inner"] = new JsonObject { ["code"] = "C9" },
                        }
                    ),
                    new OuterAddressInput("A3", 103L, ["R3", null, "C3", "L3", null], RequestOuter: null),
                ],
                "identityField0",
                "outer.inner",
                "outer.inner.code"
            );

        [Test]
        public void It_keeps_the_required_code_of_the_inner_object_the_outer_object_requires()
        {
            var a1 = MergedAddress("A1");
            a1[InnerCodeIndex].Should().Be("C1");
            a1[OuterNoteIndex].Should().Be("Hidden");
        }

        [Test]
        public void It_clears_the_optional_members_of_both_objects()
        {
            var a1 = MergedAddress("A1");
            a1[OuterRoomIndex].Should().BeNull();
            a1[InnerLabelIndex].Should().BeNull();
        }

        [Test]
        public void It_takes_a_supplied_inner_object_from_the_request()
        {
            var a2 = MergedAddress("A2");
            a2[OuterRoomIndex].Should().Be("R2x");
            a2[InnerCodeIndex].Should().Be("C9");
            a2[InnerLabelIndex].Should().BeNull();
            a2[OuterNoteIndex].Should().Be("Hidden");
        }

        [Test]
        public void It_removes_the_omitted_outer_object_that_holds_nothing_hidden()
        {
            var a3 = MergedAddress("A3");
            a3[OuterRoomIndex].Should().BeNull();
            a3[InnerCodeIndex].Should().BeNull();
            a3[InnerLabelIndex].Should().BeNull();
        }
    }

    /// <summary>
    /// inner is optional. A1 and A2 send outer without inner. A1's hidden outer.inner.note keeps
    /// inner and its required code; A2's inner holds nothing hidden.
    /// </summary>
    [TestFixture]
    public class Given_A_Supplied_Outer_Object_That_Omits_An_Optional_Inner_Object
        : Given_Addresses_With_An_Inner_Object_In_An_Outer_Object
    {
        [SetUp]
        public void Setup() =>
            Run(
                [
                    new OuterAddressInput(
                        "A1",
                        101L,
                        ["R1", null, "C1", "L1", "Hidden"],
                        new JsonObject { ["room"] = "R1x" }
                    ),
                    new OuterAddressInput(
                        "A2",
                        102L,
                        ["R2", null, "C2", "L2", null],
                        new JsonObject { ["room"] = "R2x" }
                    ),
                ],
                "identityField0",
                "outer.inner.code"
            );

        [Test]
        public void It_takes_the_outer_object_from_the_request()
        {
            MergedAddress("A1")[OuterRoomIndex].Should().Be("R1x");
            MergedAddress("A2")[OuterRoomIndex].Should().Be("R2x");
        }

        [Test]
        public void It_keeps_the_required_code_of_the_inner_object_its_hidden_note_keeps()
        {
            var a1 = MergedAddress("A1");
            a1[InnerCodeIndex].Should().Be("C1");
            a1[InnerLabelIndex].Should().BeNull();
            a1[InnerNoteIndex].Should().Be("Hidden");
        }

        [Test]
        public void It_removes_the_omitted_inner_object_that_holds_nothing_hidden()
        {
            var a2 = MergedAddress("A2");
            a2[InnerCodeIndex].Should().BeNull();
            a2[InnerLabelIndex].Should().BeNull();
        }
    }

    /// <summary>
    /// One stored address omits period, which requires beginDate. The address's code and
    /// period.code are unified.
    /// </summary>
    public abstract class Given_An_Address_That_Omits_A_Period_With_A_Key_Unified_Member
        : ProfileOmittedCollectionItemObjectRetentionTests
    {
        /// <param name="hiddenPeriodPaths">The period members the profile hides.</param>
        /// <param name="storedPeriodValues">
        /// Stored values for period.beginDate, period.room, period.note, canonical, code presence,
        /// period.code presence, code alias and period.code alias.
        /// </param>
        /// <param name="requiredAddressMemberPaths">The members the schema requires.</param>
        /// <param name="requestCode">The address code the request sends, or null to omit it.</param>
        private protected void Run(
            string[] hiddenPeriodPaths,
            object?[] storedPeriodValues,
            int? requestCode,
            params string[] requiredAddressMemberPaths
        ) =>
            Synthesize(
                unifyCodes: true,
                [
                    new AddressInput(
                        "A1",
                        101L,
                        storedPeriodValues,
                        hiddenPeriodPaths,
                        [],
                        [],
                        RequestCode: requestCode
                    ),
                ],
                requiredAddressMemberPaths
            );
    }

    /// <summary>
    /// The profile hides period.code, which is stored, so it alone keeps period.
    /// </summary>
    [TestFixture]
    public class Given_A_Stored_Hidden_Key_Unified_Member_Keeps_The_Period
        : Given_An_Address_That_Omits_A_Period_With_A_Key_Unified_Member
    {
        [SetUp]
        public void Setup() =>
            Run(["code"], ["2020-01-01", "R1", null, 7, null, true, null, 7], null, "period.beginDate");

        [Test]
        public void It_keeps_the_required_member_and_clears_the_optional_one()
        {
            var a1 = MergedAddress("A1");
            a1[BeginDateIndex].Should().Be("2020-01-01");
            a1[RoomIndex].Should().BeNull();
        }

        [Test]
        public void It_keeps_the_hidden_key_unified_member()
        {
            var a1 = MergedAddress("A1");
            a1[CanonicalIndex].Should().Be(7);
            a1[CodePresenceIndex].Should().BeNull();
            a1[PeriodCodePresenceIndex].Should().Be(true);
        }
    }

    /// <summary>
    /// The profile hides period.note, which is stored and keeps period. period requires
    /// period.code, which is visible and the only stored source of the canonical value, 7.
    /// </summary>
    public abstract class Given_A_Period_Kept_By_Hidden_Data_That_Requires_A_Key_Unified_Member
        : Given_An_Address_That_Omits_A_Period_With_A_Key_Unified_Member
    {
        /// <param name="requestCode">The address code the request sends, or null to omit it.</param>
        private protected void Run(int? requestCode) =>
            Run(
                ["note"],
                ["2020-01-01", "R1", "Hidden", 7, null, true, null, 7],
                requestCode,
                "period.beginDate",
                "period.code"
            );
    }

    [TestFixture]
    public class Given_A_Required_Key_Unified_Member_Of_A_Period_Kept_By_Hidden_Data
        : Given_A_Period_Kept_By_Hidden_Data_That_Requires_A_Key_Unified_Member
    {
        [SetUp]
        public void Setup() => Run(requestCode: null);

        [Test]
        public void It_keeps_the_canonical_value_and_presence_of_the_required_member()
        {
            var a1 = MergedAddress("A1");
            a1[CanonicalIndex].Should().Be(7);
            a1[CodePresenceIndex].Should().BeNull();
            a1[PeriodCodePresenceIndex].Should().Be(true);
        }

        [Test]
        public void It_keeps_the_required_and_hidden_members()
        {
            var a1 = MergedAddress("A1");
            a1[BeginDateIndex].Should().Be("2020-01-01");
            a1[NoteIndex].Should().Be("Hidden");
            a1[RoomIndex].Should().BeNull();
        }
    }

    [TestFixture]
    public class Given_The_Request_Sends_The_Stored_Code
        : Given_A_Period_Kept_By_Hidden_Data_That_Requires_A_Key_Unified_Member
    {
        [SetUp]
        public void Setup() => Run(requestCode: 7);

        [Test]
        public void It_stores_the_code_with_both_members_present()
        {
            var a1 = MergedAddress("A1");
            a1[CanonicalIndex].Should().Be(7);
            a1[CodePresenceIndex].Should().Be(true);
            a1[PeriodCodePresenceIndex].Should().Be(true);
            a1[BeginDateIndex].Should().Be("2020-01-01");
            a1[NoteIndex].Should().Be("Hidden");
            a1[RoomIndex].Should().BeNull();
        }
    }

    /// <summary>
    /// The collection walker runs inside the merge's deferred request validation, so the
    /// conflict comes back as the merge's validation failure.
    /// </summary>
    [TestFixture]
    public class Given_The_Request_Changes_The_Code
        : Given_A_Period_Kept_By_Hidden_Data_That_Requires_A_Key_Unified_Member
    {
        [SetUp]
        public void Setup() => Run(requestCode: 9);

        [Test]
        public void It_rejects_the_write_as_a_key_unification_conflict()
        {
            Outcome.MergeResult.Should().BeNull();
            var failure = Outcome.ValidationFailure!.ValidationFailures.Should().ContainSingle().Subject;
            failure.Path.Value.Should().Be("$.addresses[*].period.code");
            failure
                .Message.Should()
                .Contain("Key-unification conflict")
                .And.Contain("resolved to 9")
                .And.Contain("resolved to 7");
        }
    }

    /// <summary>
    /// The profile hides period.note, which is not stored, so nothing keeps period.
    /// </summary>
    [TestFixture]
    public class Given_A_Period_With_A_Key_Unified_Member_That_Holds_Nothing_Hidden
        : Given_An_Address_That_Omits_A_Period_With_A_Key_Unified_Member
    {
        [SetUp]
        public void Setup() =>
            Run(
                ["note"],
                ["2020-01-01", "R1", null, 7, null, true, null, 7],
                null,
                "period.beginDate",
                "period.code"
            );

        [Test]
        public void It_clears_the_period_in_full()
        {
            var a1 = MergedAddress("A1");
            a1[BeginDateIndex].Should().BeNull();
            a1[RoomIndex].Should().BeNull();
            a1[CanonicalIndex].Should().BeNull();
            a1[CodePresenceIndex].Should().BeNull();
            a1[PeriodCodePresenceIndex].Should().BeNull();
        }
    }

    /// <summary>
    /// The profile hides period.code, which is not stored. The canonical column holds the value
    /// of the visible address code, which the request sends again, so it does not show that
    /// period.code is stored, and nothing keeps period.
    /// </summary>
    [TestFixture]
    public class Given_A_Hidden_Key_Unified_Member_That_Is_Not_Stored_Beside_A_Shared_Canonical
        : Given_An_Address_That_Omits_A_Period_With_A_Key_Unified_Member
    {
        [SetUp]
        public void Setup() =>
            Run(["code"], ["2020-01-01", "R1", null, 7, true, null, 7, null], 7, "period.beginDate");

        [Test]
        public void It_clears_the_period_in_full()
        {
            var a1 = MergedAddress("A1");
            a1[BeginDateIndex].Should().BeNull();
            a1[RoomIndex].Should().BeNull();
            a1[PeriodCodePresenceIndex].Should().BeNull();
        }

        [Test]
        public void It_takes_the_canonical_value_from_the_request()
        {
            var a1 = MergedAddress("A1");
            a1[CanonicalIndex].Should().Be(7);
            a1[CodePresenceIndex].Should().Be(true);
        }
    }

    /// <summary>
    /// The address requires code, which the request changes. Hidden period.note keeps period.
    /// </summary>
    [TestFixture]
    public class Given_A_Required_Top_Level_Key_Unified_Member_The_Request_Changes
        : Given_An_Address_That_Omits_A_Period_With_A_Key_Unified_Member
    {
        [SetUp]
        public void Setup() =>
            Run(
                ["note"],
                ["2020-01-01", "R1", "Hidden", 7, true, null, 7, null],
                9,
                "code",
                "period.beginDate"
            );

        [Test]
        public void It_takes_the_canonical_value_from_the_request()
        {
            var a1 = MergedAddress("A1");
            a1[CanonicalIndex].Should().Be(9);
            a1[CodePresenceIndex].Should().Be(true);
            a1[PeriodCodePresenceIndex].Should().BeNull();
        }

        [Test]
        public void It_keeps_the_required_and_hidden_members_of_the_period()
        {
            var a1 = MergedAddress("A1");
            a1[BeginDateIndex].Should().Be("2020-01-01");
            a1[NoteIndex].Should().Be("Hidden");
            a1[RoomIndex].Should().BeNull();
        }
    }
}
