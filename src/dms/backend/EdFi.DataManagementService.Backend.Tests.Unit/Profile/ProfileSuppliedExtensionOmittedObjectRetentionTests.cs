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
/// A profiled update supplies a stored extension but omits the optional period object stored in
/// the extension's row. When data the profile hides keeps that period in the stored document,
/// period keeps the members its schema requires, including its required items collection and
/// key-unified members; when it holds nothing hidden, it is removed in full. The extension is
/// either the document's root extension or one aligned to each stored address, decided per
/// address. Period is governed either by the extension's scope or by a scope of its own. Plans
/// follow the write-plan compiler: a key-unified member has an alias column but no binding of
/// its own, and the items and notes tables hang from the extension row through period.
/// </summary>
public abstract class ProfileSuppliedExtensionOmittedObjectRetentionTests
{
    /// <summary>The table that owns the extension.</summary>
    public enum Owner
    {
        /// <summary>The document's root extension.</summary>
        Root,

        /// <summary>An extension aligned to each stored address.</summary>
        Address,
    }

    private protected const long DocumentId = 345L;

    // Extension member positions, counted after the extension's key bindings.
    private protected const int FavoriteColor = 0;
    private protected const int HiddenScalar = 1;
    private protected const int BadgeLabel = 2;
    private protected const int BeginDate = 3;
    private protected const int Room = 4;
    private protected const int Note = 5;
    private protected const int Canonical = 6;
    private protected const int CodePresence = 7;
    private protected const int PeriodCodePresence = 8;

    /// <summary>
    /// The members the schema requires of the extension: favoriteColor and, of the optional badge
    /// and period objects, badge.label and period's beginDate, code and items.
    /// </summary>
    private protected static readonly string[] RequiredExtensionMembers =
    [
        "favoriteColor",
        "badge.label",
        "period.beginDate",
        "period.code",
        "period.items",
    ];

    private const string AddressesScope = "$.addresses[*]";
    private const int IdentityIndex = 3;
    private const int ChildParentIndex = 1;
    private static readonly DbSchemaName _schema = new("edfi");
    private static readonly DbSchemaName _extensionSchema = new("sample");

    private protected ProfileMergeOutcome Outcome { get; private set; }
    private protected RelationalWriteMergeResult Result => UnwrapMergeResult(Outcome);
    private protected TableWritePlan Extension { get; private set; } = null!;
    private protected TableWritePlan Items { get; private set; } = null!;
    private protected TableWritePlan Notes { get; private set; } = null!;
    private Owner _owner;
    private int _extensionKeyCount;

    /// <summary>
    /// One stored extension row and the extension the request sends for it.
    /// </summary>
    /// <param name="AddressIdentity">The address the extension is aligned to; unused for the root extension.</param>
    /// <param name="AddressItemId">The stored address row's collection item id; unused for the root extension.</param>
    /// <param name="StoredMemberValues">
    /// Stored values for favoriteColor, hiddenScalar, badge.label, period.beginDate, period.room,
    /// period.note, the canonical code, code presence, period.code presence, and the code and
    /// period.code alias columns.
    /// </param>
    /// <param name="HiddenPaths">The extension members the profile hides, relative to the extension.</param>
    /// <param name="StoredItems">Identities of the stored items under period, which the profile shows.</param>
    /// <param name="StoredNotes">Identities of the stored notes under period, which the profile hides.</param>
    /// <param name="RequestExtension">The extension the request sends.</param>
    private protected sealed record ExtensionInput(
        string AddressIdentity,
        long AddressItemId,
        object?[] StoredMemberValues,
        string[] HiddenPaths,
        string[] StoredItems,
        string[] StoredNotes,
        JsonObject RequestExtension
    );

    /// <summary>
    /// A stored extension whose period holds beginDate, room and the code 7, with the items I1
    /// and I2. The profile hides hiddenScalar and period.note. The request sends only
    /// favoriteColor.
    /// </summary>
    private protected static ExtensionInput OmittingThePeriod(
        string addressIdentity,
        long addressItemId,
        string? storedHiddenScalar,
        string? storedNote,
        string[] storedNotes
    ) =>
        new(
            addressIdentity,
            addressItemId,
            ["Blue", storedHiddenScalar, null, "2020-01-01", "R1", storedNote, 7, null, true, null, 7],
            ["hiddenScalar", "period.note"],
            ["I1", "I2"],
            storedNotes,
            new JsonObject { ["favoriteColor"] = "Green" }
        );

    private protected void Synthesize(
        Owner owner,
        bool periodHasOwnScope,
        IReadOnlyList<ExtensionInput> extensions,
        IReadOnlyCollection<string> requiredExtensionMemberPaths
    )
    {
        _owner = owner;
        var extensionScope = owner is Owner.Root ? "$._ext.sample" : AddressesScope + "._ext.sample";
        var periodScope = extensionScope + ".period";
        var itemsScope = periodScope + ".items[*]";

        var root = RootPlan();
        var addresses = AddressesPlan();
        (Extension, _extensionKeyCount) = ExtensionPlan(owner, extensionScope);
        Items = ChildPlan(owner, "ExtensionPeriodItem", itemsScope);
        Notes = ChildPlan(owner, "ExtensionPeriodNote", periodScope + ".notes[*]");
        TableWritePlan[] tablePlans =
            owner is Owner.Root
                ? [root, Extension, Items, Notes]
                : [root, addresses, Extension, Items, Notes];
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

        var body = new JsonObject { ["name"] = "Ada" };
        var requestAddresses = new JsonArray();
        var addressCandidates = new List<CollectionWriteCandidate>();
        RootExtensionWriteRowBuffer? rootExtensionRow = null;
        var visibleRequestItems = new List<VisibleRequestCollectionItem>();
        var requestScopeStates = new List<RequestScopeState> { RequestVisiblePresentScope("$") };
        var storedScopeStates = new List<StoredScopeState> { StoredVisiblePresentScope("$") };
        var visibleStoredRows = new List<VisibleStoredCollectionRow>();
        var storedAddressRows = new List<object?[]>();
        var storedExtensionRows = new List<object?[]>();
        var storedItemRows = new List<object?[]>();
        var storedNoteRows = new List<object?[]>();
        var nextChildItemId = 901L;

        for (var addressOrdinal = 0; addressOrdinal < extensions.Count; addressOrdinal++)
        {
            var extension = extensions[addressOrdinal];
            var parentId = ParentId(extension);
            ImmutableArray<AncestorCollectionInstance> ancestors =
                owner is Owner.Root
                    ? []
                    :
                    [
                        new AncestorCollectionInstance(
                            AddressesScope,
                            SemanticIdentity(extension.AddressIdentity)
                        ),
                    ];
            var extensionAddress = new ScopeInstanceAddress(extensionScope, ancestors);
            var periodAddress = new ScopeInstanceAddress(periodScope, ancestors);
            var extensionRequestPath =
                owner is Owner.Root ? "$._ext.sample" : $"$.addresses[{addressOrdinal}]._ext.sample";
            var requestExtension = extension.RequestExtension.DeepClone().AsObject();
            var requestPeriod = requestExtension["period"]?.AsObject();

            var itemCandidates = new List<CollectionWriteCandidate>();
            var requestItems = requestPeriod?["items"]?.AsArray() ?? new JsonArray();
            for (var itemOrdinal = 0; itemOrdinal < requestItems.Count; itemOrdinal++)
            {
                var itemIdentity = requestItems[itemOrdinal]!["identityField0"]!.GetValue<string>();
                itemCandidates.Add(
                    Candidate(
                        Items,
                        owner is Owner.Root ? [itemOrdinal] : [addressOrdinal, itemOrdinal],
                        itemIdentity,
                        owner is Owner.Root ? [] : [null]
                    )
                );
                visibleRequestItems.Add(
                    new VisibleRequestCollectionItem(
                        new CollectionRowAddress(itemsScope, periodAddress, SemanticIdentity(itemIdentity)),
                        Creatable: true,
                        RequestJsonPath: $"{extensionRequestPath}.period.items[{itemOrdinal}]"
                    )
                );
            }

            object?[] requestKeyValues = owner is Owner.Root ? [DocumentId] : [null, DocumentId];
            object?[] requestMemberValues =
            [
                requestExtension["favoriteColor"]?.GetValue<string>(),
                null,
                requestExtension["badge"]?["label"]?.GetValue<string>(),
                requestPeriod?["beginDate"]?.GetValue<string>(),
                requestPeriod?["room"]?.GetValue<string>(),
                null,
                null,
                null,
                null,
            ];
            FlattenedWriteValue[] extensionValues =
            [
                .. requestKeyValues
                    .Concat(requestMemberValues)
                    .Select(value => new FlattenedWriteValue.Literal(value)),
            ];

            if (owner is Owner.Root)
            {
                body["_ext"] = new JsonObject { ["sample"] = requestExtension };
                rootExtensionRow = new RootExtensionWriteRowBuffer(
                    Extension,
                    extensionValues,
                    itemCandidates,
                    hasSubmittedScopeData: true
                );
            }
            else
            {
                requestAddresses.Add(
                    new JsonObject
                    {
                        ["identityField0"] = extension.AddressIdentity,
                        ["_ext"] = new JsonObject { ["sample"] = requestExtension },
                    }
                );
                addressCandidates.Add(
                    Candidate(
                        addresses,
                        [addressOrdinal],
                        extension.AddressIdentity,
                        [],
                        attachedAlignedScopeData:
                        [
                            new CandidateAttachedAlignedScopeData(
                                Extension,
                                extensionValues,
                                itemCandidates,
                                hasSubmittedScopeData: true
                            ),
                        ]
                    )
                );
                var addressRowAddress = new CollectionRowAddress(
                    AddressesScope,
                    new ScopeInstanceAddress("$", []),
                    SemanticIdentity(extension.AddressIdentity)
                );
                visibleRequestItems.Add(
                    new VisibleRequestCollectionItem(
                        addressRowAddress,
                        Creatable: true,
                        RequestJsonPath: $"$.addresses[{addressOrdinal}]"
                    )
                );
                visibleStoredRows.Add(new VisibleStoredCollectionRow(addressRowAddress, []));
                storedAddressRows.Add([
                    extension.AddressItemId,
                    DocumentId,
                    addressOrdinal,
                    extension.AddressIdentity,
                ]);
            }

            const string PeriodPrefix = "period.";
            requestScopeStates.Add(
                new RequestScopeState(extensionAddress, ProfileVisibilityKind.VisiblePresent, Creatable: true)
            );
            storedScopeStates.Add(
                new StoredScopeState(
                    extensionAddress,
                    ProfileVisibilityKind.VisiblePresent,
                    [
                        .. extension.HiddenPaths.Where(path =>
                            !periodHasOwnScope || !path.StartsWith(PeriodPrefix, StringComparison.Ordinal)
                        ),
                    ]
                )
            );
            if (periodHasOwnScope)
            {
                requestScopeStates.Add(
                    new RequestScopeState(
                        periodAddress,
                        requestPeriod is null
                            ? ProfileVisibilityKind.VisibleAbsent
                            : ProfileVisibilityKind.VisiblePresent,
                        Creatable: true
                    )
                );
                storedScopeStates.Add(
                    new StoredScopeState(
                        periodAddress,
                        ProfileVisibilityKind.VisiblePresent,
                        [
                            .. extension
                                .HiddenPaths.Where(path =>
                                    path.StartsWith(PeriodPrefix, StringComparison.Ordinal)
                                )
                                .Select(path => path[PeriodPrefix.Length..]),
                        ]
                    )
                );
            }

            storedExtensionRows.Add([
                .. owner is Owner.Root ? new object?[] { DocumentId } : [extension.AddressItemId, DocumentId],
                .. extension.StoredMemberValues,
            ]);
            for (var itemOrdinal = 0; itemOrdinal < extension.StoredItems.Length; itemOrdinal++)
            {
                storedItemRows.Add(
                    StoredChildRow(
                        nextChildItemId++,
                        parentId,
                        itemOrdinal,
                        extension.StoredItems[itemOrdinal]
                    )
                );
                visibleStoredRows.Add(
                    new VisibleStoredCollectionRow(
                        new CollectionRowAddress(
                            itemsScope,
                            periodAddress,
                            SemanticIdentity(extension.StoredItems[itemOrdinal])
                        ),
                        []
                    )
                );
            }
            for (var noteOrdinal = 0; noteOrdinal < extension.StoredNotes.Length; noteOrdinal++)
            {
                storedNoteRows.Add(
                    StoredChildRow(
                        nextChildItemId++,
                        parentId,
                        noteOrdinal,
                        extension.StoredNotes[noteOrdinal]
                    )
                );
            }
        }

        if (owner is Owner.Address)
        {
            body["addresses"] = requestAddresses;
        }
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
        List<HydratedTableRows> hydratedTables =
        [
            new HydratedTableRows(
                root.TableModel,
                [
                    [DocumentId, "Ada"],
                ]
            ),
        ];
        if (owner is Owner.Address)
        {
            hydratedTables.Add(new HydratedTableRows(addresses.TableModel, storedAddressRows));
        }
        hydratedTables.AddRange([
            new HydratedTableRows(Extension.TableModel, storedExtensionRows),
            new HydratedTableRows(Items.TableModel, storedItemRows),
            new HydratedTableRows(Notes.TableModel, storedNoteRows),
        ]);
        var currentState = new RelationalWriteCurrentState(
            new DocumentMetadataRow(
                DocumentId: DocumentId,
                DocumentUuid: Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb"),
                ContentVersion: 1L,
                ContentLastModifiedAt: new DateTimeOffset(2026, 4, 17, 12, 0, 0, TimeSpan.Zero),
                ResourceKeyId: 1
            ),
            hydratedTables,
            []
        );

        FlattenedWriteValue[] rootValues =
        [
            new FlattenedWriteValue.Literal(DocumentId),
            new FlattenedWriteValue.Literal("Ada"),
        ];
        var rootRow =
            owner is Owner.Root
                ? new RootWriteRowBuffer(root, rootValues, rootExtensionRows: [rootExtensionRow!])
                : new RootWriteRowBuffer(root, rootValues, collectionCandidates: addressCandidates);

        Outcome = BuildProfileSynthesizer()
            .Synthesize(
                new RelationalWriteProfileMergeRequest(
                    writePlan: plan,
                    flattenedWriteSet: new FlattenedWriteSet(rootRow),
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
                        [AddressesScope] = new HashSet<string>(),
                        [extensionScope] = new HashSet<string>(requiredExtensionMemberPaths),
                    },
                }
            );
    }

    private protected static object?[] RowValues(RelationalWriteMergedTableRow row) =>
        [.. row.Values.Select(value => ((FlattenedWriteValue.Literal)value).Value)];

    /// <summary>
    /// Returns the merged extension member values of <paramref name="extension"/>, after its key.
    /// </summary>
    private protected object?[] MergedMembers(ExtensionInput extension)
    {
        var state = Result.TablesInDependencyOrder.Single(table =>
            table.TableWritePlan.TableModel.Table.Equals(Extension.TableModel.Table)
        );
        var keyValue = _owner is Owner.Root ? DocumentId : extension.AddressItemId;
        return
        [
            .. state
                .MergedRows.Select(RowValues)
                .Single(values => Equals(values[0], keyValue))
                .Skip(_extensionKeyCount),
        ];
    }

    private protected object?[][] MergedChildRows(TableWritePlan childPlan, ExtensionInput extension) =>
        ChildRows(childPlan, extension, state => state.MergedRows);

    private protected object?[][] CurrentChildRows(TableWritePlan childPlan, ExtensionInput extension) =>
        ChildRows(childPlan, extension, state => state.CurrentRows);

    private protected void AssertChildRowsAreKeptAsStored(
        TableWritePlan childPlan,
        ExtensionInput extension,
        int storedRowCount
    )
    {
        var current = CurrentChildRows(childPlan, extension);
        current.Should().HaveCount(storedRowCount);
        MergedChildRows(childPlan, extension).Should().BeEquivalentTo(current);
    }

    private protected void AssertChildRowsAreDeleted(
        TableWritePlan childPlan,
        ExtensionInput extension,
        int storedRowCount
    )
    {
        CurrentChildRows(childPlan, extension).Should().HaveCount(storedRowCount);
        MergedChildRows(childPlan, extension).Should().BeEmpty();
    }

    /// <summary>
    /// Returns the rows of <paramref name="childPlan"/> under the extension row, none when the
    /// merge leaves the table untouched.
    /// </summary>
    private object?[][] ChildRows(
        TableWritePlan childPlan,
        ExtensionInput extension,
        Func<RelationalWriteMergedTableState, IEnumerable<RelationalWriteMergedTableRow>> rows
    )
    {
        var state = Result.TablesInDependencyOrder.SingleOrDefault(table =>
            table.TableWritePlan.TableModel.Table.Equals(childPlan.TableModel.Table)
        );
        var parentId = ParentId(extension);
        return state is null
            ? []
            : [.. rows(state).Select(RowValues).Where(values => Equals(values[ChildParentIndex], parentId))];
    }

    /// <summary>
    /// The physical identity of the extension row, which its child rows carry as their parent.
    /// </summary>
    private long ParentId(ExtensionInput extension) =>
        _owner is Owner.Root ? DocumentId : extension.AddressItemId;

    private object?[] StoredChildRow(long childItemId, long parentId, int ordinal, string identity) =>
        _owner is Owner.Root
            ? [childItemId, parentId, ordinal, identity]
            : [childItemId, parentId, ordinal, identity, DocumentId];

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
        IEnumerable<CandidateAttachedAlignedScopeData>? attachedAlignedScopeData = null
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
            attachedAlignedScopeData: attachedAlignedScopeData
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

    private static WriteColumnBinding ScalarBinding(DbColumnModel column) =>
        new(
            column,
            new WriteValueSource.Scalar(column.SourceJsonPath!.Value, StringType()),
            column.ColumnName.Value
        );

    private static WriteColumnBinding Binding(DbColumnModel column, WriteValueSource source) =>
        new(column, source, column.ColumnName.Value);

    private static TableWritePlan RootPlan()
    {
        var documentId = Column("DocumentId", ColumnKind.ParentKeyPart, null);
        var name = Column("Name", ColumnKind.Scalar, StringType(), "$.name");
        WriteColumnBinding[] bindings =
        [
            Binding(documentId, new WriteValueSource.DocumentId()),
            ScalarBinding(name),
        ];
        var table = new DbTableModel(
            Table: new DbTableName(_schema, "Thing"),
            JsonScope: Path("$"),
            Key: new TableKey("PK_Thing", [new DbKeyColumn(documentId.ColumnName, ColumnKind.ParentKeyPart)]),
            Columns: [documentId, name],
            Constraints: []
        )
        {
            IdentityMetadata = new DbTableIdentityMetadata(
                TableKind: DbTableKind.Root,
                PhysicalRowIdentityColumns: [documentId.ColumnName],
                RootScopeLocatorColumns: [documentId.ColumnName],
                ImmediateParentScopeLocatorColumns: [],
                SemanticIdentityBindings: []
            ),
        };
        return new TableWritePlan(
            TableModel: table,
            InsertSql: "INSERT",
            UpdateSql: null,
            DeleteByParentSql: null,
            BulkInsertBatching: new BulkInsertBatchingInfo(1000, bindings.Length, 65535),
            ColumnBindings: bindings,
            KeyUnificationPlans: []
        );
    }

    /// <summary>
    /// The addresses collection, keyed by identityField0. It holds no members of its own.
    /// </summary>
    private static TableWritePlan AddressesPlan()
    {
        var itemId = Column("CollectionItemId", ColumnKind.CollectionKey, null);
        var documentId = Column("Thing_DocumentId", ColumnKind.ParentKeyPart, null);
        var ordinal = Column("Ordinal", ColumnKind.Ordinal, null);
        var identity = Column("IdentityField0", ColumnKind.Scalar, StringType(), "$.identityField0");
        WriteColumnBinding[] bindings =
        [
            Binding(itemId, new WriteValueSource.Precomputed()),
            Binding(documentId, new WriteValueSource.DocumentId()),
            Binding(ordinal, new WriteValueSource.Ordinal()),
            ScalarBinding(identity),
        ];
        var table = new DbTableModel(
            Table: new DbTableName(_schema, "ThingAddress"),
            JsonScope: Path(AddressesScope),
            Key: new TableKey(
                "PK_ThingAddress",
                [new DbKeyColumn(itemId.ColumnName, ColumnKind.CollectionKey)]
            ),
            Columns: [itemId, documentId, ordinal, identity],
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
        return CollectionTablePlan(table, bindings, itemId.ColumnName);
    }

    /// <summary>
    /// The extension table: its key, then favoriteColor, hiddenScalar, badge.label and period's
    /// beginDate, room and note, then the code and period.code key-unified members, which share
    /// one canonical column, each with a synthetic presence column.
    /// </summary>
    private static (TableWritePlan Plan, int KeyCount) ExtensionPlan(Owner owner, string extensionScope)
    {
        List<DbColumnModel> columns;
        List<WriteColumnBinding> bindings;
        DbTableIdentityMetadata identityMetadata;
        if (owner is Owner.Root)
        {
            var documentId = Column("DocumentId", ColumnKind.ParentKeyPart, null);
            columns = [documentId];
            bindings = [Binding(documentId, new WriteValueSource.DocumentId())];
            identityMetadata = new DbTableIdentityMetadata(
                TableKind: DbTableKind.RootExtension,
                PhysicalRowIdentityColumns: [documentId.ColumnName],
                RootScopeLocatorColumns: [documentId.ColumnName],
                ImmediateParentScopeLocatorColumns: [documentId.ColumnName],
                SemanticIdentityBindings: []
            );
        }
        else
        {
            var baseItemId = Column("BaseCollectionItemId", ColumnKind.ParentKeyPart, null);
            var documentId = Column("Thing_DocumentId", ColumnKind.ParentKeyPart, null);
            columns = [baseItemId, documentId];
            bindings =
            [
                Binding(baseItemId, new WriteValueSource.ParentKeyPart(0)),
                Binding(documentId, new WriteValueSource.DocumentId()),
            ];
            identityMetadata = new DbTableIdentityMetadata(
                TableKind: DbTableKind.CollectionExtensionScope,
                PhysicalRowIdentityColumns: [baseItemId.ColumnName],
                RootScopeLocatorColumns: [documentId.ColumnName],
                ImmediateParentScopeLocatorColumns: [baseItemId.ColumnName],
                SemanticIdentityBindings: []
            );
        }
        var keyColumn = columns[0];
        var keyCount = columns.Count;

        DbColumnModel[] scalars =
        [
            Column("FavoriteColor", ColumnKind.Scalar, StringType(), "$.favoriteColor"),
            Column("HiddenScalar", ColumnKind.Scalar, StringType(), "$.hiddenScalar"),
            Column("BadgeLabel", ColumnKind.Scalar, StringType(), "$.badge.label"),
            Column("PeriodBeginDate", ColumnKind.Scalar, StringType(), "$.period.beginDate"),
            Column("PeriodRoom", ColumnKind.Scalar, StringType(), "$.period.room"),
            Column("PeriodNote", ColumnKind.Scalar, StringType(), "$.period.note"),
        ];
        columns.AddRange(scalars);
        bindings.AddRange(scalars.Select(ScalarBinding));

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
        KeyUnificationWritePlan keyUnificationPlan = new(
            canonical.ColumnName,
            keyCount + Canonical,
            [
                new KeyUnificationMemberWritePlan.ScalarMember(
                    code.ColumnName,
                    Path("$.code"),
                    intType,
                    codePresent.ColumnName,
                    keyCount + CodePresence,
                    PresenceIsSynthetic: true
                ),
                new KeyUnificationMemberWritePlan.ScalarMember(
                    periodCode.ColumnName,
                    Path("$.period.code"),
                    intType,
                    periodCodePresent.ColumnName,
                    keyCount + PeriodCodePresence,
                    PresenceIsSynthetic: true
                ),
            ]
        );

        var tableName = owner is Owner.Root ? "ThingExtension" : "ThingAddressExtension";
        var table = new DbTableModel(
            Table: new DbTableName(_extensionSchema, tableName),
            JsonScope: Path(extensionScope),
            Key: new TableKey(
                "PK_" + tableName,
                [new DbKeyColumn(keyColumn.ColumnName, ColumnKind.ParentKeyPart)]
            ),
            Columns: columns,
            Constraints: []
        )
        {
            IdentityMetadata = identityMetadata,
        };
        return (
            new TableWritePlan(
                TableModel: table,
                InsertSql: "INSERT",
                UpdateSql: "UPDATE",
                DeleteByParentSql: "DELETE",
                BulkInsertBatching: new BulkInsertBatchingInfo(1000, bindings.Count, 65535),
                ColumnBindings: bindings,
                KeyUnificationPlans: [keyUnificationPlan]
            ),
            keyCount
        );
    }

    /// <summary>
    /// A collection under the extension's period, keyed by identityField0. Its parent is the
    /// extension row: the document for the root extension, otherwise the address the extension
    /// is aligned to, beside a root-scope locator.
    /// </summary>
    private static TableWritePlan ChildPlan(Owner owner, string tableName, string jsonScope)
    {
        var itemId = Column("CollectionItemId", ColumnKind.CollectionKey, null);
        var ordinal = Column("Ordinal", ColumnKind.Ordinal, null);
        var identity = Column("IdentityField0", ColumnKind.Scalar, StringType(), "$.identityField0");
        var documentId = Column("Thing_DocumentId", ColumnKind.ParentKeyPart, null);
        DbColumnModel[] columns;
        WriteColumnBinding[] bindings;
        DbColumnName parentColumn;
        if (owner is Owner.Root)
        {
            parentColumn = documentId.ColumnName;
            columns = [itemId, documentId, ordinal, identity];
            bindings =
            [
                Binding(itemId, new WriteValueSource.Precomputed()),
                Binding(documentId, new WriteValueSource.DocumentId()),
                Binding(ordinal, new WriteValueSource.Ordinal()),
                ScalarBinding(identity),
            ];
        }
        else
        {
            var baseItemId = Column("BaseCollectionItemId", ColumnKind.ParentKeyPart, null);
            parentColumn = baseItemId.ColumnName;
            columns = [itemId, baseItemId, ordinal, identity, documentId];
            bindings =
            [
                Binding(itemId, new WriteValueSource.Precomputed()),
                Binding(baseItemId, new WriteValueSource.ParentKeyPart(0)),
                Binding(ordinal, new WriteValueSource.Ordinal()),
                ScalarBinding(identity),
                Binding(documentId, new WriteValueSource.DocumentId()),
            ];
        }

        var table = new DbTableModel(
            Table: new DbTableName(_extensionSchema, tableName),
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
                TableKind: DbTableKind.ExtensionCollection,
                PhysicalRowIdentityColumns: [itemId.ColumnName],
                RootScopeLocatorColumns: [documentId.ColumnName],
                ImmediateParentScopeLocatorColumns: [parentColumn],
                SemanticIdentityBindings:
                [
                    new CollectionSemanticIdentityBinding(
                        identity.SourceJsonPath!.Value,
                        identity.ColumnName
                    ),
                ]
            ),
        };
        return CollectionTablePlan(table, bindings, itemId.ColumnName);
    }

    private static TableWritePlan CollectionTablePlan(
        DbTableModel table,
        WriteColumnBinding[] bindings,
        DbColumnName itemIdColumn
    ) =>
        new(
            TableModel: table,
            InsertSql: "INSERT",
            UpdateSql: null,
            DeleteByParentSql: null,
            BulkInsertBatching: new BulkInsertBatchingInfo(1000, bindings.Length, 65535),
            ColumnBindings: bindings,
            KeyUnificationPlans: [],
            CollectionMergePlan: new CollectionMergePlan(
                SemanticIdentityBindings:
                [
                    new CollectionMergeSemanticIdentityBinding(Path("$.identityField0"), IdentityIndex),
                ],
                StableRowIdentityBindingIndex: 0,
                UpdateByStableRowIdentitySql: "UPDATE",
                DeleteByStableRowIdentitySql: "DELETE",
                OrdinalBindingIndex: 2,
                CompareBindingIndexesInOrder: [IdentityIndex, 2]
            ),
            CollectionKeyPreallocationPlan: new CollectionKeyPreallocationPlan(itemIdColumn, 0)
        );

    /// <summary>
    /// The request sends the extension's favoriteColor but omits period, which data the profile
    /// hides keeps in the stored document: a stored period.note, or a stored note row under
    /// period. badge holds nothing.
    /// </summary>
    [TestFixture(Owner.Root, false, "hidden member")]
    [TestFixture(Owner.Root, false, "hidden collection row")]
    [TestFixture(Owner.Root, true, "hidden member")]
    [TestFixture(Owner.Root, true, "hidden collection row")]
    [TestFixture(Owner.Address, false, "hidden member")]
    [TestFixture(Owner.Address, false, "hidden collection row")]
    [TestFixture(Owner.Address, true, "hidden member")]
    [TestFixture(Owner.Address, true, "hidden collection row")]
    public class Given_A_Supplied_Extension_That_Omits_A_Period_Kept_By_Hidden_Data(
        Owner owner,
        bool periodHasOwnScope,
        string hiddenData
    ) : ProfileSuppliedExtensionOmittedObjectRetentionTests
    {
        private readonly ExtensionInput _extension = OmittingThePeriod(
            "A1",
            101L,
            storedHiddenScalar: null,
            storedNote: hiddenData == "hidden member" ? "Note" : null,
            storedNotes: hiddenData == "hidden collection row" ? ["N1"] : []
        );

        [SetUp]
        public void Setup() => Synthesize(owner, periodHasOwnScope, [_extension], RequiredExtensionMembers);

        [Test]
        public void It_takes_the_required_favorite_color_from_the_request() =>
            MergedMembers(_extension)[FavoriteColor].Should().Be("Green");

        [Test]
        public void It_keeps_the_stored_values_the_period_requires()
        {
            var members = MergedMembers(_extension);
            members[BeginDate].Should().Be("2020-01-01");
            members[Canonical].Should().Be(7);
            members[PeriodCodePresence].Should().Be(true);
        }

        [Test]
        public void It_clears_the_optional_members()
        {
            var members = MergedMembers(_extension);
            members[Room].Should().BeNull();
            members[BadgeLabel].Should().BeNull();
            members[CodePresence].Should().BeNull();
        }

        [Test]
        public void It_keeps_the_hidden_data()
        {
            MergedMembers(_extension)[Note].Should().Be(hiddenData == "hidden member" ? "Note" : null);
            AssertChildRowsAreKeptAsStored(Notes, _extension, _extension.StoredNotes.Length);
        }

        [Test]
        public void It_keeps_the_required_items_as_stored() =>
            AssertChildRowsAreKeptAsStored(Items, _extension, storedRowCount: 2);
    }

    /// <summary>
    /// The request sends the extension's favoriteColor but omits period, which holds nothing the
    /// profile hides. The extension row holds a stored hiddenScalar outside period.
    /// </summary>
    [TestFixture(Owner.Root, false)]
    [TestFixture(Owner.Root, true)]
    [TestFixture(Owner.Address, false)]
    [TestFixture(Owner.Address, true)]
    public class Given_A_Supplied_Extension_That_Omits_A_Period_Holding_Nothing_Hidden(
        Owner owner,
        bool periodHasOwnScope
    ) : ProfileSuppliedExtensionOmittedObjectRetentionTests
    {
        private readonly ExtensionInput _extension = OmittingThePeriod(
            "A1",
            101L,
            storedHiddenScalar: "Hidden",
            storedNote: null,
            storedNotes: []
        );

        [SetUp]
        public void Setup() => Synthesize(owner, periodHasOwnScope, [_extension], RequiredExtensionMembers);

        [Test]
        public void It_removes_the_period_in_full()
        {
            var members = MergedMembers(_extension);
            members[BeginDate].Should().BeNull();
            members[Room].Should().BeNull();
            members[Canonical].Should().BeNull();
            members[PeriodCodePresence].Should().BeNull();
            AssertChildRowsAreDeleted(Items, _extension, storedRowCount: 2);
        }

        [Test]
        public void It_keeps_the_hidden_member_and_takes_the_favorite_color_from_the_request()
        {
            var members = MergedMembers(_extension);
            members[HiddenScalar].Should().Be("Hidden");
            members[FavoriteColor].Should().Be("Green");
        }
    }

    /// <summary>
    /// Two addresses each have a stored aligned extension whose period the request omits. Only
    /// A1's period holds a hidden note row.
    /// </summary>
    [TestFixture(false)]
    [TestFixture(true)]
    public class Given_Two_Aligned_Extensions_That_Omit_A_Period_Where_Only_One_Holds_A_Hidden_Note(
        bool periodHasOwnScope
    ) : ProfileSuppliedExtensionOmittedObjectRetentionTests
    {
        private readonly ExtensionInput _a1 = OmittingThePeriod("A1", 101L, null, null, ["N1"]);
        private readonly ExtensionInput _a2 = OmittingThePeriod("A2", 102L, null, null, []);

        [SetUp]
        public void Setup() =>
            Synthesize(Owner.Address, periodHasOwnScope, [_a1, _a2], RequiredExtensionMembers);

        [Test]
        public void It_keeps_the_period_that_holds_the_hidden_note()
        {
            MergedMembers(_a1)[BeginDate].Should().Be("2020-01-01");
            AssertChildRowsAreKeptAsStored(Items, _a1, storedRowCount: 2);
            AssertChildRowsAreKeptAsStored(Notes, _a1, storedRowCount: 1);
        }

        [Test]
        public void It_removes_the_other_period_in_full()
        {
            var members = MergedMembers(_a2);
            members[BeginDate].Should().BeNull();
            members[Canonical].Should().BeNull();
            members[PeriodCodePresence].Should().BeNull();
            AssertChildRowsAreDeleted(Items, _a2, storedRowCount: 2);
        }
    }

    /// <summary>
    /// The request sends the extension with a period that changes beginDate and keeps only the
    /// item I1, and omits badge. period holds a stored note the profile hides.
    /// </summary>
    [TestFixture(Owner.Root, false)]
    [TestFixture(Owner.Root, true)]
    [TestFixture(Owner.Address, false)]
    [TestFixture(Owner.Address, true)]
    public class Given_A_Supplied_Extension_That_Supplies_The_Period(Owner owner, bool periodHasOwnScope)
        : ProfileSuppliedExtensionOmittedObjectRetentionTests
    {
        private readonly ExtensionInput _extension = OmittingThePeriod(
            "A1",
            101L,
            storedHiddenScalar: null,
            storedNote: "Note",
            storedNotes: []
        ) with
        {
            RequestExtension = new JsonObject
            {
                ["favoriteColor"] = "Green",
                ["period"] = new JsonObject
                {
                    ["beginDate"] = "2021-03-03",
                    ["items"] = new JsonArray(new JsonObject { ["identityField0"] = "I1" }),
                },
            },
        };

        [SetUp]
        public void Setup() => Synthesize(owner, periodHasOwnScope, [_extension], RequiredExtensionMembers);

        [Test]
        public void It_takes_the_period_from_the_request()
        {
            var members = MergedMembers(_extension);
            members[BeginDate].Should().Be("2021-03-03");
            members[Room].Should().BeNull();
            members[Canonical].Should().BeNull();
            members[PeriodCodePresence].Should().BeNull();
        }

        [Test]
        public void It_keeps_the_hidden_note() => MergedMembers(_extension)[Note].Should().Be("Note");

        [Test]
        public void It_merges_the_items_the_request_sends() =>
            MergedChildRows(Items, _extension).Select(row => row[IdentityIndex]).Should().Equal("I1");
    }

    /// <summary>
    /// The profile hides period.code, which is optional here, so a stored period can lack it.
    /// code, which shares its canonical column, is stored as 7, and period holds nothing else the
    /// profile hides. The request sends the code 7 and omits period. Each alias has a synthetic
    /// presence column, so period.code's stored alias and its presence are set or absent together.
    /// </summary>
    public abstract class Given_A_Supplied_Extension_That_Omits_A_Period_With_A_Hidden_Code
        : ProfileSuppliedExtensionOmittedObjectRetentionTests
    {
        private static readonly string[] _requiredMembersWithOptionalPeriodCode =
        [
            .. RequiredExtensionMembers.Where(path => path != "period.code"),
        ];

        private protected static ExtensionInput HiddenCodeExtension(bool hiddenCodeIsStored) =>
            new(
                "A1",
                101L,
                [
                    "Blue",
                    null,
                    null,
                    "2020-01-01",
                    "R1",
                    null,
                    7,
                    true,
                    hiddenCodeIsStored ? true : null,
                    7,
                    hiddenCodeIsStored ? 7 : null,
                ],
                ["hiddenScalar", "period.note", "period.code"],
                ["I1", "I2"],
                [],
                new JsonObject { ["favoriteColor"] = "Green", ["code"] = 7 }
            );

        private protected void Run(Owner owner, ExtensionInput extension) =>
            Synthesize(owner, periodHasOwnScope: false, [extension], _requiredMembersWithOptionalPeriodCode);
    }

    /// <summary>
    /// The stored hidden period.code keeps period.
    /// </summary>
    [TestFixture(Owner.Root)]
    [TestFixture(Owner.Address)]
    public class Given_A_Supplied_Extension_That_Omits_A_Period_Whose_Hidden_Code_Is_Stored(Owner owner)
        : Given_A_Supplied_Extension_That_Omits_A_Period_With_A_Hidden_Code
    {
        private readonly ExtensionInput _extension = HiddenCodeExtension(hiddenCodeIsStored: true);

        [SetUp]
        public void Setup() => Run(owner, _extension);

        [Test]
        public void It_keeps_the_stored_values_the_period_requires()
        {
            MergedMembers(_extension)[BeginDate].Should().Be("2020-01-01");
            AssertChildRowsAreKeptAsStored(Items, _extension, storedRowCount: 2);
        }

        [Test]
        public void It_clears_the_optional_room() => MergedMembers(_extension)[Room].Should().BeNull();

        [Test]
        public void It_keeps_both_key_unified_members_present()
        {
            var members = MergedMembers(_extension);
            members[Canonical].Should().Be(7);
            members[CodePresence].Should().Be(true);
            members[PeriodCodePresence].Should().Be(true);
        }
    }

    /// <summary>
    /// period.code is not stored. The canonical column holds the value of the visible code, which
    /// the request sends again, so it does not show that period.code is stored, and nothing keeps
    /// period.
    /// </summary>
    [TestFixture(Owner.Root)]
    [TestFixture(Owner.Address)]
    public class Given_A_Supplied_Extension_That_Omits_A_Period_Whose_Hidden_Code_Is_Not_Stored(Owner owner)
        : Given_A_Supplied_Extension_That_Omits_A_Period_With_A_Hidden_Code
    {
        private readonly ExtensionInput _extension = HiddenCodeExtension(hiddenCodeIsStored: false);

        [SetUp]
        public void Setup() => Run(owner, _extension);

        [Test]
        public void It_removes_the_period_in_full()
        {
            var members = MergedMembers(_extension);
            members[BeginDate].Should().BeNull();
            members[Room].Should().BeNull();
            members[PeriodCodePresence].Should().BeNull();
            AssertChildRowsAreDeleted(Items, _extension, storedRowCount: 2);
        }

        [Test]
        public void It_takes_the_code_from_the_request()
        {
            var members = MergedMembers(_extension);
            members[Canonical].Should().Be(7);
            members[CodePresence].Should().Be(true);
        }
    }

    /// <summary>
    /// The request sends code and omits period, which a stored hidden note keeps. period requires
    /// period.code, which keeps its stored 7, as a hidden key-unified member would. code shares
    /// period.code's canonical column.
    /// </summary>
    public abstract class Given_A_Supplied_Extension_That_Sends_The_Code_A_Kept_Period_Shares
        : ProfileSuppliedExtensionOmittedObjectRetentionTests
    {
        private protected ExtensionInput KeptPeriodExtension { get; } =
            OmittingThePeriod("A1", 101L, null, "Note", []);

        private protected void Run(Owner owner, int requestCode) =>
            Synthesize(
                owner,
                periodHasOwnScope: false,
                [
                    KeptPeriodExtension with
                    {
                        RequestExtension = new JsonObject
                        {
                            ["favoriteColor"] = "Green",
                            ["code"] = requestCode,
                        },
                    },
                ],
                RequiredExtensionMembers
            );
    }

    [TestFixture(Owner.Root)]
    [TestFixture(Owner.Address)]
    public class Given_The_Request_Sends_The_Stored_Code(Owner owner)
        : Given_A_Supplied_Extension_That_Sends_The_Code_A_Kept_Period_Shares
    {
        [SetUp]
        public void Setup() => Run(owner, requestCode: 7);

        [Test]
        public void It_stores_the_code_with_both_members_present()
        {
            var members = MergedMembers(KeptPeriodExtension);
            members[Canonical].Should().Be(7);
            members[CodePresence].Should().Be(true);
            members[PeriodCodePresence].Should().Be(true);
            members[BeginDate].Should().Be("2020-01-01");
        }
    }

    [TestFixture(Owner.Root)]
    [TestFixture(Owner.Address)]
    public class Given_The_Request_Changes_The_Code(Owner owner)
        : Given_A_Supplied_Extension_That_Sends_The_Code_A_Kept_Period_Shares
    {
        [SetUp]
        public void Setup() => Run(owner, requestCode: 9);

        [Test]
        public void It_rejects_the_write_as_a_key_unification_conflict()
        {
            Outcome.MergeResult.Should().BeNull();
            var failure = Outcome.ValidationFailure!.ValidationFailures.Should().ContainSingle().Subject;
            failure.Path.Value.Should().EndWith("._ext.sample.period.code");
            failure
                .Message.Should()
                .Contain("Key-unification conflict")
                .And.Contain("resolved to 9")
                .And.Contain("resolved to 7");
        }
    }
}
